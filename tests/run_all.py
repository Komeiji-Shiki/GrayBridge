"""Open each test level, run its acceptance script, then replay the drawbridge as a regression."""
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
from pb import call, summarize  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")


def back_to_build():
    for _ in range(40):
        s = call("/status")
        if s["state"] != "SIM":
            return
        call("/sim/stop", {})
        time.sleep(0.4)


def open_level(level):
    back_to_build()
    call("/open", {"id": level})
    for _ in range(200):
        s = call("/status")
        if s["state"] == "BUILD" and s["level"] == level and s["pending"] == "INVALID" and not s["cameraBusy"]:
            break
        time.sleep(0.25)
    time.sleep(0.8)
    call("/ui/close-info", {})
    call("/clear", {})


def run_script(script):
    # stderr is folded in so a crash shows up as a Traceback line instead of a short, clean-looking list
    proc = subprocess.run([sys.executable, os.path.join(HERE, script)], stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                          text=True, encoding="utf-8")
    lines = proc.stdout.splitlines()
    if proc.returncode != 0 and not any(line.startswith("Traceback") for line in lines):
        lines.append("Traceback: exit code %d" % proc.returncode)
    return lines


total_failures = 0
for level, script in (("022", "t_foundation_edit.py"), ("029", "t_hydraulics_controls.py"), ("127", "t_spring.py")):
    open_level(level)
    out = run_script(script)
    passed = sum(1 for line in out if line.startswith("PASS"))
    bad = [line for line in out if line.startswith(("FAIL", "SKIP", "Traceback"))]
    print("%s  %-28s  pass=%d  not-pass=%d" % (level, script, passed, len(bad)))
    for line in bad:
        print("   ", line)
    total_failures += sum(1 for line in bad if not line.startswith("SKIP"))

print("\nregression: drawbridge on 021")
open_level("021")
with open(os.path.join(HERE, "..", "designs", "021_drawbridge.json"), encoding="utf-8") as f:
    import json

    blueprint = json.load(f)
blueprint.pop("phases", None)
result = call("/build", {**blueprint, "clear": True, "delay": 0.03})
print({k: result[k] for k in ("placed", "failed", "cost")})
for _ in range(40):
    if call("/sim/start", {}).get("error") != "camera busy":
        break
    time.sleep(0.25)
end = time.time() + 70
while time.time() < end:
    s = call("/status")
    if s["passed"] or s["failed"] or s["hung"]:
        break
    time.sleep(0.25)
summarize(call("/sim", {}), 3)

guarded = call("/status")["protectArmed"]
print("%s  the API's own run is still guarded when it passes (no score upload, no progress)" % ("PASS" if guarded else "FAIL"))
total_failures += not guarded

out = run_script("t_http.py")
bad = [line for line in out if line.startswith(("FAIL", "Traceback"))]
print("\nhttp  t_http.py  pass=%d  not-pass=%d" % (sum(1 for line in out if line.startswith("PASS")), len(bad)))
for line in bad:
    print("   ", line)
total_failures += len(bad)
print("\ntotal failures:", total_failures)
