#!/usr/bin/env python3
"""Mock ONVIF camera with Profile G (recording search and replay), for testing CamWall NVR without a real camera.
A development tool only: not shipped.

Answers the SOAP calls the NVR makes: GetSystemDateAndTime / SetSystemDateAndTime (the clock keeper),
GetDeviceInformation, GetServices (device, media, search, replay), GetRecordingSummary, FindRecordings,
GetRecordingSearchResults, EndSearch and GetReplayUri. The replay URI points at an RTSP server you run yourself,
for example mediamtx with a looping file published to it:

    ffmpeg -re -stream_loop -1 -i clip.mp4 -c copy -f rtsp rtsp://127.0.0.1:18554/nvrtest_replay
    python mock_profile_g.py --port 19210 --replay rtsp://127.0.0.1:18554/nvrtest_replay --offset-ms 4000

The camera's clock runs --offset-ms ahead of this computer's (negative: behind). POST /control?offset=<ms> changes it
(a step, as when someone sets the camera's clock), GET /control shows the state, GET /log the requests seen.
Authentication is not checked (any WS-Security login is accepted); --require-auth answers 401-style faults to
calls without a UsernameToken.
"""
import argparse, datetime, json, re, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, default=19210)
ap.add_argument("--replay", default="rtsp://127.0.0.1:18554/nvrtest_replay")
ap.add_argument("--offset-ms", type=int, default=0)
ap.add_argument("--tz", default="PST8PDT,M3.2.0,M11.1.0")
ap.add_argument("--hours", type=float, default=6, help="footage on the card: this many hours before now")
ap.add_argument("--no-search", action="store_true", help="no Profile G (to test the vendor fallbacks)")
ap.add_argument("--not-recording", action="store_true", help="the card has footage but isn't recording now")
ap.add_argument("--require-auth", action="store_true")
args = ap.parse_args()

state = {"offset": args.offset_ms, "log": []}
lock = threading.Lock()

def cam_now():
    return datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(milliseconds=state["offset"])

def iso(t):
    return t.strftime("%Y-%m-%dT%H:%M:%SZ")

def env(body):
    return ('<?xml version="1.0" encoding="UTF-8"?><s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" '
            'xmlns:tt="http://www.onvif.org/ver10/schema" xmlns:tds="http://www.onvif.org/ver10/device/wsdl" '
            'xmlns:tse="http://www.onvif.org/ver10/search/wsdl" xmlns:trp="http://www.onvif.org/ver10/replay/wsdl">'
            '<s:Body>' + body + '</s:Body></s:Envelope>')

def fault(reason, code="ter:ActionNotSupported"):
    return env('<s:Fault><s:Code><s:Value>s:Sender</s:Value><s:Subcode><s:Value>' + code + '</s:Value></s:Subcode></s:Code>'
               '<s:Reason><s:Text xml:lang="en">' + reason + '</s:Text></s:Reason></s:Fault>')

def dt_xml(t):
    return ('<tt:Time><tt:Hour>%d</tt:Hour><tt:Minute>%d</tt:Minute><tt:Second>%d</tt:Second></tt:Time>'
            '<tt:Date><tt:Year>%d</tt:Year><tt:Month>%d</tt:Month><tt:Day>%d</tt:Day></tt:Date>') % (t.hour, t.minute, t.second, t.year, t.month, t.day)

class H(BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def reply(self, code, text, ctype="application/soap+xml; charset=utf-8"):
        b = text.encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(b)))
        self.end_headers()
        self.wfile.write(b)

    def do_GET(self):
        if self.path.startswith("/control"):
            self.reply(200, json.dumps({"offsetMs": state["offset"], "cameraUtc": iso(cam_now())}), "application/json")
        elif self.path.startswith("/log"):
            with lock:
                self.reply(200, json.dumps(state["log"][-500:], indent=1), "application/json")
        else:
            self.reply(404, "not found", "text/plain")

    def do_POST(self):
        n = int(self.headers.get("Content-Length") or 0)
        body = self.rfile.read(n).decode("utf-8", "replace")
        if self.path.startswith("/control"):
            m = re.search(r"offset=(-?\d+)", self.path)
            if m:
                state["offset"] = int(m.group(1))
            self.reply(200, json.dumps({"offsetMs": state["offset"]}), "application/json")
            return
        m = re.search(r"<s(?:oap)?:Body[^>]*>\s*<(?:\w+:)?(\w+)", body) or re.search(r"Body>\s*<(?:\w+:)?(\w+)", body)
        op = m.group(1) if m else "?"
        authed = "UsernameToken" in body
        with lock:
            state["log"].append({"t": time.time(), "path": self.path, "op": op, "auth": authed, "body": body[-600:] if op in ("GetReplayUri", "FindRecordings") else None})
        print(time.strftime("%H:%M:%S"), self.path, op, "auth" if authed else "", flush=True)
        if args.require_auth and not authed and op not in ("GetSystemDateAndTime",):
            self.reply(400, fault("Sender not authorized", "ter:NotAuthorized"))
            return
        host = self.headers.get("Host") or ("127.0.0.1:%d" % args.port)
        now = cam_now()
        earliest = now - datetime.timedelta(hours=args.hours)
        latest = now - datetime.timedelta(minutes=30) if args.not_recording else now
        rec_status = "Stopped" if args.not_recording else "Recording"
        if op == "GetSystemDateAndTime":
            loc = now - datetime.timedelta(hours=8)
            self.reply(200, env('<tds:GetSystemDateAndTimeResponse><tds:SystemDateAndTime><tt:DateTimeType>Manual</tt:DateTimeType>'
                                '<tt:DaylightSavings>false</tt:DaylightSavings><tt:TimeZone><tt:TZ>' + args.tz + '</tt:TZ></tt:TimeZone>'
                                '<tt:UTCDateTime>' + dt_xml(now) + '</tt:UTCDateTime><tt:LocalDateTime>' + dt_xml(loc) + '</tt:LocalDateTime>'
                                '</tds:SystemDateAndTime></tds:GetSystemDateAndTimeResponse>'))
        elif op == "SetSystemDateAndTime":
            g = lambda tag: int(re.search(r"<(?:\w+:)?" + tag + r">\s*(\d+)", body).group(1))
            try:
                t = datetime.datetime(g("Year"), g("Month"), g("Day"), g("Hour"), g("Minute"), g("Second"), tzinfo=datetime.timezone.utc)
                state["offset"] = int((t - datetime.datetime.now(datetime.timezone.utc)).total_seconds() * 1000)
                print("  clock set, offset now", state["offset"], "ms", flush=True)
            except Exception as e:
                print("  set failed", e, flush=True)
            self.reply(200, env('<tds:SetSystemDateAndTimeResponse/>'))
        elif op == "GetDeviceInformation":
            self.reply(200, env('<tds:GetDeviceInformationResponse><tds:Manufacturer>MockCam</tds:Manufacturer><tds:Model>ProfileG-1</tds:Model>'
                                '<tds:FirmwareVersion>1.0</tds:FirmwareVersion><tds:SerialNumber>MOCK0001</tds:SerialNumber><tds:HardwareId>1</tds:HardwareId>'
                                '</tds:GetDeviceInformationResponse>'))
        elif op == "GetServices":
            svc = lambda ns, path: ('<tds:Service><tds:Namespace>' + ns + '</tds:Namespace><tds:XAddr>http://' + host + path + '</tds:XAddr>'
                                    '<tds:Version><tt:Major>2</tt:Major><tt:Minor>40</tt:Minor></tds:Version></tds:Service>')
            s = svc("http://www.onvif.org/ver10/device/wsdl", "/onvif/device_service") + svc("http://www.onvif.org/ver10/media/wsdl", "/onvif/media_service")
            if not args.no_search:
                s += svc("http://www.onvif.org/ver10/search/wsdl", "/onvif/search_service") + svc("http://www.onvif.org/ver10/replay/wsdl", "/onvif/replay_service")
            self.reply(200, env('<tds:GetServicesResponse>' + s + '</tds:GetServicesResponse>'))
        elif args.no_search:
            self.reply(400, fault("not supported"))
        elif op == "GetRecordingSummary":
            self.reply(200, env('<tse:GetRecordingSummaryResponse><tse:Summary><tt:DataFrom>' + iso(earliest) + '</tt:DataFrom><tt:DataUntil>' + iso(latest) +
                                '</tt:DataUntil><tt:NumberRecordings>1</tt:NumberRecordings></tse:Summary></tse:GetRecordingSummaryResponse>'))
        elif op == "FindRecordings":
            self.reply(200, env('<tse:FindRecordingsResponse><tse:SearchToken>search-1</tse:SearchToken></tse:FindRecordingsResponse>'))
        elif op == "GetRecordingSearchResults":
            self.reply(200, env('<tse:GetRecordingSearchResultsResponse><tse:ResultList><tt:SearchState>Completed</tt:SearchState>'
                                '<tt:RecordingInformation><tt:RecordingToken>REC_MAIN</tt:RecordingToken><tt:Source><tt:SourceId>cam1</tt:SourceId>'
                                '<tt:Name>Main</tt:Name></tt:Source><tt:EarliestRecording>' + iso(earliest) + '</tt:EarliestRecording><tt:LatestRecording>' + iso(latest) +
                                '</tt:LatestRecording><tt:Content>SD card</tt:Content><tt:RecordingStatus>' + rec_status + '</tt:RecordingStatus>'
                                '</tt:RecordingInformation></tse:ResultList></tse:GetRecordingSearchResultsResponse>'))
        elif op == "EndSearch":
            self.reply(200, env('<tse:EndSearchResponse><tse:Endpoint>' + iso(now) + '</tse:Endpoint></tse:EndSearchResponse>'))
        elif op == "GetReplayUri":
            self.reply(200, env('<trp:GetReplayUriResponse><trp:Uri>' + args.replay + '</trp:Uri></trp:GetReplayUriResponse>'))
        else:
            self.reply(400, fault("unknown operation " + op))

print("mock ONVIF Profile G camera on port", args.port, "replay", args.replay, "offset", args.offset_ms, "ms", flush=True)
ThreadingHTTPServer(("127.0.0.1", args.port), H).serve_forever()
