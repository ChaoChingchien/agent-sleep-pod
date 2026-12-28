using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace AgentSleepPod
{
    public class FamilyRule
    {
        public bool Managed { get; set; } = true;
        public string Mode { get; set; } = "Global"; // Global / EcoQos / Eco / Frozen
    }

    public class AppConfig
    {
        public bool AutoHostEnabled { get; set; } = true;
        public bool AutoWakeOnForeground { get; set; } = true;
        public bool AutoReleaseOnBusyCpu { get; set; } = true;
        public int IdleMinutes { get; set; } = 3;
        public int MemCapMb { get; set; } = 256;
        public int CpuQuotaPct { get; set; } = 3;
        public string DefaultAutoMode { get; set; } = "EcoQos"; // EcoQos / Eco / Frozen
        public bool StartWithWindows { get; set; } = true;
        public int TaskWakeLeaseSec { get; set; } = 120; // control plane: lease granted when an inbound task wakes an agent
        public Dictionary<string, FamilyRule> Families { get; set; } = new Dictionary<string, FamilyRule>();
        public Dictionary<string, bool> BatchManaged { get; set; } = new Dictionary<string, bool>();
    }

    // ---- Control plane policy (policy.json) ----
    public class AgentPolicy
    {
        public bool AcceptTasks { get; set; } = true;       // target may receive queued tasks
        public bool AllowWake { get; set; } = true;         // target may be woken / leased
        public bool AllowDeepFreeze { get; set; } = true;   // target may enter Frozen (suspend) mode
        public bool AllowWakeOthers { get; set; } = false;  // actor agent may wake/task other agents (default deny)
        public int MaxLeaseSec { get; set; } = 300;         // per-wake lease ceiling
        public int WakePerMinute { get; set; } = 4;         // wake budget per minute (protect sleep stability)
        public int TasksPerMinute { get; set; } = 30;       // task intake budget per minute
    }

    public class PolicyConfig
    {
        public int GlobalMaxLeaseSec { get; set; } = 300;
        public int GlobalWakePerMinute { get; set; } = 30;
        public int MaxPendingTasksPerAgent { get; set; } = 200;
        public int DefaultTaskTtlHours { get; set; } = 24;
        public int MaxPayloadChars { get; set; } = 16000;
        // Non-local actors must come from a process inside the Agent they claim to be.
        // Local (user) callers are trusted: they already own the same user account as the pod.
        public bool VerifyAgentCaller { get; set; } = true;
        public Dictionary<string, AgentPolicy> Agents { get; set; } = new Dictionary<string, AgentPolicy>();
    }

    public class InboxTask
    {
        public string Id { get; set; } = "";
        public string Agent { get; set; } = "";
        public string Payload { get; set; } = "";
        public string Source { get; set; } = "local";
        public DateTime CreatedAt { get; set; }
        public DateTime ExpiresAt { get; set; }
        public bool Acked { get; set; }
        public DateTime? AckedAt { get; set; }
    }

    public class FamilyDef
    {
        public string Key;
        public string Label;
        public string Sub;
        public string[] Roots;
        public string Badge;
        public bool ProtectUi; // WorkBuddy main app
        public string DefaultMode; // null = Global
        public bool DefaultManaged;
    }

    public static class ConfigStore
    {
        // DataDir can be redirected (tests / portable profiles) via AGENTSLEEPPOD_DATA.
        public static readonly string DataDir = ResolveDataDir();
        // Instance suffix isolates mutex / pipe / watchdog when running a test instance.
        public static readonly string InstanceSuffix = (Environment.GetEnvironmentVariable("AGENTSLEEPPOD_INSTANCE") ?? "").Trim();
        public static string ConfigPath { get { return Path.Combine(DataDir, "config.json"); } }
        public static string JournalPath { get { return Path.Combine(DataDir, "journal.json"); } }

        private static string ResolveDataDir()
        {
            string env = Environment.GetEnvironmentVariable("AGENTSLEEPPOD_DATA");
            if (!string.IsNullOrWhiteSpace(env)) return env;
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AgentSleepPod");
        }

        public static AppConfig Load()
        {
            try
            {
                if (File.Exists(ConfigPath))
                {
                    var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath));
                    if (cfg != null) return cfg;
                }
            }
            catch { }
            return new AppConfig();
        }

        public static void Save(AppConfig cfg)
        {
            try
            {
                Directory.CreateDirectory(DataDir);
                string tmp = ConfigPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, new JsonSerializerOptions { WriteIndented = true }));
                File.Move(tmp, ConfigPath, true);
            }
            catch { }
        }
    }

    public class JournalEntry
    {
        public int Pid { get; set; }
        public long Start { get; set; }
        public uint OrigPrio { get; set; }
        public bool Frozen { get; set; }
        public bool EcoQos { get; set; }
        public bool WsLimited { get; set; }
        public long WsMin { get; set; }
        public long WsMax { get; set; }
        public string GroupKey { get; set; } = "";
    }
}
