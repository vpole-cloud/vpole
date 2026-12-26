# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only
"""Sends logs of all RESOURCES to the exporter, and calls the CONTROLS itself to show that something answers there."""
import json
import os
import time
import urllib.request

resources, controls = (os.environ[name].split(",") for name in ("RESOURCES", "CONTROLS"))


def post(url, body, headers):
    try:
        with urllib.request.urlopen(urllib.request.Request(url, body, headers), timeout=8):
            pass
    except OSError:
        pass


while True:
    logs = [{"resource": {"attributes": [{"key": "vpole.resource.id", "value": {"stringValue": resource}}]},
             "scopeLogs": [{"logRecords": [{"timeUnixNano": str(time.time_ns()), "body": {"stringValue": "line"}}]}]}
            for resource in resources]
    post("http://127.0.0.1:4318/v1/logs", json.dumps({"resourceLogs": logs}).encode(),
         {"content-type": "application/json"})
    for control in controls:
        post(control, b"{}", {"x-token": os.environ["TOKEN"]})
    time.sleep(0.5)
