using System.Text;

namespace GtaRpc;

/// <summary>Reads emulated PSP memory by PSP address (e.g. 0x08B91310).</summary>
public interface IMemoryReader
{
    /// <summary>Fill <paramref name="dst"/> with bytes at PSP address <paramref name="pspAddress"/>.</summary>
    bool TryReadPspBytes(uint pspAddress, Span<byte> dst);

    /// <summary>True if the backing emulator process/memory is currently usable.</summary>
    bool IsAlive { get; }
}

public static class MemoryReaderExtensions
{
    public static uint? ReadU32(this IMemoryReader mem, uint pspAddress)
    {
        Span<byte> buf = stackalloc byte[4];
        return mem.TryReadPspBytes(pspAddress, buf)
            ? BitConverter.ToUInt32(buf)
            : null;
    }

    public static int? ReadI32(this IMemoryReader mem, uint pspAddress) =>
        mem.ReadU32(pspAddress) is { } v ? unchecked((int)v) : null;

    public static byte[]? ReadBytes(this IMemoryReader mem, uint pspAddress, int count)
    {
        var buf = new byte[count];
        return mem.TryReadPspBytes(pspAddress, buf) ? buf : null;
    }

    /// <summary>Read a NUL-terminated ASCII string. Unreadable memory yields "".</summary>
    public static string ReadAsciiZ(this IMemoryReader mem, uint pspAddress, int maxLength)
    {
        var buf = new byte[maxLength];
        if (!mem.TryReadPspBytes(pspAddress, buf)) return "";
        int len = Array.IndexOf(buf, (byte)0);
        if (len < 0) len = buf.Length;
        return Encoding.ASCII.GetString(buf, 0, len).Trim();
    }

    /// <summary>
    /// Decode a title buffer that may be ASCII or UTF-16LE. The LCS title buffer at
    /// 0x08B91310 reads as just "S" in ASCII (first char of "Slacker") because the
    /// string is stored UTF-16LE ("S\0l\0a\0…") and ASCII decoding stops at the
    /// first NUL; LiveSplit's StringWatcher handles this transparently. Prefer the
    /// UTF-16LE decode when it yields a longer printable-ASCII string.
    /// </summary>
    public static string DecodeStringBest(byte[] buf)
    {
        int asciiLen = Array.IndexOf(buf, (byte)0);
        if (asciiLen < 0) asciiLen = buf.Length;
        var ascii = Encoding.ASCII.GetString(buf, 0, asciiLen).Trim();

        var sb = new StringBuilder();
        for (int i = 0; i + 1 < buf.Length; i += 2)
        {
            char c = (char)(buf[i] | (buf[i + 1] << 8));
            if (c == '\0') break;
            sb.Append(c);
        }
        var utf16 = sb.ToString().Trim();

        bool utf16Valid = utf16.Length >= 2 && utf16.All(c => c >= 32 && c < 127);
        bool asciiValid = ascii.Length >= 2 && ascii.All(c => c >= 32 && c < 127);
        return utf16Valid && (!asciiValid || utf16.Length > ascii.Length) ? utf16 : ascii;
    }

    public static string ReadTitleString(this IMemoryReader mem, uint pspAddress, int maxBytes)
    {
        var buf = mem.ReadBytes(pspAddress, maxBytes);
        return buf is null ? "" : DecodeStringBest(buf);
    }

    public static bool IsPlausiblePspPointer(uint v) =>
        // PSP user/kernel RAM lives in 0x08000000..0x09FFFFFF (KSEG0 view).
        v >= 0x08000000 && v <= 0x0A000000;

    /// <summary>Read an entity's world position (transform at +0x30: x,y,z floats), sanity-checked.</summary>
    public static (float X, float Y)? ReadEntityPosition(this IMemoryReader mem, uint entityPtr)
    {
        if (!IsPlausiblePspPointer(entityPtr)) return null;
        var b = mem.ReadBytes(unchecked(entityPtr + 0x30), 12);
        if (b is null) return null;
        float x = BitConverter.ToSingle(b, 0);
        float y = BitConverter.ToSingle(b, 4);
        float z = BitConverter.ToSingle(b, 8);
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z)) return null;
        if (Math.Abs(x) > 3000 || Math.Abs(y) > 3000 || z < -200 || z > 600) return null;
        return (x, y);
    }
}

/// <summary>One stats-page entry, e.g. ("Hidden Packages", "37/100").</summary>
public sealed record StatEntry(string Label, string Value);

/// <summary>Snapshot of everything the state machine needs from one profile poll.</summary>
public sealed record GameSnapshot(
    string Title = "",
    int OnMission = -1,          // -1 unknown, 0 freeroam, 1 on mission
    int Island = -1,             // LCS only; -1 unknown
    bool Loading = false,
    string LatestMissionKey = "",// VCS only: GXT key of last passed story mission
    int MissionsPassed = -1,
    int PlayerControlLock = -1,  // LCS only: 0/-flags during cutscene/loading transitions
    string TitleRawHex = "",    // first 16 bytes at the title buffer (diagnostics)
    float PosX = float.NaN,
    float PosY = float.NaN,
    string Area = "",          // navig-zone name from position; "" = unknown/fallback
    IReadOnlyList<StatEntry>? Stats = null,
    float Health = float.NaN,  // LCS vitals (NaN = unavailable)
    float Armor = float.NaN,
    int Money = -1,
    int MoneyA = -1,           // money candidates by disc version (diagnostics)
    int MoneyB = -1,
    bool MenuOpen = false);    // VCS pause/save menu open (freezes presence like loading)

public interface IGameProfile
{
    string Key { get; }              // "lcs" | "vcs"
    string DiscId { get; }           // primary disc id this profile's addresses were verified on
    string DiscVersion { get; }      // DISC_VERSION from PARAM.SFO for that build
    string DisplayName { get; }
    string LargeImageKey { get; }    // Discord art asset key (uploaded in the portal)
    string LargeImageText { get; }
    string FallbackOnMissionText { get; }
    GameSnapshot Read(IMemoryReader mem);
    string StateText(GameSnapshot s);
    /// <summary>Current stats-page values available for the rotating stat view (may be &lt; 2).</summary>
    IReadOnlyList<StatEntry> ReadStats(IMemoryReader mem);
}

/// <summary>
/// GTA: Liberty City Stories — US ULUS10041 v1.05 addresses from NABN00B's LiveSplit
/// autosplitter (LiveSplit.PPSSPP.GTA-LCS.asl), the version those were verified on.
/// NOTE: v3.00 (Greatest Hits) is a different build; use the v1.05 disc for these offsets.
/// </summary>
public sealed class LcsProfile : IGameProfile
{
    public string Key => "lcs";
    public string DiscId => "ULUS10041";
    public string DiscVersion => "1.05";
    public string DisplayName => "Grand Theft Auto: Liberty City Stories";
    public string LargeImageKey => "lcs_cover";
    public string LargeImageText => "Grand Theft Auto: Liberty City Stories";
    public string FallbackOnMissionText => "In Mission";

    public const uint DefaultTitleStringAddress = 0x08B91310;   // char[64], only populated while title card shows
    public const uint DefaultOnMissionAddress = 0x09F6C4C0;     // MAIN.SCM global, 1 while on a mission (absolute SCM heap address — build/boot dependent!)
    public const uint IslandAddress = 0x08B5E354;
    public const uint MissionsPassedAddress = 0x08B5E1A8;
    public const uint MissionAttemptsAddress = 0x08B5E1A4;
    public const uint SeagullsSnipedAddress = 0x08B5E1FC;
    public const uint CompletionPointsAddress = 0x08B5E158; // float
    public const uint CurrentVehicleAddress = 0x08B5E114;   // pointer, 0 on foot
    // Player-ped pointer variables (from LCS cheat-table "pointers in real format"):
    // candidates tried in order, first sane position wins.
    public static readonly uint[] PedPointerCandidates = { 0x08B89A10, 0x08B83914, 0x08B83A14 };
    // Health/armor pointer variables from cheat tables: v1-2 MaxHP derefs
    // 0x08B83914, v3 derefs 0x08B83A14; fields ped+0x4B8 (hp), ped+0x4BC (armor) floats.
    public static readonly uint[] HealthPedPointerCandidates = { 0x08B83914, 0x08B83A14, 0x08B89A10 };
    public const uint MoneyAddressV1 = 0x08B89ACC; // cheat-table "real" money, v1-2
    public const uint MoneyAddressV3 = 0x08BDE5CC; // cheat-table "real" money, v3
    public const uint LoadingFlagAddress = 0x08B9289C;
    public const uint PlayerControlLockAddress = 0x08B89D26;

    private readonly uint _titleStringAddress;
    private readonly uint _onMissionAddress;
    private readonly bool _useAreaNames;
    private readonly uint? _moneyAddressOverride;
    private uint? _resolvedScriptSpacePtr;
    private uint? _resolvedOnMissionFlagPtr;
    private long _nextFinderTick;
    private uint _cachedScriptSpace;
    private uint _cachedOnMissionOffset;

    public LcsProfile(uint? titleStringAddress = null, uint? onMissionAddress = null, bool useAreaNames = true,
        uint? moneyAddress = null)
    {
        _titleStringAddress = titleStringAddress ?? DefaultTitleStringAddress;
        _onMissionAddress = onMissionAddress ?? DefaultOnMissionAddress;
        _useAreaNames = useAreaNames;
        _moneyAddressOverride = moneyAddress;
    }

    private static int SanitizeMoney(uint? raw) =>
        raw is { } v && v <= 100_000_000 ? (int)v : -1;

    /// <summary>Read health/armor floats via ped-pointer candidates + both money candidates.</summary>
    private (float Hp, float Armor, int Money, int MoneyA, int MoneyB) ReadVitals(IMemoryReader mem)
    {
        float hp = float.NaN, armor = float.NaN;
        foreach (var ptrAddr in HealthPedPointerCandidates)
        {
            if (mem.ReadU32(ptrAddr) is not { } ped ||
                !MemoryReaderExtensions.IsPlausiblePspPointer(ped)) continue;
            var b = mem.ReadBytes(unchecked(ped + 0x4B8), 8);
            if (b is null) continue;
            float h = BitConverter.ToSingle(b, 0);
            float a = BitConverter.ToSingle(b, 4);
            if (float.IsFinite(h) && float.IsFinite(a) && h >= 0 && h <= 1000 && a >= 0 && a <= 1000)
            {
                hp = h;
                armor = a;
                break;
            }
        }

        int moneyA = SanitizeMoney(mem.ReadU32(MoneyAddressV1));
        int moneyB = SanitizeMoney(mem.ReadU32(MoneyAddressV3));
        int money = _moneyAddressOverride is { } ov
            ? SanitizeMoney(mem.ReadU32(ov))
            : moneyA >= 0 ? moneyA : moneyB;
        return (hp, armor, money, moneyA, moneyB);
    }

    private static readonly Dictionary<int, string> Islands = new()
    {
        [1] = "Portland Island",
        [2] = "Staunton Island",
        [3] = "Shoreside Vale",
    };

    private void EnsureFinder(IMemoryReader mem)
    {
        if (_resolvedScriptSpacePtr is not null) return;
        long now = Environment.TickCount64;
        if (now < _nextFinderTick) return;
        _nextFinderTick = now + 5000;
        if (LcsScriptSpaceFinder.TryResolve(mem, out var scriptPtr, out var onMissionPtr))
        {
            _resolvedScriptSpacePtr = scriptPtr;
            _resolvedOnMissionFlagPtr = onMissionPtr;
        }
    }

    public GameSnapshot Read(IMemoryReader mem)
    {
        var titleBytes = mem.ReadBytes(_titleStringAddress, 64);

        int island = mem.ReadI32(IslandAddress) ?? -1;
        bool islandValid = island is >= 1 and <= 3;

        int onMission = mem.ReadI32(_onMissionAddress) ?? -1;
        if ((onMission is not (0 or 1) || !islandValid) && _onMissionAddress == DefaultOnMissionAddress)
        {
            // Absolute SCM-heap address missed $ONMISSION on this build (version/plugins):
            // resolve ScriptSpace indirectly, like CheatDevice Remastered does.
            EnsureFinder(mem);
            if (_resolvedScriptSpacePtr is { } scriptPtr && _resolvedOnMissionFlagPtr is { } flagPtr)
            {
                onMission = -1;
                if (mem.ReadU32(scriptPtr) is { } scriptSpace &&
                    mem.ReadU32(flagPtr) is { } offset &&
                    MemoryReaderExtensions.IsPlausiblePspPointer(scriptSpace) &&
                    offset > 0 && offset < 0x20000)
                {
                    _cachedScriptSpace = scriptSpace;
                    _cachedOnMissionOffset = offset;
                    uint flagAddr = unchecked(scriptSpace + offset);
                    if (MemoryReaderExtensions.IsPlausiblePspPointer(flagAddr) &&
                        mem.ReadU32(flagAddr) is { } flag && flag is 0 or 1)
                    {
                        onMission = (int)flag;
                    }
                }
            }
        }

        // Position is only trusted when the static island address reads sane (same
        // .bss map). On a mismatched build both are wrong together — suppressing
        // position prevents a random district being shown from garbage floats.
        (float X, float Y)? pos = null;
        if (islandValid)
        {
            foreach (var ptrAddr in PedPointerCandidates)
            {
                if (mem.ReadU32(ptrAddr) is { } ped && (pos = mem.ReadEntityPosition(ped)) is not null) break;
            }
            if (pos is null && mem.ReadU32(CurrentVehicleAddress) is { } vehicle)
                pos = mem.ReadEntityPosition(vehicle);
        }

        var stats = ReadStats(mem);
        var vitals = ReadVitals(mem);
        return new GameSnapshot(
            Title: titleBytes is null ? "" : MemoryReaderExtensions.DecodeStringBest(titleBytes),
            OnMission: onMission,
            Island: island,
            Loading: (mem.ReadU32(LoadingFlagAddress) ?? 0) != 0,
            MissionsPassed: mem.ReadI32(MissionsPassedAddress) ?? -1,
            PlayerControlLock: mem.ReadI32(PlayerControlLockAddress) ?? -1,
            TitleRawHex: titleBytes is null ? "" : Convert.ToHexString(titleBytes.AsSpan(0, Math.Min(16, titleBytes.Length))),
            PosX: pos?.X ?? float.NaN,
            PosY: pos?.Y ?? float.NaN,
            Area: _useAreaNames && pos is { } p ? ZoneTables.Lookup(ZoneTables.Lcs, p.X, p.Y) ?? "" : "",
            Stats: stats,
            Health: vitals.Hp,
            Armor: vitals.Armor,
            Money: vitals.Money,
            MoneyA: vitals.MoneyA,
            MoneyB: vitals.MoneyB);
    }

    public IReadOnlyList<StatEntry> ReadStats(IMemoryReader mem)
    {
        var list = new List<StatEntry>();
        if (mem.ReadI32(MissionsPassedAddress) is { } passed && passed >= 0 && passed <= 1000)
            list.Add(new("Missions Passed", passed.ToString()));
        if (mem.ReadI32(MissionAttemptsAddress) is { } attempts && attempts >= 0 && attempts <= 100000)
            list.Add(new("Mission Attempts", attempts.ToString()));
        if (mem.ReadI32(SeagullsSnipedAddress) is { } seagulls && seagulls >= 0 && seagulls <= 1000)
            list.Add(new("Seagulls Sniped", seagulls.ToString()));
        if (mem.ReadBytes(CompletionPointsAddress, 4) is { } cb)
        {
            float f = BitConverter.ToSingle(cb, 0);
            if (float.IsFinite(f) && f >= 0 && f <= 500)
            {
                string v = f % 1 == 0 ? ((int)f).ToString() : f.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new("Completion Points", v));
            }
        }
        // SCM globals relative to $ONMISSION (autosplitter map): Packages +4 bytes,
        // UniqueStunts +0x818, RampagesCompleted +0x1FF0 from the on-mission slot.
        if (_cachedScriptSpace != 0 && _cachedOnMissionOffset != 0)
        {
            uint onMissionAddr = unchecked(_cachedScriptSpace + _cachedOnMissionOffset);
            if (mem.ReadI32(unchecked(onMissionAddr + 4)) is { } pkg && pkg >= 0 && pkg <= 100)
                list.Add(new("Hidden Packages", $"{pkg}/100"));
            if (mem.ReadI32(unchecked(onMissionAddr + 0x818)) is { } stunts && stunts >= 0 && stunts <= 26)
                list.Add(new("Unique Stunts", $"{stunts}/26"));
            if (mem.ReadI32(unchecked(onMissionAddr + 0x1FF0)) is { } ramp && ramp >= 0 && ramp <= 20)
                list.Add(new("Rampages Passed", $"{ramp}/20"));
        }
        return list;
    }

    public string StateText(GameSnapshot s) =>
        Islands.TryGetValue(s.Island, out var name) ? name : "Liberty City";
}

/// <summary>
/// GTA: Vice City Stories — US ULUS10160 v1.03 addresses from VCSPC's public table
/// (Core/VCS/VCSAddresses.h, docs/VCS_ADDRESSES.md).
/// On-mission is SCM global 789 ($ONMISSION) inside the block pointed to by ScriptSpace.
/// The current-mission-title string buffer is NOT in that table; supply it via
/// appsettings.json VcsTitleStringAddress once found (see docs/addresses.md).
/// </summary>
public sealed class VcsProfile : IGameProfile
{
    public string Key => "vcs";
    public string DiscId => "ULUS10160";
    public string DiscVersion => "1.03";
    public string DisplayName => "Grand Theft Auto: Vice City Stories";
    public string LargeImageKey => "vcs_cover";
    public string LargeImageText => "Grand Theft Auto: Vice City Stories";
    public string FallbackOnMissionText => "In Mission";

    public const uint ScriptSpacePointerAddress = 0x08BAAB84; // gp-0x71dc, pointer to loaded SCM globals
    public const int GlobalOnMission = 789;                   // $ONMISSION
    public const uint LatestMissionKeyAddress = 0x08BB3D20;   // 8-byte GXT key, last story mission passed
    public const uint MissionsPassedAddress = 0x08BB3D28;
    public const uint HudObjectPointerAddress = 0x08BB3438;   // gp+0x16d8, CHud
    // Verified live on US v1.03: mission-title buffer inside CHud at this offset.
    // Used as fallback when no title source is configured (struct offsets are
    // build-fixed, unlike heap addresses).
    public const uint DefaultTitleHudOffset = 0x41A;
    public const uint PlayerBasePointerAddress = 0x08BC8170;  // VCSPC: player ped ptr; position at ped+0x30
    // Health/armor ped-pointer candidates: VCSPC PlayerBase var + cheat-table pplayer vars (US/EU).
    // Fields: hp ped+0x4E4, armor ped+0x4E8 (floats).
    public static readonly uint[] HealthPedPointerCandidates = { 0x08BC8170, 0x08BDE4B0, 0x08BDE870 };
    public const uint MoneyAddressUs = 0x08BDE55C; // cheat-table "real" money, US v1.03
    public const uint MoneyAddressEu = 0x08BDE920; // cheat-table "real" money, EU v1.02
    public const uint MenuPageAddress = 0x08BC911C; // s8: -1 closed, >=0 page showing

    private readonly uint? _titleStringAddress;
    private readonly uint? _titleHudOffset;
    private readonly uint? _titleHudPtrOffset;
    private readonly uint _titleHudPtrTextOffset;
    private readonly bool _useAreaNames;

    public VcsProfile(uint? titleStringAddress = null, uint? titleHudOffset = null,
        uint? titleHudPtrOffset = null, uint? titleHudPtrTextOffset = null, bool useAreaNames = true)
    {
        _titleStringAddress = titleStringAddress;
        _titleHudOffset = titleHudOffset;
        _titleHudPtrOffset = titleHudPtrOffset;
        _titleHudPtrTextOffset = titleHudPtrTextOffset ?? 0;
        _useAreaNames = useAreaNames;
    }

    private (string Title, string RawHex) ReadTitle(IMemoryReader mem)
    {
        byte[]? raw = null;
        if (_titleStringAddress is { } t)
        {
            raw = mem.ReadBytes(t, 256);
        }
        else if (mem.ReadU32(HudObjectPointerAddress) is { } hud &&
                 MemoryReaderExtensions.IsPlausiblePspPointer(hud))
        {
            if (_titleHudOffset is { } off)
            {
                raw = mem.ReadBytes(unchecked(hud + off), 256);
            }
            else if (_titleHudPtrOffset is { } ptrOff &&
                     mem.ReadU32(unchecked(hud + ptrOff)) is { } textPtr &&
                     MemoryReaderExtensions.IsPlausiblePspPointer(textPtr))
            {
                raw = mem.ReadBytes(unchecked(textPtr + _titleHudPtrTextOffset), 256);
            }
            else
            {
                // No configured source: built-in default for US v1.03.
                raw = mem.ReadBytes(unchecked(hud + DefaultTitleHudOffset), 256);
            }
        }
        if (raw is null) return ("", "");
        return (MemoryReaderExtensions.DecodeStringBest(raw),
                Convert.ToHexString(raw.AsSpan(0, Math.Min(16, raw.Length))));
    }

    public GameSnapshot Read(IMemoryReader mem)
    {
        int onMission = -1;
        if (mem.ReadU32(ScriptSpacePointerAddress) is { } scriptSpace && scriptSpace != 0)
        {
            onMission = mem.ReadI32(unchecked(scriptSpace + (uint)(GlobalOnMission * 4))) ?? -1;
        }

        string latestKey = "";
        if (mem.ReadBytes(LatestMissionKeyAddress, 8) is { } keyBytes)
        {
            latestKey = Encoding.ASCII.GetString(keyBytes).Trim('\0', ' ');
        }

        var (title, titleRawHex) = ReadTitle(mem);
        (float X, float Y)? pos = null;
        if (mem.ReadU32(PlayerBasePointerAddress) is { } ped)
            pos = mem.ReadEntityPosition(ped);

        float hp = float.NaN, armor = float.NaN;
        foreach (var ptrAddr in HealthPedPointerCandidates)
        {
            if (mem.ReadU32(ptrAddr) is not { } vitalsPed ||
                !MemoryReaderExtensions.IsPlausiblePspPointer(vitalsPed)) continue;
            var vb = mem.ReadBytes(unchecked(vitalsPed + 0x4E4), 8);
            if (vb is null) continue;
            float h = BitConverter.ToSingle(vb, 0);
            float a = BitConverter.ToSingle(vb, 4);
            if (float.IsFinite(h) && float.IsFinite(a) && h >= 0 && h <= 1000 && a >= 0 && a <= 1000)
            {
                hp = h;
                armor = a;
                break;
            }
        }
        static int SanitizeVcsMoney(uint? raw) => raw is { } v && v <= 100_000_000 ? (int)v : -1;
        int moneyA = SanitizeVcsMoney(mem.ReadU32(MoneyAddressUs));
        int moneyB = SanitizeVcsMoney(mem.ReadU32(MoneyAddressEu));
        int money = moneyA >= 0 ? moneyA : moneyB;
        bool menuOpen = mem.ReadBytes(MenuPageAddress, 1) is { } mb && (sbyte)mb[0] != -1;

        return new GameSnapshot(
            Title: title,
            OnMission: onMission,
            Island: -1,
            Loading: false,
            LatestMissionKey: latestKey,
            MissionsPassed: mem.ReadI32(MissionsPassedAddress) ?? -1,
            TitleRawHex: titleRawHex,
            PosX: pos?.X ?? float.NaN,
            PosY: pos?.Y ?? float.NaN,
            Area: _useAreaNames && pos is { } p ? ZoneTables.Lookup(ZoneTables.Vcs, p.X, p.Y) ?? "" : "",
            Stats: ReadStats(mem),
            Health: hp,
            Armor: armor,
            Money: money,
            MoneyA: moneyA,
            MoneyB: moneyB,
            MenuOpen: menuOpen);
    }

    public IReadOnlyList<StatEntry> ReadStats(IMemoryReader mem)
    {
        // VCS stats removed by request: no stat hunting, no configured counters.
        // Empty pool -> rotation never triggers for VCS (mission/location only).
        return Array.Empty<StatEntry>();
    }

    public string StateText(GameSnapshot s) => "Vice City";
}

public sealed record PresenceText(string Details, string State);

/// <summary>
/// Turns raw snapshots into stable presence text. The mission-title string is transient
/// (only present while the title card is on screen), so it is latched while on a mission
/// and cleared when the on-mission flag drops (mission passed / failed / aborted).
/// </summary>
public sealed class MissionStateMachine
{
    private string? _latchedTitle;
    private string? _candidateTitle;
    private int _candidateCount;
    private string? _bestTitle;
    private int _missionsPassedSeen = -1;
    private PresenceText? _last;
    private long _loadingSinceTick = -1;

    private readonly int _statRotationSeconds;
    private readonly bool _rotateDuringMissions;
    private readonly bool _rotateHealthDuringMissions;
    private readonly Random _rng;
    private readonly HashSet<string> _lastDrawnLabels = new();
    private (StatEntry First, StatEntry Second)? _currentPair;
    private bool _wasFreeroamBase;
    private long _episodeStartTick = -1;

    public MissionStateMachine(int statRotationSeconds = 15, bool rotateStatsDuringMissions = false,
        bool rotateHealthDuringMissions = true, Random? rng = null)
    {
        _statRotationSeconds = Math.Max(0, statRotationSeconds);
        _rotateDuringMissions = rotateStatsDuringMissions;
        _rotateHealthDuringMissions = rotateHealthDuringMissions;
        _rng = rng ?? new Random();
    }

    private static PresenceText? TryBuildHealthPresence(GameSnapshot s)
    {
        if (!float.IsFinite(s.Health) || !float.IsFinite(s.Armor) || s.Money < 0) return null;
        if (s.Health < 0 || s.Health > 1000 || s.Armor < 0 || s.Armor > 1000) return null;
        // LCS upgrade tiers: max health 100/125/150, max armor 100/150.
        float maxHp = s.Health > 125 ? 150 : s.Health > 100 ? 125 : 100;
        float maxArmor = s.Armor > 100 ? 150 : 100;
        int hpPct = Math.Clamp((int)Math.Round(s.Health / maxHp * 100), 0, 100);
        int arPct = Math.Clamp((int)Math.Round(s.Armor / maxArmor * 100), 0, 100);
        return new PresenceText(
            $"Health {hpPct}% · Armor {arPct}%",
            $"Money: ${s.Money.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)}");
    }

    public void Reset()
    {
        _latchedTitle = null;
        _candidateTitle = null;
        _candidateCount = 0;
        _bestTitle = null;
        _missionsPassedSeen = -1;
        _last = null;
        _loadingSinceTick = -1;
        _lastDrawnLabels.Clear();
        _currentPair = null;
        _wasFreeroamBase = false;
        _episodeStartTick = -1;
    }

    private static string StateFor(IGameProfile profile, GameSnapshot s) =>
        !string.IsNullOrEmpty(s.Area) ? s.Area : profile.StateText(s);

    private (StatEntry First, StatEntry Second) DrawPair(IReadOnlyList<StatEntry> pool)
    {
        var candidates = pool.Where(s => !_lastDrawnLabels.Contains(s.Label)).ToList();
        if (candidates.Count < 2) candidates = pool.ToList();
        for (int i = candidates.Count - 1; i > 0; i--)
        {
            int j = _rng.Next(i + 1);
            (candidates[i], candidates[j]) = (candidates[j], candidates[i]);
        }
        var pair = (candidates[0], candidates[1]);
        _lastDrawnLabels.Clear();
        _lastDrawnLabels.Add(pair.Item1.Label);
        _lastDrawnLabels.Add(pair.Item2.Label);
        return pair;
    }

    public PresenceText Update(IGameProfile profile, GameSnapshot s) =>
        Update(profile, s, Environment.TickCount64);

    public PresenceText Update(IGameProfile profile, GameSnapshot s, long nowMs)
    {
        // Freeze during loading screens so a save-load doesn't flicker the presence.
        // Failsafe: a wrong-version build can read loading=true forever — after 10 s
        // of continuous "loading" we stop trusting the flag and process normally.
        if (s.Loading && _last is not null)
        {
            if (_loadingSinceTick < 0) _loadingSinceTick = nowMs;
            if (nowMs - _loadingSinceTick <= 10_000) return _last;
        }
        else
        {
            _loadingSinceTick = -1;
        }

        // Pause/save menu open: freeze too. VCS pulses $ONMISSION=1 while the save
        // menu is up, which otherwise flashes "In Mission" for a few seconds.
        if (s.MenuOpen && _last is not null) return _last;

        // The title buffer can be caught mid-write by a 250 ms poll (e.g. just "S" of
        // "Slacker"). Only latch a title once the identical string is seen on two
        // consecutive polls, and never latch a 1-character title: Discord rejects
        // details shorter than 2 characters, which would freeze the presence until
        // the next mission. Title cards last seconds, so confirmation costs ~250 ms.
        var title = s.Title?.Trim() ?? "";
        if (title.Length >= 2 && title.All(c => c >= 32 && c < 127))
        {
            if (title == _candidateTitle) _candidateCount++;
            else { _candidateTitle = title; _candidateCount = 1; }
            if (_candidateCount >= 2) _latchedTitle = title;
            // Longest plausible title seen this episode: used only if the title card
            // ends before two identical polls could confirm (brief/alternating buffer).
            if (_bestTitle is null || title.Length > _bestTitle.Length) _bestTitle = title;
        }
        else
        {
            _candidateTitle = null;
            _candidateCount = 0;
        }

        // Mission-passed counter increments are an independent mission-end signal.
        // This matters on builds where the on-mission address reads garbage
        // (not 0/1): the counter still ends the latched mission correctly.
        bool justPassedMission = false;
        if (s.MissionsPassed >= 0)
        {
            if (_missionsPassedSeen >= 0 && s.MissionsPassed > _missionsPassedSeen)
            {
                _latchedTitle = null;
                _candidateTitle = null;
                _candidateCount = 0;
                _bestTitle = null;
                justPassedMission = title.Length == 0;
            }
            _missionsPassedSeen = s.MissionsPassed;
        }

        string details;
        if (_latchedTitle is { Length: >= 2 } && (title.Length > 0 || s.OnMission == 1))
        {
            details = _latchedTitle;
        }
        else if (_bestTitle is { Length: >= 2 } && title.Length == 0 && s.OnMission == 1)
        {
            details = _bestTitle;
        }
        else if (_bestTitle is { Length: >= 2 } && title.Length > 0 && s.OnMission is not (0 or 1))
        {
            // On-mission flag unreadable on this build (garbage value): a title
            // currently on screen is itself proof a mission just started.
            details = _bestTitle;
        }
        else if (s.OnMission == 1)
        {
            details = profile.FallbackOnMissionText;
        }
        else if (s.OnMission == 0)
        {
            _latchedTitle = null;
            _candidateTitle = null;
            _candidateCount = 0;
            _bestTitle = null;
            details = "Freeroam";
        }
        else if (justPassedMission)
        {
            details = "Freeroam";
        }
        else
        {
            // Unknown read (emulator hiccup): keep showing the last thing.
            _last ??= new PresenceText("Freeroam", StateFor(profile, s));
            return _last;
        }

        // --- Rotating views (time-sliced): slot0 base, slot1 stats, slot2 health/money ---
        // Stats slot is freeroam-only unless enabled for missions; health slot rotates
        // during missions too unless disabled. Episode (freeroam/mission) change restarts the cycle.
        bool isFreeroamBase = details == "Freeroam";
        if (isFreeroamBase != _wasFreeroamBase)
        {
            _episodeStartTick = nowMs;
            _currentPair = null;
        }
        _wasFreeroamBase = isFreeroamBase;
        if (_episodeStartTick < 0) _episodeStartTick = nowMs;

        if (_statRotationSeconds > 0)
        {
            long intervalMs = (long)_statRotationSeconds * 1000;
            long viewIndex = _episodeStartTick >= 0 ? (nowMs - _episodeStartTick) / intervalMs : 0;
            int slot = viewIndex >= 0 ? (int)(viewIndex % 3) : 0;

            if (slot == 1 && (_rotateDuringMissions || isFreeroamBase))
            {
                var pool = s.Stats ?? Array.Empty<StatEntry>();
                if (pool.Count >= 2)
                {
                    _currentPair ??= DrawPair(pool);
                    var pair = _currentPair.Value;
                    var rotResult = new PresenceText(
                        $"{pair.First.Label}: {pair.First.Value}",
                        $"{pair.Second.Label}: {pair.Second.Value}");
                    _last = rotResult;
                    return rotResult;
                }
            }
            else if (slot == 2 && (_rotateHealthDuringMissions || isFreeroamBase))
            {
                if (TryBuildHealthPresence(s) is { } healthResult)
                {
                    _currentPair = null;
                    _last = healthResult;
                    return healthResult;
                }
            }
            if (slot != 1) _currentPair = null;
        }

        var result = new PresenceText(details, StateFor(profile, s));
        _last = result;
        return result;
    }
}
