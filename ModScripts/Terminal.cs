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
    public partial class MnMSession
    {
        private bool controlsInit;
        private bool controlsCreated;
        private List<IMyAssembler> assemblerBlocks = new List<IMyAssembler>();
        private List<IMyTerminalControl> ownControls = new List<IMyTerminalControl>();
        private IMyTerminalControlLabel tokenLabel;
        private IMyTerminalControlLabel statusLabel;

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

            // The game can ask for the controls before the terminal screen is current, so this first ping skips the screen check.
            current = block;
            viewPingTicks = 0;
            PingBlock(block);

            if (tokenLabel != null)
            {
                tokenLabel.Label = MyStringId.GetOrCompute(TokenLabelText(block));
                tokenLabel.UpdateVisual();
            }
            if (statusLabel != null)
            {
                statusLabel.Label = MyStringId.GetOrCompute(StatusLabelText(block));
                statusLabel.UpdateVisual();
            }

            if (controlsCreated) return;

            // Each section starts with a separator line and a capitals heading between rules.
            AddSeparator("SepARepair", controls);
            AddHeading("AllowedWorkLabel", "ALLOWED WORK", controls);

            // Allow Repairs
            var repairs = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlCheckbox, IMyProjector>("AllowRepairs");
            repairs.Enabled = Block => true;
            repairs.SupportsMultipleBlocks = false;
            repairs.Visible = Block => IsProjector(Block);
            repairs.Title = MyStringId.GetOrCompute("Allow Repairs");
            repairs.Tooltip = MyStringId.GetOrCompute("Weld damaged and part-ground blocks back to full, using parts from your containers.");
            repairs.Getter = Block => GetAllowRepairs(Block);
            repairs.Setter = (Block, Value) => SetAllowRepairs(Block, Value);
            AddControl(repairs, controls);

            // Allow Building
            var building = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlCheckbox, IMyProjector>("AllowRBuilding");
            building.Enabled = Block => true;
            building.SupportsMultipleBlocks = false;
            building.Visible = Block => IsProjector(Block);
            building.Title = MyStringId.GetOrCompute("Allow Building");
            building.Tooltip = MyStringId.GetOrCompute("Build the blocks the projector shows that are not on the grid yet, using parts from your containers. On most servers this needs the Multigrid Projector plugin.");
            building.Getter = Block => GetAllowBuilding(Block);
            building.Setter = (Block, Value) => SetAllowBuilding(Block, Value);
            AddControl(building, controls);

            AddSeparator("SepJob", controls);
            AddHeading("JobLabel", "JOB", controls);

            // Start | Stop: one switch (the code still calls the Start half Activate, as the toolbar action id does), the lit half is the job's state. The game greys out a whole control, not a half.
            var job = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlOnOffSwitch, IMyProjector>("MnMJob");
            job.Enabled = Block => AllowJobSwitch(Block);
            job.SupportsMultipleBlocks = false;
            job.Visible = Block => IsProjector(Block);
            job.Title = MyStringId.GetOrCompute("");
            job.Tooltip = MyStringId.GetOrCompute("Start starts a job: the M&M works through the blocks, then stops by itself. Stop ends the job now. The projector's own On/Off pauses a job.");
            job.OnText = MyStringId.GetOrCompute("Start");
            job.OffText = MyStringId.GetOrCompute("Stop");
            job.Getter = Block => IsJobActive(Block);
            job.Setter = (Block, Value) => SetJobActive(Block, Value);
            AddControl(job, controls);

            // Live status, under the switch
            statusLabel = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlLabel, IMyProjector>("MnMStatus");
            statusLabel.Enabled = Block => true;
            statusLabel.SupportsMultipleBlocks = false;
            statusLabel.Visible = Block => IsProjector(Block);
            statusLabel.Label = MyStringId.GetOrCompute(StatusLabelText(block));
            AddControl(statusLabel, controls);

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
            text.Tooltip = MyStringId.GetOrCompute("How many boost items to spend. Each one adds boost time, and blocks go faster while boost time lasts.");
            text.Getter = Block => GetText(Block);
            text.Setter = (Block, Builder) => SetText(Block, Builder);
            AddControl(text, controls);

            // Apply Boost Timer
            var boost = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyProjector>("Boost");
            boost.Enabled = Block => true;
            boost.SupportsMultipleBlocks = false;
            boost.Visible = Block => IsProjector(Block);
            boost.Title = MyStringId.GetOrCompute("Add Boost Time");
            boost.Tooltip = MyStringId.GetOrCompute("Takes that many boost items from your containers and adds the boost time. Boost time runs down only while the M&M is working on a block.");
            boost.Action = Block => AddBoostTime(Block);
            AddControl(boost, controls);

            // Assembler List
            var assemblerLists = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlListbox, IMyProjector>("AssemblerList");
            assemblerLists.Enabled = Block => true;
            assemblerLists.SupportsMultipleBlocks = false;
            assemblerLists.Visible = Block => IsProjector(Block);
            assemblerLists.Title = MyStringId.GetOrCompute("Select Assembler To Queue Components");
            assemblerLists.Tooltip = MyStringId.GetOrCompute("The assembler that Check Missing Comps sends the missing parts to.");
            assemblerLists.ListContent = GetAssemblerList;
            assemblerLists.VisibleRowsCount = 4;
            assemblerLists.Multiselect = false;
            assemblerLists.ItemSelected = SetAssembler;
            AddControl(assemblerLists, controls);

            // Tag Warning, above the cargo controls it is about
            var tagLabel = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlLabel, IMyProjector>("TagLabel");
            tagLabel.Enabled = Block => true;
            tagLabel.SupportsMultipleBlocks = false;
            tagLabel.Visible = Block => IsProjectorAndTaggable(Block);
            tagLabel.Label = MyStringId.GetOrCompute($"***Add tag {config.containerTag} to containers***");
            AddControl(tagLabel, controls);

            // Missing Comps
            var missingComps = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlButton, IMyProjector>("MissingComps");
            missingComps.Enabled = Block => CanCheckForMissingComponents(Block);
            missingComps.SupportsMultipleBlocks = false;
            missingComps.Visible = Block => IsProjector(Block);
            missingComps.Title = MyStringId.GetOrCompute("Check Missing Comps");
            missingComps.Tooltip = MyStringId.GetOrCompute("Lists the parts the job still needs and lets you send them to the assembler you picked.");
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
            color.Tooltip = MyStringId.GetOrCompute("Paints this grid's blocks the colors of the projection.");
            color.Action = Block => ColorBlocks(Block);
            AddControl(color, controls);

            controlsCreated = true;
        }

        private void AddSeparator(string id, List<IMyTerminalControl> controls)
        {
            var separator = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlSeparator, IMyProjector>(id);
            separator.Enabled = Block => true;
            separator.SupportsMultipleBlocks = false;
            separator.Visible = Block => IsProjector(Block);
            AddControl(separator, controls);
        }

        // A label costs about two text lines of height per line of text, so headings stay one line.
        private void AddHeading(string id, string title, List<IMyTerminalControl> controls)
        {
            var heading = MyAPIGateway.TerminalControls.CreateControl<IMyTerminalControlLabel, IMyProjector>(id);
            heading.Enabled = Block => true;
            heading.SupportsMultipleBlocks = false;
            heading.Visible = Block => IsProjector(Block);
            heading.Label = MyStringId.GetOrCompute("=== " + title + " ===");
            AddControl(heading, controls);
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
            return GetSettings(block) != null;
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
            return $"{amount} {tokenName} = {TimeSpan.FromSeconds((double)boostTime * amount)} boost";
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

        // The server works out whether the job may start (Logic.StartStateSync); the switch follows it. It stays live while
        // a job runs, so Stop is always there.
        public bool AllowJobSwitch(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null)
                return false;

            return logic.settings.Activated || logic.CanActivateHere();
        }

        // A job is running, waiting or paused: the Activate half is lit.
        public bool IsJobActive(IMyTerminalBlock block)
        {
            var settings = GetSettings(block);
            return settings != null && settings.Activated;
        }

        private void SetJobActive(IMyTerminalBlock block, bool active)
        {
            if (active)
                ActivateAutoRepair(block, MyAPIGateway.Multiplayer.MyId);
            else
                StopAutoRepair(block);

            // The server answers with the real state; until then the switch shows the one it still has.
            RefreshControls(block);
        }

        // The status label's text for the selected block: the info panel's lines, in fewer words (Panel.cs).
        private string StatusLabelText(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            return logic == null || string.IsNullOrEmpty(logic.myStatusLine) ? " " : logic.myStatusLine;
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

        // A client asks the server (Logic.ApplyClientChange checks access); on the server it stops the job at once.
        private void StopAutoRepair(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null)
                return;

            if (MyAPIGateway.Session.IsServer)
                logic.RequestStop();
            else
                Comms.SyncSettings(new Settings(block.EntityId) { _activated = false });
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
            if (session.statusLabel != null)
                session.statusLabel.Label = MyStringId.GetOrCompute(session.StatusLabelText(b));
            foreach (var control in session.ownControls)
                control.UpdateVisual();
        }
    }
}
