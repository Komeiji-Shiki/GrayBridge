"""Acceptance checks for pistons, split joints, phases and sim controls. Run in build mode on BB-06 (029)."""
import os
import sys
import time

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from pb import call  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")
fails = []


def check(label, cond, detail=""):
    print(("PASS " if cond else "FAIL ") + label + ("" if cond else "  -> " + str(detail)))
    if not cond:
        fails.append(label)


def piston_at(b_point):
    for p in call("/bridge")["pistons"]:
        if p["b"] == b_point or p["a"] == b_point:
            return p
    return None


P1 = {"a": [-18, 3.75], "b": [-16, 6.75]}
P2 = {"a": [-6, 3.75], "b": [-8, 6.75]}
JOINT = [-16, 6.75]

call("/clear", {})
r = call("/build", {"edges": [
    {"m": "ROAD", "a": [-18, 6.75], "b": [-16, 6.75]},
    {"m": "ROAD", "a": [-16, 6.75], "b": [-14, 6.75]},
    {"m": "ROAD", "a": [-6, 6.75], "b": [-8, 6.75]},
    {"m": "HYDRAULICS", "a": P1["a"], "b": P1["b"], "scale": 1.25},
    {"m": "HYDRAULICS", "a": P2["a"], "b": P2["b"]},
]})
check("test rig built", r["failed"] == 0, r)

# Sliders
check("scale set during build", piston_at(P1["b"])["scale"] == 1.25, piston_at(P1["b"]))
check("new piston defaults to 0.5", piston_at(P2["b"])["scale"] == 0.5, piston_at(P2["b"]))
check("piston command ok", call("/piston", {**P2, "scale": 0.75})["ok"])
check("piston scale applied", piston_at(P2["b"])["scale"] == 0.75, piston_at(P2["b"]))
check("undo slider ok", call("/undo", {})["ok"])
check("undo restored scale", piston_at(P2["b"])["scale"] == 0.5, piston_at(P2["b"]))
check("redo slider ok", call("/redo", {})["ok"])
check("redo restored scale", piston_at(P2["b"])["scale"] == 0.75, piston_at(P2["b"]))
call("/piston", {**P2, "scale": 2.0})
check("scale clamps to 1.5 like the slider", piston_at(P2["b"])["scale"] == 1.5, piston_at(P2["b"]))
r = call("/piston", {"a": [-18, 6.75], "b": [-16, 6.75], "scale": 1.0})
check("piston on a road edge rejected", not r["ok"], r)
print("   reason:", r["result"])

# Split joints
r = call("/part", {"at": JOINT, "a": [-18, 6.75], "b": [-16, 6.75], "part": "A"})
check("part on unsplit joint rejected", not r["ok"], r)
check("split on", call("/split", {"at": JOINT, "on": True})["result"] == "OK")
check("split listed", any(s["at"] == JOINT for s in call("/bridge")["splits"]), call("/bridge")["splits"])
check("split again is unchanged", call("/split", {"at": JOINT, "on": True})["result"] == "UNCHANGED")

# Phases
probe = call("/phase", {"phase": 0})
if probe["failed"] and probe["failures"][0]["why"] == "HYDRAULIC_CONTROLLER_DISABLED":
    print("SKIP phase editing: controller disabled on this level")
else:
    phases_of = lambda point: piston_at(point)["phases"]
    r = call("/phase", {"phase": 0, "pistons": [P1], "splits": [JOINT]})
    check("phase 0 exact assignment", r["failed"] == 0, r)
    check("P1 in phase 0", 0 in phases_of(P1["b"]), phases_of(P1["b"]))
    check("P2 removed from phase 0", 0 not in phases_of(P2["b"]), phases_of(P2["b"]))
    r = call("/phase", {"phase": 1, "pistons": [], "splits": []})
    check("phase 1 emptied", r["failed"] == 0, r)
    check("P1 out of phase 1", 1 not in phases_of(P1["b"]), phases_of(P1["b"]))
    states = next(s for s in call("/bridge")["splits"] if s["at"] == JOINT)["phases"]
    check("split only in the phases that kept it", "0" in states and "1" not in states, states)
    call("/phase", {"phase": 2, "none": True})
    row = call("/bridge")["phases"][2]
    check("none clears phase and stops new additions", row["pistons"] == 0 and not row["acceptNew"], row)
    call("/phase", {"phase": 2, "all": True})
    row = call("/bridge")["phases"][2]
    check("all fills phase and accepts new additions", row["pistons"] == 2 and row["acceptNew"], row)
    r = call("/phase", {"phase": 9})
    check("unknown phase rejected", r["failures"][0]["why"] == "NO_SUCH_PHASE", r)
    r = call("/phase", {"phase": 0, "splits": [[-18, 6.75]]})
    check("unsplit joint rejected in phase", r["failures"][0]["why"] == "NOT_A_SPLIT_JOINT", r)

    # Three-way joints
    was = call("/bridge")["threeWay"]
    call("/three-way", {"on": True})
    r = call("/part", {"at": JOINT, "a": [-18, 6.75], "b": [-16, 6.75], "part": "C"})
    check("edge moved to part C", r["ok"], r)
    edge = next(e for e in call("/bridge")["edges"] if e["a"] == [-18, 6.75] and e["b"] == JOINT or e["b"] == [-18, 6.75] and e["a"] == JOINT)
    check("part C recorded on the edge", "C" in (edge["partA"], edge["partB"]), edge)
    r = call("/phase", {"phase": 0, "pistons": [P1], "splits": [{"at": JOINT, "state": "C_SPLIT_ONLY"}]})
    check("three-way state accepted", r["failed"] == 0, r)
    states = next(s for s in call("/bridge")["splits"] if s["at"] == JOINT)["phases"]
    check("three-way state stored", states.get("0") == "C_SPLIT_ONLY", states)
    call("/three-way", {"on": was})

check("split off", call("/split", {"at": JOINT, "on": False})["result"] == "OK")
check("split removed", not any(s["at"] == JOINT for s in call("/bridge")["splits"]))

# Simulation controls
for _ in range(40):
    r = call("/sim/start", {})
    if r.get("error") != "camera busy":
        break
    time.sleep(0.25)
for _ in range(60):
    s = call("/status")
    if s["simulating"] and not s["cameraBusy"]:
        break
    time.sleep(0.1)
call("/sim/run-until", {"t": 1.0})
for _ in range(120):
    s = call("/status")
    if s["paused"]:
        break
    time.sleep(0.05)
check("run-until paused the sim", s["paused"], s)
check("paused close to simT=1.0", 1.0 <= s["simT"] < 1.1, s["simT"])
t0 = s["simT"]
time.sleep(0.5)
check("clock stays still while paused", call("/status")["simT"] == t0, call("/status")["simT"])
check("explicit unpause", call("/sim/pause", {"on": False})["paused"] is False)
time.sleep(0.4)
check("clock moves after unpause", call("/status")["simT"] > t0)
check("explicit pause", call("/sim/pause", {"on": True})["paused"] is True)
check("pause is idempotent", call("/sim/pause", {"on": True})["paused"] is True)
frame = call("/sim/frame")
check("frame reports joints, edges and hydraulics", frame["joints"] and frame["edges"] and "stage" in frame["hydraulics"], list(frame))
cam = call("/camera", {"view": "SIM_CENTER", "seconds": 0.2})
check("camera preset accepted", "error" not in cam, cam)
time.sleep(0.5)
call("/sim/pause", {"on": False})
for _ in range(30):
    r = call("/sim/stop", {})
    if r.get("state") == "BUILD" or call("/status")["state"] == "BUILD":
        break
    time.sleep(0.25)
check("back in build mode", call("/status")["state"] == "BUILD", call("/status"))

call("/clear", {})
print("\n%d failure(s)" % len(fails), fails)
