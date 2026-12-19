---
title: MnM Projector
covers:
  - ModScripts/*.cs
checked: 2026-12-19
---

# MnM Projector

How the projector builds and repairs, where its parts come from, and what the server decides. The review behind most of this is hub [GVK-Settings#790](https://github.com/GV-Server-Mods/GVK-Settings/issues/790); the boost ownership rule is [#807](https://github.com/GV-Server-Mods/GVK-Settings/issues/807).

## A job

1. **Activate.** The server checks the start rules (`Logic.CanConstruct`): the grid is parked (under 2 m/s, a station is not needed), the projector and its grid have an owner, the projector's owner leads the grid (same faction as its main owner, or the same player), enough of the projection is built (`Built_Percentage`), and building has a builder for `Build_Mode` (see [Building](#building-the-projection-reader-and-the-builder); in survival that means Multigrid Projector (MGP) on the server unless `Build_Mode` is `Vanilla`). Repairs need no MGP.
2. **Collect.** The job lists the projected blocks it can build and the damaged or dented blocks on every grid joined to the projector's by rotors, pistons and hinges. Blocks that need a DLC the projector's owner lacks are set aside and named on the panel. The queue is put in order once, here (see [The queue](#the-queue)).
3. **One block at a time.** A short start delay, then each block takes its own time: its build time from the definition, divided by the world's welder speed, times `Base_Time_Multiplier`, and divided by `Boost_Multiplier` while boosted. Fractions of a second carry to the next block, so short blocks share a second. A repair takes the share of that time, in whole seconds rounded down, that the block's build level is missing. Damage and dents leave the build level full (only grinding lowers it), so damaged blocks take no time and are welded `Zero_Construction_Time_Blocks_Per_Pass` a second, as in the live release before #790 (owner, 2026-12-13: not a change players should see); they are spread over the ticks of that second, not done in one (see [Server load](#server-load)).
4. **Builds like a hand weld.** The game places the block at its first stage; the mod takes that first component from cargo, moves the rest into the block, welds it to full and resets its dents. The block keeps the owner the game gives it, so MGP's hotbar repair keeps its links. A block placed but short of parts stays a construction site and comes back as a repair.
5. **Waits for components.** When nothing left can be done, the job waits up to `Wait_For_Components_Seconds`, looks again every 5 seconds and says on the panel what it needs: `Waiting: 12 blocks need Steel Plate x340`, for the component cargo is most short of, with the number of queued blocks that need it and the amount cargo lacks; up to two more follow as `Also short: Motor x4`, and any beyond that as `Short of 2 more components`. The line is the short amount, not the whole need: cargo may hold most of it. The log gets one line when the wait starts or the shortfall changes, with what cargo holds against what the remaining blocks still need (`short 7 Steel Plate (cargo has 233, the block still needs 240)`). A block starts only when cargo holds everything it still needs, so one big stage, such as a turret's last 240 Steel Plate, can hold the job with plenty of plates in cargo. Then it ends as `Missing_Components`. Components taken from cargo during a block's timer send that block back to the queue.
6. **Ends.** Before reporting `Completed`, a job that builds collects once more (a projection that was not ready at the last collect, such as MGP still scanning after a load, is caught here), then the job resets dents made after it started, a slice of armor blocks per second.

### What the panel and the owner are told

The panel header is `M&M Info`; the MGP version is no longer printed (a missing plugin shows as `Building needs the Multigrid Projector plugin`). While a job runs it shows `Built 120 of 150 (80%)` (`Repaired` when building is off, `Done` when both are on) and `ETA: 00:05:12`. The built count is the blocks this job has done; the total is that count at the last collect plus the blocks the collect found, so a split or merge keeps the blocks already done. Blocks dropped after failing stay in the total. A DLC the projector's owner lacks reads `3 blocks need a DLC the owner doesn't have: Fire Cover, ...` (the panel is shared by everyone with access, so it says the owner, not "you").

The ETA is the queue's seconds plus the time left on the block in hand and the start delay. `BlockSource` keeps the queue's seconds as a running total (each block's share is set when it first joins the queue and added or taken off as it enters or leaves), so the panel reads a number each second and no pass over the queue is needed. The share is the block's build time, or `1 / Zero_Construction_Time_Blocks_Per_Pass` seconds for a block that takes none. The share was worked out at collect time, so a boost switched on later shows in the blocks still to come only after the next collect; the ETA is an estimate.

**Message to the owner.** The server sends one chat line to the projector's owner, when they are online and `Notify_Owner` is on: `M&M on <grid name>: waiting for Steel Plate x340`, `finished (built 12, repaired 4)` (with `N over a block or PCU limit` when some were set aside, or `nothing needed doing`) or `stopped: <reason>` (blocks that could not be built or repaired, the grid moved, the owner lost the grid, the wait ran out: `ran out of components, still needs Steel Plate x340`). It goes out once when a job first waits (not again if it waits a second time in the same job, so a trickle of components cannot flood the chat) and once when it ends. Switching Enable or Activate off sends nothing: the owner did that. An offline owner gets nothing and nothing is held back for them. The server cannot write into a player's chat, so it sends the text to the owner's client (`DataType.Chat`), whose copy of the mod shows it with `ShowMessage` as `Server`; on a host that is also the owner, it is shown directly.

In creative the job needs no cargo and keeps its timers.

### The queue

Decision 4 (owner, 2026-11-29). `BlockSource.CollectBlocks` makes the queue once per collect; the search loop then takes the first block that can be done now and sends the ones that can't to the back.

- **Repairs lead, then builds.** Repairs are mostly instant and the ones that matter should not wait behind a long print.
- **Repair order.** Three groups: power producers, thrusters, weapons (`IMyUserControllableGun`) and ship controllers; then every other functional block; then armor. Within a group the most damaged first (lowest integrity share). Armor ground down far enough gets a plain `MyCubeBlock` as its `FatBlock` (`MySlimBlock.UpdateVisual`), so a plain `MyCubeBlock` counts as armor. A WeaponCore weapon is a conveyor sorter to the ModAPI and can't be told from any other sorter, so it sits in the second group.
- **Build outward.** The reader marks each queued build that touches what is built (MGP `Buildable`, vanilla `BuildCheckResult.OK`). A breadth-first walk over the blueprint's cells starts from those and goes outward, so each block touches a built block or one earlier in the list; blocks that touch nothing keep their order at the end. The cells are per grid: with MGP each subgrid is walked on its own, by its grid index. The walk runs in slices with the rest of the collect (see [Server load](#server-load)).
- **Over a block or PCU limit.** The game refuses such a block without a word once its timer ends. The ModAPI has no check for it: `IMyShipWelder.IsWithinWorldLimits` needs a welder and tests the welder's own builder, while the projector tests the projector owner's limits (`MyProjectorBase.Build` calls `MySession.IsWithinWorldLimits`, which the ModAPI does not expose). So the job reads the refusal itself: the cell was free and the first component was in cargo when the build was asked for, so a refusal must be a limit (or a limiter plugin removing the block). The block is dropped at the first refusal, with no retry, so it costs one timer; it is kept out of later collects of the same blueprint (the end-of-job collect would otherwise bring it back) and listed on the panel as `N blocks are over a block or PCU limit`, apart from `could not be built`. The job counts them in `Job.myOverLimitBuilds`, apart from the failed builds. A block that only touches an over-limit block can't be built either, and the job waits on it like on any block that hangs off one that is missing.

### What a running job survives

- **A split or merge** collects again and carries on.
- **A new blueprint** (C4). The game makes a new projected grid for each blueprint, so the job watches `Projector.ProjectedGrid` once a second. A different one means a new blueprint: the job collects again and its counters (built, repaired, dropped, the wait) start over, with one log line. A removed projection collects again too (repairs carry on).
- **The projector stopping** (U5: power, damage, switched off). The job pauses: the panel shows `Paused: projector not working` and how long until it stops; the block timer, the start delay, the component wait and the boost all hold, and the M&M stays switched on. When the projector works again the job collects again (the game drops the projected grid while the projector is off and makes a new one when it is back) and carries on with no new start delay: the time already spent on the current block counts toward the next. A pause longer than `Wait_For_Components_Seconds` ends the job (`Stopped: the projector was not working for ...`). A fresh Activate, or switching Enable off and on, still starts a new job with the start delay.
- **Concealment.** The Torch Concealment plugin switches off every projector that has a projection, stops the grid's updates and marks the grid with entity flag 4 (TorchAPI/Concealment `ConcealGroup.Conceal`); revealing undoes all three. The job pauses as above, but the pause clock stops while the grid is concealed (flag 4, or no 100-tick update for 5 s for other plugins), so a long concealment never ends the job. On reveal the projector is switched back on and the job carries on.
- **A restart.** `Activated` is saved with the block, so after a load the job collects again within a second and runs from a new start delay. The projector makes its projected grid after the M&M loads; the job picks it up when it appears.
- **Ownership changes** end it, with a plain line. The start rule (the projector's owner leads the grid) is worked out at Activate and again only when the grid raises `OnBlockOwnershipChanged` (after it counts its owners again) or a player's faction changes; a projector or grid with no owner gives the no-owner start state. Moving faster than 2 m/s has no event, so the 100-tick check looks for it; either ends the job (`Stopped: ...`).

## Rules

Three rules the server enforces, each a `Config.xml` option (decisions of 2026-11-29). All three are worked out in `ModScripts/Rules.cs`, only when someone asks: an Activate press, or a player with the terminal open (the viewed-terminal ping, once a second). Nothing runs on a timer. An idle M&M's panel and Activate button therefore follow a rule only while someone looks; the press itself is always checked again.

- **One active M&M per construct** (`One_Active_Mnm_Per_Construct`, default `true`). A construct is the mechanically connected grids, the same group the collect scans (`GridGroups`, `Mechanical`). The M&M that Activated first runs; another M&M on the construct is refused ("Another MnM is active on this construct", start state `AnotherActive`) and is ready again when the first job ends. The registry is the session's loop of M&Ms with a running job, so it costs nothing extra. A job already running when two constructs join (or when this option is switched on) is not stopped; only new Activates are refused.
- **Combat lockout** (`Combat_Lockout_Seconds`, default `0` = off). For that many seconds after a player damages any grid of the construct, no M&M on it starts and a running job pauses (`Paused: grid under attack`, start state `UnderAttack`). A paused job keeps its timers and does not collect again afterwards, so damage taken after Activate is repaired only by a new Activate (the plan's cut list has no mid-job rescan). The server hears damage through one `DamageSystem` after-damage handler, registered only when the option is above 0. It ignores hits with no attacker, deformation and zero damage before looking anything up; a hit counts when the attacker is a player's character, or a block or grid a player owns (turrets, guns, missiles). It stores only the last frame per grid (`Session.damagedAt`), and drops entries older than the lockout once a minute. A running job notices a hit at its next second, so up to a second of work can follow it.
- **Job cooldown** (`Job_Cooldown_Seconds`, default `0` = none, decimals allowed). A job's end (any end: done, stopped, switched off) starts the cooldown for the whole construct, not only for the M&M that ran: otherwise two M&Ms on one construct could take turns and the cooldown would mean nothing. The panel shows `Next job in 25 s` and the start state is `Cooldown`. It is not saved: a server restart clears it. GVK's number is set at release.

Precedence when more than one applies: another M&M active, then lockout, then cooldown. The three states are only shown once the start rules in `CanConstruct` pass, so the reason a player sees is the first thing to fix.

## Toolbar actions

`ModScripts/Actions.cs` registers the actions once, in `Session.BeforeStart`, on the server and every client, so they exist before any terminal opens and a programmable block on a dedicated server can use them. A terminal control exists only where a terminal opens. The ids are `MnM_Activate` and, for Enable, Allow Repairs (`MnM_AllowRepairs`) and Allow Building (`MnM_AllowBuilding`), a toggle plus `_On` and `_Off` each (the README lists them). Each action's `Enabled` is `Session.IsProjector`, so a vanilla projector neither lists nor runs them.

An action calls what the matching control calls, so the rules are the same: on a client it is a request through `Comms` that the server checks for access, on the server it acts at once. Activate goes through `Logic.RequestActivate`, so the start delay, the one-per-construct rule, the combat lockout and the job cooldown all apply, and a refused press leaves the M&M as it was and puts the reason on the panel.

- **No player.** A timer, sensor or programmable block runs the action on the server with no sender, so the action passes steam id 0 and `Comms.NotifyPlayer` drops a message for 0. The reason is on the panel only. A host who presses the action from their own hotbar gets no red message either: the server cannot tell their press from a timer's, and a timer on repeat would beep at them.
- **A toggle that changes nothing sends nothing.** `On` while already on does not run `OnEnabledByPlayer`, which would clear a running job's Activate.
- **Before the settings arrive.** A client that has not yet received the block's settings ignores the press.

## Admin command

`/mnm list`, `/mnm pause` and `/mnm resume`, typed in chat by an admin on any server (`ModScripts/Admin.cs`, part of `Session`). A chat message is read only on the client that typed it (`MyAPIGateway.Utilities.MessageEntered`), so the client keeps the message from the other players and sends the text to the server through `Comms` (`DataType.Admin`). The server checks the sender's promote level (`GetUserPromoteLevel`, `Admin` or higher; `AdminLevel` in `Admin.cs`) and answers that player only, through `Comms.ChatToPlayer`. A player below admin gets `/mnm is for admins` and nothing changes. On a host the message goes straight to the same server code.

- **list.** One line for the session (jobs running, work spent in the last tick against `Work_Per_Tick`, whether an admin pause is on), then one line per running job: owner, grid, state, blocks left and the work it spent a tick on average over the last second. It stops after 15 jobs and says how many more.
- **pause and resume.** One session flag (`Session.AdminPaused`). A paused job does no work, collects nothing and counts no timers, and its panel says `Status: Paused by an admin`; the flag is checked in the same places as the combat lockout, so a pause takes hold within the tick. The flag is not saved: a restart resumes every job. An Activate pressed during a pause starts a job that waits. The server logs who used `pause` or `resume`.

## Game-update warning

A game hotfix can break building silently: since about 2026-11-20 the game's own projector build refuses survival builds from the M&M, with no message (see [Building](#building-the-projection-reader-and-the-builder)). The job already reads such a refusal as a limit, because the cell was free and the first component was in cargo when it asked. The warning tells the two apart by the world: with `BlockLimitsEnabled` off (as on GVK) no limit can refuse, so a refusal with a free cell and the part in cargo comes from the game or from a limiter plugin.

When two builds in a row are refused that way and nothing has built in the job, the server writes one log line per session: `M&M WARNING: 2 builds refused in a row (game 1.211.019, Build_Mode Vanilla, MGP none). A game update may have changed building.` The count (`Job.UpdateWarningRefusals`) is two, not a whole queue, because a blueprint's other blocks wait on the first ones and a job with only a few buildable blocks would otherwise never say anything. It is once per session (`Session.UpdateWarningLogged`), so a repeating timer does not fill the log. Refusals while block limits are on never count, since the game gives no way to tell a limit from another refusal; the panel still lists them as over a limit. A block-restricting plugin that removes blocks as they are placed can trigger the warning in the same way.

## Where parts come from

Any block with an inventory on the projector's grid and the grids connected to it (connectors, rotors), except refineries, gas generators, tanks, power producers and drills, and except blocks owned by the projector owner's enemies. With a `ContainerTag` set, only blocks with the tag in their name. See `InventoryHelper.IsValidInventoryBlock`.

Parts are counted by item id (`MyDefinitionId`), never by subtype name, so an ingot or ore can't stand in for a component with the same name, and no name is hashed in the search. A repair's missing parts are read from the block's component stack and stockpile (`BlockSource.GetMissingComponents`), the same count as `IMySlimBlock.GetMissingComponents` without its string keys. Names are looked up only when text is printed (the panel and the log; Check Missing Comps still lists subtype names).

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
- **Start state.** The server works out whether a job may start and syncs it (`Logic.StartStateSync`, a `MySync`); every player's Activate button follows it, and the server checks again when the press arrives, telling the player why if it refuses. An idle M&M works it out only when something can change it (see [Server load](#server-load)).
- **Info text** goes only to players with that terminal open.
- **Color Blocks** recolors on the server, a slice of blocks per tick, skipping blocks already right, for players with access, once per cooldown.

The server writes the settings into the block's mod storage whenever a setting or boost changes (`Logic.SaveNow`), every 10 seconds while a job runs and a build or boost timer is set (`Logic.RunSecond`; the timers only count down during a job), and in `Logic.IsSerialized` when the game calls it (the composite logic skips `IsSerialized` when another mod attaches a second game logic to the projector); the storage component is created at load (`Logic.LoadSettings`), not during a save. Their protobuf field numbers (`Settings.cs`) are what saved blocks hold: never renumber them, and never reuse 10.

## Server load

**Idle M&Ms cost nothing.** A client runs no M&M update at all: it only draws the terminal, and asks the server for the settings at load and again when the terminal opens. On the server only an M&M with a running job (switched on and activated) has a 100-tick update (the speed and ownership check, and the freeze detection) and a place in the session's loop (`Session.RunWorking`); `Logic.UpdateJobRunning` adds both when a job starts and drops them when it ends. Logic components declared with `useEntityUpdate: false` sit in the game's own logic update lists (`MyGameLogic.ChangeUpdate`), so the flag can change at run time even when GVK_Settings adds a second game logic to the projector. An idle M&M works out its start state and panel only on the tick after something that can change them: a setting changed (every server-side change goes through `Comms.SyncSettings`), the projector started or stopped working, the grid's ownership changed, and once a second while a player has its terminal open (the viewer ping, `Logic.AddViewer`; on a host, `Session.PingViewedBlock`). A faction change is seen at the next of those. Activate checks again whatever the state says.

**The loop.** Each tick the session goes over the M&Ms in its loop (`Session.RunWorking`): each runs its second (`Logic.RunSecond`: the timers, the pause, the waits, the panel) on its own tick of the 60, given when it joins; each collecting M&M runs a slice of its collect; then all of them share one work budget for their steps.

**One work budget.** `Work_Per_Tick` is what all M&Ms together may spend in a tick: 1 for each queued block the search looks at, `Job.FinishCost` (10) for each block built or repaired, 1 for every `BlockSource.DentsPerWork` (4) blocks of the end-of-job dent sweep. The M&Ms take turns: the first one the budget did not reach goes first the next tick (`Session.nextWorker`), so with many jobs each one slows down and the server does not. A block finished may take the tick past the budget by up to one `FinishCost`. The default, 100, came from `setk sim` `cost` on the engine (2026-12-18): a queued block looked at costs about 3.5 µs, a zero-time armor repair about 5 to 10 µs, so a full tick of budget is about 0.35 ms there; one M&M at the default rate needs at most 11 a tick, so nine run at full speed before any slows. A search through a long queue (a job waiting for components looks at every queued block every 5 seconds) is cut where the budget runs out and goes on the next tick (`BlockSource.IsSearching`); the pass counts what the blocks it puts back need, so the wait summary needs no second walk over the queue. The session's `TickWork` holds what the last tick spent.

**Spread over the second (P5).** `Zero_Construction_Time_Blocks_Per_Pass` still caps one M&M's steps in a second, so one M&M alone builds and repairs at the same rate as before. A step is one block taken from the queue (and finished, if its time is up). The steps run on the ticks after the M&M's second, at most `(Zero_Construction_Time_Blocks_Per_Pass + 59) / 60` a tick (1 at the default 25), instead of all in one tick. Steps the budget did not reach by the next second are dropped, not saved up.

**The collect in slices (P7).** Activate's scan, a split or merge, a new blueprint, a resume and the end-of-job look run in slices, one slice a tick (`BlockSource.CollectStep`): the damaged blocks, the projection's cells (`IProjectionReader.ListCells` copies them, `CheckCell` decides one), the build-outward walk and the queue. Copying a grid's block list is the only step that touches every block in one tick. A slice is at least 200 items and big enough to end within 300 ticks, so Activate's collect ends inside its 10 s start delay; the collect is outside the work budget. For a ship of 5,000 armor blocks, `setk sim` `cost` measured 25 slices of about 47 µs and about 0.14 ms for the block-list copy (2026-12-18). The job does no steps until its collect is done, and the panel says `Starting ...` until the first one is. Check Missing Comps still collects in one go (`BlockSource.CollectBlocks`), on the player's press.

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
| `Zero_Construction_Time_Blocks_Per_Pass` | `1`–`100` | `25` | Most blocks one M&M works through in a second when they take no time, spread over the second's ticks |
| `Wait_For_Components_Seconds` | `0`–`86400` | `1800` | How long a job waits for components, or stays paused while its projector doesn't work, before it ends (`0` ends at once) |
| `Build_Mode` | `Auto`, `MGP`, `Vanilla` (any case) | `Auto` | Which builder places projected blocks (see [Building](#building-the-projection-reader-and-the-builder)) |
| `Work_Per_Tick` | `20`–`10000` | `100` | The server's work budget per tick for all M&Ms together: 1 per queued block looked at, 10 per block built or repaired (see [Server load](#server-load)) |
| `One_Active_Mnm_Per_Construct` | `true`, `false` (any case) | `true` | Whether a second M&M on a construct may Activate while another has a job running (see [Rules](#rules)) |
| `Combat_Lockout_Seconds` | `0`–`86400` | `0` | Seconds after a player damages the construct during which no M&M starts and a running job pauses; `0` is off (see [Rules](#rules)) |
| `Job_Cooldown_Seconds` | `0`–`86400` (decimals allowed) | `0` | Seconds after a job ends before its construct may Activate again; `0` is none (see [Rules](#rules)) |
| `Notify_Owner` | `true`, `false` (any case) | `true` | Whether the server chats the projector's owner when a job waits, finishes or stops (see [What the panel and the owner are told](#what-the-panel-and-the-owner-are-told)) |

Out-of-range values clamp to the nearest limit; `NaN`, empty numbers and wrong types fall back to the default, an unknown `Build_Mode` becomes `Auto` and anything but `true` or `false` in `Notify_Owner` or `One_Active_Mnm_Per_Construct` becomes `true`. The server logs one line per fix (`M&M Config.xml: <key> was <read>, using <used>`); clients re-run the same clamp silently on what the server sends. A missing `Config.xml` is written with the defaults, and a file lacking any option keeps its values and is written back with the missing options added at their defaults, logging one line naming them.

## Where the code lives

All in `ModScripts/`:

- `Logic.cs`: the block's game logic: load, joining and leaving the session's loop, the 100-tick check while a job runs, the start rules (ownership worked out on change) and start state, the pause while the projector doesn't work or the grid is concealed, Activate, terminal changes from players, boost purchases, and saving the settings.
- `Job.cs`: one projector's job (class `Job`, owned by `Logic`): the queue, the timers, the component wait, the pause and resume, the watch for a new blueprint, the loop that builds and repairs, and the end-of-job log line.
- `Panel.cs`: the info text and the players it is sent to (part of `Logic`).
- `Session.cs`: the session: the loop over M&Ms with a running job, the start checks of idle ones, the config and boost item, the viewed-terminal ping and Color Blocks.
- `Rules.cs`: the three rules (`Session.RuleFor`, the damage handler, the cooldown registry) and the reason text (part of `Session` and `Logic`).
- `Terminal.cs`: the terminal controls and what they read and change (part of `Session`).
- `Actions.cs`: the toolbar actions (part of `Session`).
- `Admin.cs`: the `/mnm` command (part of `Session`).
- `BuildPath.cs`: the projection readers and builders, and `BuildPath`, which picks them for `Build_Mode`.
- `BlockHelper.cs` (the block list and its search loop, `BlockSource`, and the MGP agent), `InventoryHelper.cs` (cargo), `Comms.cs` (network), `Config.cs`, `Settings.cs` (saved data) and the `MGP *.cs` API files.

## Tests

The setk scenarios in [setk-mod-tests](https://github.com/Blaylock1988/setk-mod-tests) `MnM/` cover the timer, the damage batch (`mnm-light-damage-batch`), dents, creative, the component wait, splits, the start state, server-side boost, `Build_Mode` (`mnm-build-mode`), ownership changes (`mnm-ownership`), the pause (`mnm-power-pause`), Concealment (`mnm-conceal`, with a test command that does what Torch Concealment does), a new blueprint (`mnm-blueprint-change`) and a save and reload mid-job (`mnm-job-reload`), the repair order (`mnm-repair-order`), the build order (`mnm-build-outward`) and a block limit (`mnm-limits`, set with `set world BlockLimitsEnabled=GLOBALLY MaxBlocksPerPlayer=6`), the three rules (`mnm-one-per-construct`, `mnm-combat-lockout`, `mnm-job-cooldown`; the lockout scenario hits as the player with the test command `hitbyplayer`, since setk's own `damage` names no attacker), the panel lines and the live ETA (`mnm-status`) and the message to the owner, host and joined player, with the switch off and the owner offline (`mnm-notify-owner`, `mnm-notify-client`, with the `mnmnotify` test command), the toolbar actions from the server's side and a joined player's (`mnm-actions`, `mnm-actions-client`), and the server load (`mnm-load`: idle M&Ms out of the loop, ten jobs sharing a cut budget, one M&M's steps spread over its second, Activate's collect over six ticks or more, with the `mnmloop`, `mnmmaxwork` and `mnmcollectticks` test values), `/mnm` from the host and a joined player without admin rights (`mnm-admin`) and the game-update warning, once per session and never under a block limit (`mnm-update-warning`; the scenarios' `setk.ini` makes the `M&M WARNING` line an error, so a second one fails the run). The MGP ones (`scenarios-mgp/`) run headless with MGP's plugin loaded into the engine (`setk-mgp.ini`, `SIM_PLUGINS`); `mnm-mgp-power-pause` covers the pause and a reload through MGP; `mnm-mgp-mixed-print` needs the game (`setk live test`) for its owned DLC block.
