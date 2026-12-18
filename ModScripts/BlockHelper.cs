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
    }

    public class ActiveBlock
    {
        public BlockToConstruct myBlockToConstruct = null;
        public Dictionary<string, int> myMissingComponents = new Dictionary<string, int>();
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
            myMissingComponents.Clear();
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

        public void GetMissingComponents(Dictionary<string, int> someMissingComponents)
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

        int GetBlockBuildTimeTotal();
        void GetMissingComponentsAll(Dictionary<string, int> someMissingComponents);
        bool Requeue(BlockToConstruct aBlock, bool countsAsTry);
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

            myFoundBlocks.Enqueue(aBlock);
            return true;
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
                BlockToConstruct block = myFoundBlocks.Dequeue();
                if (block.myConstructType == ConstructType.Build && !MyAPIGateway.DLC.HasDefinitionDLC(block.myBlock.BlockDefinition, ownerSteamId))
                {
                    skipped++;
                    string name = block.myBlock.BlockDefinition.DisplayNameText;
                    if (mySkippedDlcNames.Count < 3 && !mySkippedDlcNames.Contains(name))
                        mySkippedDlcNames.Add(name);
                    continue;
                }
                myFoundBlocks.Enqueue(block);
            }

            if (skipped > 0)
                SkippedDlcText = $"Skipped {skipped} DLC block{(skipped == 1 ? "" : "s")} the owner lacks: {string.Join(", ", mySkippedDlcNames)}";
        }

        protected bool AppendDamagedBlock(IMySlimBlock block)
        {
            if (!block.IsFullIntegrity || block.HasDeformation)
                myFoundBlocks.Enqueue(new BlockToConstruct(block, ConstructType.Repair, null));

            return false;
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

        public int GetBlockBuildTimeTotal()
        {
            float totalTime = 0;
            int zeroTimeBlocks = 0;
            foreach (var block in myFoundBlocks)
            {
                float time = GetBlockBuildTime(block.myBlock, block.myConstructType);
                if (time <= 0) zeroTimeBlocks++; else totalTime += time;
            }

            return (int)Math.Ceiling(totalTime) + Logic.ourConstructionDelaySeconds +
                (int)Math.Ceiling((float)zeroTimeBlocks / Session.Instance.config.zeroTimeBlocksPerPass);
        }


        public static void GetMissingComponents(IMySlimBlock aBlock, ConstructType aConstructType, Dictionary<string, int> someMissingComponents, bool shouldClearComponents = true)
        {
            if (shouldClearComponents)
                someMissingComponents.Clear();

            if (aConstructType == ConstructType.Build)
            {
                MyCubeBlockDefinition cubeDef = aBlock.BlockDefinition as MyCubeBlockDefinition;
                foreach (var item in cubeDef.Components)
                {
                    if (someMissingComponents.ContainsKey(item.Definition.Id.SubtypeName))
                        someMissingComponents[item.Definition.Id.SubtypeName] += item.Count;
                    else
                        someMissingComponents.Add(item.Definition.Id.SubtypeName, item.Count);
                }
            }
            else
            {
                aBlock.GetMissingComponents(someMissingComponents);
            }
        }
        public void GetMissingComponentsAll(Dictionary<string, int> someMissingComponents)
        {
            someMissingComponents.Clear();
            foreach (var block in myFoundBlocks)
            {
                BlockSource.GetMissingComponents(block.myBlock, block.myConstructType, someMissingComponents, false);
            }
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
            myDentSweep.Clear();
            myDentSweepIndex = -1;

            if (IsBuilding)
                Reader.CollectBlocks(Projector, myFoundBlocks);

            if (IsRepairing)
                CollectBlocksRepair();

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
                BlockToConstruct block = myFoundBlocks.Dequeue();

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

                        myFoundBlocks.Enqueue(block);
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

                        myFoundBlocks.Enqueue(block);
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

        public string LogVersionShort()
        {
            var mgpVersion = Available ? MgpAgent.Version : "MGP n/a";
            return $"MGP {mgpVersion}";
        }

        public bool Available { get { return myMGPAgent.Available; } }
    }


}
