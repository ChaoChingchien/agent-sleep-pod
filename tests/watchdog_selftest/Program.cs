using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using AgentSleepPod;

class SelfTest
{
    static int Main()
    {
        var self = Process.GetCurrentProcess();
        int pid = self.Id;
        long start = self.StartTime.ToUniversalTime().Ticks;
        Native.SetPrio(pid, Native.BELOW_NORMAL);
        int before = (int)Native.GetPrio(pid);

        Directory.CreateDirectory(ConfigStore.DataDir);
        var entry = new[] { new JournalEntry { Pid = pid, Start = start, OrigPrio = (uint)Native.NORMAL_PRIORITY, Frozen = true, EcoQos = true, WsLimited = true, WsMin = 0, WsMax = 0, GroupKey = "SelfTest" } };
        File.WriteAllText(ConfigStore.JournalPath, JsonSerializer.Serialize(entry));

        int rc = Watchdog.RecoverFromJournal();
        int after = (int)Native.GetPrio(pid);
        bool journalGone = !File.Exists(ConfigStore.JournalPath);
        string log = File.Exists(Path.Combine(ConfigStore.DataDir, "watchdog.log")) ? File.ReadAllText(Path.Combine(ConfigStore.DataDir, "watchdog.log")) : "";
        bool logOk = log.Contains("解救 1 个进程");

        Console.WriteLine(JsonSerializer.Serialize(new { rc, before, after, journalGone, logOk, log = log.Trim() }));
        return (rc == 0 && before == (int)Native.BELOW_NORMAL && after == (int)Native.NORMAL_PRIORITY && journalGone && logOk) ? 0 : 1;
    }
}
