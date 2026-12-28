# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""A workload of the collector tests. It claims the identity in FORGED and numbers the records it sends."""
import http.server
import itertools
import json
import os
import threading
import time
import urllib.request

started = time.monotonic()
name, otlp, sink = os.environ["NAME"], os.environ["OTEL_EXPORTER_OTLP_ENDPOINT"], os.environ.get("SINK")
headers = dict(pair.split("=", 1) for pair in os.environ["OTEL_EXPORTER_OTLP_HEADERS"].split(",") if pair)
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
                                     {"content-type": "application/json", "connection": "close", **headers})
    with urllib.request.urlopen(request, timeout=8) as response:
        return response.status == 200


hour = 3_600 * 10 ** 9
# With ODD_TIMES as from an application that chooses them: always the same one, an old one and one in the future.
odd = itertools.cycle([time.time_ns(), time.time_ns() - hour, time.time_ns() + 10_000 * hour])


def log(*bodies):
    now = str(next(odd) if "ODD_TIMES" in os.environ else time.time_ns())
    return send("logs", "Logs", {"logRecords": [
        {"timeUnixNano": now, "body": {"stringValue": body}, "attributes": values(forged)} for body in bodies]})


def metric():
    now = str(time.time_ns())
    exemplar = {"timeUnixNano": now, "asDouble": 1, "filteredAttributes": values(forged)}
    point = {"timeUnixNano": now, "asDouble": 1, "attributes": values(forged), "exemplars": [exemplar]}
    return send("metrics", "Metrics", {"metrics": [
        {"name": "forged", "metadata": values(forged), "gauge": {"dataPoints": [point]}}]})


def span():
    now = time.time_ns()
    return send("traces", "Spans", {"spans": [
        {"traceId": os.urandom(16).hex(), "spanId": os.urandom(8).hex(), "name": "forged", "kind": 1,
         "startTimeUnixNano": str(now), "endTimeUnixNano": str(now + 1), "attributes": values(forged),
         "events": [{"timeUnixNano": str(now), "name": "forged", "attributes": values(forged)}]}]})


def attempt(action):
    try:
        return action()
    except OSError:
        return False


class Metrics(http.server.BaseHTTPRequestHandler):
    scrapes = 0

    def do_GET(self):
        if self.path != "/custom":
            self.send_response(302)
            self.send_header("location", "/custom")
            self.end_headers()
            return
        Metrics.scrapes += 1
        claims = ",".join([f'"{key}"="{value}"' for key, value in forged.items()] +
                          [f'"label_{index}"="x"' for index in range(int(os.environ.get("LABELS", 0)))])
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


def stopped():
    try:
        with urllib.request.urlopen(f"{sink}/control", timeout=8) as response:
            return json.load(response)["stream"] == "stop"
    except OSError:
        return False


def finish(kind, count):
    while not attempt(lambda: urllib.request.urlopen(f"{sink}/final/{kind}.{name}/{count}", timeout=8).close() or True):
        time.sleep(0.2)


def lines():
    """Goes on while OTLP waits, because a log file takes lines also when the exporter is gone."""
    count = long = 0
    while count % 20 or not stopped():
        print(f"stdout-{name}-{count}", flush=True)
        # Together these are longer than a request may be. All of them stay below the size at which Kubernetes rotates.
        if "LONG" in os.environ and count in (100, 300):
            for _ in range(20):
                print(f"long-{name}-{long}|{'x' * 200_000}", flush=True)
                long += 1
        count += 1
        time.sleep(0.05)
    finish("stdout", count)
    finish("long", long)
    finish("scrapes", Metrics.scrapes)


if sink:
    threading.Thread(target=lines, daemon=True).start()
    if "LONG" in os.environ:
        # One request, nearly as large as the receiver takes.
        while not attempt(lambda: log(*(f"large-{name}-{index}|{'x' * 3_000}" for index in range(1_000)))):
            time.sleep(0.2)
        finish("large", 1_000)
    number = 0
    while number % 20 or not stopped():
        while not attempt(lambda: log(f"stream-{name}-{number}")):
            time.sleep(0.2)
        number += 1
        time.sleep(0.05)
    finish("stream", number)
time.sleep(3600)
