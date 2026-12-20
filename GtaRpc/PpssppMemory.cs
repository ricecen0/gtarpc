using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GtaRpc;

/// <summary>
/// Reads emulated PSP RAM out of a running PPSSPPWindows64.exe process.
/// Primary method (PPSSPP >= 1.14): WM_USER_GET_BASE_POINTER (0xB118) window message,
/// documented at https://www.ppsspp.org/docs/reference/process-hacks
/// Fallback (older builds): NABN00B's signature scan / per-version offset table.
/// </summary>
public sealed class PpssppMemoryReader : IMemoryReader, IDisposable
{
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint WM_USER_GET_BASE_POINTER = 0xB118;    // WM_APP + 0x3118
    private const uint WM_USER_GET_EMULATION_STATE = 0xB119; // WM_APP + 0x3119
    private const uint SMTO_ABORTIFHUNG = 0x0002;

    private Process? _process;
    private nint _processHandle;
    private IntPtr _mainWindow;
    private ulong _pointerToBase; // host address of the pointer-to-PSP-base, 0 if using direct base
    private ulong _directBase;    // host address of PSP memory base (direct method refresh)
    private ulong _moduleBase;
    private int _moduleSize;

    public bool IsAlive
    {
        get
        {
            try { return _process is not null && !_process.HasExited && _processHandle != 0; }
            catch { return false; }
        }
    }

    /// <summary>Last refreshed PSP memory base (host address corresponding to PSP 0x00000000).</summary>
    public ulong PspBase { get; private set; }

    public int? ProcessId => _process?.Id;

    public static Process? FindPpssppProcess()
    {
        foreach (var name in new[] { "PPSSPPWindows64", "PPSSPPWindows", "PPSSPP" })
        {
            var found = Process.GetProcessesByName(name);
            if (found.Length > 0)
            {
                for (int i = 1; i < found.Length; i++) found[i].Dispose();
                return found[0];
            }
        }

        Process? result = null;
        foreach (var p in Process.GetProcesses())
        {
            bool match = false;
            try { match = result is null && p.ProcessName.Contains("PPSSPP", StringComparison.OrdinalIgnoreCase); }
            catch { /* some processes deny access to ProcessName; skip them */ }
            if (match) result = p;
            else p.Dispose();
        }
        return result;
    }

    public bool Attach(bool enableSignatureFallback, Action<string>? log = null)
    {
        Detach();
        var proc = FindPpssppProcess();
        if (proc is null) return false;

        _process = proc;
        _processHandle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_LIMITED_INFORMATION, false, proc.Id);
        if (_processHandle == 0) return false;

        try
        {
            _mainWindow = proc.MainWindowHandle;
            var module = proc.MainModule;
            if (module is not null)
            {
                _moduleBase = (ulong)module.BaseAddress;
                _moduleSize = module.ModuleMemorySize;
            }
        }
        catch { /* MainWindowHandle/MainModule can throw for elevated processes; fallbacks below handle it. */ }

        if (_mainWindow == 0)
            _mainWindow = FindMainWindow(proc.Id);

        // Preferred: pointer-to-base via lParam 2/3 — stable across game switches.
        var (lo, hi) = QueryBaseMessage(2, 3);
        if ((lo | hi) != 0)
        {
            _pointerToBase = lo | (hi << 32);
            log?.Invoke($"Attached to PPSSPP (pid {proc.Id}); PSP base pointer at 0x{_pointerToBase:X}");
            return RefreshBase();
        }

        // Direct base (lParam 0/1) — valid per loaded game; refreshed every poll below.
        (lo, hi) = QueryBaseMessage(0, 1);
        if ((lo | hi) != 0)
        {
            _directBase = lo | (hi << 32);
            log?.Invoke($"Attached to PPSSPP (pid {proc.Id}); PSP base at 0x{_directBase:X}");
            return RefreshBase();
        }

        if (!enableSignatureFallback)
        {
            log?.Invoke("Attached, but PPSSPP did not answer WM_USER_GET_BASE_POINTER (needs PPSSPP >= 1.14).");
            return false;
        }

        // Fallbacks for older PPSSPP builds.
        if (TrySignatureScan(out var offset))
        {
            _pointerToBase = _moduleBase + offset;
            log?.Invoke($"Attached via fallback signature scan (offset 0x{offset:X}).");
            return RefreshBase();
        }

        if (TryVersionTable(out offset))
        {
            _pointerToBase = _moduleBase + offset;
            log?.Invoke($"Attached via fallback version table (offset 0x{offset:X}).");
            return RefreshBase();
        }

        log?.Invoke("Attached, but could not locate PSP memory base (unknown PPSSPP build).");
        return false;
    }

    /// <summary>PPSSPP main window title (shows the loaded game's name; bonus detection signal).</summary>
    public string GetMainWindowTitle()
    {
        try
        {
            var hwnd = _mainWindow;
            if (hwnd == 0 && _process is not null) hwnd = FindMainWindow(_process.Id);
            if (hwnd == 0) return "";
            _mainWindow = hwnd;
            var sb = new System.Text.StringBuilder(512);
            return GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
        }
        catch { return ""; }
    }

    /// <summary>1 = game running, 0 = no game loaded, null = unknown (very old PPSSPP).</summary>
    public int? GetEmulationState()
    {
        if (_mainWindow == 0) return null;
        var ok = SendMessageTimeout(_mainWindow, WM_USER_GET_EMULATION_STATE, IntPtr.Zero, IntPtr.Zero,
            SMTO_ABORTIFHUNG, 1000, out var result);
        return ok ? (int)result : null;
    }

    public bool RefreshBase()
    {
        if (!IsAlive) return false;
        try
        {
            if (_pointerToBase != 0)
            {
                Span<byte> buf = stackalloc byte[8];
                if (!TryReadHost(_pointerToBase, buf)) return false;
                var value = BitConverter.ToUInt64(buf);
                if (value == 0) return false;
                PspBase = value;
                return true;
            }

            if (_mainWindow != 0)
            {
                var (lo, hi) = QueryBaseMessage(0, 1);
                if ((lo | hi) != 0) _directBase = lo | (hi << 32);
            }
            PspBase = _directBase;
            return PspBase != 0;
        }
        catch { return false; }
    }

    public bool TryReadPspBytes(uint pspAddress, Span<byte> dst)
    {
        if (PspBase == 0) return false;
        return TryReadHost(PspBase + pspAddress, dst);
    }

    public bool TryReadHost(ulong hostAddress, Span<byte> dst)
    {
        if (_processHandle == 0 || dst.Length == 0) return false;
        try
        {
            var buffer = new byte[dst.Length];
            var ok = ReadProcessMemory(_processHandle, (nint)hostAddress, buffer, (nuint)buffer.Length, out var read);
            if (ok && read == (nuint)buffer.Length)
            {
                buffer.AsSpan().CopyTo(dst);
                return true;
            }
            return false;
        }
        catch { return false; }
    }

    private (ulong lo, ulong hi) QueryBaseMessage(int whichLo, int whichHi)
    {
        if (_mainWindow == 0) return (0, 0);
        ulong Send(int which) =>
            SendMessageTimeout(_mainWindow, WM_USER_GET_BASE_POINTER, IntPtr.Zero, (nint)which,
                SMTO_ABORTIFHUNG, 1000, out var result)
                ? (ulong)(uint)result
                : 0;
        return (Send(whichLo), Send(whichHi));
    }

    // NABN00B's signature for sceMpegRingbufferAvailableSize (v1.4–v1.12.3);
    // result lands 22 bytes into the match, at an instruction accessing the base pointer.
    private static readonly byte?[] Signature =
    {
        0x41, 0xB9, null, 0x05, 0x00, 0x00, 0x48, 0x89, 0x44, 0x24, 0x20, 0x8D, 0x4A, 0xFC, 0xE8,
        null, null, null, 0xFF, 0x48, 0x8B, 0x0D, null, null, null, null, 0x00, 0x48, 0x03, 0xCB,
    };
    private const int SignatureResultOffset = 22;

    private bool TrySignatureScan(out ulong offsetFromModuleBase)
    {
        offsetFromModuleBase = 0;
        if (_moduleBase == 0 || _moduleSize <= 0) return false;
        var module = new byte[_moduleSize];
        if (!TryReadHost(_moduleBase, module)) return false;

        for (int i = 0; i + Signature.Length <= module.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < Signature.Length; j++)
            {
                if (Signature[j] is { } b && module[i + j] != b) { match = false; break; }
            }
            if (!match) continue;

            int operandPos = i + SignatureResultOffset;
            if (operandPos + 4 > module.Length) continue;
            int rel = BitConverter.ToInt32(module, operandPos);
            // ptr = moduleBase + resultIndex; offset = ptr - moduleBase + rel + 4
            offsetFromModuleBase = (ulong)(operandPos + rel + 4);
            return true;
        }
        return false;
    }

    // MemorySpaceOffset per PPSSPP version (NABN00B LiveSplit autosplitter table, v1.9–v1.15).
    private static readonly Dictionary<string, ulong> VersionOffsets = new()
    {
        ["1.15"] = 0xEFCD20, ["1.14.1"] = 0xDF5DD8, ["1.14"] = 0xDF5C68,
        ["1.13.2"] = 0xDF10F0, ["1.13.1"] = 0xDEA130, ["1.13"] = 0xDE90F0,
        ["1.12.3"] = 0xD96108, ["1.12.2"] = 0xD96108, ["1.12.1"] = 0xD97108, ["1.12"] = 0xD960F8,
        ["1.11.3"] = 0xC6A440, ["1.11.2"] = 0xC6A440, ["1.11.1"] = 0xC6A440, ["1.11"] = 0xC68320,
        ["1.10.3"] = 0xC54CB0, ["1.10.2"] = 0xC53CB0, ["1.10.1"] = 0xC53B00, ["1.10"] = 0xC53AC0,
        ["1.9.3"] = 0xD8C010, ["1.9"] = 0xD8AF70, ["1.8.0"] = 0xDC8FB0,
        ["1.7.4"] = 0xD91250, ["1.7.1"] = 0xD91250, ["1.7"] = 0xD90250,
    };

    private bool TryVersionTable(out ulong offsetFromModuleBase)
    {
        offsetFromModuleBase = 0;
        if (_moduleBase == 0) return false;
        string? version = null;
        try { version = _process?.MainModule?.FileVersionInfo.FileVersion; } catch { }
        if (version is null) return false;
        version = version.Trim().TrimStart('v');
        return VersionOffsets.TryGetValue(version, out offsetFromModuleBase);
    }

    private static IntPtr FindMainWindow(int pid)
    {
        IntPtr found = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var windowPid);
            if (windowPid == pid && IsWindowVisible(hwnd))
            {
                found = hwnd;
                return false;
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    public void Detach()
    {
        if (_processHandle != 0) { CloseHandle(_processHandle); _processHandle = 0; }
        try { _process?.Dispose(); } catch { }
        _process = null;
        _pointerToBase = 0;
        _directBase = 0;
        PspBase = 0;
    }

    public void Dispose() => Detach();

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(nint hProcess, nint lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeoutMs, out IntPtr result);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);
}
