# Address tables (PSP addresses; add PPSSPP memory base)

## LCS — ULUS10041 v1.05 (US original)

Source: NABN00B `LiveSplit.PPSSPP.GTA-LCS.asl` (verified on ULUS10041_1.05_ARTiSAN).

| Data | PSP address | Type | Notes |
|---|---|---|---|
| Current mission title | `0x08B91310` | char16[64] **UTF-16LE** | Only populated while title card shows → latch it. Reading it as ASCII yields just the first character (e.g. `"S"` for Slacker); decode UTF-16LE (`53 00 6C 00 61 00…`). Verified live 2026-12-19. |
| OnMissionFlag | `0x09F6C4C0` | u32 | MAIN.SCM global; 1 on mission. Absolute SCM-heap address — build/boot dependent. When it reads garbage, GtaRpc falls back to a runtime pattern finder (same technique as CheatDevice Remastered's `IsPlayerOnAMission`/`ScriptSpace` finders): locate both pointer variables in code, then flag = `*(ScriptSpace + *(OnMissionFlagPtr))`. |
| CurrentIsland | `0x08B5E354` | u32 | 1 Portland, 2 Staunton, 3 Shoreside |
| MissionsPassedCounter | `0x08B5E1A8` | u32 | Fingerprint/sanity |
| GameLoadingFlag | `0x08B9289C` | u32 | 1 while loading → freeze presence |

Variants not yet profiled: ULUS10041 **v3.00** (Greatest Hits), ULES00151/ULES00182 (EU).
Validate the v1.05 offsets on those builds in Cheat Engine before trusting them.

**Non‑1.05 LCS builds:** run `--find-lcs-titles` once (guided, same pattern as the VCS
title finder) to locate this build's title buffer; it saves `LcsTitleStringAddress`.
Symptoms of mismatched static addresses are visible in snapshot logs (`island=0`,
garbage `passed=`, `loading=True` permanently). The machine ignores a perpetual
loading flag after 10 s, and position/area is suppressed while `island` reads invalid,
so a wrong‑version build degrades to Freeroam/title‑only instead of freezing with a
random district. The ScriptSpace finder engages automatically when the island reads
invalid. Other v3.00/EU statics (island/passed/lock/money) may still need hunting.

**Symptom on mismatched builds:** `island` reads correctly (static `.bss`) but
`onMission` reads a garbage pointer-like value (e.g. `2083456512` / `0x7C2F0600`)
and the title buffer only flickers briefly (`"S"`). The on-mission address above is an
absolute SCM-heap address, so it shifts with disc version and with PSP plugins that
allocate heap (Project2DFX, CheatDevice, …) — first retry on a clean PPSSPP (plugins
disabled) with the v1.05 disc.

**Hunting your build's addresses (Cheat Engine, PPSSPP base-pointer Lua attached):**

1. Title: start a mission and, during its title card, string-scan user memory for the
   full mission name (e.g. `Slacker`). The live buffer clears after the card; GXT copies
   of the same word persist — exclude those by checking the clear. Set the winner as
   `LcsTitleStringAddress` in `appsettings.json`.
2. On-mission: u32 scan — value `0` in freeroam → start mission → *increased value*
   search (expect `1`) → pass mission → *decreased* search (`0`); repeat with a second
   mission to narrow to a handful, then confirm across a PPSSPP restart. Note the SCM
   heap address can move between boots; a static `.bss` flag found via
   "find what accesses" the SCM address is preferable if you can identify one.
   Set the winner as `LcsOnMissionAddress` in `appsettings.json`.

## VCS — ULUS10160 v1.03 (US)

Source: VCSPC public table (`Core/VCS/VCSAddresses.h`, `docs/VCS_ADDRESSES.md`),
measured on ULUS10160 v1.03. PSPRecomp's VCS profile targets the same build.

| Data | PSP address | Type | Notes |
|---|---|---|---|
| ScriptSpace | `0x08BAAB84` | u32 pointer | → loaded SCM globals; global N at `ptr + N*4` (heap, varies per run) |
| `$ONMISSION` | global **789** | u32 | 1 while a mission (or a save) is in progress |
| LatestMissionKey | `0x08BB3D20` | char[8] | GXT key of last *passed* story mission, e.g. `LAN_C01` (8 bytes, compare whole key) |
| MissionsPassed (session) | `0x08BB3D28` | u32 | Zeroed by a load; odd jobs included |
| HudObject (CHud) | `0x08BB3438` | u32 pointer | `+0x2436` HUD draw flag; `+0x2BDC` GXT source of current help line |

### Still unknown: VCS current-mission-title string buffer

Not present in the VCSPC table. **Preferred: the built-in guided finder.**
With PPSSPP running VCS in freeroam (PPSSPP first), run:

```
dist\GtaRpc.exe --find-vcs-title
```

It baselines the CHud object (via the pointer at `0x08BB3438`) and a static
region, then watches for UTF-16LE strings that newly appear when you start a
story mission. Pick the candidate matching the on-screen name; the result is
written to `appsettings.json` as `VcsTitleHudOffset` (CHud hit, boot-stable)
or `VcsTitleStringAddress` (static hit). Restart GtaRpc normally afterwards.

Manual alternative (Cheat Engine on PPSSPP, or PPSSPP Memory Viewer), with
`ULUS10160` v1.03 loaded:

1. Attach CE using the PPSSPP base‑pointer Lua from the PPSSPP process‑hacking docs
   (user memory = base + `0x08800000`).
2. Start the first mission (`Soldier`) and, while its title card is on screen,
   string-scan user memory for `Soldier` — try **UTF-16LE** first (LCS's title
   buffer is UTF-16LE; VCS's is very likely the same), then ASCII/UTF-8.
3. Keep the hit(s) that match the *displayed* buffer: verify it clears after the
   card and refills with `Cleaning House` (mission 2) — GXT table copies of the
   same words will also match and must be excluded by that check, or by
   "find what writes to this address" at mission start.
4. Put the winning PSP address into `appsettings.json` → `VcsTitleStringAddress`
   (e.g. `"0x08B12340"`), restart GtaRpc. Restarting with the address set on a
   mid‑mission save load latches from the next title card onward.

EU candidate for later porting (`ULES00502` v1.02): US→EU cheat‑table delta is
mostly **+0x3C0** (50 entries) with a **+0x3E0** cluster near `0x08BB3Bxx`, so
e.g. `LatestMissionKey` EU candidate ≈ `0x08BB3D20 + 0x3E0 = 0x08BB4100` and
`ScriptSpace` pointer ≈ `0x08BAAB84 + 0x3C0` or `+ 0x3E0` — validate live,
do not trust blindly.
