namespace GtaRpc;

/// <summary>
/// Navig-zone rectangles (name, minX, minY, maxX, maxY) in original game coordinates.
/// First match wins, so smaller/child zones are listed before their parents.
/// VCS rectangles are adapted from GTA VC's navig.zon (same world frame/extent);
/// LCS rectangles are from GTA III's gta3.zon (LCS reuses that map frame).
/// These are approximations for the Stories remixes of the maps — snapshot logs
/// include raw player position so boundaries can be calibrated against real play.
/// </summary>
public sealed record ZoneRect(string Name, float MinX, float MinY, float MaxX, float MaxY)
{
    public bool Contains(float x, float y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

public static class ZoneTables
{
    public static string? Lookup(IReadOnlyList<ZoneRect> table, float x, float y)
    {
        foreach (var z in table)
            if (z.Contains(x, y)) return z.Name;
        return null;
    }

    // LCS (from GTA III gta3.zon, original coordinates). Whole-island fallback zones
    // omitted — the island variable already provides those names.
    public static readonly ZoneRect[] Lcs =
    {
        new("Callahan Bridge", 617.442f, -958.347f, 1065.44f, -908.347f),
        new("Callahan Point", 751.68f, -1178.22f, 1065.68f, -958.725f),
        new("Atlantic Quays", 1065.88f, -1251.55f, 1501.88f, -1069.93f),
        new("Portland Harbor", 1363.68f, -1069.65f, 1815.68f, -613.646f),
        new("Trenton", 1065.88f, -1069.85f, 1363.38f, -742.054f),
        new("Chinatown", 745.421f, -908.289f, 1065.42f, -463.69f),
        new("Red Light District", 745.378f, -463.616f, 1065.38f, -282.616f),
        new("Hepburn Heights", 745.421f, -282.4f, 1065.42f, -78.7699f),
        new("Saint Mark's", 1065.9f, -512.324f, 1388.9f, -78.324f),
        new("Harwood", 745.979f, -78.1778f, 1388.98f, 322.676f),
        new("Portland Beach", 1389.37f, -613.467f, 1797.6f, 199.628f),
        new("Rockford", 1136.09f, -609.976f, 1182.09f, -521.167f), // small child zone in Portland View
        new("Portland View", 1066.1f, -741.806f, 1363.6f, -512.806f),
        new("Callahan Bridge", 444.768f, -958.298f, 614.878f, -908.298f),
        new("Fort Staunton", 239.878f, -411.617f, 614.322f, -61.6167f),
        new("Aspatria", -225.764f, -412.604f, 116.236f, 160.496f),
        new("Torrington", 199.766f, -1672.42f, 577.766f, -1059.93f),
        new("Bedford Point", -224.438f, -1672.05f, 199.562f, -1004.45f),
        new("Newport", 200.107f, -1059.19f, 615.107f, -412.193f),
        new("Belleville Park", -121.567f, -1003.07f, 199.271f, -413.068f),
        new("Liberty Campus", 117.268f, -411.622f, 239.268f, -61.6218f),
        new("Rockford", 117.236f, -61.1105f, 615.236f, 268.889f),
        new("Francis Intl. Airport", -1632.97f, -1344.71f, -468.629f, -268.443f),
        new("Wichita Gardens", -811.835f, -268.074f, -371.041f, 92.7263f),
        new("Cedar Grove", -867.229f, 93.3882f, -266.914f, 650.058f),
        new("Pike Creek", -1407.57f, -267.966f, -812.306f, 92.7559f),
        new("Cochrane Dam", -1394.5f, 93.4441f, -867.52f, 704.544f),
        new("Cochrane Dam", -1238.59f, 306.841f, -910.445f, 504.646f),
    };

    // VCS (adapted from GTA VC navig.zon — same world frame; VCS-specific label
    // adjustments: the VC airport rect is split into Fort Baxter (north) and
    // Escobar International (south) as in the VCS map).
    public static readonly ZoneRect[] Vcs =
    {
        new("Junkyard", -1396.76f, -42.9113f, -1208.21f, 230.39f), // type 1: priority over airport
        new("Downtown", -1613.03f, 413.128f, -213.73f, 1677.32f),
        new("Vice Point", 163.656f, -351.153f, 1246.03f, 1398.85f),
        new("Washington Beach", -103.97f, -930.526f, 1246.03f, -351.153f),
        new("Ocean Beach", -253.206f, -1805.37f, 1254.9f, -930.526f),
        new("Fort Baxter Air Base", -1888.21f, -800f, -1208.21f, 230.39f),
        new("Escobar International", -1888.21f, -1779.61f, -1208.21f, -800f),
        new("Starfish Island", -748.206f, -818.266f, -104.505f, -241.467f),
        new("Prawn Island", -213.73f, 797.605f, 163.656f, 1243.47f),
        new("Leaf Links", -213.73f, -241.429f, 163.656f, 797.605f),
        new("Viceport", -1208.21f, -1779.61f, -253.206f, -898.738f),
        new("Little Havana", -1208.21f, -898.738f, -748.206f, -241.467f),
        new("Little Haiti", -1208.21f, -241.467f, -578.289f, 412.66f),
    };
}
