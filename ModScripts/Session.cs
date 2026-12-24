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
    public partial class Session : MySessionComponentBase
    {
        public static Session Instance;
        private readonly string BlockSubtype = "MnM";
        public Config config;
        public string token;
        public MyDefinitionId tokenId;
        public string tokenName = "";
        public bool boostAvailable;
        // The M&M whose terminal this player has open, or null.
        public IMyTerminalBlock current;
        private int viewPingTicks;
        private const int ViewPingFrames = 60;

        // Server: only M&Ms with a running job are here; an idle one costs nothing. Each runs its second on its own tick of the
        // 60, and all of them share one work budget per tick (Work_Per_Tick).
        private List<Logic> working = new List<Logic>();
        private int secondTick;
        private int nextLoopTick;
        private int nextWorker;
        // The work spent in the last tick.
        public int TickWork;
        // Game-update warning: written once per server session (Job.NoteRefusedBuild).
        public bool UpdateWarningLogged;
        private int speedTableTries;
        private int speedTableNextFrame;
        private const int SpeedTableMaxTries = 6;
        private const int SpeedTableRetryFrames = 600;

        // Idle M&Ms whose start state is worked out on the next tick. Ownership events may come off the game thread.
        private List<Logic> pendingChecks = new List<Logic>();
        private List<Logic> checkScratch = new List<Logic>();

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

        // Listens on clients too, where it stays silent: Ship Core sends its server API only on the server.
        public override void LoadData()
        {
            ShipCore.Listen();
        }

        public override void BeforeStart()
        {
            Instance = this;
            MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(6200, Comms.MessageHandler);
            CreateActions();
            HookAdminChat();

            if (MyAPIGateway.Session.IsServer)
            {
                config = Config.LoadConfig();
                MyAPIGateway.Session.Factions.FactionStateChanged += OnFactionStateChanged;
                StartCombatWatch();
            }
            else
                Comms.RequestConfig();
        }

        // Joining or leaving a faction can change who leads a grid.
        private void OnFactionStateChanged(MyFactionStateChange change, long fromFactionId, long toFactionId, long playerId, long senderId)
        {
            Logic.OurFactionChanges++;
        }

        public override void UpdateBeforeSimulation()
        {
            try
            {
                if (MyAPIGateway.Session.IsServer)
                {
                    // Any real line, slow or not, gets the typo check; retried for a minute while Ship Core can't answer yet.
                    if (speedTableTries < SpeedTableMaxTries && !ShipCore.TableChecked &&
                        MyAPIGateway.Session.GameplayFrameCounter >= speedTableNextFrame)
                    {
                        speedTableTries++;
                        speedTableNextFrame = MyAPIGateway.Session.GameplayFrameCounter + SpeedTableRetryFrames;
                        if (config.TableCores.Count == 0 || !ShipCore.Available)
                            speedTableTries = SpeedTableMaxTries;
                        else
                            ShipCore.TableChecked = config.CheckRepairSpeedCores();
                    }
                    RunStartChecks();
                    RunWorking();
                    PruneDamaged();
                }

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

        // A job started: the M&M joins the loop. It leaves on the first tick after its job ends.
        public void AddWorking(Logic logic)
        {
            if (logic.InLoop)
                return;
            logic.InLoop = true;
            logic.LoopTick = nextLoopTick;
            nextLoopTick = (nextLoopTick + 1) % 60;
            working.Add(logic);
        }

        public void QueueStartCheck(Logic logic)
        {
            lock (pendingChecks)
            {
                if (!pendingChecks.Contains(logic))
                    pendingChecks.Add(logic);
            }
        }

        private void RunStartChecks()
        {
            lock (pendingChecks)
            {
                if (pendingChecks.Count == 0)
                    return;
                checkScratch.AddRange(pendingChecks);
                pendingChecks.Clear();
            }

            foreach (var logic in checkScratch)
                logic.RefreshIdle();
            checkScratch.Clear();
        }

        private void RunWorking()
        {
            int tick = secondTick;
            secondTick = (secondTick + 1) % 60;
            TickWork = 0;

            for (int i = working.Count - 1; i >= 0; i--)
            {
                Logic logic = working[i];
                if (!logic.IsJobRunning || logic.Projector.MarkedForClose || logic.Projector.Closed)
                {
                    logic.InLoop = false;
                    working.RemoveAtFast(i);
                }
            }

            int count = working.Count;
            if (count == 0)
                return;

            for (int i = 0; i < count; i++)
            {
                if (working[i].LoopTick == tick)
                    working[i].RunSecond();
            }

            for (int i = 0; i < count; i++)
                working[i].RunCollect();

            // One budget for all of them; the first M&M it did not reach goes first next tick.
            int budget = config.workPerTick;
            int start = nextWorker < count ? nextWorker : 0;
            for (int n = 0; n < count; n++)
            {
                int i = (start + n) % count;
                if (budget <= 0)
                {
                    nextWorker = i;
                    break;
                }
                int spent = working[i].RunSteps(budget);
                budget -= spent;
                TickWork += spent;
            }
        }

        // While this player has an M&M's terminal open, the server sends them its info text and works out its start state.
        private void PingViewedBlock()
        {
            if (current == null)
                return;

            if (current.Closed || MyAPIGateway.Gui.GetCurrentScreen != MyTerminalPageEnum.ControlPanel)
            {
                current = null;
                return;
            }

            PingBlock(current);
        }

        private void PingBlock(IMyTerminalBlock block)
        {
            if (MyAPIGateway.Session.IsServer)
                GetLogic(block)?.RefreshIdle();
            else
                Comms.SendControlPanelUpdate(block.EntityId);
        }

        private static Logic GetLogic(IMyTerminalBlock block)
        {
            return block?.GameLogic?.GetAs<Logic>();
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

        private bool IsProjector(IMyTerminalBlock block)
        {
            return block is IMyProjector && block.BlockDefinition.SubtypeName.Contains(BlockSubtype);
        }

        protected override void UnloadData()
        {
            Instance = null;
            ShipCore.Stop();
            RemoveActions();
            UnhookAdminChat();
            MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(6200, Comms.MessageHandler);
            if (MyAPIGateway.Session?.Factions != null)
                MyAPIGateway.Session.Factions.FactionStateChanged -= OnFactionStateChanged;
            if (controlsInit)
                MyAPIGateway.TerminalControls.CustomControlGetter -= CreateControls;
        }
    }
}
