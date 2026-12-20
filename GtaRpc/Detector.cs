using System.Text;

namespace GtaRpc;

/// <summary>
/// Identifies which game is running, without relying on the PPSSPP window title.
/// Primary: scan PSP RAM for the disc-ID string (ULUS10041 / ULUS10160 / ...).
/// Fallback: per-profile fingerprint scoring, then the configured default game.
/// </summary>
public static class GameDetector
{
    private static readonly Dictionary<string, string> DiscIdToProfile = new()
    {
        ["ULUS10041"] = "lcs",
        ["ULES00151"] = "lcs", // EU LCS (addresses are the US v1.05 set — unverified there)
        ["ULES00182"] = "lcs",
        ["ULUS10160"] = "vcs",
        ["ULES00502"] = "vcs", // EU VCS (addresses are the US v1.03 set — unverified there)
        ["ULES00503"] = "vcs",
    };

    /// <summary>Scan the given PSP ranges for disc-ID strings. Unreadable chunks are skipped.</summary>
    public static HashSet<string> ScanDiscIds(
        IMemoryReader mem,
        IEnumerable<(uint Start, uint Length)> ranges,
        int chunkSize = 1 << 20)
    {
        var found = new HashSet<string>();
        var needles = DiscIdToProfile.Keys
            .Select(id => (Id: id, Bytes: Encoding.ASCII.GetBytes(id)))
            .ToList();

        foreach (var (start, length) in ranges)
        {
            byte[] carry = Array.Empty<byte>();
            uint pos = start;
            uint end = start + length;
            while (pos < end)
            {
                int want = (int)Math.Min((uint)chunkSize, end - pos);
                var chunk = new byte[want];
                if (mem.TryReadPspBytes(pos, chunk))
                {
                    var hay = carry.Length == 0 ? chunk : carry.Concat(chunk).ToArray();
                    foreach (var (id, bytes) in needles)
                    {
                        if (found.Contains(id)) continue;
                        if (IndexOf(hay, bytes) >= 0) found.Add(id);
                    }
                    int keep = Math.Max(0, needles.Max(n => n.Bytes.Length) - 1);
                    carry = want >= keep ? chunk[^keep..] : chunk;
                }
                else
                {
                    carry = Array.Empty<byte>();
                }
                pos += (uint)want;
            }
        }
        return found;
    }

    /// <summary>Full PSP RAM scan used on the real reader (kernel + user RAM, 32 MiB).</summary>
    public static HashSet<string> ScanDiscIdsFull(IMemoryReader mem) =>
        ScanDiscIds(mem, new[] { (0x08000000u, 0x02000000u) });

    public static int IndexOf(ReadOnlySpan<byte> haystack, ReadOnlySpan<byte> needle)
    {
        if (needle.Length == 0 || haystack.Length < needle.Length) return -1;
        for (int i = 0; i <= haystack.Length - needle.Length; i++)
        {
            if (haystack[i..].StartsWith(needle)) return i;
        }
        return -1;
    }

    /// <summary>
    /// 0..n plausibility score that <paramref name="profile"/> matches the running game.
    /// Deliberately weighted toward signals that are improbable in the other game's
    /// memory (the other game's .bss is full of zero/small words that score cheaply
    /// under naive checks — that asymmetry caused misdetection during game boot).
    /// </summary>
    public static int FingerprintScore(string profileKey, IMemoryReader mem)
    {
        try
        {
            if (profileKey == "lcs")
            {
                int score = 0;
                if (mem.ReadI32(LcsProfile.IslandAddress) is >= 1 and <= 3) score += 2;
                if (mem.ReadU32(LcsProfile.PlayerControlLockAddress) is 32 or 160) score += 1;
                if (mem.ReadU32(LcsProfile.CurrentVehicleAddress) is { } vehicle)
                {
                    if (vehicle == 0) score += 1;
                    else if (MemoryReaderExtensions.IsPlausiblePspPointer(vehicle) &&
                             mem.ReadI32(unchecked(vehicle + 0x58)) is > 0 and < 500) score += 2;
                }
                if (mem.ReadI32(LcsProfile.MissionsPassedAddress) is >= 1 and <= 1000) score += 1;
                if (mem.ReadBytes(LcsProfile.CompletionPointsAddress, 4) is { } cb &&
                    BitConverter.ToSingle(cb, 0) is var f && f >= 0 && f <= 200) score += 1;
                return score;
            }
            else
            {
                int score = 0;
                if (mem.ReadU32(VcsProfile.ScriptSpacePointerAddress) is { } ptr &&
                    MemoryReaderExtensions.IsPlausiblePspPointer(ptr))
                {
                    score += 2;
                    var onMission = mem.ReadI32(unchecked(ptr + (uint)(VcsProfile.GlobalOnMission * 4)));
                    if (onMission is 0 or 1) score += 3;
                }
                if (mem.ReadBytes(VcsProfile.LatestMissionKeyAddress, 8) is { } kb)
                {
                    var key = Encoding.ASCII.GetString(kb).Trim('\0', ' ');
                    if (key.Length >= 3 && key.All(c => c is >= 'A' and <= 'Z' or >= '0' and <= '9' or '_'))
                        score += 1;
                }
                if (mem.ReadI32(VcsProfile.MissionsPassedAddress) is >= 1 and <= 1000) score += 1;
                return score;
            }
        }
        catch { return 0; }
    }

    /// <summary>
    /// Strong, hard-to-fake signal that the profile's game is the one running:
    /// LCS = sane island + (on foot or a vehicle with a sane model);
    /// VCS = ScriptSpace pointer resolves to a 0/1 $ONMISSION.
    /// Used to gate boot detection so a decision isn't taken mid-load.
    /// </summary>
    public static bool HasStrongSignal(string profileKey, IMemoryReader mem)
    {
        try
        {
            if (profileKey == "lcs")
            {
                if (mem.ReadI32(LcsProfile.IslandAddress) is not (>= 1 and <= 3)) return false;
                if (mem.ReadU32(LcsProfile.CurrentVehicleAddress) is not { } vehicle) return false;
                if (vehicle == 0) return true;
                return MemoryReaderExtensions.IsPlausiblePspPointer(vehicle) &&
                       mem.ReadI32(unchecked(vehicle + 0x58)) is > 0 and < 500;
            }
            else
            {
                if (mem.ReadU32(VcsProfile.ScriptSpacePointerAddress) is not { } ptr ||
                    !MemoryReaderExtensions.IsPlausiblePspPointer(ptr)) return false;
                var onMission = mem.ReadI32(unchecked(ptr + (uint)(VcsProfile.GlobalOnMission * 4)));
                return onMission is 0 or 1;
            }
        }
        catch { return false; }
    }

    /// <summary>Distinct profile keys ("lcs"/"vcs") implied by a set of found disc IDs.</summary>
    public static List<string> DistinctProfiles(IEnumerable<string> discIds) =>
        discIds.Where(id => DiscIdToProfile.ContainsKey(id))
               .Select(id => DiscIdToProfile[id])
               .Distinct()
               .ToList();

    /// <summary>
    /// Choose "lcs"/"vcs": single disc-ID hit wins; multiple hits (stale strings from a
    /// previous game) are tie-broken by fingerprint; otherwise fingerprint, then default.
    /// </summary>
    public static string ChooseProfile(
        HashSet<string> discIds,
        IMemoryReader mem,
        string defaultGame,
        Action<string>? log = null)
    {
        var fromScan = discIds
            .Where(id => DiscIdToProfile.TryGetValue(id, out var k))
            .Select(id => DiscIdToProfile[id])
            .Distinct()
            .ToList();

        if (fromScan.Count == 1)
        {
            log?.Invoke($"Disc-ID scan detected {string.Join(",", discIds)} -> {fromScan[0]}");
            return fromScan[0];
        }

        int lcsScore = FingerprintScore("lcs", mem);
        int vcsScore = FingerprintScore("vcs", mem);
        log?.Invoke($"Detection: discIds=[{string.Join(",", discIds)}] fingerprint lcs={lcsScore} vcs={vcsScore}");

        if (fromScan.Count > 1)
            return lcsScore >= vcsScore ? "lcs" : "vcs";
        if (lcsScore != vcsScore)
            return lcsScore > vcsScore ? "lcs" : "vcs";
        return defaultGame == "vcs" ? "vcs" : "lcs";
    }
}
