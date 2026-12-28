---
title: MnM Projector
covers:
  - ModScripts/*.cs
checked: 2026-12-28
---

# MnM Projector

The MnM (Manufacturing and Maintenance) Projector is a projector block that builds its projection and repairs its ship from connected cargo, with no welders or scripts. It comes in large (`MnMLarge`) and small (`MnMSmall`) with the vanilla projector models and its own icon (`Content/Data/CubeBlocks_Automation.sbc`). Background: hub [GVK-Settings#790](https://github.com/GV-Server-Mods/GVK-Settings/issues/790) and, for boost ownership, [#807](https://github.com/GV-Server-Mods/GVK-Settings/issues/807).

## A job

1. **Start.** The server checks (`Logic.CanConstruct`, `Job.ConstructionInit`): the grid is under 2 m/s (a station is not needed); the projector and grid have owners; the projector's owner is the grid's main owner or in that owner's faction; survival has at least one usable container; `Built_Percentage` of the projection is built; and, with only Allow Building on, there is a builder (see [Building](#building-the-projection-reader-and-the-builder)). With Allow Repairs on and no builder, the job repairs only.
2. **Collect.** The job lists the projected blocks and the damaged or dented blocks on every grid joined by rotors, pistons and hinges, and orders them once ([The queue](#the-queue)). Projected blocks needing a DLC the projector's owner lacks are set aside and named on the panel.
3. **One block at a time** after a 10 s start delay. A build takes the definition's build time / world welder speed x `Base_Time_Multiplier`, / `Boost_Multiplier` while boosted; fractions of a second carry over. A repair takes the share of that time matching the missing build level. Damage and dents leave the build level full, so they take no time and are welded `Zero_Construction_Time_Blocks_Per_Pass` a second, spread over its ticks. Owner: keep that rate, players should not see it change.
4. **Like a hand weld.** The game places the block at its first stage, the mod takes that first component from cargo, moves the rest in, welds it full and resets dents. A new block keeps the owner the game gives it, so Multigrid Projector (MGP) hotbar repair keeps its links. A repair keeps owner and share mode; only an unowned block gets one. A block placed but short of parts stays a construction site and returns as a repair. A block starts only when cargo holds everything it still needs.
5. **Waiting.** A block with missing parts is passed over. Only when nothing in the list can be done does the job wait, up to `Wait_For_Components_Seconds`, then end as `Missing_Components`.
6. **End.** Before `Completed`, a building job collects once more (MGP may still have been scanning), and a repairing job resets dents made since the collect, from the work budget.

Creative needs no cargo and keeps the timers.

### What the panel and the owner are told

- **Panel** (`M&M Info`): `Built 120 of 150 (80%)` (`Repaired` or `Done` by what is allowed), `ETA`, the block in hand, and boost time left. The total keeps blocks done before a re-collect and counts dropped ones. The ETA comes from a running total of per-block times set at collect, so a later boost shows only after the next collect.
- **Waiting:** `Waiting: 12 blocks need Steel Plate x340` for the component cargo is most short of (the amount short, not the whole need), up to two `Also short:` lines, then `Short of N more components`. This also explains a job held by one large stage (a turret's last plates) with plenty in cargo.
- **Chat to the projector's owner** (`Notify_Owner`, owner online): once when a job first waits and once when it ends (`finished (built 12, repaired 4)` or `stopped: <reason>`). Once per job, so a trickle of parts can't flood chat. Stop sends nothing. The server can't write to chat, so the owner's client shows it.

### The queue

Made once per collect (`BlockSource` in `BlockHelper.cs`). The search takes the first block from the front that can be done now; the rest stay in place.

- **Importance.** Fixed in code (`BlockSource.ImportanceGroup`, no config; owner decision):
  1. Ship Core cores and beacons.
  2. Respawn blocks: survival kit, medical room, cryo chamber.
  3. Ship controllers that can steer (`CanControlShip`): an uncontrollable ship matters more than a second battery, and a working M&M already has power.
  4. Power producers, thrusters, weapons (`IMyUserControllableGun`), other ship controllers. Power stays high because a connector-docked ship can run its M&M on the other grid's power.
  5. Other functional blocks, including gyros, suspensions and WeaponCore weapons (the ModAPI sees them as sorters).
  6. Armor (a ground-down armor block's plain `MyCubeBlock` counts).
- **Order inside a group:** repairs, most damaged first, then builds that can start now. So an armor repair waits behind a new battery that touches the ship. Builds that don't touch anything yet (except cores) go with armor, in walk order.
- <a id="cores-first"></a>**Cores first.** A grid without its Ship Core is on the no-core profile, where Ship Core removes a block that breaks a limit and switches off every projector, M&M included. Survival kits and med bays are in no GVK block group, so the core outranks them. A core is a functional block whose subtype Ship Core names (no power or full build needed). Other beacons always rank here too, and are all that does without Ship Core. A core of a different class from one already on the construct keeps its ordinary place (Ship Core removes it). A core that can't be built yet is passed over, never stalling the queue.
  - **Limit:** if a big grid loses its core and blocks round the core's cell, Ship Core removes each block of the path back to it, and a player must place a core by hand. The same can happen while a core waits for parts.
- **Passing over.** A cursor moves past blocks that can't be done; every 5 s it returns to the front, so a block whose parts arrive is next. A full pass with nothing to do is the wait. A block that failed on a blocked cell goes to the back for one more try, then is dropped; one that lost its parts during its timer keeps its place.
- **Build outward.** Builds touching what is built are the first wave; its average position per grid (per subgrid with MGP) is the origin. The walk then always takes the nearest block to the origin that touches a built or earlier block (ties: blueprint order), so the print grows as a dome, not in layers. Blocks the walk can't reach go last. A hole fills from its walls inward; a print off a sprue grows from the sprue tip.
- **Block or PCU limit.** The game refuses silently and the ModAPI can't check the projector owner's limits. A refusal with a free cell and the part in cargo is read as a limit: the block is dropped at once, kept out of later collects of this blueprint, and counted on the panel. Blocks hanging off it wait.

### What a running job survives

- **Split or merge:** collects again and carries on.
- **New blueprint:** collects again with fresh counters. A removed projection also re-collects; repairs carry on.
- **Projector not working** (power, damage, off): pauses; timers, waits and boost hold. On return it re-collects with no new start delay. A pause longer than `Wait_For_Components_Seconds` ends the job.
- **Concealment** (Torch plugin switches the projector off and sets grid entity flag 4; a 100-tick gap over 5 s covers other freezes): paused, and the pause clock stops.
- **Restart:** `Activated` is saved, so the job collects again and runs from a new start delay. A hangared, pasted or printed block (new entity id) does not resume, and keeps boost time only if the original no longer exists.
- **Ends it:** an ownership change, moving over 2 m/s, or changing Allow Repairs or Allow Building.

Saves from before the Start | Stop switch: a block saved with Enable M&M off does not resume, and Allow Repairs never set stays off (`Logic.LoadSettings`).

## Rules

Server-enforced `Config.xml` options (`ModScripts/Rules.cs`). They are worked out only on a Start press or while someone has the terminal open, so an idle panel can be stale; a press is always checked. When several apply, they are reported in this order.

- **One active M&M per construct** (`One_Active_Mnm_Per_Construct`): later ones are refused until the first job ends. Jobs already running when constructs join are not stopped.
- **Combat lockout** (`Combat_Lockout_Seconds`, on by default by owner decision): after a player, owner and friends included, damages any grid of the construct, no M&M starts and a running job pauses, keeping its timers. It doesn't re-collect afterwards, so new damage needs a new Start. A hit counts if the attacker is a player's character or handheld gun, or a player-owned block or grid; NPCs, collisions, deformation, hand welders and hand grinders don't count. A running job notices within a second.
- **Job cooldown** (`Job_Cooldown_Seconds`): any job end, Stop included, holds the whole construct, so two M&Ms can't take turns. Not saved. GVK runs the default, off (owner).

## Repair speed per Ship Core class

`Repair_Speeds` in `Config.xml` slows repairs on chosen Ship Core Framework (Workshop 3552595651) classes, tunable without a mod update:

```xml
<Repair_Speeds>
  <Class Core="LargeBlockBeacon_HeavyCore" Speed="0.2" />
  <Class Core="KHARAK-NO-CORE-ALL-GRID-TYPES" Speed="0.2" />
</Repair_Speeds>
```

- `Core` is the class's core beacon subtype. A coreless grid answers with the no-core profile's `<SubtypeId>`; without a line for it, grinding off the core restores full speed.
- `Speed` is above 0 and at most 1; anything else becomes 1 with a log line. A line with no `Core` is skipped, a repeated `Core` uses the first.
- Only damaged-only repairs (no build time) are slowed: `Zero_Construction_Time_Blocks_Per_Pass` x `Speed` a second, rounded, at least 1 (`Logic.DamagedPerSecond`). Builds and ground-down blocks keep their time. Boost time isn't spent on a damaged-only repair.
- A class with no line, no Ship Core, no selected no-core profile or no answer yet means normal speed; a grid keeps its last answer.
- The panel shows `Repair speed: 20%` below 100%. The table is server only and the speed isn't saved.
- `XmlSerializer` drops XML comments on rewrite, so the file ships an inert example line (`EXAMPLE_CoreBeaconSubtype`, `Config.ExampleCore`), also added to files that lack the table. An empty `<Repair_Speeds />` stays empty.
- A `Core` Ship Core has no class for gets one log warning (Ship Core answers unknown subtypes with the no-core profile, which is how it is told).

**Ship Core API** (`ModScripts/ShipCore.cs`): mod message 3217652398, sent once from Ship Core's `BeforeStart`, so M&M listens in `LoadData`. API major 4, methods `GetGridCore_Binary` (10) and `GetCoreBySubtypeId_Binary` (11); only field 1 (`SubtypeId`) is read. Each answer copies a whole class, so only working M&Ms ask on a timer (every 5 s), and core subtypes are asked once per session. Ship Core's core events aren't used: replacing a core raises neither.

## Terminal

`ModScripts/Terminal.cs` adds, under the projector's controls:

1. **=== ALLOWED WORK ===**: **Allow Repairs** (on for a new block), **Allow Building** (off).
2. **=== JOB ===**: one **Start | Stop** switch and a status line under it. The lit half is `Settings.Activated` (running, waiting or paused). It greys out only when idle and unable to start, since the game can't grey one half.
3. Boost label, **Amount To Spend On Boost**, **Add Boost Time**, assembler list, container tag reminder, **Check Missing Comps**, **Color Blocks**.

- "Start" because "Activate" didn't fit its half; code, config and the action id still say Activate, so saved toolbars work.
- Headings are capital labels between `=` rules (plain labels didn't read as sections). Every label is one line because each line costs about two of height.
- A control is shared by every projector: getters must read the block passed in, and redraw only while that block is shown (`RefreshControls`).

## Toolbar actions

`ModScripts/Actions.cs`; ids are in the README. Each does what its control does, with the same server checks and Start rules.

- Register only when the first M&M block starts (`Logic.UpdateOnceBeforeFrame`), never earlier: adding an action before any projector has built its controls makes the game skip every vanilla projector control (`projector-controls-late-join`, `projector-controls-reload`).
- The old `MnM_Enable`, `_On`, `_Off` ids remain as toggle, Start, Stop for saved toolbars and scripts. They're hidden from ship and character pickers but must stay valid for `ButtonPanel`, or a programmable block's `ApplyAction` can't find them.
- A timer or programmable block has no player, so a refusal shows on the panel only.

## Admin command

`/mnm list`, `pause`, `resume` (`ModScripts/Admin.cs`): read on the typing client, run on the server, which requires promote level Admin or higher and answers only the sender. `list` shows jobs, work spent against `Work_Per_Tick`, and up to 15 jobs (owner, grid, state, blocks left, work a tick). `pause` holds every job (no work, no timers) until `resume` or a restart, and is logged.

## Game-update warning

A game update can break building silently; since a ~2026-11-20 hotfix the game refuses the vanilla projector build from the M&M in survival. With world block limits off, a refusal can only be the game or a limiter plugin. After two such refusals with nothing built in the job, the server logs `M&M WARNING: ...` with game version, `Build_Mode` and MGP version, once per session (`Job.NoteRefusedBuild`). Two, because blocks waiting on the first may be all a small job has.

## Server log

By default only what an admin may act on: errors, `Config.xml` fixes, Ship Core and `Build_Mode` warnings, the game-update warning and `/mnm` pause or resume (hub [GVK-Settings#958](https://github.com/GV-Server-Mods/GVK-Settings/issues/958)). `Log_Jobs` adds per-job lines (waiting and each shortfall change, new blueprint, end), off because they flood. `setk.ini` makes `M&M job on` an error so tests catch one logged while off.

## Where parts come from

Every block inventory on the grid and connected grids, except refineries, gas generators, tanks, power producers, drills and blocks owned by the projector owner's enemies; with `ContainerTag`, only blocks with the tag in their name. Only a block's last inventory is read (an assembler's output). Components match by item id, never subtype name. Contents are cached and re-read when volume, mass or item count changes, or once a minute (`InventoryHelper.cs`).

## Building: the projection reader and the builder

`Build_Mode` picks a reader (lists projected blocks, says which can be built) and a builder (places one), per job (`ModScripts/BuildPath.cs`):

| `Build_Mode` | Reader | Builder |
| --- | --- | --- |
| `Auto` | MGP if loaded, else vanilla | MGP if loaded; else vanilla in creative; else none |
| `MGP` | MGP if loaded, else vanilla | MGP if loaded, else none |
| `Vanilla` | vanilla | vanilla |

With no builder the M&M repairs only and the panel says building needs MGP. MGP takes over every projector `Build` call, so `Vanilla` with MGP loaded still builds through MGP (logged once). To test whether a game update restored the vanilla build, use `Vanilla` on a world without MGP and print in survival. The vanilla reader does not turn hand-started blocks into repairs; they wait in the queue.

To swap a builder, implement `IBuilder` (and `IProjectionReader` if needed), return it from `BuildPath`, and add the mode to `BuildMode` and `Config.cs`.

## What the server decides

- **Settings:** terminal changes are requests; only terminal fields apply, only from players with projector access.
- **Boost:** the server takes `Boost_Consumption_Item` from the grid's and connected grids' non-enemy blocks (no tag needed) and adds `Boost_Time_Increase_Amount_Seconds` each. It runs down only while a block with a timer is worked on. An invalid item turns boost off.
- **Start:** the server syncs whether a job may start (`Logic.StartStateSync`) and re-checks each press.
- **Info text** goes only to players with that terminal open; the first ping must not check for the current screen, or a joined player's panel stays blank.
- **Color Blocks:** server only, 200 blocks a tick, once per 10 s per projector.
- **Send To Assembler:** requires access to the assembler.
- **Saving:** settings go to mod storage on change, every 10 s while a job or boost timer is set, and in `IsSerialized`, which the game skips when another mod adds a second game logic (GVK_Settings does). Make the storage component at load, never during a save. Never renumber `Settings.cs` protobuf fields or reuse 10; 1 and 9 are read once for old saves.

## Server load

- **Idle M&Ms cost nothing.** Clients run no M&M update. Only a running job gets the 100-tick check and a place in the session loop (`useEntityUpdate: false` lets this toggle at run time). An idle one refreshes only on a setting, working-state or ownership change, or while its terminal is open.
- **Work budget.** `Work_Per_Tick` is shared by all M&Ms: 1 per queued block looked at, 10 per block finished, 1 per 4 blocks of dent sweep. They take turns, so many jobs slow each other, not the server. One M&M needs at most 11 a tick, so the default 100 runs nine at full speed. Measured: about 3.5 µs a block looked at, 5 to 10 µs an armor repair, about 0.35 ms for a full budget.
- **Steps** (`Zero_Construction_Time_Blocks_Per_Pass` a second per M&M) spread over the second's ticks; missed steps are dropped.
- **Collect** runs in slices, one a tick, of at least 200 items and sized to end within 300 ticks, inside the start delay. Only copying a grid's block list touches every block at once. 5,000 armor blocks: slices about 47 µs. Check Missing Comps collects in one go.

## Config

`Config.xml` in the mod's world storage, read by the server at load (a change needs a restart) and sent to players. The table in `ModScripts/Config.cs` owns names, ranges and defaults.

| Key | Range | Default | What it sets |
| --- | --- | --- | --- |
| `Boost_Consumption_Item` | Physical item ID | `MyObjectBuilder_Component/ZoneChip` | What boost costs |
| `Boost_Time_Increase_Amount_Seconds` | `0`–`86400` | `600` | Boost time per item |
| `Boost_Multiplier` | `1`–`100` | `1.5` | Boosted speed (never slower than 1) |
| `Base_Time_Multiplier` | `0.01`–`100` | `1.1` | Scales every block's time |
| `Built_Percentage` | `0`–`1` | `0` | Share of the projection built before a job may start |
| `ContainerTag` | String | `[mnm]` | Tag a cargo block needs (empty for none) |
| `Zero_Construction_Time_Blocks_Per_Pass` | `1`–`100` | `25` | No-time blocks per M&M per second |
| `Wait_For_Components_Seconds` | `0`–`86400` | `1800` | Longest wait or pause (`0` ends at once) |
| `Build_Mode` | `Auto`, `MGP`, `Vanilla` | `Auto` | [Which builder](#building-the-projection-reader-and-the-builder) |
| `Work_Per_Tick` | `20`–`10000` | `100` | [Shared work budget](#server-load) |
| `One_Active_Mnm_Per_Construct` | `true`, `false` | `true` | [Rules](#rules) |
| `Combat_Lockout_Seconds` | `0`–`86400` | `60` | [Rules](#rules); `0` is off |
| `Job_Cooldown_Seconds` | `0`–`86400`, decimals | `0` | [Rules](#rules); `0` is none |
| `Notify_Owner` | `true`, `false` | `true` | [Owner chat](#what-the-panel-and-the-owner-are-told) |
| `Log_Jobs` | `true`, `false` | `false` | [Per-job log lines](#server-log); server only |
| `Repair_Speeds` | `<Class Core="..." Speed="..." />` lines | example line | [Repair speed](#repair-speed-per-ship-core-class); server only |

Out-of-range numbers clamp; bad types and unknown choices take the default, each fix logged once. Missing options are written back with defaults. A file that can't be parsed means all defaults and is left untouched.

## Where the code lives

In `ModScripts/`:

- `Logic.cs`: the block: load and save, start rules and state, pause, terminal requests, boost.
- `Job.cs`: one job: timers, waiting, build and repair loop, job log.
- `BlockHelper.cs`: the queue and search (`BlockSource`), the MGP adapter.
- `BuildPath.cs`: readers and builders.
- `MnMSession.cs`: the job loop and work budget, config and boost item, terminal viewer ping, Color Blocks.
- `Panel.cs`, `Terminal.cs`, `Actions.cs`, `Admin.cs`, `Rules.cs`: panel text, controls, toolbar actions, `/mnm`, rules.
- `InventoryHelper.cs` (cargo), `Comms.cs` (network), `Config.cs`, `Settings.cs` (saved data), `ShipCore.cs` (Ship Core API), `Audio.cs` (terminal sounds), `MGP *.cs` (MGP API).

## Tests

This repo's `tests/live/scenarios` holds a few regressions. The main suite is [setk-mod-tests](https://github.com/Blaylock1988/setk-mod-tests) `MnM/`: `scenarios`, `scenarios-mgp`, `scenarios-shipcore` and `scenarios-weaponcore`, each with its `setk*.ini`; MGP runs load the plugin through `SIM_PLUGINS`. Test chat commands are in `tests/live/commands/MnMCommands.cs` (`hitbyplayer` exists because setk's `damage` names no attacker).
