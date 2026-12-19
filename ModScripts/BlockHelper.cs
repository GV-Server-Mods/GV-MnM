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

        void CollectBlocks();
        RepairErrors GetActiveBlock(InventoryHelper anInventoryHelper, ActiveBlock anActiveBlock);
        bool SweepDents(int maxBlocks);

        // Seconds the queued blocks still take; the job adds the block it is on.
        float QueueSeconds { get; }
        void GetMissingComponentsAll(Dictionary<MyDefinitionId, int> someMissingComponents);
        int CountBlocksNeeding(MyDefinitionId aComponent);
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

        protected Queue<BlockToConstruct> myFoundBlocks = new Queue<BlockToConstruct>();
        private float myQueueSeconds;
        public float QueueSeconds { get { return myQueueSeconds > 0f ? myQueueSeconds : 0f; } }

        // The queue's time left follows its blocks in and out, so the panel's ETA needs no pass over the queue.
        private void QueueAdd(BlockToConstruct aBlock)
        {
            if (aBlock.myEstimate < 0f)
            {
                float time = GetBlockBuildTime(aBlock.myBlock, aBlock.myConstructType);
                aBlock.myEstimate = time > 0f ? time : 1f / Session.Instance.config.zeroTimeBlocksPerPass;
            }
            myFoundBlocks.Enqueue(aBlock);
            myQueueSeconds += aBlock.myEstimate;
        }

        private BlockToConstruct QueueTake()
        {
            BlockToConstruct block = myFoundBlocks.Dequeue();
            myQueueSeconds -= block.myEstimate;
            if (myFoundBlocks.Count == 0)
                myQueueSeconds = 0f;
            return block;
        }

        protected List<IMyCubeGrid> myCubeGridsScratchpad = new List<IMyCubeGrid>();

        // Puts back a block that failed when its timer ended. A failure that counts (a blocked cell, a refused build) gets one
        // more try; a second one drops it (returns false), so a block that can never be done doesn't keep the job running.
        public bool Requeue(BlockToConstruct aBlock, bool countsAsTry)
        {
            if (aBlock == null)
                return false;

            if (countsAsTry)
            {
                if (aBlock.myRequeueCount >= 1)
                    return false;
                aBlock.myRequeueCount++;
            }

            QueueAdd(aBlock);
            return true;
        }

        private HashSet<CellKey> myOverLimit = new HashSet<CellKey>();

        private static CellKey KeyOf(BlockToConstruct aBlock)
        {
            return new CellKey(aBlock.myMGPBlockLocation.HasValue ? aBlock.myMGPBlockLocation.Value.GridIndex : -1, aBlock.myBlock.Min);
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

        protected void SetAsideDlcBlocks()
        {
            SkippedDlcText = null;
            // Only the server knows other players' DLCs.
            if (!MyAPIGateway.Session.IsServer)
                return;

            ulong ownerSteamId = MyAPIGateway.Players.TryGetSteamId(Projector.OwnerId);
            if (ownerSteamId == 0 || myFoundBlocks.Count == 0)
                return;

            mySkippedDlcNames.Clear();
            int skipped = 0;
            int count = myFoundBlocks.Count;
            for (int i = 0; i < count; i++)
            {
                BlockToConstruct block = QueueTake();
                if (block.myConstructType == ConstructType.Build && !MyAPIGateway.DLC.HasDefinitionDLC(block.myBlock.BlockDefinition, ownerSteamId))
                {
                    skipped++;
                    string name = block.myBlock.BlockDefinition.DisplayNameText;
                    if (mySkippedDlcNames.Count < 3 && !mySkippedDlcNames.Contains(name))
                        mySkippedDlcNames.Add(name);
                    continue;
                }
                QueueAdd(block);
            }

            if (skipped > 0)
                SkippedDlcText = $"{(skipped == 1 ? "1 block needs" : skipped + " blocks need")} a DLC the owner doesn't have: {string.Join(", ", mySkippedDlcNames)}";
        }

        protected bool AppendDamagedBlock(IMySlimBlock block)
        {
            if (!block.IsFullIntegrity || block.HasDeformation)
                myRepairList.Add(new BlockToConstruct(block, ConstructType.Repair, null));

            return false;
        }

        private List<BlockToConstruct> myRepairList = new List<BlockToConstruct>();
        private Queue<BlockToConstruct> myBuildScratch = new Queue<BlockToConstruct>();
        private List<BlockToConstruct> myBuildList = new List<BlockToConstruct>();
        private List<int> myWalkOrder = new List<int>();
        private Dictionary<CellKey, int> myCellOwner = new Dictionary<CellKey, int>();
        private static readonly Vector3I[] ourNeighbors = { Vector3I.Right, Vector3I.Left, Vector3I.Up, Vector3I.Down, Vector3I.Forward, Vector3I.Backward };

        private struct CellKey : IEquatable<CellKey>
        {
            public int Grid;
            public Vector3I Cell;
            public CellKey(int aGrid, Vector3I aCell) { Grid = aGrid; Cell = aCell; }
            public bool Equals(CellKey other) { return Grid == other.Grid && Cell == other.Cell; }
            public override bool Equals(object other) { return other is CellKey && Equals((CellKey)other); }
            public override int GetHashCode() { return Cell.GetHashCode() * 31 + Grid; }
        }

        // Armor ground low gets a plain MyCubeBlock as its FatBlock, so that counts as armor.
        private static int RepairGroup(IMySlimBlock aBlock)
        {
            IMyCubeBlock fat = aBlock.FatBlock;
            if (fat == null || fat.GetType() == typeof(MyCubeBlock))
                return 2;
            if (fat is IMyPowerProducer || fat is IMyThrust || fat is IMyUserControllableGun || fat is IMyShipController)
                return 0;
            return 1;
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
                repair.mySortGroup = RepairGroup(block);
                repair.mySortRatio = block.MaxIntegrity > 0 ? block.Integrity / block.MaxIntegrity : 1f;
                repair.mySortIndex = i;
            }
            myRepairList.SortNoAlloc(CompareRepairOrder);
        }

        // Cells are per grid, so with MGP each subgrid is walked on its own.
        private void OrderOutward()
        {
            int count = myBuildList.Count;
            myWalkOrder.Clear();
            if (count < 2)
            {
                if (count == 1)
                    myWalkOrder.Add(0);
                return;
            }

            myCellOwner.Clear();
            for (int i = 0; i < count; i++)
            {
                BlockToConstruct build = myBuildList[i];
                int grid = build.myMGPBlockLocation.HasValue ? build.myMGPBlockLocation.Value.GridIndex : -1;
                Vector3I min = build.myBlock.Min;
                Vector3I max = build.myBlock.Max;
                for (int x = min.X; x <= max.X; x++)
                    for (int y = min.Y; y <= max.Y; y++)
                        for (int z = min.Z; z <= max.Z; z++)
                            myCellOwner[new CellKey(grid, new Vector3I(x, y, z))] = i;
            }

            bool[] seen = new bool[count];
            for (int i = 0; i < count; i++)
            {
                if (myBuildList[i].myTouchesBuilt)
                {
                    seen[i] = true;
                    myWalkOrder.Add(i);
                }
            }

            for (int head = 0; head < myWalkOrder.Count; head++)
            {
                BlockToConstruct build = myBuildList[myWalkOrder[head]];
                int grid = build.myMGPBlockLocation.HasValue ? build.myMGPBlockLocation.Value.GridIndex : -1;
                Vector3I min = build.myBlock.Min;
                Vector3I max = build.myBlock.Max;
                for (int x = min.X; x <= max.X; x++)
                    for (int y = min.Y; y <= max.Y; y++)
                        for (int z = min.Z; z <= max.Z; z++)
                        {
                            Vector3I cell = new Vector3I(x, y, z);
                            for (int n = 0; n < ourNeighbors.Length; n++)
                            {
                                int other;
                                if (myCellOwner.TryGetValue(new CellKey(grid, cell + ourNeighbors[n]), out other) && !seen[other])
                                {
                                    seen[other] = true;
                                    myWalkOrder.Add(other);
                                }
                            }
                        }
            }

            for (int i = 0; i < count; i++)
            {
                if (!seen[i])
                    myWalkOrder.Add(i);
            }
        }
        // Seconds, with fractions: the job carries them from block to block, so short blocks share a second.
        static public float GetBlockBuildTime(MyDefinitionBase aDefinition, float aWelderSpeed, bool isBoosted)
        {
            var cubeDef = aDefinition as MyCubeBlockDefinition;
            if (cubeDef == null)
                return 0;

            float assembleTime = cubeDef.MaxIntegrity / cubeDef.IntegrityPointsPerSec;
            assembleTime = (assembleTime / aWelderSpeed) * Session.Instance.config.baseAmount;

            if (isBoosted)
                assembleTime = assembleTime / Session.Instance.config.boostAmount;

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

        private Dictionary<MyDefinitionId, int> myNeedingScratch = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);

        public int CountBlocksNeeding(MyDefinitionId aComponent)
        {
            int count = 0;
            foreach (var block in myFoundBlocks)
            {
                GetMissingComponents(block.myBlock, block.myConstructType, myNeedingScratch);
                if (myNeedingScratch.ContainsKey(aComponent))
                    count++;
            }
            return count;
        }

        protected void CollectBlocksRepair()
        {
            myCubeGridsScratchpad.Clear();
            MyAPIGateway.GridGroups.GetGroup(Projector.CubeGrid, GridLinkTypeEnum.Mechanical, myCubeGridsScratchpad);

            foreach (var grid in myCubeGridsScratchpad)
            {
                grid.GetBlocks(null, AppendDamagedBlock);
            }
        }

        public void CollectBlocks()
        {
            myFoundBlocks.Clear();
            myQueueSeconds = 0f;
            myDentSweep.Clear();
            myDentSweepIndex = -1;

            myRepairList.Clear();
            if (IsRepairing)
            {
                CollectBlocksRepair();
                SortRepairs();
                for (int i = 0; i < myRepairList.Count; i++)
                    QueueAdd(myRepairList[i]);
                myRepairList.Clear();
            }

            myBuildList.Clear();
            if (IsBuilding)
            {
                myBuildScratch.Clear();
                Reader.CollectBlocks(Projector, myBuildScratch);
                while (myBuildScratch.Count > 0)
                    myBuildList.Add(myBuildScratch.Dequeue());
                OrderOutward();
                for (int i = 0; i < myWalkOrder.Count; i++)
                {
                    BlockToConstruct build = myBuildList[myWalkOrder[i]];
                    if (myOverLimit.Count == 0 || !myOverLimit.Contains(KeyOf(build)))
                        QueueAdd(build);
                }
                myBuildList.Clear();
            }

            SetAsideDlcBlocks();
            TotalBlocks = myFoundBlocks.Count;
        }

        // Dent sweep before a job reports Completed: blocks dented after Activate never joined the repair list. Bones only,
        // no components. Returns true once every armor block has been looked at.
        private List<IMySlimBlock> myDentSweep = new List<IMySlimBlock>();
        private int myDentSweepIndex = -1;

        private bool AppendDeformableBlock(IMySlimBlock block)
        {
            var def = block.BlockDefinition as MyCubeBlockDefinition;
            if (def != null && def.UsesDeformation)
                myDentSweep.Add(block);
            return false;
        }

        public bool SweepDents(int maxBlocks)
        {
            if (myDentSweepIndex < 0)
            {
                myDentSweep.Clear();
                myCubeGridsScratchpad.Clear();
                MyAPIGateway.GridGroups.GetGroup(Projector.CubeGrid, GridLinkTypeEnum.Mechanical, myCubeGridsScratchpad);
                foreach (var grid in myCubeGridsScratchpad)
                    grid.GetBlocks(null, AppendDeformableBlock);
                myDentSweepIndex = 0;
            }

            int end = Math.Min(myDentSweep.Count, myDentSweepIndex + maxBlocks);
            for (; myDentSweepIndex < end; myDentSweepIndex++)
            {
                IMySlimBlock block = myDentSweep[myDentSweepIndex];
                if (block.IsDestroyed || block.CubeGrid == null || block.CubeGrid.Closed)
                    continue;
                if (block.HasDeformation)
                    block.FixBones(0, float.MaxValue);
            }

            if (myDentSweepIndex < myDentSweep.Count)
                return false;

            myDentSweep.Clear();
            return true;
        }

        // One pass over the queue: the first block that can be done now becomes the active block, with the inventories
        // holding its components. The others go to the back of the queue.
        public RepairErrors GetActiveBlock(InventoryHelper anInventoryHelper, ActiveBlock anActiveBlock)
        {
            int maxIterations = myFoundBlocks.Count;
            while (myFoundBlocks.Count > 0 && maxIterations > 0)
            {
                maxIterations--;
                BlockToConstruct block = QueueTake();

                switch (block.myConstructType)
                {
                    case ConstructType.Build:
                        // A build is not requeued while the projector has no projected grid.
                        if (Projector.ProjectedGrid == null)
                            break;

                        if (Reader.CanBuild(Projector, block))
                        {
                            if (TryActivate(block, anInventoryHelper, anActiveBlock))
                                return RepairErrors.None;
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
                        }

                        // Welded fully by someone else since it was queued: nothing left to do.
                        if (block.myConstructType == ConstructType.Build && Reader.IsFullyBuilt(Projector, block))
                            break;

                        QueueAdd(block);
                        break;
                    case ConstructType.Repair:
                        if (Reader.ShouldChangeRepairToBuild(Projector, block))
                        {
                            block.myConstructType = ConstructType.Build;
                            block.myLastFailReason = FailReasonType.ConvertRepairToBuild;
                        }
                        else if (TryActivate(block, anInventoryHelper, anActiveBlock))
                        {
                            return RepairErrors.None;
                        }

                        QueueAdd(block);
                        break;
                }
            }

            // We looped all the way around. We are out of blocks at this time.
            return myFoundBlocks.Count > 0 ? RepairErrors.Missing_Components : RepairErrors.Completed;
        }

        private bool TryActivate(BlockToConstruct aBlock, InventoryHelper anInventoryHelper, ActiveBlock anActiveBlock)
        {
            aBlock.GetMissingComponents(anActiveBlock.myMissingComponents);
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
