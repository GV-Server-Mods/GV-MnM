using Sandbox.ModAPI;
using System.Collections.Generic;
using VRage.Game.ModAPI;

namespace AutoRepair
{
    // The server's rules for when an M&M may work (Config.xml): one active M&M per construct, a lockout after combat damage
    // and a cooldown after a job. The M&M asks Session.RuleFor; nothing here runs on a timer.
    public partial class Logic
    {
        // Server: the rule that keeps this idle M&M from starting (Ready when none) and the seconds it has left.
        private StartState myRule = StartState.Ready;
        private int myRuleSeconds;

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
                    return $"Grid under attack, work starts in {myRuleSeconds} s";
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
            if (config.OneActivePerConstruct && working.Count > 0)
            {
                FillConstruct(logic.Projector.CubeGrid);
                for (int i = 0; i < working.Count; i++)
                {
                    Logic other = working[i];
                    if (other != logic && other.IsJobRunning && !other.Projector.Closed && constructScratch.Contains(other.Projector.CubeGrid))
                        return StartState.AnotherActive;
                }
            }

            return StartState.Ready;
        }
    }
}
