"""Block until the freshly started game has reached its main menu."""
import os
import sys
import time

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from pb import call  # noqa: E402

deadline = time.time() + 120
while time.time() < deadline:
    try:
        state = call("/status")["state"]
    except Exception:
        state = "ERROR"
    if state == "MAIN_MENU":
        time.sleep(3)
        print("menu ready")
        sys.exit(0)
    time.sleep(0.5)
sys.exit("main menu not reached")
