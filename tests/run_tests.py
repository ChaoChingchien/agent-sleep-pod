# -*- coding: utf-8 -*-
"""Control-plane E2E test for Agent 休眠舱 v2.

Usage (from the repo root, after publishing):
    set POD_EXE=publish\AgentSleepPod.exe
    python tests\run_tests.py

Starts an isolated pod instance (own data dir / pipe / mutex, no autostart), runs 57 checks
and shuts it down. Needs a desktop session with the real agent apps (Kimi / WorkBuddy / Inkstone...)
installed, because group discovery reads running processes; checks 02, 30, 49 and 53 will fail otherwise.
Writes never touch a live group's process state: mode.set is only exercised on a protected group
(blocked), an invalid mode, and a no-op Normal switch.
"""
import json, os, re, shutil, subprocess, sys, time, io

HERE = os.path.dirname(os.path.abspath(__file__))
EXE = os.environ.get("POD_EXE") or os.path.abspath(os.path.join(HERE, "..", "publish", "AgentSleepPod.exe"))
DATA = os.path.join(HERE, ".testdata")
OUT = os.path.join(HERE, ".testout")
ENV = dict(os.environ)
ENV["AGENTSLEEPPOD_DATA"] = DATA
ENV["AGENTSLEEPPOD_INSTANCE"] = "test"
ENV["AGENTSLEEPPOD_NO_AUTOSTART"] = "1"

if os.path.isdir(DATA):
    shutil.rmtree(DATA)
os.makedirs(DATA, exist_ok=True)
os.makedirs(OUT, exist_ok=True)
# deterministic settings for the test instance (no autostart, 30s task-wake lease)
with io.open(os.path.join(DATA, "config.json"), "w", encoding="utf-8") as f:
    json.dump({
        "AutoHostEnabled": False, "AutoWakeOnForeground": True, "AutoReleaseOnBusyCpu": True,
        "IdleMinutes": 3, "MemCapMb": 256, "CpuQuotaPct": 3, "DefaultAutoMode": "EcoQos",
        "StartWithWindows": False, "TaskWakeLeaseSec": 30, "Families": {}, "BatchManaged": {}
    }, f)
# Start with caller-identity verification off so the legacy agent-actor checks (19 etc.) can run from this
# test script; checks 41-47 flip it on and off again through `policy set`.
with io.open(os.path.join(DATA, "policy.json"), "w", encoding="utf-8") as f:
    json.dump({
        "GlobalMaxLeaseSec": 300, "GlobalWakePerMinute": 30, "MaxPendingTasksPerAgent": 200,
        "DefaultTaskTtlHours": 24, "MaxPayloadChars": 16000, "VerifyAgentCaller": False, "Agents": {}
    }, f)

pod = subprocess.Popen([EXE, "--background"], env=ENV,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

results = []
log = io.StringIO()

def ctl(*args):
    p = subprocess.run([EXE, "ctl"] + list(args), capture_output=True, timeout=15, env=ENV)
    out = p.stdout.decode("utf-8", "replace").strip()
    err = p.stderr.decode("utf-8", "replace").strip()
    log.write("$ ctl %s\n  exit=%d\n  out=%s\n  err=%s\n" % (" ".join(args), p.returncode, out, err))
    return p.returncode, out, err

def jargs(*args):
    code, out, err = ctl(*args, "--json")
    try:
        data = json.loads(out)
    except Exception as e:
        data = {"ok": False, "code": "PARSE_ERROR", "error": out, "exc": str(e)}
    return code, data

def check(name, cond, detail=""):
    results.append({"name": name, "pass": bool(cond), "detail": detail})
    print(("PASS " if cond else "FAIL ") + name + ((" :: " + str(detail)) if detail and not cond else ""))

for _ in range(15):
    code, d = jargs("ping")
    if code == 0 and d.get("ok"):
        break
    time.sleep(1)

code, d = jargs("ping")
check("01 ping", code == 0 and d.get("ok") and d["data"]["version"] == "2.1", d)

code, d = jargs("status")
agents = {a["key"]: a for a in d.get("data", {}).get("agents", [])} if d.get("ok") else {}
check("02 status lists known agents", code == 0 and d.get("ok") and "Kimi" in agents and "WorkBuddy" in agents and agents["Kimi"]["mode"] == "Normal", d.get("code"))

code, d = jargs("wake", "Kimi", "--ttl", "20", "--reason", "e2e-wake")
data = d.get("data", {})
check("03 wake grants lease (normal group)", code == 0 and d.get("ok") and data.get("agent") == "Kimi"
      and data.get("wasLimited") is False and 15 <= data.get("leaseSeconds", 0) <= 20.2
      and data.get("modeBefore") == "Normal" and data.get("modeAfter") == "Normal", d)

time.sleep(0.5)
code, d = jargs("status", "Kimi")
a = d.get("data", {}).get("agents", [{}])[0]
check("04 status shows active lease", code == 0 and a.get("leaseRemainingSec", 0) > 5 and a.get("leaseActor") == "local", a)

code, d = jargs("wake", "Kimi", "--ttl", "600")
data = d.get("data", {})
check("05 lease ttl clamped to policy max 300s", code == 0 and 299 <= data.get("leaseSeconds", 0) <= 300.5, data)

code, d = jargs("release", "Kimi")
check("06 release clears lease", code == 0 and d.get("ok") and d["data"].get("released") is True, d)
code, d = jargs("status", "Kimi")
a = d.get("data", {}).get("agents", [{}])[0]
check("07 lease gone after release", a.get("leaseRemainingSec", -1) == 0, a)

# permission checks
code, d = jargs("perm", "check", "--actor", "Kimi", "--action", "wake", "--target", "Kimi")
check("08 perm self-wake allowed", code == 0 and d["data"].get("allowed") is True, d)
code, d = jargs("perm", "check", "--actor", "Muse", "--action", "wake", "--target", "Kimi")
check("09 perm other-agent wake denied", code == 0 and d["data"].get("allowed") is False and "无权" in d["data"].get("reason", ""), d)
code, d = jargs("perm", "check", "--actor", "local", "--action", "wake", "--target", "Kimi")
check("10 perm local wake allowed", code == 0 and d["data"].get("allowed") is True, d)
code, d = jargs("perm", "check", "--actor", "Kimi", "--action", "mode.set", "--target", "Kimi")
check("11 perm admin action denied for agent actor", code == 0 and d["data"].get("allowed") is False, d)
code, d = jargs("perm", "check", "--actor", "Kimi", "--action", "status")
check("12 perm read-only status allowed", code == 0 and d["data"].get("allowed") is True, d)
code, d = jargs("perm", "check", "--actor", "Kimi", "--action", "explode", "--target", "Kimi")
check("13 perm unknown action default deny", code == 0 and d["data"].get("allowed") is False and "未知动作" in d["data"].get("reason", ""), d)
code, d = jargs("perm", "check", "--actor", "Muse", "--action", "task.add", "--target", "Kimi")
check("14 perm cross-agent task denied", code == 0 and d["data"].get("allowed") is False, d)
code, d = jargs("perm", "check", "--actor", "local", "--action", "wake", "--target", "NoSuchAgent")
check("15 perm nonexistent target denied", code == 0 and d["data"].get("allowed") is False, d)

# task inbox
code, d = jargs("task", "add", "Kimi", "--payload", "E2E任务：生成晨会摘要", "--source", "e2e", "--id", "task-e2e-001")
data = d.get("data", {})
check("16 task add queues and grants lease", code == 0 and d.get("ok") and data.get("taskId") == "task-e2e-001"
      and data.get("queued") is True and data.get("woke") is True and data.get("wakeDenied") is False
      and 25 <= data.get("leaseSeconds", 0) <= 30.2 and data.get("pending") == 1, d)

code, d = jargs("task", "add", "Kimi", "--payload", "duplicate", "--id", "task-e2e-001")
check("17 duplicate task id rejected", code == 1 and d.get("ok") is False and d.get("code") == "CONFLICT", d)

code, d = jargs("task", "list", "Kimi")
data = d.get("data", {})
check("18 task list returns pending task payload", code == 0 and data.get("count") == 1 and data["tasks"][0]["id"] == "task-e2e-001" and "晨会摘要" in data["tasks"][0]["payload"], data)

code, d = jargs("task", "list", "Kimi", "--actor", "Kimi")
check("19 task list by owning agent allowed", code == 0 and d.get("ok") and d["data"]["count"] == 1, d)
code, d = jargs("task", "list", "Kimi", "--actor", "Muse")
check("20 task list by other agent forbidden", code == 1 and d.get("code") == "FORBIDDEN", d)

code, d = jargs("task", "ack", "Kimi", "task-e2e-001")
check("21 task ack clears pending", code == 0 and d.get("ok") and d["data"].get("acked") is True and d["data"].get("pending") == 0, d)
code, d = jargs("task", "list", "Kimi")
check("22 task list empty after ack", code == 0 and d["data"]["count"] == 0, d)
code, d = jargs("task", "list", "Kimi", "--all")
check("23 task list --all includes acked", code == 0 and d["data"]["count"] >= 1 and any(t["id"] == "task-e2e-001" and t["acked"] for t in d["data"]["tasks"]), d)

# rate limiting: 2 wake tokens already consumed (step 3 wake + step 16 task wake)
jargs("release", "Kimi")
code, d = jargs("wake", "Kimi", "--ttl", "10")
check("24 wake token 3 consumed", code == 0 and d.get("ok"), d)
jargs("release", "Kimi")
code, d = jargs("wake", "Kimi", "--ttl", "10")
check("25 wake token 4 consumed", code == 0 and d.get("ok"), d)
jargs("release", "Kimi")
code, d = jargs("wake", "Kimi", "--ttl", "10")
check("26 5th wake in minute rate limited", code == 1 and d.get("code") == "RATE_LIMITED" and d.get("data", {}).get("retryAfterMs", 0) > 0, d)

code, d = jargs("task", "add", "Kimi", "--payload", "限流期任务", "--id", "task-e2e-002")
data = d.get("data", {})
check("27 task queued even when wake rate-limited", code == 0 and d.get("ok") and data.get("queued") is True
      and data.get("wakeDenied") is True and data.get("wakeDenyReason") == "RATE_LIMITED"
      and data.get("retryAfterMs", 0) > 0 and data.get("pending") == 1, d)
code, d = jargs("task", "list", "Kimi")
check("28 queued task survives wake denial", code == 0 and d["data"]["count"] == 1 and d["data"]["tasks"][0]["id"] == "task-e2e-002", d)
jargs("task", "ack", "Kimi", "task-e2e-002")

# policy + protected UI + notify + show
code, d = jargs("policy", "show", "--agent", "Kimi")
p = d.get("data", {}).get("policy", {})
check("29 policy show defaults", code == 0 and p.get("maxLeaseSec") == 300 and p.get("wakePerMinute") == 4 and p.get("allowDeepFreeze") is True, d)

code, d = jargs("wake", "WorkBuddy", "--ttl", "30")
check("30 protected UI group is not leased/touched", code == 0 and d["data"].get("protectedUi") is True and d["data"].get("leaseSeconds") == 0, d)

code, d = jargs("notify", "--message", "控制面测试通知")
check("31 notify basic interaction", code == 0 and d["data"].get("notified") is True, d)
code, d = jargs("show")
check("32 show panel basic interaction", code == 0 and d["data"].get("shown") is True, d)
time.sleep(0.5)

# negative CLI
code, out, err = ctl("no-such-cmd", "--json")
d = json.loads(out) if out.startswith("{") else {}
check("33 unknown CLI command rejected", code == 1 and d.get("code") == "CLI_USAGE", out)
code, d = jargs("wake", "NoSuchAgent")
check("34 wake unknown agent", code == 1 and d.get("code") == "AGENT_NOT_FOUND", d)
code, d = jargs("task", "add", "Kimi", "--payload", "")
check("35 empty payload rejected", code == 1 and d.get("code") == "CLI_USAGE", d)

# persisted artifacts
check("36 audit.log written", os.path.isfile(os.path.join(DATA, "audit.log")) and os.path.getsize(os.path.join(DATA, "audit.log")) > 0)
check("37 tasks.json written", os.path.isfile(os.path.join(DATA, "tasks.json")))
check("38 policy.json created", os.path.isfile(os.path.join(DATA, "policy.json")))
audit = io.open(os.path.join(DATA, "audit.log"), encoding="utf-8").read() if os.path.isfile(os.path.join(DATA, "audit.log")) else ""
check("39 audit records wake/task/rate-limit", "cmd=wake" in audit and "cmd=task.add" in audit and "RATE_LIMITED" in audit)

# ---- v2.1: policy hot-edit, caller identity, mode.set ----
code, d = jargs("policy", "set", "--verify-agent-caller", "true")
check("41 policy set global verify-agent-caller", code == 0 and d.get("ok") and d["data"].get("scope") == "global"
      and d["data"]["policy"].get("verifyAgentCaller") is True, d)

code, d = jargs("task", "list", "Kimi", "--actor", "Kimi")
check("42 non-local actor from foreign process denied by identity check", code == 1 and d.get("code") == "FORBIDDEN"
      and "身份校验" in d.get("error", ""), d)

code, d = jargs("wake", "Kimi", "--actor", "Muse", "--ttl", "10")
check("43 foreign process cannot wake as another agent", code == 1 and d.get("code") == "FORBIDDEN"
      and "身份校验" in d.get("error", ""), d)

code, d = jargs("perm", "check", "--actor", "Kimi", "--action", "status")
check("44 perm.check stays exempt from identity proof", code == 0 and d["data"].get("allowed") is True, d)

audit_now = io.open(os.path.join(DATA, "audit.log"), encoding="utf-8").read() if os.path.isfile(os.path.join(DATA, "audit.log")) else ""
check("45 audit records caller pid and identity denial",
      re.search(r"actor=Muse cmd=wake target= pid=\d+ ok=0 code=FORBIDDEN", audit_now) is not None
      and "身份校验" in audit_now and "pid=-" not in audit_now, audit_now[-300:])

code, d = jargs("policy", "set", "--verify-agent-caller", "false")
check("46 policy set disables caller verification (hot)", code == 0 and d["data"]["policy"].get("verifyAgentCaller") is False, d)
code, d = jargs("task", "list", "Kimi", "--actor", "Kimi")
check("47 owning agent allowed again once verification is off", code == 0 and d.get("ok") is True, d)

code, d = jargs("policy", "set", "--agent", "Inkstone", "--max-lease", "120", "--wake-per-minute", "8")
check("48 policy set agent overrides", code == 0 and d["data"].get("scope") == "agent" and d["data"].get("agent") == "Inkstone"
      and d["data"]["policy"]["policy"].get("maxLeaseSec") == 120 and d["data"]["policy"]["policy"].get("wakePerMinute") == 8, d)

code, d = jargs("wake", "Inkstone", "--ttl", "600")
check("49 agent max-lease clamps wake ttl", code == 0 and d.get("ok") and 119 <= d["data"].get("leaseSeconds", 0) <= 120.5, d)
jargs("release", "Inkstone")

code, d = jargs("policy", "set", "--agent", "Inkstone", "--wake-per-minute", "9999")
check("50 policy set rejects out-of-range value", code == 1 and d.get("code") == "BAD_REQUEST", d)
code, d = jargs("policy", "set", "--nope", "1")
check("51 policy set rejects unknown option", code == 1 and d.get("code") == "CLI_USAGE", d)

pf = os.path.join(DATA, "policy.json")
with io.open(pf, encoding="utf-8") as f:
    pol = json.load(f)
pol["GlobalWakePerMinute"] = 33
with io.open(pf, "w", encoding="utf-8") as f:
    json.dump(pol, f)
code, d = jargs("policy", "reload")
check("52 policy reload picks up disk edit", code == 0 and d["data"].get("reloaded") is True
      and d["data"]["policy"].get("globalWakePerMinute") == 33, d)

code, d = jargs("mode", "set", "WorkBuddy", "Frozen")
check("53 mode set blocked on protected UI group", code == 0 and d["data"].get("applied") is False
      and d["data"].get("blocked") is True and "受保护" in (d["data"].get("blockedReason") or "")
      and d["data"].get("modeAfter") == "Normal", d)

code, d = jargs("mode", "set", "Kimi", "Turbo")
check("54 mode set invalid mode rejected", code == 1 and d.get("code") == "BAD_REQUEST", d)

code, d = jargs("mode", "set", "Kimi", "Normal")
check("55 mode set Normal is an accepted no-op on a normal group", code == 0 and d["data"].get("applied") is True
      and d["data"].get("modeAfter") == "Normal", d)

code, d = jargs("mode", "set", "Kimi", "Normal", "--actor", "Kimi")
check("56 mode set denied for non-local actor", code == 1 and d.get("code") == "FORBIDDEN" and "仅本机用户" in d.get("error", ""), d)

audit_now = io.open(os.path.join(DATA, "audit.log"), encoding="utf-8").read()
check("57 audit records policy.set/reload and mode.set", "cmd=policy.set" in audit_now and "cmd=policy.reload" in audit_now
      and "verifyAgentCaller=True" in audit_now, audit_now[-400:])

# graceful shutdown
code, d = jargs("shutdown")
check("58 shutdown accepted", code == 0 and d.get("data", {}).get("shuttingDown") is True, d)
try:
    pod.wait(timeout=15)
except Exception:
    pod.kill()

try:
    if pod.poll() is None:
        pod.kill()
except Exception:
    pass

passed = sum(1 for r in results if r["pass"])
total = len(results)
print("\nRESULT %d/%d passed" % (passed, total))
io.open(os.path.join(OUT, "ctl_test_log.txt"), "w", encoding="utf-8").write(log.getvalue())
io.open(os.path.join(OUT, "ctl_test_results.json"), "w", encoding="utf-8").write(json.dumps({"passed": passed, "total": total, "results": results}, ensure_ascii=False, indent=2))
sys.exit(0 if passed == total else 1)
