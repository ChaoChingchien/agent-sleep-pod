# -*- coding: utf-8 -*-
"""Live desktop acceptance for Agent 休眠舱: real Frozen -> wake on a real Agent group.

Opt-in, NOT run in CI. It starts its own isolated pod instance (own data dir + pipe + mutex,
no autostart) so an installed pod keeps running untouched, and it pauses the target Agent's
processes for a fraction of a second via the product's own frozen mode.

Usage:
    python tests/live_frozen_wake_acceptance.py [--agent Kimi] [--exe publish\\AgentSleepPod.exe]

Checks:
  L1 pod up, control plane answers (version 2.1)
  L2 WorkBuddy UI group is discovered and marked protected
  L3 target Agent group is discovered with live processes and is not protected
  L4 `mode set <agent> Frozen` really freezes: status=Frozen, journal.json holds frozen entries
  L5 `wake` restores synchronously: modeBefore=Frozen -> modeAfter=Normal, lease granted
  L6 status stays Normal after wake, journal entries for the group are cleared
  L7 cleanup: release + mode set Normal + graceful shutdown
"""
import argparse
import io
import json
import os
import shutil
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
DATA = os.path.join(HERE, ".livedata")
OUT = os.path.join(HERE, ".testout")

ap = argparse.ArgumentParser()
ap.add_argument("--agent", default=os.environ.get("LIVE_AGENT", "Kimi"))
ap.add_argument("--exe", default=os.environ.get("POD_EXE") or os.path.abspath(os.path.join(HERE, "..", "publish", "AgentSleepPod.exe")))
ap.add_argument("--keep-frozen", action="store_true", help="frozen mode is always released in cleanup; kept for symmetry")
args = ap.parse_args()
EXE = os.path.abspath(args.exe)
AGENT = args.agent

if os.path.isdir(DATA):
    shutil.rmtree(DATA)
os.makedirs(DATA, exist_ok=True)
os.makedirs(OUT, exist_ok=True)
with io.open(os.path.join(DATA, "config.json"), "w", encoding="utf-8") as f:
    json.dump({
        "AutoHostEnabled": False, "AutoWakeOnForeground": True, "AutoReleaseOnBusyCpu": True,
        "IdleMinutes": 3, "MemCapMb": 256, "CpuQuotaPct": 3, "DefaultAutoMode": "EcoQos",
        "StartWithWindows": False, "TaskWakeLeaseSec": 20, "Families": {}, "BatchManaged": {}
    }, f)

ENV = dict(os.environ)
ENV["AGENTSLEEPPOD_DATA"] = DATA
ENV["AGENTSLEEPPOD_INSTANCE"] = "live"
ENV["AGENTSLEEPPOD_NO_AUTOSTART"] = "1"

results = []
log = io.StringIO()


def ctl(*a):
    p = subprocess.run([EXE, "ctl"] + list(a), capture_output=True, timeout=20, env=ENV)
    out = p.stdout.decode("utf-8", "replace").strip()
    err = p.stderr.decode("utf-8", "replace").strip()
    log.write("$ ctl %s\n  exit=%d\n  out=%s\n  err=%s\n" % (" ".join(a), p.returncode, out, err))
    return p.returncode, out, err


def jargs(*a):
    code, out, err = ctl(*(list(a) + ["--json"]))
    try:
        return code, json.loads(out)
    except Exception as e:
        return code, {"ok": False, "code": "PARSE_ERROR", "error": out, "exc": str(e)}


def check(name, cond, detail=""):
    results.append({"name": name, "pass": bool(cond), "detail": "" if cond else str(detail)})
    print(("PASS " if cond else "FAIL ") + name + ("" if cond else " :: " + str(detail)))


def agent_row(key):
    code, d = jargs("status", key)
    if code != 0 or not d.get("ok"):
        return None
    rows = d.get("data", {}).get("agents", [])
    return rows[0] if rows else None


def journal_entries():
    p = os.path.join(DATA, "journal.json")
    if not os.path.isfile(p):
        return []
    try:
        raw = io.open(p, encoding="utf-8").read().strip()
        if not raw:
            return []
        v = json.loads(raw)
        return v if isinstance(v, list) else []
    except Exception:
        return []


pod = subprocess.Popen([EXE, "--background"], env=ENV, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
frozen = False
try:
    up = False
    for _ in range(20):
        code, d = jargs("ping")
        if code == 0 and d.get("ok"):
            up = True
            break
        time.sleep(1)
    code, d = jargs("ping")
    check("L1 pod up, version 2.1", up and d.get("ok") and d.get("data", {}).get("version") == "2.1", d)

    code, d = jargs("status")
    agents = {a["key"]: a for a in d.get("data", {}).get("agents", [])} if d.get("ok") else {}
    wb = agents.get("WorkBuddy")
    check("L2 WorkBuddy UI group discovered and protected", wb is not None and wb.get("protectedUi") is True,
          "WorkBuddy missing or not protected; keys=" + ",".join(sorted(agents.keys())))

    tgt = agents.get(AGENT)
    check("L3 target Agent group discovered with live processes",
          tgt is not None and tgt.get("protectedUi") is False and tgt.get("procCount", 0) > 0,
          tgt if tgt is not None else "agent " + AGENT + " not found; keys=" + ",".join(sorted(agents.keys())))

    if tgt is not None and tgt.get("protectedUi") is False and tgt.get("procCount", 0) > 0:
        # Make sure no lease blocks the freeze gate, and start from a clean Normal state.
        jargs("release", AGENT)
        code, d = jargs("mode", "set", AGENT, "Normal")
        time.sleep(0.3)

        code, d = jargs("mode", "set", AGENT, "Frozen")
        applied = code == 0 and d.get("ok") and d.get("data", {}).get("applied") is True and d.get("data", {}).get("modeAfter") == "Frozen"
        frozen = applied
        st = agent_row(AGENT) or {}
        jr = [e for e in journal_entries() if e.get("GroupKey") == AGENT and e.get("Frozen")]
        check("L4 mode set Frozen really freezes (status + journal)", applied and st.get("mode") == "Frozen" and len(jr) > 0,
              {"resp": d, "status": st.get("mode"), "journal": jr})

        # Wake immediately: the frozen window should last well under a second.
        code, d = jargs("wake", AGENT, "--ttl", "20", "--reason", "live-acceptance")
        data = d.get("data", {})
        check("L5 wake restores frozen agent synchronously",
              code == 0 and d.get("ok") and data.get("modeBefore") == "Frozen" and data.get("modeAfter") == "Normal"
              and data.get("wasLimited") is True and 15 <= data.get("leaseSeconds", 0) <= 20.5, d)
        frozen = False

        time.sleep(0.5)
        st = agent_row(AGENT) or {}
        jr = [e for e in journal_entries() if e.get("GroupKey") == AGENT]
        check("L6 status Normal after wake, journal cleared for group",
              st.get("mode") == "Normal" and st.get("leaseRemainingSec", 0) > 5 and len(jr) == 0,
              {"status": st.get("mode"), "lease": st.get("leaseRemainingSec"), "journal": jr})

        # cleanup path
        jargs("release", AGENT)
        code, d = jargs("mode", "set", AGENT, "Normal")
        st = agent_row(AGENT) or {}
        check("L7 cleanup restores Normal and clears lease", code == 0 and d.get("ok") and st.get("mode") == "Normal"
              and st.get("leaseRemainingSec", -1) == 0, {"resp": d, "status": st.get("mode")})
    else:
        for n in ("L4 mode set Frozen really freezes (status + journal)",
                  "L5 wake restores frozen agent synchronously",
                  "L6 status Normal after wake, journal cleared for group",
                  "L7 cleanup restores Normal and clears lease"):
            check(n, False, "skipped: target agent not usable")
finally:
    # Never leave a real agent frozen, even if an assertion/exception blew up midway.
    try:
        if frozen:
            jargs("wake", AGENT, "--ttl", "5", "--reason", "live-acceptance-cleanup")
            jargs("release", AGENT)
            jargs("mode", "set", AGENT, "Normal")
    except Exception:
        pass
    try:
        jargs("shutdown")
        pod.wait(timeout=15)
    except Exception:
        try:
            pod.kill()
        except Exception:
            pass

passed = sum(1 for r in results if r["pass"])
total = len(results)
print("\nRESULT %d/%d passed" % (passed, total))
io.open(os.path.join(OUT, "live_acceptance_log.txt"), "w", encoding="utf-8").write(log.getvalue())
io.open(os.path.join(OUT, "live_acceptance_results.json"), "w", encoding="utf-8").write(
    json.dumps({"passed": passed, "total": total, "agent": AGENT, "results": results}, ensure_ascii=False, indent=2))
sys.exit(0 if passed == total else 1)
