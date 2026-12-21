using Sandbox.Game.Entities;
using Sandbox.Game.Weapons;
using Sandbox.ModAPI;
using System.Collections.Generic;
using VRage.Game.ModAPI;
using VRage.ModAPI;

namespace AutoRepair
{
    // The rules for when an M&M may work (Config.xml); they are checked only when someone asks, never on a timer.
    public partial class Logic
    {
        private StartState myRule = StartState.Ready;
        private int myRuleSeconds;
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
        private List<IMyCubeGrid> constructScratch = new List<IMyCubeGrid>();

        private void FillConstruct(IMyCubeGrid grid)
        {
            constructScratch.Clear();
            MyAPIGateway.GridGroups.GetGroup(grid, GridLinkTypeEnum.Mechanical, constructScratch);
            if (constructScratch.Count == 0)
                constructScratch.Add(grid);
        }

        // Asked at Activate and while a player has the terminal open; a held-back M&M's panel does not update on its own.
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

        private List<Logic> cooling = new List<Logic>();

        internal void StartCooldown(Logic logic)
        {
            if (config.jobCooldownSeconds <= 0f)
                return;

            logic.CooldownUntil = MyAPIGateway.Session.GameplayFrameCounter + (int)System.Math.Ceiling(config.jobCooldownSeconds * 60f);
            if (!cooling.Contains(logic))
                cooling.Add(logic);
        }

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

            // Rifle projectiles name the gun, not the holder; welders and grinders use another gun type and stay out.
            IMyHandheldGunObject<MyGunBase> gun =entity as IMyHandheldGunObject<MyGunBase>;
            if (gun != null && (gun.OwnerId == 0 || !MyAPIGateway.Entities.TryGetEntityById(gun.OwnerId, out entity)))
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

        internal int LockoutSecondsLeft(IMyCubeGrid grid)
        {
            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            if (lockoutFrames <= 0 || frame - lastDamageFrame >= lockoutFrames)
                return 0;

            FillConstruct(grid);
            return LockoutLeft(frame);
        }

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
