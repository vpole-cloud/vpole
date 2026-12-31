#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

"""Export allowlisted test metadata; never publish captured output or response bodies."""

import argparse
from functools import lru_cache
import hashlib
import json
import math
from pathlib import Path
import re
import subprocess
import time
import uuid
import xml.etree.ElementTree as ET

NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"
ET.register_namespace("", NS)
COUNTERS = ("total", "executed", "passed", "failed", "notExecuted", "aborted", "error")
OUTCOMES = {"Passed", "Failed", "NotExecuted", "Aborted", "Completed", "Error", "Timeout"}
PHASES = {
    "Started", "Discovery", "Selection", "Action", "RequestStarted", "ResponseReceived",
    "RequestCancelled", "RequestFailed", "SnapshotAccepted", "StreamOpening", "StreamReading",
    "StreamEnded", "StreamFailed", "Cleanup", "Completed", "Failed", "Truncated",
    "BodyCompleted", "ProblemReceived", "ContainerPortTaken", "ContainerStarted",
    "ContainerWaiting", "ContainerStarting", "ContainerStartFailed", "ContainerExited", "ContainerStateUnknown",
    "RealmImported", "ServerListening", "DiscoveryAnswered", "ContainerAttemptFailed",
}
HASH_FIELDS = ("scenario", "resource", "instance", "container")
INTEGER_FIELDS = ("elapsedMs", "request", "revision", "generation", "observationVersion", "omitted", "attempt", "exitCode")
REPOSITORY_ROOT = Path(__file__).resolve().parents[1]
HTTP_STATUSES = {"BadRequest": 400, "Unauthorized": 401, "Forbidden": 403, "NotFound": 404,
                 "Conflict": 409, "Gone": 410, "UnprocessableEntity": 422, "TooManyRequests": 429,
                 "InternalServerError": 500, "BadGateway": 502, "ServiceUnavailable": 503,
                 "GatewayTimeout": 504}
# The same texts as FixedPortContainer.IsPortTaken: podman, docker 28, docker 29, and docker when a container holds it.
PORT_TAKEN = re.compile(r"rootlessport listen tcp :[0-9]{1,5}: bind: address already in use"
                        r"|failed to bind host port for (?:0\.0\.0\.0|\[::\]):[0-9]{1,5}:[0-9.]+:[0-9]+/tcp: address already in use"
                        r"|failed to bind host port (?:0\.0\.0\.0|\[::\]):[0-9]{1,5}/tcp: address already in use"
                        r"|Bind for 0\.0\.0\.0:[0-9]{1,5} failed: port is already allocated")
# The whole message of PoleE2EFixture for a MongoDB that did not start, with the causes of MongoStartupError.
RESOURCE_STATE = r"[A-Za-z0-9-]{1,64}: (?:no snapshot|state=[A-Za-z]{1,20}, health=[A-Za-z]{1,20}, exit=(?:none|-?[0-9]{1,10}))"
MONGO_ERROR = (r"MongoDB error: event=([0-9]{1,19}), code=(none|-?[0-9]{1,10}), "
               r"cause=(address-in-use|address-unavailable|permission-denied|disk-full|unclassified)")
MONGO_START = re.compile(
    r"System\.InvalidOperationException : Aspire startup failed\. "
    rf"(?:Resource states unavailable\.|{RESOURCE_STATE}(?:; {RESOURCE_STATE}){{0,31}}) "
    rf"(?P<errors>{MONGO_ERROR}(?:; {MONGO_ERROR}){{0,7}})"
    r"(?:\r?\n---- .*)?", re.DOTALL)
# ContainerStartFailure describes a failed attempt with these words. The next two expressions are the same as there.
START_STEPS = {"runtime-version", "helper-image", "helper-create", "helper-start", "helper-answer",
               "image-lookup", "image-pull", "create", "start", "answer", "unlisted"}
START_CAUSES = {"pull-limit", "port-in-use", "image-pull", "image-registry", "unlisted"}
PULL_LIMIT = re.compile("toomanyrequests|429 Too Many Requests|pull rate limit", re.IGNORECASE)
IMAGE_PULL = re.compile("TLS handshake timeout|i/o timeout|connection reset|unexpected EOF", re.IGNORECASE)
# The registries of the browser image and of the cleanup helper of Testcontainers. Their name in an error with another
# text means that the list above is incomplete.
IMAGE_REGISTRY = re.compile(r"mcr\.microsoft\.com|docker\.io")
# The last lines of a failure that ApiErrors.AppendTo wrote. xUnit repeats inner failures after a line of dashes.
API_ERROR = (r"API error: level=(fail|crit), logger=([A-Za-z0-9_]{1,128}), "
             r"exceptions=([A-Za-z0-9_+]{1,400}), at=(none|[^\s:]{1,300}:[0-9]{1,7})")
API_FAILURE = re.compile(
    rf"\r?\nAPI failure: code=([A-Za-z0-9_]{{1,128}})((?:\r?\n{API_ERROR}){{0,8}})(?=\s*\Z|\r?\n-{{4,}} )")
# PoleE2EFixture.GetRealtimeReplicaLifecycleSnapshot
REPLICA = re.compile(
    r"pole-server-replica: instance=[A-Za-z0-9_-]{1,200}, sameLogicalResource=(?:True|False), "
    r"state=([A-Za-z]{1,20}), health=[A-Za-z]{1,20}, startUtc=[A-Za-z0-9:.+-]{1,40}, stopUtc=[A-Za-z0-9:.+-]{1,40}, "
    r"exit=(none|-1|[0-9]{1,3}), ")
REPLICA_STATES = {"Starting", "Running", "FailedToStart", "RuntimeUnhealthy", "Waiting", "NotStarted", "Building",
                  "Stopping", "Exited", "Finished", "Terminated", "Unknown", "Other"}
# The last line of a failure that PodStartStates.Describe wrote.
POD_CONTAINER = r"(init|main):(waiting|running|terminated|unknown):([A-Za-z]{1,64}):([A-Za-z]{1,64})"
POD_STATE = (r"phase=([A-Za-z]{1,64}), reason=([A-Za-z]{1,64}), scheduling=([A-Za-z]{1,64}), "
             rf"containers=(none|{POD_CONTAINER}(?:\+{POD_CONTAINER}){{0,7}})")
POD_STATES = re.compile(rf"\r?\nPod states: (?:(?P<unavailable>unavailable)|(?P<limit>pull-limit; )?"
                        rf"(?P<pods>none|{POD_STATE}(?:; {POD_STATE}){{0,11}}))(?=\s*\Z|\r?\n-{{4,}} )")
POD_PHASES = {"Pending", "Running", "Succeeded", "Failed", "Unknown"}
POD_REASONS = {"Evicted"}
SCHEDULING_REASONS = {"Unschedulable", "SchedulingGated"}
WAITING_REASONS = {"ContainerCreating", "PodInitializing", "ErrImagePull", "ImagePullBackOff", "ErrImageNeverPull",
                   "InvalidImageName", "ImageInspectError", "RegistryUnavailable", "CreateContainerConfigError",
                   "CreateContainerError", "RunContainerError", "CrashLoopBackOff"}
TERMINATED_REASONS = {"OOMKilled", "Error", "Completed", "ContainerCannotRun", "StartError", "DeadlineExceeded",
                      "ContainerStatusUnknown"}
# xUnit reports a failed cleanup beside the results: every test can have passed while the run is red.
CLEANUP_FAILURE = re.compile(r"\[Test (Class|Collection|Assembly) Cleanup Failure \(([^()\r\n]{1,512})\)\] ([A-Za-z0-9_.+]{1,256})")
# The names in IntegrationTestCollection.
COLLECTIONS = {"integration-tenant-1", "integration-tenant-2", "integration-tenant-3", "integration-tenant-4",
               "integration-process-state", "integration-hangfire-logging"}
# MongoReplicaSetFixture throws it when a class leaves its server with an open transaction or a database.
NOT_CLEAN = "Pole.Tests.Integration.Infrastructure.MongoServerNotCleanException"
# Shown for a value that was present but that the source does not prove.
UNLISTED = "unlisted"


def digest(value):
    return hashlib.sha256(value.encode()).hexdigest()


def count(value):
    return int(value) if value and value.isascii() and value.isdecimal() and len(value) <= 9 else 0


def outcome(value):
    return value if value in OUTCOMES else "Error"


@lru_cache(maxsize=1)
def source_locations():
    """Only tracked source filenames can enter an artifact, never paths from exceptions."""
    try:
        tracked = subprocess.check_output(
            ["git", "ls-files", "-z", "--", "*.cs", "*.fs"], cwd=REPOSITORY_ROOT,
            stderr=subprocess.DEVNULL, timeout=10).decode().split("\0")
        locations = {}
        for name in tracked:
            if not re.fullmatch(r"(?:src|tests)/[A-Za-z0-9_./-]+\.(?:cs|fs)", name) or ".." in name.split("/"):
                continue
            path = (REPOSITORY_ROOT / name).resolve()
            if path.is_relative_to(REPOSITORY_ROOT) and path.is_file():
                locations[name] = len(path.read_text().splitlines())
        return locations
    except (OSError, ValueError, UnicodeError, subprocess.SubprocessError):
        return {}


@lru_cache(maxsize=1)
def error_codes():
    """Only codes written as literals in tracked API source can enter an artifact, never other response text."""
    try:
        found = subprocess.check_output(
            ["git", "grep", "-hoE", r'"[a-z][a-z0-9-]*(\.[a-z0-9-]+)+"', "--", "src/*.cs", "src/*.fs"],
            cwd=REPOSITORY_ROOT, stderr=subprocess.DEVNULL, timeout=30).decode().split()
        return frozenset(literal.strip('"') for literal in found)
    except (OSError, UnicodeError, subprocess.SubprocessError):
        return frozenset()


def api_source(pattern, *paths):
    """Whole matches of a pattern in tracked API source, without test projects."""
    try:
        return subprocess.check_output(
            ["git", "grep", "-hoE", pattern, "--", *(paths or ("src/*.cs", "src/*.fs")), ":(exclude)*Test*"],
            cwd=REPOSITORY_ROOT, stderr=subprocess.DEVNULL, timeout=30).decode().splitlines()
    except (OSError, UnicodeError, subprocess.SubprocessError):
        return []


@lru_cache(maxsize=1)
def api_types():
    """Only names that a declaration in tracked API source introduces."""
    modifiers = "((public|internal|private|protected|file|sealed|abstract|static|partial|readonly) )*"
    return frozenset(line.split()[-1] for line in (
        *api_source(rf"^ *{modifiers}(class|record|record class|struct|record struct) [A-Z][A-Za-z0-9_]*", "src/*.cs"),
        *api_source(rf"^ *(type|and) {modifiers}[A-Z][A-Za-z0-9_]*", "src/*.fs")))


@lru_cache(maxsize=1)
def api_exceptions():
    """Only exception types that tracked API source declares or uses."""
    return frozenset(api_source(r"\b[A-Z][A-Za-z0-9]*Exception\b"))


@lru_cache(maxsize=1)
def api_failure_codes():
    """Only codes written as PascalCase literals of at least two words in tracked API source."""
    return frozenset(literal.strip('"') for literal in api_source(r'"[A-Z][a-z0-9]+[A-Z][A-Za-z0-9]*"'))


def test_source(pattern):
    """The last word of every match in tracked test source, which declares the names of tests."""
    try:
        found = subprocess.check_output(
            ["git", "grep", "-hoE", pattern, "--", "tests/*.cs", "src/*Test*.cs"],
            cwd=REPOSITORY_ROOT, stderr=subprocess.DEVNULL, timeout=30).decode().splitlines()
        return frozenset(re.findall(r"[A-Za-z0-9_.]+", line)[-1] for line in found)
    except (OSError, UnicodeError, subprocess.SubprocessError):
        return frozenset()


@lru_cache(maxsize=1)
def test_names():
    """Namespaces, classes and methods that tracked test source declares."""
    return (test_source(r"^namespace [A-Za-z0-9_.]+"),
            test_source(r"\bclass [A-Za-z_][A-Za-z0-9_]*"),
            test_source(r"^ *public ([a-z]+ )*(Task|ValueTask|void) [A-Za-z_][A-Za-z0-9_]*"))


def test_class_name(value):
    """The name of a class whose every part the test source declares."""
    namespaces, classes, _ = test_names()
    namespace, _, name = value.rpartition(".")
    return value if namespace in namespaces and all(part in classes for part in name.split("+")) else UNLISTED


def running_test(value):
    """The name of a test whose every part the test source declares. A value of a theory never gets here."""
    if not all(isinstance(value.get(key), str) for key in ("class", "method")):
        return UNLISTED
    name = test_class_name(value["class"])
    return f"{name}.{value['method']}" if name != UNLISTED and value["method"] in test_names()[2] else UNLISTED


def cleanup_failures(report):
    failures = []
    for text in report.iterfind(".//{*}RunInfos/{*}RunInfo/{*}Text"):
        for kind, name, exception in CLEANUP_FAILURE.findall(text.text or "")[:1]:
            failures.append({"kind": kind.lower(),
                             "name": listed(name, COLLECTIONS) if kind == "Collection" else test_class_name(name),
                             "category": "mongo.not-clean" if exception == NOT_CLEAN else safe_failure(exception, None)["category"]})
    return failures[:32]


def running_tests(directory, now_ms):
    """RunningTestFiles keeps one file for each test that has started and not ended, also after a cancelled job."""
    tests, problems = [], 0
    for file in sorted(directory.glob("*.json"))[:64]:
        try:
            if file.stat().st_size > 8 * 1024:
                problems += 1
                continue
            value = json.loads(file.read_text())
            if not isinstance(value, dict):
                raise ValueError("Invalid running test")
            test = {"test": running_test(value)}
            started = value.get("startedMs")
            if type(started) is int and 0 <= now_ms - started < 24 * 60 * 60 * 1000:
                test["seconds"] = (now_ms - started) // 1000
            tests.append(test)
        except FileNotFoundError:
            # The tests of a cancelled job still run during the export, so this one has just ended.
            continue
        except (OSError, ValueError, RecursionError):
            problems += 1
    return sorted(tests, key=lambda item: -item.get("seconds", 0)), problems


def listed(value, names):
    return value if value in names else UNLISTED


def api_failure(code, errors):
    """Every value is proven again, because the message can contain text of the API."""
    result = {} if code == "none" else {"code": listed(code, api_failure_codes())}
    result["errors"] = []
    for level, logger, exceptions, location in re.findall(API_ERROR, errors):
        error = {"level": level, "logger": listed(logger, api_types()),
                 "exceptions": [] if exceptions == "none" else
                 [listed(name, api_exceptions()) for name in exceptions.split("+")[:3]]}
        if location != "none":
            name, line = location.rsplit(":", 1)
            if 1 <= int(line) <= source_locations().get(name, 0):
                error.update(file=name, line=int(line))
            else:
                error["file"] = UNLISTED
        result["errors"].append(error)
    return result


def pod_states(match):
    """Every word is proven again: the message can contain text of the cluster that looks like this line."""
    if match["unavailable"]:
        return "unavailable"

    def proven(**values):
        return {name: listed(value, names) for name, (value, names) in values.items() if value != "none"}

    states = []
    for phase, reason, scheduling, containers, *_ in re.findall(POD_STATE, match["pods"]):
        states.append({
            **proven(phase=(phase, POD_PHASES), reason=(reason, POD_REASONS), scheduling=(scheduling, SCHEDULING_REASONS)),
            "containers": [
                {"init": kind == "init", "state": state,
                 **proven(reason=(why, WAITING_REASONS if state == "waiting" else TERMINATED_REASONS),
                          last=(last, TERMINATED_REASONS))}
                for kind, state, why, last in re.findall(POD_CONTAINER, containers)]})
    return {**({"cause": "pull-limit"} if match["limit"] else {}), "states": states}


def safe_failure(message, stack):
    category = "unknown"
    # Map known prefixes to fixed labels. Never include exception text or arbitrary type names.
    for assertion in ("Equal", "NotEqual", "Single", "Empty", "NotEmpty", "True", "False", "Null",
                      "NotNull", "Contains", "DoesNotContain", "Throws", "ThrowsAny", "IsType", "Fail"):
        if (message or "").startswith(f"Assert.{assertion}() Failure"):
            category = "assert." + assertion.lower()
            break
    for prefix, label in (("System.TimeoutException", "timeout"),
                          ("System.OperationCanceledException", "cancelled"),
                          ("System.Threading.Tasks.TaskCanceledException", "cancelled"),
                          ("System.Net.Http.HttpRequestException", "http"),
                          ("k8s.Autorest.HttpOperationException", "kubernetes.http"),
                          ("Docker.DotNet.DockerApiException", "container.api"),
                          ("DotNet.Testcontainers.Containers.ContainerNotRunningException", "container.exited"),
                          ("StackExchange.Redis.RedisConnectionException", "redis.connection"),
                          ("StackExchange.Redis.RedisTimeoutException", "redis.timeout"),
                          ("System.InvalidOperationException", "invalid.operation"),
                          ("System.AggregateException", "aggregate")):
        if re.match(re.escape(prefix) + r"(?:\s|:|$)", message or ""):
            category = label
            break
    locations = []
    for path, line in re.findall(r"\bin ([^\r\n]+):line ([0-9]{1,7})(?:\s|$)", (stack or "")[:65536]):
        for name, last_line in source_locations().items():
            if path.replace("\\", "/").endswith("/" + name) and 1 <= int(line) <= last_line:
                location = {"file": name, "line": int(line)}
                if location not in locations:
                    locations.append(location)
                break
        if len(locations) >= 8:
            break
    if category == "container.api" and PORT_TAKEN.search(message):
        category = "container.port-in-use"
    failure = {"category": category, "locations": locations}
    if category == "container.api":
        if PULL_LIMIT.search(message):
            failure["cause"] = "pull-limit"
        elif IMAGE_PULL.search(message):
            failure["cause"] = "image-pull"
        elif IMAGE_REGISTRY.search(message):
            failure["cause"] = "image-registry"
    api = list(API_FAILURE.finditer(message or ""))
    if api:
        failure["api"] = api_failure(api[-1][1], api[-1][2])
    pods = list(POD_STATES.finditer(message or ""))
    if pods:
        failure["pods"] = pod_states(pods[-1])
    replica = REPLICA.findall(message or "")
    if replica:
        state, code = replica[-1]
        failure["replica"] = {**({} if state == "none" else {"state": listed(state, REPLICA_STATES)}),
                              **({} if code == "none" else {"exit": int(code)})}
    mongo = MONGO_START.fullmatch(message or "")
    if mongo:
        failure["category"] = "mongo.startup"
        failure["errors"] = [
            {"event": int(event), **({} if code == "none" else {"code": int(code)}), "cause": cause}
            for event, code, cause in re.findall(MONGO_ERROR, mongo["errors"])]
    status = {
        "kubernetes.http":
            r"k8s\.Autorest\.HttpOperationException\s*:\s*Operation returned an invalid status code '([A-Za-z]+)'",
        "container.api":
            r"Docker\.DotNet\.DockerApiException\s*:\s*Docker API responded with status code='([A-Za-z]+)'",
    }.get(category)
    match = re.match(status, message) if status else None
    if match and match[1] in HTTP_STATUSES:
        failure["status"] = HTTP_STATUSES[match[1]]
    return failure


def export_trx(source, destination):
    if source.stat().st_size > 32 * 1024 * 1024:
        raise ValueError("Report exceeds metadata export limit")
    original = ET.parse(source)
    methods = {}
    for test in original.findall(".//{*}UnitTest"):
        method = test.find("{*}TestMethod")
        if method is not None:
            symbol = f"{method.get('className', '')}.{method.get('name', '')}"
            if re.fullmatch(r"[A-Za-z_][A-Za-z0-9_.+`<>]{0,511}", symbol):
                methods[test.get("id")] = symbol
    root = ET.Element(f"{{{NS}}}TestRun", {"id": str(uuid.uuid5(uuid.NAMESPACE_URL, source.name))})
    definitions = ET.SubElement(root, f"{{{NS}}}TestDefinitions")
    results = ET.SubElement(root, f"{{{NS}}}Results")
    for result in original.findall(".//{*}UnitTestResult"):
        state = outcome(result.get("outcome"))
        test_id = str(uuid.UUID(hex=digest(result.get("testId", ""))[:32]))
        name = methods.get(result.get("testId"), "test-" + digest(result.get("testName", "")))
        definition = ET.SubElement(definitions, f"{{{NS}}}UnitTest", {"id": test_id, "name": name})
        ET.SubElement(definition, f"{{{NS}}}TestMethod", {
            "className": name.rsplit(".", 1)[0], "name": name.rsplit(".", 1)[-1],
        })
        entry = ET.SubElement(results, f"{{{NS}}}UnitTestResult", {
            "testName": name, "testId": test_id, "outcome": state,
        })
        if state != "Passed":
            error = ET.SubElement(ET.SubElement(entry, f"{{{NS}}}Output"), f"{{{NS}}}ErrorInfo")
            original_error = result.find("{*}Output/{*}ErrorInfo")
            failure = safe_failure(
                original_error.findtext("{*}Message") if original_error is not None else None,
                original_error.findtext("{*}StackTrace") if original_error is not None else None)
            ET.SubElement(error, f"{{{NS}}}Message").text = json.dumps(failure)
    original_summary = original.find(".//{*}ResultSummary")
    original_counts = original.find(".//{*}Counters")
    counts = {name: count(original_counts.get(name)) if original_counts is not None else 0 for name in COUNTERS}
    summary = ET.SubElement(root, f"{{{NS}}}ResultSummary", {
        "outcome": outcome(original_summary.get("outcome")) if original_summary is not None else "Error",
    })
    ET.SubElement(summary, f"{{{NS}}}Counters", {key: str(value) for key, value in counts.items()})
    ET.ElementTree(root).write(destination, encoding="utf-8", xml_declaration=True)
    return counts, cleanup_failures(original)


def safe_phase(value):
    if not isinstance(value, dict) or value.get("phase") not in PHASES:
        return None
    result = {"phase": value["phase"]}
    for key in HASH_FIELDS:
        item = value.get(key)
        if isinstance(item, str) and re.fullmatch(r"[a-f0-9]{64}", item):
            result[key] = item
    for key in INTEGER_FIELDS:
        item = value.get(key)
        if type(item) is int and 0 <= item <= 2**63 - 1:
            result[key] = item
    status = value.get("status")
    if type(status) is int and 100 <= status <= 599:
        result["status"] = status
    code = value.get("code")
    if isinstance(code, str) and code in error_codes():
        result["code"] = code
    for key, names in (("step", START_STEPS), ("cause", START_CAUSES)):
        if key in value and value[key] is not None:
            result[key] = value[key] if isinstance(value[key], str) and value[key] in names else UNLISTED
    return result


def safe_headroom(value):
    phase = value.get("phase", "")
    if not isinstance(phase, str) or not re.fullmatch(r"(?:before|after|failed)-(?:lab|run|backend(?:-[0-9]{1,3})?)", phase):
        return None
    result = {"phase": phase}
    if type(value.get("lab_unavailable")) is bool:
        result["lab_unavailable"] = value["lab_unavailable"]
    for key in ("disk_total", "disk_free"):
        number = value.get(key)
        if type(number) is int and 0 <= number <= 2**63 - 1:
            result[key] = number
    result["memory"] = {key: number for key in ("MemTotal", "MemAvailable")
                        if type(number := value.get("memory", {}).get(key)) is int and 0 <= number <= 2**63 - 1}
    result["targets"] = []
    for target in value.get("targets", [])[:8]:
        safe = {"nodes": [{key: node[key] for key in ("Ready", "DiskPressure", "MemoryPressure") if type(node.get(key)) is bool}
                          for node in target.get("nodes", [])[:32]]}
        if isinstance(target.get("id"), str) and re.fullmatch(r"[a-f0-9]{64}", target["id"]):
            safe["id"] = target["id"]
        if type(target.get("unavailable")) is bool:
            safe["unavailable"] = target["unavailable"]
        result["targets"].append(safe)
    return result


FRONTEND_OUTCOMES = {"passed", "failed", "pending", "todo", "skipped", "disabled", "error"}
FRONTEND_COUNTERS = (
    "numTotalTestSuites", "numPassedTestSuites", "numFailedTestSuites", "numPendingTestSuites",
    "numTotalTests", "numPassedTests", "numFailedTests", "numPendingTests", "numTodoTests",
)


def frontend_duration(value):
    if type(value) in (int, float) and 0 <= value <= 2**53 - 1 and math.isfinite(value):
        return value
    return None


def frontend_outcome(value):
    return value if isinstance(value, str) and value in FRONTEND_OUTCOMES else "error"


def export_frontend(source, destination):
    """Vitest's JSON contains arbitrary assertion messages and titles; copy no free-form text."""
    if source.stat().st_size > 32 * 1024 * 1024:
        raise ValueError("Report exceeds metadata export limit")
    original = json.loads(source.read_text())
    if not isinstance(original, dict) or type(original.get("success")) is not bool:
        raise ValueError("Invalid frontend report")
    counts = {}
    for key in FRONTEND_COUNTERS:
        number = original.get(key, 0)
        if type(number) is not int or not 0 <= number <= 999_999_999:
            raise ValueError("Invalid frontend counters")
        counts[key] = number
    if any(key not in original for key in ("numTotalTests", "numPassedTests", "numFailedTests")):
        raise ValueError("Missing frontend counters")
    results = original.get("testResults")
    if not isinstance(results, list) or len(results) > 10_000:
        raise ValueError("Invalid frontend suites")
    suites = []
    test_count = 0
    for suite_index, suite in enumerate(results):
        if not isinstance(suite, dict):
            raise ValueError("Invalid frontend suite")
        assertions = suite.get("assertionResults")
        if not isinstance(assertions, list) or len(assertions) > 20_000:
            raise ValueError("Invalid frontend assertions")
        test_count += len(assertions)
        if test_count > 100_000:
            raise ValueError("Frontend assertion limit exceeded")
        suite_name = suite.get("name")
        if not isinstance(suite_name, str):
            raise ValueError("Invalid frontend suite identity")
        suite_id = digest(suite_name)
        tests = []
        for test_index, assertion in enumerate(assertions):
            if not isinstance(assertion, dict):
                raise ValueError("Invalid frontend assertion")
            title = assertion.get("fullName", assertion.get("title", ""))
            if not isinstance(title, str):
                raise ValueError("Invalid frontend test identity")
            tests.append({
                "id": digest(json.dumps([suite_id, suite_index, title, test_index])),
                "outcome": frontend_outcome(assertion.get("status")),
                "duration_ms": frontend_duration(assertion.get("duration")),
            })
        start = frontend_duration(suite.get("startTime"))
        end = frontend_duration(suite.get("endTime"))
        suites.append({
            "id": suite_id,
            "outcome": frontend_outcome(suite.get("status")),
            "duration_ms": frontend_duration(end - start) if start is not None and end is not None else None,
            "tests": tests,
        })
    result = {"success": original["success"], "counts": counts, "suites": suites}
    destination.write_text(json.dumps(result, indent=2, allow_nan=False) + "\n")
    return result


def export_evidence(source, phases, destination, frontend_report=None):
    destination.mkdir(parents=True, exist_ok=True)
    reports = []
    problems = 0
    for report in sorted(source.rglob("*.trx"))[:512]:
        filename = digest(str(report.relative_to(source))) + ".trx"
        try:
            counts, cleanup = export_trx(report, destination / filename)
            reports.append({"file": filename, "counts": counts, **({"cleanup_failures": cleanup} if cleanup else {})})
        except (ET.ParseError, OSError, ValueError):
            problems += 1
    exported_phases = 0
    failed_starts = 0
    for journal in sorted(phases.rglob("*.jsonl"))[:512]:
        try:
            if journal.stat().st_size > 1024 * 1024:
                problems += 1
                continue
            records = []
            for line in journal.read_text().splitlines()[:1024]:
                item = safe_phase(json.loads(line))
                if item is not None:
                    records.append(item)
            target = destination / (digest(str(journal.relative_to(phases))) + ".jsonl")
            target.write_text("".join(json.dumps(item) + "\n" for item in records))
            exported_phases += 1
            failed_starts += sum(item["phase"] == "ContainerAttemptFailed" for item in records)
        except (OSError, ValueError, TypeError, RecursionError):
            problems += 1
    headroom = []
    for snapshot in sorted(source.glob("headroom-*.json"))[:128]:
        try:
            if snapshot.stat().st_size > 128 * 1024:
                problems += 1
                continue
            item = safe_headroom(json.loads(snapshot.read_text()))
            if item is not None:
                headroom.append(item)
        except (OSError, ValueError, TypeError, AttributeError, RecursionError):
            problems += 1
    frontend_file = None
    if frontend_report is not None:
        try:
            (destination / "frontend.json").unlink(missing_ok=True)
            export_frontend(frontend_report, destination / "frontend.json")
            frontend_file = "frontend.json"
        except (OSError, ValueError, TypeError, OverflowError, RecursionError):
            problems += 1
    running, unreadable = running_tests(phases / "running-tests", time.time_ns() // 1_000_000)
    problems += unreadable
    result = {"reports": reports, "phase_files": exported_phases, "headroom": headroom, "failed_container_starts": failed_starts,
              "running_tests": running, "export_errors": problems}
    if frontend_report is not None:
        result["frontend_report"] = frontend_file
    (destination / "summary.json").write_text(json.dumps(result, indent=2) + "\n")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--input", type=Path, required=True)
    parser.add_argument("--phases-directory", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--frontend-report", type=Path)
    args = parser.parse_args()
    result = export_evidence(args.input, args.phases_directory, args.output, args.frontend_report)
    print(f"Exported {len(result['reports'])} test reports and {result['phase_files']} phase journals; export errors: {result['export_errors']}.")
    for item in (failure for report in result["reports"] for failure in report.get("cleanup_failures", ())):
        print(f"Failed cleanup of a test {item['kind']}: {item['name']} ({item['category']})")
    for item in result["running_tests"]:
        print(f"Still running: {item['test']} ({item.get('seconds', 'unknown')} s)")
    if result["failed_container_starts"]:
        # A green job hides these attempts otherwise.
        print(f"::warning title=Failed container starts::{result['failed_container_starts']} attempts to start a shared test "
              "container failed. The phase journals in the evidence artifact name the step and the cause.")
    return 1 if result["export_errors"] else 0


if __name__ == "__main__":
    raise SystemExit(main())
