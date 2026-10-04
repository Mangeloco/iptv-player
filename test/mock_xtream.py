"""Tiny mock Xtream Codes panel for local UI testing. Serves player_api.php, xmltv.php and one looping live stream."""
import json, os, sys, time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import urlparse, parse_qs

PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 8089
TS = os.path.join(os.path.dirname(__file__), "test.ts")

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
                return self._json({"user_info": {"auth": 1, "status": "Active", "username": "test", "exp_date": "1800000000"}, "server_info": {"url": "127.0.0.1", "port": str(PORT)}})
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
            # stream the TS file in a loop to emulate a live feed
            self.send_response(200); self.send_header("Content-Type", "video/mp2t"); self.end_headers()
            try:
                while True:
                    with open(TS, "rb") as f:
                        while chunk := f.read(188 * 64):
                            self.wfile.write(chunk)
                            time.sleep(0.004)  # ~3 MB/s pacing
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                return
        self.send_response(404); self.end_headers()

if __name__ == "__main__":
    print(f"mock xtream on :{PORT}", flush=True)
    ThreadingHTTPServer(("127.0.0.1", PORT), H).serve_forever()
