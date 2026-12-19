using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Text;

namespace AutoRepair
{
    // The M&M's info text: written on the server once a second and sent to the players who have its terminal open.
    public partial class Logic
    {
        // Players with this terminal open, by Steam id, and the frame of their last ping (Session.PingViewedBlock).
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

                if (settings.Activated && myJob.IsPaused)
                {
                    int left = Math.Max(0, Session.Instance.config.waitForComponents - myJob.myPauseSeconds);
                    myDetailBuilder.AppendLine("Status: Paused: projector not working");
                    myDetailBuilder.AppendLine($"   Stops in {TimeSpan.FromSeconds(left)} unless it works again");
                }
                else if (!Projector.IsWorking)
                    myDetailBuilder.AppendLine("Status: Projector not working");
                else if (settings.Activated && myBlockSource == null)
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
                else if (results != RepairErrors.None && results == myJob.myStoppedBy)
                    myDetailBuilder.AppendLine($"   Job Result: {StoppedText(results)}");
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

                if (myOverLimitBuilds > 0)
                    myDetailBuilder.AppendLine(myOverLimitBuilds == 1
                        ? "   1 block is over a block or PCU limit"
                        : $"   {myOverLimitBuilds} blocks are over a block or PCU limit");
            }

            if (!string.IsNullOrEmpty(text))
                myDetailBuilder.AppendLine(text);

            DetailInfo = myDetailBuilder.ToString();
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

        private static string StoppedText(RepairErrors reason)
        {
            switch (reason)
            {
                case RepairErrors.Projector_Needs_Owner:
                    return "Stopped: the projector or its grid has no owner";
                case RepairErrors.Not_Majority_Owner_Of_Grid:
                    return "Stopped: the projector's owner no longer leads this grid";
                case RepairErrors.Speed_Must_Be_Under_2_m_s:
                    return "Stopped: the grid moved faster than 2 m/s";
                case RepairErrors.Projector_Not_Working:
                    return $"Stopped: the projector was not working for {TimeSpan.FromSeconds(Session.Instance.config.waitForComponents)}";
                default:
                    return $"Stopped: {reason.ToString().Replace('_', ' ')}";
            }
        }

        private void CustomInfo(IMyTerminalBlock block, StringBuilder builder)
        {
            //builder.Clear();
            builder.Append(DetailInfo);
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
    }
}
