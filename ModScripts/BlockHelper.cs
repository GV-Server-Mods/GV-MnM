using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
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

namespace AutoRepair
{

    public enum ConstructType
    {
        Build,
        Repair,
    }
    public enum FailReasonType
    {
        None,
        MissingComponents,
        Blocked,
        ConvertBuildToRepair,
        ConvertRepairToBuild,
        OverLimit,
    }

    // What one search step found: a block to work on, nothing to do now, nothing left, or the budget ran out part way.
    public enum SearchResult
    {
        Found,
        Waiting,
        Completed,
        Busy,
    }

    public class ActiveBlock
    {
        public BlockToConstruct myBlockToConstruct = null;
        public Dictionary<MyDefinitionId, int> myMissingComponents = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        public List<IMyInventory> myInventories = new List<IMyInventory>();
        public float myBuildTime;
        public void Initialize(BlockToConstruct aBlockToConstruct, float aBuildTime)
        {
            myBlockToConstruct = aBlockToConstruct;
            myBuildTime = aBuildTime;
        }

        // One ActiveBlock is reused for every search.
        public void Reset()
        {
            myBlockToConstruct = null;
            myBuildTime = 0;
            myMissingComponents.Clear();
            myInventories.Clear();
        }
        public void UpdateMissingComponents()
        {
            BlockSource.GetMissingComponents(myBlockToConstruct.myBlock, myBlockToConstruct.myConstructType, myMissingComponents);
        }

        public bool IsValid()
        {
            return myBlockToConstruct != null && myBlockToConstruct.myBlock != null;
        }

    }

    public class BlockToConstruct
    {
        public IMySlimBlock myBlock;
        public ConstructType myConstructType;
        public FailReasonType myLastFailReason = FailReasonType.None;
        public MultigridProjector.Api.BlockLocation? myMGPBlockLocation;
        public int myRequeueCount;
        public bool myTouchesBuilt;
        public int mySortGroup;
        public float mySortRatio;
        public int mySortIndex;
        // Place in the queue; a block put back after a failure takes a new, last one.
        public int myRank;
        // Seconds this block adds to the queue's time left; negative until the queue first counts it.
        public float myEstimate = -1f;

        public bool IsFatBlock
        {
            get { return myBlock.FatBlock != null; }
        }

        public BlockToConstruct(IMySlimBlock aBlock, ConstructType aConstructType, MultigridProjector.Api.BlockLocation? aBlockLocation)
        {
            myBlock = aBlock;
            myConstructType = aConstructType;
            myMGPBlockLocation = aBlockLocation;
        }
        public BlockToConstruct(BlockToConstruct aBlockToConstruct)
        {
            myBlock = aBlockToConstruct.myBlock;
            myConstructType = aBlockToConstruct.myConstructType;
            myMGPBlockLocation = aBlockToConstruct.myMGPBlockLocation;
        }

        public void GetMissingComponents(Dictionary<MyDefinitionId, int> someMissingComponents)
        {
            BlockSource.GetMissingComponents(myBlock, myConstructType, someMissingComponents);
        }
    }

    public interface IBlockSource
    {
        int TotalBlocks { get; }
        int RemainingBlocks { get; }

        bool IsBuilding { get; }
        bool IsRepairing { get; }

        // Starts a collect; Job.RunCollect runs it a slice per tick (CollectStep) until IsCollecting is false.
        void StartCollect();
        bool CollectStep();
        bool IsCollecting { get; }
        void CollectBlocks();
        // Looks at queued blocks until one can be done now, at a cost of 1 from aBudget each; a pass the budget cuts short
        // goes on at the next call (IsSearching).
        SearchResult GetActiveBlock(InventoryHelper anInventoryHelper, ActiveBlock anActiveBlock, ref int aBudget);
        bool IsSearching { get; }
        // The next search starts at the front again, so blocks passed over for parts get another look.
        void RetryPassedOver();
        // What the last pass that found nothing counted: each component the blocks need, and how many blocks need it.
        void GetSearchNeeds(Dictionary<MyDefinitionId, int> someNeeds);
        int SearchBlocksNeeding(MyDefinitionId aComponent);
        bool SweepDents(ref int aBudget);

        // Seconds the queued blocks still take; the job adds the block it is on.
        float QueueSeconds { get; }
        void GetMissingComponentsAll(Dictionary<MyDefinitionId, int> someMissingComponents);
        bool Requeue(BlockToConstruct aBlock, bool countsAsTry);
        // A build the game refused for a limit stays out of every later collect of this blueprint.
        void SetAsideOverLimit(BlockToConstruct aBlock);
        void ForgetOverLimit();
        string SkippedDlcText { get; }

    }

    // The job's block list and its one search loop. How the projection is read is the reader's business (BuildPath.cs).
    public class BlockSource : IBlockSource
    {
        public Logic Logic { get; private set; }
        public IMyProjector Projector { get { return Logic.Projector; } }
        public IProjectionReader Reader { get; private set; }

        public BlockSource(Logic aLogic, IProjectionReader aReader)
        {
            Logic = aLogic;
            Reader = aReader;
        }

        public int TotalBlocks { get; protected set; }
        public int RemainingBlocks { get { return myFoundBlocks.Count; } }

        public bool IsBuilding { get { return Logic.BuildEnabled; } }
        public bool IsRepairing { get { return Logic.settings.AllowRepairs; } }

        protected float WelderSpeed { get { return Logic.WelderSpeed; } }
        protected bool IsBoosted { get { return Logic.IsBoosted; } }

        // In rank order. A block the search cannot do stays where it is; entries before myCursor were passed over.
        protected List<BlockToConstruct> myFoundBlocks = new List<BlockToConstruct>();
        private int myCursor;
        private int myRankCounter;
        private float myQueueSeconds;
        public float QueueSeconds { get { return myQueueSeconds > 0f ? myQueueSeconds : 0f; } }

        // The queue's time left follows its blocks in and out, so the panel's ETA needs no pass over the queue.
        private void QueueAdd(BlockToConstruct aBlock)
        {
            SetEstimate(aBlock);
            aBlock.myRank = ++myRankCounter;
            myFoundBlocks.Add(aBlock);
            myQueueSeconds += aBlock.myEstimate;
        }

        private void SetEstimate(BlockToConstruct aBlock)
        {
            if (aBlock.myEstimate >= 0f)
                return;

            float time = GetBlockBuildTime(aBlock.myBlock, aBlock.myConstructType);
            int perSecond = aBlock.myConstructType == ConstructType.Repair ? Logic.DamagedPerSecond : MnMSession.Instance.config.zeroTimeBlocksPerPass;
            aBlock.myEstimate = time > 0f ? time : 1f / perSecond;
        }

        // Back at its own rank, ahead of what was queued after it.
        private void QueueInsert(BlockToConstruct aBlock)
        {
            SetEstimate(aBlock);
            int low = 0;
            int high = myFoundBlocks.Count;
            while (low < high)
            {
                int middle = (low + high) / 2;
                if (myFoundBlocks[middle].myRank < aBlock.myRank)
                    low = middle + 1;
                else
                    high = middle;
            }
            myFoundBlocks.Insert(low, aBlock);
            myQueueSeconds += aBlock.myEstimate;
            if (low < myCursor)
                myCursor++;
        }

        private void QueueRemoveAt(int anIndex)
        {
            myQueueSeconds -= myFoundBlocks[anIndex].myEstimate;
            myFoundBlocks.RemoveAt(anIndex);
            if (anIndex < myCursor)
                myCursor--;
            if (myFoundBlocks.Count == 0)
                myQueueSeconds = 0f;
        }

        protected List<IMyCubeGrid> myCubeGridsScratchpad = new List<IMyCubeGrid>();

        // Puts back a block that failed when its timer ended. A failure that counts (a blocked cell, a refused build) gets one
        // more try at the back; a second one drops it (returns false), so a block that can never be done doesn't keep the job
        // running. A block that only lost its components keeps its place.
        public bool Requeue(BlockToConstruct aBlock, bool countsAsTry)
        {
            if (aBlock == null)
                return false;

            if (!countsAsTry)
            {
                QueueInsert(aBlock);
                return true;
            }

            if (aBlock.myRequeueCount >= 1)
                return false;
            aBlock.myRequeueCount++;
            QueueAdd(aBlock);
            return true;
        }

        private HashSet<CellKey> myOverLimit = new HashSet<CellKey>();

        private static CellKey KeyOf(BlockToConstruct aBlock)
        {
            return new CellKey(GridOf(aBlock), aBlock.myBlock.Min);
        }

        public void SetAsideOverLimit(BlockToConstruct aBlock)
        {
            myOverLimit.Add(KeyOf(aBlock));
        }

        public void ForgetOverLimit()
        {
            myOverLimit.Clear();
        }

        // Blocks that need a DLC the projector's owner lacks are set aside before the job starts: the game would refuse them
        // without a word after their timer. Listed on the panel.
        public string SkippedDlcText { get; private set; }
        private List<string> mySkippedDlcNames = new List<string>();
        private int mySkippedDlc;
        private ulong myDlcOwner;

        private bool IsMissingDlc(BlockToConstruct aBlock)
        {
            if (myDlcOwner == 0 || MyAPIGateway.DLC.HasDefinitionDLC(aBlock.myBlock.BlockDefinition, myDlcOwner))
                return false;

            mySkippedDlc++;
            string name = aBlock.myBlock.BlockDefinition.DisplayNameText;
            if (mySkippedDlcNames.Count < 3 && !mySkippedDlcNames.Contains(name))
                mySkippedDlcNames.Add(name);
            return true;
        }

        private List<BlockToConstruct> myRepairList = new List<BlockToConstruct>();
        private List<BlockToConstruct> myBuildList = new List<BlockToConstruct>();
        private List<int> myWalkOrder = new List<int>();
        private List<bool> mySeen = new List<bool>();
        private Dictionary<CellKey, int> myCellOwner = new Dictionary<CellKey, int>();
        private Dictionary<int, OriginSum> myOrigins = new Dictionary<int, OriginSum>();
        private List<FrontierEntry> myFrontier = new List<FrontierEntry>();
        private static readonly Vector3I[] ourNeighbors = { Vector3I.Right, Vector3I.Left, Vector3I.Up, Vector3I.Down, Vector3I.Forward, Vector3I.Backward };

        // Block centers doubled (Min + Max), so every sum and distance is a whole number and equal distances tie exactly.
        private struct OriginSum
        {
            public long X, Y, Z;
            public int Count;
        }

        private struct FrontierEntry
        {
            public long Distance;
            public int Index;
        }

        private struct CellKey : IEquatable<CellKey>
        {
            public int Grid;
            public Vector3I Cell;
            public CellKey(int aGrid, Vector3I aCell) { Grid = aGrid; Cell = aCell; }
            public bool Equals(CellKey other) { return Grid == other.Grid && Cell == other.Cell; }
            public override bool Equals(object other) { return other is CellKey && Equals((CellKey)other); }
            public override int GetHashCode() { return Cell.GetHashCode() * 31 + Grid; }
        }

        // The queue's groups, in order: cores and beacons, respawn blocks, blocks that steer the ship, power with thrusters
        // and weapons, every other functional block, armor.
        private const int GroupCore = 0;
        private const int GroupArmor = 5;
        private static readonly MyObjectBuilderType ourSurvivalKit = typeof(MyObjectBuilder_SurvivalKit);
        private static readonly MyObjectBuilderType ourMedicalRoom = typeof(MyObjectBuilder_MedicalRoom);
        private static readonly MyObjectBuilderType ourCryoChamber = typeof(MyObjectBuilder_CryoChamber);

        // Core subtypes already standing on the construct.
        private List<string> myStandingCores = new List<string>();

        // Cores lead because a Ship Core grid without one deletes new blocks over its limits and switches its projectors
        // off. It does the same to a second core type, so that one keeps its ordinary place.
        private bool IsLeadingCore(IMySlimBlock aBlock)
        {
            if (!ShipCore.IsCore(aBlock))
                return aBlock.FatBlock is IMyBeacon;

            foreach (var standing in myStandingCores)
            {
                if (standing != aBlock.BlockDefinition.Id.SubtypeName)
                    return false;
            }
            return true;
        }

        // Armor ground low gets a plain MyCubeBlock as its FatBlock, so that counts as armor.
        private int ImportanceGroup(IMySlimBlock aBlock)
        {
            if (IsLeadingCore(aBlock))
                return GroupCore;

            // Before the controllers, because a cryo chamber is a ship controller too.
            MyObjectBuilderType type = aBlock.BlockDefinition.Id.TypeId;
            if (type == ourSurvivalKit || type == ourMedicalRoom || type == ourCryoChamber)
                return 1;

            IMyCubeBlock fat = aBlock.FatBlock;
            if (fat == null || fat.GetType() == typeof(MyCubeBlock))
                return GroupArmor;
            // Passenger seats and desks are ship controllers that can't steer.
            var controller = fat as IMyShipController;
            if (controller != null && controller.CanControlShip)
                return 2;
            if (fat is IMyPowerProducer || fat is IMyThrust || fat is IMyUserControllableGun || controller != null)
                return 3;
            return 4;
        }

        private static int CompareRepairOrder(BlockToConstruct a, BlockToConstruct b)
        {
            if (a.mySortGroup != b.mySortGroup)
                return a.mySortGroup.CompareTo(b.mySortGroup);
            if (a.mySortRatio != b.mySortRatio)
                return a.mySortRatio.CompareTo(b.mySortRatio);
            return a.mySortIndex.CompareTo(b.mySortIndex);
        }

        private void SortRepairs()
        {
            for (int i = 0; i < myRepairList.Count; i++)
            {
                BlockToConstruct repair = myRepairList[i];
                IMySlimBlock block = repair.myBlock;
                repair.mySortGroup = ImportanceGroup(block);
                repair.mySortRatio = block.MaxIntegrity > 0 ? block.Integrity / block.MaxIntegrity : 1f;
                repair.mySortIndex = i;
            }
            myRepairList.SortNoAlloc(CompareRepairOrder);
        }

        // Seconds, with fractions: the job carries them from block to block, so short blocks share a second.
        static public float GetBlockBuildTime(MyDefinitionBase aDefinition, float aWelderSpeed, bool isBoosted)
        {
            var cubeDef = aDefinition as MyCubeBlockDefinition;
            if (cubeDef == null)
                return 0;

            float assembleTime = cubeDef.MaxIntegrity / cubeDef.IntegrityPointsPerSec;
            assembleTime = (assembleTime / aWelderSpeed) * MnMSession.Instance.config.baseAmount;

            if (isBoosted)
                assembleTime = assembleTime / MnMSession.Instance.config.boostAmount;

            return assembleTime;
        }

        public float GetBlockBuildTime(IMySlimBlock block, ConstructType type)
        {
            // A repair takes the share of the full time, in whole seconds rounded down, that the block's build level is missing.
            // Damage does not lower the build level (only grinding does), so damage and dents take no time and are welded
            // Zero_Construction_Time_Blocks_Per_Pass a second, as in the live release before hub #790.
            if (type == ConstructType.Repair)
            {
                double time = Math.Ceiling(BlockSource.GetBlockBuildTime(block.BlockDefinition, WelderSpeed, IsBoosted));
                return (int)(time * MathHelper.Clamp(1.0f - block.BuildLevelRatio, 0.0f, 1.0f));
            }
            return BlockSource.GetBlockBuildTime(block.BlockDefinition, WelderSpeed, IsBoosted);
        }


        private static readonly List<MyDefinitionId> ourStockpileScratch = new List<MyDefinitionId>();
        private static readonly Dictionary<MyDefinitionId, int> ourBlockScratch = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);

        public static void AddAmount(Dictionary<MyDefinitionId, int> someAmounts, MyDefinitionId anId, int anAmount)
        {
            int had;
            someAmounts.TryGetValue(anId, out had);
            someAmounts[anId] = had + anAmount;
        }

        // A build needs its whole component list. A repair needs what its stack lacks less what its stockpile holds, counted
        // as IMySlimBlock.GetMissingComponents does but by item id.
        public static void GetMissingComponents(IMySlimBlock aBlock, ConstructType aConstructType, Dictionary<MyDefinitionId, int> someMissingComponents)
        {
            someMissingComponents.Clear();
            MyCubeBlockDefinition cubeDef = aBlock.BlockDefinition as MyCubeBlockDefinition;
            if (cubeDef == null || cubeDef.Components == null)
                return;

            if (aConstructType == ConstructType.Build)
            {
                foreach (var item in cubeDef.Components)
                    AddAmount(someMissingComponents, item.Definition.Id, item.Count);
                return;
            }

            IMyComponentStack stack = aBlock.ComponentStack;
            bool dismounted = stack.IsFullyDismounted;
            for (int i = 0; i < cubeDef.Components.Length; i++)
            {
                var item = cubeDef.Components[i];
                int missing = dismounted ? item.Count : item.Count - stack.GetComponentStackInfo(i).MountedCount;
                if (missing > 0)
                    AddAmount(someMissingComponents, item.Definition.Id, missing);
            }

            if (someMissingComponents.Count == 0)
                return;

            ourStockpileScratch.Clear();
            foreach (var pair in someMissingComponents)
                ourStockpileScratch.Add(pair.Key);
            foreach (var id in ourStockpileScratch)
            {
                int left = someMissingComponents[id] - aBlock.GetConstructionStockpileItemAmount(id);
                if (left > 0)
                    someMissingComponents[id] = left;
                else
                    someMissingComponents.Remove(id);
            }
            ourStockpileScratch.Clear();
        }

        public void GetMissingComponentsAll(Dictionary<MyDefinitionId, int> someMissingComponents)
        {
            someMissingComponents.Clear();
            foreach (var block in myFoundBlocks)
            {
                GetMissingComponents(block.myBlock, block.myConstructType, ourBlockScratch);
                foreach (var pair in ourBlockScratch)
                    AddAmount(someMissingComponents, pair.Key, pair.Value);
            }
            ourBlockScratch.Clear();
        }

        // The collect runs in slices (Job.RunCollect), so Activate's scan spreads over the start delay and no tick looks at a
        // whole grid: copying a grid's block list is the only step that touches every block at once.
        private enum CollectStage { Done, Repairs, Builds, MapCells, Seeds, Frontier, Walk, Rest, Queue, Emit }
        private CollectStage myStage = CollectStage.Done;
        // Cores, and builds that can start now and are not armor, by importance group; the rest wait apart until Emit.
        private List<BlockToConstruct>[] myPlaceableNow = Enumerable.Range(0, GroupArmor).Select(group => new List<BlockToConstruct>()).ToArray();
        private List<BlockToConstruct> myOtherBuilds = new List<BlockToConstruct>();
        private int myEmitGroup;
        private int myRepairPos;
        private List<IMySlimBlock> myScanBlocks = new List<IMySlimBlock>();
        private List<ProjectedCell> myCells = new List<ProjectedCell>();
        private int myIndex;
        private int mySlice;
        public const int CollectSliceMin = 200;
        public const int CollectSliceTicks = 300;

        public bool IsCollecting { get { return myStage != CollectStage.Done; } }

        public void StartCollect()
        {
            myFoundBlocks.Clear();
            myQueueSeconds = 0f;
            myCursor = 0;
            myRankCounter = 0;
            myPassLeft = -1;
            myDentSweep.Clear();
            myDentSweepIndex = -1;
            ClearOrdering();
            myBuildList.Clear();
            myScanBlocks.Clear();
            myCells.Clear();
            mySkippedDlcNames.Clear();
            mySkippedDlc = 0;
            myDlcOwner = 0;
            myIndex = 0;

            myStandingCores.Clear();
            myCubeGridsScratchpad.Clear();
            MyAPIGateway.GridGroups.GetGroup(Projector.CubeGrid, GridLinkTypeEnum.Mechanical, myCubeGridsScratchpad);
            foreach (var grid in myCubeGridsScratchpad)
            {
                if (IsRepairing)
                    grid.GetBlocks(myScanBlocks);
                foreach (var fat in grid.GetFatBlocks<Sandbox.ModAPI.IMyFunctionalBlock>())
                {
                    if (ShipCore.IsCore(fat.SlimBlock))
                        myStandingCores.Add(fat.BlockDefinition.SubtypeId);
                }
            }
            myCubeGridsScratchpad.Clear();
            if (IsBuilding)
            {
                Reader.ListCells(Projector, myCells);
                // Only the server knows other players' DLCs.
                if (MyAPIGateway.Session.IsServer)
                    myDlcOwner = MyAPIGateway.Players.TryGetSteamId(Projector.OwnerId);
            }

            // Big grids take bigger slices, so the collect ends within CollectSliceTicks.
            mySlice = Math.Max(CollectSliceMin, (myScanBlocks.Count + 2 * myCells.Count) / CollectSliceTicks);
            myStage = CollectStage.Repairs;
        }

        // The whole collect at once, for Check Missing Comps.
        public void CollectBlocks()
        {
            StartCollect();
            while (IsCollecting)
                CollectStep(int.MaxValue);
        }

        // One slice of the collect. Returns true when it has finished.
        public bool CollectStep()
        {
            return CollectStep(mySlice);
        }

        private bool CollectStep(int items)
        {
            while (items > 0 && myStage != CollectStage.Done)
            {
                switch (myStage)
                {
                    case CollectStage.Repairs:
                        for (; myIndex < myScanBlocks.Count && items > 0; myIndex++, items--)
                        {
                            IMySlimBlock block = myScanBlocks[myIndex];
                            if (!block.IsDestroyed && (!block.IsFullIntegrity || block.HasDeformation))
                                myRepairList.Add(new BlockToConstruct(block, ConstructType.Repair, null));
                        }
                        if (myIndex < myScanBlocks.Count)
                            break;
                        myScanBlocks.Clear();
                        SortRepairs();
                        NextStage(CollectStage.Builds);
                        break;

                    case CollectStage.Builds:
                        for (; myIndex < myCells.Count && items > 0; myIndex++, items--)
                        {
                            BlockToConstruct build = Reader.CheckCell(Projector, myCells[myIndex]);
                            if (build != null)
                                myBuildList.Add(build);
                        }
                        if (myIndex < myCells.Count)
                            break;
                        myCells.Clear();
                        myWalkOrder.Clear();
                        myCellOwner.Clear();
                        mySeen.Clear();
                        myOrigins.Clear();
                        myFrontier.Clear();
                        NextStage(CollectStage.MapCells);
                        break;

                    case CollectStage.MapCells:
                        for (; myIndex < myBuildList.Count && items > 0; myIndex++, items--)
                        {
                            BlockToConstruct build = myBuildList[myIndex];
                            int grid = GridOf(build);
                            Vector3I min = build.myBlock.Min;
                            Vector3I max = build.myBlock.Max;
                            for (int x = min.X; x <= max.X; x++)
                                for (int y = min.Y; y <= max.Y; y++)
                                    for (int z = min.Z; z <= max.Z; z++)
                                        myCellOwner[new CellKey(grid, new Vector3I(x, y, z))] = myIndex;
                            mySeen.Add(false);
                        }
                        if (myIndex < myBuildList.Count)
                            break;
                        NextStage(CollectStage.Seeds);
                        break;

                    case CollectStage.Seeds:
                        for (; myIndex < myBuildList.Count && items > 0; myIndex++, items--)
                        {
                            if (myBuildList[myIndex].myTouchesBuilt)
                            {
                                mySeen[myIndex] = true;
                                myWalkOrder.Add(myIndex);
                                AddToOrigin(myBuildList[myIndex]);
                            }
                        }
                        if (myIndex < myBuildList.Count)
                            break;
                        NextStage(CollectStage.Frontier);
                        break;

                    case CollectStage.Frontier:
                        for (; myIndex < myWalkOrder.Count && items > 0; myIndex++, items--)
                            FrontierAdd(myWalkOrder[myIndex]);
                        if (myIndex < myWalkOrder.Count)
                            break;
                        myWalkOrder.Clear();
                        NextStage(CollectStage.Walk);
                        break;

                    // Build outward: always the block touching the built part or the order so far that lies nearest the
                    // origin, so the print grows as a dome.
                    case CollectStage.Walk:
                        for (; myFrontier.Count > 0 && items > 0; items--)
                        {
                            int next = FrontierTake();
                            myWalkOrder.Add(next);
                            GrowFrom(myBuildList[next]);
                        }
                        if (myFrontier.Count > 0)
                            break;
                        NextStage(CollectStage.Rest);
                        break;

                    case CollectStage.Rest:
                        for (; myIndex < myBuildList.Count && items > 0; myIndex++, items--)
                        {
                            if (!mySeen[myIndex])
                                myWalkOrder.Add(myIndex);
                        }
                        if (myIndex < myBuildList.Count)
                            break;
                        myCellOwner.Clear();
                        mySeen.Clear();
                        myOrigins.Clear();
                        NextStage(CollectStage.Queue);
                        break;

                    case CollectStage.Queue:
                        for (; myIndex < myWalkOrder.Count && items > 0; myIndex++, items--)
                        {
                            BlockToConstruct build = myBuildList[myWalkOrder[myIndex]];
                            if ((myOverLimit.Count != 0 && myOverLimit.Contains(KeyOf(build))) || IsMissingDlc(build))
                                continue;

                            int group = ImportanceGroup(build.myBlock);
                            // A core keeps its place before it can start: the search passes over it and looks again within seconds.
                            if (group != GroupCore && !build.myTouchesBuilt)
                                group = GroupArmor;
                            (group < GroupArmor ? myPlaceableNow[group] : myOtherBuilds).Add(build);
                        }
                        if (myIndex < myWalkOrder.Count)
                            break;
                        myEmitGroup = 0;
                        myRepairPos = 0;
                        NextStage(CollectStage.Emit);
                        break;

                    // Each importance group in turn: its repairs (most damaged first), then its builds that can start now.
                    case CollectStage.Emit:
                        while (myEmitGroup <= GroupArmor && items > 0)
                        {
                            for (; myRepairPos < myRepairList.Count && myRepairList[myRepairPos].mySortGroup == myEmitGroup && items > 0; myRepairPos++, items--)
                                QueueAdd(myRepairList[myRepairPos]);
                            if (myRepairPos < myRepairList.Count && myRepairList[myRepairPos].mySortGroup == myEmitGroup)
                                break;

                            List<BlockToConstruct> builds = myEmitGroup < GroupArmor ? myPlaceableNow[myEmitGroup] : myOtherBuilds;
                            for (; myIndex < builds.Count && items > 0; myIndex++, items--)
                                QueueAdd(builds[myIndex]);
                            if (myIndex < builds.Count)
                                break;

                            myIndex = 0;
                            myEmitGroup++;
                        }
                        if (myEmitGroup > GroupArmor)
                            FinishCollect();
                        break;
                }
            }
            return myStage == CollectStage.Done;
        }

        private void NextStage(CollectStage aStage)
        {
            myStage = aStage;
            myIndex = 0;
        }

        private void ClearOrdering()
        {
            myRepairList.Clear();
            for (int i = 0; i < myPlaceableNow.Length; i++)
                myPlaceableNow[i].Clear();
            myOtherBuilds.Clear();
        }

        private void FinishCollect()
        {
            ClearOrdering();
            myBuildList.Clear();
            myWalkOrder.Clear();
            SkippedDlcText = mySkippedDlc == 0 ? null
                : $"{(mySkippedDlc == 1 ? "1 block needs" : mySkippedDlc + " blocks need")} a DLC the owner doesn't have: {string.Join(", ", mySkippedDlcNames)}";
            TotalBlocks = myFoundBlocks.Count;
            NextStage(CollectStage.Done);
        }

        private static int GridOf(BlockToConstruct aBlock)
        {
            return aBlock.myMGPBlockLocation.HasValue ? aBlock.myMGPBlockLocation.Value.GridIndex : -1;
        }

        private void AddToOrigin(BlockToConstruct aSeed)
        {
            int grid = GridOf(aSeed);
            OriginSum origin;
            myOrigins.TryGetValue(grid, out origin);
            origin.X += aSeed.myBlock.Min.X + aSeed.myBlock.Max.X;
            origin.Y += aSeed.myBlock.Min.Y + aSeed.myBlock.Max.Y;
            origin.Z += aSeed.myBlock.Min.Z + aSeed.myBlock.Max.Z;
            origin.Count++;
            myOrigins[grid] = origin;
        }

        // The distance is scaled by (2 * Count) squared, the same for every block of a grid, so the order is the true one.
        private void FrontierAdd(int anIndex)
        {
            BlockToConstruct build = myBuildList[anIndex];
            OriginSum origin = myOrigins[GridOf(build)];
            long dx = (long)(build.myBlock.Min.X + build.myBlock.Max.X) * origin.Count - origin.X;
            long dy = (long)(build.myBlock.Min.Y + build.myBlock.Max.Y) * origin.Count - origin.Y;
            long dz = (long)(build.myBlock.Min.Z + build.myBlock.Max.Z) * origin.Count - origin.Z;
            FrontierEntry entry;
            entry.Distance = dx * dx + dy * dy + dz * dz;
            entry.Index = anIndex;

            myFrontier.Add(entry);
            int child = myFrontier.Count - 1;
            while (child > 0)
            {
                int parent = (child - 1) / 2;
                if (!FrontierBefore(entry, myFrontier[parent]))
                    break;
                myFrontier[child] = myFrontier[parent];
                child = parent;
            }
            myFrontier[child] = entry;
        }

        private static bool FrontierBefore(FrontierEntry a, FrontierEntry b)
        {
            return a.Distance != b.Distance ? a.Distance < b.Distance : a.Index < b.Index;
        }

        private int FrontierTake()
        {
            int taken = myFrontier[0].Index;
            FrontierEntry last = myFrontier[myFrontier.Count - 1];
            myFrontier.RemoveAt(myFrontier.Count - 1);
            if (myFrontier.Count > 0)
            {
                int parent = 0;
                while (true)
                {
                    int child = parent * 2 + 1;
                    if (child >= myFrontier.Count)
                        break;
                    if (child + 1 < myFrontier.Count && FrontierBefore(myFrontier[child + 1], myFrontier[child]))
                        child++;
                    if (!FrontierBefore(myFrontier[child], last))
                        break;
                    myFrontier[parent] = myFrontier[child];
                    parent = child;
                }
                myFrontier[parent] = last;
            }
            return taken;
        }

        // Cells are per grid, so with MGP each subgrid is walked on its own.
        private void GrowFrom(BlockToConstruct aBuild)
        {
            int grid = GridOf(aBuild);
            Vector3I min = aBuild.myBlock.Min;
            Vector3I max = aBuild.myBlock.Max;
            for (int x = min.X; x <= max.X; x++)
                for (int y = min.Y; y <= max.Y; y++)
                    for (int z = min.Z; z <= max.Z; z++)
                    {
                        Vector3I cell = new Vector3I(x, y, z);
                        for (int n = 0; n < ourNeighbors.Length; n++)
                        {
                            int other;
                            if (myCellOwner.TryGetValue(new CellKey(grid, cell + ourNeighbors[n]), out other) && !mySeen[other])
                            {
                                mySeen[other] = true;
                                FrontierAdd(other);
                            }
                        }
                    }
        }

        // Dent sweep before a job reports Completed: blocks dented after Activate never joined the repair list. Bones only,
        // no components. The grids' block lists are copied once; DentsPerWork blocks are looked at for each unit of the
        // budget. Returns true once every block has been looked at.
        private List<IMySlimBlock> myDentSweep = new List<IMySlimBlock>();
        private int myDentSweepIndex = -1;
        public const int DentsPerWork = 4;

        public bool SweepDents(ref int aBudget)
        {
            if (myDentSweepIndex < 0)
            {
                myDentSweep.Clear();
                myCubeGridsScratchpad.Clear();
                MyAPIGateway.GridGroups.GetGroup(Projector.CubeGrid, GridLinkTypeEnum.Mechanical, myCubeGridsScratchpad);
                foreach (var grid in myCubeGridsScratchpad)
                    grid.GetBlocks(myDentSweep);
                myDentSweepIndex = 0;
            }

            int end = Math.Min(myDentSweep.Count, myDentSweepIndex + Math.Max(0, aBudget) * DentsPerWork);
            aBudget -= (end - myDentSweepIndex + DentsPerWork - 1) / DentsPerWork;
            for (; myDentSweepIndex < end; myDentSweepIndex++)
            {
                IMySlimBlock block = myDentSweep[myDentSweepIndex];
                if (block.IsDestroyed || block.CubeGrid == null || block.CubeGrid.Closed)
                    continue;
                var def = block.BlockDefinition as MyCubeBlockDefinition;
                if (def != null && def.UsesDeformation && block.HasDeformation)
                    block.FixBones(0, float.MaxValue);
            }

            if (myDentSweepIndex < myDentSweep.Count)
                return false;

            myDentSweep.Clear();
            return true;
        }

        // The search pass: entries of the queue still to look at (-1 when no pass is open), and what the blocks it put back
        // need, for the wait summary.
        private int myPassLeft = -1;
        private Dictionary<MyDefinitionId, int> myPassNeeds = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        private Dictionary<MyDefinitionId, int> myPassBlocks = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        private Dictionary<MyDefinitionId, int> myCandidateNeeds = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        private Dictionary<MyDefinitionId, int> mySearchNeeds = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        private Dictionary<MyDefinitionId, int> mySearchBlocks = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);

        public bool IsSearching { get { return myPassLeft >= 0; } }

        public void GetSearchNeeds(Dictionary<MyDefinitionId, int> someNeeds)
        {
            someNeeds.Clear();
            foreach (var pair in mySearchNeeds)
                someNeeds[pair.Key] = pair.Value;
        }

        public int SearchBlocksNeeding(MyDefinitionId aComponent)
        {
            int count;
            mySearchBlocks.TryGetValue(aComponent, out count);
            return count;
        }

        // A block the search passes over stays in its place; its needs count toward the summary. TryActivate already listed
        // them unless the block changed type since.
        private void PassOver(BlockToConstruct aBlock, bool needsListed)
        {
            if (!needsListed)
                GetMissingComponents(aBlock.myBlock, aBlock.myConstructType, myCandidateNeeds);
            foreach (var pair in myCandidateNeeds)
            {
                AddAmount(myPassNeeds, pair.Key, pair.Value);
                AddAmount(myPassBlocks, pair.Key, 1);
            }
            myCursor++;
        }

        public void RetryPassedOver()
        {
            if (myPassLeft < 0)
                myCursor = 0;
        }

        // One pass over the queue from the cursor: the first block that can be done now becomes the active block, with the
        // inventories holding its components. The others stay where they are, and the cursor moves on past them.
        public SearchResult GetActiveBlock(InventoryHelper anInventoryHelper, ActiveBlock anActiveBlock, ref int aBudget)
        {
            if (myPassLeft < 0)
            {
                myPassLeft = myFoundBlocks.Count;
                myPassNeeds.Clear();
                myPassBlocks.Clear();
            }

            while (myFoundBlocks.Count > 0 && myPassLeft > 0)
            {
                if (aBudget <= 0)
                    return SearchResult.Busy;
                aBudget--;
                myPassLeft--;
                if (myCursor >= myFoundBlocks.Count)
                    myCursor = 0;
                BlockToConstruct block = myFoundBlocks[myCursor];
                bool needsListed = false;

                switch (block.myConstructType)
                {
                    case ConstructType.Build:
                        // A build is dropped while the projector has no projected grid.
                        if (Projector.ProjectedGrid == null)
                        {
                            QueueRemoveAt(myCursor);
                            break;
                        }

                        if (Reader.CanBuild(Projector, block))
                        {
                            if (TryActivate(block, anInventoryHelper, anActiveBlock))
                            {
                                QueueRemoveAt(myCursor);
                                return Found();
                            }
                            needsListed = true;
                        }
                        else
                        {
                            block.myLastFailReason = FailReasonType.Blocked;
                        }

                        // Someone started welding it: it is finished as a repair of the real block.
                        IMySlimBlock started = Reader.GetStartedBlock(Projector, block);
                        if (started != null)
                        {
                            block.myBlock = started;
                            block.myConstructType = ConstructType.Repair;
                            block.myLastFailReason = FailReasonType.ConvertBuildToRepair;
                            needsListed = false;
                        }

                        // Welded fully by someone else since it was queued: nothing left to do.
                        if (block.myConstructType == ConstructType.Build && Reader.IsFullyBuilt(Projector, block))
                        {
                            QueueRemoveAt(myCursor);
                            break;
                        }

                        PassOver(block, needsListed);
                        break;
                    case ConstructType.Repair:
                        if (Reader.ShouldChangeRepairToBuild(Projector, block))
                        {
                            block.myConstructType = ConstructType.Build;
                            block.myLastFailReason = FailReasonType.ConvertRepairToBuild;
                        }
                        else if (TryActivate(block, anInventoryHelper, anActiveBlock))
                        {
                            QueueRemoveAt(myCursor);
                            return Found();
                        }
                        else
                            needsListed = true;

                        PassOver(block, needsListed);
                        break;
                }
            }

            // We looped all the way around. We are out of blocks at this time.
            myPassLeft = -1;
            var swap = mySearchNeeds;
            mySearchNeeds = myPassNeeds;
            myPassNeeds = swap;
            swap = mySearchBlocks;
            mySearchBlocks = myPassBlocks;
            myPassBlocks = swap;
            return myFoundBlocks.Count > 0 ? SearchResult.Waiting : SearchResult.Completed;
        }

        private SearchResult Found()
        {
            myPassLeft = -1;
            return SearchResult.Found;
        }

        private bool TryActivate(BlockToConstruct aBlock, InventoryHelper anInventoryHelper, ActiveBlock anActiveBlock)
        {
            aBlock.GetMissingComponents(anActiveBlock.myMissingComponents);
            myCandidateNeeds.Clear();
            foreach (var pair in anActiveBlock.myMissingComponents)
                myCandidateNeeds[pair.Key] = pair.Value;

            if (anInventoryHelper.GetInventoriesContainingMissingComponents(Projector.CubeGrid, anActiveBlock.myMissingComponents, anActiveBlock.myInventories))
            {
                anActiveBlock.Initialize(aBlock, GetBlockBuildTime(aBlock.myBlock, aBlock.myConstructType));
                return true;
            }

            aBlock.myLastFailReason = FailReasonType.MissingComponents;
            return false;
        }
    }

    public class MGPAdapter
    {
        private MultigridProjector.Api.MultigridProjectorModAgent myMGPAgent = new MultigridProjector.Api.MultigridProjectorModAgent();
        public MultigridProjector.Api.MultigridProjectorModAgent MgpAgent => myMGPAgent ?? (myMGPAgent = new MultigridProjector.Api.MultigridProjectorModAgent());

        public string LogVersion()
        {
            var mgpVersion = Available ? MgpAgent.Version : "Not available";
            return $"Multigrid Projector= {mgpVersion}";
        }

        public bool Available { get { return myMGPAgent.Available; } }
    }


}
