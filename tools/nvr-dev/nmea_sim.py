#!/usr/bin/env python3
"""NMEA 0183 GPS simulator over TCP, for testing CamWall NVR's GPS time source ("gps": "tcp:127.0.0.1:<port>").
A development tool only: not shipped.

Every second it sends $GPRMC, $GPGGA, $GPGSA and $GPZDA for this computer's time plus --offset-ms (so the NVR sees
its own clock as -offset ms off), --delay-ms after the top of the second, as a real receiver does.
--gpsd serves gpsd-style JSON (TPV, SKY and TOFF) instead, after the client's ?WATCH.
--nofix sends sentences with no fix (status V, quality 0).

    python nmea_sim.py --port 19220 --offset-ms 0
"""
import argparse, datetime, json, socket, threading, time

ap = argparse.ArgumentParser()
ap.add_argument("--port", type=int, default=19220)
ap.add_argument("--offset-ms", type=int, default=0)
ap.add_argument("--delay-ms", type=int, default=150)
ap.add_argument("--gpsd", action="store_true")
ap.add_argument("--nofix", action="store_true")
args = ap.parse_args()

def ck(s):
    c = 0
    for ch in s:
        c ^= ord(ch)
    return "$%s*%02X\r\n" % (s, c)

def sentences(t):
    hms = t.strftime("%H%M%S") + ".00"
    dmy = t.strftime("%d%m%y")
    st, q, mode = ("V", 0, 1) if args.nofix else ("A", 1, 3)
    return [ck("GPRMC,%s,%s,3335.1234,N,11741.5678,W,0.0,0.0,%s,,,A" % (hms, st, dmy)),
            ck("GPGGA,%s,3335.1234,N,11741.5678,W,%d,09,0.9,120.0,M,-33.0,M,," % (hms, q)),
            ck("GPGSA,A,%d,01,03,06,09,12,17,19,22,28,,,,1.5,0.9,1.2" % mode),
            ck("GPZDA,%s,%02d,%02d,%04d,00,00" % (hms, t.day, t.month, t.year))]

def serve(conn):
    try:
        if args.gpsd:
            conn.sendall(b'{"class":"VERSION","release":"3.25","rev":"sim","proto_major":3,"proto_minor":15}\n')
            conn.settimeout(10)
            conn.recv(1024)   # ?WATCH
        while True:
            now = time.time() + args.offset_ms / 1000.0
            nxt = int(now) + 1
            time.sleep(max(0, nxt - now + args.delay_ms / 1000.0))
            t = datetime.datetime.fromtimestamp(nxt, datetime.timezone.utc)
            if args.gpsd:
                tpv = {"class": "TPV", "mode": 1 if args.nofix else 3, "time": t.strftime("%Y-%m-%dT%H:%M:%S.000Z"), "lat": 33.585, "lon": -117.693}
                sky = {"class": "SKY", "uSat": 0 if args.nofix else 9, "nSat": 12}
                clock = time.time()
                real = clock + args.offset_ms / 1000.0
                toff = {"class": "TOFF", "real_sec": int(real), "real_nsec": int((real % 1) * 1e9), "clock_sec": int(clock), "clock_nsec": int((clock % 1) * 1e9)}
                lines = [json.dumps(tpv), json.dumps(sky)] + ([] if args.nofix else [json.dumps(toff)])
                conn.sendall(("\n".join(lines) + "\n").encode())
            else:
                conn.sendall("".join(sentences(t)).encode("ascii"))
    except Exception as e:
        print("client gone:", e, flush=True)
    finally:
        conn.close()

srv = socket.socket()
srv.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
srv.bind(("127.0.0.1", args.port))
srv.listen(4)
print("NMEA simulator on port", args.port, "(gpsd JSON)" if args.gpsd else "(raw NMEA)", "offset", args.offset_ms, "ms", flush=True)
while True:
    c, a = srv.accept()
    print("client", a, flush=True)
    threading.Thread(target=serve, args=(c,), daemon=True).start()
