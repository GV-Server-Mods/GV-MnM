using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using Sandbox.ModAPI.Interfaces.Terminal;
using System;
using System.Collections.Generic;
using System.Text;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace AutoRepair
{
    // The M&M's terminal controls, made once for every projector, and what they read and change.
    public partial class Session
    {
        private bool controlsInit;
        private bool controlsCreated;
        private List<IMyAssembler> assemblerBlocks = new List<IMyAssembler>();
        private List<IMyTerminalControl> ownControls = new List<IMyTerminalControl>();
        private IMyTerminalControlLabel tokenLabel;

        public void InitControls()
        {
            if (!controlsInit)
            {
                MyAPIGateway.TerminalControls.CustomControlGetter += CreateControls;
                controlsInit = true;
            }
        }

        // The settings of an M&M block, or null while they are still on their way to a client.
        private static Settings GetSettings(IMyTerminalBlock block)
        {
            return GetLogic(block)?.settings;
        }

        private void CreateControls(IMyTerminalBlock block, List<IMyTerminalControl> controls)
        {
            if (!IsProjector(block))
            {
                current = null;
                return;
            }

            var logic = GetLogic(block);
            if (logic == null)
                return;

            // Controls are made once settings and config are both in, so none of them ever runs without them.
            if (logic.settings == null)
            {
                Comms.RequestSettings(block.EntityId);
                return;
            }
            if (config == null)
            {
                Comms.RequestConfig();
                return;
            }

            current = block;
            viewPingTicks = 0;
            PingViewedBlock();

            if (tokenLabel != null)
            {
                tokenLabel.Label = MyStringId.GetOrCompute(TokenLabelText(block));
                tokenLabel.UpdateVisual();
            }

            if (controlsCreated) return;

            // Seperate A
            var sepA = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlSeparator, IMyProjector>("SepARepair");
            sepA.Enabled = Block => true;
            sepA.SupportsMultipleBlocks = false;
            sepA.Visible = Block => IsProjector(Block);
            AddControl(sepA, controls);

            // M&M Switch
            var repairSwitch = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlOnOffSwitch, IMyProjector>("AutoRepairEnable");
            repairSwitch.Enabled = Block => true;
            repairSwitch.SupportsMultipleBlocks = false;
            repairSwitch.Visible = Block => IsProjector(Block);
            repairSwitch.Title = MyStringId.GetOrCompute("Enable M&M");
            repairSwitch.OnText = MyStringId.GetOrCompute("On");
            repairSwitch.OffText = MyStringId.GetOrCompute("Off");
            repairSwitch.Getter = Block => IsRepairEnabled(Block);
            repairSwitch.Setter = (Block, Builder) => SetRepairEnabled(Block, Builder);
            AddControl(repairSwitch, controls);

            // Boost Switch
            var boostSwitch = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlOnOffSwitch, IMyProjector>("BoostSwitch");
            boostSwitch.Enabled = Block => true;
            boostSwitch.SupportsMultipleBlocks = false;
            boostSwitch.Visible = Block => IsProjector(Block);
            boostSwitch.Title = MyStringId.GetOrCompute("Enable Boost");
            boostSwitch.OnText = MyStringId.GetOrCompute("On");
            boostSwitch.OffText = MyStringId.GetOrCompute("Off");
            boostSwitch.Getter = Block => GetBoostEnabled(Block);
            boostSwitch.Setter = (Block, Builder) => SetBoostEnabled(Block, Builder);
            AddControl(boostSwitch, controls);

            // Allow Repairs
            var repairs = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlCheckbox, IMyProjector>("AllowRepairs");
            repairs.Enabled = Block => true;
            repairs.SupportsMultipleBlocks = false;
            repairs.Visible = Block => IsProjector(Block);
            repairs.Title = MyStringId.GetOrCompute("Allow Repairs");
            repairs.Getter = Block => GetAllowRepairs(Block);
            repairs.Setter = (Block, Value) => SetAllowRepairs(Block, Value);
            AddControl(repairs, controls);

            // Allow Building
            var building = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlCheckbox, IMyProjector>("AllowRBuilding");
            building.Enabled = Block => true;
            building.SupportsMultipleBlocks = false;
            building.Visible = Block => IsProjector(Block);
            building.Title = MyStringId.GetOrCompute("Allow Building");
            building.Getter = Block => GetAllowBuilding(Block);
            building.Setter = (Block, Value) => SetAllowBuilding(Block, Value);
            AddControl(building, controls);

            // Tag Warning
            var tagLabel = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlLabel, IMyProjector>("TagLabel");
            tagLabel.Enabled = Block => true;
            tagLabel.SupportsMultipleBlocks = false;
            tagLabel.Visible = Block => IsProjectorAndTaggable(Block);
            tagLabel.Label = MyStringId.GetOrCompute($"***Don't Forget To Add Tags\n    To Containers: {config.containerTag}***");
            AddControl(tagLabel, controls);

            // Activate
            var activate = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyProjector>("Activate");
            activate.Enabled = Block => AllowActivation(Block);
            activate.SupportsMultipleBlocks = false;
            activate.Visible = Block => IsProjector(Block);
            activate.Title = MyStringId.GetOrCompute("Activate");
            activate.Action = Block => ActivateAutoRepair(Block, MyAPIGateway.Multiplayer.MyId);
            AddControl(activate, controls);

            // Token Info Label
            tokenLabel = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlLabel, IMyProjector>("TokenLabel");
            tokenLabel.Enabled = Block => true;
            tokenLabel.SupportsMultipleBlocks = false;
            tokenLabel.Visible = Block => IsProjector(Block);
            tokenLabel.Label = MyStringId.GetOrCompute(TokenLabelText(block));
            AddControl(tokenLabel, controls);

            // Tokens to spend
            var text = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlTextbox, IMyProjector>("Text");
            text.Enabled = Block => true;
            text.SupportsMultipleBlocks = false;
            text.Visible = Block => IsProjector(Block);
            text.Title = MyStringId.GetOrCompute("Amount To Spend On Boost");
            text.Getter = Block => GetText(Block);
            text.Setter = (Block, Builder) => SetText(Block, Builder);
            AddControl(text, controls);

            // Apply Boost Timer
            var boost = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyProjector>("Boost");
            boost.Enabled = Block => true;
            boost.SupportsMultipleBlocks = false;
            boost.Visible = Block => IsProjector(Block);
            boost.Title = MyStringId.GetOrCompute("Add Boost Time");
            boost.Action = Block => AddBoostTime(Block);
            AddControl(boost, controls);

            // Assembler List
            var assemblerLists = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlListbox, IMyProjector>("AssemblerList");
            assemblerLists.Enabled = Block => true;
            assemblerLists.SupportsMultipleBlocks = false;
            assemblerLists.Visible = Block => IsProjector(Block);
            assemblerLists.Title = MyStringId.GetOrCompute("Select Assembler To Queue Components");
            assemblerLists.ListContent = GetAssemblerList;
            assemblerLists.VisibleRowsCount = 10;
            assemblerLists.Multiselect = false;
            assemblerLists.ItemSelected = SetAssembler;
            AddControl(assemblerLists, controls);

            // Missing Comps
            var missingComps = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyProjector>("MissingComps");
            missingComps.Enabled = Block => CanCheckForMissingComponents(Block);
            missingComps.SupportsMultipleBlocks = false;
            missingComps.Visible = Block => IsProjector(Block);
            missingComps.Title = MyStringId.GetOrCompute("Check Missing Comps");
            missingComps.Action = Block => CheckForMissingComponents(Block);
            AddControl(missingComps, controls);

            // Color Label
            var colorLabel = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlLabel, IMyProjector>("ColorLabel");
            colorLabel.Enabled = Block => true;
            colorLabel.SupportsMultipleBlocks = false;
            colorLabel.Visible = Block => IsProjector(Block);
            colorLabel.Label = MyStringId.GetOrCompute($"ReColor Grid To Match Projection");
            AddControl(colorLabel, controls);

            // Match Projection Color
            var color = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyProjector>("Color");
            color.Enabled = Block => IsValidProjection(Block);
            color.SupportsMultipleBlocks = false;
            color.Visible = Block => IsProjector(Block);
            color.Title = MyStringId.GetOrCompute("Color Blocks");
            color.Action = Block => ColorBlocks(Block);
            AddControl(color, controls);

            controlsCreated = true;
        }

        private void AddControl(IMyTerminalControl control, List<IMyTerminalControl> controls)
        {
            MyAPIGateway.TerminalControls.AddControl<IMyProjector>(control);
            controls.Add(control);
            ownControls.Add(control);
        }

        private void GetAssemblerList(IMyTerminalBlock block, List<MyTerminalControlListBoxItem> listItems, List<MyTerminalControlListBoxItem> selectedItems)
        {
            var settings = GetSettings(block);
            if (settings == null) return;

            long objectEntityId = 0;
            var dummy = new MyTerminalControlListBoxItem(MyStringId.GetOrCompute("-Select Assembler Below-"), MyStringId.GetOrCompute("-Select Assembler Below-"), objectEntityId);
            listItems.Add(dummy);

            if (settings.SelectedAssembler == 0)
            {
                selectedItems.Add(dummy);
            }

            // The grid has no terminal system for the first seconds after a world loads.
            var terminalSystem = block.CubeGrid == null ? null : MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(block.CubeGrid);
            if (terminalSystem == null)
                return;

            assemblerBlocks.Clear();
            terminalSystem.GetBlocksOfType(assemblerBlocks);

            foreach (var bk in assemblerBlocks)
            {
                objectEntityId = bk.EntityId;
                var toList = new MyTerminalControlListBoxItem(MyStringId.GetOrCompute(bk.CustomName), MyStringId.GetOrCompute(bk.CustomName), objectEntityId);
                if (settings.SelectedAssembler == bk.EntityId)
                {
                    selectedItems.Add(toList);
                }

                listItems.Add(toList);
            }
            assemblerBlocks.Clear();
        }

        private void SetAssembler(IMyTerminalBlock block, List<MyTerminalControlListBoxItem> listItems)
        {
            if (listItems.Count == 0) return;
            var settings = GetSettings(block);
            if (settings == null) return;

            settings.SelectedAssembler = (long)listItems[0].UserData;
        }

        private void CheckForMissingComponents(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null)
                return;

            // TODO: An issue with the current design, when you get missing comps, the block
            // source generally null and we haven't collected blocks. Probably want to allocate
            // source when the UI changes after a short cooldown delay.
            var missingComps = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
            bool createdBlockSource = false;
            if (logic.myBlockSource == null )
            {
                logic.myBlockSource = new BlockSource(logic, BuildPath.Reader);
                logic.myBlockSource.CollectBlocks();
                createdBlockSource = true;
            }

            logic.myBlockSource.GetMissingComponentsAll(missingComps);
            logic.myInventoryHelper.GetInventoriesContainingMissingComponents(block.CubeGrid, missingComps, null);

            MyAPIGateway.Utilities.ShowMissionScreen("Summary of Missing Components", "", null, FormatCheckForMissingComponents(logic, missingComps), (ResultEnum result) =>
            {
                if (result == ResultEnum.OK)
                {
                    Comms.SendCompsToAssembler(logic.settings.SelectedAssembler, missingComps);
                }

            }, "Send To Assembler");

            if (createdBlockSource)
            {
                logic.myBlockSource = null;
            }
        }

        private string FormatCheckForMissingComponents( Logic logic, Dictionary<MyDefinitionId, int> someMissingComps )
        {
            StringBuilder builder = new StringBuilder();

            bool building = logic.BuildEnabled;

            if (logic.settings.AllowBuild && !building)
                builder.Append("\nBuilding needs the Multigrid Projector plugin.\n");

            if (logic.settings.AllowRepairs && !building)
                builder.Append("\n~~ Components Missing for Repairs ONLY ~~\n");

            if (!logic.settings.AllowRepairs && building)
                builder.Append("\n~~ Components Missing for Building Projection ONLY ~~\n");

            if (logic.settings.AllowRepairs && building)
                builder.Append("\n~~ Components Missing for Both Repairs and Building Projection ~~\n");

            builder.Append("\n Component   |   Qty\n");
            builder.Append("---------------------------\n\n");
            foreach(var pair in someMissingComps)
            {
                builder.Append($" {pair.Key.SubtypeName} - {pair.Value}\n");
            }

            builder.Append("\n\nPress button to send required components to selected assembler or hit 'X' (top right corner) to cancel.");

            return builder.ToString();
        }

        private bool CanCheckForMissingComponents(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            return settings != null && settings.Enabled;
        }

        private bool IsProjectorAndTaggable(IMyTerminalBlock block)
        {
            if (!IsProjector(block)) return false;

            return config != null && !string.IsNullOrEmpty(config.containerTag);
        }

        private void ColorBlocks(IMyTerminalBlock block)
        {
            if (MyAPIGateway.Session.IsServer)
                StartColorJob(block as IMyProjector, MyAPIGateway.Multiplayer.MyId);
            else
                Comms.ColorBlocksToServer(block.EntityId);
        }

        private bool IsValidProjection(IMyTerminalBlock block)
        {
            IMyProjector projector = block as IMyProjector;
            if (projector == null)
                return false;

            return projector.IsProjecting;
        }

        private bool GetAllowRepairs(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            return settings != null && settings.AllowRepairs;
        }

        private void SetAllowRepairs(IMyTerminalBlock block, bool value)
        {
            var settings = GetSettings(block);
            if (settings == null) return;

            settings.AllowRepairs = value;
        }

        private bool GetAllowBuilding(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            return settings != null && settings.AllowBuild;
        }

        private void SetAllowBuilding(IMyTerminalBlock block, bool value)
        {
            var settings = GetSettings(block);
            if (settings == null) return;

            settings.AllowBuild = value;
        }

        private string TokenLabelText(IMyTerminalBlock block)
        {
            if (!boostAvailable)
                return "Boost is not set up on this server";

            var settings = GetSettings(block);
            int amount = settings == null ? 0 : settings.TokensToAdd;
            int boostTime = config == null ? 0 : config.boostTime;
            return $"Spend {amount} {tokenName}\nfor {TimeSpan.FromSeconds((double)boostTime * amount)} of boost";
        }

        // The server takes the items and adds the time; the client only checks an amount was typed.
        private void AddBoostTime(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null) return;

            if (!boostAvailable)
            {
                Audio.PlayClip("RealHudUnable", "Boost is not set up on this server");
                return;
            }

            int amount = logic.settings.TokensToAdd;
            if (amount <= 0)
            {
                Audio.PlayClip("RealHudUnable", "Enter an amount to spend first");
                return;
            }

            if (MyAPIGateway.Session.IsServer)
                logic.BuyBoost(MyAPIGateway.Multiplayer.MyId, amount);
            else
                Comms.BuyBoost(block.EntityId, amount);
        }

        private StringBuilder GetText(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            StringBuilder sb = new StringBuilder();
            return settings == null ? sb : sb.Append(settings.TokensToAdd);
        }

        private void SetText(IMyTerminalBlock block, StringBuilder sb)
        {
            var settings = GetSettings(block);
            if (settings == null) return;

            int num = 0;
            int.TryParse(sb.ToString(), out num);
            settings.TokensToAdd = Math.Max(0, Math.Min(num, Logic.MaxBoostItems));
            RefreshControls(block);
        }

        // The server works out whether the job may start (Logic.StartStateSync); the button follows it.
        private bool AllowActivation(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null)
                return false;

            if (logic.settings.Activated || !logic.settings.Enabled)
                return false;

            return logic.CanActivateHere();
        }

        // steamId 0: no player pressed it (a timer, a sensor or a programmable block on the server).
        private void ActivateAutoRepair(IMyTerminalBlock block, ulong steamId)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null)
                return;

            if (MyAPIGateway.Session.IsServer)
                logic.RequestActivate(steamId);
            else
                Comms.SyncSettings(new Settings(block.EntityId) { _activated = true });
        }

        private bool GetBoostEnabled(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            return settings != null && settings.BoostEnabled;
        }

        private void SetBoostEnabled(IMyTerminalBlock block, bool value)
        {
            var settings = GetSettings(block);
            if (settings == null) return;

            settings.BoostEnabled = value;
        }

        private bool IsRepairEnabled(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            return settings != null && settings.Enabled;
        }

        private void SetRepairEnabled(IMyTerminalBlock block, bool value)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null) return;

            // Switching on clears a finished job's Activate. On a client the server does that when the change arrives.
            logic.settings.Enabled = value;
            if (value && MyAPIGateway.Session.IsServer)
                logic.OnEnabledByPlayer();

            RefreshControls(block);
        }

        // Redraws the terminal when it shows this block; nothing else changes.
        public static void RefreshControls(IMyTerminalBlock b)
        {
            var session = Instance;
            if (session == null || b == null || session.current != b)
                return;
            if (MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.ControlPanel)
                return;

            b.RefreshCustomInfo();
            b.SetDetailedInfoDirty();

            if (session.tokenLabel != null)
                session.tokenLabel.Label = MyStringId.GetOrCompute(session.TokenLabelText(b));
            foreach (var control in session.ownControls)
                control.UpdateVisual();
        }
    }
}
