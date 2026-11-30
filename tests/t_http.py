"""The HTTP API must refuse anything a web page could send, and request file names must stay in the data folder."""
import http.client
import json
import os
import sys

sys.path.insert(0, os.path.join(os.path.dirname(__file__), ".."))
from pb import call  # noqa: E402

sys.stdout.reconfigure(encoding="utf-8")
PORT = int(os.environ.get("PB3_PORT", "18766"))
failures = 0


def raw(method, path, headers=None, body=None, host="127.0.0.1:%d" % PORT):
    conn = http.client.HTTPConnection("127.0.0.1", PORT, timeout=20)
    conn.putrequest(method, path, skip_host=True, skip_accept_encoding=True)
    if host is not None:
        conn.putheader("Host", host)
    data = None if body is None else json.dumps(body).encode()
    for k, v in (headers or {}).items():
        conn.putheader(k, v)
    if data is not None:
        conn.putheader("Content-Length", str(len(data)))
    conn.endheaders(data)
    res = conn.getresponse()
    text = res.read().decode("utf-8", "replace")
    conn.close()
    return res.status, text


def check(name, ok, detail=""):
    global failures
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else "  " + str(detail)))
    failures += not ok


st, _ = raw("GET", "/status")
check("plain GET of a read-only path works", st == 200, st)
st, text = raw("POST", "/clear", {"Origin": "https://example.com", "Content-Type": "text/plain"}, {})
check("POST with an Origin header is refused", st == 403, (st, text))
st, text = raw("GET", "/clear")
check("GET of a write path is refused", st == 405, (st, text))
st, text = raw("GET", "/status", host="evil.example:%d" % PORT)
check("foreign Host is refused", st == 403, (st, text))
st, text = raw("OPTIONS", "/status")
check("OPTIONS is refused", st == 405, (st, text))
st, text = raw("GET", "/snapshot/list")
check("snapshot list stays readable by GET", st == 200, (st, text))

for name in (r"..\..\escape_test", r"C:\escape_test", "../escape_test", "...."):
    res = call("/shot", {"name": name})
    path = res.get("path", "")
    inside = os.path.basename(os.path.dirname(path)) == "shots" and "escape" not in os.path.dirname(path)
    check("shot name %r stays in shots/" % name, inside, path)
    if path and inside and os.path.exists(path):
        os.remove(path)

print("\ntotal failures:", failures)
