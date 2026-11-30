"""Acceptance checks for foundations and edit commands. Run in build mode on MM-10 (022)."""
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


def bridge():
    return call("/bridge")


def pillars():
    return [(p["x"], p["h"]) for p in bridge()["pillars"]]


def has_joint(x, y):
    return any(abs(j["x"] - x) < 0.01 and abs(j["y"] - y) < 0.01 for j in bridge()["joints"])


def pillar(x, h):
    return call("/pillar/add", {"x": x, "h": h})


call("/clear", {})
check("starts clean", pillars() == [] and len(bridge()["edges"]) == 0)

# Foundations: illegal
r = pillar(-30, 8)
check("outside bookends rejected", not r["ok"], r)
print("   reason:", r["result"])
r = pillar(15, 8)
check("inside terrain rejected", not r["ok"], r)
print("   reason:", r["result"])
r = pillar(-20, 8)
check("on land rejected", not r["ok"], r)
print("   reason:", r["result"])
check("rejections left nothing behind", pillars() == [], pillars())

# Foundations: legal
r = pillar(-5, 8.5)
check("legal foundation placed", r["ok"], r)
check("foundation listed at x=-5 h=8.5", pillars() == [(-5.0, 8.5)], pillars())
check("foundation created an anchor at its top", has_joint(-5, 8.5))
cost = bridge()["cost"]
check("foundation cost is 13000 + 900 per metre over 1.75", abs(cost - (13000 + 900 * 6.75)) < 1, cost)
r = pillar(-4.5, 8.5)
check("overlapping foundation rejected", not r["ok"], r)
print("   reason:", r["result"])

# Undo and redo
check("undo ok", call("/undo", {})["ok"])
check("undo removed foundation", pillars() == [], pillars())
check("undo removed its anchor", not has_joint(-5, 8.5))
check("redo ok", call("/redo", {})["ok"])
check("redo restored foundation", pillars() == [(-5.0, 8.5)], pillars())
check("redo restored its anchor", has_joint(-5, 8.5))

# Remove
check("remove ok", call("/pillar/remove", {"x": -5})["ok"])
check("remove cleared foundation", pillars() == [], pillars())
check("remove cleared its anchor", not has_joint(-5, 8.5))
check("cost back to zero", bridge()["cost"] == 0, bridge()["cost"])
check("add again ok", pillar(-5, 8.5)["ok"])

# Edge legality
r = call("/build", {"edges": [
    {"m": "ROAD", "a": [-15, 10], "b": [-13, 10]},
    {"m": "ROAD", "a": [-13, 10], "b": [-9, 10]},
    {"m": "HYDRAULICS", "a": [-13, 10], "b": [-11, 10]},
    {"m": "WOOD", "a": [-13, 10], "b": [-12, 8.5]},
]})
why = {tuple(f["edge"]["b"]): f["why"] for f in r["failures"]}
print("   build:", r["placed"], "placed;", why)
check("road within length placed, wood placed", r["placed"] == 2, r)
check("road over max length rejected", (-9, 10) in why, why)
check("zero-budget material rejected", (-11, 10) in why, why)

# Move
check("legal move ok", call("/move", {"at": [-12, 8.5], "to": [-12.25, 8.5]})["ok"])
check("moved joint is at new position", has_joint(-12.25, 8.5) and not has_joint(-12, 8.5))
r = call("/move", {"at": [-12.25, 8.5], "to": [-12.25, 6]})
check("move past max edge length rejected", not r.get("ok"), r)
check("rejected move restored position", has_joint(-12.25, 8.5))
r = call("/move", {"at": [-15, 10], "to": [-15, 9]})
check("anchor cannot move", "error" in r, r)
check("undo move ok", call("/undo", {})["ok"])
check("undo restored joint", has_joint(-12, 8.5), bridge()["joints"])

# Erase
r = call("/erase", {"edges": [{"a": [-13, 10], "b": [-12, 8.5]}], "joints": [[99, 99]]})
check("erase reports missing joint only", r["failed"] == 1, r)
check("erased edge is gone", len(bridge()["edges"]) == 1, bridge()["edges"])
check("orphan joint removed with its edge", not has_joint(-12, 8.5))
check("undo erase ok", call("/undo", {})["ok"])
check("undo restored edge", len(bridge()["edges"]) == 2, bridge()["edges"])

# Snapshot
before = bridge()
check("snapshot save", "path" in call("/snapshot/save", {"name": "test1"}))
call("/clear", {})
check("cleared before load", len(bridge()["edges"]) == 0 and pillars() == [])
r = call("/snapshot/load", {"name": "test1"})
check("snapshot load", "loaded" in r, r)
after = bridge()
check("snapshot restored edges", len(after["edges"]) == len(before["edges"]), after["edges"])
check("snapshot restored foundation", pillars() == [(-5.0, 8.5)], pillars())
check("snapshot restored cost", abs(after["cost"] - before["cost"]) < 1, (before["cost"], after["cost"]))
check("snapshot listed", "test1" in call("/snapshot/list"))

call("/clear", {})
print("\n%d failure(s)" % len(fails), fails)
