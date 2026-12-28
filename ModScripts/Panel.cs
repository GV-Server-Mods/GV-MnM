using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Text;

namespace AutoRepair
{
    // The M&M's info text: written on the server once a second and sent to the players who have its terminal open.
    public partial class Logic
    {
        // Players with this terminal open, by Steam id, and the frame of their last ping (MnMSession.PingViewedBlock).
        private Dictionary<ulong, int> myViewers = new Dictionary<ulong, int>();
        private List<ulong> myViewerScratch = new List<ulong>();
        private const int ViewerTimeoutFrames = 180;

        // The job state the panel shows (Job.cs).
        private bool myHasCompletedConstruction => myJob.myHasCompletedConstruction;
        private ActiveBlock myActiveBlock => myJob.myActiveBlock;
        private int myWaitSeconds => myJob.myWaitSeconds;
        private string myWaitSummary => myJob.myWaitSummary;
        private int myFailedBuilds => myJob.myFailedBuilds;
        private int myFailedRepairs => myJob.myFailedRepairs;
        private int myOverLimitBuilds => myJob.myOverLimitBuilds;
        private string mySkippedDlcText => myJob.mySkippedDlcText;

        private StringBuilder myDetailBuilder = new StringBuilder();
        private StringBuilder myStatusBuilder = new StringBuilder();
        public string myDetailInfo;
        // The short status under the Activate/Stop switch, sent with the info text.
        public string myStatusLine;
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
                    MnMSession.RefreshControls(Projector);
                SendDetailToViewers();
            }
        }

        private void SetDetailInfo(string text = null)
        {
            myDetailBuilder.Clear();
            myStatusBuilder.Clear();

            myDetailBuilder.AppendLine("\n M&M Info");

            if (settings.TokenTimer > 0)
                myDetailBuilder.AppendLine($" Boost remaining: {TimeSpan.FromSeconds(settings.TokenTimer)}");
            if (RepairSpeed < 1f)
                // Kept within 1..99 so a slowed M&M never reads 0% or 100%.
                myDetailBuilder.AppendLine($" Repair speed: {Math.Max(1, Math.Min(99, (int)(RepairSpeed * 100f + 0.5f)))}%");

            // The status line under the Activate/Stop switch says the same as these lines, in fewer words.
            string status = null;
            if (settings.Activated && myJob.IsAdminPaused)
            {
                myDetailBuilder.AppendLine("Status: Paused by an admin");
                status = "Paused by an admin";
            }
            else if (settings.Activated && myJob.IsPaused)
            {
                int left = Math.Max(0, MnMSession.Instance.config.waitForComponents - myJob.myPauseSeconds);
                myDetailBuilder.AppendLine("Status: Paused: projector not working");
                myDetailBuilder.AppendLine($"   Stops in {TimeSpan.FromSeconds(left)} unless it works again");
                status = "Paused: projector not working";
            }
            else if (!Projector.IsWorking)
            {
                myDetailBuilder.AppendLine("Status: Projector not working");
                status = "Projector not working";
            }
            else if (settings.Activated && myJob.IsLockedOut)
            {
                myDetailBuilder.AppendLine("Status: Paused: grid under attack");
                myDetailBuilder.AppendLine($"   Work resumes in {myJob.LockoutSeconds} s");
                status = $"Paused: grid under attack, resumes in {myJob.LockoutSeconds} s";
            }
            else if (settings.Activated && myJob.IsStarting)
            {
                myDetailBuilder.AppendLine("Status: Starting ...");
                status = "Starting ...";
            }
            else if (settings.Activated && !myHasCompletedConstruction)
            {
                myDetailBuilder.AppendLine("Status: Constructing");
                string progress = AppendProgress();

                string waiting = null;
                if (myWaitSeconds >= 0)
                {
                    int left = Math.Max(0, MnMSession.Instance.config.waitForComponents - myWaitSeconds);
                    myDetailBuilder.AppendLine(string.IsNullOrEmpty(myWaitSummary) ? "Waiting for components" : $"Waiting: {myWaitSummary}");
                    myDetailBuilder.AppendLine($"   Stops in {TimeSpan.FromSeconds(left)} unless it arrives");
                    waiting = myJob.myWaitNeed != null ? $"Waiting for {myJob.myWaitNeed}" : "Waiting for components";
                }
                else
                {
                    myDetailBuilder.AppendLine($"   ETA: {TimeSpan.FromSeconds(myJob.EtaSeconds)}");
                    if (myActiveBlock != null && myActiveBlock.IsValid())
                        myDetailBuilder.AppendLine($"Block: {myActiveBlock.myBlockToConstruct.myBlock.BlockDefinition.DisplayNameText}");
                    else
                    {
                        myDetailBuilder.AppendLine("Searching ...");
                        if (progress == null)
                            waiting = "Searching ...";
                    }
                }

                if (waiting != null)
                    myStatusBuilder.Append(waiting);
                if (progress != null)
                    myStatusBuilder.Append(waiting != null ? "\n" : "").Append(progress);
                if (myStatusBuilder.Length == 0)
                    myStatusBuilder.Append("Working ...");
            }
            else if (!settings.Activated && results == RepairErrors.None && myRule == StartState.Ready)
            {
                myDetailBuilder.AppendLine("Status: Ready To Start");
                status = "Ready To Start";
            }
            else
            {
                myDetailBuilder.AppendLine("Status: Idle");
                status = "Idle";
            }

            if (!settings.Activated && myRule != StartState.Ready)
            {
                myDetailBuilder.AppendLine($"   {RuleText()}");
                status = RuleText();
            }

            if (settings.AllowBuild && !BuildPathAvailable)
                myDetailBuilder.AppendLine(settings.AllowRepairs
                    ? "Building needs the Multigrid Projector plugin. Repairing only."
                    : "Building needs the Multigrid Projector plugin.");

            bool failed = myFailedBuilds + myFailedRepairs > 0;
            string tag = MnMSession.Instance.config.containerTag;
            string result = null;
            if (results == RepairErrors.No_Containers)
                result = string.IsNullOrEmpty(tag)
                    ? "Job Result: No containers on this grid"
                    : $"Job Result: No containers tagged {tag}. Add {tag} to a container's name.";
            else if (results == RepairErrors.Completed && failed)
                result = $"Job Result: Stopped: {myJob.FailedBlocksText()}";
            else if (results != RepairErrors.None && results == myJob.myStoppedBy)
                result = $"Job Result: Stopped: {Job.StoppedText(results)}";
            else if (results != RepairErrors.None && results != RepairErrors.Building_Needs_MGP)
            {
                result = $"Job Result:{results}";
                if (results == RepairErrors.Missing_Components && !string.IsNullOrEmpty(myWaitSummary))
                    result += $"\n   {myWaitSummary}";
                if (results == RepairErrors.Missing_Components && failed)
                    result += $"\n   Stopped: {myJob.FailedBlocksText()}";
            }

            if (result != null)
            {
                myDetailBuilder.AppendLine("   " + result);
                // Only a job that has ended is "the result"; while a job runs the status line shows the job.
                if (!settings.Activated && myRule == StartState.Ready && Projector.IsWorking)
                    status = result;
            }
            else if (!settings.Activated && myRule == StartState.Ready && Projector.IsWorking && results == RepairErrors.Building_Needs_MGP)
                status = "Building needs the Multigrid Projector plugin";

            if (!string.IsNullOrEmpty(mySkippedDlcText))
                myDetailBuilder.AppendLine($"   {mySkippedDlcText}");

            if (myOverLimitBuilds > 0)
                myDetailBuilder.AppendLine(myOverLimitBuilds == 1
                    ? "   1 block is over a block or PCU limit"
                    : $"   {myOverLimitBuilds} blocks are over a block or PCU limit");

            if (!string.IsNullOrEmpty(text))
                myDetailBuilder.AppendLine(text);

            if (status != null)
                myStatusBuilder.Append(status);
            myStatusLine = myStatusBuilder.ToString();
            DetailInfo = myDetailBuilder.ToString();
        }

        // Server: this M&M's line in /mnm list.
        public void AppendAdminLine(StringBuilder line, string owner)
        {
            string state;
            if (myJob.IsAdminPaused)
                state = "paused by an admin";
            else if (myJob.IsPaused)
                state = "paused, projector not working";
            else if (myJob.IsLockedOut)
                state = "paused, grid under attack";
            else if (myJob.IsStarting)
                state = "starting";
            else if (myWaitSeconds >= 0)
                state = "waiting for components";
            else
                state = "working";

            int left = Math.Max(0, myJob.TotalCount - myJob.DoneCount);
            line.Append(owner).Append(", ").Append(Projector.CubeGrid.CustomName).Append(": ").Append(state)
                .Append(", ").Append(left).Append(" blocks left, work ").Append(myJob.WorkPerTick.ToString("0.0")).Append(" a tick");
        }

        // Writes the panel's progress line and returns the status line's wording of it ("120 of 150 built (80%)"), or null.
        private string AppendProgress()
        {
            int total = myJob.TotalCount;
            if (total <= 0)
                return null;

            int done = Math.Min(myJob.DoneCount, total);
            int percent = done * 100 / total;
            string verb = myBlockSource.IsBuilding ? (myBlockSource.IsRepairing ? "Done" : "Built") : "Repaired";
            myDetailBuilder.AppendLine($"   {verb} {done} of {total} ({percent}%)");
            return $"{done} of {total} {verb.ToLowerInvariant()} ({percent}%)";
        }

        private void CustomInfo(IMyTerminalBlock block, StringBuilder builder)
        {
            //builder.Clear();
            builder.Append(DetailInfo);
        }

        // Server: a player has the terminal open. A new viewer gets the current text at once.
        public void AddViewer(ulong steamId)
        {
            RefreshIdle();
            bool isNew = !myViewers.ContainsKey(steamId);
            myViewers[steamId] = MyAPIGateway.Session.GameplayFrameCounter;
            if (isNew && myDetailInfo != null)
                Comms.SendPacked(Comms.PackDetailInfo(myDetailInfo, myStatusLine, Projector.EntityId), steamId);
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

            byte[] data = Comms.PackDetailInfo(myDetailInfo, myStatusLine, Projector.EntityId);
            foreach (var viewer in myViewers)
                Comms.SendPacked(data, viewer.Key);
        }
    }
}
