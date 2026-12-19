using System.Collections.Generic;

using Sandbox.ModAPI;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace AutoRepair
{
    // Build_Mode in Config.xml.
    public enum BuildMode
    {
        Auto,
        MGP,
        Vanilla,
    }

    // Lists the projected blocks and says which can be built now. The search loop in BlockSource asks it; nothing else
    // in the job knows how the projection is read.
    public interface IProjectionReader
    {
        // Adds every projected block worth building now or later, as Build entries.
        void CollectBlocks(IMyProjector aProjector, Queue<BlockToConstruct> someFoundBlocks);
        bool CanBuild(IMyProjector aProjector, BlockToConstruct aBlock);
        // The real block, when someone started welding a queued build: the job finishes it as a repair. Null otherwise.
        IMySlimBlock GetStartedBlock(IMyProjector aProjector, BlockToConstruct aBlock);
        // Welded fully by someone else since it was queued: the job drops it.
        bool IsFullyBuilt(IMyProjector aProjector, BlockToConstruct aBlock);
        // A queued repair that was ground away and shows in the projection again.
        bool ShouldChangeRepairToBuild(IMyProjector aProjector, BlockToConstruct aBlock);
        // The real grid the block will be placed on, or null.
        IMyCubeGrid GetBuiltGrid(IMyProjector aProjector, BlockToConstruct aBlock);
    }

    // Places one projected block at its first build stage. The job does the rest (first component, stockpile, weld, dents).
    public interface IBuilder
    {
        void Build(IMyProjector aProjector, BlockToConstruct aBlock);
    }

    // Picks the reader and builder for Build_Mode. To swap a builder after a game update, write a new IBuilder (and an
    // IProjectionReader if the projection is read differently) and return it here; the job and the search loop stay as
    // they are.
    public static class BuildPath
    {
        private static readonly MgpProjectionReader ourMgpReader = new MgpProjectionReader();
        private static readonly MgpBuilder ourMgpBuilder = new MgpBuilder();
        private static readonly VanillaProjectionReader ourVanillaReader = new VanillaProjectionReader();
        private static readonly VanillaBuilder ourVanillaBuilder = new VanillaBuilder();
        private static bool ourVanillaWithMgpLogged;

        private static bool MgpLoaded => Logic.MGPAdapter.Available;

        // A client asks before the server's config arrives: Auto until then.
        public static BuildMode Mode
        {
            get
            {
                var config = Session.Instance?.config;
                return config == null ? BuildMode.Auto : config.Mode;
            }
        }

        // Reads the projection for building and for Check Missing Comps. MGP's reader whenever MGP is loaded, unless
        // Build_Mode is Vanilla.
        public static IProjectionReader Reader => Mode != BuildMode.Vanilla && MgpLoaded ? (IProjectionReader)ourMgpReader : ourVanillaReader;

        // Null when nothing can build: the M&M repairs only. Auto: MGP if loaded, else the vanilla projector in creative
        // (the ~2026-11-20 game hotfix made it refuse survival builds for the M&M). MGP and Vanilla force their builder.
        public static IBuilder Builder
        {
            get
            {
                switch (Mode)
                {
                    case BuildMode.MGP:
                        return MgpLoaded ? ourMgpBuilder : null;
                    case BuildMode.Vanilla:
                        if (MgpLoaded && !ourVanillaWithMgpLogged)
                        {
                            ourVanillaWithMgpLogged = true;
                            MyLog.Default.WriteLineAndConsole("M&M Build_Mode is Vanilla, but the Multigrid Projector plugin is loaded and takes over every projector build. Remove it to test the game's own build.");
                        }
                        return ourVanillaBuilder;
                    default:
                        if (MgpLoaded)
                            return ourMgpBuilder;
                        return MyAPIGateway.Session.CreativeMode ? ourVanillaBuilder : null;
                }
            }
        }

        public static bool Available => Builder != null;
    }

    // The Multigrid Projector plugin's view: every subgrid of the blueprint, with MGP's own build states.
    public class MgpProjectionReader : IProjectionReader
    {
        private static readonly BoundingBoxI UnlimitedBoundingBoxI = new BoundingBoxI(Vector3I.MinValue, Vector3I.MaxValue);
        private const int CollectBlockStateMask = (int)MultigridProjector.Api.BlockState.NotBuildable | (int)MultigridProjector.Api.BlockState.Buildable;

        private Dictionary<Vector3I, MultigridProjector.Api.BlockState> myBlockStatesScratchpad = new Dictionary<Vector3I, MultigridProjector.Api.BlockState>();

        private static MultigridProjector.Api.MultigridProjectorModAgent Agent => Logic.MGPAdapter.MgpAgent;

        private static MultigridProjector.Api.BlockState GetBlockState(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            if (!Agent.Available || !aBlock.myMGPBlockLocation.HasValue)
                return MultigridProjector.Api.BlockState.Unknown;

            return Agent.GetBlockState(aProjector.EntityId, aBlock.myMGPBlockLocation.Value.GridIndex, aBlock.myMGPBlockLocation.Value.Position);
        }

        public void CollectBlocks(IMyProjector aProjector, Queue<BlockToConstruct> someFoundBlocks)
        {
            myBlockStatesScratchpad.Clear();
            var subgridCount = Agent.GetSubgridCount(aProjector.EntityId);
            for (var subgridIndex = 0; subgridIndex < subgridCount; subgridIndex++)
            {
                var previewGrid = Agent.GetPreviewGrid(aProjector.EntityId, subgridIndex);
                if (previewGrid == null)
                    continue;

                if (!Agent.GetBlockStates(myBlockStatesScratchpad, aProjector.EntityId, subgridIndex, UnlimitedBoundingBoxI, CollectBlockStateMask))
                    continue;

                foreach (var state in myBlockStatesScratchpad)
                {
                    var block = previewGrid.GetCubeBlock(state.Key);
                    if (block == null)
                        continue;

                    var queued = new BlockToConstruct(block, ConstructType.Build, new MultigridProjector.Api.BlockLocation(subgridIndex, state.Key));
                    queued.myTouchesBuilt = state.Value == MultigridProjector.Api.BlockState.Buildable;
                    someFoundBlocks.Enqueue(queued);
                }

                myBlockStatesScratchpad.Clear();
            }
        }

        public bool CanBuild(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return GetBlockState(aProjector, aBlock) == MultigridProjector.Api.BlockState.Buildable;
        }

        public IMySlimBlock GetStartedBlock(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            if (GetBlockState(aProjector, aBlock) != MultigridProjector.Api.BlockState.BeingBuilt)
                return null;

            // The queued block is in the preview grid; the started one is on the built grid at the same position.
            IMyCubeGrid builtGrid = GetBuiltGrid(aProjector, aBlock);
            return builtGrid?.GetCubeBlock(aBlock.myMGPBlockLocation.Value.Position);
        }

        public bool IsFullyBuilt(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return GetBlockState(aProjector, aBlock) == MultigridProjector.Api.BlockState.FullyBuilt;
        }

        public bool ShouldChangeRepairToBuild(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            var blockState = GetBlockState(aProjector, aBlock);
            return blockState == MultigridProjector.Api.BlockState.Buildable || blockState == MultigridProjector.Api.BlockState.NotBuildable;
        }

        public IMyCubeGrid GetBuiltGrid(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            if (!aBlock.myMGPBlockLocation.HasValue)
                return null;
            return Agent.GetBuiltGrid(aProjector.EntityId, aBlock.myMGPBlockLocation.Value.GridIndex);
        }
    }

    // MGP builds through the projector's own Build call, which its patch takes over; builtBy carries the subgrid index.
    public class MgpBuilder : IBuilder
    {
        public void Build(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            long owner = aProjector.OwnerId;
            long builtBy = aBlock.myMGPBlockLocation.HasValue ? (long)aBlock.myMGPBlockLocation.Value.GridIndex : owner;
            aProjector.Build(aBlock.myBlock, owner, aProjector.EntityId, true, builtBy);
        }
    }

    // The game's projector alone: one projected grid. It does not turn a started build into a repair or drop a block
    // welded by hand; those wait in the queue, as before the seam.
    public class VanillaProjectionReader : IProjectionReader
    {
        // Set only while CollectBlocks runs, for the GetBlocks callback.
        private IMyProjector myCollectProjector;
        private Queue<BlockToConstruct> myCollectTarget;

        private bool AppendProjectedBlock(IMySlimBlock block)
        {
            BuildCheckResult canBuildResult = myCollectProjector.CanBuild(block, false);
            if (canBuildResult == BuildCheckResult.OK || canBuildResult == BuildCheckResult.NotConnected)
            {
                var queued = new BlockToConstruct(block, ConstructType.Build, null);
                queued.myTouchesBuilt = canBuildResult == BuildCheckResult.OK;
                myCollectTarget.Enqueue(queued);
            }
            return false;
        }

        public void CollectBlocks(IMyProjector aProjector, Queue<BlockToConstruct> someFoundBlocks)
        {
            if (!aProjector.IsProjecting || aProjector.ProjectedGrid == null)
                return;

            myCollectProjector = aProjector;
            myCollectTarget = someFoundBlocks;
            aProjector.ProjectedGrid.GetBlocks(null, AppendProjectedBlock);
            myCollectProjector = null;
            myCollectTarget = null;
        }

        public bool CanBuild(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return aProjector.CanBuild(aBlock.myBlock, true) == BuildCheckResult.OK;
        }

        public IMySlimBlock GetStartedBlock(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return null;
        }

        public bool IsFullyBuilt(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return false;
        }

        public bool ShouldChangeRepairToBuild(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return false;
        }

        public IMyCubeGrid GetBuiltGrid(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            return aProjector.CubeGrid;
        }
    }

    // The game's projector Build with the projector as builder. Since the ~2026-11-20 hotfix the game refuses it in survival
    // (it wants a character or ship welder holding the first component); it still works in creative.
    public class VanillaBuilder : IBuilder
    {
        public void Build(IMyProjector aProjector, BlockToConstruct aBlock)
        {
            long owner = aProjector.OwnerId;
            aProjector.Build(aBlock.myBlock, owner, aProjector.EntityId, true, owner);
        }
    }
}
