using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AgentSleepPod;

/// <summary>
/// In-process self-test for the control plane (no window, no pipe, no real agents touched).
/// Covers: expired-task pending accounting, policy set/persist/reload, caller identity verification,
/// process-tree matching, audit fields. Runs against a throwaway data dir.
/// </summary>
class SelfTest
{
    private static int _pass, _fail;
    private static readonly List<string> _failed = new List<string>();

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond) _pass++;
        else { _fail++; _failed.Add(name); }
        Console.WriteLine((cond ? "PASS " : "FAIL ") + name + (cond || string.IsNullOrEmpty(detail) ? "" : " :: " + detail));
    }

    private static JsonElement Root(string json) { using (var d = JsonDocument.Parse(json)) return d.RootElement.Clone(); }
    private static JsonElement Data(string json) { return Root(json).GetProperty("data"); }
    private static string Code(string json) { JsonElement c; return Root(json).TryGetProperty("code", out c) ? c.GetString() : ""; }
    private static bool IsOk(string json) { JsonElement o; return Root(json).TryGetProperty("ok", out o) && o.ValueKind == JsonValueKind.True; }
    private static string Err(string json) { JsonElement e; return Root(json).TryGetProperty("error", out e) ? e.GetString() : ""; }
    private static string DataStr(JsonElement d, string name)
    {
        JsonElement v;
        if (d.ValueKind == JsonValueKind.Object && d.TryGetProperty(name, out v))
            return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
        return "";
    }

    private static string TaskJson(string id, string agent, DateTime now, double expiresInHours, bool acked, double? ackedHoursAgo = null)
    {
        var o = new Dictionary<string, object>
        {
            ["Id"] = id,
            ["Agent"] = agent,
            ["Payload"] = "payload of " + id,
            ["Source"] = "selftest",
            ["CreatedAt"] = now.AddHours(-1),
            ["ExpiresAt"] = now.AddHours(expiresInHours),
            ["Acked"] = acked
        };
        if (ackedHoursAgo.HasValue) o["AckedAt"] = now.AddHours(-ackedHoursAgo.Value);
        return JsonSerializer.Serialize(o);
    }

    static int Main()
    {
        // Throwaway data dir; must be set before ConfigStore.DataDir is first touched.
        // Path.GetTempPath() can be redirected to a restricted folder in some hosts, so default next to the binaries.
        string tmp = Environment.GetEnvironmentVariable("SELFTEST_DATA")
            ?? Path.Combine(AppContext.BaseDirectory, ".selftest_data_" + Guid.NewGuid().ToString("N").Substring(0, 8));
        Directory.CreateDirectory(tmp);
        Environment.SetEnvironmentVariable("AGENTSLEEPPOD_DATA", tmp);
        Environment.SetEnvironmentVariable("AGENTSLEEPPOD_INSTANCE", "cptest");
        Environment.SetEnvironmentVariable("AGENTSLEEPPOD_NO_AUTOSTART", "1");

        var now = DateTime.UtcNow;
        // Fixture: 2 stale records (>24h, must be pruned), 1 expired 30m ago (not pending, kept),
        // 1 expiring in 8s (pending now, expires during the test), 1 long-lived pending, 1 acked, 1 other agent.
        string tasksPath = Path.Combine(tmp, "tasks.json");
        string tasksJson = "[" + string.Join(",", new[]
        {
            TaskJson("expired-30m", "Kimi", now, -0.5, false),
            TaskJson("soon", "Kimi", now, 8.0 / 3600.0, false),
            TaskJson("active-long", "Kimi", now, 2, false),
            TaskJson("acked-recent", "Kimi", now, 2, true, 0.1),
            TaskJson("old-expired-25h", "Kimi", now, -25, false),
            TaskJson("old-acked-25h", "Kimi", now, -26, true, 25.5),
            TaskJson("other-agent", "Muse", now, 1, false)
        }) + "]";
        File.WriteAllText(tasksPath, tasksJson);

        ControlPlane.Init(() => { }, (t, m) => { }, () => { });

        // ---------- 1. expired-task pending accounting ----------
        Check("pending excludes already-expired and acked tasks", ControlPlane.PendingCount("Kimi") == 2, "got " + ControlPlane.PendingCount("Kimi"));
        Check("pending counts other agent separately", ControlPlane.PendingCount("Muse") == 1, "got " + ControlPlane.PendingCount("Muse"));
        Check("pending unknown agent is 0", ControlPlane.PendingCount("Nobody") == 0 && ControlPlane.PendingCount("") == 0);

        ControlPlane.RefreshPendingIfDue();
        string afterPrune = File.ReadAllText(tasksPath);
        Check("refresh prunes >24h expired records", !afterPrune.Contains("old-expired-25h"));
        Check("refresh prunes >24h acked records", !afterPrune.Contains("old-acked-25h"));
        Check("refresh keeps still-relevant records", afterPrune.Contains("active-long") && afterPrune.Contains("expired-30m") && afterPrune.Contains("other-agent"));
        Check("pending unchanged right after prune", ControlPlane.PendingCount("Kimi") == 2, "got " + ControlPlane.PendingCount("Kimi"));

        // Wait for `soon` to expire, and past the 5s refresh throttle.
        Thread.Sleep(8700);
        ControlPlane.RefreshPendingIfDue();
        Check("expired-unacked task stops blocking after refresh", ControlPlane.PendingCount("Kimi") == 1, "got " + ControlPlane.PendingCount("Kimi"));
        Check("expired-unacked task not hard-deleted before 24h", File.ReadAllText(tasksPath).Contains("soon"));

        // ---------- 2. policy show / set / persist ----------
        string r = ControlPlane.Dispatch("{\"cmd\":\"policy.show\",\"actor\":\"local\"}");
        JsonElement d = Data(r);
        Check("policy.show exposes verifyAgentCaller default true", IsOk(r) && DataStr(d, "verifyAgentCaller") == "true" && DataStr(d, "globalMaxLeaseSec") == "300", r);

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"set\":{\"verifyAgentCaller\":false,\"globalMaxLeaseSec\":240}}");
        d = Data(r);
        Check("policy.set global ok", IsOk(r) && DataStr(d, "scope") == "global", r);
        string policyPath = Path.Combine(tmp, "policy.json");
        string disk = File.ReadAllText(policyPath);
        Check("policy.set persists to policy.json", disk.Contains("\"VerifyAgentCaller\": false") && disk.Contains("\"GlobalMaxLeaseSec\": 240"), disk);

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.show\",\"actor\":\"local\"}");
        Check("policy.set takes effect live", DataStr(Data(r), "verifyAgentCaller") == "false" && DataStr(Data(r), "globalMaxLeaseSec") == "240");

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"agent\":\"Kimi\",\"set\":{\"maxLeaseSec\":45,\"allowWake\":false,\"wakePerMinute\":3}}");
        d = Data(r);
        Check("policy.set agent ok", IsOk(r) && DataStr(d, "scope") == "agent" && DataStr(d, "agent") == "Kimi", r);
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.show\",\"actor\":\"local\",\"agent\":\"Kimi\"}");
        JsonElement ap = Data(r).GetProperty("policy");
        Check("agent policy reflected in policy.show", DataStr(ap, "maxLeaseSec") == "45" && DataStr(ap, "allowWake") == "false" && DataStr(ap, "wakePerMinute") == "3", r);

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"agent\":\"Ghost\",\"set\":{\"tasksPerMinute\":5}}");
        Check("policy.set creates entry for not-running agent", IsOk(r) && DataStr(Data(r), "agent") == "Ghost", r);

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"set\":{\"globalMaxLeaseSec\":1}}");
        Check("policy.set rejects out-of-range value", Code(r) == "BAD_REQUEST" && !IsOk(r), r);

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"set\":{\"globalMaxLeaseSec\":300,\"bogusKey\":1}}");
        Check("policy.set unknown key rejected", Code(r) == "BAD_REQUEST", r);
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.show\",\"actor\":\"local\"}");
        Check("rejected policy.set is all-or-nothing", DataStr(Data(r), "globalMaxLeaseSec") == "240", r);

        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"set\":{}}");
        Check("policy.set empty set rejected", Code(r) == "BAD_REQUEST", r);
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"set\":{\"verifyAgentCaller\":\"yes\"}}");
        Check("policy.set non-boolean rejected", Code(r) == "BAD_REQUEST", r);
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"Kimi\",\"set\":{\"globalMaxLeaseSec\":100}}");
        Check("policy.set denied for non-local actor", Code(r) == "FORBIDDEN" && Err(r).Contains("仅本机用户"), r);

        // ---------- 3. policy reload (hot) ----------
        File.WriteAllText(policyPath, "{\"GlobalMaxLeaseSec\":300,\"GlobalWakePerMinute\":12,\"MaxPendingTasksPerAgent\":200,\"DefaultTaskTtlHours\":24,\"MaxPayloadChars\":16000,\"VerifyAgentCaller\":true,\"Agents\":{}}");
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.reload\",\"actor\":\"local\"}");
        Check("policy.reload ok", IsOk(r) && DataStr(Data(r), "reloaded") == "true", r);
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.show\",\"actor\":\"local\"}");
        Check("policy.reload picks up file changes", DataStr(Data(r), "globalWakePerMinute") == "12" && DataStr(Data(r), "verifyAgentCaller") == "true", r);

        // ---------- 4. caller identity verification ----------
        // verifyAgentCaller is true again after reload; Dispatch is called in-process without a pipe -> callerPid 0.
        r = ControlPlane.Dispatch("{\"cmd\":\"task.list\",\"actor\":\"Kimi\",\"agent\":\"Kimi\"}");
        Check("non-local actor without caller pid is rejected", Code(r) == "FORBIDDEN" && Err(r).Contains("身份校验"), r);
        r = ControlPlane.Dispatch("{\"cmd\":\"wake\",\"actor\":\"Muse\",\"agent\":\"Kimi\"}");
        Check("non-local actor with foreign caller pid is rejected", Code(r) == "FORBIDDEN" && Err(r).Contains("身份校验"), r);
        r = ControlPlane.Dispatch("{\"cmd\":\"task.list\",\"actor\":\"Kimi\",\"agent\":\"Kimi\"}", 999999);
        Check("caller pid outside the claimed agent group is rejected", Code(r) == "FORBIDDEN" && Err(r).Contains("身份校验"), r);

        r = ControlPlane.Dispatch("{\"cmd\":\"shutdown\",\"actor\":\"Kimi\"}");
        Check("identity gate runs before permission gate", Code(r) == "FORBIDDEN" && Err(r).Contains("身份校验"), r);
        r = ControlPlane.Dispatch("{\"cmd\":\"status\",\"actor\":\"Kimi\"}");
        Check("read-only status stays open to any actor", IsOk(r), r);
        r = ControlPlane.Dispatch("{\"cmd\":\"perm.check\",\"actor\":\"Kimi\",\"action\":\"status\"}");
        Check("perm.check stays exempt from identity proof", IsOk(r) && DataStr(Data(r), "allowed") == "true", r);
        r = ControlPlane.Dispatch("{\"cmd\":\"policy.show\",\"actor\":\"Kimi\"}");
        Check("policy.show stays exempt from identity proof", IsOk(r), r);

        // Turning the switch off restores the old self-declared behaviour.
        ControlPlane.Dispatch("{\"cmd\":\"policy.set\",\"actor\":\"local\",\"set\":{\"verifyAgentCaller\":false}}");
        r = ControlPlane.Dispatch("{\"cmd\":\"shutdown\",\"actor\":\"Kimi\"}");
        Check("verification disabled: identity gate skipped, local-only permission still applies", Code(r) == "FORBIDDEN" && Err(r).Contains("仅本机用户"), r);

        // ---------- 5. process-tree matcher ----------
        var group = new HashSet<int> { 100, 101 };
        var parents = new Dictionary<int, int> { { 200, 101 }, { 201, 200 }, { 999, 1 }, { 500, 500 }, { 300, 301 }, { 301, 300 }, { 4, 0 } };
        Func<int, int> p = pid => { int pp; return parents.TryGetValue(pid, out pp) ? pp : 0; };
        Check("tree: member pid matches", ControlPlane.CallerInAgentTree(100, group, p));
        Check("tree: child of member matches", ControlPlane.CallerInAgentTree(200, group, p));
        Check("tree: grandchild of member matches", ControlPlane.CallerInAgentTree(201, group, p));
        Check("tree: unrelated pid rejected", !ControlPlane.CallerInAgentTree(999, group, p));
        Check("tree: self-parent pid rejected", !ControlPlane.CallerInAgentTree(500, group, p));
        Check("tree: parent cycle rejected", !ControlPlane.CallerInAgentTree(300, group, p));
        Check("tree: pid 0 / empty group rejected", !ControlPlane.CallerInAgentTree(0, group, p) && !ControlPlane.CallerInAgentTree(100, new HashSet<int>(), p));
        Check("tree: depth cap honored", !ControlPlane.CallerInAgentTree(200, group, p, 1) && ControlPlane.CallerInAgentTree(200, group, p, 2));

        // ---------- 6. audit trail ----------
        string audit = File.Exists(Path.Combine(tmp, "audit.log")) ? File.ReadAllText(Path.Combine(tmp, "audit.log")) : "";
        Check("audit records policy.set", audit.Contains("actor=local cmd=policy.set") && audit.Contains("scope=global verifyAgentCaller=False globalMaxLeaseSec=240"), audit);
        Check("audit records rejected identity call with caller pid field", audit.Contains("actor=Kimi cmd=task.list target= pid=- ok=0 code=FORBIDDEN"), audit);
        Check("audit records policy.reload", audit.Contains("cmd=policy.reload"));
        Check("audit line has no raw newlines inside fields", audit.Split('\n').All(l => l.IndexOf('\r') < 0));

        Console.WriteLine();
        Console.WriteLine("RESULT " + _pass + "/" + (_pass + _fail) + " passed" + (_failed.Count > 0 ? " failed=[" + string.Join(";", _failed) + "]" : ""));
        if (Environment.GetEnvironmentVariable("SELFTEST_KEEP") != "1") { try { Directory.Delete(tmp, true); } catch { } } else { Console.WriteLine("kept: " + tmp); }
        return _fail == 0 ? 0 : 1;
    }
}
