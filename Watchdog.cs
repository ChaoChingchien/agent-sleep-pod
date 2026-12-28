using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace AgentSleepPod
{
    /// <summary>
    /// Tiny crash watchdog: spawned by the pod as a sibling process that simply waits for the pod PID to exit.
    /// If the pod dies without restoring (killed / crash / OOM), the watchdog replays journal.json so no agent is left
    /// suspended or throttled forever. Normal graceful exit clears journal.json, so the watchdog becomes a no-op.
    /// </summary>
    public static class Watchdog
    {
        public static void Spawn()
        {
            try
            {
                string exe = Environment.ProcessPath;
                if (string.IsNullOrEmpty(exe)) return;
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    Arguments = "--watchdog " + Environment.ProcessId,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? ""
                };
                Process.Start(psi);
            }
            catch { }
        }

        public static int Run(string[] args)
        {
            int pid;
            if (args == null || args.Length < 2 || !int.TryParse(args[1], out pid)) return 2;
            try
            {
                var p = Process.GetProcessById(pid);
                p.WaitForExit();
            }
            catch { }
            // Give a graceful shutdown a moment to finish restoring and clear the journal itself.
            Thread.Sleep(800);
            return RecoverFromJournal();
        }

        public static int RecoverFromJournal()
        {
            int restored = 0;
            try
            {
                if (!File.Exists(ConfigStore.JournalPath)) return 0;
                List<JournalEntry> list = null;
                try { list = JsonSerializer.Deserialize<List<JournalEntry>>(File.ReadAllText(ConfigStore.JournalPath)); } catch { }
                if (list != null && list.Count > 0)
                {
                    var all = Native.Snapshot();
                    foreach (var e in list)
                    {
                        try
                        {
                            var p = all.FirstOrDefault(x => x.Pid == e.Pid);
                            if (p == null) continue;
                            if (e.Start > 0 && p.Start != e.Start) continue; // PID reused, skip
                            Native.ResumePid(p.Pid);
                            Native.ResumePid(p.Pid);
                            Native.SetEcoQos(p.Pid, false);
                            if (e.WsMin > 0 && e.WsMax > 0) Native.RestoreWS(p.Pid, e.WsMin, e.WsMax);
                            else Native.ClearWS(p.Pid);
                            if (e.OrigPrio > 0) Native.SetPrio(p.Pid, e.OrigPrio);
                            else Native.SetPrio(p.Pid, Native.NORMAL_PRIORITY);
                            restored++;
                        }
                        catch { }
                    }
                }
                try { File.Delete(ConfigStore.JournalPath); } catch { }
                try
                {
                    Directory.CreateDirectory(ConfigStore.DataDir);
                    File.AppendAllText(Path.Combine(ConfigStore.DataDir, "watchdog.log"),
                        DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " 休眠舱异常退出，看门狗已从恢复清单解救 " + restored + " 个进程\n");
                }
                catch { }
            }
            catch { }
            return 0;
        }
    }
}
