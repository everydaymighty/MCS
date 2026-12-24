"""Stands in for MCserver's local link (127.0.0.1:25583) for -Pselftest=skins.

Dev (the name of the development game's player) wears a green skin, Friend a slim blue one,
and OldFriend an old 64x32 one. Nobody else has a custom skin.
"""
import hashlib, json, struct, zlib
from http.server import BaseHTTPRequestHandler, HTTPServer


def png(w, h, rgb):
    def chunk(kind, data):
        return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind + data))
    rows = (b"\0" + bytes((*rgb, 255)) * w) * h
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0))
            + chunk(b"IDAT", zlib.compress(rows)) + chunk(b"IEND", b""))


SKINS = {
    "Dev": (png(64, 64, (0, 255, 0)), False),
    "Friend": (png(64, 64, (0, 0, 255)), True),
    "OldFriend": (png(64, 32, (255, 0, 0)), False),
}


class Link(BaseHTTPRequestHandler):
    def do_GET(self):
        by_name = {n.lower(): s[0] for n, s in SKINS.items()}
        name = self.path.removeprefix("/v2/skins/").lower()
        if self.path == "/v1/status":
            self.answer({"app": "MCserver", "version": "test", "me": {"mcName": "Dev"}})
        elif self.path == "/v2/skins":
            self.answer({"ok": True, "skins": {n: {"hash": hashlib.sha1(p).hexdigest(), "slim": s} for n, (p, s) in SKINS.items()}})
        elif self.path.startswith("/v2/skins/") and name in by_name:
            self.answer(by_name[name], "image/png")
        else:
            self.answer({"ok": False}, status=404)

    def answer(self, body, kind="application/json", status=200):
        if not isinstance(body, bytes):
            body = json.dumps(body).encode()
        self.send_response(status)
        self.send_header("Content-Type", kind)
        self.send_header("Content-Length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)


HTTPServer(("127.0.0.1", 25583), Link).serve_forever()
