using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace GtaRpc;

/// <summary>
/// Minimal Discord Rich Presence IPC client over the local named pipe
/// (discord-ipc-0..9), opcode 0 handshake + opcode 1 SET_ACTIVITY.
/// No third-party dependency; hot-swapping between the LCS/VCS app IDs is just
/// disconnect + reconnect with the other client_id.
/// </summary>
public sealed class DiscordRpcClient : IDisposable
{
    private NamedPipeClientStream? _pipe;
    private Thread? _readerThread;
    private volatile bool _acceptingFrames;
    public bool IsConnected => _pipe is { IsConnected: true };
    public string? ClientId { get; private set; }

    /// <summary>Invoked when Discord replies to an activity with an ERROR frame.</summary>
    public Action<string>? OnError { get; set; }

    public bool Connect(string clientId, int timeoutMsPerPipe = 400)
    {
        Disconnect();
        for (int i = 0; i < 10; i++)
        {
            try
            {
                // Asynchronous (overlapped) handle is required: the reader thread blocks
                // in Read while the main thread writes — with a synchronous handle the
                // first write after starting the reader deadlocks.
                var pipe = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(timeoutMsPerPipe);
                _pipe = pipe;
                ClientId = clientId;

                var handshake = JsonSerializer.Serialize(new { v = 1, client_id = clientId });
                SendRaw(0, handshake);

                // Read the READY dispatch so a half-open/foreign pipe fails here, not later.
                // Discord replies with opcode 1 (FRAME) carrying {"evt":"READY",...}.
                var frame = ReadRawWithTimeout(pipe, 3000);
                if (frame is null || (frame.Value.opcode != 0 && frame.Value.opcode != 1))
                {
                    Disconnect();
                    continue;
                }
                StartReader(pipe);
                return true;
            }
            catch
            {
                try { _pipe?.Dispose(); } catch { }
                _pipe = null;
            }
        }
        ClientId = null;
        return false;
    }

    public bool SetActivity(int pid, PresenceText presence, IGameProfile profile, long startUnixSeconds)
    {
        if (!IsConnected) return false;
        try
        {
            SendRaw(1, BuildSetActivityJson(pid, presence, profile, startUnixSeconds));
            return true;
        }
        catch
        {
            Disconnect();
            return false;
        }
    }

    public void ClearActivity(int pid)
    {
        if (!IsConnected) return;
        try { SendRaw(1, BuildClearJson(pid)); } catch { Disconnect(); }
    }

    public static string BuildSetActivityJson(int pid, PresenceText presence, IGameProfile profile, long startUnixSeconds)
    {
        // Discord rejects activities whose details/state are shorter than 2 characters
        // (ERROR 4000) — sanitize defensively even though the state machine guards this.
        var details = presence.Details.Trim();
        if (details.Length < 2) details = profile.FallbackOnMissionText;
        var state = presence.State.Trim();
        if (state.Length < 2) state = profile.StateText(new GameSnapshot());

        var payload = new
        {
            cmd = "SET_ACTIVITY",
            args = new
            {
                pid,
                activity = new
                {
                    details = Truncate(details, 128),
                    state = Truncate(state, 128),
                    timestamps = new { start = startUnixSeconds },
                    assets = new
                    {
                        large_image = profile.LargeImageKey,
                        large_text = Truncate(profile.LargeImageText, 128),
                        small_image = "ppsspp",
                        small_text = "PPSSPP",
                    },
                },
            },
            nonce = Guid.NewGuid().ToString("N"),
        };
        return JsonSerializer.Serialize(payload);
    }

    public static string BuildClearJson(int pid) => JsonSerializer.Serialize(new
    {
        cmd = "SET_ACTIVITY",
        args = new { pid, activity = (object?)null },
        nonce = Guid.NewGuid().ToString("N"),
    });

    public static string BuildHandshakeJson(string clientId) =>
        JsonSerializer.Serialize(new { v = 1, client_id = clientId });

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    private void SendRaw(int opcode, string json)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        Span<byte> header = stackalloc byte[8];
        BitConverter.TryWriteBytes(header, opcode);
        BitConverter.TryWriteBytes(header[4..], payload.Length);
        _pipe!.Write(header);
        _pipe.Write(payload, 0, payload.Length);
        _pipe.Flush();
    }

    private void StartReader(NamedPipeClientStream pipe)
    {
        _acceptingFrames = true;
        _readerThread = new Thread(() => ReaderLoop(pipe))
        {
            IsBackground = true,
            Name = "DiscordIpcReader",
        };
        _readerThread.Start();
    }

    /// <summary>
    /// Drains Discord's response frames. Without this, unread SET_ACTIVITY replies
    /// accumulate in the pipe buffer until writes block — and ERROR replies (e.g.
    /// invalid activity text) are never seen. Runs on its own thread; the main
    /// loop only writes.
    /// </summary>
    private void ReaderLoop(NamedPipeClientStream pipe)
    {
        while (_acceptingFrames && pipe.IsConnected)
        {
            (int opcode, byte[] payload)? frame;
            try { frame = ReadRaw(pipe); }
            catch { break; }
            if (frame is null) break;

            try
            {
                using var doc = JsonDocument.Parse(frame.Value.payload);
                var root = doc.RootElement;
                if (root.TryGetProperty("evt", out var evt) && evt.ValueKind == JsonValueKind.String &&
                    evt.GetString() == "ERROR")
                {
                    string detail = frame.Value.payload.Length > 0
                        ? Encoding.UTF8.GetString(frame.Value.payload)
                        : "unknown error";
                    if (root.TryGetProperty("data", out var data) &&
                        data.TryGetProperty("code", out var code) &&
                        data.TryGetProperty("message", out var message))
                    {
                        detail = $"{code} {message.GetString()}";
                    }
                    OnError?.Invoke(detail);
                }
            }
            catch { /* non-JSON frame: ignore */ }
        }
    }

    /// <summary>Handshake read with a timeout: a dying Discord instance can accept the
    /// pipe but never reply, which would otherwise block Connect forever.</summary>
    private (int opcode, byte[] payload)? ReadRawWithTimeout(NamedPipeClientStream pipe, int timeoutMs)
    {
        var task = Task.Run(() => ReadRaw(pipe));
        bool completed;
        try { completed = task.Wait(timeoutMs); }
        catch { return null; }
        if (!completed)
        {
            try { pipe.Dispose(); } catch { }
            return null;
        }
        return task.Result;
    }

    private (int opcode, byte[] payload)? ReadRaw(NamedPipeClientStream pipe)
    {
        var header = new byte[8];
        if (!ReadExact(pipe, header)) return null;
        int opcode = BitConverter.ToInt32(header, 0);
        int length = BitConverter.ToInt32(header, 4);
        if (length < 0 || length > 1_000_000) return null;
        var payload = new byte[length];
        if (!ReadExact(pipe, payload)) return null;
        return (opcode, payload);
    }

    private static bool ReadExact(Stream stream, byte[] buffer)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0) return false;
            offset += read;
        }
        return true;
    }

    public void Disconnect()
    {
        _acceptingFrames = false;
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _readerThread = null;
        ClientId = null;
    }

    public void Dispose() => Disconnect();
}
