# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import importlib.util
import json
from pathlib import Path
import re
import subprocess
import tempfile
import unittest

SPEC = importlib.util.spec_from_file_location("evidence", Path(__file__).parents[1] / "export_test_evidence.py")
evidence = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(evidence)


class FailureEvidenceTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.raw = self.root / "raw"
        self.raw.mkdir()
        self.phases = self.root / "phases"
        self.phases.mkdir()
        self.output = self.root / "safe"

    def test_failed_report_preserves_only_known_category_and_repository_source_locations(self):
        source = "tests/Pole.Tests.Integration/Realtime/RealtimeRedisTests.cs"
        (self.raw / "failure.trx").write_text(f'''<TestRun><Results>
<UnitTestResult outcome="Failed"><Output><ErrorInfo>
<Message>Assert.Single() Failure: secret-message-canary</Message>
<StackTrace>at Method(cookie-canary) in /home/runner/work/Pole/Pole/{source}:line 394
at Payload() in /tmp/secret-file-canary.cs:line 2
at Header() in /home/runner/work/Pole/Pole/{source}:line 9999999
at Secret() in /home/runner/work/Pole/Pole/{source}:line -2
secret-stack-canary</StackTrace></ErrorInfo></Output></UnitTestResult>
</Results><ResultSummary outcome="Failed"><Counters total="1" failed="1" /></ResultSummary></TestRun>''')
        evidence.export_evidence(self.raw, self.phases, self.output)
        report = next(self.output.glob("*.trx")).read_text()
        self.assertIn('"category": "assert.single"', report)
        self.assertIn(f'"file": "{source}", "line": 394', report)
        self.assertNotIn("canary", report)
        self.assertNotIn("9999999", report)
        self.assertNotIn("/home/runner", report)

    def test_failure_categories_are_fixed_values_and_unknown_messages_are_never_echoed(self):
        for message, expected in (("System.TimeoutException : secret-canary", "timeout"),
                                  ("Assert.Equal() Failure: body-canary", "assert.equal"),
                                  ("private-type-canary: secret-canary", "unknown")):
            with self.subTest(expected=expected):
                self.assertEqual({"category": expected, "locations": []},
                                 evidence.safe_failure(message, "private-stack-canary"))

    def test_known_kubernetes_failure_exports_only_fixed_type_and_status(self):
        for status, expected in (("Conflict", 409), ("Forbidden", 403), ("InternalServerError", 500)):
            failure = evidence.safe_failure(
                f"k8s.Autorest.HttpOperationException : Operation returned an invalid status code '{status}'\n"
                "headers-canary secret-body-canary workload-canary", "cookie-stack-canary")
            self.assertEqual({"category": "kubernetes.http", "status": expected, "locations": []}, failure)
            self.assertNotIn("canary", json.dumps(failure))
        unknown = evidence.safe_failure(
            "k8s.Autorest.HttpOperationException : Operation returned an invalid status code 'status-canary'", "")
        self.assertEqual({"category": "kubernetes.http", "locations": []}, unknown)

    def test_container_start_failures_export_only_fixed_categories(self):
        api = "Docker.DotNet.DockerApiException : Docker API responded with status code='InternalServerError', response='{}'."
        for response, expected in (
                ("rootlessport listen tcp :40001: bind: address already in use", {"category": "container.port-in-use"}),
                ("endpoint name-canary: failed to bind host port 0.0.0.0:40001/tcp: address already in use",
                 {"category": "container.port-in-use"}),
                ("endpoint name-canary: failed to bind host port for 0.0.0.0:40001:172.17.0.3:6379/tcp: address already in use",
                 {"category": "container.port-in-use"}),
                ("endpoint name-canary: failed to bind host port for [::]:40001:172.17.0.3:6379/tcp: address already in use",
                 {"category": "container.port-in-use"}),
                ("endpoint name-canary: failed to bind host port [::]:40001/tcp: address already in use",
                 {"category": "container.port-in-use"}),
                ("endpoint name-canary: Bind for 0.0.0.0:40001 failed: port is already allocated",
                 {"category": "container.port-in-use"}),
                ("connection refused canary", {"category": "container.api", "status": 500}),
                ("address already in use", {"category": "container.api", "status": 500})):
            with self.subTest(response=response):
                failure = evidence.safe_failure(api.replace("{}", response), "stack-canary")
                self.assertEqual({**expected, "locations": []}, failure)
        self.assertEqual({"category": "container.api", "locations": []}, evidence.safe_failure(
            "Docker.DotNet.DockerApiException : Docker API responded with status code='status-canary'", ""))
        self.assertEqual({"category": "container.exited", "locations": []}, evidence.safe_failure(
            "DotNet.Testcontainers.Containers.ContainerNotRunningException : Container id-canary exited", ""))
        # The text alone, in another exception, is not a container failure.
        self.assertEqual({"category": "invalid.operation", "locations": []}, evidence.safe_failure(
            "System.InvalidOperationException : Bind for 0.0.0.0:40001 failed: port is already allocated", ""))

    def test_mongo_start_failure_exports_only_numbers_and_known_causes(self):
        states = "pole-mongo: state=Exited, health=none, exit=48; pole-server: state=Waiting, health=Unhealthy, exit=none"
        first = "MongoDB error: event=20568, code=9001, cause=address-unavailable"
        second = "MongoDB error: event=22435, code=-31804, cause=unclassified"
        third = "MongoDB error: event=23092, code=none, cause=disk-full"
        start = "System.InvalidOperationException : Aspire startup failed. "
        inner = "\n---- System.InvalidOperationException : inner-canary 192.0.2.1"
        address = {"event": 20568, "code": 9001, "cause": "address-unavailable"}
        for message, errors in (
                (f"{start}{states} {first}{inner}", [address]),
                (f"{start}{states} {first}".replace("exit=48", "exit=-1"), [address]),
                (f"{start}pole-mongo: no snapshot {first}{inner}".replace("\n", "\r\n"), [address]),
                (f"{start}Resource states unavailable. {first}; {second}; {third}{inner}",
                 [address, {"event": 22435, "code": -31804, "cause": "unclassified"},
                  {"event": 23092, "cause": "disk-full"}])):
            with self.subTest(message=message):
                self.assertEqual({"category": "mongo.startup", "errors": errors, "locations": []},
                                 evidence.safe_failure(message, "stack-canary"))
        canary = "2026-12-26T19:33:40.8772320Z mongodb://user-canary@192.0.2.1"
        for message in (
                f"{start}{states} {first} {canary}{inner}",
                f"{start}{states} {first}\n{canary}",
                f"{start}{states} {first}; {canary}",
                f"{start}{states} {canary} {first}{inner}",
                f"{start}{canary} {states} {first}{inner}",
                f"{start}{states.replace('Exited', canary)} {first}{inner}",
                f"{start}{states} {first.replace('address-unavailable', '192.0.2.1')}{inner}",
                f"{start}{states} {first.replace('address-unavailable', 'address-unavailable-canary')}{inner}",
                f"{start}{states} {first.replace('9001', 'canary')}{inner}",
                f"{start}{states} {first.replace('9001', '9' * 11)}{inner}",
                f"{start}{states} {first.replace('20568', '9' * 20)}{inner}",
                f"{start}{states} {'; '.join([first] * 9)}{inner}",
                f"{start}{states} MongoDB native error details unavailable.{inner}",
                f"System.InvalidOperationException : {first}"):
            with self.subTest(message=message):
                self.assertEqual({"category": "invalid.operation", "locations": []},
                                 evidence.safe_failure(message, "stack-canary"))
        self.assertEqual({"category": "unknown", "locations": []},
                         evidence.safe_failure(f"{canary}\n{start}{states} {first}{inner}", "stack-canary"))

    def test_api_failure_exports_only_names_that_the_source_proves(self):
        source = "src/features/SourceBuilds/SourceBuilds.Application/Jobs/SourceBuildJobExecutor.cs"
        text = ("Xunit.Sdk.XunitException : Expected build 'id-canary' to succeed, but it failed. "
                "Message: password=canary at mongodb://user:canary@192.0.2.1")
        error = ("API error: level=fail, logger=SourceBuildJobExecutor, "
                 f"exceptions=HttpOperationException+TimeoutException, at={source}:12")
        proven = {"level": "fail", "logger": "SourceBuildJobExecutor",
                  "exceptions": ["HttpOperationException", "TimeoutException"], "file": source, "line": 12}
        bare = "API error: level=crit, logger=SourceBuildJobExecutor, exceptions=none, at=none"
        forged = "API failure: code=KubernetesRequestFailed\n" + error.replace("fail,", "crit,")
        cleanup = "\n---- System.AggregateException : Cleanup for 'canary' failed."
        code = "API failure: code=BuildKitBuildRejected"
        for message, expected in (
                (f"{text}\n{code}\n{error}", {"code": "BuildKitBuildRejected", "errors": [proven]}),
                (f"{text}\r\n{code}\r\n{error}", {"code": "BuildKitBuildRejected", "errors": [proven]}),
                (f"{text}\n{code}", {"code": "BuildKitBuildRejected", "errors": []}),
                (f"{text}\nAPI failure: code=none\n{bare}",
                 {"errors": [{"level": "crit", "logger": "SourceBuildJobExecutor", "exceptions": []}]}),
                # A source repository that could not be linked has no failure code, but more free text.
                ("System.Net.Http.HttpRequestException : Pole could not link the analyzed source repository: 500.\n"
                 f"API detail: message=canary, details=canary\n{forged}\n"
                 f"GitHub stub requests:\nGET /canary/42\nAPI failure: code=none\n{error}", {"errors": [proven]}),
                # The scenario and its cleanup both failed.
                (f"System.AggregateException : Both failed. ({text}\n{code}\n{error}) (canary)"
                 f"\n---- {text}\n{code}\n{error}{cleanup}",
                 {"code": "BuildKitBuildRejected", "errors": [proven]}),
                # The text of the API imitates the lines.
                (f"{text} {forged}\n{forged}\n{code}\n{error}",
                 {"code": "BuildKitBuildRejected", "errors": [proven]})):
            with self.subTest(message=message):
                failure = evidence.safe_failure(message, "stack-canary")
                self.assertEqual(expected, failure["api"])
                self.assertNotIn("canary", json.dumps(failure))
                self.assertNotIn("192.0.2.1", json.dumps(failure))

    def test_api_failure_names_a_value_without_proof_unlisted(self):
        def export(code="BuildKitBuildRejected", logger="SourceBuildJobExecutor", exceptions="none", at="none"):
            return evidence.safe_failure(
                f"Xunit.Sdk.XunitException : text\nAPI failure: code={code}\n"
                f"API error: level=fail, logger={logger}, exceptions={exceptions}, at={at}", "")["api"]

        # Words that the source contains, but not as a declaration, an exception or a code.
        for name in ("vpole", "admin", "Pole", "Admin", "ConfigureAwait", "canary", "unlisted"):
            with self.subTest(name=name):
                self.assertEqual("unlisted", export(code=name)["code"])
                self.assertEqual("unlisted", export(logger=name)["errors"][0]["logger"])
                self.assertEqual(["unlisted"], export(exceptions=name)["errors"][0]["exceptions"])
        # Each kind of name has its own proof.
        self.assertEqual("unlisted", export(code="SourceBuildJobExecutor")["code"])
        self.assertEqual("unlisted", export(logger="BuildKitBuildFailed")["errors"][0]["logger"])
        self.assertEqual(["unlisted", "TimeoutException"],
                         export(exceptions="CanaryException+TimeoutException")["errors"][0]["exceptions"])
        source = "src/api/Pole.Server/Program.cs"
        for location in (f"{source}:9999999", "src/canary.cs:1", "src/../canary.cs:1"):
            with self.subTest(location=location):
                error = export(at=location)["errors"][0]
                self.assertEqual("unlisted", error["file"])
                self.assertNotIn("line", error)

    def test_api_failure_ignores_text_that_is_not_the_end_of_the_message(self):
        code = "API failure: code=BuildKitBuildRejected"
        error = "API error: level=fail, logger=SourceBuildJobExecutor, exceptions=none, at=none"
        for message in (
                f"text\n{code}\n{error}\ncanary",
                f"text\n{code}\n{error} canary",
                f"text {code}\n{error}",
                f"text\n{error}",
                f"text\n{code}\n{error.replace('fail', 'canary')}",
                "\n".join([f"text\n{code}", *[error] * 9])):
            with self.subTest(message=message):
                self.assertNotIn("api", evidence.safe_failure(message, ""))

    def test_second_api_process_exports_only_its_state_and_exit_code(self):
        def snapshot(state, code):
            return ("pole-server-replica: instance=pole-server-replica-canary, sameLogicalResource=True, "
                    f"state={state}, health=Healthy, startUtc=2026-12-29T08:00:00.0000000Z, "
                    f"stopUtc=none, exit={code}, started=True, verifiedStop=False")

        start = ("System.AggregateException : The test body and resource cleanup both failed. "
                 "(The realtime API replica stop was not verified: commandSucceeded=True. Before: ")
        for state, code, expected in (
                ("Exited", "134", {"state": "Exited", "exit": 134}),
                ("Finished", "-1", {"state": "Finished", "exit": -1}),
                ("Running", "none", {"state": "Running"}),
                ("Canary", "134", {"state": "unlisted", "exit": 134})):
            with self.subTest(state=state, code=code):
                failure = evidence.safe_failure(
                    f"{start}{snapshot('Running', 'none')}. Current: {snapshot(state, code)}) (canary)", "")
                self.assertEqual({"category": "aggregate", "locations": [], "replica": expected}, failure)
        for code in ("canary", "1234567890"):
            with self.subTest(code=code):
                self.assertNotIn("replica", evidence.safe_failure(f"{start}{snapshot('Exited', code)}", ""))
        fixture = (evidence.REPOSITORY_ROOT / "tests/Pole.Tests.E2E/Infrastructure/PoleE2EFixture.cs").read_text()
        method = fixture.split("public string GetRealtimeReplicaLifecycleSnapshot()")[1].split("public async Task")[0]
        states = set(re.findall(r'"([A-Z][A-Za-z]+)"', method))
        self.assertIn("Exited", states)
        self.assertEqual(states, evidence.REPLICA_STATES)
        self.assertIn("state={state}, health=", method)

    def test_container_start_names_only_known_causes(self):
        errors = evidence.IMAGE_PULL.pattern.split("|")
        self.assertEqual(4, len(errors))
        registry = "https://mcr.microsoft.com/v2/"
        browser = (evidence.REPOSITORY_ROOT
                   / "tests/Pole.Tests.E2E/Infrastructure/PlaywrightBrowserContainer.cs").read_text()
        self.assertIn('$"mcr.microsoft.com/playwright:', browser)
        for text, cause in (
                *((f"Get {registry}: {text}", {"cause": "image-pull"}) for text in (*errors, *map(str.upper, errors))),
                (f"Get {registry}: canary", {"cause": "image-registry"}),
                ("Head https://registry-1.docker.io/v2/canary: canary", {"cause": "image-registry"}),
                (f"Get {registry}: toomanyrequests: canary", {"cause": "pull-limit"}),
                ("Get https://canary/v2/: canary", {})):
            with self.subTest(text=text):
                self.assertEqual(
                    {"category": "container.api", "status": 500, "locations": [], **cause},
                    evidence.safe_failure(
                        "Docker.DotNet.DockerApiException : Docker API responded with status "
                        f"code='InternalServerError', response='{text}'", ""))

    def test_exports_a_failed_attempt_with_fixed_words_only(self):
        failed = {"phase": "ContainerAttemptFailed", "attempt": 2, "status": 500, "elapsedMs": 1132,
                  "step": "helper-start", "cause": "unlisted"}
        self.assertEqual(failed, evidence.safe_phase({
            **failed, "container": "name-canary", "image": "image-canary", "message": "runtime-canary 192.0.2.1"}))
        for word in ("canary", "192.0.2.1", "helper-start canary", ["create"], 5):
            with self.subTest(word=word):
                self.assertEqual({"phase": "ContainerAttemptFailed", "step": "unlisted", "cause": "unlisted"},
                                 evidence.safe_phase({"phase": "ContainerAttemptFailed", "step": word, "cause": word}))
        self.assertEqual({"phase": "Started"}, evidence.safe_phase({"phase": "Started", "step": None, "cause": None}))

    def test_knows_the_same_words_and_texts_as_the_container_start(self):
        source = (evidence.REPOSITORY_ROOT / "src/api/Pole.Testing/ContainerStartFailure.cs").read_text()
        steps = source.split("Methods =\n")[1].split("];")[0]
        self.assertEqual(evidence.START_STEPS, set(re.findall(r'"([a-z]+(?:-[a-z]+)?)"', steps)) | {"unlisted"})
        causes = source.split("public static string Cause(")[1].split("    }\n")[0]
        self.assertEqual(evidence.START_CAUSES, set(re.findall(r'"([a-z-]+)"', causes)) | {"unlisted"})
        for pattern in (evidence.PULL_LIMIT, evidence.IMAGE_PULL, evidence.IMAGE_REGISTRY):
            self.assertRegex(source, r'GeneratedRegex\(\s*@?"' + re.escape(pattern.pattern) + '"')

    def test_warns_about_failed_starts_of_a_green_job(self):
        def export():
            return subprocess.run([
                "python3", str(Path(__file__).parents[1] / "export_test_evidence.py"),
                "--input", str(self.raw), "--phases-directory", str(self.phases), "--output", str(self.output),
            ], capture_output=True, text=True)

        journal = self.phases / "browser.jsonl"
        journal.write_text(json.dumps({"phase": "ContainerStarted", "attempt": 1}) + "\n")
        self.assertNotIn("::warning", export().stdout)
        journal.write_text("".join(json.dumps(record) + "\n" for record in (
            {"phase": "ContainerAttemptFailed", "attempt": 1, "status": 500, "step": "create", "message": "canary"},
            {"phase": "ContainerStarted", "attempt": 2})))
        exported = export()
        self.assertEqual(0, exported.returncode)
        self.assertIn("::warning title=Failed container starts::1 attempts", exported.stdout)
        self.assertEqual(1, json.loads((self.output / "summary.json").read_text())["failed_container_starts"])
        self.assertNotIn("canary", exported.stdout + "".join(path.read_text() for path in self.output.iterdir()))

    # The text before the last line, as CreateTimeoutExceptionAsync writes it.
    POD_TEXT = ("System.TimeoutException : Pod pod-canary did not become ready.\n"
                "Target: default; namespace: namespace-canary\nNamespace phase: Active\n"
                "Pod pod-canary: phase=Pending; node=node-canary; containers=container-canary:ready=False\n"
                "Event Warning/Failed: Pod/pod-canary: Failed to pull image \"registry-canary/image-canary\": 192.0.2.1")
    POD_LINE = "Pod states: phase=Pending, reason=none, scheduling=none, containers=main:waiting:ImagePullBackOff:none"

    def test_pod_that_did_not_start_exports_only_known_reasons(self):
        def pod(containers, **values):
            return {"phase": "Pending", "containers": containers, **values}

        backoff = pod([{"init": False, "state": "waiting", "reason": "ImagePullBackOff"}])
        for line, expected in (
                (self.POD_LINE, {"states": [backoff]}),
                (self.POD_LINE.replace("states: ", "states: pull-limit; "), {"cause": "pull-limit", "states": [backoff]}),
                ("Pod states: phase=Pending, reason=none, scheduling=Unschedulable, containers=none",
                 {"states": [pod([], scheduling="Unschedulable")]}),
                ("Pod states: phase=Pending, reason=none, scheduling=none, "
                 "containers=init:waiting:CrashLoopBackOff:OOMKilled+main:waiting:PodInitializing:none; "
                 "phase=Failed, reason=Evicted, scheduling=none, containers=main:terminated:Error:none+main:running:none:none",
                 {"states": [
                     pod([{"init": True, "state": "waiting", "reason": "CrashLoopBackOff", "last": "OOMKilled"},
                          {"init": False, "state": "waiting", "reason": "PodInitializing"}]),
                     {"phase": "Failed", "reason": "Evicted", "containers": [
                         {"init": False, "state": "terminated", "reason": "Error"}, {"init": False, "state": "running"}]}]}),
                ("Pod states: none", {"states": []}),
                ("Pod states: pull-limit; none", {"cause": "pull-limit", "states": []}),
                ("Pod states: unavailable", "unavailable")):
            for end in ("", "\n---- System.OperationCanceledException : inner-canary 192.0.2.1"):
                with self.subTest(line=line, end=end):
                    failure = evidence.safe_failure(f"{self.POD_TEXT}\n{line}{end}", "stack-canary")
                    self.assertEqual({"category": "timeout", "locations": [], "pods": expected}, failure)

    def test_pod_line_never_exports_a_word_that_is_not_listed(self):
        fields = "phase=Canary, reason=Canary, scheduling=Canary, containers="
        for state in ("waiting", "terminated"):
            with self.subTest(state=state):
                failure = evidence.safe_failure(
                    f"{self.POD_TEXT}\nPod states: {fields}init:{state}:Canary:Canary", "")
                self.assertEqual({"states": [{
                    "phase": "unlisted", "reason": "unlisted", "scheduling": "unlisted",
                    "containers": [{"init": True, "state": state, "reason": "unlisted", "last": "unlisted"}]}]},
                    failure["pods"])
        # A reason is proven for its own field only.
        moved = evidence.safe_failure(f"{self.POD_TEXT}\n{self.POD_LINE.replace('waiting', 'terminated')}", "")
        self.assertEqual("unlisted", moved["pods"]["states"][0]["containers"][0]["reason"])

    def test_text_that_imitates_the_pod_line_is_not_read(self):
        for message in (
                f"{self.POD_TEXT}\n{self.POD_LINE} canary",
                f"{self.POD_TEXT}\n{self.POD_LINE}\ncanary",
                f"{self.POD_TEXT} {self.POD_LINE}",
                f"{self.POD_TEXT}\n{self.POD_LINE.replace('Pending', 'pod-canary')}",
                f"{self.POD_TEXT}\n{self.POD_LINE.replace('Pending', '192.0.2.1')}",
                f"{self.POD_TEXT}\n{self.POD_LINE.replace('main', 'container-canary')}",
                f"{self.POD_TEXT}\n{self.POD_LINE.replace('none, scheduling', 'image/canary, scheduling')}"):
            with self.subTest(message=message):
                self.assertEqual({"category": "timeout", "locations": []}, evidence.safe_failure(message, ""))
        # The text of an event comes before the line of the fixture.
        failure = evidence.safe_failure(f"{self.POD_TEXT}\n{self.POD_LINE}\nPod states: none", "")
        self.assertEqual({"states": []}, failure["pods"])

    def test_exports_the_attempts_of_a_container_start(self):
        taken = {"phase": "ContainerPortTaken", "attempt": 1}
        self.assertEqual(taken, evidence.safe_phase({**taken, "port": 40001, "container": "name-canary"}))

    def test_exports_the_exit_code_of_a_container_and_no_other_text(self):
        exited = {"phase": "ContainerExited", "attempt": 2, "exitCode": 137}
        self.assertEqual(exited, evidence.safe_phase({**exited, "state": "state-canary", "log": "password-canary"}))
        for code in (-1, True, "137 canary", None):
            with self.subTest(code=code):
                self.assertEqual({"phase": "ContainerExited"},
                                 evidence.safe_phase({"phase": "ContainerExited", "exitCode": code}))

    def test_controlled_failed_run_preserves_failure_and_exports_no_sensitive_output(self):
        failed = subprocess.run(["python3", "-c", "raise SystemExit(3)"])
        (self.raw / "run.trx").write_text('''<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<TestDefinitions><UnitTest id="test"><TestMethod className="Pole.Tests.Controlled" name="Fails" /></UnitTest></TestDefinitions>
<Results><UnitTestResult testId="test" testName="Fails(secret-parameter-canary)" outcome="Failed"><Output><ErrorInfo><Message>Bearer credential-canary</Message><StackTrace>payload-canary</StackTrace></ErrorInfo><StdOut>cookie-canary workload-canary</StdOut></Output></UnitTestResult></Results>
<ResultSummary outcome="Failed"><Counters total="1" executed="1" passed="0" failed="1" /><Output><StdOut>response-body-canary</StdOut></Output></ResultSummary></TestRun>''')
        (self.phases / "run.jsonl").write_text(json.dumps({
            "phase": "RequestStarted", "resource": "a" * 64, "elapsedMs": 3, "request": 1,
            "headers": "header-canary", "body": "body-canary", "url": "url-token-canary",
        }) + "\n")
        result = evidence.export_evidence(self.raw, self.phases, self.output)
        self.assertEqual(3, failed.returncode)
        self.assertEqual(1, result["reports"][0]["counts"]["failed"])
        self.assertEqual(1, result["phase_files"])
        text = "".join(p.read_text() for p in self.output.iterdir())
        self.assertNotIn("canary", text)
        self.assertIn("Pole.Tests.Controlled.Fails", text)
        self.assertIn('outcome="Failed"', text)
        self.assertIn('"phase": "RequestStarted"', text)

    def test_rejects_untyped_phase_values_and_unknown_fields(self):
        value = evidence.safe_phase({"phase": "Failed", "status": "Bearer private-canary",
                                     "resource": "private-canary", "elapsedMs": True, "body": "private-canary"})
        self.assertEqual({"phase": "Failed"}, value)
        self.assertIsNone(evidence.safe_phase({"phase": "private-canary"}))

    def test_exports_only_error_codes_that_the_source_defines(self):
        problem = {"phase": "ProblemReceived", "status": 409, "code": "redis-services.update.concurrent-change"}
        self.assertEqual(problem, evidence.safe_phase(problem))
        for code in ("private.tenant-canary", "Bearer canary", ["redis-services.update.concurrent-change"], None):
            with self.subTest(code=code):
                self.assertEqual({"phase": "ProblemReceived"},
                                 evidence.safe_phase({"phase": "ProblemReceived", "code": code}))

    def test_exports_the_size_of_a_gap_in_a_long_journal(self):
        self.assertEqual({"phase": "Truncated", "omitted": 4232},
                         evidence.safe_phase({"phase": "Truncated", "omitted": 4232, "scenario": "canary"}))

    def test_accepts_every_phase_that_the_journal_records(self):
        source = (evidence.REPOSITORY_ROOT / "src/api/Pole.Testing/TestPhaseJournal.cs").read_text()
        phases = set(re.findall(r"\w+", re.search(r"enum TestPhase\s*{([^}]*)}", source)[1]))
        self.assertIn("Started", phases)
        self.assertEqual(phases, evidence.PHASES)

    def test_malformed_and_oversized_reports_are_counted_without_echoing_input(self):
        (self.raw / "broken.trx").write_text("private-canary")
        (self.phases / "large.jsonl").write_text("private-canary" * 100_000)
        result = evidence.export_evidence(self.raw, self.phases, self.output)
        self.assertEqual(2, result["export_errors"])
        self.assertNotIn("private-canary", (self.output / "summary.json").read_text())

    def test_theory_parameter_values_are_not_exported_as_test_names(self):
        (self.raw / "input.trx").write_text('''<TestRun><Results><UnitTestResult testName="method(payload-canary)" outcome="NotExecuted" /></Results><ResultSummary outcome="Completed"><Counters total="1" notExecuted="1" /></ResultSummary></TestRun>''')
        evidence.export_evidence(self.raw, self.phases, self.output)
        text = "".join(p.read_text() for p in self.output.iterdir())
        self.assertNotIn("payload-canary", text)
        self.assertIn('outcome="NotExecuted"', text)

    def running(self, name, value):
        directory = self.phases / "running-tests"
        directory.mkdir(exist_ok=True)
        (directory / name).write_text(value if isinstance(value, str) else json.dumps(value))

    def test_names_the_tests_that_were_running_with_their_seconds(self):
        fixture = "Pole.Tests.Integration.Infrastructure.IntegrationFixtureContractTests"
        method = "EveryMongoTestDeclaresItsCollectionAndPhysicalIsolationWhenGlobal"
        relay = {"class": "Pole.Testing.Tests.TestTimingsTests",
                 "method": "Concurrent_async_scopes_preserve_complete_records_and_instance_identity"}
        now = int(evidence.time.time() * 1000)
        self.running("1.json", {**relay, "startedMs": now - 5_000})
        self.running("2.json", {"class": fixture, "method": method, "startedMs": now - 2_400_000})
        result = evidence.export_evidence(self.raw, self.phases, self.output)
        self.assertEqual([f"{fixture}.{method}", f"{relay['class']}.{relay['method']}"],
                         [item["test"] for item in result["running_tests"]])
        for expected, item in zip((2400, 5), result["running_tests"]):
            self.assertAlmostEqual(expected, item["seconds"], delta=60)
        self.assertEqual(0, result["export_errors"])
        self.assertEqual(result, json.loads((self.output / "summary.json").read_text()))

    def test_running_tests_export_only_names_that_the_test_source_declares(self):
        name = {"class": "Pole.Testing.Tests.TestTimingsTests",
                "method": "Concurrent_async_scopes_preserve_complete_records_and_instance_identity"}
        now = int(evidence.time.time() * 1000)
        for index, value in enumerate((
                {**name, "class": "Pole.Testing.Tests.SecretCanary"},
                {**name, "class": "Canary.Testing.Tests.TestTimingsTests"},
                {**name, "class": "Pole.Testing.Tests.TestTimingsTests+Canary"},
                {**name, "method": "canary"},
                {**name, "method": name["method"] + "(password: canary)"},
                {**name, "method": ["canary"]},
                {"message": "Bearer canary"},
                {**name, "arguments": "canary", "output": "cookie-canary", "startedMs": now})):
            self.running(f"{index}.json", value)
        self.running("invalid.json", "private-canary")
        self.running("list.json", '["private-canary"]')
        self.running("large.json", "canary" * 10_000)
        exported = subprocess.run(
            ["python3", str(Path(evidence.__file__)), "--input", str(self.raw), "--phases-directory", str(self.phases),
             "--output", str(self.output)], text=True, capture_output=True, check=False)
        summary = (self.output / "summary.json").read_text()
        self.assertNotIn("canary", (summary + exported.stdout + exported.stderr).lower())
        result = json.loads(summary)
        self.assertEqual(["test", "seconds"], list(next(item for item in result["running_tests"] if item["test"] != "unlisted")))
        self.assertEqual([f"{name['class']}.{name['method']}", *["unlisted"] * 7],
                         sorted(item["test"] for item in result["running_tests"]))
        self.assertEqual(3, result["export_errors"])

    def test_names_the_class_whose_cleanup_failed_after_all_tests_passed(self):
        fixture = "Pole.Tests.Integration.Infrastructure"
        failures = (("Class", f"{fixture}.MongoReplicaSetFixtureTests", evidence.NOT_CLEAN),
                    ("Class", f"{fixture}.SecretCanary", "System.TimeoutException"),
                    ("Collection", "integration-tenant-2", evidence.NOT_CLEAN),
                    ("Collection", "canary-collection", "Canary.PrivateException"))
        infos = "".join(f"<RunInfo outcome='Error'><Text>[xUnit.net 00:00:04.15]     [Test {kind} Cleanup Failure ({name})] "
                        f"{exception} : password-canary</Text></RunInfo>" for kind, name, exception in failures)
        (self.raw / "input.trx").write_text(
            "<TestRun><Results /><ResultSummary outcome='Failed'><Counters total='3' executed='3' passed='3' />"
            f"<RunInfos>{infos}<RunInfo><Text>host-canary</Text></RunInfo></RunInfos></ResultSummary></TestRun>")
        report = evidence.export_evidence(self.raw, self.phases, self.output)["reports"][0]
        self.assertEqual([{"kind": "class", "name": f"{fixture}.MongoReplicaSetFixtureTests", "category": "mongo.not-clean"},
                          {"kind": "class", "name": "unlisted", "category": "timeout"},
                          {"kind": "collection", "name": "integration-tenant-2", "category": "mongo.not-clean"},
                          {"kind": "collection", "name": "unlisted", "category": "unknown"}], report["cleanup_failures"])
        self.assertNotIn("canary", "".join(path.read_text().lower() for path in self.output.iterdir()))
        infrastructure = evidence.REPOSITORY_ROOT / "tests/Pole.Tests.Integration/Infrastructure"
        self.assertIn(f"class {evidence.NOT_CLEAN.rsplit('.', 1)[1]}", (infrastructure / "MongoReplicaSetFixture.cs").read_text())
        self.assertEqual(evidence.COLLECTIONS, set(re.findall(
            r'const string \w+ = "([^"]+)"', (infrastructure / "IntegrationTestCollection.cs").read_text())))

    def test_running_test_with_an_impossible_start_has_no_seconds(self):
        now = int(evidence.time.time() * 1000)
        for started in (None, True, "canary", -1, now + 3_600_000, 10**400):
            self.running("1.json", {"startedMs": started})
            self.assertEqual(([{"test": "unlisted"}], 0),
                             evidence.running_tests(self.phases / "running-tests", now))

    def test_running_test_that_ends_during_the_export_is_no_error(self):
        directory = self.phases / "running-tests"
        directory.mkdir()
        (directory / "1.json").symlink_to(directory / "ended")
        self.assertEqual(([], 0), evidence.running_tests(directory, 0))
        self.assertEqual(([], 0), evidence.running_tests(self.phases / "missing", 0))

    def test_headroom_contains_only_capacity_and_boolean_node_conditions(self):
        (self.raw / "headroom-before-backend-18.json").write_text(json.dumps({
            "phase": "before-backend-18", "disk_free": 123, "memory": {"MemAvailable": 456, "token": "private-canary"},
            "targets": [{"id": "a" * 64, "kubeconfig": "private-canary", "nodes": [{"Ready": True, "message": "private-canary"}]}],
        }))
        evidence.export_evidence(self.raw, self.phases, self.output)
        text = (self.output / "summary.json").read_text()
        self.assertNotIn("private-canary", text)
        self.assertEqual(123, json.loads(text)["headroom"][0]["disk_free"])

    def test_controlled_frontend_failure_exports_typed_outcomes_without_arbitrary_text(self):
        failed = subprocess.run(["python3", "-c", "raise SystemExit(3)"])
        report = self.raw / "frontend.json"
        report.write_text(json.dumps(self.frontend_report()))
        result = evidence.export_evidence(self.raw, self.phases, self.output, report)
        self.assertEqual(3, failed.returncode)
        self.assertEqual(0, result["export_errors"])
        self.assertEqual("frontend.json", result["frontend_report"])
        safe = json.loads((self.output / "frontend.json").read_text())
        self.assertFalse(safe["success"])
        self.assertEqual(1, safe["counts"]["numFailedTests"])
        self.assertEqual("failed", safe["suites"][0]["outcome"])
        self.assertEqual("failed", safe["suites"][0]["tests"][0]["outcome"])
        self.assertEqual(42, safe["suites"][0]["duration_ms"])
        self.assertEqual(12.5, safe["suites"][0]["tests"][0]["duration_ms"])
        self.assertRegex(safe["suites"][0]["id"], r"^[a-f0-9]{64}$")
        self.assertRegex(safe["suites"][0]["tests"][0]["id"], r"^[a-f0-9]{64}$")
        text = "".join(path.read_text() for path in self.output.iterdir())
        self.assertNotIn("canary", text)
        self.assertNotIn("failureMessages", text)
        self.assertNotIn("fullName", text)

    def test_frontend_cli_preserves_safe_failure_evidence_after_the_test_process_failed(self):
        report = self.raw / "frontend.json"
        report.write_text(json.dumps(self.frontend_report()))
        exported = subprocess.run([
            "python3", str(Path(__file__).parents[1] / "export_test_evidence.py"),
            "--input", str(self.raw), "--phases-directory", str(self.phases), "--output", str(self.output),
            "--frontend-report", str(report),
        ], capture_output=True, text=True)
        self.assertEqual(0, exported.returncode)
        safe = json.loads((self.output / "frontend.json").read_text())
        self.assertEqual(1, safe["counts"]["numFailedTests"])
        self.assertNotIn("canary", exported.stdout + exported.stderr)

    def test_missing_invalid_and_oversized_frontend_reports_produce_safe_error_summaries(self):
        report = self.raw / "private-report-canary.json"
        for content in (None, "private-invalid-canary", "[]", "null", '{"success":true}',
                        json.dumps(self.frontend_report(numFailedTests="counter-canary")),
                        json.dumps(self.frontend_report(testResults="payload-canary")),
                        "size-canary" * (32 * 1024 * 1024 // len("size-canary") + 1)):
            with self.subTest(content_type=type(content).__name__):
                if content is None:
                    report.unlink(missing_ok=True)
                else:
                    report.write_text(content)
                result = evidence.export_evidence(self.raw, self.phases, self.output, report)
                self.assertEqual(1, result["export_errors"])
                self.assertIsNone(result["frontend_report"])
                self.assertNotIn("canary", (self.output / "summary.json").read_text())

    def test_invalid_frontend_report_does_not_leave_previous_success_metadata(self):
        report = self.raw / "frontend.json"
        report.write_text(json.dumps(self.frontend_report()))
        evidence.export_evidence(self.raw, self.phases, self.output, report)
        self.assertTrue((self.output / "frontend.json").exists())
        report.write_text("invalid-canary")
        result = evidence.export_evidence(self.raw, self.phases, self.output, report)
        self.assertEqual(1, result["export_errors"])
        self.assertFalse((self.output / "frontend.json").exists())
        self.assertNotIn("canary", (self.output / "summary.json").read_text())

    def test_frontend_missing_report_cli_fails_but_still_writes_the_bounded_summary(self):
        exported = subprocess.run([
            "python3", str(Path(__file__).parents[1] / "export_test_evidence.py"),
            "--input", str(self.raw), "--phases-directory", str(self.phases), "--output", str(self.output),
            "--frontend-report", str(self.raw / "missing-canary.json"),
        ], capture_output=True, text=True)
        self.assertEqual(1, exported.returncode)
        self.assertEqual(1, json.loads((self.output / "summary.json").read_text())["export_errors"])
        self.assertNotIn("canary", exported.stdout + exported.stderr)

    def test_frontend_durations_and_unknown_outcomes_cannot_export_arbitrary_values(self):
        for value in (True, -1, float("nan"), float("inf"), 10**400, "duration-canary"):
            self.assertIsNone(evidence.frontend_duration(value))
        self.assertEqual(12.5, evidence.frontend_duration(12.5))
        self.assertEqual("error", evidence.frontend_outcome("outcome-canary"))
        self.assertEqual("error", evidence.frontend_outcome([]))

    def test_frontend_failure_artifact_is_always_uploaded_and_raw_report_is_excluded(self):
        workflow = (Path(__file__).parents[2] / ".github/workflows/kubernetes-lab.yml").read_text()
        frontend = workflow.split("  frontend:\n", 1)[1]
        for step in ("Export safe frontend test evidence", "Upload safe frontend test evidence"):
            block = frontend.split(f"      - name: {step}\n", 1)[1].split("      - name:", 1)[0]
            self.assertIn("if: always()", block)
        coverage = frontend.split("      - name: Upload frontend coverage report\n", 1)[1].split("      - name:", 1)[0]
        self.assertIn("!src/api/frontend/coverage/tests.json", coverage)
        self.assertIn("--frontend-report src/api/frontend/coverage/tests.json", frontend)

    @staticmethod
    def frontend_report(**overrides):
        report = {
            "success": False, "numTotalTestSuites": 1, "numPassedTestSuites": 0,
            "numFailedTestSuites": 1, "numPendingTestSuites": 0,
            "numTotalTests": 1, "numPassedTests": 0, "numFailedTests": 1,
            "numPendingTests": 0, "numTodoTests": 0,
            "testResults": [{
                "name": "suite-header-canary.test.tsx", "status": "failed", "startTime": 1000, "endTime": 1042,
                "message": "Bearer secret-canary", "console": "cookie-canary",
                "assertionResults": [{
                    "title": "title-canary", "fullName": "theory(parameter-canary)",
                    "ancestorTitles": ["suite-canary"], "status": "failed", "duration": 12.5,
                    "failureMessages": ["header-canary body-canary workload-log-canary"],
                    "failureDetails": {"token": "token-canary", "cookie": "cookie-canary"},
                    "meta": {"payload": "payload-canary"},
                }],
            }],
            "snapshot": {"failure": "snapshot-body-canary"}, "testResultsProcessor": "console-canary",
        }
        report.update(overrides)
        return report


if __name__ == "__main__":
    unittest.main()
