"""Run the current build and log hydraulic transitions and joint travel.

usage: watch_sim.py <tag> [joint_x joint_y ...]   tracks those joints by their build position
"""
import os
import sys
import time

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from pb import call, summarize  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")
tag = sys.argv[1]
coords = [float(v) for v in sys.argv[2:]]
watch = list(zip(coords[0::2], coords[1::2]))

ids = {}
built = call("/bridge")
for x, y in watch:
    for j in built["joints"]:
        if abs(j["x"] - x) < 0.02 and abs(j["y"] - y) < 0.02:
            ids[(x, y)] = j["id"]

for _ in range(40):
    r = call("/sim/start", {})
    if r.get("error") != "camera busy":
        break
    time.sleep(0.25)

last = None
extremes = {k: [v[1], v[1]] for k, v in zip(ids, [(k[0], k[1]) for k in ids])}
shots = 0
end = time.time() + 120
while time.time() < end:
    f = call("/sim/frame")
    hyd = f["hydraulics"]
    key = (hyd["stage"], hyd["set"])
    pos = {j["id"]: (j["x"], j["y"]) for j in f["joints"]}
    if key != last:
        tracked = {k: pos.get(i) for k, i in ids.items()}
        print("t=%6.2f hydraulics %-20s set=%d  %s" % (f["t"], hyd["stage"], hyd["set"], tracked))
        last = key
    for k, i in ids.items():
        if i in pos:
            extremes[k][0] = min(extremes[k][0], pos[i][1])
            extremes[k][1] = max(extremes[k][1], pos[i][1])
    if hyd["stage"] == "MovingHydraulics" and shots < 1:
        shots += 1
    if f["passed"] or f["failed"] or f["hung"] or f["state"] != "SIM":
        break
    time.sleep(0.15)

print("joint y range:", extremes)
call("/shot", {"name": tag + "_end"})
summarize(call("/sim", {}), 12)
