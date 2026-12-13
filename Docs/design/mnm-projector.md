---
title: MnM Projector
covers:
  - ModScripts/*.cs
checked: 2026-12-13
---

# MnM Projector

How the projector builds and repairs, where its parts come from, and what the server decides. The review behind most of this is hub [GVK-Settings#790](https://github.com/GV-Server-Mods/GVK-Settings/issues/790); the boost ownership rule is [#807](https://github.com/GV-Server-Mods/GVK-Settings/issues/807).

## A job

1. **Activate.** The server checks the start rules (`Logic.CanConstruct`): the grid is parked (under 2 m/s, a station is not needed), the projector has an owner, that owner leads the grid (same faction as its main owner, or the same player), enough of the projection is built (`Built_Percentage`), and, in survival, building has Multigrid Projector (MGP) on the server. Repairs need no MGP.
2. **Collect.** The job lists the projected blocks it can build and the damaged or dented blocks on every grid joined to the projector's by rotors, pistons and hinges. Blocks that need a DLC the projector's owner lacks are set aside and named on the panel.
3. **One block at a time.** A short start delay, then each block takes its own time: its build time from the definition, divided by the world's welder speed, times `Base_Time_Multiplier`, and divided by `Boost_Multiplier` while boosted. Fractions of a second carry to the next block, so short blocks share a second. A repair takes the share of that time, in whole seconds rounded down, that the block's build level is missing. Damage and dents leave the build level full (only grinding lowers it), so damaged blocks take no time and are welded `Zero_Construction_Time_Blocks_Per_Pass` a second, as in the live release before #790 (owner, 2026-12-13: not a change players should see).
4. **Builds like a hand weld.** The game places the block at its first stage; the mod takes that first component from cargo, moves the rest into the block, welds it to full and resets its dents. The block keeps the owner the game gives it, so MGP's hotbar repair keeps its links. A block placed but short of parts stays a construction site and comes back as a repair.
5. **Waits for components.** When nothing left can be done, the job waits up to `Wait_For_Components_Seconds`, looks again every 5 seconds and lists on the panel each component cargo is short of, up to three, one per line (`Still short: 7 Steel Plate`; any more end in `Still short of 2 more components`). The log gets one line when the wait starts or the shortfall changes, with what cargo holds against what the remaining blocks still need (`short 7 Steel Plate (cargo has 233, the block still needs 240)`). A block starts only when cargo holds everything it still needs, so one big stage, such as a turret's last 240 Steel Plate, can hold the job with plenty of plates in cargo. Then it ends as `Missing_Components`. Components taken from cargo during a block's timer send that block back to the queue.
6. **Ends.** Before reporting `Completed`, the job resets dents made after it started, a slice of armor blocks per second. A split or merge mid-job collects again and carries on.

In creative the job needs no cargo and keeps its timers.

## Where parts come from

Any block with an inventory on the projector's grid and the grids connected to it (connectors, rotors), except refineries, gas generators, tanks, power producers and drills, and except blocks owned by the projector owner's enemies. With a `ContainerTag` set, only blocks with the tag in their name. See `InventoryHelper.IsValidInventoryBlock`.

## What the server decides

- **Settings.** A player's terminal change is a request: the server applies terminal fields only, from players with access to the projector, and sends anyone else the real settings back.
- **Boost.** The Boost button asks the server to spend a number of `Boost_Consumption_Item` from the projector's grid, from blocks that are not the buyer's enemy. The server takes them and adds `Boost_Time_Increase_Amount_Seconds` for each. Boost time runs down only while a block is being worked on and Enable Boost is on.
- **Start state.** The server works out whether a job may start and syncs it (`Logic.StartStateSync`, a `MySync`); every player's Activate button follows it, and the server checks again when the press arrives, telling the player why if it refuses.
- **Info text** goes only to players with that terminal open.
- **Color Blocks** recolors on the server, a slice of blocks per tick, skipping blocks already right, for players with access, once per cooldown.

The server writes the settings into the block's mod storage whenever a setting or boost changes (`Logic.SaveNow`), every 10 seconds while a build or boost timer runs (`Logic.RunSecond`), and in `Logic.IsSerialized` when the game calls it (the composite logic skips `IsSerialized` when another mod attaches a second game logic to the projector); the storage component is created at load (`Logic.LoadSettings`), not during a save. Their protobuf field numbers (`Settings.cs`) are what saved blocks hold: never renumber them, and never reuse 10.

## Config

`Config.xml` in the world's storage folder for the mod; the server sends it to players. Defaults are in `ModScripts/Config.cs`, and the server's own file overrides them.

| Key | What it sets |
| --- | --- |
| `Boost_Consumption_Item` | The item boost costs |
| `Boost_Time_Increase_Amount_Seconds` | Boost time bought per item |
| `Boost_Multiplier` | How much faster blocks go while boosted |
| `Base_Time_Multiplier` | Scales every block's time |
| `Built_Percentage` | Share of the projection that must be built before a job may start (0 for none) |
| `ContainerTag` | Name tag a block needs for its parts to count (empty for none) |
| `Zero_Construction_Time_Blocks_Per_Pass` | Most blocks one pass works through when they take no time |
| `Wait_For_Components_Seconds` | How long a job waits for components before it ends (default 1800, 30 minutes; 0 ends at once) |

A missing key takes its default; the mod writes `Wait_For_Components_Seconds` into an existing file that lacks it.

## Tests

The setk scenarios in [setk-mod-tests](https://github.com/Blaylock1988/setk-mod-tests) `MnM/` cover the timer, the damage batch (`mnm-light-damage-batch`), dents, creative, the component wait, splits, the start state and server-side boost; the MGP ones need the game (`setk live test`).
