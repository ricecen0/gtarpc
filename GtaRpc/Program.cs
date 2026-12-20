using System.Diagnostics;
using System.Runtime.InteropServices;

namespace GtaRpc;

public static class Program
{
    private static readonly ManualResetEventSlim StopRequested = new(false);

    internal static void RequestStop() => StopRequested.Set();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    private static bool _consoleAttached;

    /// <summary>WinExe builds start without a console; re-attach to the parent terminal for CLI modes.</summary>
    private static void EnsureConsole()
    {
        _consoleAttached = AttachConsole(0xFFFFFFFFu) || AllocConsole();
    }

    [STAThread]
    public static int Main(string[] args)
    {
        // Console modes (--selftest/--test-discord/--find-vcs-title/--wait) need a terminal;
        // normal tray mode runs windowless.
        if (args.Any(a => a is "--selftest" or "--test-discord" or "--find-vcs-title" or "--find-lcs-titles" or "--wait"))
            EnsureConsole();

        Console.CancelKeyPress += (_, e) => { e.Cancel = true; StopRequested.Set(); };

        if (args.Contains("--selftest"))
            return SelfTest.Run();

        var configPath = GetArgValue(args, "--config");
        var config = AppConfig.Load(configPath, out var loadedPath);
        if (loadedPath is not null)
            Log($"Config: {loadedPath}");
        else
        {
            Log("No appsettings.json found; using built-in defaults (LCS/VCS app IDs from setup).");
            try
            {
                var dest = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
                config.SaveTo(dest);
                Log($"Wrote default config to {dest}");
            }
            catch { /* read-only output dir: defaults in memory are fine */ }
        }

        var profiles = new Dictionary<string, IGameProfile>
        {
            ["lcs"] = new LcsProfile(config.ParsedLcsTitleAddress(), config.ParsedLcsOnMissionAddress(), config.UseAreaNames,
                config.ParsedLcsMoneyAddress()),
            ["vcs"] = new VcsProfile(config.ParsedVcsTitleAddress(), config.ParsedVcsTitleHudOffset(),
                config.ParsedVcsTitleHudPtrOffset(), config.ParsedVcsTitleHudPtrTextOffset(), config.UseAreaNames),
        };

        if (args.Contains("--test-discord"))
            return TestDiscord(config, profiles, args);

        // Startup order gate: PPSSPP must already be running. If GtaRpc was launched
        // first, tell the user and exit instead of silently waiting. --wait (or
        // RequirePpssppAtStartup=false) restores the wait-for-PPSSPP loop.
        bool requirePpssppAtStartup = config.RequirePpssppAtStartup && !args.Contains("--wait");
        if (requirePpssppAtStartup)
        {
            long deadline = Environment.TickCount64 + Math.Max(0, config.StartupGraceSeconds) * 1000L;
            bool found = false;
            while (!StopRequested.IsSet)
            {
                using var probe = PpssppMemoryReader.FindPpssppProcess();
                if (probe is not null) { found = true; break; }
                if (Environment.TickCount64 >= deadline) break;
                if (StopRequested.Wait(250)) break;
            }

            if (StopRequested.IsSet) { Log("Exit."); return 0; }
            if (!found)
            {
                const string msg = "PPSSPP is not running.\n\nLaunch PPSSPP first (64-bit, with GTA LCS/VCS loaded), then start GtaRpc again.";
                if (_consoleAttached)
                {
                    Console.WriteLine();
                    Console.WriteLine("PPSSPP is not running.");
                    Console.WriteLine("Launch PPSSPP first (64-bit, with GTA LCS/VCS loaded), then start GtaRpc.exe again.");
                    Console.WriteLine("Exiting.");
                }
                else
                {
                    // Tray launch has no console: tell the user with a dialog instead of exiting silently.
                    MessageBox.Show(msg, "GtaRpc — PPSSPP not found", MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
                return 2;
            }
            Log("PPSSPP detected at startup — proceeding.");
        }

        using var reader = new PpssppMemoryReader();
        if (args.Contains("--find-vcs-title"))
            return VcsTitleFinder.Run(reader, config, loadedPath ?? Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        if (args.Contains("--find-lcs-titles"))
            return LcsTitleFinder.Run(reader, config, loadedPath ?? Path.Combine(AppContext.BaseDirectory, "appsettings.json"));

        // Normal mode: tray host on this STA thread; RPC loop on a background thread.
        ApplicationConfiguration.Initialize();
        var tray = new TrayApp();
        var loopThread = new Thread(() =>
        {
            try { RunRpcLoop(config, profiles, tray.Paused, reader, requirePpssppAtStartup); }
            catch (Exception ex) { Log($"RPC loop failed: {ex.Message}"); }
        })
        { IsBackground = true, Name = "RpcLoop" };
        loopThread.Start();
        Application.Run(tray);
        StopRequested.Set();
        loopThread.Join(3000);
        return 0;
    }

    private static void RunRpcLoop(AppConfig config, Dictionary<string, IGameProfile> profiles,
        ManualResetEventSlim paused, PpssppMemoryReader reader, bool requirePpssppAtStartup)
    {
        using var discord = new DiscordRpcClient();
        discord.OnError = msg => Log($"Discord rejected activity update ({msg}); will resend on next cycle.");
        var machine = new MissionStateMachine(config.StatRotationSeconds, config.RotateStatsDuringMissions, config.RotateHealthDuringMissions);

        string? currentProfileKey = null;
        PresenceText? lastSent = null;
        string? lastSentProfileKey = null;
        long lastSentAtTick = 0;
        ulong detectionBase = 0;
        long lastDetectTick = 0;
        bool detecting = false;
        long detectionStartedTick = 0;
        string? detectCandidate = null;
        int detectStable = 0;
        HashSet<string> detectedDiscIds = new();
        GameSnapshot? lastSnapshot = null;
        long sessionStartUnix = 0;
        bool wasEmulating = false;
        long nextAttachAttempt = 0;
        long nextDiscordAttempt = 0;
        long lastAttachLog = 0;

        Log(requirePpssppAtStartup
            ? "GTA Stories RPC ready. Ctrl+C to exit."
            : "GTA Stories RPC ready. Waiting for PPSSPP (64-bit, >= 1.14 recommended; --wait mode). Ctrl+C to exit.");
        if (config.ParsedVcsTitleAddress() is null && config.ParsedVcsTitleHudOffset() is null)
            Log("Note: VCS title-string source not configured (run --find-vcs-title, see docs/addresses.md); " +
                "VCS presence will show In Mission / Freeroam until it is found.");

        while (!StopRequested.IsSet)
        {
            try
            {
                // Tray pause: clear presence once, then idle until resumed/stopped.
                if (paused.IsSet)
                {
                    if (discord.IsConnected)
                    {
                        discord.ClearActivity(Environment.ProcessId);
                        discord.Disconnect();
                        lastSent = null;
                        lastSentProfileKey = null;
                        Log("Paused from tray.");
                    }
                    if (StopRequested.Wait(200)) break;
                    continue;
                }

                if (!reader.IsAlive && !reader.Attach(config.EnableSignatureFallback, Log))
                {
                    if (Environment.TickCount64 - lastAttachLog > 10000)
                    {
                        Log("PPSSPPWindows64.exe not found/attachable yet — launch PPSSPP with a game loaded.");
                        lastAttachLog = Environment.TickCount64;
                    }
                    _ = nextAttachAttempt;
                    if (StopRequested.Wait(1000)) break;
                    continue;
                }

                var emulationState = reader.GetEmulationState();
                if (emulationState == 0)
                {
                    if (wasEmulating)
                    {
                        Log("No game loaded in PPSSPP; presence cleared.");
                        discord.ClearActivity(Environment.ProcessId);
                        discord.Disconnect();
                        currentProfileKey = null;
                        lastSent = null; lastSentProfileKey = null;
                        detectionBase = 0; lastSnapshot = null; detecting = false;
                        machine.Reset();
                        wasEmulating = false;
                    }
                    if (StopRequested.Wait(config.PollMs)) break;
                    continue;
                }

                if (!reader.RefreshBase())
                {
                    if (StopRequested.Wait(500)) break;
                    continue;
                }

                if (!wasEmulating)
                {
                    // New game boot: enter DEFERRED detection. Deciding instantly is
                    // unreliable — mid-load, stale disc-ID strings from a previous game
                    // fill RAM and the other game's fingerprint can transiently win.
                    wasEmulating = true;
                    sessionStartUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    detectedDiscIds = GameDetector.ScanDiscIdsFull(reader);
                    detectionBase = reader.PspBase;
                    lastDetectTick = Environment.TickCount64;
                    detectionStartedTick = Environment.TickCount64;
                    detecting = true;
                    detectCandidate = null;
                    detectStable = 0;
                    currentProfileKey = null;
                    machine.Reset();
                    lastSent = null; lastSentProfileKey = null;
                    lastSnapshot = null;
                    Log($"Detecting game… discIds=[{string.Join(",", detectedDiscIds)}] window=\"{reader.GetMainWindowTitle()}\"");
                }
                else if (!detecting)
                {
                    // Settled profile: watch for a new boot (PSP base change → re-detect
                    // from scratch) and, every 30 s, an unambiguous disc-ID switch.
                    bool baseChanged = detectionBase != 0 && reader.PspBase != detectionBase;
                    bool periodicDue = Environment.TickCount64 - lastDetectTick > 30000;
                    if (baseChanged)
                    {
                        detectedDiscIds = GameDetector.ScanDiscIdsFull(reader);
                        detectionBase = reader.PspBase;
                        lastDetectTick = Environment.TickCount64;
                        detectionStartedTick = Environment.TickCount64;
                        detecting = true;
                        detectCandidate = null;
                        detectStable = 0;
                        currentProfileKey = null;
                        machine.Reset();
                        lastSent = null;
                        lastSnapshot = null;
                        sessionStartUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        discord.Disconnect();
                        Log($"PSP base changed — re-detecting game… discIds=[{string.Join(",", detectedDiscIds)}]");
                    }
                    else if (periodicDue)
                    {
                        lastDetectTick = Environment.TickCount64;
                        detectionBase = reader.PspBase;
                        var ids = GameDetector.ScanDiscIdsFull(reader);
                        var uniq = GameDetector.DistinctProfiles(ids);
                        if (uniq.Count == 1 && uniq[0] != currentProfileKey)
                        {
                            Log($"Disc-ID rescan: [{string.Join(",", ids)}] -> {uniq[0]} (was {currentProfileKey}); switching.");
                            currentProfileKey = uniq[0];
                            lastSnapshot = null;
                        }
                    }
                }

                if (detecting)
                {
                    // Decide only on a confident, strong-signalled leader that is stable
                    // across consecutive polls (or after a 20 s fallback timeout).
                    var uniq = GameDetector.DistinctProfiles(detectedDiscIds);
                    int lcsScore = GameDetector.FingerprintScore("lcs", reader);
                    int vcsScore = GameDetector.FingerprintScore("vcs", reader);
                    string windowTitle = reader.GetMainWindowTitle();
                    if (windowTitle.Contains("Vice City", StringComparison.OrdinalIgnoreCase)) vcsScore += 4;
                    else if (windowTitle.Contains("Liberty City", StringComparison.OrdinalIgnoreCase)) lcsScore += 4;

                    string? leader = null;
                    int leadScore = 0, margin = 0;
                    if (uniq.Count == 1)
                    {
                        leader = uniq[0];
                        leadScore = Math.Max(lcsScore, vcsScore);
                        margin = 99;
                    }
                    else if (lcsScore != vcsScore)
                    {
                        leader = lcsScore > vcsScore ? "lcs" : "vcs";
                        leadScore = Math.Max(lcsScore, vcsScore);
                        margin = Math.Abs(lcsScore - vcsScore);
                    }

                    bool confident = leader is not null && leadScore >= 4 && margin >= 2 &&
                                     GameDetector.HasStrongSignal(leader, reader);
                    if (confident)
                    {
                        if (leader == detectCandidate) detectStable++;
                        else { detectCandidate = leader; detectStable = 1; }
                    }
                    else
                    {
                        detectCandidate = null;
                        detectStable = 0;
                    }

                    bool timedOut = Environment.TickCount64 - detectionStartedTick > 20000;
                    if (!((confident && detectStable >= 3) || timedOut))
                    {
                        if (StopRequested.Wait(config.PollMs)) break;
                        continue;
                    }

                    leader ??= lcsScore == vcsScore
                        ? (config.DefaultGame == "vcs" ? "vcs" : "lcs")
                        : (lcsScore > vcsScore ? "lcs" : "vcs");
                    currentProfileKey = leader;
                    detecting = false;
                    var detectedProfile = profiles[currentProfileKey];
                    Log($"Game detected: {detectedProfile.DisplayName} ({detectedProfile.DiscId} v{detectedProfile.DiscVersion} profile, " +
                        $"app {config.ApplicationIdFor(currentProfileKey)}) fingerprint lcs={lcsScore} vcs={vcsScore} " +
                        $"window=\"{windowTitle}\"{(timedOut && !confident ? " (fallback after 20s)" : "")}.");
                    machine.Reset();
                    lastSent = null;
                    lastSnapshot = null;
                }

                var profile = profiles[currentProfileKey!];

                // Hot-swap: profile changed (game switch without closing PPSSPP).
                if (lastSentProfileKey is not null && lastSentProfileKey != currentProfileKey)
                {
                    discord.Disconnect();
                    machine.Reset();
                    lastSent = null;
                    sessionStartUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    nextDiscordAttempt = 0;
                    Log($"Switched to {profile.DisplayName}; reconnecting Discord with the other app ID.");
                }

                if (!discord.IsConnected && Environment.TickCount64 >= nextDiscordAttempt)
                {
                    nextDiscordAttempt = Environment.TickCount64 + 5000;
                    if (discord.Connect(config.ApplicationIdFor(currentProfileKey!)))
                        Log("Connected to Discord.");
                    else
                        Log("Discord IPC not available yet (is the Discord desktop app running?). Retrying…");
                }

                var snapshot = profile.Read(reader);

                // Log raw-read transitions (few per mission) so a stuck presence is
                // diagnosable from the console alone: what the title buffer actually held.
                if (snapshot != lastSnapshot)
                {
                    if (lastSnapshot is null ||
                        snapshot.Title != lastSnapshot.Title ||
                        snapshot.OnMission != lastSnapshot.OnMission ||
                        snapshot.Island != lastSnapshot.Island ||
                        snapshot.MissionsPassed != lastSnapshot.MissionsPassed ||
                        snapshot.PlayerControlLock != lastSnapshot.PlayerControlLock ||
                        snapshot.Money != lastSnapshot.Money ||
                        snapshot.MoneyA != lastSnapshot.MoneyA ||
                        snapshot.MoneyB != lastSnapshot.MoneyB ||
                        snapshot.MenuOpen != lastSnapshot.MenuOpen ||
                        snapshot.Area != lastSnapshot.Area)
                    {
                        Log($"snapshot: title=\"{snapshot.Title}\" onMission={snapshot.OnMission} " +
                            $"island={snapshot.Island} loading={snapshot.Loading} passed={snapshot.MissionsPassed} " +
                            $"lock={snapshot.PlayerControlLock} latestKey=\"{snapshot.LatestMissionKey}\" " +
                            $"hp={snapshot.Health:F0} armor={snapshot.Armor:F0} money={snapshot.Money} moneyA={snapshot.MoneyA} moneyB={snapshot.MoneyB} " +
                            $"pos=({snapshot.PosX:F1},{snapshot.PosY:F1}) area=\"{snapshot.Area}\" titleHex={snapshot.TitleRawHex}");
                    }
                    lastSnapshot = snapshot;
                }

                var presence = machine.Update(profile, snapshot);

                // Resend every 15 s even if unchanged: SET_ACTIVITY is fire-and-forget
                // over the pipe, so periodic resend self-heals a transient rejection
                // instead of trusting that the first write was accepted.
                bool changed = presence != lastSent || lastSentProfileKey != currentProfileKey;
                bool dueResend = Environment.TickCount64 - lastSentAtTick > 15000;
                if (discord.IsConnected && (changed || dueResend))
                {
                    if (discord.SetActivity(Environment.ProcessId, presence, profile, sessionStartUnix))
                    {
                        lastSent = presence;
                        lastSentProfileKey = currentProfileKey;
                        lastSentAtTick = Environment.TickCount64;
                        if (changed)
                            Log($"RPC: \"{presence.Details}\" | {presence.State}");
                    }
                    else
                    {
                        nextDiscordAttempt = 0; // force reconnect attempt next loop
                    }
                }

                if (StopRequested.Wait(config.PollMs)) break;
            }
            catch (Exception ex)
            {
                Log($"Loop error (continuing): {ex.Message}");
                if (StopRequested.Wait(1000)) break;
            }
        }

        try { discord.ClearActivity(Environment.ProcessId); } catch { }
        Log("Exit.");
    }

    /// <summary>Connect to real Discord and flash a test presence for a few seconds. Exit 0 = IPC worked.</summary>
    private static int TestDiscord(AppConfig config, Dictionary<string, IGameProfile> profiles, string[] args)
    {
        string key = "lcs";
        int idx = Array.IndexOf(args, "--test-discord");
        if (idx >= 0 && idx + 1 < args.Length && profiles.ContainsKey(args[idx + 1]))
            key = args[idx + 1];

        var profile = profiles[key];
        var clientId = config.ApplicationIdFor(key);
        Log($"--test-discord: connecting with {profile.DisplayName} app {clientId}…");
        using var discord = new DiscordRpcClient();
        if (!discord.Connect(clientId))
        {
            Console.WriteLine("FAIL  Could not connect to Discord IPC (discord-ipc-0..9). Is the desktop app running?");
            return 2;
        }

        var presence = key == "lcs"
            ? new PresenceText("Home Sweet Home", "Portland Island")
            : new PresenceText("Soldier", "Vice City");
        long start = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool ok = discord.SetActivity(Environment.ProcessId, presence, profile, start);
        Console.WriteLine(ok
            ? $"PASS  Test presence sent for {key} (details=\"{presence.Details}\"). Check Discord for ~6 seconds…"
            : "FAIL  SET_ACTIVITY send failed.");
        if (!ok) return 3;

        Stopwatch.StartNew();
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed.TotalSeconds < 6 && !StopRequested.IsSet)
            StopRequested.Wait(500);

        discord.ClearActivity(Environment.ProcessId);
        discord.Disconnect();
        Console.WriteLine("Test presence cleared.");
        return 0;
    }

    private static string? GetArgValue(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogBuffer.Add(line);
        try { Console.WriteLine(line); } catch { /* no console attached (tray mode) */ }
    }
}
