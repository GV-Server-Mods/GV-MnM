using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using VRage;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using Sandbox.Definitions;
using VRageMath;
using Sandbox.Game.EntityComponents;
using VRage.Utils;
using SpaceEngineers.Game.ModAPI;
using VRage.Game.ModAPI.Network;
using VRage.Sync;

namespace AutoRepair
{
    // Whether a job may start, worked out on the server and read by every player's Activate button.
    public enum StartState
    {
        Off,
        Ready,
        Running,
        NotReady,
        Moving,
        NoOwner,
        NotMainOwner,
        NotEnoughBuilt,
        NeedsMGP
    }

    [MyEntityComponentDescriptor(typeof(MyObjectBuilder_Projector), false, "MnMLarge", "MnMSmall")]
    public class Logic : MyGameLogicComponent
    {
        // Set by the server only when it changes; reaches players who join or stream the grid in later too. The game makes
        // it only when this is the block's one game logic, so it can be null.
        public MySync<int, SyncDirection.FromServer> StartStateSync;
        public const int MaxBoostItems = 100000;

        // Players with this terminal open, by Steam id, and the frame of their last ping (Session.PingViewedBlock).
        private Dictionary<ulong, int> myViewers = new Dictionary<ulong, int>();
        private List<ulong> myViewerScratch = new List<ulong>();
        private const int ViewerTimeoutFrames = 180;
        private List<IMyTerminalBlock> myBoostBlocks = new List<IMyTerminalBlock>();

        private readonly Guid cpmID = new Guid("801f61c8-140e-4f2e-9a0a-b14889776868");
        // The saved copy of the timers is at most this many seconds old (the timers are whole seconds, so at most this much is lost).
        private const int SaveIntervalSeconds = 10;
        private int mySecondsToSave = SaveIntervalSeconds;
        public bool isServer;
        public bool isDedicated;
        public int gameThreadId;
        public IMyProjector Projector { get; private set; }
        public Settings settings;

        // UI
        private RepairErrors results = RepairErrors.None;
        public bool myControlPanelOnOpenUpdate;
        private int myConstructionCompleteETC;
        private StringBuilder myDetailBuilder = new StringBuilder();
        public string myDetailInfo;
        public string DetailInfo
        {
            get { return myDetailInfo; }
            set
            {
                // Sent only when it changes, and only to players with the terminal open.
                if (myDetailInfo == value)
                    return;

                myDetailInfo = value;
                Projector.RefreshCustomInfo();
                if (!isDedicated)
                    Session.RefreshControls(Projector);
                SendDetailToViewers();
            }
        }


        // Construction
        public static int ourConstructionDelaySeconds = 10;
        public bool IsBoosted { get; private set; }
        public float WelderSpeed { get; private set; }
        
        private bool myCanConstruct;
        // Seconds left on the start delay or the current block; below zero, time carried to the next block.
        private float myTimeLeft;
        public float myBuiltRatio;
        public List<IMySlimBlock> myBuiltRatioScratchpad = new List<IMySlimBlock>();

        private int mySettingsRequests;
        private bool myGridChanged;

        // Job waiting for components: seconds waited, or -1 when not waiting.
        private int myWaitSeconds = -1;
        private const int WaitRecheckSeconds = 5;
        private string myWaitSummary;
        private Dictionary<string, int> myWaitComponents = new Dictionary<string, int>();
        private Dictionary<string, int> myWaitNeeded = new Dictionary<string, int>();
        private List<KeyValuePair<string, int>> myWaitSorted = new List<KeyValuePair<string, int>>();
        private StringBuilder myWaitBuilder = new StringBuilder();
        private StringBuilder myWaitLogBuilder = new StringBuilder();
        private string myWaitLogged;
        private string mySkippedDlcText;
        private IMyCubeGrid mySubscribedGrid;

        private bool myHasRunConstructionInit;
        private bool myHasCompletedConstruction;
        private Settings mySettingsAtConstructionTime;
        public IBlockSource myBlockSource;
        // The block being worked on (myActiveBlockSlot, reused for every search), or null.
        private ActiveBlock myActiveBlock;
        private ActiveBlock myActiveBlockSlot = new ActiveBlock();
        public InventoryHelper myInventoryHelper = new InventoryHelper();

        // MGP - Multi-Grid Projector
        static private MGPAdapter myMGPAdapter;
        static public MGPAdapter MGPAdapter => myMGPAdapter ?? (myMGPAdapter = new MGPAdapter() );

        // Since the ~2026-11-20 game hotfix the vanilla projector refuses to build for the MnM in survival, so building needs
        // MGP there; its builder check is for survival only, so creative builds without it. Repairs need neither.
        // A client can't see the server's MGP, so on a client this follows Allow Building.
        static public bool BuildPathAvailable => MGPAdapter.Available || MyAPIGateway.Session.CreativeMode;
        public bool BuildEnabled => settings.AllowBuild && (BuildPathAvailable || !isServer);

        // Blocks dropped after failing twice in the current job.
        private int myFailedBuilds;
        private int myFailedRepairs;
        // Kept for the one log line written when a job ends.
        private int myBuiltCount;
        private int myRepairedCount;
        private FailReasonType myLastProblem;
        private const int DentSweepBlocksPerPass = 500;



        public override void Init(MyObjectBuilder_EntityBase objectBuilder)
        {
            base.Init(objectBuilder);

            NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
            NeedsUpdate |= MyEntityUpdateEnum.EACH_100TH_FRAME;
        }

        public override void UpdateOnceBeforeFrame()
        {
            isServer = MyAPIGateway.Session.IsServer;
            isDedicated = MyAPIGateway.Utilities.IsDedicated;
            Projector = Entity as IMyProjector;
            gameThreadId = Environment.CurrentManagedThreadId;
            myInventoryHelper.Owner = Projector;

            if (Projector.CubeGrid?.Physics == null)
                return;

            Projector.AppendingCustomInfo += CustomInfo;
            Session.Instance.InitControls();
            WelderSpeed = MyAPIGateway.Session.WelderSpeedMultiplier;

            if (isServer)
            {
                Projector.IsWorkingChanged += CheckIsWorking;
                settings = LoadSettings();
                Session.Instance.AddMnM(this);
            }
            else
            {
                mySettingsRequests++;
                Comms.RequestSettings(Projector.EntityId);
                if (StartStateSync != null)
                    StartStateSync.ValueChanged += OnStartStateChanged;
            }
        }

        private void OnStartStateChanged(MySync<int, SyncDirection.FromServer> sync)
        {
            Session.RefreshControls(Projector);
        }

        // Whether this machine's Activate button is enabled. The server checks again when the press arrives.
        public bool CanActivateHere()
        {
            if (StartStateSync != null)
                return StartStateSync.Value == (int)StartState.Ready;
            return !isServer || myCanConstruct;
        }

        // Server, once a second, from the session's loop (each M&M on its own tick of the second).
        public void RunSecond()
        {
            try
            {
                // The boost and build timers count down on their own; keep the saved copy within SaveIntervalSeconds of them.
                if (settings != null && (settings.TokenTimer > 0 || settings.BuildTimer > 0) && --mySecondsToSave <= 0)
                {
                    mySecondsToSave = SaveIntervalSeconds;
                    SaveSettingsSafe();
                }

                if (settings == null || !settings.Enabled || !Projector.IsWorking)
                    return;

                if (settings.Activated)
                    RunJobSecond();

                SetDetailInfo();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M RunSecond exception: {ex}");
            }
        }

        public override void UpdateBeforeSimulation100()
        {
            try
            {
                if (settings == null && Projector != null)
                {
                    if (isServer)
                        settings = LoadSettings();
                    else if (mySettingsRequests < 5)
                    {
                        // Projected MnM blocks have no server copy and never get an answer; stop asking after a few tries.
                        // Opening the terminal asks again (Session.CreateControls).
                        mySettingsRequests++;
                        Comms.RequestSettings(Projector.EntityId);
                    }
                    return;
                }

                if (!isServer)
                    return;

                if (!settings.Enabled || !Projector.IsWorking)
                {
                    UpdateStartState();
                    return;
                }

                myCanConstruct = CanConstruct();

                // A start-up check that failed earlier (moving, ownership) clears once it passes, so the panel
                // shows "Ready To Activate" again. Job results (Completed, Missing_Components) stay on screen.
                if (myCanConstruct && IsStartCheckError(results))
                    results = RepairErrors.None;

                if (settings.Activated)
                {
                    // QUERY: This seems fragile, like it might overwrite more valuable repair state.
                    // TODO: On further reflection, GetGridBlocksRatio should return a RepairErrors
                    if (myCanConstruct)
                        results = RepairErrors.None;
                    else
                        ConstructionReset();

                    if (myControlPanelOnOpenUpdate && myBlockSource != null)
                    {
                        myConstructionCompleteETC = myBlockSource.GetBlockBuildTimeTotal();
                        myControlPanelOnOpenUpdate = false;
                    }
                }

                UpdateStartState();
            }
            catch(Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M UpdateBeforeSimulation100 Exception: {ex}");
            }
        }

        private static bool IsStartCheckError(RepairErrors error)
        {
            return error == RepairErrors.Speed_Must_Be_Under_2_m_s ||
                error == RepairErrors.Not_Static ||
                error == RepairErrors.Not_Enough_Completed_Blocks ||
                error == RepairErrors.Projector_Needs_Owner ||
                error == RepairErrors.Not_Majority_Owner_Of_Grid ||
                error == RepairErrors.Building_Needs_MGP;
        }

        // Server: syncs the start state when it changes.
        private void UpdateStartState()
        {
            if (StartStateSync == null || settings == null)
                return;

            StartState state;
            if (!settings.Enabled || !Projector.IsWorking)
                state = StartState.Off;
            else if (settings.Activated)
                state = StartState.Running;
            else if (myCanConstruct)
                state = StartState.Ready;
            else
                state = StartStateFor(results);

            if (StartStateSync.Value != (int)state)
                StartStateSync.Value = (int)state;
        }

        private static StartState StartStateFor(RepairErrors error)
        {
            switch (error)
            {
                case RepairErrors.Speed_Must_Be_Under_2_m_s:
                case RepairErrors.Not_Static:
                    return StartState.Moving;
                case RepairErrors.Projector_Needs_Owner:
                    return StartState.NoOwner;
                case RepairErrors.Not_Majority_Owner_Of_Grid:
                    return StartState.NotMainOwner;
                case RepairErrors.Not_Enough_Completed_Blocks:
                    return StartState.NotEnoughBuilt;
                case RepairErrors.Building_Needs_MGP:
                    return StartState.NeedsMGP;
                default:
                    return StartState.NotReady;
            }
        }

        // Server: a change a player made in this terminal. Only terminal fields count, and only from players with access;
        // anyone else gets the real settings back.
        public void ApplyClientChange(Settings change, ulong steamId)
        {
            if (settings == null || change == null)
                return;

            long identity = MyAPIGateway.Players.TryGetIdentityId(steamId);
            if (identity == 0 || !Projector.HasPlayerAccess(identity))
            {
                Comms.SendSettings(settings, Projector.EntityId, steamId);
                return;
            }

            if (change._enabled.HasValue)
            {
                settings.Enabled = change._enabled.Value;
                if (settings.Enabled)
                    OnEnabledByPlayer();
            }
            if (change._allowRepairs.HasValue)
                settings.AllowRepairs = change._allowRepairs.Value;
            if (change._allowBuild.HasValue)
                settings.AllowBuild = change._allowBuild.Value;
            if (change._boostEnabled.HasValue)
                settings.BoostEnabled = change._boostEnabled.Value;
            if (change._tokensToAdd.HasValue)
                settings.TokensToAdd = Math.Max(0, Math.Min(change._tokensToAdd.Value, MaxBoostItems));
            if (change._selectedAssembler.HasValue)
                settings.SelectedAssembler = change._selectedAssembler.Value;
            if (change._activated.HasValue)
            {
                if (change._activated.Value)
                    RequestActivate(steamId);
                else
                    settings.Activated = false;
            }

            UpdateStartState();
        }

        // Server: switching the M&M on clears a finished job's Activate and works out at once whether it may start.
        public void OnEnabledByPlayer()
        {
            settings.Activated = false;
            if (Projector.IsWorking)
                myCanConstruct = CanConstruct();
            UpdateStartState();
        }

        // Server: Activate pressed. Checked here whatever the player's button showed.
        public void RequestActivate(ulong steamId)
        {
            if (settings == null || settings.Activated || !settings.Enabled || !Projector.IsWorking)
                return;

            myCanConstruct = CanConstruct();
            if (!myCanConstruct)
            {
                string reason = results == RepairErrors.None ? "the projection is not ready" : results.ToString().Replace('_', ' ');
                Comms.NotifyPlayer(steamId, $"M&M can't start: {reason}", false);
                UpdateStartState();
                SetDetailInfo();
                return;
            }

            settings.Activated = true;
            UpdateStartState();
        }

        // Server: a player has the terminal open. A new viewer gets the current text at once.
        public void AddViewer(ulong steamId)
        {
            bool isNew = !myViewers.ContainsKey(steamId);
            myViewers[steamId] = MyAPIGateway.Session.GameplayFrameCounter;
            myControlPanelOnOpenUpdate = true;
            if (isNew && myDetailInfo != null)
                Comms.SendPacked(Comms.PackDetailInfo(myDetailInfo, Projector.EntityId), steamId);
        }

        private void SendDetailToViewers()
        {
            if (myViewers.Count == 0)
                return;

            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            myViewerScratch.Clear();
            foreach (var viewer in myViewers)
            {
                if (frame - viewer.Value > ViewerTimeoutFrames)
                    myViewerScratch.Add(viewer.Key);
            }
            foreach (var gone in myViewerScratch)
                myViewers.Remove(gone);
            myViewerScratch.Clear();

            if (myViewers.Count == 0)
                return;

            byte[] data = Comms.PackDetailInfo(myDetailInfo, Projector.EntityId);
            foreach (var viewer in myViewers)
                Comms.SendPacked(data, viewer.Key);
        }

        // Server: spends boost items from the projector's grid, from blocks that are not the buyer's enemy, and adds the time
        // for what it took. Concurrent purchases each add their own time.
        public void BuyBoost(ulong steamId, int amount)
        {
            if (settings == null)
                return;

            long identity = MyAPIGateway.Players.TryGetIdentityId(steamId);
            if (identity == 0 || !Projector.HasPlayerAccess(identity))
                return;

            var session = Session.Instance;
            if (session == null || !session.boostAvailable)
            {
                Comms.NotifyPlayer(steamId, "Boost is not set up on this server", false);
                return;
            }

            if (amount <= 0 || amount > MaxBoostItems)
                return;

            MyDefinitionId boostId = session.tokenId;

            myBoostBlocks.Clear();
            MyAPIGateway.TerminalActionsHelper.GetTerminalSystemForGrid(Projector.CubeGrid).GetBlocksOfType(myBoostBlocks,
                x => x.HasInventory && x.GetUserRelationToOwner(identity) != MyRelationsBetweenPlayerAndBlock.Enemies);

            MyFixedPoint have = 0;
            foreach (var block in myBoostBlocks)
            {
                IMyInventory inv = block.GetInventory();
                if (inv != null)
                    have += inv.GetItemAmount(boostId);
                if (have >= amount)
                    break;
            }

            if (have < amount)
            {
                myBoostBlocks.Clear();
                Comms.NotifyPlayer(steamId, $"Need {amount} {session.tokenName} in connected inventories (have {have.ToIntSafe()})", false);
                return;
            }

            MyFixedPoint needed = amount;
            foreach (var block in myBoostBlocks)
            {
                IMyInventory inv = block.GetInventory();
                if (inv == null)
                    continue;

                MyFixedPoint take = MyFixedPoint.Min(inv.GetItemAmount(boostId), needed);
                if (take <= 0)
                    continue;

                inv.RemoveItemsOfType(take, boostId);
                needed -= take;
                if (needed <= 0)
                    break;
            }
            myBoostBlocks.Clear();

            int seconds = (int)Math.Min((long)session.config.boostTime * amount, int.MaxValue - settings.TokenTimer);
            settings.TokenTimer += seconds;
            settings.BoostEnabled = true;
            SaveNow();
            Comms.NotifyPlayer(steamId, $"Added {TimeSpan.FromSeconds(seconds)} of boost", true);
            if (settings.Enabled && Projector.IsWorking)
                SetDetailInfo();
        }

        // One second of a running job. Server only.
        private void RunJobSecond()
        {
            if (!myHasRunConstructionInit)
            {
                // Check first, then collect: a grid that may not start is never scanned.
                myCanConstruct = CanConstruct();
                if (!myCanConstruct)
                {
                    ConstructionReset();
                    return;
                }

                ConstructionInit();
                if (!myHasRunConstructionInit)
                    return;
            }

            if (ConstructionSettingsChanged() || myHasCompletedConstruction)
            {
                ConstructionReset();
                return;
            }

            if (!myCanConstruct)
                return;

            if (myGridChanged)
                RebuildQueue();

            // A repair block ground away or destroyed during its timer is dropped at once.
            if (myActiveBlock != null && myActiveBlock.IsValid() &&
                myActiveBlock.myBlockToConstruct.myConstructType == ConstructType.Repair &&
                myActiveBlock.myBlockToConstruct.myBlock.IsDestroyed)
            {
                myActiveBlock = null;
                myTimeLeft = 0;
            }

            if (myActiveBlock != null)
                Boost();

            // One second passes per pass. A block is done in the pass its time runs out, and what is left of
            // that second goes to the next block, so short blocks share a second instead of taking one each.
            if (myTimeLeft > 0)
                myTimeLeft -= 1f;

            // Waiting for components: count the wait and look again every few seconds, until the configured limit.
            if (myWaitSeconds >= 0)
            {
                myWaitSeconds++;
                if (myWaitSeconds >= Session.Instance.config.waitForComponents)
                {
                    EndJob(RepairErrors.Missing_Components);
                    return;
                }
                if (myWaitSeconds % WaitRecheckSeconds != 0)
                    return;
            }

            int checkedBlocks = 0;
            while (myTimeLeft <= 0 && checkedBlocks < Session.Instance.config.zeroTimeBlocksPerPass)
            {
                checkedBlocks++;
                if (myActiveBlock == null)
                {
                    myActiveBlockSlot.Reset();
                    RepairErrors found = myBlockSource.GetActiveBlock(myInventoryHelper, myActiveBlockSlot);
                    if (found == RepairErrors.None)
                    {
                        myActiveBlock = myActiveBlockSlot;
                        myWaitSeconds = -1;
                        myTimeLeft += myActiveBlock.myBuildTime;
                    }
                    else
                    {
                        // Nothing to work on: no time is banked while waiting.
                        myTimeLeft = 0;

                        if (found == RepairErrors.Completed)
                        {
                            // Before reporting Completed, reset dents made after the repair list was made, a slice per pass.
                            if (myBlockSource.IsRepairing && !myBlockSource.SweepDents(DentSweepBlocksPerPass))
                                return;

                            EndJob(RepairErrors.Completed);
                            return;
                        }

                        // Nothing left can be done now (components short, or blocks hang off one that is): wait.
                        if (Session.Instance.config.waitForComponents <= 0)
                        {
                            EndJob(RepairErrors.Missing_Components);
                            return;
                        }
                        if (myWaitSeconds < 0)
                        {
                            myWaitSeconds = 0;
                            myWaitLogged = null;
                        }
                        UpdateWaitSummary();
                        return;
                    }
                }

                if (myTimeLeft > 0)
                    break;

                FinishActiveBlock();
            }

            SyncBuildTimer();
        }

        // Builds or repairs the active block once its timer has run out.
        private void FinishActiveBlock()
        {
            BlockToConstruct target = myActiveBlock.myBlockToConstruct;

            // Someone may have welded the block during its timer, so the missing components are counted again.
            // The inventories found at selection are tried first; a full search follows if they no longer hold it all.
            myActiveBlock.UpdateMissingComponents();
            bool hasComponents = myInventoryHelper.DoInventoriesContainMissingComponents(myActiveBlock.myMissingComponents, myActiveBlock.myInventories);
            if (!hasComponents)
            {
                myActiveBlock.UpdateMissingComponents();
                hasComponents = myInventoryHelper.GetInventoriesContainingMissingComponents(Projector.CubeGrid, myActiveBlock.myMissingComponents, myActiveBlock.myInventories);
            }

            bool done = false;
            if (!hasComponents)
                target.myLastFailReason = FailReasonType.MissingComponents;
            else if (target.myConstructType == ConstructType.Build)
                done = MoveAndBuild(myActiveBlock);
            else
                done = MoveAndRepair(myActiveBlock);

            myActiveBlock = null;

            if (done)
            {
                if (target.myConstructType == ConstructType.Build)
                    myBuiltCount++;
                else
                    myRepairedCount++;
                return;
            }

            myLastProblem = target.myLastFailReason;

            // A repair block destroyed meanwhile is simply gone, not a failure.
            if (target.myConstructType == ConstructType.Repair && target.myBlock.IsDestroyed)
                return;

            // Components taken during the timer: back in the queue, and the wait covers them.
            // Anything else (a blocked cell, a refused build) gets one more try, then the block is dropped.
            if (target.myLastFailReason == FailReasonType.MissingComponents)
                myBlockSource.Requeue(target, false);
            else if (!myBlockSource.Requeue(target, true))
            {
                if (target.myConstructType == ConstructType.Build)
                    myFailedBuilds++;
                else
                    myFailedRepairs++;
            }
        }

        private void EndJob(RepairErrors result)
        {
            results = result;
            LogJobEnd();
            ConstructionReset();

            // Activate lights up again at once rather than at the next 100-tick check.
            myCanConstruct = CanConstruct();
            UpdateStartState();
        }

        // A split or merge (a damaged piece breaking off, a ship docking) changes what the job covers: collect again.
        private void RebuildQueue()
        {
            myGridChanged = false;
            ConstructionCallbackRegistration(true);
            myActiveBlock = null;
            myTimeLeft = 0;
            myWaitSeconds = -1;
            myBlockSource.CollectBlocks();
            mySkippedDlcText = myBlockSource.SkippedDlcText;
        }

        // What the job waits for, shown on the panel: each component cargo is short of, up to three. The log line also gives
        // what cargo holds against what the remaining blocks still need, so a short count is not read as the whole need
        // (hub #790, a turret 7 plates short with 233 in cargo read as "needs 7").
        private void UpdateWaitSummary()
        {
            int blocks = myBlockSource.RemainingBlocks;
            myWaitComponents.Clear();

            // Creative takes nothing from cargo, so only blocked blocks make it wait.
            if (!MyAPIGateway.Session.CreativeMode)
            {
                myBlockSource.GetMissingComponentsAll(myWaitComponents);
                myWaitNeeded.Clear();
                foreach (var pair in myWaitComponents)
                    myWaitNeeded[pair.Key] = pair.Value;

                // Leaves only what cargo is short of.
                myInventoryHelper.GetInventoriesContainingMissingComponents(Projector.CubeGrid, myWaitComponents, null);
            }

            if (myWaitComponents.Count == 0)
            {
                myWaitSummary = blocks == 1 ? "1 block can't be built yet" : $"{blocks} blocks can't be built yet";
                return;
            }

            myWaitSorted.Clear();
            foreach (var pair in myWaitComponents)
                myWaitSorted.Add(pair);
            myWaitSorted.SortNoAlloc((a, b) => b.Value.CompareTo(a.Value));

            // The panel line stays short; the cargo and block figures go to the log, one line per change.
            string stillNeed = blocks == 1 ? "the block still needs" : "the blocks left still need";
            myWaitBuilder.Clear();
            myWaitLogBuilder.Clear();
            int shown = Math.Min(3, myWaitSorted.Count);
            for (int i = 0; i < myWaitSorted.Count; i++)
            {
                string name = ComponentName(myWaitSorted[i].Key);
                int shortBy = myWaitSorted[i].Value;
                int needed;
                myWaitNeeded.TryGetValue(myWaitSorted[i].Key, out needed);

                if (i < shown)
                {
                    if (i > 0)
                        myWaitBuilder.Append("\n   ");
                    myWaitBuilder.Append("Still short: ").Append(shortBy).Append(' ').Append(name);
                }

                if (i > 0)
                    myWaitLogBuilder.Append("; ");
                myWaitLogBuilder.Append("short ").Append(shortBy).Append(' ').Append(name)
                    .Append(" (cargo has ").Append(needed - shortBy).Append(", ").Append(stillNeed).Append(' ').Append(needed).Append(')');
            }
            if (myWaitSorted.Count > shown)
            {
                int more = myWaitSorted.Count - shown;
                myWaitBuilder.Append("\n   Still short of ").Append(more).Append(more == 1 ? " more component" : " more components");
            }
            myWaitSummary = myWaitBuilder.ToString();

            string logText = myWaitLogBuilder.ToString();
            if (logText != myWaitLogged)
            {
                myWaitLogged = logText;
                MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' waiting for components: {logText}");
            }
        }

        private static string ComponentName(string subtype)
        {
            MyPhysicalItemDefinition def;
            var id = new MyDefinitionId(typeof(MyObjectBuilder_Component), subtype);
            return MyDefinitionManager.Static.TryGetPhysicalItemDefinition(id, out def) ? def.DisplayNameText : subtype;
        }

        private void Boost()
        {
            if (settings.TokenTimer <= 0 || !settings.BoostEnabled)
            {
                if (IsBoosted)
                {
                    IsBoosted = false;
                    if (myTimeLeft > 0)
                        myTimeLeft *= Session.Instance.config.boostAmount;
                }
            }
            else if (settings.BoostEnabled)
            {
                if (myActiveBlock.IsValid())
                    settings.TokenTimer--;

                if (!IsBoosted)
                {
                    IsBoosted = true;
                    if (myTimeLeft > 0)
                        myTimeLeft /= Session.Instance.config.boostAmount;
                }
            }
        }


        // Builds the projected block the way a hand weld does: the game places it at its first stage with the first component
        // free, so that component is taken from cargo, then the rest goes into the block's stockpile and it is welded to full.
        // The game gives the new block the projector owner; it is never stripped or handed to another owner, which keeps the
        // links Multigrid Projector repairs on hotbars intact. In creative the block is placed whole and needs no components.
        private bool MoveAndBuild(ActiveBlock activeBlock)
        {
            BlockToConstruct target = activeBlock.myBlockToConstruct;
            try
            {
                IMySlimBlock projected = target.myBlock;
                if (target.myConstructType != ConstructType.Build || projected.IsDestroyed || !MGPAdapter.ProjectorCanBuild(Projector, activeBlock))
                {
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }

                IMyCubeGrid builtGrid = Projector.CubeGrid;
                if (MGPAdapter.Available)
                    builtGrid = MGPAdapter.MgpAgent.GetBuiltGrid(Projector.EntityId, target.myMGPBlockLocation.Value.GridIndex);
                if (builtGrid == null)
                {
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }

                bool creative = MyAPIGateway.Session.CreativeMode;
                var cubeDef = projected.BlockDefinition as MyCubeBlockDefinition;
                if (cubeDef == null || cubeDef.Components == null || cubeDef.Components.Length == 0)
                {
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }
                MyDefinitionId firstComponent = cubeDef.Components[0].Definition.Id;
                if (!creative && !myInventoryHelper.HasItem(activeBlock.myInventories, firstComponent))
                {
                    target.myLastFailReason = FailReasonType.MissingComponents;
                    return false;
                }

                // Block limiter plugins can remove a block as it is placed, so the block is found again by position.
                Vector3D projectedCenter;
                projected.ComputeWorldCenter(out projectedCenter);
                Vector3I blockPos = builtGrid.WorldToGridInteger(projectedCenter);

                // Calls MyProjectorBase.BuildInternal.
                MGPAdapter.ProjectorBuild(Projector, activeBlock);

                IMySlimBlock built = builtGrid.GetCubeBlock(blockPos);
                if (built == null || built.BlockDefinition.Id != cubeDef.Id)
                {
                    // The game refused it (DLC, PCU or block limit) or a limiter removed it.
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }

                if (!creative)
                {
                    myInventoryHelper.TakeOne(activeBlock.myInventories, firstComponent);
                    foreach (var inventory in activeBlock.myInventories)
                    {
                        if (InventoryHelper.IsUsable(inventory))
                            built.MoveItemsToConstructionStockpile(inventory);
                    }
                }

                MyCubeBlock cubeBlock = built.FatBlock as MyCubeBlock;
                if (cubeBlock == null || cubeBlock.CanContinueBuild())
                    built.IncreaseMountLevel(built.MaxIntegrity - built.Integrity, Projector.OwnerId);

                // A block built into a dented gap shares its neighbours' bones; reset them all.
                built.FixBones(0, float.MaxValue);

                if (!built.IsFullIntegrity)
                {
                    // Placed but short of components: it stays as a construction site and comes back as a repair.
                    target.myLastFailReason = FailReasonType.MissingComponents;
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M MoveAndBuild exception on {target.myBlock?.BlockDefinition?.DisplayNameText}: {ex}");
            }
            target.myLastFailReason = FailReasonType.Blocked;
            return false;
        }

        // Repairs from the block's own stockpile topped up from cargo, and resets its dents however deep. In creative the
        // game welds without components.
        private bool MoveAndRepair(ActiveBlock activeBlock)
        {
            BlockToConstruct target = activeBlock.myBlockToConstruct;
            try
            {
                IMySlimBlock block = target.myBlock;
                if (target.myConstructType != ConstructType.Repair || block.IsDestroyed)
                {
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }

                block.FixBones(0, float.MaxValue);

                if (!MyAPIGateway.Session.CreativeMode)
                {
                    foreach (var inventory in activeBlock.myInventories)
                    {
                        if (InventoryHelper.IsUsable(inventory))
                            block.MoveItemsToConstructionStockpile(inventory);
                    }

                    activeBlock.myMissingComponents.Clear();
                    block.GetMissingComponents(activeBlock.myMissingComponents);
                    if (activeBlock.myMissingComponents.Count != 0)
                    {
                        target.myLastFailReason = FailReasonType.MissingComponents;
                        return false;
                    }
                }

                MyCubeBlock cubeBlock = block.FatBlock as MyCubeBlock;
                if (cubeBlock != null && !cubeBlock.CanContinueBuild())
                {
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }

                block.IncreaseMountLevel(block.MaxIntegrity - block.Integrity, Projector.OwnerId);
                block.UpdateVisual();

                // Repair keeps a block's owner and share mode, as hand welding does. Only blocks with no owner get one.
                if (cubeBlock != null && cubeBlock.OwnerId == 0)
                {
                    var owner = Projector.CubeGrid.BigOwners[0] != 0 ? Projector.CubeGrid.BigOwners[0] : Projector.OwnerId;
                    cubeBlock.ChangeBlockOwnerRequest(owner, MyOwnershipShareModeEnum.Faction);
                }

                return true;
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M MoveAndRepair exception on {target.myBlock?.BlockDefinition?.DisplayNameText}: {ex}");
            }
            target.myLastFailReason = FailReasonType.Blocked;
            return false;
        }

        // Raised mid-simulation: the job collects again on its next pass instead of stopping.
        private void OnGridChanged(IMyCubeGrid aMainGrid, IMyCubeGrid aSubGrid)
        {
            myGridChanged = true;
        }

        public bool CanConstruct()
        {
            if (!IsStatic()) 
                return false;

            if (Projector.OwnerId == 0)
            {
                results = RepairErrors.Projector_Needs_Owner;
                return false;
            }

            IMyFaction gridFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(Projector.CubeGrid.BigOwners[0]);
            IMyFaction projectorFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(Projector.OwnerId);

            if (gridFaction != null && projectorFaction != null && gridFaction != projectorFaction)
            {
                results = RepairErrors.Not_Majority_Owner_Of_Grid;
                return false;
            }

            if (gridFaction == null || projectorFaction == null)
            {
                if (Projector.CubeGrid.BigOwners[0] != Projector.OwnerId)
                {
                    results = RepairErrors.Not_Majority_Owner_Of_Grid;
                    return false;
                }
            }

            if (settings.AllowBuild && !settings.AllowRepairs && !BuildEnabled)
            {
                results = RepairErrors.Building_Needs_MGP;
                return false;
            }

            if (Session.Instance.config.built <= 0)
                return true;

            // A client can't tell whether the server has MGP, so with repairs on it lets Activate through;
            // the server runs the real check.
            if (settings.AllowRepairs && (!BuildEnabled || !isServer))
                return true;

            if (!Projector.IsProjecting)
                return false;

            float projectionRatio = (float)(Projector.TotalBlocks - Projector.RemainingBlocks) / Projector.TotalBlocks;
            if (projectionRatio < Session.Instance.config.built)
            {
                results = RepairErrors.Not_Enough_Completed_Blocks;
                return false;
            }

            IMyCubeGrid grid = Projector.ProjectedGrid;
            if (grid == null)
                return false;


            if (Session.Instance.config.built == 0.0f)
                return true;
            else
            {
                myBuiltRatioScratchpad.Clear();
                grid.GetBlocks(myBuiltRatioScratchpad);
                int built = 0;

                foreach (var bk in myBuiltRatioScratchpad)
                {
                    if (bk.Dithering != -1f)
                        continue;
                    if (bk.IsFullIntegrity)
                        built++;
                }

                myBuiltRatio = (float)built / Projector.TotalBlocks;
                if (myBuiltRatio >= Session.Instance.config.built)
                    return true;

                results = RepairErrors.Not_Enough_Completed_Blocks;
                return false;
            }
        }

        // Parked: under 2 m/s. A station is not required.
        private bool IsStatic()
        {
            MyPhysicsComponentBase physics = Projector.CubeGrid?.Physics;
            if (physics == null)
                return true;

            if (physics.LinearVelocity.LengthSquared() > 4f)
            {
                results = RepairErrors.Speed_Must_Be_Under_2_m_s;
                return false;
            }
            return true;
        }

        private void CustomInfo(IMyTerminalBlock block, StringBuilder builder)
        {
            //builder.Clear();
            builder.Append(DetailInfo);
        }

        private void CheckIsWorking(IMyCubeBlock block)
        {
            if (settings == null)
                return;

            if (!Projector.IsWorking)
            {
                ConstructionReset();
                settings.Enabled = false;
                results = RepairErrors.None;
                SetDetailInfo();
                UpdateStartState();
            }
        }

        private void ConstructionReset(bool doResetActivated = true)
        {
            myCanConstruct = false;
            myHasRunConstructionInit = false;
            myBuiltRatio = 0;
            myHasCompletedConstruction = false;

            myActiveBlock = null;
            myBlockSource = null;
            myTimeLeft = 0;
            SyncBuildTimer();

            myWaitSeconds = -1;
            myGridChanged = false;

            if (doResetActivated)
            {
                settings.Activated = false;

                ConstructionCallbackRegistration(false);
            }
        }
        
        private bool ConstructionSettingsChanged()
        {
            if (settings != null && mySettingsAtConstructionTime != null )
            {
                if (settings.Activated != mySettingsAtConstructionTime.Activated) 
                    return true;
                if (settings.AllowBuild != mySettingsAtConstructionTime.AllowBuild)
                    return true;
                if (settings.AllowRepairs != mySettingsAtConstructionTime.AllowRepairs)
                    return true;

            }
            return false;
        }

        private void SetDetailInfo(string text = null)
        {
            myDetailBuilder.Clear();

            myDetailBuilder.AppendLine($"\n M&M Info w/{MGPAdapter.LogVersionShort()} :");

            if (!settings.Enabled)
            {
                myDetailBuilder.AppendLine("Status = Off");
            }
            else
            {
                if (settings.TokenTimer > 0 && settings.BoostEnabled)
                    myDetailBuilder.AppendLine($" Boost ON | Remaining: {TimeSpan.FromSeconds(settings.TokenTimer)}");
                else
                    myDetailBuilder.AppendLine($" Boost OFF | Remaining: {TimeSpan.FromSeconds(settings.TokenTimer)}");

                if (settings.Activated && myBlockSource == null)
                    myDetailBuilder.AppendLine("Status: Starting ...");
                else if (settings.Activated && !myHasCompletedConstruction)
                {
                    // The block being worked on counts as remaining until it is done.
                    int remaining = myBlockSource.RemainingBlocks + (myActiveBlock != null ? 1 : 0);
                    myDetailBuilder.AppendLine($"Status: Constructing {remaining}/{myBlockSource.TotalBlocks}");
                    myDetailBuilder.AppendLine($"   ETC: {TimeSpan.FromSeconds(myConstructionCompleteETC)}");

                    if (myWaitSeconds >= 0)
                    {
                        int left = Math.Max(0, Session.Instance.config.waitForComponents - myWaitSeconds);
                        myDetailBuilder.AppendLine($"Waiting for components: {TimeSpan.FromSeconds(left)} left");
                        if (!string.IsNullOrEmpty(myWaitSummary))
                            myDetailBuilder.AppendLine($"   {myWaitSummary}");
                    }
                    else
                    {
                        if (myActiveBlock != null && myActiveBlock.IsValid())
                            myDetailBuilder.AppendLine($"Block: {myActiveBlock.myBlockToConstruct.myBlock.BlockDefinition.DisplayNameText}");
                        else
                            myDetailBuilder.AppendLine("Searching ...");

                        myDetailBuilder.AppendLine($"   ETC: {TimeSpan.FromSeconds(settings.BuildTimer)}");
                    }
                }
                else if (!settings.Activated && results == RepairErrors.None)
                    myDetailBuilder.AppendLine("Status: Ready To Activate");
                else
                    myDetailBuilder.AppendLine("Status: Idle");

                if (settings.AllowBuild && !BuildPathAvailable)
                    myDetailBuilder.AppendLine(settings.AllowRepairs
                        ? "Building needs the Multigrid Projector plugin. Repairing only."
                        : "Building needs the Multigrid Projector plugin.");

                bool failed = myFailedBuilds + myFailedRepairs > 0;
                string tag = Session.Instance.config.containerTag;
                if (results == RepairErrors.No_Containers)
                    myDetailBuilder.AppendLine(string.IsNullOrEmpty(tag)
                        ? "   Job Result: No containers on this grid"
                        : $"   Job Result: No containers tagged {tag}. Add {tag} to a container's name.");
                else if (results == RepairErrors.Completed && failed)
                    myDetailBuilder.AppendLine($"   Job Result: {FailedBlocksText()}");
                else if (results != RepairErrors.None && results != RepairErrors.Building_Needs_MGP)
                {
                    myDetailBuilder.AppendLine($"   Job Result:{results}");
                    if (results == RepairErrors.Missing_Components && !string.IsNullOrEmpty(myWaitSummary))
                        myDetailBuilder.AppendLine($"   {myWaitSummary}");
                    if (results == RepairErrors.Missing_Components && failed)
                        myDetailBuilder.AppendLine($"   {FailedBlocksText()}");
                }

                if (!string.IsNullOrEmpty(mySkippedDlcText))
                    myDetailBuilder.AppendLine($"   {mySkippedDlcText}");
            }

            if (!string.IsNullOrEmpty(text))
                myDetailBuilder.AppendLine(text);

            DetailInfo = myDetailBuilder.ToString();
        }

        // One short line per job instead of a stack trace per block.
        private void LogJobEnd()
        {
            string problem = myLastProblem == FailReasonType.None ? "" : $", last problem {myLastProblem}";
            MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' ended {results}: built {myBuiltCount}, repaired {myRepairedCount}, dropped {myFailedBuilds + myFailedRepairs}{problem}");
        }

        private string FailedBlocksText()
        {
            string built = myFailedBuilds == 1 ? "1 block" : $"{myFailedBuilds} blocks";
            string repaired = myFailedRepairs == 1 ? "1 block" : $"{myFailedRepairs} blocks";

            if (myFailedRepairs == 0)
                return $"Stopped: {built} could not be built";
            if (myFailedBuilds == 0)
                return $"Stopped: {repaired} could not be repaired";
            return $"Stopped: {built} could not be built, {repaired} could not be repaired";
        }

        private Settings LoadSettings()
        {
            try
            {
                Settings data = new Settings(Projector.EntityId);

                // The storage component is made here, never while the game saves: adding a component to the block during
                // its serialize makes the first save fail with "Collection was modified".
                if (isServer && Projector.Storage == null)
                    Projector.Storage = new MyModStorageComponent();

                string storage;
                if (Projector.Storage != null && Projector.Storage.TryGetValue(cpmID, out storage))
                {
                    byte[] byteData = Convert.FromBase64String(storage);
                    data = MyAPIGateway.Utilities.SerializeFromBinary<Settings>(byteData);

                    // Storage saved under another entity id means this block was respawned (hangar, paste) or copied
                    // (printed from a blueprint). A new id never keeps a running job. Boost time stays only if the
                    // original block is gone; while it still exists, this is a copy and must not duplicate it.
                    if (data._blockId.HasValue && data._blockId.Value != Projector.EntityId)
                    {
                        data._buildTimer = 0;
                        data._activated = false;
                        if (MyAPIGateway.Entities.EntityExists(data._blockId.Value))
                            data._tokenTimer = 0;
                    }

                    data._blockId = Projector.EntityId;
                    return data;
                }

                return data;
            }
            catch(Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M LoadSettings Exception: {ex}");
                Settings data = new Settings(Projector.EntityId);
                return data;
            }
        }

        // The game asks this when it saves the block, but only when this logic sits alone on the block: with a second game
        // logic (GVK_Settings puts one on every projector) the game wraps both and never asks. So the settings are also
        // written when they change (SaveNow) and every SaveIntervalSeconds while a timer runs (RunSecond). This call
        // only brings the timers up to the second when the game does ask.
        public override bool IsSerialized()
        {
            SaveSettingsSafe();
            return base.IsSerialized();
        }

        // Server: a setting or the boost changed. Written at once, so a save or a hangar store in the same tick has it. A change
        // is rare (a terminal press, a boost purchase) and the write is a few dozen bytes.
        public void SaveNow()
        {
            if (!isServer || settings == null)
                return;

            mySecondsToSave = SaveIntervalSeconds;
            SaveSettingsSafe();
        }

        private void SaveSettingsSafe()
        {
            try
            {
                if (isServer && settings != null && Projector != null)
                    SaveSettings();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M SaveSettings exception: {ex.Message}");
            }
        }

        // Never makes the storage component (that is LoadSettings' job): adding one while the game saves breaks the save.
        private void SaveSettings()
        {
            if (Projector.Storage == null)
                return;

            settings._blockId = Projector.EntityId;
            Projector.Storage[cpmID] = Convert.ToBase64String(MyAPIGateway.Utilities.SerializeToBinary(settings));
        }

        public override void OnRemovedFromScene()
        {
            //Unregister any handlers here
            if (Projector == null) return;
            ConstructionCallbackRegistration(false);
            if (isServer)
            {
                Projector.IsWorkingChanged -= CheckIsWorking;
            }
            else if (StartStateSync != null)
            {
                StartStateSync.ValueChanged -= OnStartStateChanged;
            }
        }

        private void ConstructionInit()
        {
            // Say so at Activate, before the start delay, instead of ending on Missing_Components.
            if (!MyAPIGateway.Session.CreativeMode && !myInventoryHelper.HasContainers(Projector.CubeGrid))
            {
                ConstructionReset();
                results = RepairErrors.No_Containers;
                return;
            }

            ConstructionReset(false);
            ConstructionCallbackRegistration(true);
            mySettingsAtConstructionTime = new Settings(settings);

            results = RepairErrors.None;
            myFailedBuilds = 0;
            myFailedRepairs = 0;
            myBuiltCount = 0;
            myRepairedCount = 0;
            myLastProblem = FailReasonType.None;
            myWaitSummary = null;

            if (MGPAdapter.Available)
                myBlockSource = new BlockSourceMGP(this);
            else
                myBlockSource = new BlockSourceNormal(this);

            myBlockSource.CollectBlocks();
            mySkippedDlcText = myBlockSource.SkippedDlcText;

            myHasRunConstructionInit = true;


            // This is to prevent people from using a timer block to rapidly turn on and off the MnM to build blocks faster.
            myTimeLeft = Logic.ourConstructionDelaySeconds;
            SyncBuildTimer();
        }

        // The saved timer is whole seconds; the job runs on myTimeLeft. Neither leaves the server.
        private void SyncBuildTimer()
        {
            settings.BuildTimer = myTimeLeft > 0 ? (int)Math.Ceiling(myTimeLeft) : 0;
        }

        private void ConstructionCallbackRegistration( bool attach )
        {
            // Unsubscribe from the grid we subscribed to: after a split the projector may sit on another grid.
            if (mySubscribedGrid != null)
            {
                mySubscribedGrid.OnGridSplit -= OnGridChanged;
                mySubscribedGrid.OnGridMerge -= OnGridChanged;
                mySubscribedGrid = null;
            }

            if (attach)
            {
                mySubscribedGrid = Projector.CubeGrid;
                mySubscribedGrid.OnGridSplit += OnGridChanged;
                mySubscribedGrid.OnGridMerge += OnGridChanged;
            }

            /* I don't see a reason for these at this time, maybe OnClose?
             * grid.OnHierarchyUpdated -= OnGridChanged;
             * grid.OnFatBlockAdded -= FatBlockAdded;
             * grid.OnFatBlockRemoved -= FatBlockRemoved;
             * grid.OnClose -= OnGridClose;
            */
        }

    }
}
