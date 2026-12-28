# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""Sends logs of all RESOURCES to the exporter, and shows that each of the CONTROLS takes connections from this pod."""
import json
import os
import socket
import time
import urllib.request

resources, controls = (os.environ[name].split(",") for name in ("RESOURCES", "CONTROLS"))


def send():
    logs = [{"resource": {"attributes": [{"key": "vpole.resource.id", "value": {"stringValue": resource}}]},
             "scopeLogs": [{"logRecords": [{"timeUnixNano": str(time.time_ns()), "body": {"stringValue": "line"}}]}]}
            for resource in resources]
    request = urllib.request.Request("http://127.0.0.1:4318/v1/logs", json.dumps({"resourceLogs": logs}).encode(),
                                     {"content-type": "application/json"})
    try:
        with urllib.request.urlopen(request, timeout=8):
            pass
    except OSError:
        pass


while True:
    send()
    for control in list(controls):
        host, _, port = control.rpartition(":")
        try:
            socket.create_connection((host, int(port)), timeout=5).close()
        except OSError:
            continue
        print(f"reached {control}", flush=True)
        controls.remove(control)
    time.sleep(0.5)
