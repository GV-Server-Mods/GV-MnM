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
        // While building, blocks passed over for parts get another look this often.
        private int myRetrySeconds;
        public string myWaitSummary;
        // The component cargo is most short of ("Steel Plate x340"), for the message to the owner and the status line.
        public string myWaitNeed;
        private bool myWaitNoticeSent;
        private Dictionary<MyDefinitionId, int> myWaitComponents = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        private Dictionary<MyDefinitionId, int> myWaitNeeded = new Dictionary<MyDefinitionId, int>(MyDefinitionId.Comparer);
        private List<KeyValuePair<MyDefinitionId, int>> myWaitSorted = new List<KeyValuePair<MyDefinitionId, int>>();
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
        // Builds the game refused for a block or PCU limit, listed apart from the failures.
        public int myOverLimitBuilds;
        // Kept for the one log line written when a job ends.
        private int myBuiltCount;
        private int myRepairedCount;
        // Blocks done before the latest collect, so the total on the panel keeps them after a split or merge.
        private int myDoneBeforeCollect;

        public int DoneCount { get { return myBuiltCount + myRepairedCount; } }
        public int TotalCount { get { return myDoneBeforeCollect + (myBlockSource != null ? myBlockSource.TotalBlocks : 0); } }

        // Seconds left in the job: the queue, the block being worked on and the start delay.
        public int EtaSeconds
        {
            get { return myBlockSource == null ? 0 : (int)Math.Ceiling(myBlockSource.QueueSeconds + Math.Max(0f, myTimeLeft)); }
        }
        private FailReasonType myLastProblem;
        public RepairErrors myStoppedBy;

        // One second of a running job. Server only.
        public void RunJobSecond()
        {
            myStepsLeft = 0;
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
                if (myWaitSeconds >= MnMSession.Instance.config.waitForComponents)
                {
                    EndJob(RepairErrors.Missing_Components);
                    return;
                }
                if (myWaitSeconds % WaitRecheckSeconds != 0 && !myBlockSource.IsSearching)
                    return;
                myBlockSource.RetryPassedOver();
            }
            else if (++myRetrySeconds >= WaitRecheckSeconds)
            {
                myRetrySeconds = 0;
                myBlockSource.RetryPassedOver();
            }

            // This second's steps run on the ticks that follow, a few per tick, as the session's budget allows (RunSteps).
            myStepsLeft = MnMSession.Instance.config.zeroTimeBlocksPerPass;
            myStepsPerTick = (myStepsLeft + 59) / 60;
            myDamagedLeft = myLogic.DamagedPerSecond;
            SyncBuildTimer();
        }

        // Server, each tick while a job runs: the next slice of a collect, so no tick scans a whole grid.
        public void RunCollect()
        {
            if (myBlockSource == null || !myBlockSource.IsCollecting || IsPaused || IsLockedOut || IsAdminPaused)
                return;

            if (myBlockSource.CollectStep())
                mySkippedDlcText = myBlockSource.SkippedDlcText;
        }

        // Before the first collect of the job has finished.
        public bool IsStarting { get { return myBlockSource == null || (myBlockSource.IsCollecting && TotalCount == 0); } }

        // Steps left this second (Zero_Construction_Time_Blocks_Per_Pass a second) and the most one tick takes.
        private int myStepsLeft;
        private int myStepsPerTick;
        // Damaged blocks left this second (Logic.DamagedPerSecond); a block with a build time keeps its own pace.
        private int myDamagedLeft;
        // A build or repair costs this much of the work budget; a block looked at in the search costs 1.
        public const int FinishCost = 10;

        // Server, each tick: works on the job with up to aBudget of the session's work budget. Returns what it spent; a
        // finished block may take it past aBudget.
        public int RunSteps(int aBudget)
        {
            if (myStepsLeft <= 0 || !myHasRunConstructionInit || !myCanConstruct || myBlockSource == null || IsPaused || IsLockedOut || IsAdminPaused || myBlockSource.IsCollecting)
                return 0;

            int spent = 0;
            int stepsThisTick = Math.Min(myStepsLeft, myStepsPerTick);
            while (stepsThisTick > 0 && myTimeLeft <= 0 && spent < aBudget)
            {
                if (myActiveBlock == null)
                {
                    if (!myBlockSource.IsSearching)
                        myActiveBlockSlot.Reset();
                    int left = aBudget - spent;
                    SearchResult found = myBlockSource.GetActiveBlock(myInventoryHelper, myActiveBlockSlot, ref left);
                    spent = aBudget - left;

                    // The budget ran out part way through the queue: the search goes on next tick.
                    if (found == SearchResult.Busy)
                        break;

                    if (found == SearchResult.Found)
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
                        if (!NothingToDo(found, aBudget, ref spent))
                            myStepsLeft = 0;
                        break;
                    }
                }

                stepsThisTick--;
                myStepsLeft--;
                if (myTimeLeft > 0)
                    break;

                // The block stays active and is finished first next second.
                if (IsDamagedOnly(myActiveBlock))
                {
                    if (myDamagedLeft <= 0)
                    {
                        myStepsLeft = 0;
                        break;
                    }
                    myDamagedLeft--;
                }

                FinishActiveBlock();
                spent += FinishCost;
            }

            SyncBuildTimer();
            myWorkThisSecond += spent;
            return spent;
        }

        // A repair with no build time: damage and dents. A destroyed or ground-down block has a build time and keeps it.
        public static bool IsDamagedOnly(ActiveBlock aBlock)
        {
            return aBlock.myBuildTime <= 0f && aBlock.myBlockToConstruct.myConstructType == ConstructType.Repair;
        }

        // /mnm pauses every job with one session flag (MnMSession.AdminPaused).
        public bool IsAdminPaused { get { return MnMSession.Instance != null && MnMSession.Instance.AdminPaused; } }

        // Work spent a tick on average over the last second, for /mnm list.
        public float WorkPerTick { get; private set; }
        private int myWorkThisSecond;

        public void RollWork()
        {
            WorkPerTick = myWorkThisSecond / 60f;
            myWorkThisSecond = 0;
        }

        // The search found nothing to do now. Returns true when the job still has steps this second (the dent sweep).
        private bool NothingToDo(SearchResult found, int aBudget, ref int spent)
        {
            // MGP may still have been scanning when the job collected (restart, pause): look once more.
            if (found == SearchResult.Completed && myBlockSource.IsBuilding && !myCollectedAgainAtEnd)
            {
                myCollectedAgainAtEnd = true;
                RebuildQueue(false);
                return false;
            }

            if (found == SearchResult.Completed)
            {
                // Before reporting Completed, reset dents made after the repair list was made, from the work budget.
                if (myBlockSource.IsRepairing)
                {
                    int left = aBudget - spent;
                    bool swept = myBlockSource.SweepDents(ref left);
                    spent = aBudget - left;
                    if (!swept)
                        return true;
                }

                EndJob(RepairErrors.Completed);
                return false;
            }

            // Nothing left can be done now (components short, or blocks hang off one that is): wait.
            if (MnMSession.Instance.config.waitForComponents <= 0)
            {
                EndJob(RepairErrors.Missing_Components);
                return false;
            }
            if (myWaitSeconds < 0)
            {
                myWaitSeconds = 0;
                myWaitLogged = null;
            }
            UpdateWaitSummary();
            if (!myWaitNoticeSent)
            {
                myWaitNoticeSent = true;
                TellOwner(myWaitNeed != null ? $"waiting for {myWaitNeed}" : "waiting, some blocks can't be built yet");
            }
            return false;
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

            if (target.myLastFailReason == FailReasonType.OverLimit)
            {
                myOverLimitBuilds++;
                myBlockSource.SetAsideOverLimit(target);
                NoteRefusedBuild();
                return;
            }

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

        private const int UpdateWarningRefusals = 2;
        // Refusals with no limit to explain them, while nothing has built in this job.
        private int myUnexplainedRefusals;

        // The cell was free and the part in cargo, so with the world's block limits off only the game itself can refuse.
        private void NoteRefusedBuild()
        {
            if (myBuiltCount > 0 || MyAPIGateway.Session.SessionSettings.BlockLimitsEnabled != MyBlockLimitsEnabledEnum.NONE)
                return;

            if (++myUnexplainedRefusals < UpdateWarningRefusals || MnMSession.Instance.UpdateWarningLogged)
                return;

            MnMSession.Instance.UpdateWarningLogged = true;
            string mgp = Logic.MGPAdapter.Available ? Logic.MGPAdapter.MgpAgent.Version : "none";
            MyLog.Default.WriteLineAndConsole($"M&M WARNING: {myUnexplainedRefusals} builds refused in a row (game {MyAPIGateway.Session.Version}, Build_Mode {MnMSession.Instance.config.buildMode}, MGP {mgp}). A game update may have changed building.");
        }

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
            TellOwner(EndText(result));
            ConstructionReset();

            // Activate lights up again at once rather than at the next 100-tick check.
            myCanConstruct = CanConstruct();
            UpdateStartState();
        }

        private string EndText(RepairErrors result)
        {
            if (result == RepairErrors.Completed)
            {
                if (myFailedBuilds + myFailedRepairs > 0)
                    return "stopped: " + FailedBlocksText();

                var done = new List<string>();
                if (myBuiltCount > 0)
                    done.Add($"built {myBuiltCount}");
                if (myRepairedCount > 0)
                    done.Add($"repaired {myRepairedCount}");
                if (myOverLimitBuilds > 0)
                    done.Add($"{myOverLimitBuilds} over a block or PCU limit");
                return done.Count == 0 ? "finished, nothing needed doing" : $"finished ({string.Join(", ", done)})";
            }

            if (result == RepairErrors.Missing_Components)
                return myWaitNeed != null ? $"stopped: ran out of components, still needs {myWaitNeed}" : "stopped: ran out of components";

            return "stopped: " + StoppedText(result);
        }

        // One chat line to the projector's owner if they are online and Notify_Owner is on.
        private void TellOwner(string state)
        {
            if (!MnMSession.Instance.config.NotifyOwner)
                return;

            ulong steamId = Comms.OnlineSteamId(Projector.OwnerId);
            if (steamId != 0)
                Comms.ChatToPlayer(steamId, $"M&M on {Projector.CubeGrid.CustomName}: {state}");
        }

        public string FailedBlocksText()
        {
            string built = myFailedBuilds == 1 ? "1 block" : $"{myFailedBuilds} blocks";
            string repaired = myFailedRepairs == 1 ? "1 block" : $"{myFailedRepairs} blocks";

            if (myFailedRepairs == 0)
                return $"{built} could not be built";
            if (myFailedBuilds == 0)
                return $"{repaired} could not be repaired";
            return $"{built} could not be built, {repaired} could not be repaired";
        }

        public static string StoppedText(RepairErrors reason)
        {
            switch (reason)
            {
                case RepairErrors.Projector_Needs_Owner:
                    return "the projector or its grid has no owner";
                case RepairErrors.Not_Majority_Owner_Of_Grid:
                    return "the projector's owner no longer leads this grid";
                case RepairErrors.Speed_Must_Be_Under_2_m_s:
                    return "the grid moved faster than 2 m/s";
                case RepairErrors.Projector_Not_Working:
                    return $"the projector was not working for {TimeSpan.FromSeconds(MnMSession.Instance.config.waitForComponents)}";
                default:
                    return reason.ToString().Replace('_', ' ');
            }
        }

        // A split or merge (a damaged piece breaking off, a ship docking) changes what the job covers: collect again.
        private void RebuildQueue(bool newBlueprint)
        {
            myGridChanged = false;
            ConstructionCallbackRegistration(true);

            // Time already spent on the dropped block counts toward the next one.
            if (myActiveBlock != null)
                myTimeLeft = Math.Min(0f, myTimeLeft - myActiveBlock.myBuildTime);
            myActiveBlock = null;

            if (newBlueprint)
            {
                if (MnMSession.Instance.config.LogJobs)
                    MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' has a new blueprint, collecting again: built {myBuiltCount}, repaired {myRepairedCount}, dropped {myFailedBuilds + myFailedRepairs} so far");
                myFailedBuilds = 0;
                myFailedRepairs = 0;
                myOverLimitBuilds = 0;
                myUnexplainedRefusals = 0;
                myBlockSource.ForgetOverLimit();
                myBuiltCount = 0;
                myRepairedCount = 0;
                myLastProblem = FailReasonType.None;
                myWaitSeconds = -1;
                myWaitSummary = null;
            }

            myDoneBeforeCollect = DoneCount;
            myBlockSource.StartCollect();
            NoteProjection();
            SyncBuildTimer();
        }

        // The game makes a new projected grid for a new blueprint and each time the projector works again.
        private IMyCubeGrid myCollectedProjection;
        private bool myProjectionKnown;
        private bool myCollectedAgainAtEnd;

        private void NoteProjection()
        {
            myCollectedProjection = Projector.ProjectedGrid;
            if (myCollectedProjection != null)
                myProjectionKnown = true;
        }

        private void WatchProjection()
        {
            IMyCubeGrid projection = Projector.ProjectedGrid;
            if (projection == myCollectedProjection)
                return;

            RebuildQueue(projection != null && myProjectionKnown);
        }

        public bool IsPaused { get; private set; }
        public int myPauseSeconds;

        // Frozen (concealed) seconds don't count, so a concealed station keeps its job.
        public void PausedSecond(bool counts)
        {
            myStepsLeft = 0;
            if (!IsPaused)
            {
                IsPaused = true;
                myPauseSeconds = 0;
            }

            if (!counts)
                return;

            myPauseSeconds++;
            if (myPauseSeconds >= MnMSession.Instance.config.waitForComponents)
                Stop(RepairErrors.Projector_Not_Working);
        }

        // Unlike a pause, the lockout does not collect again afterwards: damage taken after Activate needs a new Activate.
        public bool IsLockedOut { get; private set; }
        public int LockoutSeconds { get; private set; }

        public void LockOut(int seconds)
        {
            myStepsLeft = 0;
            IsLockedOut = true;
            LockoutSeconds = seconds;
        }

        public void ClearLockout()
        {
            IsLockedOut = false;
        }

        // No new start delay; the projector made a new projected grid while it was off, so collect again.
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

        // What the job waits for, shown on the panel: the component cargo is most short of with the blocks that need it, then
        // up to two more. The log line also gives what cargo holds against what the remaining blocks still need, so a short
        // count is not read as the whole need (a turret 7 plates short with 233 in cargo read as "needs 7").
        private void UpdateWaitSummary()
        {
            int blocks = myBlockSource.RemainingBlocks;
            myWaitComponents.Clear();
            myWaitNeed = null;

            // Creative takes nothing from cargo, so only blocked blocks make it wait.
            if (!MyAPIGateway.Session.CreativeMode)
            {
                // What the search pass that found nothing counted, so the queue is not walked again here.
                myBlockSource.GetSearchNeeds(myWaitComponents);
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

            // The panel line stays short; with Log_Jobs on, the cargo and block figures go to the log, one line per change.
            bool log = MnMSession.Instance.config.LogJobs;
            string stillNeed = blocks == 1 ? "the block still needs" : "the blocks left still need";
            myWaitBuilder.Clear();
            myWaitLogBuilder.Clear();
            int shown = Math.Min(3, myWaitSorted.Count);
            for (int i = 0; i < myWaitSorted.Count; i++)
            {
                string name = InventoryHelper.ItemName(myWaitSorted[i].Key);
                int shortBy = myWaitSorted[i].Value;
                int needed;
                myWaitNeeded.TryGetValue(myWaitSorted[i].Key, out needed);

                if (i == 0)
                {
                    myWaitNeed = $"{name} x{shortBy}";
                    int needing = myBlockSource.SearchBlocksNeeding(myWaitSorted[0].Key);
                    myWaitBuilder.Append(needing == 1 ? "1 block needs " : needing + " blocks need ").Append(myWaitNeed);
                }
                else if (i < shown)
                    myWaitBuilder.Append("\n   Also short: ").Append(name).Append(" x").Append(shortBy);

                if (!log)
                    continue;
                if (i > 0)
                    myWaitLogBuilder.Append("; ");
                myWaitLogBuilder.Append("short ").Append(shortBy).Append(' ').Append(name)
                    .Append(" (cargo has ").Append(needed - shortBy).Append(", ").Append(stillNeed).Append(' ').Append(needed).Append(')');
            }
            if (myWaitSorted.Count > shown)
            {
                int more = myWaitSorted.Count - shown;
                myWaitBuilder.Append("\n   Short of ").Append(more).Append(more == 1 ? " more component" : " more components");
            }
            myWaitSummary = myWaitBuilder.ToString();
            if (!log)
                return;

            string logText = myWaitLogBuilder.ToString();
            if (logText != myWaitLogged)
            {
                myWaitLogged = logText;
                MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' waiting for components: {logText}");
            }
        }

        private void Boost()
        {
            if (settings.TokenTimer <= 0)
            {
                if (IsBoosted)
                {
                    IsBoosted = false;
                    if (myTimeLeft > 0)
                        myTimeLeft *= MnMSession.Instance.config.boostAmount;
                }
            }
            else
            {
                // Boost only shortens build time, so a damaged-only repair (slowed or not) doesn't spend it.
                if (myActiveBlock.IsValid() && !IsDamagedOnly(myActiveBlock))
                    settings.TokenTimer--;

                if (!IsBoosted)
                {
                    IsBoosted = true;
                    if (myTimeLeft > 0)
                        myTimeLeft /= MnMSession.Instance.config.boostAmount;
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
                    // The cell was free and the part in cargo, so a limit refused it.
                    target.myLastFailReason = FailReasonType.OverLimit;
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

                    BlockSource.GetMissingComponents(block, ConstructType.Repair, activeBlock.myMissingComponents);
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
            // RunJobSecond checked the start rules just before this.
            myCanConstruct = true;
            ConstructionCallbackRegistration(true);
            mySettingsAtConstructionTime = new Settings(settings);

            results = RepairErrors.None;
            myStoppedBy = RepairErrors.None;
            myFailedBuilds = 0;
            myFailedRepairs = 0;
            myOverLimitBuilds = 0;
            myUnexplainedRefusals = 0;
            myBuiltCount = 0;
            myRepairedCount = 0;
            myDoneBeforeCollect = 0;
            myLastProblem = FailReasonType.None;
            myWaitSummary = null;
            myWaitNeed = null;
            myWaitNoticeSent = false;

            // Build_Mode picks both for the whole job (BuildPath.cs). With no builder the job repairs only.
            myReader = BuildPath.Reader;
            myBuilder = BuildPath.Builder;
            myBlockSource = new BlockSource(myLogic, myReader);

            myBlockSource.StartCollect();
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
            myStepsLeft = 0;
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
            IsLockedOut = false;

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
            if (!MnMSession.Instance.config.LogJobs)
                return;

            string problem = myLastProblem == FailReasonType.None ? "" : $", last problem {myLastProblem}";
            MyLog.Default.WriteLineAndConsole($"M&M job on '{Projector.CubeGrid.CustomName}' ended {results}: built {myBuiltCount}, repaired {myRepairedCount}, dropped {myFailedBuilds + myFailedRepairs}, over a limit {myOverLimitBuilds}{problem}");
        }
    }
}
