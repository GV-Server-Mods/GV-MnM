using ProtoBuf;
using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using Sandbox.Definitions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using VRage;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace AutoRepair
{
    // The numbers are on the wire: add new types at the end.
    public enum DataType
    {
        Sync,
        RequestSettings,
        SendSettings,
        DetailInfo,
        RequestConfig,
        SendConfig,
        InventoryRemoval, // No longer sent: the server takes the boost item itself (BuyBoost).
        UpdateControlPanel,
        Colorblocks,
        SendToAssembler,
        BuyBoost,
        Notify,
        Chat,
        Admin
    }

    [ProtoContract]
    public class ObjectContainer
    {
        [ProtoMember(1)] public Settings settings;
        [ProtoMember(2)] public ulong steamId;
        [ProtoMember(3)] public long blockId;
        [ProtoMember(4)] public string text;
        [ProtoMember(5)] public Config config;
        [ProtoMember(6)] public MyFixedPoint amount;
        [ProtoMember(7)] public bool boolean;
        [ProtoMember(8)] public List<MissingComps> comps;
        [ProtoMember(9)] public string status;
    }

    [ProtoContract]
    public struct MissingComps
    {
        [ProtoMember(1)] public string item;
        [ProtoMember(2)] public int amount;
    }

    [ProtoContract]
    public class CommsPackage
    {
        [ProtoMember(1)]
        public DataType Type;

        [ProtoMember(2)]
        public byte[] Data;

        public CommsPackage()
        {
            Type = DataType.Sync;
            Data = new byte[0];
        }

        public CommsPackage(DataType type, ObjectContainer oc)
        {
            Type = type;
            Data = MyAPIGateway.Utilities.SerializeToBinary(oc);
        }
    }

    // The server decides: a client sends requests, and the server checks who sent each one (the secure handler gives the
    // sender) before it acts. Clients accept state only from the server.
    public static class Comms
    {
        private const ushort ChannelId = 6200;

        private static byte[] Pack(DataType type, ObjectContainer oc)
        {
            return MyAPIGateway.Utilities.SerializeToBinary(new CommsPackage(type, oc));
        }

        public static void SendCompsToAssembler(long assemblerId, Dictionary<MyDefinitionId, int> comps)
        {
            ObjectContainer oc = new ObjectContainer()
            {
                blockId = assemblerId,
                comps = new List<MissingComps>()
            };

            foreach (var comp in comps)
            {
                MissingComps missingComps = new MissingComps();
                missingComps.item = comp.Key.SubtypeName;
                missingComps.amount = comp.Value;
                oc.comps.Add(missingComps);
            }

            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.SendToAssembler, oc));
        }

        public static void ColorBlocksToServer(long blockId)
        {
            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.Colorblocks, new ObjectContainer() { blockId = blockId }));
        }

        // Tells the server this player has the M&M's terminal open, so it sends them the info text while they look.
        public static void SendControlPanelUpdate(long blockId)
        {
            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.UpdateControlPanel, new ObjectContainer() { blockId = blockId, boolean = true }));
        }

        // A terminal change: from the server it goes to every player, from a client it asks the server.
        public static void SyncSettings(Settings change)
        {
            byte[] data = Pack(DataType.Sync, new ObjectContainer() { settings = change });
            if (MyAPIGateway.Session.IsServer)
            {
                MyAPIGateway.Multiplayer.SendMessageToOthers(ChannelId, data);
                // Every setting the server changes goes through here: save it, and start or stop the M&M's updates.
                GetLogic(change._blockId ?? 0)?.OnSettingsChanged();
            }
            else
                MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, data);
        }

        public static void RequestConfig()
        {
            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.RequestConfig, new ObjectContainer()));
        }

        public static void SendConfig(Config config, ulong steamId)
        {
            MyAPIGateway.Multiplayer.SendMessageTo(ChannelId, Pack(DataType.SendConfig, new ObjectContainer() { config = config }), steamId);
        }

        public static void RequestSettings(long blockId)
        {
            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.RequestSettings, new ObjectContainer() { blockId = blockId }));
        }

        // Clients get the terminal fields only; the timers stay on the server.
        public static void SendSettings(Settings settings, long blockId, ulong steamId)
        {
            Settings copy = new Settings(settings);
            copy._buildTimer = null;
            copy._tokenTimer = null;
            MyAPIGateway.Multiplayer.SendMessageTo(ChannelId, Pack(DataType.SendSettings, new ObjectContainer() { settings = copy, blockId = blockId }), steamId);
        }

        public static byte[] PackDetailInfo(string text, string status, long blockId)
        {
            return Pack(DataType.DetailInfo, new ObjectContainer() { text = text, status = status, blockId = blockId });
        }

        public static void SendPacked(byte[] data, ulong steamId)
        {
            MyAPIGateway.Multiplayer.SendMessageTo(ChannelId, data, steamId);
        }

        // Asks the server to spend this many boost items from the projector's grid on boost time.
        public static void BuyBoost(long blockId, int amount)
        {
            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.BuyBoost, new ObjectContainer() { blockId = blockId, amount = amount }));
        }

        // A message for one player: green when something worked, red with the unable sound when it was refused.
        public static void NotifyPlayer(ulong steamId, string text, bool good)
        {
            if (steamId == 0)
                return;

            if (!MyAPIGateway.Utilities.IsDedicated && steamId == MyAPIGateway.Multiplayer.MyId)
            {
                ShowNotice(text, good);
                return;
            }

            MyAPIGateway.Multiplayer.SendMessageTo(ChannelId, Pack(DataType.Notify, new ObjectContainer() { text = text, boolean = good }), steamId);
        }

        // A line in one player's chat. The server cannot write to a client's chat itself, so the client's copy of the mod does.
        public static void ChatToPlayer(ulong steamId, string text)
        {
            if (!MyAPIGateway.Utilities.IsDedicated && steamId == MyAPIGateway.Multiplayer.MyId)
            {
                MyAPIGateway.Utilities.ShowMessage("Server", text);
                return;
            }

            MyAPIGateway.Multiplayer.SendMessageTo(ChannelId, Pack(DataType.Chat, new ObjectContainer() { text = text }), steamId);
        }

        // The text of a /mnm chat command, typed on this client.
        public static void SendAdminCommand(string text)
        {
            MyAPIGateway.Multiplayer.SendMessageToServer(ChannelId, Pack(DataType.Admin, new ObjectContainer() { text = text }));
        }

        private static List<IMyPlayer> ourPlayerScratch = new List<IMyPlayer>();

        // The Steam id of this identity's player if they are online, else 0.
        public static ulong OnlineSteamId(long identityId)
        {
            if (identityId == 0)
                return 0;

            ourPlayerScratch.Clear();
            MyAPIGateway.Players.GetPlayers(ourPlayerScratch);
            ulong found = 0;
            for (int i = 0; i < ourPlayerScratch.Count; i++)
            {
                if (ourPlayerScratch[i].IdentityId == identityId)
                {
                    found = ourPlayerScratch[i].SteamUserId;
                    break;
                }
            }
            ourPlayerScratch.Clear();
            return found;
        }

        private static void ShowNotice(string text, bool good)
        {
            if (good)
                MyAPIGateway.Utilities.ShowNotification(text, 5000, "Green");
            else
                Audio.PlayClip("RealHudUnable", text);
        }

        private static Logic GetLogic(long blockId)
        {
            IMyEntity entity;
            if (!MyAPIGateway.Entities.TryGetEntityById(blockId, out entity) || entity.GameLogic == null)
                return null;
            return entity.GameLogic.GetAs<Logic>();
        }

        public static void MessageHandler(ushort handlerId, byte[] data, ulong senderSteamId, bool fromServer)
        {
            DataType type = DataType.Sync;
            try
            {
                var package = MyAPIGateway.Utilities.SerializeFromBinary<CommsPackage>(data);
                if (package == null) return;
                type = package.Type;

                var packet = MyAPIGateway.Utilities.SerializeFromBinary<ObjectContainer>(package.Data);
                if (packet == null) return;

                if (MyAPIGateway.Session.IsServer)
                    HandleOnServer(type, packet, senderSteamId);
                else if (fromServer)
                    HandleOnClient(type, packet);
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M Comms exception on {type} from {senderSteamId}: {ex.Message}");
            }
        }

        // Requests from players. Every one is checked against the sender.
        private static void HandleOnServer(DataType type, ObjectContainer packet, ulong sender)
        {
            switch (type)
            {
                case DataType.Sync:
                {
                    if (packet.settings == null) return;
                    var logic = GetLogic(packet.settings._blockId ?? 0);
                    if (logic != null)
                        logic.ApplyClientChange(packet.settings, sender);
                    return;
                }

                case DataType.RequestSettings:
                {
                    var logic = GetLogic(packet.blockId);
                    if (logic == null || logic.settings == null) return;
                    SendSettings(logic.settings, packet.blockId, sender);
                    return;
                }

                case DataType.RequestConfig:
                    if (MnMSession.Instance.config != null)
                        SendConfig(MnMSession.Instance.config, sender);
                    return;

                case DataType.UpdateControlPanel:
                {
                    var logic = GetLogic(packet.blockId);
                    if (logic != null)
                        logic.AddViewer(sender);
                    return;
                }

                case DataType.BuyBoost:
                {
                    var logic = GetLogic(packet.blockId);
                    if (logic != null)
                        logic.BuyBoost(sender, packet.amount.ToIntSafe());
                    return;
                }

                case DataType.Colorblocks:
                {
                    IMyEntity entity;
                    if (!MyAPIGateway.Entities.TryGetEntityById(packet.blockId, out entity)) return;
                    MnMSession.Instance.StartColorJob(entity as IMyProjector, sender);
                    return;
                }

                case DataType.SendToAssembler:
                    QueueInAssembler(packet, sender);
                    return;

                case DataType.Admin:
                    MnMSession.Instance.RunAdminCommand(packet.text, sender);
                    return;
            }
        }

        // State from the server.
        private static void HandleOnClient(DataType type, ObjectContainer packet)
        {
            switch (type)
            {
                case DataType.Sync:
                {
                    if (packet.settings == null) return;
                    var logic = GetLogic(packet.settings._blockId ?? 0);
                    if (logic == null || logic.settings == null) return;
                    logic.settings.ApplyFromServer(packet.settings);
                    MnMSession.RefreshControls(logic.Projector);
                    return;
                }

                case DataType.SendSettings:
                {
                    var logic = GetLogic(packet.blockId);
                    if (logic == null || packet.settings == null) return;
                    logic.settings = packet.settings;
                    MnMSession.RefreshControls(logic.Projector);
                    return;
                }

                case DataType.DetailInfo:
                {
                    var logic = GetLogic(packet.blockId);
                    if (logic == null || (logic.myDetailInfo == packet.text && logic.myStatusLine == packet.status)) return;
                    logic.myDetailInfo = packet.text;
                    logic.myStatusLine = packet.status;
                    logic.Projector.RefreshCustomInfo();
                    MnMSession.RefreshControls(logic.Projector);
                    return;
                }

                case DataType.SendConfig:
                    if (packet.config == null) return;
                    packet.config.Clamp();
                    MnMSession.Instance.config = packet.config;
                    MnMSession.Instance.SetToken(packet.config.boostItem);
                    return;

                case DataType.Notify:
                    if (!string.IsNullOrEmpty(packet.text))
                        ShowNotice(packet.text, packet.boolean);
                    return;

                case DataType.Chat:
                    if (!string.IsNullOrEmpty(packet.text))
                        MyAPIGateway.Utilities.ShowMessage("Server", packet.text);
                    return;
            }
        }

        private static void QueueInAssembler(ObjectContainer packet, ulong sender)
        {
            IMyEntity entity;
            if (!MyAPIGateway.Entities.TryGetEntityById(packet.blockId, out entity)) return;

            IMyAssembler assembler = entity as IMyAssembler;
            if (assembler == null || packet.comps == null) return;

            long identity = MyAPIGateway.Players.TryGetIdentityId(sender);
            if (identity == 0 || !assembler.HasPlayerAccess(identity)) return;

            int queued = 0;
            foreach (var comp in packet.comps)
            {
                if (++queued > 100) break;
                if (comp.amount < 1 || comp.amount > 100000) continue;

                MyDefinitionId id = new MyDefinitionId(typeof(MyObjectBuilder_Component), comp.item);
                MyBlueprintDefinitionBase bluePrintDefBase = null;
                MyDefinitionManager.Static.TryGetBlueprintDefinitionByResultId(id, out bluePrintDefBase);
                if (bluePrintDefBase == null) continue;
                if (!assembler.CanUseBlueprint(bluePrintDefBase)) continue;

                assembler.AddQueueItem(bluePrintDefBase, (MyFixedPoint)comp.amount);
            }
        }
    }
}
