# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""An address inside the cluster. It counts requests by the token that they carry, on each of its PORTS.

POST /to/<address in hexadecimal>/... answers with a redirect to that address.
"""
import http.server
import json
import os
import threading
import time

lock = threading.Lock()
requests = {}


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def answer(self, status, body=b"", headers=()):
        self.send_response(status)
        for name, value in headers:
            self.send_header(name, value)
        self.send_header("content-length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        self.rfile.read(int(self.headers.get("content-length", 0)))
        parts = self.path.split("/", 3)
        redirected = parts[1] == "to"
        with lock:
            seen = requests.setdefault((self.headers.get("x-token", ""), redirected), [0, 0])
            seen[0] += 1
            seen[1] = time.time()
        if redirected:
            # 307 keeps the method and the body.
            self.answer(307, headers=[("location", f"{bytes.fromhex(parts[2]).decode()}/{parts[3]}")])
        else:
            # An empty answer is a valid one in protobuf.
            self.answer(200)

    def do_GET(self):
        with lock:
            state = {"now": time.time(), "requests": [
                {"token": token, "redirected": redirected, "count": count, "last": last}
                for (token, redirected), (count, last) in requests.items()]}
        self.answer(200, json.dumps(state).encode())

    def log_message(self, *arguments):
        pass


for port in os.environ.get("PORTS", "8080,8081").split(","):
    threading.Thread(target=http.server.ThreadingHTTPServer(("0.0.0.0", int(port)), Handler).serve_forever).start()
