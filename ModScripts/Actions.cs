using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using System;
using System.Collections.Generic;
using System.Text;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace AutoRepair
{
    // Toolbar actions, made by the first M&M block on each machine; each does what its terminal control does.
    public partial class MnMSession
    {
        private const string ActionIconDir = "Textures\\GUI\\Icons\\Actions\\";
        private List<IMyTerminalAction> ownActions = new List<IMyTerminalAction>();
        private bool actionsInit;

        // Made before any projector loads, the list would stop the game adding every vanilla projector control (MySpaceProjector.CreateTerminalControls).
        public void InitActions()
        {
            if (actionsInit)
                return;
            actionsInit = true;
            var activate = NewAction("MnM_Activate", "MnM Start", "Start");
            activate.Action = block => RunAction(() => ActivateAutoRepair(block, 0));

            var stop = NewAction("MnM_Stop", "MnM Stop", "SwitchOff");
            stop.Action = block => RunAction(() => StopAutoRepair(block));

            // The old On, Off and On/Off (Enable M&M) are gone; toolbars and scripts that still use their ids get Activate and
            // Stop. Only a button panel's picker still lists them (see HiddenToolbarTypes), named "(old)".
            AddToggleActions("MnM_Enable", "MnM (old)", IsJobActive, SetJobFromAction, true);
            AddToggleActions("MnM_AllowRepairs", "MnM Allow Repairs", GetAllowRepairs, SetAllowRepairs, false);
            AddToggleActions("MnM_AllowBuilding", "MnM Allow Building", GetAllowBuilding, SetAllowBuilding, false);
        }

        private void AddToggleActions(string id, string name, Func<IMyTerminalBlock, bool> get, Action<IMyTerminalBlock, bool> set, bool legacy)
        {
            Action<IMyTerminalBlock, StringBuilder> state = (block, text) => text.Append(get(block) ? "On" : "Off");

            var toggle = NewAction(id, name + " On/Off", "Toggle", legacy);
            toggle.Action = block => RunAction(() => ApplyToggle(block, !get(block), get, set));
            toggle.Writer = state;

            var on = NewAction(id + "_On", name + " On", "SwitchOn", legacy);
            on.Action = block => RunAction(() => ApplyToggle(block, true, get, set));
            on.Writer = state;

            var off = NewAction(id + "_Off", name + " Off", "SwitchOff", legacy);
            off.Action = block => RunAction(() => ApplyToggle(block, false, get, set));
            off.Writer = state;
        }

        // No player pressed it (a timer, a sensor or a programmable block): Activate is checked on the server like the button's.
        private void SetJobFromAction(IMyTerminalBlock block, bool active)
        {
            if (active)
                ActivateAutoRepair(block, 0);
            else
                StopAutoRepair(block);
        }

        // A press that changes nothing sends nothing.
        private static void ApplyToggle(IMyTerminalBlock block, bool value, Func<IMyTerminalBlock, bool> get, Action<IMyTerminalBlock, bool> set)
        {
            if (get(block) != value)
                set(block, value);
        }

        // A saved toolbar slot still reaches a hidden action. ButtonPanel stays valid because a programmable block's ApplyAction
        // only finds actions valid for it (MyTerminalControlFactoryHelper.GetActionWithName), so only that picker lists them.
        private static readonly List<MyToolbarType> HiddenToolbarTypes = new List<MyToolbarType>
        {
            MyToolbarType.Character, MyToolbarType.SmallCockpit, MyToolbarType.LargeCockpit, MyToolbarType.Ship,
            MyToolbarType.Seat, MyToolbarType.Spectator, MyToolbarType.None, MyToolbarType.BuildCockpit
        };

        private IMyTerminalAction NewAction(string id, string name, string icon, bool hidden = false)
        {
            var action = MyAPIGateway.TerminalControls.CreateAction<IMyProjector>(id);
            action.Name = new StringBuilder(name);
            action.Icon = ActionIconDir + icon + ".dds";
            action.Enabled = IsProjector;
            if (hidden)
                action.InvalidToolbarTypes = HiddenToolbarTypes;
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
