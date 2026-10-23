# The hlp/spd "greater than 1024" warning

Investigation by hlpworker, 22 Oct 2026. Read-only: no data, pack or script changes. Analysis scripts are in
`research/hlp1024/`. Labels used below: **proven** (code or data shown), **likely** (strong evidence, not tested
end to end) and **unproven** (needs an in-game test).

## Short answer

- **What prints it.** The warning comes from Atlas3K's own native `hlp_spd` build step, not from the game, RPFM or
  CAIME. It is about **spd_data.esf only**. hlp_data.esf has no 1024 limit.
- **What it means.** The game's spd builder keeps its values in a fixed 1024×1024 hex table. On our 1960×1211 map,
  every hex at x ≥ 1024 (the east) or y ≥ 1024 (the far north) has no entry of its own. When the game asks for a
  distance to or from such a hex, it gets "unknown" back (0xFFFFFFFF).
- **What it affects.** The AI's strategic distance guesses: which settlement to attack, where to manoeuvre, where to
  withdraw, where to recruit. It does **not** affect army movement or path-finding itself, which uses a different
  system.
- **Who is affected.** 115 of the 394 land regions have their settlement in the cut-off part (Korea, Japan, Wu,
  Kuaiji, Jianye, Guangling, Langye, Donglai, Liaodong, the Wuhuan/Xianbei north), plus 28 ports. 27 more sit in a
  32-hex strip whose values are mixed up with the cut-off hexes.
- **Not new.** The game's own startpos build (`process_hlp_spd`) produces exactly the same cut-off file. Atlas3K
  copies the game's behaviour on purpose and prints the note to say so. Every 190E build has had this since the map
  grew past 1024 hexes (1478×1133 before the 18 Oct pad, 1960×1211 now).
- **Tested in game (22 Oct, section 6).** With the live spd, 47 % of the AI's distance queries came back
  "unknown", and AI armies in the east and north fought no battles and took no settlements in 9 turns. With a
  full-map spd loaded from a test pack, the unknown rate fell to 9 %. The same eastern and northern armies then
  moved twice as far, fought 20 battles and 18 sieges, and took 18 settlements. The rest of the map behaved the
  same in both runs. The game loaded the 184 MB full-map file without problems.

## 1. Where the warning comes from (proven)

`src/Atlas3K.Core/Campaign/AiPathfinding/AiPathfindingStep.cs:40-41`:

```
if (ppd.Width > SpdBuilder.SparseMapSize || ppd.Height > SpdBuilder.SparseMapSize)
    notes.Add($"map is {ppd.Width}x{ppd.Height}: the game's spd table (CAI_SPARSE_MAP<1024>) folds hexes beyond 1023 onto the last 32 columns/rows; written the same way");
```

On the current map it prints:

```
map is 1960x1211: the game's spd table (CAI_SPARSE_MAP<1024>) folds hexes beyond 1023 onto the last 32 columns/rows; written the same way
```

This is the only 1024 warning in the hlp/spd path:

- `SparseMapSize = 1024` is in `SpdBuilder.cs:18`.
- The `hlp-spd` CLI (used by the mapworker build scripts) does not print the note. It only prints
  `spd: 1022x1024 cells, …`, which is the same limit seen as the box size.
- The note appears when the step runs through `build-campaign` / the terry MCP `build_campaign`.
- No game, RPFM or CAIME log on disk contains a 1024 warning.

CA's own assert for the same condition exists in the kit's `empirecampaign.modder.x64.dll` (strings at
0x1818e8f18, 0x1818e8ff0, 0x1818e8e40). The release game exe has no asserts, so the game never shows it:

```
EMPIRECAMPAIGNAI::CAI_SPARSE_MAP<1024,32,CAI_SIMPLE_PATH_DIRECTORY::ARRAY_WRAPPER,1>::value_ref
  !(x&~(MAP_SIZE - 1))   /   !(y&~(MAP_SIZE - 1))      "Index out of range. Contact Piotr"
  EmpireCampaingAISparseMap.inl(518/519)
```

`value_ref` (0x180600000) tests `x & 0xfffffc00` and `y & 0xfffffc00`. If either is set, it calls the assert
handler, and in this debug-capable DLL it then hits `int3`.

## 2. What the number counts (proven)

The number is **hex coordinates**: map width and height in hexes, not nodes, regions or entries. spd_data.esf is
CA's landmark ("ALT") table. Eight landmark hexes are chosen near the corners and edge midpoints of the map. Every
hex stores 16 numbers: its travel cost to and from each landmark. During the startpos build the game writes these
values into `CAI_SPARSE_MAP<1024,32>`, a 1024×1024 table:

- A coordinate c ≥ 1024 is folded onto 992 + (c & 31), and the last write wins.
- The search's visited set is `CAI_SPARSE_MAP<1024,64>`: c ≥ 1024 shares the flag of 960 + (c & 63). Some hexes are
  therefore never expanded, even inside the box.

Both rules were confirmed by calling the DLL's own functions (`research/hlp_spd/oracle/`, see `docs/hlp_spd.md`).
The file then stores only the box of cells that were written. That box can never pass 1023.

Measured with `research/hlp1024/measure.py` + `regions_out.py`:

| map | grid (hexes) | spd box | passable hexes outside the box | passable in-box hexes with no value | hexes in the folded strips |
|---|---|---|---|---|---|
| vanilla 3k_dlc07_main_map | 892×702 | 61..691 × 64..652 | 0 | 5 | 0 |
| vanilla 8p_main_map | 892×702 | 125..691 × 64..645 | 0 | 6 | 0 |
| 190E before Japan/Champa pad (7 Oct pack) | 1478×1133 | 2..1023 × 95..1023 | 170,303 (31.2 %) | 855 | 31,329 |
| **190E current** (`research/main190/stage_pad`, = 20 Oct build, rebuilt identically today) | **1960×1211** | **2..1023 × 0..1023** | **240,596 (38.9 %)** | **1,089** | **46,390** |
| 3k_guandu_map | 1328×784 | 10..1023 × 0..741 | 79,931 (18.2 %) | 12 | 14,626 |
| WH3 Immortal Empires (comparison) | 1440×970 | **5..1433** × 4..960 | — | — | — |

The WH3 row matters. CA's later engine writes an spd box wider than 1024 for its own big map, so the file format
itself has no 1024 limit. The limit is in 3K's builder.

On 190E, 4 of the 8 landmark slots (3 distinct hexes) lie outside the box: (1856,706) twice, (1950,1158) and (981,1112). Their searches
still run, but only their folded writes survive. Landmarks 2 and 7 are the same hex, so 190E really has 7 landmarks.

## 3. What the engine does with it (proven, except where marked)

**The runtime reader.** I found it in both binaries:

- the kit DLL, at 0x1805946f0;
- the shipped `Three_Kingdoms.exe`, at **0x141d30120**. It is located by the same min-of-16 loop and box checks, and
  the return path is at 0x141d30408: `mov eax, 0xffffffff`.

It takes two hexes packed as `x | y<<16`:

1. If either hex is outside the file's box `[x0..x1]×[y0..y1]`, it returns **0xFFFFFFFF**.
2. If either hex has all 16 values unknown, it also returns 0xFFFFFFFF.
3. Otherwise it returns the estimate: max over the landmarks of min(|out(a) − out(b)|, |in(a) − in(b)|). The exe
   version skips any landmark whose value is unknown.

So every query that touches a hex at x ≥ 1024 or y ≥ 1024 on 190E answers "unknown".

**The loader is not capped.** The loader (DLL 0x180594a80, called from the `/spd_data.esf` load at 0x180596f20)
reads the box and a u32 cell count from the file and sizes its array from that count. It has no 1024 check, and the
reader's bounds are u16. A file with a full 1960×1211 box would therefore be read and indexed correctly. This is
**proven in the DLL**. It is **likely** true of the exe as well, since its reader matches instruction for
instruction, but its loader was not disassembled.

**Who uses the estimate.** The reader has 77 call sites in 55 functions, all in the campaign AI. The strings inside
them identify:

- `CAI::TMS::enough_local_forces_to_capture_immediately`;
- `TMS_COORDINATOR::approximate_distance`, which returns the value as-is;
- `CAI_MANOEUVRES` (5 functions);
- `CAI_INTERFACE_DEBUG::force_attack_settlement` / `force_blockade_port`;
- the TMS *withdraw damaged armies* generator;
- the recruitment query `NEW_FORCE_AT_SETTLEMENT`;
- `CRD::determine_targets`.

The full list is in `research/hlp1024/callers_spd_estimate.txt` and `aftercall.py`. The callers handle 0xFFFFFFFF
in three ways:

- some test `cmp eax,-1` and skip the target;
- many compare it as an unsigned distance against a limit (`cmp eax, limit; jae/ja`), so it counts as out of range;
- some convert it to float for scoring, where it becomes the worst possible distance.

In every case, a target in the cut-off area looks unreachable or infinitely far to these AI routines.

**What it does not touch.** Army movement and the actual path an army walks use `CAMPAIGN_PATHFINDER`. Its
`heuristic_cost` (0x1811fae80) reads its own heuristic cache at pathfinder +0x2d8, not spd. hlp_data.esf
(region-area transitions) also has no 1024 limit: the 179 regions with area centres beyond 1023 are all present
with transitions. Its separate 512 limit is the region count (see `region-limit-512`).

**Other 1024 tables.** The same 1024-hex sparse map type is also used at runtime by other AI systems. The DLL holds
these instances:

- `InfluenceData` and `HIGHEST_INFLUENCE_DATA` (influence maps);
- `SAFE_POSITION_DATA` (AI pathfinder safe positions);
- `ACTION_POINT_COST_ADAPTER`;
- `bool` and `float` maps.

If they fold the same way at runtime, the AI's threat and safe-position maps also overlap the east and north of our
map onto the 992..1023 strip. This is **likely**: same template, same alias rule as the proven spd case, but it was
not traced in the exe. These tables are built in memory, not from a file, so no data change can fix them.

## 4. What breaks in game

This section was written from the code alone. The in-game A/B test in section 6 has since **confirmed** the
first two points: unknown distances, and passive AI in the east and north.

- **AI factions based in the cut-off area** (Korea, Wa/Japan, Wu/Kuaiji/Jianye, Guangling, Langye/Donglai/Beihai,
  Liaodong, Wuhuan/Xianbei north) get "unknown" for almost every strategic distance. Expect weaker target choice:
  - fewer or odd attack/capture tasks;
  - poor "enough local forces" checks;
  - poor reinforcement and withdraw choices;
  - recruitment placement that ignores distance.

  Armies still move and fight normally once given a target.
- **AI factions elsewhere** see targets in the cut-off area as unreachable or very far. They are likely to plan
  fewer campaigns into Wu, Shandong-coast, Korea or Japan settlements, even when those are close. The likely result
  is an under-active east and north.
- **The folded strip** (x or y in 992..1023: 27 settlements, including Beihai, Donghai, Xiapi, Jianan, Tongan,
  Xindu, Kebineng, Tuoba, Budugen, Wuyuan and Dunhuang_resource_1) gets values written by unrelated far-away hexes,
  so its estimates can be wrong in either direction. This also explains the one 190E spd parity oddity in
  `docs/hlp_spd.md`: the 37 tie cells at (973..1023, 670..685) and Dunhuang.
- **What it does not cause:** crashes, invalid moves, wrong army movement range, broken ports or sea lanes, broken
  region adjacency (that is hlp and map_data), or player path-finding problems.

Affected settlements, by commandery (`regions_out.py` on the current dump, box 2..1023 × 0..1023):

- **Outside the box (115 settlements):**
  - 3k_dlc06_liaodong ×2, beihai, donghai, donglai ×2, dongou ×2, guangling ×3, jianan, jianye ×3, kuaiji ×3,
    langye ×2, xindu, yizhou_island ×2, yu;
  - ironic_central_donghai ×2;
  - nomad kebineng ×2, suli ×4, wuhuan_liaoxi ×4, wuhuan_shanggu;
  - all ironic_region_ Korea commanderies (baek, baekje, bukokjeo, buyeo, dongokjeo, dongye, fanhan, goguryeo ×2,
    gyeongju, hanseong, hyunto, jinbeongun, kimhae, lelang ×2, tamna, xi, ye);
  - south_kuaiji ×2, south_wu ×3;
  - all ironic_wa_ Japan regions (futana, izumo, kenu, koshi, kuna, michinoku, owari, tsukushi, yamato).
- **Ports outside the box:** 28.

The in-game check proposed here was run; see section 6.

## 5. Options (proposals only; the user decides)

| # | option | what it fixes | cost / risk |
|---|---|---|---|
| A | **Leave it.** This is exactly what the game's own build produces. | nothing | 0. The AI stays blind past x/y 1023, as it has been since the map passed 1024. |
| B | **Unfolded full-box spd from Atlas3K.** A new `SpdBuilder` mode skips the 1024 fold and uses the normal search (already used for maps ≤ 1024), then writes a box of 2..1958 × 0..1210. | Every hex gets real landmark values, so the AI's strategic distances work map-wide. The reader and loader accept it (proven in the DLL; WH3 ships a >1024 box). | Small code change plus a flag. spd grows from about 81 MB to about 150 to 190 MB (raw, in the pack), and the game holds about 150 MB in RAM instead of about 65 MB. The startpos build must **not** regenerate spd (`process_hlp_spd` off for spd, or put the Atlas3K file back after the build). Needs an in-game A/B (≈1 h) for load, memory and AI activity. Does not fix the in-memory influence/safe-position maps (option D). |
| C | **Smaller map: ≤ 1024 hexes in both directions.** | everything, including the runtime maps | Not realistic. The map is 1960 wide, so it would mean halving the hex scale and redoing the map, regions and startpos. |
| D | **Engine patch (Script Extender)** of the runtime `CAI_SPARSE_MAP<1024,…>` instances (influence, safe position, AP cost). | the in-memory AI maps | Large and risky research. The 1024 / 32 / 64 constants are compiled into many inlined template functions. Only worth it if B shows that AI still underperforms in the east. |
| E | **Re-pick landmarks.** Choose the 8 landmarks inside 0..1023 so none are wasted (today 4 of the 8 slots are outside the box, and 2 of them are the same hex). | slightly better estimates *inside* the box | Small. Only possible with B's native writer, and the game would disagree with it if it rebuilt spd. Gains little on its own. |

**Recommendation:** B. The in-game A/B (section 6) showed it works: the game loads the file, the unknown rate drops
from 47 % to 9 %, and the eastern and northern AI acts like the rest of the map. Still to do:

- add the full-map mode to Atlas3K's `SpdBuilder` (the test file came from a standalone tool);
- keep the startpos build from overwriting spd;
- watch memory and AI behaviour over a longer campaign.

Decide on D only if some AI weakness remains in the east. A needs no work, but keeps a blind spot that covers 39 %
of the map.

## 6. In-game A/B test (22 Oct 2026, proven)

**Results at a glance.** Same base save (190, Cao Cao, turn 1), turns 1 to 10, sandboxed game. A = live 1024-box spd,
B = full-map spd from a test pack:

| Measure | A: live spd (box 2..1023 × 0..1023) | B: full-map spd (box 2..1955 × 0..1207) | Change |
|---|---:|---:|---|
| Game loads the file | yes | **yes**, 184 MB, no errors in 9 turns | — |
| AI spd distance queries | 102.3 M | 84.3 M | 18 % fewer |
| Answered "unknown" (0xFFFFFFFF) | **47.3 %** | **8.8 %** | −38.5 points |
| Unknown because a hex lay outside the box | 44.4 M | 108 | gone |
| East/north AI: mean move per turn | 4.9 hexes | 9.7 hexes | ×2 |
| East/north AI: armies idle | 69 % | 49 % | −20 points |
| East/north AI: battles / sieges | 0 / 0 | 20 / 18 | from none |
| East/north AI: settlements changing owner | 0 | 18 | from none |
| Rest of map (control): mean move per turn | 9.1 hexes | 9.4 hexes | ≈ same |
| Rest of map (control): settlements changing owner | 69 | 66 | ≈ same |

**Setup**

- **Build.** The test ran against the final 190 build of 22 Oct: `!!190_expanded_region_test.pack` md5
  `59fe26ef78cfeb87b1635e24fe291f88` (release == _native, after spworker's round 4). Its `pathfinding.ppd`,
  `map_data.esf` and `spd_data.esf` were re-extracted at grant time and were md5-identical to the inputs of the test
  file.
- **Sandbox.** Everything ran in the new Sandboxie-Plus box **Hlp1024**, created with the user's OK. It uses the same
  settings as Coop2: `FileRootPath D:\Sandbox\%USER%\%SANDBOX%`, so the box root is
  `D:\Sandbox\<user>\Hlp1024`.
- **Launch.** `research/hlp1024/probe/box_launch.ps1` writes `hlp1024_mods.txt` only into the box's copy of the game
  root. It lists the user's TKModManager mods, plus `add_working_directory` for the bridge pack and `tw3k_mcp.pack`.
  For run B it also adds the test pack `zz_hlp1024_spd_full.pack` as the **first** mod line, loaded from its own
  working directory `research/hlp1024/testpack`. The script then starts the game with
  `Start-Process Start.exe "/box:Hlp1024 <exe> hlp1024_mods.txt;"`. This avoids the `/dir:` quoting bug seen on this
  Sandboxie.
- **Steam.** The boxed game started and played **without any boxed Steam**. Only the host Steam was running.
- **Bridge.** `research/hlp1024/probe/boxdrive.py` runs the stock total-war-3k tool bodies (new campaign, end turn,
  eval, save, dilemma, post battle) through `Bridge(<box copy of the game root>)`, the same way sebugs' `mpb.py`
  drove the LocalCoop client. The MCP server itself stayed pointed at the real game folder.
- **New-campaign workaround.** 190E's custom new-campaign screen hides the vanilla Start button, so `tw_new_campaign`
  failed. After selecting Cao Cao I made the hidden button visible by eval, in the boxed test game only, and
  `ncstart.py` ran the rest of the tool. That rest skips the intro, dismisses the start events and sets research
  cooldown 10000.
- **Probe.** `research/hlp1024/probe/spd_probe.py` is a read-only Frida hook on the spd estimate (exe RVA 0x1d30120,
  prologue checked). It counts calls, 0xFFFFFFFF answers and out-of-box endpoints per caller. Two lessons:
  - Attached from **outside** the box, Frida killed the boxed game ("refused to load frida-agent, or terminated
    during injection").
  - Started **inside** the box (`Start.exe /box:Hlp1024 python spd_probe.py … --pid <pid>`), it attached cleanly.
    It must target the PID.
- **Per-turn snapshot.** `probe/snapshot.lua`, run through eval, records every AI army (position, besieging, battles
  and sieges fought) and every region owner. The probe's and the snapshot's Z:\ output lands in the box's Z:\ copy;
  it was copied to `research/hlp1024/runs/` afterwards.
- **Same rules in both runs.** `probe/clear_blockers.py` handled every blocking panel the same way:
  - dilemmas: choice 1;
  - AI diplomacy offers: Reject, or Acknowledge for results;
  - AI attacks on the player: auto-resolve, then Continue;
  - events and advisor: dismissed.
- **Runs.** A fresh 190 Cao Cao campaign was autosaved on turn 1 and copied to `zz_hlp1024_base.save` inside the box.
  - **Run A** (live spd) continued that campaign to turn 10.
  - **Run B** (full-map spd) restarted the boxed game with the test pack first, loaded `zz_hlp1024_base`, and played
    to turn 10.
  - The DLL shows spd is read from `campaign_maps/<map>/spd_data.esf` in the CAI_INTERFACE constructor and is never
    saved, so the same save works for both runs.
- **Test file.** `research/hlp1024/spdfull` uses the same landmarks, grid and costs as Atlas3K, but runs a plain
  full-map Dijkstra with no 1024 fold. Its box is 2..1955 × 0..1207, it is 184,295,923 bytes, and inside the old box
  94.4 % of its values equal the live file's.
- **Cleanup.** Nothing was written to the real data\, game or save folders. The two test saves were moved to
  `F:\TerryClone_pack_backups\hlp1024_spd_ab_saves_20261022`.

**Probe: what the AI got back.** Totals over each run:

| | A: live spd | B: full-map spd |
|---|---|---|
| box loaded by the game | 2..1023 × 0..1023 | **2..1955 × 0..1207** |
| spd queries | 102,285,336 | 84,335,363 |
| answered 0xFFFFFFFF | 48,429,740 (**47.3 %**) | 7,396,292 (**8.8 %**) |
| queries with an endpoint outside the loaded box | 44,399,440 (all unknown) | 108 (map-edge hexes, all unknown) |
| AI call sites seen | 37 | 37 |

- **Who asks.** Two call sites make about 97 % of all queries: exe+0x1d3ebaf (in function 0x141d3eb20) and exe+0x1d4d2c8
  (in 0x141d4d160).
  - In B, the second site never gets an unknown.
  - The first still gets 10.4 % unknowns with both ends inside the box. Those are probably truly unreachable pairs;
    A shows a similar 3.9 % of all queries.
- **Fewer queries.** B made 18 % fewer queries than A over the same turns.

**Snapshots: AI armies, turns 2 to 10.** "Outside" uses the live box (2..1023 × 0..1023) for both runs, so it
counts the same hexes in each:

| Turns 2–10 | East + north, A (live spd) | East + north, B (full-map spd) | Control (rest of map), A | Control (rest of map), B |
|---|---:|---:|---:|---:|
| Army-turns sampled | 252 | 271 | 1,025 | 996 |
| Mean move per turn | 4.9 hexes | **9.7 hexes** | 9.1 hexes | 9.4 hexes |
| Armies idle (did not move) | 69 % | **49 %** | 46 % | 48 % |
| Battles fought | **0** | **20** | 89 | 79 |
| Sieges fought | **0** | **18** | 88 | 69 |
| Settlements changing owner | **0** | **18** | 69 | 66 |

How to read it:

- **First two columns:** the AI armies in the east and north, with the live spd and then with the full-map spd.
- **Last two columns:** the same comparison for the rest of the map, which is the control.

**Conclusion (proven for this sample).**

- **The 1024 box blinds the AI.** With the live spd, the AI in the east and north is close to inert: half the
  movement, two-thirds of its armies idle, and no battle, siege or capture in 9 turns.
- **A full-map spd fixes it.** That AI then moves as far as AI anywhere else and takes 18 settlements.
- **The control holds.** Inside the old box, the AI behaves the same in both runs (within run-to-run noise), so the
  difference is the spd.
- **Limits.** This is one sample per run and covers only 9 turns; dilemmas, battles and diplomacy are random. Memory
  use and behaviour over a long campaign were not measured.

## 7. Soak test: about 30 turns, memory and AI (22 Oct 2026, evening)

**Setup.** The same Hlp1024 box, base save, probe, snapshots and blocker rules as section 6, plus a host-side memory
sampler every 30 s (`probe/mem_sampler.ps1`).

- **B (full-map spd)** played turns 1 to 31.
- **A (live spd)** played turns 1 to 19, when the player's faction (Cao Cao) was destroyed.

Two notes on the data:

- **B's AI numbers stop at turn 21.** From turn 22 the game state was changed by hand: Cao Cao's regions changed
  outside the AI turns.
- **Turns 2 to 19 are compared below,** a range clean and complete in both runs.

| Measure (turns 2–19) | A: live spd | B: full-map spd |
|---|---:|---:|
| spd box loaded | 2..1023 × 0..1023 | 2..1955 × 0..1207 |
| AI spd queries (whole run) | 207.0 M | 198.0 M |
| answered "unknown" | **53.5 %** | **10.1 %** |
| East/north AI: army-turns | 645 | 677 |
| East/north AI: mean move per turn | 4.7 hexes | **10.2 hexes** |
| East/north AI: idle | 72 % | **45 %** |
| East/north AI: battles / sieges | **0 / 0** | **65 / 49** |
| East/north: settlements changing owner | **0** | **38** |
| Rest of map: mean move per turn | 10.7 hexes | 10.3 hexes |
| Rest of map: battles / sieges | 236 / 170 | 239 / 166 |
| Rest of map: settlements changing owner | 141 | 140 |

**Memory.** Whole run, `Three_Kingdoms.exe` in the box:

| Measure | A: live spd (60 min, turns 1–19) | B: full-map spd (61 min, turns 1–31) |
|---|---:|---:|
| private bytes, peak | 11,641 MB | 11,247 MB |
| working set, peak | 5,236 MB | 5,158 MB |
| private bytes after load (+10 min) | 10,712 MB | 10,770 MB |
| private bytes at the end | 11,618 MB | 11,163 MB |
| growth after load | ≈ 181 MB / 10 min | ≈ 89 MB / 10 min |

**Stability.** Neither run crashed.

- In A the run ended because the player faction was destroyed on turn 19, not because of a game fault.
- Both runs show the same recurring bridge error on some end-turn calls (`tw3k_mcp.lua:1143`, retried fine), so it is
  not spd related.

**Conclusion.**

- **AI.** Over 18 turns, the full-map spd keeps the eastern and northern AI as active as the rest of the map. The live
  spd leaves it inert: 0 battles, 0 captures. The control region is unchanged (140 vs 141 captures).
- **Memory.** The extra ~90 MB the bigger table needs does not show above run-to-run noise. B's peak and growth were
  lower than A's.
- **Limits.** One sample per run. B covers more turns in the same time, so per-turn memory is not directly
  comparable. No run went past turn 31.

**Separate decision: the Guandu map.** 3k_guandu_map is 1328 × 784, and its spd (game- or Atlas3K-built before
today) is folded the same way: box 10..1023 × 0..741, 79,931 passable hexes (18.2 %) outside it.

- The same fix applies there: rebuild with `hlp-spd --spd full` for that map, and keep its startpos build from
  regenerating spd. `build_guandu_sp.sh` uses process_hlp_spd TRUE.
- It needs its own install and test, and the user's decision.

**Guandu status (22 Oct, late).**

- **Staged, not installed.** The full-map Guandu spd is staged in `research/hlp1024/install_spd_full_guandu`: box
  10..1284 × 0..741, md5 `43851783…`.
  - Atlas3K's `--spd game` build matches the live game-built file on 99.995 % of values.
  - The install dry run on region_test `a7b008e5` passed.
- **No in-game A/B possible yet.** The Guandu chapter is Cao Cao only by design (PLAN_GUANDU.md: "198, Cao Cao
  only").
  - A boxed start, and frontendworker's normal player-route start, both had 1 of 45 factions alive and 79 of 106
    regions abandoned.
  - With no AI faction, the AI never queries spd: the probe saw 0 calls.
  - The test (`research/hlp1024/probe/ncstart_guandu.py`, same A/B as section 6) waits until Guandu has a real AI
    roster.
- **Only in Guandu.** The fold matters for AI play only. With no AI there it costs nothing until a roster is added.
- **The main map is installed.** The main-map full spd went into region_test (`a7b008e5`, spd md5 `baef4b82…`) on
  22 Oct. Startpos builds are guarded by `research/hlp1024/spd_guard.py` (spworker; mapworker_build.sh).

## Files

- `research/hlp1024/measure.py`: box, landmarks, out-of-box and folded counts per map (read-only).
- `research/hlp1024/regions_out.py`: names of the settlements/ports outside the box or in the strip.
- `research/hlp1024/callers.py`, `aftercall.py`, `fnstrings.py`, `exports.py`, `strat.py`: DLL caller, string and
  export tools.
- `research/hlp1024/callers_spd_estimate.txt`: the 77 call sites of the spd estimate.
- `research/hlp1024/exe_disasm.py`, `exe_find_reader.py`: locate and show the reader in `Three_Kingdoms.exe`.
- `research/hlp1024/g190cur.regions.txt` / `.types` / `.areas`: grid dump of the current map
  (`hlp-spd --only spd --dump-grid`, no `--out`; nothing installed).
- `research/hlp1024/spdfull/`: the standalone full-map (unfolded) spd generator used for run B (test only).
- `research/hlp1024/testpack/zz_hlp1024_spd_full.pack`: the run-B test pack (never in data\).
- `research/hlp1024/probe/`: `box_launch.ps1`, `boxdrive.py`, `ncstart.py`, `clear_blockers.py`, `run_turns.sh`,
  `run_until.sh`, `spd_probe.py` (read-only Frida), `snapshot.lua`.
- `research/hlp1024/spd_guard.py`: `check` (layout) / `restore` (delete + add + md5) for packs; `install_spd_full/` the staged install.
- `research/hlp1024/probe/mem_sampler.ps1`; soak data `runs/SA*`, `runs/SB*`, `runs/soak_summary.txt`.
- `research/hlp1024/analyze.py` (`A:2:10 B:2:10`) and `research/hlp1024/runs/`: raw probe JSONL, per-turn TSV
  snapshots, turn logs and summaries for both runs.
