using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Text;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace AutoRepair
{
    // /mnm for admins: typed on a client, run on the server, answered to that player only.
    public partial class MnMSession
    {
        private const string AdminCommand = "/mnm";
        private const int AdminListMaxLines = 15;
        private const MyPromoteLevel AdminLevel = MyPromoteLevel.Admin;

        // Server: set by /mnm pause. Not saved, so a restart resumes every job.
        public bool AdminPaused { get; private set; }

        private bool adminChatHooked;
        private List<IMyIdentity> adminIdentityScratch = new List<IMyIdentity>();
        private StringBuilder adminLine = new StringBuilder();

        private void HookAdminChat()
        {
            if (MyAPIGateway.Utilities.IsDedicated)
                return;

            adminChatHooked = true;
            MyAPIGateway.Utilities.MessageEntered += OnMessageEntered;
        }

        private void UnhookAdminChat()
        {
            if (adminChatHooked && MyAPIGateway.Utilities != null)
                MyAPIGateway.Utilities.MessageEntered -= OnMessageEntered;
            adminChatHooked = false;
        }

        // Client: a chat message is read here, on the machine that typed it.
        private void OnMessageEntered(string messageText, ref bool sendToOthers)
        {
            if (messageText == null)
                return;

            string text = messageText.Trim();
            if (!text.Equals(AdminCommand, StringComparison.OrdinalIgnoreCase) && !text.StartsWith(AdminCommand + " ", StringComparison.OrdinalIgnoreCase))
                return;

            sendToOthers = false;
            if (MyAPIGateway.Session.IsServer)
                RunAdminCommand(text, MyAPIGateway.Multiplayer.MyId);
            else
                Comms.SendAdminCommand(text);
        }

        // Server: checks who sent it before it acts.
        public void RunAdminCommand(string text, ulong sender)
        {
            if (MyAPIGateway.Session.GetUserPromoteLevel(sender) < AdminLevel)
            {
                Comms.ChatToPlayer(sender, "/mnm is for admins");
                return;
            }

            string[] words = (text ?? "").Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            string sub = words.Length > 1 ? words[1].ToLowerInvariant() : "";
            switch (sub)
            {
                case "list":
                    ListJobs(sender);
                    return;

                case "pause":
                case "resume":
                    AdminPaused = sub == "pause";
                    MyLog.Default.WriteLineAndConsole($"M&M: {sender} used /mnm {sub}");
                    Comms.ChatToPlayer(sender, AdminPaused ? $"M&M: all jobs paused ({working.Count} running). /mnm resume restarts them" : $"M&M: all jobs resumed ({working.Count} running)");
                    return;

                default:
                    Comms.ChatToPlayer(sender, "M&M: /mnm list, /mnm pause or /mnm resume");
                    return;
            }
        }

        private void ListJobs(ulong sender)
        {
            Comms.ChatToPlayer(sender, $"M&M: {working.Count} running, work last tick {TickWork} of {config.workPerTick}{(AdminPaused ? ", paused by an admin" : "")}");

            adminIdentityScratch.Clear();
            MyAPIGateway.Players.GetAllIdentites(adminIdentityScratch);
            for (int i = 0; i < working.Count && i < AdminListMaxLines; i++)
            {
                Logic logic = working[i];
                adminLine.Clear();
                logic.AppendAdminLine(adminLine, OwnerName(logic.Projector.OwnerId));
                Comms.ChatToPlayer(sender, adminLine.ToString());
            }
            if (working.Count > AdminListMaxLines)
                Comms.ChatToPlayer(sender, $"... and {working.Count - AdminListMaxLines} more");
            adminIdentityScratch.Clear();
        }

        private string OwnerName(long identityId)
        {
            foreach (var identity in adminIdentityScratch)
            {
                if (identity.IdentityId == identityId)
                    return identity.DisplayName;
            }
            return "no owner";
        }
    }
}
