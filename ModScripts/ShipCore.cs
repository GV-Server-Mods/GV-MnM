using ProtoBuf;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using VRage;
using VRage.Game.ModAPI;
using VRage.Utils;

namespace AutoRepair
{
    // The one field M&M reads of Ship Core's ShipCoreData (its ApiData.cs, field 1); protobuf skips the rest.
    [ProtoContract]
    public class ShipCoreClass
    {
        [ProtoMember(1)] public string SubtypeId;
    }

    // Asks the Ship Core Framework (Workshop 3552595651) which class a grid is, for Repair_Speeds, and which blocks are
    // cores, for the queue order; server only.
    public static class ShipCore
    {
        private const long ServerApiId = 3217652398L;
        private const int ApiMajor = 4;
        private const int GetGridCoreMethod = 10;
        private const int GetCoreBySubtypeMethod = 11;
        private const int StatusSuccess = 0;

        private static readonly Action<object> ourHandler = OnApi;
        private static Func<object, object> ourGetGridCore;
        private static Func<object, object> ourGetCoreBySubtype;
        private static bool ourErrorLogged;
        // Each subtype is asked about once, because every answer copies a whole class.
        private static readonly Dictionary<string, bool> ourCoreSubtypes = new Dictionary<string, bool>();

        public static bool Available { get { return ourGetGridCore != null; } }
        // The table's Core names have been checked against Ship Core's classes (Config.CheckRepairSpeedCores).
        public static bool TableChecked;

        // Ship Core announces its API once, from its BeforeStart; every mod's LoadData runs before any BeforeStart.
        public static void Listen()
        {
            MyAPIGateway.Utilities.RegisterMessageHandler(ServerApiId, ourHandler);
        }

        public static void Stop()
        {
            MyAPIGateway.Utilities.UnregisterMessageHandler(ServerApiId, ourHandler);
            ourGetGridCore = null;
            ourGetCoreBySubtype = null;
            ourErrorLogged = false;
            TableChecked = false;
            ourCoreSubtypes.Clear();
        }

        private static void OnApi(object payload)
        {
            try
            {
                if (!(payload is MyTuple<int, int, Func<int, Func<object, object>>>))
                    return;

                var api = (MyTuple<int, int, Func<int, Func<object, object>>>)payload;
                int major = (api.Item1 >> 8) & 0xFF;
                if (major != ApiMajor)
                {
                    MyLog.Default.WriteLineAndConsole($"M&M: Ship Core API {major}.{api.Item1 & 0xFF} is not version {ApiMajor}; Repair_Speeds and core order are off");
                    return;
                }

                ourGetGridCore = api.Item3(GetGridCoreMethod);
                ourGetCoreBySubtype = api.Item3(GetCoreBySubtypeMethod);
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M: Ship Core API not usable, Repair_Speeds and core order are off: {ex.Message}");
                ourGetGridCore = null;
            }
        }

        // The grid's core subtype (the no-core profile's without a core); null when Ship Core can't answer yet.
        public static string GridCore(long gridId)
        {
            ShipCoreClass found = Ask(ourGetGridCore, gridId);
            if (found == null)
                return null;

            if (!TableChecked)
                TableChecked = MnMSession.Instance.config.CheckRepairSpeedCores();
            return found.SubtypeId;
        }

        // Ship Core answers an unknown subtype with its no-core profile (ModConfig.GetShipCoreByTypeId).
        public static bool? IsKnownCore(string subtype)
        {
            ShipCoreClass found = Ask(ourGetCoreBySubtype, subtype);
            if (found == null)
                return null;
            return found.SubtypeId == subtype;
        }

        // Ship Core's own test: a block with an on/off switch whose subtype is a core's.
        public static bool IsCore(IMySlimBlock aBlock)
        {
            if (!(aBlock.FatBlock is Sandbox.ModAPI.IMyFunctionalBlock))
                return false;

            string subtype = aBlock.BlockDefinition.Id.SubtypeName;
            bool core;
            if (ourCoreSubtypes.TryGetValue(subtype, out core))
                return core;

            bool? known = IsKnownCore(subtype);
            if (known == null)
                return false;
            ourCoreSubtypes[subtype] = known.Value;
            return known.Value;
        }

        private static ShipCoreClass Ask(Func<object, object> method, object argument)
        {
            if (method == null)
                return null;

            try
            {
                object result = method(argument);
                if (!(result is MyTuple<int, object>))
                    return null;

                var reply = (MyTuple<int, object>)result;
                byte[] bytes = reply.Item2 as byte[];
                if (reply.Item1 != StatusSuccess || bytes == null)
                    return null;
                return MyAPIGateway.Utilities.SerializeFromBinary<ShipCoreClass>(bytes);
            }
            catch (Exception ex)
            {
                if (!ourErrorLogged)
                {
                    ourErrorLogged = true;
                    MyLog.Default.WriteLineAndConsole($"M&M: Ship Core query failed: {ex.Message}");
                }
                return null;
            }
        }
    }
}
