# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""Telemetry destination of the collector tests. POST /<destination>/v1/<signal> takes OTLP as JSON."""
import collections
import http.server
import json
import threading
import time

lock = threading.Lock()
modes = collections.defaultdict(lambda: "accept")
groups = {}
numbers = collections.defaultdict(collections.Counter)
delays = collections.defaultdict(list)
finals = {}
earliest = {}
control = {"stream": "run", "once": "wait"}
IDENTITY = ("vpole.tenant.id", "vpole.resource_group.id", "vpole.resource.id", "vpole.resource_deployment.id",
            "vpole.namespace.tenant.id", "vpole.resource.type", "k8s.pod.uid", "k8s.pod.name", "k8s.namespace.name")
KINDS = {"logs": "Logs", "metrics": "Metrics", "traces": "Spans"}


def attributes(value):
    return {item["key"]: next(iter(item["value"].values()), None) for item in value.get("attributes", [])}


def items(signal, scope):
    if signal == "logs":
        for record in scope.get("logRecords", []):
            yield record.get("body", {}).get("stringValue", ""), record.get("timeUnixNano"), attributes(record)
    elif signal == "traces":
        for span in scope.get("spans", []):
            events = [key for event in span.get("events", []) for key in attributes(event)]
            yield span["name"], None, [*attributes(span), *events]
    else:
        for metric in scope.get("metrics", []):
            data = next((metric[kind] for kind in ("gauge", "sum", "histogram", "summary") if kind in metric), {})
            for point in data.get("dataPoints", []):
                exemplars = [item["key"] for exemplar in point.get("exemplars", [])
                             for item in exemplar.get("filteredAttributes", [])]
                metadata = [item["key"] for item in metric.get("metadata", [])]
                yield metric["name"], None, [*attributes(point), *exemplars, *metadata]


def accept(destination, signal, payload):
    now = time.time()
    for resource in payload.get("resource" + KINDS[signal], []):
        found = attributes(resource.get("resource", {}))
        identity = tuple(found.get(key) for key in IDENTITY)
        for scope in resource.get("scope" + KINDS[signal], []):
            claimed = [key for key in attributes(scope.get("scope", {})) if key.startswith(("vpole.", "k8s."))]
            for name, moment, extra in items(signal, scope):
                claimed += [key for key in extra if key.startswith(("vpole.", "k8s."))]
                kind, _, rest = name.partition("-")
                stream, _, number = rest.partition("|")[0].rpartition("-")
                if kind in ("stream", "stdout", "long", "large") and number.isdecimal():
                    numbers[f"{destination}/{kind}/{stream}"][int(number)] += 1
                    if kind == "stream" and moment:
                        delays[destination].append((now, now - int(moment) / 1e9))
                    name = kind
                if name.startswith("early-"):
                    pod = found.get("k8s.pod.name")
                    earliest[pod] = min(int(name.removeprefix("early-")), earliest.get(pod, 1 << 30))
                    name = "early"
                key = (destination, signal, identity, name)
                group = groups.setdefault(key, {"count": 0, "claimed": set()})
                group["count"] += 1
                group["claimed"].update(claimed)


def state():
    return {
        "groups": [{"destination": key[0], "signal": key[1], "identity": dict(zip(IDENTITY, key[2])), "name": key[3],
                    "count": group["count"], "claimed": sorted(group["claimed"])} for key, group in groups.items()],
        "numbers": {key: {"unique": len(seen), "total": sum(seen.values()), "last": max(seen)}
                    for key, seen in numbers.items()},
        "slowest": {key: max(delay for _, delay in seen) for key, seen in delays.items()},
        "finals": finals,
        "earliest": earliest,
    }


class Handler(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def answer(self, status, body=b""):
        self.send_response(status)
        self.send_header("content-length", str(len(body)))
        self.end_headers()
        self.wfile.write(body)

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("content-length", 0)))
        destination, _, signal = self.path.strip("/").split("/")
        if modes[destination] == "hang":
            time.sleep(600)
            return
        if modes[destination] == "refuse":
            self.answer(503)
            return
        with lock:
            accept(destination, signal, json.loads(body))
        self.answer(200, b"{}")

    def do_GET(self):
        parts = self.path.strip("/").split("/")
        with lock:
            if parts[0] == "mode":
                modes[parts[1]] = parts[2]
            elif parts[0] in control:
                control[parts[0]] = parts[1]
            elif parts[0] == "final":
                finals[parts[1]] = int(parts[2])
            elif parts[0] == "forget-delays":
                delays.clear()
            body = json.dumps(control if parts[0] == "control" else state()).encode()
        self.answer(200, body)

    def log_message(self, *arguments):
        pass


http.server.ThreadingHTTPServer(("0.0.0.0", 8080), Handler).serve_forever()
