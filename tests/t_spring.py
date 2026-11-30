"""Acceptance checks for the spring slider. Run in build mode on a level with springs."""
import math
import os
import sys

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from pb import call  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")
fails = []


def check(label, cond, detail=""):
    print(("PASS " if cond else "FAIL ") + label + ("" if cond else "  -> " + str(detail)))
    if not cond:
        fails.append(label)


call("/clear", {})
anchors = [j for j in call("/bridge")["joints"] if j["anchor"] and not j["noBuild"]]
print("anchors:", [(j["x"], j["y"]) for j in anchors])

edge = None
for anchor in anchors:
    for deg in range(0, 360, 30):
        tip = [round(anchor["x"] + 1.5 * math.cos(math.radians(deg)), 3), round(anchor["y"] + 1.5 * math.sin(math.radians(deg)), 3)]
        r = call("/build", {"edges": [{"m": "SPRING", "a": [anchor["x"], anchor["y"]], "b": tip}]})
        if r["placed"]:
            edge = {"a": [anchor["x"], anchor["y"]], "b": tip}
            break
    if edge:
        break
check("spring placed", edge is not None)
print("   edge:", edge)


def free():
    return call("/bridge")["springs"][0]["free"]


check("new spring has free length 1.0", free() == 1.0, free())
r = call("/spring", {**edge, "free": 1.5})
print("   result:", r["result"])
if r["result"] == "FAIL_SPRING_ADJUST_NOT_ALLOWED":
    print("SKIP slider: adjustments are disabled on this level, and the guard refused correctly")
else:
    check("spring command ok", r["ok"], r)
    check("free length 1.5 applied", free() == 1.5, free())
    check("undo slider ok", call("/undo", {})["ok"])
    check("undo restored 1.0", free() == 1.0, free())
    check("redo slider ok", call("/redo", {})["ok"])
    check("redo restored 1.5", free() == 1.5, free())
    check("shorten ok", call("/spring", {**edge, "free": 0.5})["ok"])
    check("free length 0.5 applied", free() == 0.5, free())
    r = call("/spring", {**edge, "free": 3.0})
    check("over-range clamps to 2.0", r["ok"] and free() == 2.0, free())

r = call("/build", {"edges": [{"m": "WOOD", "a": edge["b"], "b": [edge["b"][0] + 0.8, edge["b"][1] + 0.6]}]})
if r["placed"]:
    r = call("/spring", {"a": edge["b"], "b": [edge["b"][0] + 0.8, edge["b"][1] + 0.6], "free": 1.5})
    check("spring command on wood rejected", not r["ok"], r)

call("/clear", {})
print("\n%d failure(s)" % len(fails), fails)
