# GV_MnM

The MnM Projector (Manufacturing and Maintenance) mod for the GV servers: a projector that builds and repairs from connected cargo.

## Agent skills

### Required skills

Load skills with the Skill tool before you read or edit what they cover, in every task, follow-ups included.

Baseline, loaded first for any task here (skip it for typos, README, CI or git housekeeping):
- `se-dev-kharak`: GVK server context, zones, factions, naming and the owner's workflow.
- `se-dev-mod`: the C# mod scripts (`ModScripts/`) and the ModAPI whitelist.

Triggers, loaded only when your task hits them:
- When you read or edit code that runs every tick or on many blocks (update loops, damage handlers, grid scans), load `se-mod-performance`.
- When you need an engine signature or behavior the skills don't cover, load `se-dev-game-code` to look it up.
- When you render block icons (Icon Studio or Blender) or edit them (`Content/Textures/Icons`), load `se-dev-seut`.
- When you write player-facing text (Workshop description, block descriptions, in-game text, release notes), load `elements-of-style`.
- When you edit AGENTS.md or CLAUDE.md, load `writing-for-agents`.
