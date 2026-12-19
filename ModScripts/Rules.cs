using Sandbox.ModAPI;
using System.Collections.Generic;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace AutoRepair
{
    // The server's rules for when an M&M may work (Config.xml): one active M&M per construct, a lockout after combat damage
    // and a cooldown after a job. The M&M asks Session.RuleFor; nothing here runs on a timer.
    public partial class Logic
    {
        // Server: the rule that keeps this idle M&M from starting (Ready when none) and the seconds it has left.
        private StartState myRule = StartState.Ready;
        private int myRuleSeconds;
        // Server: the frame this M&M's last job ended plus Job_Cooldown_Seconds (Session.StartCooldown).
        internal int CooldownUntil;

        private void RefreshRule()
        {
            myRule = StartState.Ready;
            myRuleSeconds = 0;
            if (settings.Enabled && !settings.Activated && Projector.IsWorking)
                myRule = Session.Instance.RuleFor(this, out myRuleSeconds);
        }

        private string RuleText()
        {
            switch (myRule)
            {
                case StartState.AnotherActive:
                    return "Another MnM is active on this construct";
                case StartState.UnderAttack:
                    return $"Grid under attack: can start in {myRuleSeconds} s";
                case StartState.Cooldown:
                    return $"Next job in {myRuleSeconds} s";
                default:
                    return "";
            }
        }
    }

    public partial class Session
    {
        // The mechanically connected grids of the one being checked.
        private List<IMyCubeGrid> constructScratch = new List<IMyCubeGrid>();

        private void FillConstruct(IMyCubeGrid grid)
        {
            constructScratch.Clear();
            MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, constructScratch);
            if (constructScratch.Count == 0)
                constructScratch.Add(grid);
        }

        // Server: why this idle M&M may not start, or Ready. The rules look only when someone asks (Activate, or a player has the terminal open).
        internal StartState RuleFor(Logic logic, out int seconds)
        {
            seconds = 0;
            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            bool onePer = config.OneActivePerConstruct && working.Count > 0;
            bool lockedOut = lockoutFrames > 0 && frame - lastDamageFrame < lockoutFrames;
            if (!onePer && !lockedOut && cooling.Count == 0)
                return StartState.Ready;

            FillConstruct(logic.Projector.CubeGrid);
            if (onePer)
            {
                for (int i = 0; i < working.Count; i++)
                {
                    Logic other = working[i];
                    if (other != logic && other.IsJobRunning && !other.Projector.Closed && constructScratch.Contains(other.Projector.CubeGrid))
                        return StartState.AnotherActive;
                }
            }

            if (lockedOut)
            {
                seconds = LockoutLeft(frame);
                if (seconds > 0)
                    return StartState.UnderAttack;
            }

            seconds = CooldownLeft(frame);
            return seconds > 0 ? StartState.Cooldown : StartState.Ready;
        }

        // The M&Ms whose construct is cooling down after a job, with the frame it ends (Logic.CooldownUntil).
        private List<Logic> cooling = new List<Logic>();

        // Server: a job ended. Its whole construct waits Job_Cooldown_Seconds before another Activate.
        internal void StartCooldown(Logic logic)
        {
            if (config.jobCooldownSeconds <= 0f)
                return;

            logic.CooldownUntil = MyAPIGateway.Session.GameplayFrameCounter + (int)System.Math.Ceiling(config.jobCooldownSeconds * 60f);
            if (!cooling.Contains(logic))
                cooling.Add(logic);
        }

        // Whole seconds of cooldown left on the construct in constructScratch, 0 when none. Drops the ones that have run out.
        private int CooldownLeft(int frame)
        {
            int left = 0;
            for (int i = cooling.Count - 1; i >= 0; i--)
            {
                Logic cool = cooling[i];
                if (cool.Projector == null || cool.Projector.Closed || cool.CooldownUntil <= frame)
                {
                    cooling.RemoveAtFast(i);
                    continue;
                }
                if (constructScratch.Contains(cool.Projector.CubeGrid))
                    left = System.Math.Max(left, cool.CooldownUntil - frame);
            }
            return left <= 0 ? 0 : (left + 59) / 60;
        }

        // The frame each grid last took damage from a player; only filled while Combat_Lockout_Seconds is above 0.
        private Dictionary<long, int> damagedAt = new Dictionary<long, int>();
        private List<long> damagedScratch = new List<long>();
        private int lockoutFrames;
        private int lastDamageFrame = int.MinValue / 2;
        private int nextPruneFrame;
        private const int PruneEveryFrames = 3600;

        // Server, at start: the one damage handler, and only when the lockout is on.
        private void StartCombatWatch()
        {
            lockoutFrames = config.combatLockoutSeconds * 60;
            if (lockoutFrames > 0)
                MyAPIGateway.Session.DamageSystem.RegisterAfterDamageHandler(1000, OnDamaged);
        }

        // Runs for every hit on the server: bails out before any lookup unless a player hit a block.
        private void OnDamaged(object target, MyDamageInformation info)
        {
            if (info.Amount <= 0f || info.IsDeformation || info.AttackerId == 0)
                return;

            IMySlimBlock block = target as IMySlimBlock;
            if (block == null || !IsPlayerAttacker(info.AttackerId))
                return;

            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            lock (damagedAt)
                damagedAt[block.CubeGrid.EntityId] = frame;
            lastDamageFrame = frame;
        }

        // A player's character, or a block or grid a player owns (turrets, guns, missiles); not NPCs or collisions.
        private static bool IsPlayerAttacker(long attackerId)
        {
            IMyEntity entity;
            if (!MyAPIGateway.Entities.TryGetEntityById(attackerId, out entity))
                return false;

            IMyCharacter character = entity as IMyCharacter;
            if (character != null)
            {
                IMyPlayer player = MyAPIGateway.Players.GetPlayerControllingEntity(character);
                return player != null && !player.IsBot;
            }

            long owner = 0;
            IMyCubeBlock block = entity as IMyCubeBlock;
            if (block != null)
                owner = block.OwnerId;
            else
            {
                IMyCubeGrid grid = entity as IMyCubeGrid;
                if (grid != null && grid.BigOwners.Count > 0)
                    owner = grid.BigOwners[0];
            }
            return owner != 0 && MyAPIGateway.Players.TryGetSteamId(owner) != 0;
        }

        // Server: whole seconds of lockout left on the grid's construct, 0 when none.
        internal int LockoutSecondsLeft(IMyCubeGrid grid)
        {
            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            if (lockoutFrames <= 0 || frame - lastDamageFrame >= lockoutFrames)
                return 0;

            FillConstruct(grid);
            return LockoutLeft(frame);
        }

        // Damage anywhere on the construct in constructScratch counts.
        private int LockoutLeft(int frame)
        {
            int left = 0;
            lock (damagedAt)
            {
                for (int i = 0; i < constructScratch.Count; i++)
                {
                    int at;
                    if (damagedAt.TryGetValue(constructScratch[i].EntityId, out at))
                        left = System.Math.Max(left, at + lockoutFrames - frame);
                }
            }
            return left <= 0 ? 0 : (left + 59) / 60;
        }

        // Server, each tick: now and then drops the grids whose lockout has run out.
        private void PruneDamaged()
        {
            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            if (lockoutFrames <= 0 || frame < nextPruneFrame)
                return;

            nextPruneFrame = frame + PruneEveryFrames;
            lock (damagedAt)
            {
                foreach (var hit in damagedAt)
                {
                    if (frame - hit.Value >= lockoutFrames)
                        damagedScratch.Add(hit.Key);
                }
                for (int i = 0; i < damagedScratch.Count; i++)
                    damagedAt.Remove(damagedScratch[i]);
            }
            damagedScratch.Clear();
        }
    }
}
