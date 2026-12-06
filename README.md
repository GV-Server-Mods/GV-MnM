# GV MnM

MnM Projector (Manufacturing and Maintenance) for the GV servers: an advanced projector that auto-builds and repairs using components from connected cargo. Published as [Workshop 3038342658](https://steamcommunity.com/sharedfiles/filedetails/?id=3038342658).

## Philosophy
- **Printing and repair without scripts or LCDs.** The projector does the work from connected cargo.
- **One at a time.** A construct runs one active MnM, and it must be parked (under 2 m/s, so jittering rovers still count).
- **Like a hand weld.** Blocks are built and repaired the way a player's welder would, owner and hotbars included.
- **The server decides.** Players ask; the server checks who asked before it spends boost items, changes settings or starts a job.

## Requirements
Loaded with the rest of the server mods ([Steam collection](https://steamcommunity.com/sharedfiles/filedetails/?id=2650582206)). Where it may be used is set by the GVK zone rules, not here.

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
| [MnM Projector](Docs/design/mnm-projector.md) | A job from Activate to Completed, where parts come from, what the server decides, the config keys |

## Quick links
- Hub board and issues: [GV-Server-Mods/GVK-Settings](https://github.com/GV-Server-Mods/GVK-Settings)
- Workshop: [3038342658](https://steamcommunity.com/sharedfiles/filedetails/?id=3038342658)
- Steam guide: [players' rules and gameplay](https://steamcommunity.com/sharedfiles/filedetails/?id=2781522559); mod collection: [2650582206](https://steamcommunity.com/sharedfiles/filedetails/?id=2650582206)
- Skills: [se-dev-kharak](https://github.com/GV-Server-Mods/se-dev-kharak)
