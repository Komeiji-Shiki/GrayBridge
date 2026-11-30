"""Open a list of levels, dump each one to levels/<id>.json and take a screenshot."""
import json
import os
import sys
import time

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.join(HERE, "..")
sys.path.insert(0, ROOT)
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
    time.sleep(0.4)


for level in sys.argv[1:]:
    open_level(level)
    info = call("/level")
    with open(os.path.join(ROOT, "levels", level + ".json"), "w", encoding="utf-8") as f:
        json.dump(info, f, ensure_ascii=False, indent=1)
    shot = call("/shot", {"name": "scout_" + level})
    print(level, info.get("name"), "keys:", sorted(info.keys()))
    print("   shot:", shot)
