using ProtoBuf;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml.Serialization;
using VRage.Utils;

namespace AutoRepair
{
    // Reads every XML element as text so a wrong type or empty number does not abort the whole file,
    // and an absent element stays null (distinct from an empty tag like <ContainerTag></ContainerTag>).
    [XmlRoot("Config")]
    public class RawConfig
    {
        [XmlElement("Boost_Consumption_Item")] public string BoostItem;
        [XmlElement("Boost_Time_Increase_Amount_Seconds")] public string BoostTime;
        [XmlElement("Boost_Multiplier")] public string BoostAmount;
        [XmlElement("Base_Time_Multiplier")] public string BaseAmount;
        [XmlElement("Built_Percentage")] public string Built;
        [XmlElement("ContainerTag")] public string ContainerTag;
        [XmlElement("Zero_Construction_Time_Blocks_Per_Pass")] public string ZeroTimeBlocksPerPass;
        [XmlElement("Wait_For_Components_Seconds")] public string WaitForComponents;
        [XmlElement("Build_Mode")] public string BuildMode;
        [XmlElement("Notify_Owner")] public string NotifyOwner;
        [XmlElement("Work_Per_Tick")] public string WorkPerTick;
        [XmlElement("One_Active_Mnm_Per_Construct")] public string OneActivePerConstruct;
        [XmlElement("Combat_Lockout_Seconds")] public string CombatLockout;
        [XmlElement("Job_Cooldown_Seconds")] public string JobCooldown;
        [XmlElement("Log_Jobs")] public string LogJobs;
        // An array, not a List: XmlSerializer leaves an absent array null but makes an absent List empty.
        [XmlArray("Repair_Speeds")] [XmlArrayItem("Class")] public RepairSpeedLine[] RepairSpeeds;
    }

    // Kept as text, so a rewrite of Config.xml leaves the admin's lines as written.
    public class RepairSpeedLine
    {
        [XmlAttribute("Core")] public string Core;
        [XmlAttribute("Speed")] public string Speed;
    }

    [ProtoContract]
    public class Config
    {
        [ProtoIgnore] [XmlIgnore] public string Version = "1.00";
        [ProtoMember(1)] [XmlElement("Boost_Consumption_Item")] public string boostItem = "MyObjectBuilder_Component/ZoneChip";
        [ProtoMember(2)] [XmlElement("Boost_Time_Increase_Amount_Seconds")] public int boostTime = 600;
        [ProtoMember(3)] [XmlElement("Boost_Multiplier")] public float boostAmount = 1.5f;
        [ProtoMember(4)] [XmlElement("Base_Time_Multiplier")] public float baseAmount = 1.1f;
        [ProtoMember(5)] [XmlElement("Built_Percentage")] public float built = 0f;
        [ProtoMember(6)] [XmlElement("ContainerTag")] public string containerTag = "[mnm]";
        [ProtoMember(7)] [XmlElement("Zero_Construction_Time_Blocks_Per_Pass")] public int zeroTimeBlocksPerPass = 25;
        // How long a job with nothing it can do waits for components before it ends with Missing_Components. 0 ends at once.
        [ProtoMember(8)] [XmlElement("Wait_For_Components_Seconds")] public int waitForComponents = 1800;
        // Which builder places projected blocks: Auto, MGP or Vanilla (BuildPath.cs).
        [ProtoMember(9)] [XmlElement("Build_Mode")] public string buildMode = "Auto";
        // Whether the server chats the projector's owner when a job finishes, waits or stops. Kept as true or false text so the table's choice check covers it.
        [ProtoMember(10)] [XmlElement("Notify_Owner")] public string notifyOwner = "true";
        // The server's work budget per tick for all M&Ms together: 1 per queued block looked at, Job.FinishCost per block built or repaired.
        [ProtoMember(11)] [XmlElement("Work_Per_Tick")] public int workPerTick = 100;
        // A second M&M on a construct that already has a job running may not Activate. true or false text, like Notify_Owner.
        [ProtoMember(12)] [XmlElement("One_Active_Mnm_Per_Construct")] public string oneActivePerConstruct = "true";
        // No M&M work on a construct for this long after a player damages it; 0 is off.
        [ProtoMember(13)] [XmlElement("Combat_Lockout_Seconds")] public int combatLockoutSeconds = 60;
        // How long after a job ends before its construct may Activate again; 0 is none.
        [ProtoMember(14)] [XmlElement("Job_Cooldown_Seconds")] public float jobCooldownSeconds = 0f;
        // Server only: routine job lines in the server log, off so it isn't flooded. true or false text, like Notify_Owner.
        [ProtoIgnore] [XmlElement("Log_Jobs")] public string logJobs = "false";
        // Server only. XmlSerializer drops XML comments, so the example is a line M&M skips by name.
        [ProtoIgnore] [XmlArray("Repair_Speeds")] [XmlArrayItem("Class")]
        public List<RepairSpeedLine> repairSpeeds = new List<RepairSpeedLine> { new RepairSpeedLine { Core = ExampleCore, Speed = "1" } };
        public const string ExampleCore = "EXAMPLE_CoreBeaconSubtype";

        // From repairSpeeds: the classes slower than normal, and every Core name listed (for the typo check).
        [ProtoIgnore] [XmlIgnore] public Dictionary<string, float> SlowCores = new Dictionary<string, float>();
        [ProtoIgnore] [XmlIgnore] public List<string> TableCores = new List<string>();
        [ProtoIgnore] [XmlIgnore] public bool RepairSpeedsActive { get { return SlowCores.Count > 0; } }

        [ProtoIgnore] [XmlIgnore] public bool NotifyOwner { get { return notifyOwner != "false"; } }
        [ProtoIgnore] [XmlIgnore] public bool OneActivePerConstruct { get { return oneActivePerConstruct != "false"; } }
        [ProtoIgnore] [XmlIgnore] public bool LogJobs { get { return logJobs == "true"; } }

        // Build_Mode as read; Clamp leaves buildMode one of the enum's names.
        [ProtoIgnore] [XmlIgnore] public BuildMode Mode
        {
            get { return buildMode == "MGP" ? BuildMode.MGP : (buildMode == "Vanilla" ? BuildMode.Vanilla : BuildMode.Auto); }
        }

        private enum FieldKind { Int, Float, String }

        private sealed class FieldSpec
        {
            public readonly string XmlName;
            public readonly FieldKind Kind;
            public readonly float Min;
            public readonly float Max;
            public readonly int DefaultInt;
            public readonly float DefaultFloat;
            public readonly string DefaultString;
            // A string field limited to these names (any case); anything else becomes DefaultString.
            public string[] Choices;
            public readonly Func<RawConfig, string> GetRaw;
            public readonly Func<Config, int> GetInt;
            public readonly Action<Config, int> SetInt;
            public readonly Func<Config, float> GetFloat;
            public readonly Action<Config, float> SetFloat;
            public readonly Func<Config, string> GetString;
            public readonly Action<Config, string> SetString;

            public FieldSpec(string xmlName, FieldKind kind, float min, float max,
                int defaultInt, float defaultFloat, string defaultString,
                Func<RawConfig, string> getRaw,
                Func<Config, int> getInt, Action<Config, int> setInt,
                Func<Config, float> getFloat, Action<Config, float> setFloat,
                Func<Config, string> getString, Action<Config, string> setString)
            {
                XmlName = xmlName;
                Kind = kind;
                Min = min;
                Max = max;
                DefaultInt = defaultInt;
                DefaultFloat = defaultFloat;
                DefaultString = defaultString;
                GetRaw = getRaw;
                GetInt = getInt;
                SetInt = setInt;
                GetFloat = getFloat;
                SetFloat = setFloat;
                GetString = getString;
                SetString = setString;
            }
        }

        private static FieldSpec IntField(string name, int min, int max, int def,
            Func<RawConfig, string> getRaw, Func<Config, int> get, Action<Config, int> set)
        {
            return new FieldSpec(name, FieldKind.Int, min, max, def, 0f, null, getRaw, get, set, null, null, null, null);
        }

        private static FieldSpec FloatField(string name, float min, float max, float def,
            Func<RawConfig, string> getRaw, Func<Config, float> get, Action<Config, float> set)
        {
            return new FieldSpec(name, FieldKind.Float, min, max, 0, def, null, getRaw, null, null, get, set, null, null);
        }

        private static FieldSpec StringField(string name, string def,
            Func<RawConfig, string> getRaw, Func<Config, string> get, Action<Config, string> set)
        {
            return new FieldSpec(name, FieldKind.String, 0f, 0f, 0, 0f, def, getRaw, null, null, null, null, get, set);
        }

        private static FieldSpec ChoiceField(string name, string def, string[] choices,
            Func<RawConfig, string> getRaw, Func<Config, string> get, Action<Config, string> set)
        {
            FieldSpec spec = StringField(name, def, getRaw, get, set);
            spec.Choices = choices;
            return spec;
        }

        // Single source of truth for every Config.xml option: XML name, allowed range and default.
        private static readonly FieldSpec[] Fields = new FieldSpec[]
        {
            StringField("Boost_Consumption_Item", "MyObjectBuilder_Component/ZoneChip",
                r => r.BoostItem, c => c.boostItem, (c, v) => c.boostItem = v),
            IntField("Boost_Time_Increase_Amount_Seconds", 0, 86400, 600,
                r => r.BoostTime, c => c.boostTime, (c, v) => c.boostTime = v),
            FloatField("Boost_Multiplier", 1f, 100f, 1.5f,
                r => r.BoostAmount, c => c.boostAmount, (c, v) => c.boostAmount = v),
            FloatField("Base_Time_Multiplier", 0.01f, 100f, 1.1f,
                r => r.BaseAmount, c => c.baseAmount, (c, v) => c.baseAmount = v),
            FloatField("Built_Percentage", 0f, 1f, 0f,
                r => r.Built, c => c.built, (c, v) => c.built = v),
            StringField("ContainerTag", "[mnm]",
                r => r.ContainerTag, c => c.containerTag, (c, v) => c.containerTag = v),
            IntField("Zero_Construction_Time_Blocks_Per_Pass", 1, 100, 25,
                r => r.ZeroTimeBlocksPerPass, c => c.zeroTimeBlocksPerPass, (c, v) => c.zeroTimeBlocksPerPass = v),
            IntField("Wait_For_Components_Seconds", 0, 86400, 1800,
                r => r.WaitForComponents, c => c.waitForComponents, (c, v) => c.waitForComponents = v),
            ChoiceField("Build_Mode", "Auto", new[] { "Auto", "MGP", "Vanilla" },
                r => r.BuildMode, c => c.buildMode, (c, v) => c.buildMode = v),
            ChoiceField("Notify_Owner", "true", new[] { "true", "false" },
                r => r.NotifyOwner, c => c.notifyOwner, (c, v) => c.notifyOwner = v),
            IntField("Work_Per_Tick", 20, 10000, 100,
                r => r.WorkPerTick, c => c.workPerTick, (c, v) => c.workPerTick = v),
            ChoiceField("One_Active_Mnm_Per_Construct", "true", new[] { "true", "false" },
                r => r.OneActivePerConstruct, c => c.oneActivePerConstruct, (c, v) => c.oneActivePerConstruct = v),
            IntField("Combat_Lockout_Seconds", 0, 86400, 60,
                r => r.CombatLockout, c => c.combatLockoutSeconds, (c, v) => c.combatLockoutSeconds = v),
            FloatField("Job_Cooldown_Seconds", 0f, 86400f, 0f,
                r => r.JobCooldown, c => c.jobCooldownSeconds, (c, v) => c.jobCooldownSeconds = v),
            ChoiceField("Log_Jobs", "false", new[] { "true", "false" },
                r => r.LogJobs, c => c.logJobs, (c, v) => c.logJobs = v),
        };

        public Config()
        {
        }

        // Keeps every value in its table range. Server passes log=true; clients pass false and stay silent.
        public void Clamp(bool log = false)
        {
            for (int i = 0; i < Fields.Length; i++)
            {
                FieldSpec spec = Fields[i];
                if (spec.Kind == FieldKind.Int)
                {
                    int val = spec.GetInt(this);
                    int min = (int)spec.Min;
                    int max = (int)spec.Max;
                    int clamped = val < min ? min : (val > max ? max : val);
                    if (clamped != val)
                    {
                        spec.SetInt(this, clamped);
                        if (log)
                            LogFix(spec.XmlName, val.ToString(CultureInfo.InvariantCulture), clamped.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (spec.Kind == FieldKind.Float)
                {
                    float val = spec.GetFloat(this);
                    float clamped;
                    if (float.IsNaN(val))
                        clamped = spec.DefaultFloat;
                    else if (val < spec.Min)
                        clamped = spec.Min;
                    else if (val > spec.Max)
                        clamped = spec.Max;
                    else
                        clamped = val;

                    if (float.IsNaN(val) || clamped != val)
                    {
                        spec.SetFloat(this, clamped);
                        if (log)
                            LogFix(spec.XmlName, val.ToString(CultureInfo.InvariantCulture), clamped.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else
                {
                    if (spec.GetString(this) == null)
                        spec.SetString(this, "");
                    if (spec.Choices != null)
                        ClampChoice(spec, log);
                }
            }
        }

        // Matches any case and writes the name as the table spells it; an unknown name becomes the default.
        private void ClampChoice(FieldSpec spec, bool log)
        {
            string val = spec.GetString(this);
            string trimmed = val.Trim();
            for (int i = 0; i < spec.Choices.Length; i++)
            {
                if (string.Equals(trimmed, spec.Choices[i], StringComparison.OrdinalIgnoreCase))
                {
                    if (val != spec.Choices[i])
                        spec.SetString(this, spec.Choices[i]);
                    return;
                }
            }

            spec.SetString(this, spec.DefaultString);
            if (log)
                LogFix(spec.XmlName, FormatRaw(val), spec.DefaultString);
        }

        private static void LogFix(string xmlName, string readValue, string usedValue)
        {
            MyLog.Default.WriteLineAndConsole($"M&M Config.xml: {xmlName} was {readValue}, using {usedValue}");
        }

        private void ApplyRaw(RawConfig raw, List<string> missing)
        {
            for (int i = 0; i < Fields.Length; i++)
            {
                FieldSpec spec = Fields[i];
                string rawVal = spec.GetRaw(raw);
                if (rawVal == null)
                {
                    missing.Add(spec.XmlName);
                    continue;
                }

                if (spec.Kind == FieldKind.Int)
                {
                    int parsed;
                    if (int.TryParse(rawVal.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed))
                        spec.SetInt(this, parsed);
                    else
                    {
                        spec.SetInt(this, spec.DefaultInt);
                        LogFix(spec.XmlName, FormatRaw(rawVal), spec.DefaultInt.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else if (spec.Kind == FieldKind.Float)
                {
                    float parsed;
                    if (float.TryParse(rawVal.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                        spec.SetFloat(this, parsed);
                    else
                    {
                        spec.SetFloat(this, spec.DefaultFloat);
                        LogFix(spec.XmlName, FormatRaw(rawVal), spec.DefaultFloat.ToString(CultureInfo.InvariantCulture));
                    }
                }
                else
                {
                    spec.SetString(this, rawVal);
                }
            }

            // An empty table stays empty; only a missing one gets the example line.
            if (raw.RepairSpeeds == null)
                missing.Add("Repair_Speeds");
            else
                repairSpeeds = new List<RepairSpeedLine>(raw.RepairSpeeds);
        }

        // Server: reads repairSpeeds. Only slower is allowed: a Speed above 1, 0 or less, NaN or unreadable means 1.
        private void BuildRepairSpeeds()
        {
            SlowCores.Clear();
            TableCores.Clear();
            foreach (RepairSpeedLine line in repairSpeeds)
            {
                string core = line?.Core?.Trim();
                if (string.IsNullOrEmpty(core))
                {
                    MyLog.Default.WriteLineAndConsole("M&M Config.xml: a Repair_Speeds line has no Core, skipped");
                    continue;
                }
                if (string.Equals(core, ExampleCore, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (TableCores.Contains(core))
                {
                    MyLog.Default.WriteLineAndConsole($"M&M Config.xml: Repair_Speeds lists {core} twice, using the first");
                    continue;
                }
                TableCores.Add(core);

                string text = line.Speed ?? "";
                float speed;
                if (!float.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out speed)
                    || float.IsNaN(speed) || speed <= 0f || speed > 1f)
                {
                    LogFix($"Repair_Speeds {core} Speed", FormatRaw(text), "1");
                    continue;
                }
                if (speed < 1f)
                    SlowCores[core] = speed;
            }
        }

        public float RepairSpeedFor(string core)
        {
            float speed;
            return core != null && SlowCores.TryGetValue(core, out speed) ? speed : 1f;
        }

        // Server: one warning per Core name Ship Core has no class for. Returns false when Ship Core gave no answer.
        public bool CheckRepairSpeedCores()
        {
            // Every name must get an answer before any warning, so a retry never writes one twice.
            List<string> unknown = null;
            foreach (string core in TableCores)
            {
                bool? known = ShipCore.IsKnownCore(core);
                if (known == null)
                    return false;
                if (!known.Value)
                    (unknown ?? (unknown = new List<string>())).Add(core);
            }
            if (unknown != null)
                foreach (string core in unknown)
                    MyLog.Default.WriteLineAndConsole($"M&M Config.xml: Repair_Speeds Core {core} is not a Ship Core class in this world; check the core beacon subtype");
            return true;
        }

        private static string FormatRaw(string rawVal)
        {
            string trimmed = rawVal.Trim();
            return trimmed.Length == 0 ? "(empty)" : trimmed;
        }

        public static Config LoadConfig()
        {
            Config config = new Config();
            List<string> missing = new List<string>();
            bool writeFile = false;
            try
            {
                if (MyAPIGateway.Utilities.FileExistsInWorldStorage("Config.xml", typeof(Config)))
                {
                    string text;
                    using (var reader = MyAPIGateway.Utilities.ReadFileInWorldStorage("Config.xml", typeof(Config)))
                    {
                        text = reader.ReadToEnd();
                    }

                    RawConfig raw = MyAPIGateway.Utilities.SerializeFromXML<RawConfig>(text);
                    if (raw != null)
                        config.ApplyRaw(raw, missing);
                    else
                    {
                        for (int i = 0; i < Fields.Length; i++)
                            missing.Add(Fields[i].XmlName);
                        missing.Add("Repair_Speeds");
                    }

                    if (missing.Count > 0)
                    {
                        MyLog.Default.WriteLineAndConsole($"M&M Config.xml: missing option(s) {string.Join(", ", missing)}; added with defaults");
                        writeFile = true;
                    }
                }
                else
                {
                    writeFile = true;
                }
            }
            catch (Exception ex)
            {
                MyLog.Default.WriteLineAndConsole($"M&M Config.xml could not be read, using defaults: {ex.Message}");
                config = new Config();
                writeFile = false;
            }

            config.Clamp(true);
            config.BuildRepairSpeeds();
            if (writeFile)
            {
                try
                {
                    using (var writer = MyAPIGateway.Utilities.WriteFileInWorldStorage("Config.xml", typeof(Config)))
                    {
                        writer.Write(MyAPIGateway.Utilities.SerializeToXML<Config>(config));
                    }
                }
                catch (Exception ex)
                {
                    MyLog.Default.WriteLineAndConsole($"M&M Config.xml could not be written: {ex.Message}");
                }
            }

            MnMSession.Instance.SetToken(config.boostItem, true);
            return config;
        }
    }
}
