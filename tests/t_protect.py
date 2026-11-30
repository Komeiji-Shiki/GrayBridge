"""Visiting unfinished levels must not touch progress, and the guard must release by itself.

The campaign progress file is found under %USERPROFILE%\\AppData\\LocalLow\\Dry Cactus\\Poly Bridge 3\\Profiles;
set PB3_PROFILE_DIR to pick a profile folder when there is more than one.
"""
import glob
import hashlib
import os
import sys
import time

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from pb import call  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")


def progress_file():
    profile = os.environ.get("PB3_PROFILE_DIR")
    if not profile:
        root = os.path.join(os.environ["USERPROFILE"], "AppData", "LocalLow", "Dry Cactus", "Poly Bridge 3", "Profiles")
        found = sorted(glob.glob(os.path.join(root, "*", "progress")), key=os.path.getmtime)
        if not found:
            sys.exit("no profile with a progress file under " + root)
        return found[-1]
    return os.path.join(profile, "progress")


def digest(path):
    with open(path, "rb") as f:
        return hashlib.sha256(f.read()).hexdigest()


def open_level(level):
    call("/open", {"id": level})
    for _ in range(200):
        s = call("/status")
        if s["state"] == "BUILD" and s["level"] == level and s["pending"] == "INVALID" and not s["cameraBusy"]:
            return
        time.sleep(0.25)


LIVE = progress_file()
BEFORE = digest(LIVE)
for level in ("029", "124", "132", "022"):
    open_level(level)
    time.sleep(4)
    print("visited", level, "progress unchanged:", digest(LIVE) == BEFORE)

s = call("/status")
print("armed right after commands:", s["protectArmed"])
print("waiting for idle release...")
time.sleep(66)
s = call("/status")
print("armed after 66s idle:", s["protectArmed"])
print("progress unchanged at end:", digest(LIVE) == BEFORE)
