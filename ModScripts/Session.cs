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
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation)]
    public class Session : MySessionComponentBase
    {
        public static Session Instance;
        private readonly string BlockSubtype = "MnM";
        private bool controlsInit;
        private bool controlsCreated;
        public Config config;
        public string token;
        public MyDefinitionId tokenId;
        public string tokenName = "";
        public bool boostAvailable;
        // The M&M whose terminal this player has open, or null.
        public IMyTerminalBlock current;
        private List<IMyAssembler> assemblerBlocks = new List<IMyAssembler>();
        private List<IMyTerminalControl> ownControls = new List<IMyTerminalControl>();
        private IMyTerminalControlLabel tokenLabel;
        private int viewPingTicks;
        private const int ViewPingFrames = 60;

        // Server: every M&M runs once a second. They are spread over the 60 ticks of a second, so each tick runs a sixtieth.
        private List<Logic>[] secondBuckets = new List<Logic>[60];
        private int secondTick;
        private int nextBucket;

        // Color Blocks runs on the game thread, a slice of blocks per tick, one press per projector per cooldown.
        private class ColorJob
        {
            public IMyProjector Projector;
            public List<IMySlimBlock> Blocks = new List<IMySlimBlock>();
            public int Next;
        }
        private List<ColorJob> colorJobs = new List<ColorJob>();
        private Dictionary<long, int> colorCooldownUntil = new Dictionary<long, int>();
        private const int ColorBlocksPerTick = 200;
        private const int ColorCooldownFrames = 600;

        public void SetToken(string boostItem, bool log = false)
        {
            tokenId = default(MyDefinitionId);
            token = "";
            tokenName = "";
            boostAvailable = false;

            string trimmed = boostItem == null ? "" : boostItem.Trim();
            MyDefinitionId id;
            MyPhysicalItemDefinition def;
            if (trimmed.Length == 0
                || !MyDefinitionId.TryParse(trimmed, out id)
                || !MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id, out def))
            {
                if (log)
                {
                    string shown = trimmed.Length == 0 ? "(empty)" : trimmed;
                    MyLog.Default.WriteLineAndConsole($"M&M Config.xml: Boost_Consumption_Item was {shown}, using boost disabled");
                }
                return;
            }

            tokenId = id;
            token = id.SubtypeName;
            tokenName = def.DisplayNameText;
            boostAvailable = true;
        }

        public override void BeforeStart()
        {
            Instance = this;
            MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(6200, Comms.MessageHandler);

            if (MyAPIGateway.Session.IsServer)
                config = Config.LoadConfig();
            else
                Comms.RequestConfig();
        }

        public override void UpdateBeforeSimulation()
        {
            try
            {
                if (MyAPIGateway.Session.IsServer)
                    RunSecondBucket();

                if (colorJobs.Count > 0)
                    RunColorJobs();

                if (MyAPIGateway.Utilities.IsDedicated || ++viewPingTicks < ViewPingFrames)
                    return;

                viewPingTicks = 0;
                PingViewedBlock();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M Session update exception: {ex.Message}");
            }
        }

        public void AddMnM(Logic logic)
        {
            var bucket = secondBuckets[nextBucket] ?? (secondBuckets[nextBucket] = new List<Logic>());
            nextBucket = (nextBucket + 1) % secondBuckets.Length;
            if (!bucket.Contains(logic))
                bucket.Add(logic);
        }

        private void RunSecondBucket()
        {
            var bucket = secondBuckets[secondTick];
            secondTick = (secondTick + 1) % secondBuckets.Length;
            if (bucket == null)
                return;

            for (int i = bucket.Count - 1; i >= 0; i--)
            {
                Logic logic = bucket[i];
                if (logic.Projector == null || logic.Projector.MarkedForClose || logic.Projector.Closed)
                {
                    bucket.RemoveAtFast(i);
                    continue;
                }
                logic.RunSecond();
            }
        }

        // While this player has an M&M's terminal open, the server sends them its info text and keeps the ETC current.
        private void PingViewedBlock()
        {
            if (current == null)
                return;

            if (current.Closed || MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.ControlPanel)
            {
                current = null;
                return;
            }

            if (MyAPIGateway.Session.IsServer)
            {
                var logic = GetLogic(current);
                if (logic != null)
                    logic.myControlPanelOnOpenUpdate = true;
            }
            else
                Comms.SendControlPanelUpdate(current.EntityId);
        }

        public void InitControls()
        {
            if (!controlsInit)
            {
                MyAPIGateway.TerminalControls.CustomControlGetter += CreateControls;
                controlsInit = true;
            }
        }

        private static Logic GetLogic(IMyTerminalBlock block)
        {
            return block?.GameLogic?.GetAs<Logic>();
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
            activate.Action = Block => ActivateAutoRepair(Block);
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

            assemblerBlocks.Clear();
            MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(block.CubeGrid).GetBlocksOfType(assemblerBlocks);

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
            Dictionary<string, int> missingComps = new Dictionary<string, int>();
            bool createdBlockSource = false;
            if (logic.myBlockSource == null )
            {
                if (Logic.MGPAdapter.Available)
                    logic.myBlockSource = new BlockSourceMGP(logic);
                else
                    logic.myBlockSource = new BlockSourceNormal(logic);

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

        private string FormatCheckForMissingComponents( Logic logic, Dictionary<string, int> someMissingComps )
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
                builder.Append($" {pair.Key} - {pair.Value}\n");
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

        // Server: queues the projector's grid for recoloring to match its projection.
        public void StartColorJob(IMyProjector projector, ulong steamId)
        {
            if (projector == null || !IsProjector(projector) || projector.ProjectedGrid == null)
                return;

            long identity = MyAPIGateway.Players.TryGetIdentityId(steamId);
            if (identity == 0 || !projector.HasPlayerAccess(identity))
                return;

            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            int until;
            if (colorCooldownUntil.TryGetValue(projector.EntityId, out until) && frame < until)
            {
                Comms.NotifyPlayer(steamId, $"Color Blocks is busy; try again in {(until - frame) / 60 + 1} s", false);
                return;
            }
            colorCooldownUntil[projector.EntityId] = frame + ColorCooldownFrames;

            var job = new ColorJob() { Projector = projector };
            projector.ProjectedGrid.GetBlocks(job.Blocks);
            colorJobs.Add(job);
        }

        private void RunColorJobs()
        {
            int budget = ColorBlocksPerTick;
            for (int j = colorJobs.Count - 1; j >= 0 && budget > 0; j--)
            {
                ColorJob job = colorJobs[j];
                IMyProjector projector = job.Projector;
                MyCubeGrid realGrid = projector.CubeGrid as MyCubeGrid;
                if (projector.Closed || realGrid == null || projector.ProjectedGrid == null)
                {
                    colorJobs.RemoveAtFast(j);
                    continue;
                }

                while (job.Next < job.Blocks.Count && budget > 0)
                {
                    budget--;
                    IMySlimBlock fakeBlock = job.Blocks[job.Next++];
                    Vector3D projectedBlockCtr;
                    fakeBlock.ComputeWorldCenter(out projectedBlockCtr);
                    IMySlimBlock block = realGrid.GetCubeBlock(realGrid.WorldToGridInteger(projectedBlockCtr));
                    if (block == null || block.BlockDefinition != fakeBlock.BlockDefinition)
                        continue;
                    if (block.ColorMaskHSV == fakeBlock.ColorMaskHSV && block.SkinSubtypeId == fakeBlock.SkinSubtypeId)
                        continue;

                    realGrid.SkinBlocks(block.Min, block.Max, fakeBlock.ColorMaskHSV, fakeBlock.SkinSubtypeId, false);
                }

                if (job.Next >= job.Blocks.Count)
                    colorJobs.RemoveAtFast(j);
            }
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

        private void ActivateAutoRepair(IMyTerminalBlock block)
        {
            var logic = GetLogic(block);
            if (logic == null || logic.settings == null)
                return;

            if (MyAPIGateway.Session.IsServer)
                logic.RequestActivate(MyAPIGateway.Multiplayer.MyId);
            else
                Comms.SyncSettings(new Settings(block.EntityId) { _activated = true });
        }

        private bool IsProjector(IMyTerminalBlock block)
        {
            return block is IMyProjector && block.BlockDefinition.SubtypeName.Contains(BlockSubtype);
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

        protected override void UnloadData()
        {
            Instance = null;
            MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(6200, Comms.MessageHandler);
            if (controlsInit)
                MyAPIGateway.TerminalControls.CustomControlGetter -= CreateControls;
        }
    }
}
