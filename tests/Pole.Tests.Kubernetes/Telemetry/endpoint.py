# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""An address inside the cluster. It counts the requests on each of its two ports by the token that they carry."""
import http.server
import json
import threading
import time

lock = threading.Lock()
requests = {}


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def answer(self, body):
        self.send_response(200)
        self.send_header("content-length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        self.rfile.read(int(self.headers.get("content-length", 0)))
        with lock:
            seen = requests.setdefault((self.server.server_port, self.headers.get("x-token", "")), [0, 0])
            seen[0] += 1
            seen[1] = time.time()
        # An empty answer is a valid one in protobuf.
        self.answer(b"")

    def do_GET(self):
        with lock:
            state = {"now": time.time(), "requests": [
                {"port": port, "token": token, "count": count, "last": last}
                for (port, token), (count, last) in requests.items()]}
        self.answer(json.dumps(state).encode())

    def log_message(self, *arguments):
        pass


servers = [http.server.ThreadingHTTPServer(("0.0.0.0", port), Handler) for port in (8080, 8081)]
threading.Thread(target=servers[1].serve_forever, daemon=True).start()
servers[0].serve_forever()
