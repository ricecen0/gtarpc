using System.Text.Json;

namespace GtaRpc;

/// <summary>User configuration (appsettings.json next to the exe or in the working directory).</summary>
public sealed class AppConfig
{
    public string LcsApplicationId { get; set; } = "1583707506855907460";
    public string VcsApplicationId { get; set; } = "1583707729032126578";

    /// <summary>Used only when disc-ID scan and fingerprinting both fail: "lcs" or "vcs".</summary>
    public string DefaultGame { get; set; } = "lcs";

    /// <summary>
    /// Main poll interval. Keep at 100 ms or below: the LCS mission-title buffer is
    /// only populated briefly at mission start, and slow polling misses it entirely.
    /// </summary>
    public int PollMs { get; set; } = 50;

    /// <summary>Show district/area name (from player position + zone lookup) as the
    /// presence State. Set false to show only island (LCS) / "Vice City" (VCS).</summary>
    public bool UseAreaNames { get; set; } = true;

    /// <summary>Seconds per view before presence rotates between mission/location view
    /// and a random-stat view. 0 disables rotation.</summary>
    public int StatRotationSeconds { get; set; } = 15;

    /// <summary>If false (default), stats only rotate in while freeroaming (mission name stays pinned).</summary>
    public bool RotateStatsDuringMissions { get; set; } = false;

    /// <summary>Health/armor/money view rotates in even during missions (default true).</summary>
    public bool RotateHealthDuringMissions { get; set; } = true;

    /// <summary>Optional LCS money address override (hex). When null, the v1‑2 cheat‑table
    /// address is tried first, then the v3 address (both logged in snapshot lines).</summary>
    public string? LcsMoneyAddress { get; set; }

    /// <summary>Fallback PSP base discovery if the WM_USER window messages are unavailable.</summary>
    public bool EnableSignatureFallback { get; set; } = true;

    /// <summary>
    /// If true (default), GtaRpc exits at startup when PPSSPP is not already running,
    /// telling the user to launch PPSSPP first. The --wait flag overrides this.
    /// </summary>
    public bool RequirePpssppAtStartup { get; set; } = true;

    /// <summary>Seconds to wait for PPSSPP to appear at startup before exiting (race tolerance).</summary>
    public int StartupGraceSeconds { get; set; } = 3;

    /// <summary>
    /// Optional PSP address (e.g. "0x08B12340") of the VCS current-mission-title string buffer.
    /// The public VCSPC table for ULUS10160 does not include this buffer, so until it is found
    /// (see docs/addresses.md) VCS presence shows on-mission state via $ONMISSION instead.
    /// </summary>
    public string? VcsTitleStringAddress { get; set; }

    /// <summary>Optional byte offset of the VCS mission-title buffer inside the CHud
    /// object (hex string, e.g. "0x243C"). Preferred over an absolute address when the
    /// buffer lives in the heap CHud object. Found via --find-vcs-title.</summary>
    public string? VcsTitleHudOffset { get; set; }

    /// <summary>Optional byte offset inside CHud of a POINTER to the VCS title text
    /// (hex string), plus optional text offset from the pointed-to address
    /// (default 0). Found via --find-vcs-title hudptr candidates.</summary>
    public string? VcsTitleHudPtrOffset { get; set; }
    public string? VcsTitleHudPtrTextOffset { get; set; }

    /// <summary>Optional PSP-address overrides for LCS (hex strings, e.g. "0x08B91310").
    /// Needed when the v1.05 addresses don't match your disc build (e.g. v3.00) —
    /// see docs/addresses.md for how to hunt them in Cheat Engine.</summary>
    public string? LcsTitleStringAddress { get; set; }
    public string? LcsOnMissionAddress { get; set; }

    public string ApplicationIdFor(string profileKey) =>
        profileKey == "vcs" ? VcsApplicationId : LcsApplicationId;

    public uint? ParsedVcsTitleAddress() => ParseHexAddress(VcsTitleStringAddress);
    public uint? ParsedVcsTitleHudOffset() => ParseHexAddress(VcsTitleHudOffset);
    public uint? ParsedVcsTitleHudPtrOffset() => ParseHexAddress(VcsTitleHudPtrOffset);
    public uint? ParsedVcsTitleHudPtrTextOffset() => ParseHexAddress(VcsTitleHudPtrTextOffset);
    public uint? ParsedLcsTitleAddress() => ParseHexAddress(LcsTitleStringAddress);
    public uint? ParsedLcsOnMissionAddress() => ParseHexAddress(LcsOnMissionAddress);
    public uint? ParsedLcsMoneyAddress() => ParseHexAddress(LcsMoneyAddress);


    public static uint? ParseHexAddress(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            s = s[2..];
        return uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : null;
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    /// <returns>Loaded config; <paramref name="loadedPath"/> is the file used, or null if defaults were used.</returns>
    public static AppConfig Load(string? explicitPath, out string? loadedPath)
    {
        var candidates = new List<string?> { explicitPath };
        if (explicitPath is null)
        {
            candidates.Add(Path.Combine(Directory.GetCurrentDirectory(), "appsettings.json"));
            candidates.Add(Path.Combine(AppContext.BaseDirectory, "appsettings.json"));
        }

        foreach (var path in candidates)
        {
            if (path is not null && File.Exists(path))
            {
                try
                {
                    var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(path), JsonOptions) ?? new AppConfig();
                    loadedPath = path;
                    return cfg;
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[config] Failed to parse {path}: {ex.Message}. Using defaults.");
                }
            }
        }

        loadedPath = null;
        return new AppConfig();
    }

    public void SaveTo(string path)
    {
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
