"""Find a level that allows spring slider adjustment, then run the spring acceptance test on it."""
import math
import os
import subprocess
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.join(HERE, ".."))
from pb import call  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")


def open_level(level):
    for _ in range(40):
        s = call("/status")
        if s["state"] != "SIM":
            break
        call("/sim/stop", {})
        time.sleep(0.4)
    call("/open", {"id": level})
    for _ in range(200):
        s = call("/status")
        if s["state"] == "BUILD" and s["level"] == level and s["pending"] == "INVALID" and not s["cameraBusy"]:
            break
        time.sleep(0.25)
    time.sleep(0.8)
    call("/ui/close-info", {})
    call("/clear", {})


def probe():
    anchors = [j for j in call("/bridge")["joints"] if j["anchor"] and not j["noBuild"]]
    for anchor in anchors:
        for deg in range(0, 360, 30):
            tip = [round(anchor["x"] + 1.5 * math.cos(math.radians(deg)), 3), round(anchor["y"] + 1.5 * math.sin(math.radians(deg)), 3)]
            r = call("/build", {"edges": [{"m": "SPRING", "a": [anchor["x"], anchor["y"]], "b": tip}]})
            if r["placed"]:
                return call("/spring", {"a": [anchor["x"], anchor["y"]], "b": tip, "free": 1.5})["result"]
    return "NO_SPRING_PLACED"


rows = [r for r in call("/levels/info") if "error" not in r and r["budget"].get("SpringBudget") and not r["tutorial"]]
print("levels with springs:", len(rows))
found = None
for row in rows:
    open_level(row["id"])
    result = probe()
    print("%-5s %-8s %s" % (row["id"], row["num"], result))
    if result == "OK":
        found = row["id"]
        break

if found:
    open_level(found)
    out = subprocess.run([sys.executable, os.path.join(HERE, "t_spring.py")], capture_output=True, text=True, encoding="utf-8").stdout
    print(out)
else:
    print("no campaign level allows spring adjustment")
