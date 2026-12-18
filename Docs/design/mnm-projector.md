---
title: MnM Projector
covers:
  - ModScripts/*.cs
checked: 2026-12-17
---

# MnM Projector

How the projector builds and repairs, where its parts come from, and what the server decides. The review behind most of this is hub [GVK-Settings#790](https://github.com/GV-Server-Mods/GVK-Settings/issues/790); the boost ownership rule is [#807](https://github.com/GV-Server-Mods/GVK-Settings/issues/807).

## A job

1. **Activate.** The server checks the start rules (`Logic.CanConstruct`): the grid is parked (under 2 m/s, a station is not needed), the projector has an owner, that owner leads the grid (same faction as its main owner, or the same player), enough of the projection is built (`Built_Percentage`), and building has a builder for `Build_Mode` (see [Building](#building-the-projection-reader-and-the-builder); in survival that means Multigrid Projector (MGP) on the server unless `Build_Mode` is `Vanilla`). Repairs need no MGP.
2. **Collect.** The job lists the projected blocks it can build and the damaged or dented blocks on every grid joined to the projector's by rotors, pistons and hinges. Blocks that need a DLC the projector's owner lacks are set aside and named on the panel.
3. **One block at a time.** A short start delay, then each block takes its own time: its build time from the definition, divided by the world's welder speed, times `Base_Time_Multiplier`, and divided by `Boost_Multiplier` while boosted. Fractions of a second carry to the next block, so short blocks share a second. A repair takes the share of that time, in whole seconds rounded down, that the block's build level is missing. Damage and dents leave the build level full (only grinding lowers it), so damaged blocks take no time and are welded `Zero_Construction_Time_Blocks_Per_Pass` a second, as in the live release before #790 (owner, 2026-12-13: not a change players should see).
4. **Builds like a hand weld.** The game places the block at its first stage; the mod takes that first component from cargo, moves the rest into the block, welds it to full and resets its dents. The block keeps the owner the game gives it, so MGP's hotbar repair keeps its links. A block placed but short of parts stays a construction site and comes back as a repair.
5. **Waits for components.** When nothing left can be done, the job waits up to `Wait_For_Components_Seconds`, looks again every 5 seconds and lists on the panel each component cargo is short of, up to three, one per line (`Still short: 7 Steel Plate`; any more end in `Still short of 2 more components`). The log gets one line when the wait starts or the shortfall changes, with what cargo holds against what the remaining blocks still need (`short 7 Steel Plate (cargo has 233, the block still needs 240)`). A block starts only when cargo holds everything it still needs, so one big stage, such as a turret's last 240 Steel Plate, can hold the job with plenty of plates in cargo. Then it ends as `Missing_Components`. Components taken from cargo during a block's timer send that block back to the queue.
6. **Ends.** Before reporting `Completed`, the job resets dents made after it started, a slice of armor blocks per second. A split or merge mid-job collects again and carries on.

In creative the job needs no cargo and keeps its timers.

## Where parts come from

Any block with an inventory on the projector's grid and the grids connected to it (connectors, rotors), except refineries, gas generators, tanks, power producers and drills, and except blocks owned by the projector owner's enemies. With a `ContainerTag` set, only blocks with the tag in their name. See `InventoryHelper.IsValidInventoryBlock`.

## Building: the projection reader and the builder

`Build_Mode` picks two parts for each job, in `BuildPath` (`ModScripts/BuildPath.cs`):

- **Projection reader** (`IProjectionReader`): lists the projected blocks and says which can be built now, which one a player started welding (finished as a repair) and which are already welded (dropped). `MgpProjectionReader` reads every subgrid through MGP's API. `VanillaProjectionReader` reads the projector's one projected grid and leaves started or hand-welded blocks waiting in the queue.
- **Builder** (`IBuilder`): places one block at its first stage. `MgpBuilder` calls the projector's `Build` with the subgrid index, which MGP takes over. `VanillaBuilder` calls the game's own projector `Build`, which the game refuses in survival since the ~2026-11-20 hotfix: it wants a character or ship welder holding the first component as the builder, and the M&M names the projector.

The search loop (`BlockSource.GetActiveBlock`) and the steps after placing (first component from cargo, stockpile, weld, dents, in `Job.MoveAndBuild`) are the same for every mode. A job takes its reader and builder at Activate.

| `Build_Mode` | Reader | Builder |
| --- | --- | --- |
| `Auto` | MGP if loaded, else vanilla | MGP if loaded; else vanilla in creative; else none |
| `MGP` | MGP if loaded, else vanilla | MGP if loaded, else none |
| `Vanilla` | vanilla | vanilla |

With no builder the M&M repairs only, and the panel and Check Missing Comps say building needs MGP. With MGP loaded, MGP turns every projector `Build` call into its own, so `Vanilla` still builds through MGP; the server logs that once. To see whether a game update lets the vanilla build work again, set `Vanilla` on a world without MGP and print in survival.

**To swap a builder** after a game update: write a class that implements `IBuilder` (and `IProjectionReader` if the projection must be read another way), and return it from `BuildPath.Builder` (and `BuildPath.Reader`). A new mode also needs its name in the `BuildMode` enum and in `Build_Mode`'s choices in `Config.cs`. The job, the search loop and the panel stay as they are. The reader also lists blocks for Check Missing Comps on a client, which gets `Build_Mode` with the server's config.

## What the server decides

- **Settings.** A player's terminal change is a request: the server applies terminal fields only, from players with access to the projector, and sends anyone else the real settings back.
- **Boost.** The Boost button asks the server to spend a number of `Boost_Consumption_Item` from the projector's grid, from blocks that are not the buyer's enemy. The server takes them and adds `Boost_Time_Increase_Amount_Seconds` for each. Boost time runs down only while a block is being worked on and Enable Boost is on. If `Boost_Consumption_Item` is not a valid physical item, boost is off for the world and the button refuses.
- **Start state.** The server works out whether a job may start and syncs it (`Logic.StartStateSync`, a `MySync`); every player's Activate button follows it, and the server checks again when the press arrives, telling the player why if it refuses.
- **Info text** goes only to players with that terminal open.
- **Color Blocks** recolors on the server, a slice of blocks per tick, skipping blocks already right, for players with access, once per cooldown.

The server writes the settings into the block's mod storage whenever a setting or boost changes (`Logic.SaveNow`), every 10 seconds while a build or boost timer runs (`Logic.RunSecond`), and in `Logic.IsSerialized` when the game calls it (the composite logic skips `IsSerialized` when another mod attaches a second game logic to the projector); the storage component is created at load (`Logic.LoadSettings`), not during a save. Their protobuf field numbers (`Settings.cs`) are what saved blocks hold: never renumber them, and never reuse 10.

## Config

`Config.xml` in the world's storage folder for the mod; the server sends it to players. Every option's XML name, range and default live in one table in `ModScripts/Config.cs`, and the server's own file overrides the defaults.

| Key | Range | Default | What it sets |
| --- | --- | --- | --- |
| `Boost_Consumption_Item` | Any physical item ID | `MyObjectBuilder_Component/ZoneChip` | The item boost costs; an unknown or non-physical item switches boost off for the world |
| `Boost_Time_Increase_Amount_Seconds` | `0`–`86400` | `600` | Boost time bought per item (seconds) |
| `Boost_Multiplier` | `1`–`100` | `1.5` | How much faster blocks go while boosted (at least `1`, so boost never slows a build) |
| `Base_Time_Multiplier` | `0.01`–`100` | `1.1` | Scales every block's time |
| `Built_Percentage` | `0`–`1` | `0` | Share of the projection that must be built before a job may start (`0` for none) |
| `ContainerTag` | Any string | `[mnm]` | Name tag a block needs for its parts to count (empty for none) |
| `Zero_Construction_Time_Blocks_Per_Pass` | `1`–`100` | `25` | Most blocks one pass works through when they take no time |
| `Wait_For_Components_Seconds` | `0`–`86400` | `1800` | How long a job waits for components before it ends (`0` ends at once) |
| `Build_Mode` | `Auto`, `MGP`, `Vanilla` (any case) | `Auto` | Which builder places projected blocks (see [Building](#building-the-projection-reader-and-the-builder)) |

Out-of-range values clamp to the nearest limit; `NaN`, empty numbers and wrong types fall back to the default, and an unknown `Build_Mode` becomes `Auto`. The server logs one line per fix (`M&M Config.xml: <key> was <read>, using <used>`); clients re-run the same clamp silently on what the server sends. A missing `Config.xml` is written with the defaults, and a file lacking any option keeps its values and is written back with the missing options added at their defaults, logging one line naming them.

## Where the code lives

All in `ModScripts/`:

- `Logic.cs`: the block's game logic: load, the 100-tick check, the start rules and start state, Activate, terminal changes from players, boost purchases, and saving the settings.
- `Job.cs`: one projector's job (class `Job`, owned by `Logic`): the queue, the timers, the component wait, the loop that builds and repairs, and the end-of-job log line.
- `Panel.cs`: the info text and the players it is sent to (part of `Logic`).
- `Session.cs`: the session: the once-a-second run of every M&M, the config and boost item, the viewed-terminal ping and Color Blocks.
- `Terminal.cs`: the terminal controls and what they read and change (part of `Session`).
- `BuildPath.cs`: the projection readers and builders, and `BuildPath`, which picks them for `Build_Mode`.
- `BlockHelper.cs` (the block list and its search loop, `BlockSource`, and the MGP agent), `InventoryHelper.cs` (cargo), `Comms.cs` (network), `Config.cs`, `Settings.cs` (saved data) and the `MGP *.cs` API files.

## Tests

The setk scenarios in [setk-mod-tests](https://github.com/Blaylock1988/setk-mod-tests) `MnM/` cover the timer, the damage batch (`mnm-light-damage-batch`), dents, creative, the component wait, splits, the start state, server-side boost and `Build_Mode` (`mnm-build-mode`). The MGP ones (`scenarios-mgp/`) run headless with MGP's plugin loaded into the engine (`setk-mgp.ini`, `SIM_PLUGINS`); `mnm-mgp-mixed-print` needs the game (`setk live test`) for its owned DLC block.
