#!/usr/bin/env python3
"""Command line client for the GrayBridge plugin (Poly Bridge 3).

Queries
    status | levels | levels-info [filter] | level [out.json] | bridge | frame | trace | report [--top 25]
Level and build
    open <id>
    clear
    build <blueprint.json> [--delay 0.1] [--clear]
        A blueprint is a list of edges, or an object with any of:
        pillars [{x,h}], edges [{m,a,b,scale?,free?}], splits [[x,y]],
        parts [{at,a,b,part}], phases [{phase,all?,none?,pistons?,splits?,acceptNew?}]
    pillar <x> <h> | pillar-rm <x>
    erase <spec.json>                    {edges:[{a,b}], joints:[[x,y]]}
    move <x> <y> <x2> <y2>
    split <x> <y> [off]
    piston <ax> <ay> <bx> <by> <scale>   target length 0.5..1.5
    spring <ax> <ay> <bx> <by> <free>    free length 0.5..2.0
    phase <spec.json>
    three-way <on|off>
    undo | redo
    snap-save <name> | snap-load <name> | snap-list
Simulation
    sim-start | sim-stop | pause [on|off] | run-until <t> | speed <0.1|0.2|0.5|1|2|3|5>
    wait [--timeout 90] [--top 25]
Presentation
    say <text> [--seconds 5] | shot [name]
    camera <view> | camera-at <x> <y> [size]
Other
    options protect <on|off>
    call <path> [json]                   raw access to any endpoint
"""
import argparse
import json
import os
import sys
import time
import urllib.request

BASE = "http://127.0.0.1:%s" % os.environ.get("PB3_PORT", "18766")
OPENER = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def call(path, body=None, timeout=170):
    data = None if body is None else json.dumps(body).encode("utf-8")
    req = urllib.request.Request(BASE + path, data=data, method="POST" if data is not None else "GET")
    with OPENER.open(req, timeout=timeout) as res:
        return json.loads(res.read().decode("utf-8"))


def show(obj):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False, indent=1) + "\n")


def load(path):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def flag(text):
    return text.lower() not in ("off", "false", "0")


def summarize(rep, top):
    keys = ("state", "level", "t", "passed", "failed", "hung", "breaks", "cost", "budget", "hydraulics")
    print({k: rep.get(k) for k in keys})
    for v in rep.get("vehicles", []):
        print("  vehicle", v["name"], "x=%.2f y=%.2f v=%.2f flag=%s stuck=%.1f" % (v["x"], v["y"], v["speed"], v["flag"], v["stuckFor"]))
    edges = rep.get("edges", [])
    print("  edges=%d broken=%d" % (len(edges), sum(1 for e in edges if e["broke"])))
    for e in edges[:top]:
        print("  %-16s %s -> %s len=%.2f max=%.3f@%.1f now=%+.3f%s" % (
            e["m"], e["a"], e["b"], e["len"], e["max"], e["tMax"], e["now"],
            "  BROKE@%.2f" % e["tBroke"] if e["broke"] else ""))


def budget_text(b):
    parts = ["$%s" % b.get("m_CashBudget", b.get("CashBudget"))]
    for key, label in (("RoadBudget", "road"), ("WoodBudget", "wood"), ("SteelBudget", "steel"), ("HydraulicBudget", "hyd"),
                       ("RopeBudget", "rope"), ("CableBudget", "cable"), ("SpringBudget", "spring"), ("PillarBudget", "pillar")):
        value = b.get(key)
        if value:
            parts.append("%s=%s" % (label, "inf" if value >= 100 else value))
    return " ".join(parts)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("cmd")
    ap.add_argument("args", nargs="*")
    ap.add_argument("--delay", type=float, default=0.0)
    ap.add_argument("--clear", action="store_true")
    ap.add_argument("--timeout", type=float, default=90)
    ap.add_argument("--top", type=int, default=25)
    ap.add_argument("--seconds", type=float, default=5)
    a = ap.parse_args()
    args = a.args
    num = lambda i: float(args[i])
    cmd = a.cmd

    if cmd in ("status", "bridge"):
        show(call("/" + cmd))
    elif cmd == "frame":
        show(call("/sim/frame"))
    elif cmd == "trace":
        show(call("/sim/trace"))
    elif cmd == "levels":
        for w in call("/levels"):
            print("[%s] %s  stars=%s" % (w["id"], w["name"], w["stars"]))
            for l in w["levels"]:
                print("   %-6s %-4s %-28s %s%s%s" % (l["id"], l["num"], l["name"],
                      "done " if l["done"] else "     ", "locked " if l["locked"] else "", "tutorial" if l["tutorial"] else ""))
    elif cmd == "levels-info":
        wanted = args[0] if args else None
        for r in call("/levels/info"):
            if "error" in r:
                print(r["id"], "ERROR", r["error"])
                continue
            text = budget_text(r["budget"])
            if wanted and wanted not in text and wanted != str(r["phases"]):
                continue
            print("%-5s %-7s %-22s %s phases=%d vehicles=%d zones=%d%s%s" % (r["id"], r["num"], r["name"], "done" if r["done"] else "    ",
                  r["phases"], r["vehicles"], r["buildZones"], " prebuilts" if r["prebuilts"] else "", " tutorial" if r["tutorial"] else ""), "|", text)
    elif cmd == "level":
        info = call("/level")
        if args:
            with open(args[0], "w", encoding="utf-8") as f:
                json.dump(info, f, ensure_ascii=False, indent=1)
            print("saved", args[0])
        else:
            show(info)
    elif cmd == "open":
        show(call("/open", {"id": args[0]}))
    elif cmd == "clear":
        show(call("/clear", {}))
    elif cmd == "build":
        data = load(args[0])
        body = dict(data) if isinstance(data, dict) else {"edges": data}
        body["delay"] = a.delay
        body["clear"] = a.clear or body.get("clear", False)
        show(call("/build", body))
    elif cmd == "pillar":
        show(call("/pillar/add", {"x": num(0), "h": num(1)}))
    elif cmd == "pillar-rm":
        show(call("/pillar/remove", {"x": num(0)}))
    elif cmd == "erase":
        show(call("/erase", load(args[0])))
    elif cmd == "move":
        show(call("/move", {"at": [num(0), num(1)], "to": [num(2), num(3)]}))
    elif cmd == "split":
        show(call("/split", {"at": [num(0), num(1)], "on": not (len(args) > 2 and args[2] == "off")}))
    elif cmd == "piston":
        show(call("/piston", {"a": [num(0), num(1)], "b": [num(2), num(3)], "scale": num(4)}))
    elif cmd == "spring":
        show(call("/spring", {"a": [num(0), num(1)], "b": [num(2), num(3)], "free": num(4)}))
    elif cmd == "phase":
        show(call("/phase", load(args[0])))
    elif cmd == "three-way":
        show(call("/three-way", {"on": flag(args[0])}))
    elif cmd in ("undo", "redo"):
        show(call("/" + cmd, {}))
    elif cmd == "snap-save":
        show(call("/snapshot/save", {"name": args[0]}))
    elif cmd == "snap-load":
        show(call("/snapshot/load", {"name": args[0]}))
    elif cmd == "snap-list":
        show(call("/snapshot/list"))
    elif cmd == "sim-start":
        show(call("/sim/start", {}))
    elif cmd == "sim-stop":
        show(call("/sim/stop", {}))
    elif cmd == "pause":
        show(call("/sim/pause", {"on": flag(args[0])} if args else {}))
    elif cmd == "run-until":
        show(call("/sim/run-until", {"t": num(0)}))
    elif cmd == "speed":
        show(call("/sim/speed", {"speed": num(0)}))
    elif cmd == "wait":
        end = time.time() + a.timeout
        while True:
            s = call("/status")
            if s["passed"] or s["failed"] or s["hung"] or s["state"] != "SIM" or time.time() > end:
                break
            time.sleep(0.25)
        summarize(call("/sim", {}), a.top)
    elif cmd == "report":
        summarize(call("/sim", {}), a.top)
    elif cmd == "say":
        show(call("/say", {"text": args[0], "seconds": a.seconds}))
    elif cmd == "shot":
        show(call("/shot", {"name": args[0]} if args else {}))
    elif cmd == "camera":
        show(call("/camera", {"view": args[0], "seconds": a.seconds if a.seconds != 5 else 0.5}))
    elif cmd == "camera-at":
        body = {"x": num(0), "y": num(1)}
        if len(args) > 2:
            body["size"] = num(2)
        show(call("/camera", body))
    elif cmd == "options":
        show(call("/options", {args[0]: flag(args[1])} if args else {}))
    elif cmd == "call":
        show(call(args[0], json.loads(args[1]) if len(args) > 1 else None))
    else:
        ap.error("unknown command " + cmd)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
