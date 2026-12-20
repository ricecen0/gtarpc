using System.Diagnostics;

namespace GtaRpc;

/// <summary>
/// Guided discovery of the LCS mission-title buffer on builds other than US v1.05
/// (whose static address 0x08B91310 is in the profile defaults). Same approach as
/// the VCS title finder: baseline user RAM in freeroam, watch for UTF-16LE/ASCII
/// strings that newly appear while a mission title card shows, prefer candidates
/// that disappear with the card / match a known mission name, save the winner as
/// LcsTitleStringAddress in appsettings.json.
/// Run with --find-lcs-titles while PPSSPP is already running LCS in freeroam.
/// </summary>
public static class LcsTitleFinder
{
    private const uint RamBase = 0x08800000;
    private const int RamLength = 0x01800000; // 24 MiB PSP user RAM

    internal static readonly string[] MissionNames =
    {
        "Home Sweet Home", "Slacker", "Dealing Revenge", "Snuff", "Smash and Grab", "Hot Wheels",
        "Bone Voyeur!", "Don in 60 Seconds", "A Volatile Situation", "Blow Up 'Dolls'",
        "Snappy Dresser", "Big Rumble in Little China", "Grease Sucho", "Dead Meat", "No Son of Mine",
        "The Offer", "Ho Selecta!", "Frighteners", "Rollercoaster Ride", "Shop 'til You Strop",
        "Taken for a Ride", "Booby Prize", "Biker Heat", "Overdose of Trouble", "Contra-Banned",
        "Salvatore's Salvation", "The Guns of Leone", "Calm Before the Storm", "The Made Man",
        "The Portland Chainsaw Masquerade", "Sindacco Sabotage", "The Trouble With Triads",
        "Driving Mr. Leone", "A Walk in the Park", "Making Toni", "The Morgue Party Candidate",
        "Steering the Vote", "Cam-Pain", "Friggin' the Riggin'", "Love & Bullets", "Counterfeit Count",
        "Caught in the Act", "Search and Rescue", "Taking the Peace", "Shoot the Messenger",
        "Sayonara Sindaccos", "The Whole 9 Yardies", "Crazy '69'", "Night of the Livid Dreads",
        "Munitions Dump", "L.C. Confidential", "The Passion of the Heist", "Karmageddon", "False Idols",
        "Love on the Rocks", "Rough Justice", "Dead Reckoning", "Shogun Showdown",
        "Panlantic Land Grab", "Stop the Press", "Morgue Party Resurrection", "More Deadly Than the Male",
        "Cash Clash", "A Date With Death", "Cash in Kazuki's Chips", "No Money, Mo' Problems",
        "Bringing the House Down", "Love on the Run", "The Shoreside Redemption", "The Sicilian Gambit",
    };

    private static string NormalizeName(string s) =>
        new string(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static readonly HashSet<string> NormalizedNames =
        MissionNames.Select(NormalizeName).ToHashSet();

    public static bool IsKnownMissionName(string text) =>
        NormalizedNames.Contains(NormalizeName(text.Trim()));

    private sealed class Cand
    {
        public uint Addr;
        public string Text = "";
        public int MaxSeen;
        public bool Disappeared;
    }

    private static void ReadFullRamInto(IMemoryReader mem, byte[] buf)
    {
        const int chunk = 1 << 20;
        for (int off = 0; off < buf.Length; off += chunk)
        {
            int want = Math.Min(chunk, buf.Length - off);
            mem.TryReadPspBytes(RamBase + (uint)off, buf.AsSpan(off, want));
        }
    }

    public static int Run(PpssppMemoryReader reader, AppConfig config, string savePath)
    {
        Console.WriteLine("[find-lcs-titles] Attaching to PPSSPP…");
        if (!reader.Attach(config.EnableSignatureFallback, Console.WriteLine) || !reader.RefreshBase())
        {
            Console.WriteLine("PPSSPP is not running. Launch PPSSPP first (with LCS loaded), then run --find-lcs-titles.");
            return 2;
        }
        if (reader.GetEmulationState() == 0)
        {
            Console.WriteLine("No game is loaded in PPSSPP. Load LCS first, then run --find-lcs-titles.");
            return 2;
        }

        var discIds = GameDetector.ScanDiscIdsFull(reader);
        var chosen = GameDetector.ChooseProfile(discIds, reader, "lcs");
        if (chosen != "lcs")
        {
            Console.WriteLine($"Detected game is '{chosen}', not LCS. Load Liberty City Stories and retry.");
            return 3;
        }

        if (!reader.RefreshBase()) return 2;
        var baseline = new byte[RamLength];
        ReadFullRamInto(reader, baseline);

        Console.WriteLine();
        Console.WriteLine("Baseline captured (full user RAM), in freeroam.");
        Console.WriteLine("Now START A STORY MISSION in PPSSPP so its title card shows.");
        Console.WriteLine("Press ENTER here WHILE the mission name is still visible, then wait — scanning");
        Console.WriteLine("stops automatically once the card clears. Ctrl+C aborts.");
        Console.WriteLine("(Scanning for up to 240 seconds…)");
        Console.WriteLine();

        var stop = new ManualResetEventSlim(false);
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; stop.Set(); };
        Console.CancelKeyPress += handler;
        try
        {
            var everSeen = new Dictionary<uint, Cand>();
            var streak = new Dictionary<uint, int>();
            var cur = new byte[RamLength];
            bool cardPhase = false;
            bool cardCleared = false;
            var cardAddrs = new HashSet<uint>();
            var sw = Stopwatch.StartNew();

            while (!stop.IsSet && sw.Elapsed.TotalSeconds < 240)
            {
                ReadFullRamInto(reader, cur);
                var present = new Dictionary<uint, string>();
                foreach (var (off, text, _) in VcsTitleFinder.NewStrings(baseline, cur))
                {
                    uint addr = RamBase + (uint)off;
                    if (!present.ContainsKey(addr)) present[addr] = text;
                }

                foreach (var (addr, text) in present)
                {
                    streak[addr] = streak.TryGetValue(addr, out var n) &&
                                   everSeen.TryGetValue(addr, out var prev) && prev.Text == text ? n + 1 : 1;
                    if (!everSeen.TryGetValue(addr, out var tracked) || tracked.Text != text)
                    {
                        tracked = new Cand { Addr = addr, Text = text };
                        everSeen[addr] = tracked;
                    }
                    tracked.MaxSeen = Math.Max(tracked.MaxSeen, streak[addr]);
                }
                foreach (var addr in streak.Keys.ToList())
                    if (!present.ContainsKey(addr)) streak.Remove(addr);
                foreach (var (addr, tracked) in everSeen)
                    if (!present.ContainsKey(addr) && tracked.MaxSeen >= 2)
                        tracked.Disappeared = true;

                bool enterPressed = false;
                try
                {
                    if (Console.KeyAvailable && Console.ReadKey(intercept: true).Key == ConsoleKey.Enter)
                        enterPressed = true;
                }
                catch { /* redirected console: rely on timeout */ }

                if (!cardPhase && enterPressed)
                {
                    cardPhase = true;
                    cardAddrs = new HashSet<uint>(present.Keys);
                    Console.WriteLine("[find-lcs-titles] Title card marked — watching for it to clear…");
                }
                else if (cardPhase && cardAddrs.Count > 0 && cardAddrs.All(a => !present.ContainsKey(a)))
                {
                    cardCleared = true;
                    break;
                }

                stop.Wait(100);
            }

            if (stop.IsSet)
            {
                Console.WriteLine("[find-lcs-titles] Aborted.");
                return 1;
            }

            var ranked = everSeen.Values
                .Where(c => c.MaxSeen >= 2 && c.Text.Trim().Length >= 2 && c.Text.Trim().Length <= 40)
                .OrderByDescending(c => c.Disappeared)
                .ThenByDescending(c => IsKnownMissionName(c.Text))
                .ThenByDescending(c => c.MaxSeen)
                .ThenByDescending(c => c.Text.Length)
                .Take(15)
                .ToList();

            if (ranked.Count == 0)
            {
                Console.WriteLine("No short new strings were observed. Try again: baseline must be taken in freeroam, " +
                                  "and the mission title card must actually show while scanning.");
                return 4;
            }
            if (cardCleared)
                Console.WriteLine("(Ranked by disappeared-with-card first — the live title buffer signature.)");

            // Auto-assign on a known mission name if one is present (prefer disappeared).
            var known = ranked.Where(c => IsKnownMissionName(c.Text)).ToList();
            Cand? auto = null;
            if (known.Count > 0)
            {
                var pool = known.Where(c => c.Disappeared).ToList();
                if (pool.Count == 0) pool = known;
                auto = pool[0];
            }

            Cand chosenCand;
            if (auto is not null)
            {
                Console.WriteLine();
                Console.WriteLine($"Auto-detected mission-title buffer: [0x{auto.Addr:X}] \"{auto.Text}\" — assigning automatically.");
                chosenCand = auto;
            }
            else
            {
                Console.WriteLine();
                Console.WriteLine("Candidate strings that appeared while the title card was up:");
                for (int i = 0; i < ranked.Count; i++)
                {
                    var c = ranked[i];
                    Console.WriteLine($"  {i + 1,2}. [0x{c.Addr:X}] \"{c.Text}\"  (seen {c.MaxSeen} polls, disappeared={c.Disappeared})");
                }
                Console.Write("Pick the number matching the mission name you saw (0 to cancel): ");
                var input = Console.ReadLine();
                if (!int.TryParse(input, out int pick) || pick < 1 || pick > ranked.Count)
                {
                    Console.WriteLine("Cancelled; nothing written.");
                    return 1;
                }
                chosenCand = ranked[pick - 1];
            }

            config.LcsTitleStringAddress = $"0x{chosenCand.Addr:X}";
            config.SaveTo(savePath);
            Console.WriteLine();
            Console.WriteLine($"Saved to {savePath}: LcsTitleStringAddress = 0x{chosenCand.Addr:X} (\"{chosenCand.Text}\")");
            Console.WriteLine("Restart GtaRpc normally (PPSSPP first). Note: other v1.05 addresses " +
                              "(island/passed/lock) may still differ on this build — see docs/addresses.md.");
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= handler;
        }
    }
}
