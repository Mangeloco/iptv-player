"""Tiny mock Xtream Codes panel for local UI testing.

Serves player_api.php, xmltv.php and live streams. Live = one ffmpeg encoder (testsrc2 + tone, real-time, continuous
timestamps) broadcast to every client from a ring buffer, the way a real panel works: a new connection joins at the
live point with a ~2 s burst.

Chaos mode emulates a provider under heavy load. Each live connection gets a random event every 8-20 s:
  drop  - server closes the connection
  stall - socket stays open but no bytes for 6 s
  slow  - delivers at ~40% of real time for 12 s
usage: python mock_xtream.py [port] [--chaos drop,stall,slow] [--seed N]
Falls back to looping test.ts when ffmpeg isn't found.
"""
import json, os, random, socket, subprocess, sys, threading, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse, parse_qs

args = sys.argv[1:]
PORT = int(args[0]) if args and args[0].isdigit() else 8089
CHAOS = []
if "--chaos" in args:
    CHAOS = [c for c in args[args.index("--chaos") + 1].split(",") if c]
if "--seed" in args:
    random.seed(int(args[args.index("--seed") + 1]))
HERE = os.path.dirname(os.path.abspath(__file__))
TS = os.path.join(HERE, "test.ts")
FFMPEG = next((p for p in (os.path.join(HERE, "..", "..", "ffmpeg.exe"), "ffmpeg") if os.path.exists(p) or p == "ffmpeg"), None)


def log(*a):
    print(time.strftime("%H:%M:%S"), *a, flush=True)


class Broadcaster:
    CHUNK = 188 * 100

    def __init__(self):
        self.chunks = []      # (seq, bytes)
        self.seq = 0
        self.cv = threading.Condition()
        self.ok = False

    def start(self):
        cmd = [FFMPEG, "-hide_banner", "-loglevel", "error", "-re",
               "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=25",
               "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000",
               "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-g", "50",
               "-b:v", "2500k", "-maxrate", "2500k", "-bufsize", "2500k",
               "-c:a", "aac", "-b:a", "128k", "-f", "mpegts", "pipe:1"]
        try:
            self.p = subprocess.Popen(cmd, stdout=subprocess.PIPE, stdin=subprocess.DEVNULL)
        except Exception as e:
            log("ffmpeg not available, falling back to test.ts loop:", e)
            return
        self.ok = True
        threading.Thread(target=self._pump, daemon=True).start()

    def _pump(self):
        while True:
            b = self.p.stdout.read(self.CHUNK)
            if not b:
                log("ffmpeg ended"); self.ok = False; return
            with self.cv:
                self.seq += 1
                self.chunks.append((self.seq, b))
                if len(self.chunks) > 3000:
                    del self.chunks[:1000]
                self.cv.notify_all()

    def burst_start(self, seconds=2.0):
        # ~2.6 Mbps -> ~330 KB/s -> ~17 chunks/s
        with self.cv:
            return max(1, self.seq - int(17 * seconds))

    def get(self, seq, timeout=5):
        with self.cv:
            if seq > self.seq:
                self.cv.wait(timeout)
            if not self.chunks:
                return seq, None
            first = self.chunks[0][0]
            if seq < first:
                seq = first
            if seq > self.seq:
                return seq, None
            return seq + 1, self.chunks[seq - first][1]


BC = Broadcaster()
CONN = [0]


def xmltv():
    now = int(time.time())
    def t(ts): return time.strftime("%Y%m%d%H%M%S +0000", time.gmtime(ts))
    out = ['<?xml version="1.0" encoding="UTF-8"?><tv>']
    for cid in ("ch1.test", "ch2.test", "ch3.test"):
        out.append(f'<channel id="{cid}"><display-name>{cid}</display-name></channel>')
    titles = ["Morning Show", "Big Match: Lions vs Tigers", "Evening News", "Late Movie"]
    for cid in ("ch1.test", "ch2.test", "ch3.test"):
        start = now - 1500
        for i, title in enumerate(titles):
            stop = start + 3600
            out.append(f'<programme start="{t(start)}" stop="{t(stop)}" channel="{cid}"><title>{title} {i+1}</title><desc>Test programme</desc></programme>')
            start = stop
    out.append("</tv>")
    return "\n".join(out).encode()


class H(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.0"

    def log_message(self, *a): pass

    def _json(self, obj):
        body = json.dumps(obj).encode()
        self.send_response(200); self.send_header("Content-Type", "application/json"); self.send_header("Content-Length", str(len(body))); self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        u = urlparse(self.path); q = parse_qs(u.query)
        if u.path == "/player_api.php":
            action = q.get("action", [""])[0]
            if action == "":
                return self._json({"user_info": {"auth": 1, "status": "Active", "username": "test", "exp_date": "1800000000", "max_connections": "1"}, "server_info": {"url": "127.0.0.1", "port": str(PORT)}})
            if action == "get_live_categories":
                return self._json([{"category_id": "1", "category_name": "Sports", "parent_id": 0}, {"category_id": "2", "category_name": "News", "parent_id": 0}])
            if action == "get_live_streams":
                return self._json([
                    {"num": 1, "name": "Test Sports HD", "stream_type": "live", "stream_id": 1, "stream_icon": "", "epg_channel_id": "ch1.test", "category_id": "1", "tv_archive": 0},
                    {"num": 2, "name": "Test Arena", "stream_type": "live", "stream_id": 2, "stream_icon": "", "epg_channel_id": "ch2.test", "category_id": "1", "tv_archive": 0},
                    {"num": 3, "name": "No-EPG Channel", "stream_type": "live", "stream_id": 3, "stream_icon": "", "epg_channel_id": "", "category_id": "1", "tv_archive": 0},
                ])
            return self._json([])
        if u.path == "/xmltv.php":
            body = xmltv()
            self.send_response(200); self.send_header("Content-Type", "application/xml"); self.send_header("Content-Length", str(len(body))); self.end_headers()
            self.wfile.write(body); return
        if u.path.startswith("/live/"):
            return self._live()
        self.send_response(404); self.end_headers()

    def _live(self):
        CONN[0] += 1; cid = CONN[0]
        self.send_response(200); self.send_header("Content-Type", "video/mp2t"); self.end_headers()
        log(f"conn {cid}: open ({self.headers.get('User-Agent')})")
        try:
            if not BC.ok:
                while True:
                    with open(TS, "rb") as f:
                        while chunk := f.read(188 * 64):
                            self.wfile.write(chunk); time.sleep(0.004)
            seq = BC.burst_start()
            next_event = time.time() + random.uniform(8, 20)
            slow_until = 0
            while True:
                now = time.time()
                if CHAOS and now >= next_event:
                    ev = random.choice(CHAOS)
                    next_event = now + random.uniform(8, 20)
                    if ev == "drop":
                        log(f"conn {cid}: CHAOS drop"); self.connection.shutdown(socket.SHUT_RDWR); return
                    if ev == "stall":
                        log(f"conn {cid}: CHAOS stall 6 s"); time.sleep(6)
                        with BC.cv: seq = BC.seq   # provider skips to live point after the stall
                    if ev == "slow":
                        log(f"conn {cid}: CHAOS slow 12 s"); slow_until = now + 12
                seq, b = BC.get(seq)
                if b is None:
                    continue
                self.wfile.write(b)
                if now < slow_until:
                    time.sleep(1 / 17 * 2.5)  # ~40% of real time
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, OSError):
            log(f"conn {cid}: closed by client")
            return


if __name__ == "__main__":
    BC.start()
    log(f"mock xtream on :{PORT}  chaos={CHAOS or 'off'}  live={'ffmpeg' if BC.ok else 'test.ts loop'}")
    ThreadingHTTPServer(("127.0.0.1", PORT), H).serve_forever()
