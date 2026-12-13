using ProtoBuf;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Serialization;
using VRage.Game;
using VRage.Utils;

namespace AutoRepair
{
    [ProtoContract]
    public class Config
    {
        [ProtoIgnore] [XmlIgnore] public string Version = "1.00";
        [ProtoMember(1)] [XmlElement("Boost_Consumption_Item")] public string boostItem = "MyObjectBuilder_Component/ZoneChip";
        [ProtoMember(2)] [XmlElement("Boost_Time_Increase_Amount_Seconds")] public int boostTime = 600;
        [ProtoMember(3)] [XmlElement("Boost_Multiplier")] public float boostAmount = 1.5f;
        [ProtoMember(4)] [XmlElement("Base_Time_Multiplier")] public float baseAmount = 1.1f;
        [ProtoMember(5)] [XmlElement("Built_Percentage")] public float built;
        [ProtoMember(6)] [XmlElement("ContainerTag")] public string containerTag = "[mnm]";
        [ProtoMember(7)] [XmlElement("Zero_Construction_Time_Blocks_Per_Pass")] public int zeroTimeBlocksPerPass = 25;
        // How long a job with nothing it can do waits for components before it ends with Missing_Components. 0 ends at once.
        [ProtoMember(8)] [XmlElement("Wait_For_Components_Seconds")] public int waitForComponents = 1800;

        public Config()
        {
        }

        // Keeps values that would break the timers or the build loop in a safe range.
        public void Clamp()
        {
            if (boostAmount < 0.1f) boostAmount = 1f;
            if (baseAmount < 0.01f) baseAmount = 0.01f;
            if (boostTime < 0) boostTime = 0;
            if (zeroTimeBlocksPerPass < 1) zeroTimeBlocksPerPass = 1;
            if (zeroTimeBlocksPerPass > 100) zeroTimeBlocksPerPass = 100;
            if (waitForComponents < 0) waitForComponents = 0;
            if (boostItem == null) boostItem = "";
        }

        public static Config LoadConfig()
        {
            Config config = new Config();
            try
            {
                if (MyAPIGateway.Utilities.FileExistsInWorldStorage("Config.xml", typeof(Config)))
                {
                    string text;
                    using (var reader = MyAPIGateway.Utilities.ReadFileInWorldStorage("Config.xml", typeof(Config)))
                    {
                        text = reader.ReadToEnd();
                    }
                    config = MyAPIGateway.Utilities.SerializeFromXML<Config>(text) ?? new Config();

                    // A file from an older version lacks the newer settings: write it back with them, values kept.
                    if (!text.Contains("Wait_For_Components_Seconds"))
                    {
                        using (var writer = MyAPIGateway.Utilities.WriteFileInWorldStorage("Config.xml", typeof(Config)))
                        {
                            writer.Write(MyAPIGateway.Utilities.SerializeToXML<Config>(config));
                        }
                    }
                }
                else
                {
                    using (var writer = MyAPIGateway.Utilities.WriteFileInWorldStorage("Config.xml", typeof(Config)))
                    {
                        writer.Write(MyAPIGateway.Utilities.SerializeToXML<Config>(config));
                    }
                }
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M Config.xml could not be read, using defaults: {ex}");
                config = new Config();
            }

            config.Clamp();
            Session.Instance.SetToken(config.boostItem);
            return config;
        }
    }
}
