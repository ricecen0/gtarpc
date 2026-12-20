using System.Diagnostics;
using System.Text;

namespace GtaRpc;

/// <summary>
/// Guided discovery of the VCS mission-title string buffer (not in any public table).
/// Baselines the CHud object and a static .bss region in freeroam, then watches for
/// UTF-16LE strings that newly appear while a mission title card is shown. The user
/// picks the candidate matching the on-screen mission name; the choice is written to
/// appsettings.json (VcsTitleHudOffset for CHud hits, VcsTitleStringAddress for static).
/// Run with --find-vcs-title while PPSSPP is already running VCS in freeroam.
/// </summary>
public static class VcsTitleFinder
{
    private const int HudObjectSize = 0x2C40; // 11328 bytes (VCSPC)
    private const uint StaticBase = 0x08800000;
    private const int StaticLength = 0x01800000; // 24 MiB PSP user RAM

    internal sealed class Candidate
    {
        public required string Kind;          // "hud" | "hudptr" | "static"
        public required uint AddressOrOffset; // hud: offset in CHud; static: absolute PSP address
        public required string Text;
        public uint TextOffset; // hudptr only: offset from pointed-to address to the text
        public int MaxSeen;
        public bool Disappeared; // seen >=2 polls, then gone (live title-buffer signature)
    }

    /// <summary>All 59 VCS story mission names (canonical list for auto-matching).</summary>
    private static readonly string[] MissionNames =
    {
        "Soldier", "Cleaning House", "Conduct Unbecoming", "Cholo Victory", "Boomshine Blowout",
        "Truck Stop", "Marked Men", "Shakedown", "Fear the Repo", "Waking Up the Neighbors",
        "O, Brothel, Where Art Thou?", "Got Protection?", "When Funday Comes", "Takin' Out the White-Trash",
        "D.I.V.O.R.C.E.", "To Victor, the Spoils", "Jive Drive", "Hose the Hoes", "Robbing the Cradle",
        "Nice Package", "Balls", "Papi Don't Screech", "Havana Good Time", "The Audition",
        "Money for Nothing", "Caught as an Act", "Leap and Bound", "The Bum Deal", "Snitch Hitch",
        "From Zero to Hero", "Brawn of the Dead", "Blitzkrieg", "Accidents Will Happen",
        "The Mugshot Longshot", "Hostile Takeover", "Unfriendly Competition", "High Wire",
        "Turn on, Tune in, Bug out", "The Colonel's Coke", "Kill Phil", "Say Cheese",
        "Home's on the Range", "Purple Haze", "Kill Phil: Part 2", "Taking the Fall", "White Lies",
        "Where It Hurts Most", "Steal the Deal", "The Exchange", "Farewell to Arms", "Burning Bridges",
        "Blitzkrieg Strikes Again", "Lost and Found", "Domo Arigato Domestoboto", "So Long Schlong",
        "In the Air Tonight", "Light My Pyre", "Over the Top", "Last Stand",
    };

    private static string NormalizeName(string s) =>
        new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static readonly HashSet<string> NormalizedMissionNames =
        MissionNames.Select(NormalizeName).ToHashSet();

    public static bool IsKnownMissionName(string text) =>
        NormalizedMissionNames.Contains(NormalizeName(text.Trim()));

    private static int KindPriority(string kind) => kind switch
    {
        "hud" => 0,
        "hudptr" => 1,
        _ => 2,
    };

    /// <summary>
    /// Automatically choose the title-buffer candidate, or null if none is confident.
    /// Filters to short strings (mission names, not dialogue lines), prefers candidates
    /// that disappeared with the card, exact known mission names, then hud/hudptr kinds.
    /// </summary>
    internal static Candidate? SelectAutoCandidate(IReadOnlyList<Candidate> candidates)
    {
        var eligible = candidates
            .Where(c => c.MaxSeen >= 2 && c.Text.Trim().Length >= 3 && c.Text.Trim().Length <= 40)
            .ToList();
        if (eligible.Count == 0) return null;

        var known = eligible.Where(c => IsKnownMissionName(c.Text)).ToList();
        if (known.Count > 0)
        {
            var pool = known.Where(c => c.Disappeared).ToList();
            if (pool.Count == 0) pool = known;
            return pool
                .OrderBy(c => KindPriority(c.Kind))
                .ThenByDescending(c => c.MaxSeen)
                .First();
        }

        var top = eligible
            .OrderByDescending(c => c.Disappeared)
            .ThenBy(c => KindPriority(c.Kind))
            .ThenByDescending(c => c.MaxSeen)
            .First();
        return top.Disappeared && top.Kind != "static" ? top : null;
    }

    /// <summary>Extract runs of printable-ASCII UTF-16LE characters (len &gt;= 3) from a buffer.</summary>
    public static List<(int Offset, string Text)> ExtractUtf16Strings(byte[] buf)
    {
        var results = new List<(int, string)>();
        int i = 0;
        while (i + 1 < buf.Length)
        {
            char c = (char)(buf[i] | (buf[i + 1] << 8));
            if (c < 32 || c > 126) { i += 2; continue; }

            int start = i;
            var sb = new StringBuilder();
            while (i + 1 < buf.Length)
            {
                char ch = (char)(buf[i] | (buf[i + 1] << 8));
                if (ch < 32 || ch > 126) break;
                sb.Append(ch);
                i += 2;
            }
            // Require NUL termination (or buffer end) so fragments of longer
            // structures don't produce spurious short strings mid-word.
            bool terminated = i + 1 >= buf.Length || (buf[i] == 0 && buf[i + 1] == 0);
            if (sb.Length >= 3 && terminated)
                results.Add((start, sb.ToString()));
        }
        return results;
    }

    /// <summary>Extract runs of printable ASCII characters (len &gt;= 4), NUL-terminated.</summary>
    public static List<(int Offset, string Text)> ExtractAsciiStrings(byte[] buf)
    {
        var results = new List<(int, string)>();
        int i = 0;
        while (i < buf.Length)
        {
            byte b = buf[i];
            if (b < 32 || b > 126) { i++; continue; }
            int start = i;
            var sb = new StringBuilder();
            while (i < buf.Length && buf[i] >= 32 && buf[i] <= 126)
            {
                sb.Append((char)buf[i]);
                i++;
            }
            bool terminated = i >= buf.Length || buf[i] == 0;
            if (sb.Length >= 4 && terminated)
                results.Add((start, sb.ToString()));
        }
        return results;
    }

    /// <summary>
    /// Strings (UTF-16LE or ASCII) present in <paramref name="current"/> whose text
    /// differs from baseline at the same offset. Third tuple element is "u16"/"ascii".
    /// </summary>
    public static List<(int Offset, string Text, string EncodingKind)> NewStrings(byte[] baseline, byte[] current)
    {
        var results = new List<(int, string, string)>();

        var baseU16 = ExtractUtf16Strings(baseline).ToDictionary(x => x.Offset, x => x.Text);
        foreach (var x in ExtractUtf16Strings(current))
            if (!baseU16.TryGetValue(x.Offset, out var bt) || bt != x.Text)
                results.Add((x.Offset, x.Text, "u16"));

        var baseAscii = ExtractAsciiStrings(baseline).ToDictionary(x => x.Offset, x => x.Text);
        foreach (var x in ExtractAsciiStrings(current))
            if (!baseAscii.TryGetValue(x.Offset, out var bt2) || bt2 != x.Text)
                results.Add((x.Offset, x.Text, "ascii"));

        return results;
    }

    private static List<(int Offset, string Text, string EncodingKind)> DiffAgainst(
        Dictionary<int, string> baselineMap, List<(int Offset, string Text)> current, string encodingKind) =>
        current.Where(x => !baselineMap.TryGetValue(x.Offset, out var bt) || bt != x.Text)
               .Select(x => (x.Offset, x.Text, encodingKind))
               .ToList();

    public static int Run(PpssppMemoryReader reader, AppConfig config, string savePath)
    {
        Console.WriteLine("[find-vcs-title] Attaching to PPSSPP…");
        if (!reader.Attach(config.EnableSignatureFallback, Console.WriteLine) || !reader.RefreshBase())
        {
            Console.WriteLine("PPSSPP is not running. Launch PPSSPP first (with VCS loaded), then run --find-vcs-title.");
            return 2;
        }
        if (reader.GetEmulationState() == 0)
        {
            Console.WriteLine("No game is loaded in PPSSPP. Load VCS first, then run --find-vcs-title.");
            return 2;
        }

        var discIds = GameDetector.ScanDiscIdsFull(reader);
        var chosen = GameDetector.ChooseProfile(discIds, reader, "vcs");
        if (chosen != "vcs")
        {
            Console.WriteLine($"Detected game is '{chosen}', not VCS. Load Vice City Stories and retry.");
            return 3;
        }

        if (reader.ReadU32(VcsProfile.HudObjectPointerAddress) is not { } hudPtr ||
            !MemoryReaderExtensions.IsPlausiblePspPointer(hudPtr))
        {
            Console.WriteLine("Could not locate the CHud object — is VCS actually in gameplay (not a menu)?");
            return 3;
        }

        var baselineHud = reader.ReadBytes(hudPtr, HudObjectSize);
        var baselineStatic = reader.ReadBytes(StaticBase, StaticLength);
        if (baselineHud is null || baselineStatic is null)
        {
            Console.WriteLine("Failed to read baseline memory from PPSSPP.");
            return 3;
        }

        var hudU16Base = ExtractUtf16Strings(baselineHud).ToDictionary(x => x.Offset, x => x.Text);
        var hudAsciiBase = ExtractAsciiStrings(baselineHud).ToDictionary(x => x.Offset, x => x.Text);
        var staticU16Base = ExtractUtf16Strings(baselineStatic).ToDictionary(x => x.Offset, x => x.Text);
        var staticAsciiBase = ExtractAsciiStrings(baselineStatic).ToDictionary(x => x.Offset, x => x.Text);

        Console.WriteLine();
        Console.WriteLine("Baseline captured (CHud object + full user RAM), in freeroam.");
        Console.WriteLine("Now START A STORY MISSION in PPSSPP so its title card shows.");
        Console.WriteLine("Press ENTER here WHILE the mission name is still visible, then wait — scanning stops");
        Console.WriteLine("automatically once the card clears. Ctrl+C aborts.");
        Console.WriteLine("(Scanning for up to 90 seconds…)");
        Console.WriteLine();

        var stop = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Set(); };
        Console.CancelKeyPress += handler;
        try
        {
            var everSeen = new Dictionary<string, Candidate>();
            var currentStreak = new Dictionary<string, int>();
            var sw = Stopwatch.StartNew();
            bool done = false;
            bool cardPhase = false;
            bool cardCleared = false;
            var cardKeys = new HashSet<string>();

            while (!done && !stop.IsSet && sw.Elapsed.TotalSeconds < 90)
            {

                if (!reader.RefreshBase()) { stop.Wait(200); continue; }
                // CHud may move across loads; re-read pointer each poll.
                if (reader.ReadU32(VcsProfile.HudObjectPointerAddress) is not { } hudNow ||
                    !MemoryReaderExtensions.IsPlausiblePspPointer(hudNow))
                {
                    stop.Wait(200);
                    continue;
                }
                if (hudNow != hudPtr)
                {
                    hudPtr = hudNow;
                    baselineHud = reader.ReadBytes(hudPtr, HudObjectSize) ?? baselineHud;
                    hudU16Base = ExtractUtf16Strings(baselineHud).ToDictionary(x => x.Offset, x => x.Text);
                    hudAsciiBase = ExtractAsciiStrings(baselineHud).ToDictionary(x => x.Offset, x => x.Text);
                    Console.WriteLine("[find-vcs-title] CHud moved; baseline refreshed.");
                }

                var hud = reader.ReadBytes(hudPtr, HudObjectSize);
                var stat = reader.ReadBytes(StaticBase, StaticLength);
                var present = new Dictionary<string, Candidate>();

                if (hud is not null)
                {
                    foreach (var (off, text, _) in DiffAgainst(hudU16Base, ExtractUtf16Strings(hud), "u16"))
                        present[$"hud:{off}"] = new Candidate { Kind = "hud", AddressOrOffset = (uint)off, Text = text };
                    foreach (var (off, text, _) in DiffAgainst(hudAsciiBase, ExtractAsciiStrings(hud), "ascii"))
                        present[$"hud:{off}"] = new Candidate { Kind = "hud", AddressOrOffset = (uint)off, Text = text };

                    // Pointer fields that changed: dereference and look for title text
                    // (covers GXT-entry-pointer style buffers like the help source).
                    for (int off = 0; off + 4 <= hud.Length && off + 4 <= baselineHud.Length; off += 4)
                    {
                        uint cur = BitConverter.ToUInt32(hud, off);
                        uint bas = BitConverter.ToUInt32(baselineHud, off);
                        if (cur == bas || !MemoryReaderExtensions.IsPlausiblePspPointer(cur)) continue;
                        var pointed = reader.ReadBytes(cur, 160);
                        if (pointed is null) continue;
                        foreach (uint textOff in new uint[] { 0, 4, 8, 12, 16 })
                        {
                            if (textOff >= pointed.Length) continue;
                            var decoded = MemoryReaderExtensions.DecodeStringBest(pointed[(int)textOff..]);
                            if (decoded.Length >= 3 && decoded.All(c => c >= 32 && c < 127))
                            {
                                present[$"hudptr:{off}:{textOff}"] = new Candidate
                                {
                                    Kind = "hudptr",
                                    AddressOrOffset = (uint)off,
                                    Text = decoded,
                                    TextOffset = textOff,
                                };
                            }
                        }
                    }
                }
                if (stat is not null)
                {
                    foreach (var (off, text, _) in DiffAgainst(staticU16Base, ExtractUtf16Strings(stat), "u16"))
                        present[$"static:{StaticBase + (uint)off}"] = new Candidate { Kind = "static", AddressOrOffset = StaticBase + (uint)off, Text = text };
                    foreach (var (off, text, _) in DiffAgainst(staticAsciiBase, ExtractAsciiStrings(stat), "ascii"))
                        present[$"static:{StaticBase + (uint)off}"] = new Candidate { Kind = "static", AddressOrOffset = StaticBase + (uint)off, Text = text };
                }

                foreach (var (key, cand) in present)
                {
                    currentStreak[key] = currentStreak.TryGetValue(key, out var n) && everSeen.TryGetValue(key, out var prev) && prev.Text == cand.Text
                        ? n + 1
                        : 1;
                    if (!everSeen.TryGetValue(key, out var tracked) || tracked.Text != cand.Text)
                    {
                        tracked = new Candidate { Kind = cand.Kind, AddressOrOffset = cand.AddressOrOffset, Text = cand.Text, TextOffset = cand.TextOffset };
                        everSeen[key] = tracked;
                    }
                    tracked.MaxSeen = Math.Max(tracked.MaxSeen, currentStreak[key]);
                }
                foreach (var key in currentStreak.Keys.ToList())
                    if (!present.ContainsKey(key)) currentStreak.Remove(key);

                // Live-buffer signature: seen at least twice, then gone.
                foreach (var (key, tracked) in everSeen)
                    if (!present.ContainsKey(key) && tracked.MaxSeen >= 2)
                        tracked.Disappeared = true;

                // Two-phase capture: ENTER marks the card while it is up; scanning then
                // continues until every marked candidate disappears. Candidates that
                // clear with the card are the live title buffer; GXT-pool copies and
                // persistent objective texts survive it and are filtered out below.
                bool enterPressed = false;
                try
                {
                    if (Console.KeyAvailable && Console.ReadKey(intercept: true).Key == ConsoleKey.Enter)
                        enterPressed = true;
                }
                catch { /* redirected console: fall through to the 90 s timeout */ }

                if (!cardPhase && enterPressed)
                {
                    cardPhase = true;
                    cardKeys = new HashSet<string>(present.Keys);
                    Console.WriteLine("[find-vcs-title] Title card marked — watching for it to clear…");
                }
                else if (cardPhase && cardKeys.Count > 0 && cardKeys.All(k => !present.ContainsKey(k)))
                {
                    cardCleared = true;
                    break;
                }

                stop.Wait(100);
            }

            if (stop.IsSet)
            {
                Console.WriteLine("[find-vcs-title] Aborted.");
                return 1;
            }

            string WhereOf(Candidate c) => c.Kind switch
            {
                "hud" => $"CHud+0x{c.AddressOrOffset:X}",
                "hudptr" => $"CHud+0x{c.AddressOrOffset:X} -> *ptr+0x{c.TextOffset:X}",
                _ => $"0x{c.AddressOrOffset:X}",
            };

            void SaveCandidate(Candidate chosenCand)
            {
                config.VcsTitleStringAddress = null;
                config.VcsTitleHudOffset = null;
                config.VcsTitleHudPtrOffset = null;
                config.VcsTitleHudPtrTextOffset = null;
                switch (chosenCand.Kind)
                {
                    case "hud":
                        config.VcsTitleHudOffset = $"0x{chosenCand.AddressOrOffset:X}";
                        break;
                    case "hudptr":
                        config.VcsTitleHudPtrOffset = $"0x{chosenCand.AddressOrOffset:X}";
                        config.VcsTitleHudPtrTextOffset = $"0x{chosenCand.TextOffset:X}";
                        break;
                    default:
                        config.VcsTitleStringAddress = $"0x{chosenCand.AddressOrOffset:X}";
                        break;
                }
                config.SaveTo(savePath);
                Console.WriteLine();
                Console.WriteLine($"Saved to {savePath}: \"{chosenCand.Text}\"");
                Console.WriteLine("Restart GtaRpc normally (PPSSPP first) — VCS should now show real mission names.");
            }

            // Rank short candidates: disappeared-with-card first (live buffer signature),
            // then exact known mission names, then hud/hudptr kinds. Long dialogue
            // subtitle lines (>40 chars) are excluded — they bury the title buffer
            // when ranked purely by persistence.
            var ranked = everSeen.Values
                .Where(c => c.MaxSeen >= 2 && c.Text.Trim().Length <= 40)
                .OrderByDescending(c => c.Disappeared)
                .ThenByDescending(c => IsKnownMissionName(c.Text))
                .ThenBy(c => KindPriority(c.Kind))
                .ThenByDescending(c => c.MaxSeen)
                .ThenByDescending(c => c.Text.Length)
                .Take(15)
                .ToList();

            if (cardCleared)
                Console.WriteLine("(Title card cleared — live-buffer candidates (disappeared) are ranked first.)");

            if (ranked.Count == 0)
            {
                Console.WriteLine("No short new strings were observed. Try again: baseline must be taken in freeroam, " +
                                  "and the mission title card must actually show while scanning.");
                return 4;
            }

            var auto = SelectAutoCandidate(everSeen.Values.ToList());
            if (auto is not null)
            {
                Console.WriteLine();
                Console.WriteLine($"Auto-detected mission-title buffer: [{WhereOf(auto)}] \"{auto.Text}\" — assigning automatically.");
                SaveCandidate(auto);
                return 0;
            }

            Console.WriteLine();
            Console.WriteLine("Candidate strings that appeared while the title card was up (disappeared = cleared with the card):");
            for (int i = 0; i < ranked.Count; i++)
            {
                var c = ranked[i];
                Console.WriteLine($"  {i + 1,2}. [{WhereOf(c)}] \"{c.Text}\"  (seen {c.MaxSeen} polls, disappeared={c.Disappeared})");
            }
            Console.Write($"Pick the number matching the mission name you saw (0 to cancel): ");
            var input = Console.ReadLine();
            if (!int.TryParse(input, out int pick) || pick < 1 || pick > ranked.Count)
            {
                Console.WriteLine("Cancelled; nothing written.");
                return 1;
            }

            SaveCandidate(ranked[pick - 1]);
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
}
