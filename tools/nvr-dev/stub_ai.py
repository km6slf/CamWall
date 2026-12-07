#!/usr/bin/env python3
"""A stand-in for CamWall AI, for testing CamWall NVR's service contracts. A development tool only: not shipped.

It shares a secret with the NVR the way an introduction from CamWall does. Put the AI peer in the NVR's
<home>/data/peers.json before starting the NVR (the secret may be plain base64url; the NVR encrypts it on save):

    {"myId": "nvr_test", "peers": [{"id": "ai_stub", "kind": "ai", "name": "Stub AI", "serviceUrl": "http://127.0.0.1:19203",
      "viewerUrl": "http://127.0.0.1:19203", "secret": "<base64url of 32 random bytes>"}]}

    python stub_ai.py --port 19203 --secret <same base64url> --nvr http://127.0.0.1:19201 --clock-offset-ms 0

Answers, checking the NVR's signature (X-CamWall-Peer/Time/Sig, HMAC-SHA256 over METHOD\\npathAndQuery\\nms\\nsha256(body)):
  GET  /api/svc/health          {ok, llm:{configured, kind, url, model, reachable, capabilities}} (--no-llm: configured false)
  POST /api/svc/shift-summary   {ok, text, eventIds, hourly:[...]} after --summary-delay seconds (--summary-404: 404)
  POST /api/svc/retention       {ok} (--retention-fail N: the first N calls answer 503, to test the NVR's retries)
  POST /api/svc/events, /api/svc/summaries and anything else: {ok}
Its clock runs --clock-offset-ms ahead of this computer's (in X-CamWall-Time and in the times it sends).
Test hooks (no signature): GET /log (calls received), POST /call {method, path, body} makes a signed call to the NVR
and returns the NVR's answer.
"""
import argparse, base64, hashlib, hmac, json, sys, threading, time, urllib.request, urllib.error
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, default=19203)
ap.add_argument("--secret", required=True)
ap.add_argument("--my-id", default="ai_stub")
ap.add_argument("--nvr", default="http://127.0.0.1:19201")
ap.add_argument("--clock-offset-ms", type=int, default=0)
ap.add_argument("--summary-delay", type=float, default=2)
ap.add_argument("--summary-404", action="store_true")
ap.add_argument("--no-llm", action="store_true")
ap.add_argument("--retention-fail", type=int, default=0)
args = ap.parse_args()

def b64d(s):
    s = s.replace("-", "+").replace("_", "/")
    return base64.b64decode(s + "=" * (-len(s) % 4))

SECRET = b64d(args.secret)
log, lock = [], threading.Lock()
retention_calls = [0]

def now_ms():
    return int(time.time() * 1000) + args.clock_offset_ms

def sign(method, path, ms, body):
    canon = method.upper() + "\n" + path + "\n" + str(ms) + "\n" + hashlib.sha256(body).hexdigest()
    return base64.urlsafe_b64encode(hmac.new(SECRET, canon.encode(), hashlib.sha256).digest()).decode().rstrip("=")

def call_nvr(method, path, body=None):
    data = b"" if body is None else json.dumps(body).encode()
    ms = now_ms()
    req = urllib.request.Request(args.nvr + path, data=data if method != "GET" else None, method=method)
    req.add_header("X-CamWall-Peer", args.my_id)
    req.add_header("X-CamWall-Time", str(ms))
    req.add_header("X-CamWall-Sig", sign(method, path, ms, data if method != "GET" else b""))
    if method != "GET":
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            return r.status, r.read().decode()
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode()

class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    def log_message(self, *a):
        pass

    def send(self, code, obj):
        b = json.dumps(obj).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(b)))
        self.send_header("X-CamWall-Time", str(now_ms()))
        self.end_headers()
        self.wfile.write(b)

    def body(self):
        n = int(self.headers.get("Content-Length") or 0)
        return self.rfile.read(n) if n else b""

    def handle_any(self, method):
        b = self.body()
        if self.path == "/log":
            with lock:
                return self.send(200, log)
        if self.path == "/call" and method == "POST":
            d = json.loads(b or b"{}")
            st, txt = call_nvr(d.get("method", "GET"), d["path"], d.get("body"))
            try:
                txt = json.loads(txt)
            except Exception:
                pass
            return self.send(200, {"status": st, "reply": txt})
        if self.path == "/api/status":
            return self.send(200, {"ok": True, "product": "CamWall AI (stub)", "kind": "ai"})
        if not self.path.startswith("/api/svc/"):
            return self.send(404, {"ok": False, "error": "not found"})
        ts, sig = self.headers.get("X-CamWall-Time"), self.headers.get("X-CamWall-Sig")
        good = ts is not None and sig is not None and hmac.compare_digest(sign(method, self.path, int(ts), b), sig)
        entry = {"t": time.time(), "method": method, "path": self.path, "peer": self.headers.get("X-CamWall-Peer"), "signed": good}
        try:
            entry["body"] = json.loads(b) if b else None
        except Exception:
            entry["body"] = b[:200].decode("utf-8", "replace")
        with lock:
            log.append(entry)
        print(time.strftime("%H:%M:%S"), method, self.path, "signed" if good else "BAD SIGNATURE", flush=True)
        if not good:
            return self.send(401, {"ok": False, "error": "bad signature"})
        name = self.path[len("/api/svc/"):].split("?")[0]
        if name == "health":
            llm = {"configured": not args.no_llm, "kind": "ollama", "url": "http://127.0.0.1:11434", "model": "stub-vision-7b", "reachable": not args.no_llm,
                   "capabilities": None if args.no_llm else {"acceptsVideo": False, "maxImages": 4, "contextLength": 8192, "avgSeconds": 3.5, "checked": True, "checkedUtc": now_ms() - 60000}}
            return self.send(200, {"ok": True, "product": "CamWall AI (stub)", "llm": llm})
        if name == "shift-summary":
            if args.summary_404:
                return self.send(404, {"ok": False, "error": "unknown service call"})
            d = json.loads(b or b"{}")
            time.sleep(args.summary_delay)
            # the NVR sends its own clock; replies are on this (the AI's) clock
            f, t = int(d.get("fromUtc") or 0) + args.clock_offset_ms, int(d.get("toUtc") or 0) + args.clock_offset_ms
            hourly = []
            h = f
            while h < t and len(hourly) < 48:
                hourly.append({"fromUtc": h, "toUtc": min(t, h + 3600000), "text": "Stub hour summary: quiet, %d minute(s)." % ((min(t, h + 3600000) - h) // 60000)})
                h += 3600000
            return self.send(200, {"ok": True, "text": "Stub shift summary for '%s': no incidents of note." % d.get("name"), "eventIds": [], "hourly": hourly, "model": "stub-vision-7b"})
        if name == "retention":
            retention_calls[0] += 1
            if retention_calls[0] <= args.retention_fail:
                return self.send(503, {"ok": False, "error": "busy (test)"})
            return self.send(200, {"ok": True})
        return self.send(200, {"ok": True})

    def do_GET(self):
        self.handle_any("GET")

    def do_POST(self):
        self.handle_any("POST")

print("stub CamWall AI on port", args.port, "as", args.my_id, flush=True)
ThreadingHTTPServer(("127.0.0.1", args.port), H).serve_forever()
