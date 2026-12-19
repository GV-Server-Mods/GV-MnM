using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using System;
using System.Collections.Generic;
using System.Text;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace AutoRepair
{
    // Toolbar actions, made at session start (a server has no terminal to make them in); each does what its terminal control does.
    public partial class Session
    {
        private const string ActionIconDir = "Textures\\GUI\\Icons\\Actions\\";
        private List<IMyTerminalAction> ownActions = new List<IMyTerminalAction>();

        private void CreateActions()
        {
            var activate = NewAction("MnM_Activate", "MnM Activate", "Start");
            activate.Action = block => RunAction(() => ActivateAutoRepair(block, 0));

            AddToggleActions("MnM_Enable", "MnM", IsRepairEnabled, SetRepairEnabled);
            AddToggleActions("MnM_AllowRepairs", "MnM Allow Repairs", GetAllowRepairs, SetAllowRepairs);
            AddToggleActions("MnM_AllowBuilding", "MnM Allow Building", GetAllowBuilding, SetAllowBuilding);
        }

        private void AddToggleActions(string id, string name, Func<IMyTerminalBlock, bool> get, Action<IMyTerminalBlock, bool> set)
        {
            Action<IMyTerminalBlock, StringBuilder> state = (block, text) => text.Append(get(block) ? "On" : "Off");

            var toggle = NewAction(id, name + " On/Off", "Toggle");
            toggle.Action = block => RunAction(() => ApplyToggle(block, !get(block), get, set));
            toggle.Writer = state;

            var on = NewAction(id + "_On", name + " On", "SwitchOn");
            on.Action = block => RunAction(() => ApplyToggle(block, true, get, set));
            on.Writer = state;

            var off = NewAction(id + "_Off", name + " Off", "SwitchOff");
            off.Action = block => RunAction(() => ApplyToggle(block, false, get, set));
            off.Writer = state;
        }

        // A press that changes nothing sends nothing: switching M&M on again must not clear a running job.
        private static void ApplyToggle(IMyTerminalBlock block, bool value, Func<IMyTerminalBlock, bool> get, Action<IMyTerminalBlock, bool> set)
        {
            if (get(block) != value)
                set(block, value);
        }

        private IMyTerminalAction NewAction(string id, string name, string icon)
        {
            var action = MyAPIGateway.TerminalControls.CreateAction<IMyProjector>(id);
            action.Name = new StringBuilder(name);
            action.Icon = ActionIconDir + icon + ".dds";
            action.Enabled = IsProjector;
            MyAPIGateway.TerminalControls.AddAction<IMyProjector>(action);
            ownActions.Add(action);
            return action;
        }

        private static void RunAction(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M toolbar action exception: {ex}");
            }
        }

        private void RemoveActions()
        {
            if (MyAPIGateway.TerminalControls == null)
                return;

            foreach (var action in ownActions)
                MyAPIGateway.TerminalControls.RemoveAction<IMyProjector>(action);
            ownActions.Clear();
        }
    }
}
