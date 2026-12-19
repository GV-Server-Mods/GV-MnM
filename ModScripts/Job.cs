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
    // One M&M's job, on the server: the queue, the timers, the wait for components and the loop that builds and
    // repairs. Logic owns it and keeps the block's lifecycle, settings and start state.
    public class Job
    {
        private readonly Logic myLogic;

        public Job(Logic aLogic)
        {
            myLogic = aLogic;
        }

        // What the job uses of its block.
        private Settings settings => myLogic.settings;
        private IMyProjector Projector => myLogic.Projector;
        private InventoryHelper myInventoryHelper => myLogic.myInventoryHelper;
        private RepairErrors results { get { return myLogic.results; } set { myLogic.results = value; } }
        private bool myCanConstruct { get { return myLogic.myCanConstruct; } set { myLogic.myCanConstruct = value; } }
        private bool CanConstruct() { return myLogic.CanConstruct(); }
        private void UpdateStartState() { myLogic.UpdateStartState(); }

        public bool IsBoosted { get; private set; }
        // Seconds left on the start delay or the current block; below zero, time carried to the next block.
        private float myTimeLeft;
        private bool myGridChanged;

        // Job waiting for components: seconds waited, or -1 when not waiting.
        public int myWaitSeconds = -1;
        private const int WaitRecheckSeconds = 5;
        public string myWaitSummary;
        private Dictionary<string, int> myWaitComponents = new Dictionary<string, int>();
        private Dictionary<string, int> myWaitNeeded = new Dictionary<string, int>();
        private List<KeyValuePair<string, int>> myWaitSorted = new List<KeyValuePair<string, int>>();
        private StringBuilder myWaitBuilder = new StringBuilder();
        private StringBuilder myWaitLogBuilder = new StringBuilder();
        private string myWaitLogged;
        public string mySkippedDlcText;
        private IMyCubeGrid mySubscribedGrid;

        private bool myHasRunConstructionInit;
        public bool myHasCompletedConstruction;
        private Settings mySettingsAtConstructionTime;
        public IBlockSource myBlockSource;
        // How this job reads the projection and places blocks; myBuilder is null when it may only repair.
        private IProjectionReader myReader;
        private IBuilder myBuilder;
        // The block being worked on (myActiveBlockSlot, reused for every search), or null.
        public ActiveBlock myActiveBlock;
        private ActiveBlock myActiveBlockSlot = new ActiveBlock();

        // Blocks dropped after failing twice in the current job.
        public int myFailedBuilds;
        public int myFailedRepairs;
        // Kept for the one log line written when a job ends.
        private int myBuiltCount;
        private int myRepairedCount;
        private FailReasonType myLastProblem;
        private const int DentSweepBlocksPerPass = 500;
        // What stopped the last job mid-way (Stop), or None.
        public RepairErrors myStoppedBy;

        // One second of a running job. Server only.
        public void RunJobSecond()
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
                RebuildQueue(false);

            if (myBlockSource.IsBuilding)
                WatchProjection();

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
                        myCollectedAgainAtEnd = false;
                        myTimeLeft += myActiveBlock.myBuildTime;
                    }
                    else
                    {
                        // Nothing to work on: no time is banked while waiting.
                        myTimeLeft = 0;

                        // A projection that was not ready when the job collected (MGP still scanning after a restart or a
                        // pause) would end the job as Completed with nothing built: collect once more before ending.
                        if (found == RepairErrors.Completed && myBlockSource.IsBuilding && !myCollectedAgainAtEnd)
                        {
                            myCollectedAgainAtEnd = true;
                            RebuildQueue(false);
                            return;
                        }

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

        // A running job ended by a change around it (the grid moved, its ownership changed): the panel says so in plain words.
        public void Stop(RepairErrors reason)
        {
            EndJob(reason);
            myStoppedBy = reason;
        }

        private void EndJob(RepairErrors result)
        {
            myStoppedBy = RepairErrors.None;
            results = result;
            LogJobEnd();
            ConstructionReset();

            // Activate lights up again at once rather than at the next 100-tick check.
            myCanConstruct = CanConstruct();
            UpdateStartState();
        }

        // Collect again: after a split or merge (a damaged piece breaking off, a ship docking), a pause, or a projection that
        // changed. The time already spent on the active block counts toward the next one, and a start delay still running
        // keeps running. A new blueprint is a new job: its counters start again.
        private void RebuildQueue(bool newBlueprint)
        {
            myGridChanged = false;
            ConstructionCallbackRegistration(true);

            if (myActiveBlock != null)
                myTimeLeft = Math.Min(0f, myTimeLeft - myActiveBlock.myBuildTime);
            myActiveBlock = null;

            if (newBlueprint)
            {
                MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' has a new blueprint, collecting again: built {myBuiltCount}, repaired {myRepairedCount}, dropped {myFailedBuilds + myFailedRepairs} so far");
                myFailedBuilds = 0;
                myFailedRepairs = 0;
                myBuiltCount = 0;
                myRepairedCount = 0;
                myLastProblem = FailReasonType.None;
                myWaitSeconds = -1;
                myWaitSummary = null;
            }

            myBlockSource.CollectBlocks();
            mySkippedDlcText = myBlockSource.SkippedDlcText;
            NoteProjection();
            SyncBuildTimer();
        }

        // The projected grid the queue was collected from. The game makes a new one for a new blueprint and each time the
        // projector starts working again, and drops it when the projection is removed. Unknown after a pause (or a collect
        // with no projection yet): the next projection seen is the same blueprint coming back.
        private IMyCubeGrid myCollectedProjection;
        private bool myProjectionKnown;
        private bool myCollectedAgainAtEnd;

        private void NoteProjection()
        {
            myCollectedProjection = Projector.ProjectedGrid;
            if (myCollectedProjection != null)
                myProjectionKnown = true;
        }

        // C4: a blueprint loaded or removed while the job runs. Checked once a second; a reference compare.
        private void WatchProjection()
        {
            IMyCubeGrid projection = Projector.ProjectedGrid;
            if (projection == myCollectedProjection)
                return;

            RebuildQueue(projection != null && myProjectionKnown);
        }

        // Paused while the projector is not working (power, damage, switched off, or Concealment switching it off) or its grid
        // is frozen (concealed). Nothing runs: the block timer, the start delay, the wait and the boost all hold.
        public bool IsPaused { get; private set; }
        public int myPauseSeconds;

        // One second of a pause. Seconds while the grid is frozen don't count: a concealed station keeps its job. A pause
        // longer than Wait_For_Components_Seconds ends the job.
        public void PausedSecond(bool counts)
        {
            if (!IsPaused)
            {
                IsPaused = true;
                myPauseSeconds = 0;
            }

            if (!counts)
                return;

            myPauseSeconds++;
            if (myPauseSeconds >= Session.Instance.config.waitForComponents)
                Stop(RepairErrors.Projector_Not_Working);
        }

        // Working again: carry on where it stopped, with no new start delay. The projection was made again, so the queue is
        // collected again on this pass.
        public void Resume()
        {
            if (!IsPaused)
                return;

            IsPaused = false;
            if (myHasRunConstructionInit)
            {
                myGridChanged = true;
                myProjectionKnown = false;
            }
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
                if (target.myConstructType != ConstructType.Build || projected.IsDestroyed || myBuilder == null || !myReader.CanBuild(Projector, target))
                {
                    target.myLastFailReason = FailReasonType.Blocked;
                    return false;
                }

                IMyCubeGrid builtGrid = myReader.GetBuiltGrid(Projector, target);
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

                myBuilder.Build(Projector, target);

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
                    List<long> owners = Projector.CubeGrid.BigOwners;
                    long owner = owners != null && owners.Count > 0 && owners[0] != 0 ? owners[0] : Projector.OwnerId;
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
            // The start rules passed just before this (RunJobSecond); mid-job only Logic's 100-tick check ends the job.
            myCanConstruct = true;
            ConstructionCallbackRegistration(true);
            mySettingsAtConstructionTime = new Settings(settings);

            results = RepairErrors.None;
            myStoppedBy = RepairErrors.None;
            myFailedBuilds = 0;
            myFailedRepairs = 0;
            myBuiltCount = 0;
            myRepairedCount = 0;
            myLastProblem = FailReasonType.None;
            myWaitSummary = null;

            // Build_Mode picks both for the whole job (BuildPath.cs). With no builder the job repairs only.
            myReader = BuildPath.Reader;
            myBuilder = BuildPath.Builder;
            myBlockSource = new BlockSource(myLogic, myReader);

            myBlockSource.CollectBlocks();
            mySkippedDlcText = myBlockSource.SkippedDlcText;
            myProjectionKnown = false;
            NoteProjection();

            myHasRunConstructionInit = true;


            // This is to prevent people from using a timer block to rapidly turn on and off the MnM to build blocks faster.
            myTimeLeft = Logic.ourConstructionDelaySeconds;
            SyncBuildTimer();
        }

        public void ConstructionReset(bool doResetActivated = true)
        {
            myCanConstruct = false;
            myHasRunConstructionInit = false;
            myLogic.myBuiltRatio = 0;
            myHasCompletedConstruction = false;

            myActiveBlock = null;
            myBlockSource = null;
            myTimeLeft = 0;
            SyncBuildTimer();

            myWaitSeconds = -1;
            myGridChanged = false;
            myCollectedProjection = null;
            myProjectionKnown = false;
            myCollectedAgainAtEnd = false;
            IsPaused = false;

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

        // The saved timer is whole seconds; the job runs on myTimeLeft. Neither leaves the server.
        private void SyncBuildTimer()
        {
            settings.BuildTimer = myTimeLeft > 0 ? (int)Math.Ceiling(myTimeLeft) : 0;
        }

        public void ConstructionCallbackRegistration( bool attach )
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

        // One short line per job instead of a stack trace per block.
        private void LogJobEnd()
        {
            string problem = myLastProblem == FailReasonType.None ? "" : $", last problem {myLastProblem}";
            MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' ended {results}: built {myBuiltCount}, repaired {myRepairedCount}, dropped {myFailedBuilds + myFailedRepairs}{problem}");
        }
    }
}
