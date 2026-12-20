using System.Text;

namespace GtaRpc;

/// <summary>
/// In-process verification against a fake PSP memory image:
/// profile reads (incl. VCS ScriptSpace indirection), the latch state machine,
/// disc-ID scanning, fingerprinting, and Discord payload shape.
/// Run with --selftest; exit code 0 = all pass.
/// </summary>
public static class SelfTest
{
    private sealed class FakeMemory : IMemoryReader
    {
        private readonly Dictionary<uint, byte> _bytes = new();
        public bool IsAlive => true;

        public bool TryReadPspBytes(uint pspAddress, Span<byte> dst)
        {
            // RAM is zero-filled: unwritten addresses read as 0 (like real PSP memory).
            for (int i = 0; i < dst.Length; i++)
            {
                dst[i] = _bytes.TryGetValue(unchecked(pspAddress + (uint)i), out var b) ? b : (byte)0;
            }
            return true;
        }

        public void WriteU32(uint addr, uint value)
        {
            var bytes = BitConverter.GetBytes(value);
            for (int i = 0; i < 4; i++) _bytes[unchecked(addr + (uint)i)] = bytes[i];
        }

        public void WriteI32(uint addr, int value) => WriteU32(addr, unchecked((uint)value));

        public void WriteAsciiZ(uint addr, string s)
        {
            var bytes = Encoding.ASCII.GetBytes(s);
            for (int i = 0; i <= bytes.Length; i++)
                _bytes[unchecked(addr + (uint)i)] = i < bytes.Length ? bytes[i] : (byte)0;
        }

        public void WriteBytes(uint addr, byte[] data)
        {
            for (int i = 0; i < data.Length; i++) _bytes[unchecked(addr + (uint)i)] = data[i];
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static int Run()
    {
        var tests = new (string Name, Action Body)[]
        {
            ("LCS profile reads title/on-mission/island", LcsSnapshot),
            ("LCS latch: freeroam -> title -> latched -> freeroam", LcsLatchSequence),
            ("LCS loading freezes presence", LoadingFreeze),
            ("Partial title reads (S, Sl...) never latch / never emit 1-char details", PartialTitleReads),
            ("Brief title card (seen once, then gone) still shows via longest-seen fallback", BriefTitleCard),
            ("Garbage on-mission value: title sighting shows, passed-counter ends mission", InvalidOnMission),
            ("UTF-16LE title buffer decodes full name, not just first char", Utf16TitleBuffer),
            ("ScriptSpace finder resolves $ONMISSION when absolute address misses", ScriptSpaceFinderResolves),
            ("VCS title via CHud hud-offset (UTF-16LE)", VcsHudOffsetTitle),
            ("VCS title via built-in default hud offset 0x41A (no config)", VcsDefaultHudOffset),
            ("Loading freeze failsafe after 10s (wrong-version garbage flag)", LoadingFreezeFailsafe),
            ("Finder extracts newly-appeared UTF-16 strings vs baseline", FinderExtractsNewStrings),
            ("VCS title via CHud pointer dereference (hudptr)", VcsHudPtrTitle),
            ("Finder auto-selects disappeared known mission name over dialogue/GXT copies", FinderAutoSelect),
            ("Zone lookup: VCS Viceport/Junkyard priority, LCS Chinatown/Atlantic Quays, outside=null", ZoneLookup),
            ("Profile position -> area (VCS PlayerBase, LCS ped candidate)", ProfilePositionArea),
            ("Stat rotation freeroam-only: phases, no-dup pairs, mission pinning", StatRotationFreeroamOnly),
            ("Health slot with invalid vitals falls back to base view", VitalsInvalidFallback),
            ("VCS vitals (hp/armor/money) + menu-open freeze", VcsVitalsAndMenu),
            ("Stat rotation off at interval 0; on during missions when enabled", StatRotationModes),
            ("VCS stats removed (ReadStats empty)", VcsStatsRemoved),
            ("VCS on-mission via ScriptSpace + global 789", VcsOnMissionIndirection),
            ("VCS title via configured override address", VcsTitleOverride),
            ("Disc-ID scan finds ULUS10160 in PSP RAM", DiscIdScan),
            ("Fingerprint separates LCS from VCS", Fingerprint),
            ("Discord SET_ACTIVITY payload shape", DiscordPayload),
        };

        int failures = 0;
        foreach (var (name, body) in tests)
        {
            try
            {
                body();
                Console.WriteLine($"PASS  {name}");
            }
            catch (Exception ex)
            {
                failures++;
                Console.WriteLine($"FAIL  {name}: {ex.Message}");
            }
        }
        Console.WriteLine(failures == 0 ? $"All {tests.Length} self-tests passed." : $"{failures} self-test(s) FAILED.");
        return failures == 0 ? 0 : 1;
    }

    private static FakeMemory LcsMemory(string title, int onMission, int island)
    {
        var mem = new FakeMemory();
        mem.WriteAsciiZ(LcsProfile.DefaultTitleStringAddress, title);
        mem.WriteI32(LcsProfile.DefaultOnMissionAddress, onMission);
        mem.WriteI32(LcsProfile.IslandAddress, island);
        mem.WriteI32(LcsProfile.MissionsPassedAddress, 4);
        mem.WriteU32(LcsProfile.LoadingFlagAddress, 0);
        return mem;
    }

    private static void LcsSnapshot()
    {
        var mem = LcsMemory("Home Sweet Home", 1, 2);
        var snap = new LcsProfile().Read(mem);
        Assert(snap.Title == "Home Sweet Home", $"title='{snap.Title}'");
        Assert(snap.OnMission == 1, $"onMission={snap.OnMission}");
        Assert(snap.Island == 2, $"island={snap.Island}");
        Assert(new LcsProfile().StateText(snap) == "Staunton Island", "island name mapping");
    }

    private static void LcsLatchSequence()
    {
        var profile = new LcsProfile();
        var machine = new MissionStateMachine();

        // Freeroam before any mission.
        var p = machine.Update(profile, profile.Read(LcsMemory("", 0, 1)));
        Assert(p.Details == "Freeroam" && p.State == "Portland Island", $"freeroam: {p}");

        // Title card shows -> needs a second identical poll to latch (torn-read guard).
        p = machine.Update(profile, profile.Read(LcsMemory("Home Sweet Home", 1, 1)));
        Assert(p.Details == "In Mission", $"first title poll (unconfirmed): {p}");
        p = machine.Update(profile, profile.Read(LcsMemory("Home Sweet Home", 1, 1)));
        Assert(p.Details == "Home Sweet Home", $"title confirmed: {p}");

        // Title card clears mid-mission -> still latched.
        p = machine.Update(profile, profile.Read(LcsMemory("", 1, 1)));
        Assert(p.Details == "Home Sweet Home", $"latched after card: {p}");

        // Mission ends -> back to freeroam, latch cleared.
        p = machine.Update(profile, profile.Read(LcsMemory("", 0, 1)));
        Assert(p.Details == "Freeroam", $"mission end: {p}");

        // Next mission re-latches with its own title (two confirming polls).
        machine.Update(profile, profile.Read(LcsMemory("Slacker", 1, 2)));
        p = machine.Update(profile, profile.Read(LcsMemory("Slacker", 1, 2)));
        Assert(p.Details == "Slacker" && p.State == "Staunton Island", $"next mission: {p}");
    }

    private static void PartialTitleReads()
    {
        // Regression: poll caught the title buffer mid-write ("S" of "Slacker").
        // Discord rejects 1-char details (ERROR 4000), freezing the presence.
        var profile = new LcsProfile();
        var machine = new MissionStateMachine();

        string[] sequence = { "S", "Sl", "Slacker", "Slacker", "", "" };
        string[] expected = { "In Mission", "In Mission", "In Mission", "Slacker", "Slacker", "Slacker" };
        for (int i = 0; i < sequence.Length; i++)
        {
            var p = machine.Update(profile, profile.Read(LcsMemory(sequence[i], 1, 1)));
            Assert(p.Details.Length >= 2, $"poll {i} emitted short details: '{p.Details}'");
            Assert(p.Details == expected[i], $"poll {i} ('{sequence[i]}'): got '{p.Details}', want '{expected[i]}'");
        }
    }

    private static void BriefTitleCard()
    {
        // Title buffer holds the full string for a single poll, then clears:
        // confirmation never fires, but the longest-seen title must be displayed.
        var profile = new LcsProfile();
        var machine = new MissionStateMachine();

        var p = machine.Update(profile, profile.Read(LcsMemory("Slacker", 1, 1)));
        Assert(p.Details == "In Mission", $"single sighting (unconfirmed): {p}");
        p = machine.Update(profile, profile.Read(LcsMemory("", 1, 1)));
        Assert(p.Details == "Slacker", $"card ended, longest-seen fallback: {p}");
        p = machine.Update(profile, profile.Read(LcsMemory("", 0, 1)));
        Assert(p.Details == "Freeroam", $"mission end clears fallback: {p}");
    }

    private static void InvalidOnMission()
    {
        // Real-world log: onMission=2083456512 (0x7C2F0600) on a build where the
        // absolute SCM address misses $ONMISSION; island/passed still read correctly.
        var profile = new LcsProfile();
        var machine = new MissionStateMachine();
        const int garbage = 2083456512;

        var mem = LcsMemory("Slacker", garbage, 1);
        var p = machine.Update(profile, profile.Read(mem));
        Assert(p.Details == "Slacker", $"title sighting with invalid flag: {p}");

        mem.WriteAsciiZ(LcsProfile.DefaultTitleStringAddress, "");
        p = machine.Update(profile, profile.Read(mem));
        Assert(p.Details == "Slacker", $"title cleared, unknown flag keeps last: {p}");

        mem.WriteI32(LcsProfile.MissionsPassedAddress, 5);
        p = machine.Update(profile, profile.Read(mem));
        Assert(p.Details == "Freeroam", $"passed-counter increment ends mission: {p}");
    }

    private static void Utf16TitleBuffer()
    {
        // Real-world log: title read as "S" for the whole ~5 s title card while
        // lock=32 (cutscene). Buffer bytes are UTF-16LE: 53 00 6C 00 61 00...
        var profile = new LcsProfile();
        var mem = LcsMemory("", 2083456512, 1);
        mem.WriteBytes(LcsProfile.DefaultTitleStringAddress, Encoding.Unicode.GetBytes("Slacker\0"));

        var snap = profile.Read(mem);
        Assert(snap.Title == "Slacker", $"decoded title='{snap.Title}' (rawHex={snap.TitleRawHex})");
        Assert(snap.TitleRawHex.StartsWith("53006C00"), $"raw hex prefix {snap.TitleRawHex}");

        var machine = new MissionStateMachine();
        var p = machine.Update(profile, snap);
        Assert(p.Details == "Slacker", $"presence with garbage on-mission + UTF16 title: {p}");

        // ASCII buffers still decode as ASCII (no regression).
        var asciiSnap = profile.Read(LcsMemory("Home Sweet Home", 1, 1));
        Assert(asciiSnap.Title == "Home Sweet Home", $"ascii title='{asciiSnap.Title}'");
    }

    private static void ScriptSpaceFinderResolves()
    {
        // Synthetic PSP code segment with the two CheatDevice Remastered finder
        // patterns (LCS block): IsPlayerOnAMission at 0x08820000 deriving the
        // OnAMissionFlag pointer variable at 0x08B5A48C, ScriptSpace init at
        // 0x08830000 deriving the ScriptSpace pointer variable at 0x08B34D7C.
        var profile = new LcsProfile();
        var mem = LcsMemory("", 2083456512, 1); // direct absolute address = garbage

        const uint fn = 0x08820000;
        mem.WriteU32(fn, 0x3C0408B6);        // lui $a0, 0x08B6 (HI16 carry for negative LO16)
        mem.WriteU32(fn + 4, 0x8C84A48C);    // lw  $a0, -23412($a0)  -> 0x08B5A48C
        mem.WriteU32(fn + 0x20, 0x14860003);
        mem.WriteU32(fn + 0x2C, 0x34020001);

        const uint init = 0x08830000;
        mem.WriteU32(init, 0x3C1008B3);      // lui $s0, 0x08B3
        mem.WriteU32(init + 4, 0x8E054D7C);  // lw  $a1, 0x4D7C($s0)  -> 0x08B34D7C
        mem.WriteU32(init - 0x34, 0x26100008);
        mem.WriteU32(init + 0x28, 0x34040001);

        mem.WriteU32(0x08B34D7C, 0x09A00000); // *ScriptSpacePtr = SCM base
        mem.WriteU32(0x08B5A48C, 0x4C0);      // *OnMissionFlagPtr = byte offset in ScriptSpace
        mem.WriteU32(0x09A00000 + 0x4C0, 1);  // $ONMISSION = 1

        bool resolved = LcsScriptSpaceFinder.TryResolve(mem, out var scriptPtr, out var flagPtr);
        Assert(resolved, $"TryResolve=false scriptPtr=0x{scriptPtr:X} flagPtr=0x{flagPtr:X}");
        Assert(scriptPtr == 0x08B34D7C, $"scriptPtr=0x{scriptPtr:X}");
        Assert(flagPtr == 0x08B5A48C, $"flagPtr=0x{flagPtr:X}");

        var snap = profile.Read(mem);
        Assert(snap.OnMission == 1, $"finder-resolved onMission (in mission) = {snap.OnMission}");

        mem.WriteU32(0x09A00000 + 0x4C0, 0);  // $ONMISSION = 0 (freeroam)
        var snap2 = profile.Read(mem);
        Assert(snap2.OnMission == 0, $"finder-resolved onMission (freeroam) = {snap2.OnMission}");
    }

    private static void VcsHudOffsetTitle()
    {
        var mem = VcsMemory(1);
        const uint hudBase = 0x09B00000;
        mem.WriteU32(VcsProfile.HudObjectPointerAddress, hudBase);
        mem.WriteBytes(hudBase + 0x1800, Encoding.Unicode.GetBytes("Soldier\0"));

        var profile = new VcsProfile(titleHudOffset: 0x1800);
        var snap = profile.Read(mem);
        Assert(snap.Title == "Soldier", $"hud-offset title='{snap.Title}'");
        Assert(snap.TitleRawHex.StartsWith("53006F00"), $"hud-offset titleHex={snap.TitleRawHex}");
        Assert(snap.OnMission == 1, $"onMission={snap.OnMission}");

        var machine = new MissionStateMachine();
        machine.Update(profile, snap); // candidate poll
        var p = machine.Update(profile, snap); // confirming poll (or best-title path)
        Assert(p.Details == "Soldier", $"presence details={p.Details}");
    }

    private static void VcsDefaultHudOffset()
    {
        // No config title source at all: profile falls back to CHud+0x41A (verified live).
        var mem = VcsMemory(1);
        const uint hudBase = 0x09B00000;
        mem.WriteU32(VcsProfile.HudObjectPointerAddress, hudBase);
        mem.WriteBytes(hudBase + VcsProfile.DefaultTitleHudOffset, Encoding.Unicode.GetBytes("Soldier\0"));

        var snap = new VcsProfile().Read(mem);
        Assert(snap.Title == "Soldier", $"default hud offset title='{snap.Title}'");
    }

    private static void LoadingFreezeFailsafe()
    {
        var profile = new LcsProfile();
        var machine = new MissionStateMachine();
        var free = new GameSnapshot(Title: "", OnMission: 0, Island: 1);
        var p = machine.Update(profile, free, 0);
        Assert(p.Details == "Freeroam", $"initial: {p}");

        var loadingMission = new GameSnapshot(Title: "", OnMission: 1, Island: 1, Loading: true);
        p = machine.Update(profile, loadingMission, 1_000);
        Assert(p.Details == "Freeroam", $"frozen during loading: {p}");
        p = machine.Update(profile, loadingMission, 12_000);
        Assert(p.Details == "In Mission", $"failsafe after 10s of continuous loading: {p}");
    }

    private static void VcsHudPtrTitle()
    {
        var mem = VcsMemory(1);
        const uint hudBase = 0x09B00000;
        mem.WriteU32(VcsProfile.HudObjectPointerAddress, hudBase);
        mem.WriteU32(hudBase + 0x2BDC, 0x09C00000); // CHud field -> GXT entry-ish pointer
        mem.WriteBytes(0x09C00000 + 8, Encoding.Unicode.GetBytes("Soldier\0"));

        var profile = new VcsProfile(titleHudPtrOffset: 0x2BDC, titleHudPtrTextOffset: 8);
        var snap = profile.Read(mem);
        Assert(snap.Title == "Soldier", $"hudptr title='{snap.Title}'");
    }

    private static void FinderAutoSelect()
    {
        Assert(VcsTitleFinder.IsKnownMissionName("Cleaning House"), "Cleaning House should be known");
        Assert(VcsTitleFinder.IsKnownMissionName("cleaning house"), "known-name match is case-insensitive");
        Assert(!VcsTitleFinder.IsKnownMissionName("ySjA"), "garbage fragment must not be known");

        var candidates = new List<VcsTitleFinder.Candidate>
        {
            // Dialogue subtitle line: long, persistent — must never win.
            new() { Kind = "static", AddressOrOffset = 0x099AC600, Text = "Sure. No worries. Oh, look, I gotta go. The cavalry just turned up.", MaxSeen = 255 },
            // GXT-pool copy of the mission name: persistent, static kind.
            new() { Kind = "static", AddressOrOffset = 0x098B0000, Text = "Cleaning House", MaxSeen = 200 },
            // Live title buffer: hud kind, appeared then disappeared with the card.
            new() { Kind = "hud", AddressOrOffset = 0x1840, Text = "Cleaning House", MaxSeen = 18, Disappeared = true },
            // Garbled fragment seen longest of all.
            new() { Kind = "static", AddressOrOffset = 0x08BF14B8, Text = "ySjA", MaxSeen = 264 },
        };

        var chosen = VcsTitleFinder.SelectAutoCandidate(candidates);
        Assert(chosen is not null, "auto-select should find a candidate");
        Assert(chosen!.Kind == "hud" && chosen.AddressOrOffset == 0x1840 && chosen.Text == "Cleaning House",
            $"auto-selected wrong candidate: {chosen.Kind} 0x{chosen.AddressOrOffset:X} '{chosen.Text}'");

        // No disappeared/known candidate -> no auto assignment.
        var none = VcsTitleFinder.SelectAutoCandidate(new List<VcsTitleFinder.Candidate>
        {
            new() { Kind = "static", AddressOrOffset = 0x1000, Text = "ySjA", MaxSeen = 264 },
        });
        Assert(none is null, "persistent unknown garbage must not auto-assign");
    }

    private static void ZoneLookup()
    {
        Assert(ZoneTables.Lookup(ZoneTables.Vcs, -400, -1300) == "Viceport", "VCS Viceport");
        Assert(ZoneTables.Lookup(ZoneTables.Vcs, -817.6f, -1181.4f) == "Viceport", "VCS live-log position is Viceport");
        Assert(ZoneTables.Lookup(ZoneTables.Vcs, -1300, 0) == "Junkyard", "Junkyard type-1 priority over airport rect");
        Assert(ZoneTables.Lookup(ZoneTables.Vcs, -1500, -1500) == "Escobar International", "VCS Escobar (south airport rect)");
        Assert(ZoneTables.Lookup(ZoneTables.Lcs, 900, -700) == "Chinatown", "LCS Chinatown");
        Assert(ZoneTables.Lookup(ZoneTables.Lcs, 1200, -1150) == "Atlantic Quays", "LCS Atlantic Quays");
        Assert(ZoneTables.Lookup(ZoneTables.Lcs, 0, 5000) is null, "outside all zones -> null");
    }

    private static void ProfilePositionArea()
    {
        void WritePos(FakeMemory mem, uint entity, float x, float y, float z)
        {
            mem.WriteBytes(entity + 0x30, BitConverter.GetBytes(x));
            mem.WriteBytes(entity + 0x34, BitConverter.GetBytes(y));
            mem.WriteBytes(entity + 0x38, BitConverter.GetBytes(z));
        }

        var vcsMem = VcsMemory(0);
        vcsMem.WriteU32(VcsProfile.PlayerBasePointerAddress, 0x09C00000);
        WritePos(vcsMem, 0x09C00000, -700f, -1300f, 10f);
        var vcsSnap = new VcsProfile().Read(vcsMem);
        Assert(Math.Abs(vcsSnap.PosX - (-700f)) < 0.01f && Math.Abs(vcsSnap.PosY - (-1300f)) < 0.01f,
            $"VCS pos=({vcsSnap.PosX},{vcsSnap.PosY})");
        Assert(vcsSnap.Area == "Viceport", $"VCS area='{vcsSnap.Area}'");
        Assert(new VcsProfile().StateText(vcsSnap) == "Vice City", "VCS StateText fallback still city");

        var lcsMem = LcsMemory("", 0, 1);
        lcsMem.WriteU32(LcsProfile.PedPointerCandidates[0], 0x09C00000);
        WritePos(lcsMem, 0x09C00000, 900f, -700f, 15f);
        var lcsSnap = new LcsProfile().Read(lcsMem);
        Assert(Math.Abs(lcsSnap.PosX - 900f) < 0.01f, $"LCS posX={lcsSnap.PosX}");
        Assert(lcsSnap.Area == "Chinatown", $"LCS area='{lcsSnap.Area}'");

        // UseAreaNames=false -> Area stays empty (State falls back to island/city).
        Assert(new VcsProfile(useAreaNames: false).Read(vcsMem).Area == "", "VCS areas disabled");
        Assert(new LcsProfile(useAreaNames: false).Read(lcsMem).Area == "", "LCS areas disabled");

        // Wrong-version build: island reads 0 -> position/area suppressed (no random district).
        var badMem = LcsMemory("", 0, 0);
        badMem.WriteU32(LcsProfile.PedPointerCandidates[0], 0x09C00000);
        WritePos(badMem, 0x09C00000, 900f, -700f, 15f);
        var badSnap = new LcsProfile().Read(badMem);
        Assert(badSnap.Area == "" && float.IsNaN(badSnap.PosX),
            $"island-invalid suppresses position: area='{badSnap.Area}' posX={badSnap.PosX}");
    }

    private static void StatRotationFreeroamOnly()
    {
        var profile = new LcsProfile();
        var machine = new MissionStateMachine(statRotationSeconds: 15, rotateStatsDuringMissions: false, rng: new Random(42));

        FakeMemory Mem(string title, int on, int island)
        {
            var m = LcsMemory(title, on, island);
            m.WriteU32(0x08B83914, 0x09C00000); // ped pointer (v1-2 cheat table pplayer)
            m.WriteBytes(0x09C00000 + 0x4B8, BitConverter.GetBytes(87f));  // health
            m.WriteBytes(0x09C00000 + 0x4BC, BitConverter.GetBytes(42f));  // armor
            m.WriteU32(0x08B89ACC, 12345); // money (v1-2 "real")
            return m;
        }

        var free = profile.Read(Mem("", 0, 1));
        Assert(free.Stats is { Count: >= 2 }, "LCS fake pool should have >=2 stats");
        Assert(free.Health == 87f && free.Armor == 42f && free.Money == 12345,
            $"vitals hp={free.Health} armor={free.Armor} money={free.Money} moneyA={free.MoneyA} moneyB={free.MoneyB}");

        string LabelOf(string details) => details.Split(':')[0].Trim();

        var p = machine.Update(profile, free, 0);
        Assert(p.Details == "Freeroam", $"t0: {p}");
        p = machine.Update(profile, free, 14_000);
        Assert(p.Details == "Freeroam", $"t14s: {p}");

        p = machine.Update(profile, free, 15_000);
        Assert(p.Details != "Freeroam" && p.Details.Contains(':'), $"t15s stat view: {p}");
        string firstDetails = p.Details, firstState = p.State;
        Assert(LabelOf(firstDetails) != LabelOf(firstState), $"stat pair distinct: {p}");

        p = machine.Update(profile, free, 29_999);
        Assert(p.Details == firstDetails && p.State == firstState, $"t29.9s same pair: {p}");

        p = machine.Update(profile, free, 30_000);
        Assert(p.Details == "Health 87% · Armor 42%" && p.State == "Money: $12,345", $"t30s health view: {p}");

        p = machine.Update(profile, free, 45_000);
        Assert(p.Details == "Freeroam", $"t45s back to base: {p}");

        p = machine.Update(profile, free, 60_000);
        Assert(p.Details != "Freeroam" && p.Details.Contains(':'), $"t60s stat view again: {p}");
        Assert(LabelOf(p.Details) != LabelOf(firstDetails) && LabelOf(p.State) != LabelOf(firstState) &&
               LabelOf(p.Details) != LabelOf(firstState) && LabelOf(p.State) != LabelOf(firstDetails),
            $"second pair disjoint from first: first=({firstDetails}|{firstState}) second=({p.Details}|{p.State})");

        // Mission: stats slot is skipped (pinned), health slot still fires (split choice).
        var mission = profile.Read(Mem("Slacker", 1, 1));
        machine.Update(profile, mission, 61_000);
        p = machine.Update(profile, mission, 61_050);
        Assert(p.Details == "Slacker", $"mission latched: {p}");
        var missionProps = profile.Read(Mem("", 1, 1));
        p = machine.Update(profile, missionProps, 76_000);
        Assert(p.Details == "Slacker", $"t76s stats slot skipped on mission: {p}");
        p = machine.Update(profile, missionProps, 91_000);
        Assert(p.Details == "Health 87% · Armor 42%", $"t91s health slot during mission: {p}");

        // Back to freeroam: cycle restarts at base view.
        p = machine.Update(profile, free, 92_000);
        Assert(p.Details == "Freeroam", $"freeroam again: {p}");
        p = machine.Update(profile, free, 107_000);
        Assert(p.Details != "Freeroam" && p.Details.Contains(':') && !p.Details.StartsWith("Health"), $"stat view after new freeroam cycle: {p}");
    }

    private static void VitalsInvalidFallback()
    {
        // No ped/money writes -> vitals invalid -> health slot falls back to base view.
        var profile = new LcsProfile();
        var machine = new MissionStateMachine(statRotationSeconds: 15, rng: new Random(3));
        var free = profile.Read(LcsMemory("", 0, 1));
        Assert(float.IsNaN(free.Health), "health should be NaN without ped writes");
        machine.Update(profile, free, 0);
        var p = machine.Update(profile, free, 30_000);
        Assert(p.Details == "Freeroam", $"invalid vitals at health slot falls back to base: {p}");
    }

    private static void VcsVitalsAndMenu()
    {
        var mem = VcsMemory(0);
        mem.WriteU32(VcsProfile.PlayerBasePointerAddress, 0x09C00000);
        mem.WriteBytes(0x09C00000 + 0x4E4, BitConverter.GetBytes(87f)); // hp
        mem.WriteBytes(0x09C00000 + 0x4E8, BitConverter.GetBytes(42f)); // armor
        mem.WriteU32(VcsProfile.MoneyAddressUs, 54321);
        mem.WriteBytes(VcsProfile.MenuPageAddress, new byte[] { 0xFF }); // menu closed (-1)

        var profile = new VcsProfile();
        var snap = profile.Read(mem);
        Assert(snap.Health == 87f && snap.Armor == 42f && snap.Money == 54321 && snap.MoneyA == 54321,
            $"vitals hp={snap.Health} ar={snap.Armor} $={snap.Money} A={snap.MoneyA} B={snap.MoneyB}");
        Assert(!snap.MenuOpen, "menu closed when MenuPage byte is 0xFF");

        var machine = new MissionStateMachine(statRotationSeconds: 15, rng: new Random(1));
        machine.Update(profile, snap, 0);
        var health = machine.Update(profile, snap, 30_000);
        Assert(health.Details == "Health 87% · Armor 42%" && health.State == "Money: $54,321",
            $"VCS health slot: {health}");

        // Save/pause menu pulse ($ONMISSION=1 while menu open) must not change presence.
        var menuSnap = snap with { MenuOpen = true, OnMission = 1 };
        var frozen = machine.Update(profile, menuSnap, 31_000);
        Assert(frozen.Details == health.Details, $"menu-open freeze: {frozen}");

        var closedSnap = snap with { MenuOpen = false, OnMission = 1 };
        var after = machine.Update(profile, closedSnap, 46_000);
        Assert(after.Details == "In Mission", $"after menu close, base slot shows fallback: {after}");
    }

    private static void StatRotationModes()
    {
        var profile = new LcsProfile();
        var free = profile.Read(LcsMemory("", 0, 1));

        var off = new MissionStateMachine(statRotationSeconds: 0, rng: new Random(1));
        off.Update(profile, free, 0);
        Assert(off.Update(profile, free, 999_999).Details == "Freeroam", "interval 0 never rotates");

        var during = new MissionStateMachine(statRotationSeconds: 15, rotateStatsDuringMissions: true, rng: new Random(7));
        var mission = profile.Read(LcsMemory("Slacker", 1, 1));
        during.Update(profile, mission, 0);
        var latched = during.Update(profile, mission, 50);
        Assert(latched.Details == "Slacker", $"latched before rotation: {latched}");
        var props = profile.Read(LcsMemory("", 1, 1));
        var rotated = during.Update(profile, props, 15_000);
        Assert(rotated.Details != "Slacker" && rotated.Details.Contains(':'), $"rotates during mission when enabled: {rotated}");
    }

    private static void VcsStatsRemoved()
    {
        // VCS stat hunting removed by request: profile exposes no stats,
        // so the rotation pool stays empty and VCS never rotates to a stat view.
        var profile = new VcsProfile();
        var stats = profile.ReadStats(VcsMemory(0));
        Assert(stats.Count == 0, "VCS ReadStats must be empty after removal");
    }

    private static void FinderExtractsNewStrings()
    {
        var baseline = new byte[512];
        var current = new byte[512];
        Encoding.Unicode.GetBytes("Soldier\0").CopyTo(current, 100);
        Encoding.Unicode.GetBytes("Cleaning House\0").CopyTo(current, 300);
        // Pre-existing string in both must be excluded.
        Encoding.Unicode.GetBytes("Vice City\0").CopyTo(baseline, 200);
        Encoding.Unicode.GetBytes("Vice City\0").CopyTo(current, 200);

        var added = VcsTitleFinder.NewStrings(baseline, current);
        Assert(added.Count == 2, $"added count={added.Count} [{string.Join(",", added.Select(a => a.Text))}]");
        Assert(added.Any(a => a.Offset == 100 && a.Text == "Soldier"), "Soldier at 100");
        Assert(added.Any(a => a.Offset == 300 && a.Text == "Cleaning House"), "Cleaning House at 300");
        Assert(!added.Any(a => a.Text == "Vice City"), "unchanged string excluded");
    }

    private static void LoadingFreeze()
    {
        var profile = new LcsProfile();
        var machine = new MissionStateMachine();
        machine.Update(profile, profile.Read(LcsMemory("Home Sweet Home", 1, 1)));
        machine.Update(profile, profile.Read(LcsMemory("Home Sweet Home", 1, 1))); // confirm latch

        var mem = LcsMemory("", 0, 1);
        mem.WriteU32(LcsProfile.LoadingFlagAddress, 1);
        var p = machine.Update(profile, profile.Read(mem));
        Assert(p.Details == "Home Sweet Home", $"loading froze at: {p}");
    }

    private static FakeMemory VcsMemory(int onMission, uint? titleOverrideAddress = null, string title = "")
    {
        var mem = new FakeMemory();
        const uint scriptSpace = 0x09A00000;
        mem.WriteU32(VcsProfile.ScriptSpacePointerAddress, scriptSpace);
        mem.WriteI32(unchecked(scriptSpace + (uint)(VcsProfile.GlobalOnMission * 4)), onMission);
        mem.WriteBytes(VcsProfile.LatestMissionKeyAddress, Encoding.ASCII.GetBytes("LAN_C01\0"));
        mem.WriteI32(VcsProfile.MissionsPassedAddress, 3);
        mem.WriteBytes(VcsProfile.MenuPageAddress, new byte[] { 0xFF }); // menu closed (-1)
        if (titleOverrideAddress is { } addr) mem.WriteAsciiZ(addr, title);
        return mem;
    }

    private static void VcsOnMissionIndirection()
    {
        var profile = new VcsProfile();
        var on = profile.Read(VcsMemory(1));
        Assert(on.OnMission == 1, $"onMission={on.OnMission}");
        Assert(on.LatestMissionKey == "LAN_C01", $"latestKey='{on.LatestMissionKey}'");
        Assert(on.MissionsPassed == 3, $"passed={on.MissionsPassed}");
        Assert(profile.Read(VcsMemory(0)).OnMission == 0, "freeroam read");

        var machine = new MissionStateMachine();
        Assert(machine.Update(profile, on).Details == "In Mission", "VCS fallback text without title buffer");
        Assert(machine.Update(profile, profile.Read(VcsMemory(0))).Details == "Freeroam", "VCS freeroam");
    }

    private static void VcsTitleOverride()
    {
        var profile = new VcsProfile(titleStringAddress: 0x08C00000);
        var snap = profile.Read(VcsMemory(1, 0x08C00000, "Soldier"));
        Assert(snap.Title == "Soldier", $"title='{snap.Title}'");
        var machine = new MissionStateMachine();
        machine.Update(profile, snap); // first poll: candidate only
        Assert(machine.Update(profile, snap).Details == "Soldier", "VCS presence uses title buffer when configured");
    }

    private static void DiscIdScan()
    {
        var mem = new FakeMemory();
        mem.WriteBytes(0x08810000, Encoding.ASCII.GetBytes("ULUS10160"));
        var found = GameDetector.ScanDiscIds(mem, new[] { (0x08800000u, 0x00020000u) }, chunkSize: 4096);
        Assert(found.Contains("ULUS10160"), $"found=[{string.Join(",", found)}]");
        var choice = GameDetector.ChooseProfile(found, mem, "lcs");
        Assert(choice == "vcs", $"choice={choice}");
    }

    private static void Fingerprint()
    {
        // LCS-looking memory must not fingerprint as VCS and vice versa.
        var lcsMem = LcsMemory("", 0, 3);
        Assert(GameDetector.FingerprintScore("lcs", lcsMem) > GameDetector.FingerprintScore("vcs", lcsMem),
            "LCS memory scored higher for VCS");
        var vcsMem = VcsMemory(0);
        Assert(GameDetector.FingerprintScore("vcs", vcsMem) > GameDetector.FingerprintScore("lcs", vcsMem),
            "VCS memory scored higher for LCS");

        Assert(GameDetector.HasStrongSignal("lcs", lcsMem), "LCS memory should have LCS strong signal");
        Assert(!GameDetector.HasStrongSignal("vcs", lcsMem), "LCS memory must not have VCS strong signal");
        Assert(GameDetector.HasStrongSignal("vcs", vcsMem), "VCS memory should have VCS strong signal");
        Assert(!GameDetector.HasStrongSignal("lcs", vcsMem), "VCS memory must not have LCS strong signal");
    }

    private static void DiscordPayload()
    {
        var json = DiscordRpcClient.BuildSetActivityJson(
            pid: 1234,
            new PresenceText("Home Sweet Home", "Staunton Island"),
            new LcsProfile(),
            startUnixSeconds: 1700000000);
        Assert(json.Contains("\"SET_ACTIVITY\""), "cmd");
        Assert(json.Contains("\"details\":\"Home Sweet Home\""), "details");
        Assert(json.Contains("\"state\":\"Staunton Island\""), "state");
        Assert(json.Contains("\"large_image\":\"lcs_cover\""), "large_image");
        Assert(json.Contains("\"small_image\":\"ppsspp\""), "small_image");
        Assert(json.Contains("\"start\":1700000000"), "timestamp");
        Assert(DiscordRpcClient.BuildHandshakeJson("1583707506855907460").Contains("1583707506855907460"), "handshake client_id");

        // 1-char details/state must be sanitized (Discord ERROR 4000 otherwise).
        var sanitized = DiscordRpcClient.BuildSetActivityJson(
            pid: 1234, new PresenceText("S", "X"), new LcsProfile(), startUnixSeconds: 1700000000);
        Assert(!sanitized.Contains("\"details\":\"S\""), "sanitized details");
        Assert(sanitized.Contains("\"details\":\"In Mission\""), "sanitized details fallback");
        Assert(!sanitized.Contains("\"state\":\"X\""), "sanitized state");
    }
}
