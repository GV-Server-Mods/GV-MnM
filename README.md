# GV MnM

MnM Projector (Manufacturing and Maintenance) for the GV servers: an advanced projector that auto-builds and repairs using components from connected cargo. Published as [Workshop 3038342658](https://steamcommunity.com/sharedfiles/filedetails/?id=3038342658).

## Philosophy
- **Printing and repair without scripts or LCDs.** The projector does the work from connected cargo.
- **One at a time.** A construct runs one active MnM, and it must be parked (under 2 m/s, so jittering rovers still count).
- **Like a hand weld.** Blocks are built and repaired the way a player's welder would, owner and hotbars included.
- **The server decides.** Players ask; the server checks who asked before it spends boost items, changes settings or starts a job.

## Requirements
Loaded with the rest of the server mods ([Steam collection](https://steamcommunity.com/sharedfiles/filedetails/?id=2650582206)). Where it may be used is set by the GVK zone rules, not here.

## Terminal
Under the projector's own controls the MnM adds, top to bottom: **ALLOWED WORK** (Allow Repairs, on for a new block, and Allow Building), **JOB** (one Start | Stop switch, the lit half is the job's state, with a status line under it), then boost (a one-line label, Amount To Spend On Boost, Add Boost Time), the assembler list, the container tag reminder, Check Missing Comps, ReColor and Color Blocks, and the M&M Info panel. There is no Enable M&M or Enable Boost switch: nothing starts until someone presses Start, and boost time runs while a job works on a block. Every control has a tooltip. See [Terminal](Docs/design/mnm-projector.md#terminal).

## Toolbar actions
Every MnM projector (`MnMLarge`, `MnMSmall`; vanilla projectors get none) has toolbar actions for cockpit hotbars, button panels, timer blocks, sensors, event controllers and programmable blocks (`ApplyAction`). Each does what its terminal control does, with the same checks; see [Toolbar actions](Docs/design/mnm-projector.md#toolbar-actions).

| Action id | Name | Does |
| --- | --- | --- |
| `MnM_Activate` | MnM Start | Starts a job, if the start rules allow it |
| `MnM_Stop` | MnM Stop | Ends the running job and leaves the MnM ready |
| `MnM_AllowRepairs`, `MnM_AllowRepairs_On`, `MnM_AllowRepairs_Off` | MnM Allow Repairs On/Off, On, Off | Allow Repairs |
| `MnM_AllowBuilding`, `MnM_AllowBuilding_On`, `MnM_AllowBuilding_Off` | MnM Allow Building On/Off, On, Off | Allow Building |

The old Enable M&M actions (`MnM_Enable`, `MnM_Enable_On`, `MnM_Enable_Off`) are no longer offered in a ship, cockpit or character toolbar; a button panel's picker still lists them as "MnM (old)" so that a programmable block's `ApplyAction` can find them. A saved toolbar slot or a programmable block that still uses one keeps working: `MnM_Enable_On` is Start, `MnM_Enable_Off` is Stop and `MnM_Enable` toggles between them.

## Admin command
Admins type `/mnm list` (every running job: owner, grid, state, blocks left, work a tick), `/mnm pause` (holds every job; panels say `Paused by an admin`) or `/mnm resume` in chat. The server checks the sender's promote level (admin or higher) and answers only them; a restart ends a pause. See [Admin command](Docs/design/mnm-projector.md#admin-command).

## Game-update warning
When two builds in a row are refused although the cell is free and the part is in cargo, and nothing has built in the job, the server log gets one `M&M WARNING` line per session with the game version, `Build_Mode` and the Multigrid Projector version. It is silent while the world's block limits are on. See [Game-update warning](Docs/design/mnm-projector.md#game-update-warning).

## Config
Per-world settings live in `Config.xml` inside the world's mod storage folder and are sent to clients by the server. Keys: `Boost_Consumption_Item`, `Boost_Time_Increase_Amount_Seconds`, `Boost_Multiplier`, `Base_Time_Multiplier`, `Built_Percentage`, `ContainerTag`, `Zero_Construction_Time_Blocks_Per_Pass`, `Wait_For_Components_Seconds`, `Work_Per_Tick` (default `100`: the server's work budget per tick for all M&Ms together; see [Server load](Docs/design/mnm-projector.md#server-load)), `Build_Mode` (`Auto`, `MGP` or `Vanilla`: which builder places projected blocks; see [Building](Docs/design/mnm-projector.md#building-the-projection-reader-and-the-builder)), `Notify_Owner` (`true` or `false`, default `true`: whether the server chats the projector's owner when a job waits, finishes or stops; see [What the panel and the owner are told](Docs/design/mnm-projector.md#what-the-panel-and-the-owner-are-told)), `One_Active_Mnm_Per_Construct` (`true` or `false`, default `true`: a second M&M on a construct can't start while another has a job running), `Combat_Lockout_Seconds` (default `60`: no M&M work for that long after a player damages the construct; servers that want it off set it to `0`. A world whose `Config.xml` already has this option keeps its saved value) and `Job_Cooldown_Seconds` (default `0` = none, decimals allowed: how long after a job ends before its construct may start again); see [Rules](Docs/design/mnm-projector.md#rules). Missing options are added at their defaults and bad values are clamped with one server log line per fix; see [MnM Projector](Docs/design/mnm-projector.md#config) and `ModScripts/Config.cs` for ranges and defaults.

## Folder map
| Path | What is in it |
| --- | --- |
| `ModScripts/` | The projector's logic |
| `Content/` | Block definitions, categories and icons |
| `Docs/design/` | How the projector works |

## Build
MDK2 mod project. Scripts are in `ModScripts/`, SBC and textures in `Content/`. Build `AutoRepair.csproj` to deploy to `%AppData%\SpaceEngineers\Mods\AutoRepair`. Keep `modinfo.sbmi` in that deploy folder so publishing updates the existing Workshop item.

## Design docs
| Doc | What it covers |
| --- | --- |
| [MnM Projector](Docs/design/mnm-projector.md) | A job from Start to Completed, where parts come from, what the server decides, the config keys |

## Quick links
- Hub board and issues: [GV-Server-Mods/GVK-Settings](https://github.com/GV-Server-Mods/GVK-Settings)
- Workshop: [3038342658](https://steamcommunity.com/sharedfiles/filedetails/?id=3038342658)
- Steam guide: [players' rules and gameplay](https://steamcommunity.com/sharedfiles/filedetails/?id=2781522559); mod collection: [2650582206](https://steamcommunity.com/sharedfiles/filedetails/?id=2650582206)
- Skills: [se-dev-kharak](https://github.com/GV-Server-Mods/se-dev-kharak)
