# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""A workload of the collector tests. It claims the identity in FORGED and numbers the records it sends."""
import http.server
import json
import os
import threading
import time
import urllib.request

started = time.monotonic()
name, otlp, sink = os.environ["NAME"], os.environ["OTLP"], os.environ.get("SINK")
forged = dict(pair.split("=", 1) for pair in os.environ["FORGED"].split(","))


def values(source):
    return [{"key": key, "value": {"stringValue": value}} for key, value in source.items()]


def send(signal, kind, scoped):
    scope = {"scope": {"name": "test", "attributes": values(forged)}, **scoped}
    # OTLP does not forbid a repeated key, so removing only its first copy would leave the claim in place.
    resource = {"attributes": values(forged) * 3}
    body = {f"resource{kind}": [{"resource": resource, f"scope{kind}": [scope]}]}
    # Every request opens its own connection, so the Service spreads them over the receivers.
    request = urllib.request.Request(f"{otlp}/v1/{signal}", json.dumps(body).encode(),
                                     {"content-type": "application/json", "connection": "close"})
    with urllib.request.urlopen(request, timeout=8) as response:
        return response.status == 200


def log(body):
    now = str(time.time_ns())
    return send("logs", "Logs", {"logRecords": [
        {"timeUnixNano": now, "body": {"stringValue": body}, "attributes": values(forged)}]})


def metric():
    point = {"timeUnixNano": str(time.time_ns()), "asDouble": 1, "attributes": values(forged)}
    return send("metrics", "Metrics", {"metrics": [{"name": "forged", "gauge": {"dataPoints": [point]}}]})


def span():
    now = time.time_ns()
    return send("traces", "Spans", {"spans": [
        {"traceId": os.urandom(16).hex(), "spanId": os.urandom(8).hex(), "name": "forged", "kind": 1,
         "startTimeUnixNano": str(now), "endTimeUnixNano": str(now + 1), "attributes": values(forged)}]})


def attempt(action):
    try:
        return action()
    except OSError:
        return False


class Metrics(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/custom":
            self.send_response(302)
            self.send_header("location", "/custom")
            self.end_headers()
            return
        claims = ",".join(f'"{key}"="{value}"' for key, value in forged.items())
        self.send_response(200)
        self.send_header("content-type", "text/plain; version=1.0.0; escaping=allow-utf-8")
        self.end_headers()
        self.wfile.write(f"# TYPE target_info gauge\ntarget_info{{{claims}}} 1\n"
                         f"# TYPE scraped gauge\nscraped{{{claims}}} 1\n".encode())

    def log_message(self, *arguments):
        pass


threading.Thread(target=http.server.ThreadingHTTPServer(("0.0.0.0", 9090), Metrics).serve_forever, daemon=True).start()

# How soon after the start the receiver knows this pod: a record that comes too early is dropped.
while time.monotonic() - started < 10:
    attempt(lambda: log(f"early-{int((time.monotonic() - started) * 1000)}"))
    time.sleep(0.1)
for _ in range(20):
    for action in (lambda: log("forged"), metric, span):
        while not attempt(action):
            time.sleep(0.2)

number = 0
while sink:
    if number % 20 == 0:
        try:
            with urllib.request.urlopen(f"{sink}/control", timeout=8) as response:
                if json.load(response)["stream"] == "stop":
                    urllib.request.urlopen(f"{sink}/final/{name}/{number}", timeout=8).close()
                    break
        except OSError:
            pass
    print(f"stdout-{name}-{number}", flush=True)
    while not attempt(lambda: log(f"stream-{name}-{number}")):
        time.sleep(0.2)
    number += 1
    time.sleep(0.05)
time.sleep(3600)
