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
        NeedsMGP,
        AnotherActive,
        UnderAttack,
        Cooldown
    }

    [MyEntityComponentDescriptor(typeof(MyObjectBuilder_Projector), false, "MnMLarge", "MnMSmall")]
    public partial class Logic : MyGameLogicComponent
    {
        // Set by the server only when it changes; reaches players who join or stream the grid in later too. The game makes
        // it only when this is the block's one game logic, so it can be null.
        public MySync<int, SyncDirection.FromServer> StartStateSync;
        public const int MaxBoostItems = 100000;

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
        internal RepairErrors results = RepairErrors.None;

        // Construction
        public static int ourConstructionDelaySeconds = 10;
        public bool IsBoosted => myJob.IsBoosted;
        public float WelderSpeed { get; private set; }
        
        internal bool myCanConstruct;
        public float myBuiltRatio;
        public List<IMySlimBlock> myBuiltRatioScratchpad = new List<IMySlimBlock>();

        public InventoryHelper myInventoryHelper = new InventoryHelper();

        // Ownership is worked out again only after OnBlockOwnershipChanged, a faction change (MnMSession) or Activate.
        public static int OurFactionChanges;
        private IMyCubeGrid myOwnershipGrid;
        private bool myOwnershipDirty = true;
        private int myFactionChangesSeen;
        private RepairErrors myOwnershipResult;

        // The job (Job.cs); its block list is reached here too (MnMSession's Check Missing Comps).
        private readonly Job myJob;
        public IBlockSource myBlockSource { get { return myJob.myBlockSource; } set { myJob.myBlockSource = value; } }

        public Logic()
        {
            myJob = new Job(this);
        }

        // MGP - Multi-Grid Projector
        static private MGPAdapter myMGPAdapter;
        static public MGPAdapter MGPAdapter => myMGPAdapter ?? (myMGPAdapter = new MGPAdapter() );

        // Whether Build_Mode gives a builder (BuildPath.cs): in Auto, MGP, or the vanilla projector in creative only, since the
        // ~2026-11-20 game hotfix. Repairs need neither. A client can't see the server's MGP, so on a client this follows
        // Allow Building.
        static public bool BuildPathAvailable => BuildPath.Available;
        public bool BuildEnabled => settings.AllowBuild && (BuildPathAvailable || !isServer);



        // Server: set by the session while this M&M is in its loop (MnMSession.AddWorking).
        public bool InLoop;
        public int LoopTick;
        // Server: a job runs (Activated). Only then does the M&M have a 100-tick update and a place in the loop.
        public bool IsJobRunning { get; private set; }

        // Server: this grid's share of normal speed for damaged blocks (Repair_Speeds, by Ship Core class). Not saved.
        public float RepairSpeed { get; private set; } = 1f;
        private int mySpeedCheckedFrame = -SpeedCheckFrames;
        private const int SpeedCheckFrames = 300;

        // Damaged blocks a second: Zero_Construction_Time_Blocks_Per_Pass times RepairSpeed, at least 1.
        public int DamagedPerSecond
        {
            get
            {
                int perPass = MnMSession.Instance.config.zeroTimeBlocksPerPass;
                return RepairSpeed >= 1f ? perPass : Math.Max(1, (int)(perPass * RepairSpeed + 0.5f));
            }
        }

        // Asks Ship Core at most every 5 s. No answer keeps the last speed; no Ship Core or no slow class means normal.
        private void RefreshRepairSpeed()
        {
            Config config = MnMSession.Instance.config;
            if (!config.RepairSpeedsActive || !ShipCore.Available)
            {
                RepairSpeed = 1f;
                return;
            }

            int frame = MyAPIGateway.Session.GameplayFrameCounter;
            if (frame - mySpeedCheckedFrame < SpeedCheckFrames)
                return;
            mySpeedCheckedFrame = frame;

            string core = ShipCore.GridCore(Projector.CubeGrid.EntityId);
            if (core != null)
                RepairSpeed = config.RepairSpeedFor(core);
        }

        public override void Init(MyObjectBuilder_EntityBase objectBuilder)
        {
            base.Init(objectBuilder);

            NeedsUpdate |= MyEntityUpdateEnum.BEFORE_NEXT_FRAME;
        }

        public override void UpdateOnceBeforeFrame()
        {
            isServer = MyAPIGateway.Session.IsServer;
            isDedicated = MyAPIGateway.Utilities.IsDedicated;
            Projector = Entity as IMyProjector;
            gameThreadId = Environment.CurrentManagedThreadId;
            myInventoryHelper.Owner = Projector;
            myLastUpdate100Frame = MyAPIGateway.Session.GameplayFrameCounter;
            MnMSession.Instance.InitActions();

            if (Projector.CubeGrid?.Physics == null)
                return;

            Projector.AppendingCustomInfo += CustomInfo;
            MnMSession.Instance.InitControls();
            WelderSpeed = MyAPIGateway.Session.WelderSpeedMultiplier;

            if (isServer)
            {
                Projector.IsWorkingChanged += CheckIsWorking;
                settings = LoadSettings();
                UpdateJobRunning();
                MnMSession.Instance.QueueStartCheck(this);
            }
            else
            {
                // Opening the terminal asks again (MnMSession.CreateControls), so a client needs no update of its own.
                Comms.RequestSettings(Projector.EntityId);
                if (StartStateSync != null)
                    StartStateSync.ValueChanged += OnStartStateChanged;
            }
        }

        // Server: joins or leaves the session's loop and the 100-tick check as a job starts or ends.
        internal void UpdateJobRunning()
        {
            bool running = settings != null && settings.Activated;
            if (running == IsJobRunning)
                return;

            IsJobRunning = running;
            if (running)
            {
                myLastUpdate100Frame = MyAPIGateway.Session.GameplayFrameCounter;
                mySpeedCheckedFrame = myLastUpdate100Frame - SpeedCheckFrames;
                NeedsUpdate |= MyEntityUpdateEnum.EACH_100TH_FRAME;
                MnMSession.Instance.AddWorking(this);
            }
            else
            {
                NeedsUpdate &= ~MyEntityUpdateEnum.EACH_100TH_FRAME;
                MnMSession.Instance.StartCooldown(this);
            }
        }

        // Server: a setting changed (Comms.SyncSettings). Saved at once; an idle M&M's start state and panel follow next tick,
        // after whatever made the change has finished.
        public void OnSettingsChanged()
        {
            SaveNow();
            UpdateJobRunning();
            if (!IsJobRunning)
                MnMSession.Instance.QueueStartCheck(this);
        }

        // Server: an idle M&M works out whether it may start only when someone looks or something changed, never on a timer.
        public void RefreshIdle()
        {
            if (settings == null || Projector == null || Projector.Closed || IsJobRunning)
                return;

            if (Projector.IsWorking && !settings.Activated)
            {
                myCanConstruct = CanConstruct();

                // A start-up check that failed earlier (moving, ownership) clears once it passes, so the panel
                // shows "Ready To Start" again. Job results (Completed, Missing_Components) stay on screen.
                if (myCanConstruct && IsStartCheckError(results))
                    results = RepairErrors.None;
            }

            RefreshRepairSpeed();
            UpdateStartState();
            SetDetailInfo();
        }

        private void OnStartStateChanged(MySync<int, SyncDirection.FromServer> sync)
        {
            MnMSession.RefreshControls(Projector);
        }

        // Whether this machine's Activate button is enabled. The server checks again when the press arrives.
        public bool CanActivateHere()
        {
            if (StartStateSync != null)
                return StartStateSync.Value == (int)StartState.Ready;
            return !isServer || (myCanConstruct && myRule == StartState.Ready);
        }

        // Server, once a second while a job runs, from the session's loop (each M&M on its own tick of the second).
        public void RunSecond()
        {
            try
            {
                // The boost and build timers count down on their own; keep the saved copy within SaveIntervalSeconds of them.
                if ((settings.TokenTimer > 0 || settings.BuildTimer > 0) && --mySecondsToSave <= 0)
                {
                    mySecondsToSave = SaveIntervalSeconds;
                    SaveSettingsSafe();
                }

                myJob.RollWork();
                if (myJob.IsAdminPaused)
                {
                    SetDetailInfo();
                    return;
                }

                bool frozen = IsFrozen;
                if (!Projector.IsWorking || frozen)
                {
                    myJob.PausedSecond(!frozen);
                    SetDetailInfo();
                    return;
                }

                int lockout = MnMSession.Instance.LockoutSecondsLeft(Projector.CubeGrid);
                if (lockout > 0)
                {
                    myJob.LockOut(lockout);
                    SetDetailInfo();
                    return;
                }

                myJob.ClearLockout();
                myJob.Resume();
                RefreshRepairSpeed();
                myJob.RunJobSecond();
                SetDetailInfo();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M RunSecond exception: {ex}");
            }
        }

        // Server, each tick while a job runs: a slice of the block collect, outside the work budget.
        public void RunCollect()
        {
            try
            {
                if (IsJobRunning && Projector.IsWorking && !IsFrozen)
                    myJob.RunCollect();
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M RunCollect exception: {ex}");
            }
        }

        // Server, each tick while a job runs: this M&M's share of the session's work budget. Returns what it spent.
        public int RunSteps(int budget)
        {
            try
            {
                if (!IsJobRunning || !Projector.IsWorking || IsFrozen)
                    return 0;
                return myJob.RunSteps(budget);
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M RunSteps exception: {ex}");
                return budget;
            }
        }

        // Torch Concealment marks concealed grids with entity flag 4 (ConcealGroup.Conceal); other freezes stall the 100-tick.
        private const EntityFlags ConcealedFlag = (EntityFlags)4;
        private const int FrozenAfterFrames = 300;
        private int myLastUpdate100Frame;
        private bool IsFrozen => (Projector.CubeGrid.Flags & ConcealedFlag) != 0 ||
            MyAPIGateway.Session.GameplayFrameCounter - myLastUpdate100Frame > FrozenAfterFrames;

        // Server, only while a job runs: speed has no event, and a missing tick shows a freeze.
        public override void UpdateBeforeSimulation100()
        {
            myLastUpdate100Frame = MyAPIGateway.Session.GameplayFrameCounter;
            try
            {
                if (!IsJobRunning || !Projector.IsWorking)
                    return;

                RepairErrors problem = RunningJobProblem();
                if (problem != RepairErrors.None)
                    myJob.Stop(problem);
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
        internal void UpdateStartState()
        {
            if (settings == null)
                return;

            RefreshRule();
            if (StartStateSync == null)
                return;

            StartState state;
            if (!Projector.IsWorking)
                state = StartState.Off;
            else if (settings.Activated)
                state = StartState.Running;
            else if (myCanConstruct)
                state = myRule;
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

            if (change._allowRepairs.HasValue)
                settings.AllowRepairs = change._allowRepairs.Value;
            if (change._allowBuild.HasValue)
                settings.AllowBuild = change._allowBuild.Value;
            if (change._tokensToAdd.HasValue)
                settings.TokensToAdd = Math.Max(0, Math.Min(change._tokensToAdd.Value, MaxBoostItems));
            if (change._selectedAssembler.HasValue)
                settings.SelectedAssembler = change._selectedAssembler.Value;
            if (change._activated.HasValue)
            {
                if (change._activated.Value)
                    RequestActivate(steamId);
                else
                    RequestStop();
            }

            UpdateStartState();
        }

        // Server: Stop pressed (an Activate-off request). Ends the running or waiting job and leaves the M&M ready. It counts
        // like any job end for Job_Cooldown_Seconds (UpdateJobRunning), and does nothing when no job runs.
        public void RequestStop()
        {
            if (settings == null || !settings.Activated)
                return;

            myJob.ConstructionReset();
            results = RepairErrors.None;
            myJob.myStoppedBy = RepairErrors.None;
            if (Projector.IsWorking)
                myCanConstruct = CanConstruct();
            UpdateStartState();
            SetDetailInfo();
        }

        // Server: Activate pressed. Checked here whatever the player's button showed.
        public void RequestActivate(ulong steamId)
        {
            if (settings == null || settings.Activated || !Projector.IsWorking)
                return;

            myOwnershipDirty = true;
            myCanConstruct = CanConstruct();
            if (!myCanConstruct)
            {
                string reason = results == RepairErrors.None ? "the projection is not ready" : results.ToString().Replace('_', ' ');
                Comms.NotifyPlayer(steamId, $"M&M can't start: {reason}", false);
                UpdateStartState();
                SetDetailInfo();
                return;
            }

            RefreshRule();
            if (myRule != StartState.Ready)
            {
                Comms.NotifyPlayer(steamId, $"M&M can't start: {RuleText()}", false);
                UpdateStartState();
                SetDetailInfo();
                return;
            }

            settings.Activated = true;
            UpdateStartState();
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

            var session = MnMSession.Instance;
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
            SaveNow();
            Comms.NotifyPlayer(steamId, $"Added {TimeSpan.FromSeconds(seconds)} of boost", true);
            if (Projector.IsWorking)
                SetDetailInfo();
        }


        public bool CanConstruct()
        {
            if (!IsStatic())
                return false;

            RepairErrors ownership = CheckOwnership();
            if (ownership != RepairErrors.None)
            {
                results = ownership;
                return false;
            }

            if (settings.AllowBuild && !settings.AllowRepairs && !BuildEnabled)
            {
                results = RepairErrors.Building_Needs_MGP;
                return false;
            }

            if (MnMSession.Instance.config.built <= 0)
                return true;

            // A client can't tell whether the server has MGP, so with repairs on it lets Activate through;
            // the server runs the real check.
            if (settings.AllowRepairs && (!BuildEnabled || !isServer))
                return true;

            if (!Projector.IsProjecting)
                return false;

            float projectionRatio = (float)(Projector.TotalBlocks - Projector.RemainingBlocks) / Projector.TotalBlocks;
            if (projectionRatio < MnMSession.Instance.config.built)
            {
                results = RepairErrors.Not_Enough_Completed_Blocks;
                return false;
            }

            IMyCubeGrid grid = Projector.ProjectedGrid;
            if (grid == null)
                return false;


            if (MnMSession.Instance.config.built == 0.0f)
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
                if (myBuiltRatio >= MnMSession.Instance.config.built)
                    return true;

                results = RepairErrors.Not_Enough_Completed_Blocks;
                return false;
            }
        }

        // Speed has no change event, so the 100-tick check looks.
        private RepairErrors RunningJobProblem()
        {
            MyPhysicsComponentBase physics = Projector.CubeGrid?.Physics;
            if (physics != null && physics.LinearVelocity.LengthSquared() > 4f)
                return RepairErrors.Speed_Must_Be_Under_2_m_s;
            return CheckOwnership();
        }

        private RepairErrors CheckOwnership()
        {
            IMyCubeGrid grid = Projector.CubeGrid;
            if (grid != myOwnershipGrid)
            {
                // A split can move the projector to another grid.
                if (myOwnershipGrid != null)
                    myOwnershipGrid.OnBlockOwnershipChanged -= OnOwnershipChanged;
                myOwnershipGrid = grid;
                if (grid != null)
                    grid.OnBlockOwnershipChanged += OnOwnershipChanged;
                myOwnershipDirty = true;
            }

            if (myOwnershipDirty || myFactionChangesSeen != OurFactionChanges)
            {
                myOwnershipDirty = false;
                myFactionChangesSeen = OurFactionChanges;
                myOwnershipResult = WorkOutOwnership(grid);
            }
            return myOwnershipResult;
        }

        // May be raised off the game thread: only mark it and queue the check.
        private void OnOwnershipChanged(IMyCubeGrid grid)
        {
            myOwnershipDirty = true;
            if (!IsJobRunning)
                MnMSession.Instance?.QueueStartCheck(this);
        }

        private RepairErrors WorkOutOwnership(IMyCubeGrid grid)
        {
            long projectorOwner = Projector.OwnerId;
            List<long> owners = grid?.BigOwners;
            long gridOwner = owners != null && owners.Count > 0 ? owners[0] : 0;
            if (projectorOwner == 0 || gridOwner == 0)
                return RepairErrors.Projector_Needs_Owner;

            if (gridOwner == projectorOwner)
                return RepairErrors.None;

            IMyFaction gridFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(gridOwner);
            IMyFaction projectorFaction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(projectorOwner);
            if (gridFaction != null && gridFaction == projectorFaction)
                return RepairErrors.None;

            return RepairErrors.Not_Majority_Owner_Of_Grid;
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

        private void CheckIsWorking(IMyCubeBlock block)
        {
            if (settings == null)
                return;

            if (!IsJobRunning)
            {
                MnMSession.Instance?.QueueStartCheck(this);
                return;
            }

            // Shows Paused at once; RunSecond counts the pause.
            if (!Projector.IsWorking)
                myJob.PausedSecond(false);

            SetDetailInfo();
            UpdateStartState();
        }

        private Settings LoadSettings()
        {
            try
            {
                Settings data = NewSettings(Projector.EntityId);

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

                    // Enable M&M is gone. A block saved with it off was stopped, so it does not resume; one saved with it
                    // on (or never touched, or saved since) keeps its Activated. Allow Repairs saved as never set was off.
                    if (data._enabled == false)
                    {
                        data._buildTimer = 0;
                        data._activated = false;
                    }
                    data._enabled = null;
                    data._boostEnabled = null;
                    if (!data._allowRepairs.HasValue)
                        data._allowRepairs = false;

                    data._blockId = Projector.EntityId;
                    return data;
                }

                return data;
            }
            catch(Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M LoadSettings Exception: {ex}");
                return NewSettings(Projector.EntityId);
            }
        }

        // A new block starts with Allow Repairs on, set outright so a later load reads it as saved.
        private static Settings NewSettings(long blockId)
        {
            return new Settings(blockId) { _allowRepairs = true };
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
            myJob.ConstructionCallbackRegistration(false);
            if (isServer)
            {
                Projector.IsWorkingChanged -= CheckIsWorking;
                if (myOwnershipGrid != null)
                {
                    myOwnershipGrid.OnBlockOwnershipChanged -= OnOwnershipChanged;
                    myOwnershipGrid = null;
                    myOwnershipDirty = true;
                }
            }
            else if (StartStateSync != null)
            {
                StartStateSync.ValueChanged -= OnStartStateChanged;
            }
        }

    }
}
