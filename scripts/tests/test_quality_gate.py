# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import importlib.util
import io
import json
import os
import re
import shutil
import threading
from pathlib import Path
import subprocess
import tempfile
import unittest
import xml.etree.ElementTree as ET
from unittest.mock import patch

from test_template_evidence import complete_report


SPEC = importlib.util.spec_from_file_location("quality_gate", Path(__file__).parents[1] / "quality_gate.py")
gate = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(gate)


def setUpModule():
    # These tests never start heavy work, so they must not wait in the developer's machine-wide queue.
    queue = patch.dict(os.environ, {gate.HOST_SLOT_VARIABLE: "off"})
    queue.start()
    unittest.addModuleCleanup(queue.stop)


class HostSlotTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.log = self.root / "log"

    def enter(self, script, environment=None, failure=None, interpreter="/bin/sh"):
        command = self.root / "slot"
        command.write_text(f"#!{interpreter}\n{script}\n")
        command.chmod(0o755)
        variables = {"PATH": f"{self.root}:{os.environ['PATH']}", "SLOT_LOG": str(self.log), "CI": "", gate.HOST_SLOT_VARIABLE: ""}
        with patch.dict(os.environ, {**variables, **(environment or {})}), \
                patch.object(gate.sys, "stdout", new_callable=io.StringIO) as output:
            with gate.host_slot("e2e", "e2e tests"):
                during = self.log.read_text() if self.log.exists() else None
                if failure:
                    raise failure
        return during, output.getvalue()

    HOLDER = 'echo "$@" >> "$SLOT_LOG"; echo acquired; cat > /dev/null; echo released >> "$SLOT_LOG"'

    def test_holds_the_slot_until_the_work_ends(self):
        during, _ = self.enter(self.HOLDER)
        self.assertEqual("hold e2e --label quality gate: e2e tests\n", during)
        self.assertTrue(self.log.read_text().endswith("released\n"))

    def test_releases_the_slot_when_the_work_fails(self):
        with self.assertRaisesRegex(gate.GateError, "tests failed"):
            self.enter(self.HOLDER, failure=gate.GateError("tests failed"))
        self.assertTrue(self.log.read_text().endswith("released\n"))

    def test_a_broken_queue_does_not_block_the_gate(self):
        for interpreter in ("/bin/sh", str(self.root / "missing-interpreter")):
            with self.subTest(interpreter=interpreter):
                self.assertIn("without it", self.enter("exit 3", interpreter=interpreter)[1])
                with self.assertRaisesRegex(OSError, "disk full"):
                    self.enter("exit 3", interpreter=interpreter, failure=OSError("disk full"))

    def test_ci_and_opt_out_never_queue(self):
        for variables in ({"CI": "true"}, {gate.HOST_SLOT_VARIABLE: "off"}):
            with self.subTest(variables=variables):
                self.assertEqual((None, ""), self.enter(self.HOLDER, variables))

    def test_every_test_group_has_a_slot_class(self):
        self.assertEqual(set(gate.GROUPS), set(gate.HOST_SLOTS))


class EvidenceTests(unittest.TestCase):
    def test_format_failure_reports_evidence_without_dumping_every_source_argument(self):
        command = ["formatter", "a-very-long-source-list.cs"]
        with patch.object(gate.sys, "argv", ["quality_gate.py", "check-format"]), \
                patch.object(gate, "format_command", return_value=command), \
                patch.object(gate.subprocess, "run", return_value=subprocess.CompletedProcess(command, 1)), \
                patch.object(gate.sys, "stderr", new_callable=io.StringIO) as errors:
            self.assertEqual(1, gate.main())
        self.assertIn("CleanupCode formatting failed", errors.getvalue())
        self.assertNotIn("a-very-long-source-list.cs", errors.getvalue())

    def test_format_selects_only_files_of_the_branch_when_the_base_moved_on(self):
        def run(*args):
            subprocess.run(["git", "-c", "user.name=Test", "-c", "user.email=test@example.invalid", *args],
                           cwd=repository, check=True, capture_output=True)

        with tempfile.TemporaryDirectory() as directory:
            repository = Path(directory)
            run("init", "-q", "-b", "master")
            for name in ("Branch.cs", "Upstream.cs"):
                (repository / name).write_text("class A { }\n")
            run("add", ".")
            run("commit", "-qm", "base")
            run("switch", "-qc", "task")
            (repository / "Branch.cs").write_text("class B { }\n")
            run("commit", "-qam", "branch")
            run("switch", "-q", "master")
            (repository / "Upstream.cs").write_text("class C { }\n")
            run("commit", "-qam", "upstream")
            run("switch", "-q", "task")
            (repository / "New.cs").write_text("class D { }\n")
            with patch.object(gate, "ROOT", repository):
                self.assertEqual(["Branch.cs", "New.cs"], gate.changed_csharp("master"))

    def test_format_commands_use_safe_wrapper_without_losing_source_paths(self):
        paths = ["file with spaces.cs", "-leading.cs"]
        with patch.object(gate, "changed_csharp", return_value=paths):
            check = gate.format_command("origin/master")
            write = gate.format_command("origin/master", fix=True)
        self.assertEqual([gate.sys.executable, "scripts/cleanupcode.py", "--check", "--", *paths], check)
        self.assertEqual([gate.sys.executable, "scripts/cleanupcode.py", "--write", "--", *paths], write)

    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)

    def trx(self, total=1, passed=1, executed=1, outcome="Passed", summary="Completed"):
        path = self.root / "test.trx"
        path.write_text(f'''<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<Results><UnitTestResult testName="Example" outcome="{outcome}" /></Results>
<ResultSummary outcome="{summary}"><Counters total="{total}" passed="{passed}" executed="{executed}" /></ResultSummary>
</TestRun>''')
        return path

    def test_accepts_completed_test_results(self):
        self.assertEqual(1, gate.read_trx(self.trx())["passed"])

    def test_rejects_skip_even_when_test_process_exits_successfully(self):
        with self.assertRaises(gate.GateError):
            gate.read_trx(self.trx(passed=0, executed=0, outcome="NotExecuted"))

    def test_rejects_zero_discovered_tests(self):
        with self.assertRaises(gate.GateError):
            gate.read_trx(self.trx(total=0, passed=0, executed=0))

    def test_rejects_aborted_run_with_successful_counters(self):
        with self.assertRaises(gate.GateError):
            gate.read_trx(self.trx(summary="Aborted"))

    def test_rejects_inconsistent_counters(self):
        with self.assertRaises(gate.GateError):
            gate.read_trx(self.trx(outcome="Failed"))

    def test_rejects_missing_test_results(self):
        with self.assertRaises(gate.GateError):
            gate.read_trx(self.trx(total=2, passed=2, executed=2))

    def test_rejects_frontend_todo_or_skips(self):
        for property_name in ("numTodoTests", "numPendingTests"):
            with self.subTest(property_name=property_name):
                path = self.root / "frontend.json"
                path.write_text(json.dumps({"success": True, "numTotalTests": 1, "numPassedTests": 1, property_name: 1}))
                with self.assertRaises(gate.GateError):
                    gate.read_vitest(path)

    def test_profiles_partition_all_projects(self):
        projects = ["tests/A.Tests.csproj", "tests/A.Tests.Integration.csproj",
                    "tests/A.Tests.Kubernetes.csproj", "tests/A.Tests.E2E.csproj"]
        with patch.object(gate, "test_projects", return_value=projects):
            self.assertEqual([projects[0], projects[1], projects[3]], gate.selected_projects("pr"))
            self.assertEqual(projects, gate.selected_projects("full"))

    def test_parallelism_config_validates_and_overrides_defaults(self):
        path = self.root / "limits.json"
        path.write_text('{"fast": 8, "services": 3}')
        with patch.dict(os.environ, {"CI": "true"}):
            self.assertEqual({"fast": 8, "services": 3, "kubernetes": 1, "e2e": 1}, gate.parallelism(path))
        for value in ('{"fast": 0}', '{"services": true}', '{"unknown": 1}', '[]'):
            path.write_text(value)
            with self.assertRaises(gate.GateError):
                gate.parallelism(path)

    def test_build_and_integration_limits_keep_legacy_flat_group_settings(self):
        path = self.root / "limits.json"
        path.write_text('{"services": 3, "buildMaxCpuCount": 6, "integrationMaxParallelThreads": 8}')
        with patch.dict(os.environ, {"CI": "true"}):
            settings = gate.gate_settings(path)
        self.assertEqual(6, settings["buildMaxCpuCount"])
        self.assertEqual(8, settings["integrationMaxParallelThreads"])
        self.assertEqual(3, gate.parallelism(path)["services"])
        self.assertIn("-maxcpucount:6", gate.build_options(settings["buildMaxCpuCount"]))
        self.assertFalse(any(argument.startswith("-maxcpucount") for argument in gate.build_options("auto")))
        for value in ('{"buildMaxCpuCount": 0}', '{"buildMaxCpuCount": true}',
                      '{"buildMaxCpuCount": "all"}', '{"integrationMaxParallelThreads": -1}'):
            path.write_text(value)
            with self.assertRaises(gate.GateError):
                gate.gate_settings(path)

    def test_build_and_integration_defaults_follow_local_or_ci_resources(self):
        with patch.object(gate, "ROOT", self.root), patch.dict(os.environ, {"CI": "true"}):
            self.assertEqual(2, gate.gate_settings()["buildMaxCpuCount"])
            self.assertEqual(2, gate.gate_settings()["integrationMaxParallelThreads"])
        with patch.object(gate, "ROOT", self.root), patch.dict(os.environ, {"CI": ""}):
            self.assertEqual("auto", gate.gate_settings()["buildMaxCpuCount"])
            self.assertEqual(4, gate.gate_settings()["integrationMaxParallelThreads"])

    def test_coverage_uses_evaluated_product_names_and_preserves_migrations_and_child_processes(self):
        items = [dict(Kind="Project", Role=role, IsTestProject=is_test, AssemblyName=name)
                 for name, role, is_test in (("Product.Core", "Production", "false"),
                                            ("Blog", "Production", "false"),
                                            ("Product.Migrations", "Migration", "false"),
                                            ("Product.Testing", "TestSupport", "false"),
                                            ("Product.Tests", "Production", "true"))]
        settings = self.root / "coverage.runsettings"
        evidence = gate.write_coverage_settings(items, settings)
        self.assertEqual(["Blog", "Product.Core", "Product.Migrations"], evidence["assemblies"])
        root = ET.parse(settings).getroot()
        self.assertEqual("False", root.findtext(".//IncludeTestAssembly"))
        self.assertEqual("True", root.findtext(".//CollectFromChildProcesses"))
        patterns = [node.text for node in root.findall(".//ModulePath")]
        for module in ("/bin/Product.Core.dll", r"C:\bin\Product.Migrations.dll", "/bin/Blog.dll"):
            self.assertTrue(any(re.search(pattern, module) for pattern in patterns))
        for module in ("/bin/ProductXCore.dll", "/bin/Product.Testing.dll", "/bin/Product.Tests.dll", "/bin/ThirdParty.dll"):
            self.assertFalse(any(re.search(pattern, module) for pattern in patterns))
        self.assertNotIn("CompilerGeneratedAttribute", settings.read_text())
        self.assertEqual(64, len(evidence["sha256"]))

    def test_coverage_rejects_empty_or_invalid_product_inventory(self):
        for role, name in (("Other", "Product"), ("Production", ""), ("TestSupport", "Helper")):
            with self.subTest(role=role, name=name), self.assertRaises(gate.GateError):
                gate.write_coverage_settings([dict(Kind="Project", Role=role, IsTestProject="false", AssemblyName=name)],
                                             self.root / "coverage.runsettings")

    def test_coverage_rejects_unexpected_vendor_modules(self):
        report = self.root / "test.cobertura.xml"
        report.write_text('<coverage><packages><package name="Vendor" /></packages></coverage>')
        with self.assertRaisesRegex(gate.GateError, "excluded modules"):
            gate.read_coverage_reports(self.root, ["Product"])

    def test_coverage_project_discovery_excludes_worktrees_outputs_and_node_modules(self):
        paths = ["src/Feature/Feature.csproj", "tests/Fixture.fsproj", "src/Feature/obj/Other.csproj",
                 "src/Feature/.tmp/Other.csproj", "src/node_modules/Other.csproj", ".tmp/other/src/Other.csproj"]
        for relative in paths:
            path = self.root / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text("<Project />")
        self.assertEqual([self.root / paths[0], self.root / paths[1]], gate.project_files(self.root))

    def test_coverage_missing_project_metadata_cannot_produce_a_successful_allowlist(self):
        path = self.root / "Product.csproj"
        data = {"TargetResults": {"CollectArchitectureInputs": {"Items": []}}}
        (self.root / "coverage-metadata.log").write_text(json.dumps(data))
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "project_files", return_value=[path]), \
                patch.object(gate, "execute"), self.assertRaisesRegex(gate.GateError, "inventory differs"):
            gate.prepare_coverage(self.root, [])

    def test_pr_report_inventory_requires_only_selected_projects(self):
        (self.root / "tests").mkdir()
        for name in ("Fast", "Heavy.Kubernetes"):
            (self.root / "tests" / (name + ".csproj")).write_text(
                '<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>')
        (self.root / "Pole.slnx").write_text(
            '<Solution><Project Path="tests/Fast.csproj" /><Project Path="tests/Heavy.Kubernetes.csproj" /></Solution>')
        report = self.trx()
        report.write_text(report.read_text().replace("<Results>",
            '<TestDefinitions><UnitTest><TestMethod codeBase="/bin/Fast.dll" /></UnitTest></TestDefinitions><Results>'))
        gate.check_backend_reports(self.root, self.root, "pr")
        with self.assertRaises(gate.GateError):
            gate.check_backend_reports(self.root, self.root, "full")

    def test_ui_tests_require_discovered_cases_without_failures_or_skips(self):
        path = self.root / "ui.junit.xml"
        path.write_text('<testsuites><testsuite tests="2" failures="0" errors="0" skipped="0"/>'
                        '<testsuite tests="1" failures="0" errors="0" skipped="0"/></testsuites>')
        self.assertEqual({"total": 3, "passed": 3}, gate.read_ui_junit(path))
        for suite, message in (('tests="0" failures="0" errors="0" skipped="0"', "not discovered"),
                               ('tests="2" failures="1" errors="0" skipped="0"', "failed"),
                               ('tests="2" failures="0" errors="1" skipped="0"', "errored"),
                               ('tests="2" failures="0" errors="0" skipped="1"', "skipped")):
            with self.subTest(suite=suite):
                path.write_text(f"<testsuites><testsuite {suite}/></testsuites>")
                with self.assertRaisesRegex(gate.GateError, message):
                    gate.read_ui_junit(path)

    def test_accepts_frontend_success(self):
        path = self.root / "frontend.json"
        path.write_text(json.dumps({"success": True, "numTotalTests": 3, "numPassedTests": 3}))
        self.assertEqual(3, gate.read_vitest(path)["passed"])

    def test_missing_project_in_solution_blocks_full_run(self):
        (self.root / "src").mkdir()
        (self.root / "tests").mkdir()
        (self.root / "tests" / "Example.csproj").write_text('<Project><ItemGroup><PackageReference Include="Microsoft.NET.Test.Sdk" /></ItemGroup></Project>')
        (self.root / "Pole.slnx").write_text("<Solution />")
        with self.assertRaises(gate.GateError):
            gate.test_projects(self.root)

    def test_discovers_every_test_project_but_not_test_helpers(self):
        (self.root / "src").mkdir()
        (self.root / "tests").mkdir()
        (self.root / "tests" / "Example.csproj").write_text('<Project><PropertyGroup><IsTestProject>true</IsTestProject></PropertyGroup></Project>')
        (self.root / "tests" / "Helper.csproj").write_text("<Project />")
        (self.root / "Pole.slnx").write_text('<Solution><Project Path="tests/Example.csproj" /></Solution>')
        self.assertEqual(["tests/Example.csproj"], gate.test_projects(self.root))

    def test_backend_reports_must_cover_every_discovered_assembly(self):
        (self.root / "tests").mkdir()
        (self.root / "tests" / "Example.csproj").write_text('<Project><PropertyGroup><IsTestProject>true</IsTestProject><AssemblyName>Pole.Example.Tests</AssemblyName></PropertyGroup></Project>')
        (self.root / "Pole.slnx").write_text('<Solution><Project Path="tests/Example.csproj" /></Solution>')
        report = self.trx()
        with self.assertRaises(gate.GateError):
            gate.check_backend_reports(self.root, self.root)
        report.write_text(report.read_text().replace("<Results>", '<TestDefinitions><UnitTest><TestMethod codeBase="/bin/Pole.Example.Tests.dll" /></UnitTest></TestDefinitions><Results>'))
        gate.check_backend_reports(self.root, self.root)
        report.write_text(report.read_text().replace('outcome="Passed"', 'outcome="NotExecuted"'))
        with self.assertRaises(gate.GateError):
            gate.check_backend_reports(self.root, self.root)

    def test_fingerprint_tracks_uncommitted_untracked_and_deleted_sources(self):
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        path = self.root / "example.cs"
        path.write_text("first")
        initial = gate.source_fingerprint(self.root)
        subprocess.run(["git", "add", "example.cs"], cwd=self.root, check=True)
        self.assertEqual(initial, gate.source_fingerprint(self.root))
        path.write_text("changed")
        self.assertNotEqual(initial, gate.source_fingerprint(self.root))
        path.unlink()
        self.assertNotEqual(initial, gate.source_fingerprint(self.root))

    def test_staging_deletion_preserves_tested_fingerprint(self):
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        path = self.root / "deleted.cs"
        path.write_text("existing source")
        subprocess.run(["git", "add", "deleted.cs"], cwd=self.root, check=True)
        path.unlink()
        tested = gate.source_fingerprint(self.root)
        subprocess.run(["git", "add", "--all"], cwd=self.root, check=True)
        self.assertEqual(tested, gate.source_fingerprint(self.root))

    def test_staging_rename_preserves_tested_fingerprint(self):
        subprocess.run(["git", "init", "-q", str(self.root)], check=True)
        path = self.root / "before.cs"
        path.write_text("existing source")
        subprocess.run(["git", "add", "before.cs"], cwd=self.root, check=True)
        path.rename(self.root / "after.cs")
        tested = gate.source_fingerprint(self.root)
        subprocess.run(["git", "add", "--all"], cwd=self.root, check=True)
        self.assertEqual(tested, gate.source_fingerprint(self.root))

    def test_the_gate_has_no_command_that_records_a_review(self):
        with patch.object(gate.sys, "argv", ["quality_gate.py", "record-review", "--agent", "a", "--summary-file", "s"]), \
                patch.object(gate.sys, "stderr", new_callable=io.StringIO), self.assertRaises(SystemExit):
            gate.main()

    @staticmethod
    def selection(*files, behavioral=True):
        # Mirrors scope.plan: any behavioral change also selects the generated template and automation.
        kinds = {kind for _, kind in files}
        template = behavioral or "template" in kinds
        return {"behavioral": behavioral, "template": template, "automation": behavioral,
                "template_format": not template and "template-format" in kinds,
                "target": "refs/remotes/origin/master", "base_sha": "base", "diff_base_sha": "base", "fingerprint": "unchanged",
                "files": [{"path": path, "kind": kind} for path, kind in files]}

    def draft_run(self, selection, receipt_path):
        def execute(name, command, directory, steps, environment=None):
            if name == "automation":
                Path(command[-1]).write_text(json.dumps({"total": 1, "failed": 0}))
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "ARTIFACTS", self.root / "quality"), \
                patch.object(gate, "RECEIPT", receipt_path), patch.object(gate.scope, "plan", return_value=selection), \
                patch.object(gate, "git", return_value="head"), patch.object(gate, "source_fingerprint", return_value="unchanged"), \
                patch.object(gate, "test_projects", return_value=self.DRAFT_INVENTORY), \
                patch.object(gate, "run_structural_checks"), patch.object(gate, "run_full") as full, \
                patch.object(gate, "execute", side_effect=execute) as executed, patch.object(gate, "run_backend") as backend, \
                patch.object(gate, "load_template_report", return_value=complete_report()), \
                patch.object(gate, "read_vitest", return_value={"total": 1, "passed": 1}), patch("builtins.print"):
            gate.run_selected("origin/master", "draft")
        full.assert_not_called()
        return executed, backend

    DRAFT_INVENTORY = ["tests/Pole.Tests.Architecture/Pole.Tests.Architecture.csproj",
                       "src/features/Redis/Redis.Tests/Redis.Tests.csproj",
                       "src/features/Redis/Redis.Tests.Integration/Redis.Tests.Integration.csproj",
                       "src/features/Postgres/Postgres.Tests.Integration/Postgres.Tests.Integration.csproj",
                       "tests/Pole.Tests.Integration/Pole.Tests.Integration.csproj",
                       "tests/Pole.Tests.Kubernetes/Pole.Tests.Kubernetes.csproj",
                       "tests/Pole.Tests.E2E/Pole.Tests.E2E.csproj"]

    def test_draft_runs_fast_projects_and_the_touched_features_own_service_tests(self):
        inventory = self.DRAFT_INVENTORY
        with patch.object(gate, "test_projects", return_value=inventory):
            changed = self.selection(("src/features/Redis/Redis.Application/Create.cs", "behavioral"),
                                     ("src/features/Postgres/README.md", "documentation"),
                                     ("tests/Pole.Tests.Integration/Redis/RedisTests.cs", "behavioral"))
            self.assertEqual(inventory[:3], gate.draft_projects(changed))
            self.assertEqual(inventory[:2], gate.draft_projects(self.selection(("docs/testing.md", "documentation"))))
        self.assertTrue(gate.frontend_changed(self.selection(("src/api/frontend/src/api.ts", "behavioral"))))
        self.assertFalse(gate.frontend_changed(self.selection(("src/api/Pole.Server/Program.cs", "behavioral"))))

    def test_draft_backend_runs_explicit_projects_without_coverage(self):
        projects, calls, execute = self.backend_fixture()
        output = self.root / "output"
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
            result = gate.run_backend(output, profile="draft", projects=projects[:1], coverage=False)
        self.assertEqual(projects[:1], list(result))
        self.assertEqual(["backend-0"], [name for name, _, _ in calls])
        self.assertFalse(any(argument.startswith("--collect") for argument in calls[0][1]))
        manifest = json.loads((output / "backend-manifest.json").read_text())
        self.assertEqual((False, "passed"), (manifest["coverage"], manifest["status"]))
        self.assertNotIn("coverage_settings", manifest)
        with patch.object(gate, "ROOT", self.root), self.assertRaisesRegex(gate.GateError, "one unsharded lane"):
            gate.run_backend(self.root / "other", profile="draft", projects=projects, lane="fast")

    def test_draft_run_uses_the_fast_runner_and_records_draft_evidence(self):
        selection = self.selection(("src/features/Redis/Redis.Application/Create.cs", "behavioral"),
                                   ("src/api/frontend/src/api.ts", "behavioral"))
        receipt_path = self.root / "receipt.json"
        execute, backend = self.draft_run(selection, receipt_path)
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "RECEIPT", receipt_path), \
                patch.object(gate, "git", return_value="head"), patch.object(gate, "source_fingerprint", return_value="unchanged"), \
                patch.object(gate, "test_projects", return_value=self.DRAFT_INVENTORY), \
                patch.object(gate.scope, "plan", return_value=selection):
            names = [call.args[0] for call in execute.call_args_list]
            self.assertTrue({"build", "openapi-snapshot", "frontend-tests", "frontend-lint", "frontend-build"} <= set(names))
            self.assertNotIn("frontend-ui-tests", names)
            self.assertNotIn("feature-template", names)
            self.assertEqual((self.DRAFT_INVENTORY[:3], False),
                             (backend.call_args.kwargs["projects"], backend.call_args.kwargs["coverage"]))
            receipt = json.loads(receipt_path.read_text())
            self.assertEqual(("passed", "draft", "draft"), (receipt["status"], receipt["mode"], receipt["profile"]))
            self.assertEqual(self.DRAFT_INVENTORY[:3], receipt["projects"])
            receipt["tests"]["frontend"] = {"total": 1, "passed": 1}
            receipt_path.write_text(json.dumps({**receipt, "base": "origin/master", "target": "head", "diff_base_sha": "head"}))
            self.assertEqual("draft", gate.require_current_receipt()["mode"])
            widened = self.selection(("src/features/Redis/Redis.Application/Create.cs", "behavioral"),
                                     ("src/features/Postgres/Postgres.Application/Create.fs", "behavioral"),
                                     ("src/api/frontend/src/api.ts", "behavioral"))
            with patch.object(gate.scope, "plan", return_value=widened), \
                    self.assertRaisesRegex(gate.GateError, "no longer matches"):
                gate.require_current_receipt()

    def test_draft_generates_the_feature_template_only_for_template_inputs(self):
        receipt_path = self.root / "receipt.json"
        selection = self.selection(("src/features/Redis/Redis.Application/Create.cs", "behavioral"),
                                   ("templates/feature/Domain/Entity.cs", "template"))
        execute, _ = self.draft_run(selection, receipt_path)
        template = [call.args[1] for call in execute.call_args_list if call.args[0] == "feature-template"]
        self.assertEqual(1, len(template))
        self.assertNotIn("--format-only", template[0])
        receipt = json.loads(receipt_path.read_text())
        self.assertTrue(receipt["validated"]["template"])
        with patch.object(gate, "test_projects", return_value=self.DRAFT_INVENTORY):
            self.assertTrue(gate.draft_matches(receipt, selection))
            self.assertFalse(gate.draft_matches({**receipt, "validated": {"behavioral": True}}, selection))

    def test_draft_reuse_reruns_when_touched_projects_or_frontend_drift(self):
        selection = self.selection(("src/features/Redis/Redis.Application/Create.cs", "behavioral"),
                                   ("src/api/frontend/README.md", "documentation"),
                                   ("src/api/frontend/package.json", "formatting"))
        previous = {"status": "passed", "committed": True, "tested_head": "head",
                    "target": "refs/remotes/origin/master", "diff_base_sha": "base",
                    "fingerprint": "tested", "validated": {"behavioral": True}, "profile": "draft",
                    "mode": "draft", "projects": self.DRAFT_INVENTORY[:3], "tests": {}}
        drifted = self.selection(("src/features/Redis/Redis.Application/Create.cs", "behavioral"),
                                 ("src/api/frontend/src/api.ts", "behavioral"))
        with patch.object(gate, "test_projects", return_value=self.DRAFT_INVENTORY), \
                patch.object(gate.scope, "committed_tree", return_value={}), \
                patch.object(gate.scope, "fingerprint", return_value="tested"), \
                patch.object(gate.scope, "working_tree", return_value={}), \
                patch.object(gate.scope, "classify_trees", return_value={"files": []}):
            selection["fingerprint"] = drifted["fingerprint"] = "tested"
            self.assertFalse(gate.frontend_changed(selection))
            self.assertIsNotNone(gate.reusable_receipt(previous, selection, "draft"))
            self.assertIsNone(gate.reusable_receipt(previous, drifted, "draft"))
            self.assertIsNone(gate.reusable_receipt({**previous, "projects": self.DRAFT_INVENTORY[:2]}, selection, "draft"))

    def test_reuse_never_upgrades_weaker_profile_evidence(self):
        selection = {"behavioral": True, "template": False, "target": "target", "diff_base_sha": "base"}
        previous = {"status": "passed", "committed": True, "target": "target", "diff_base_sha": "base", "tested_head": "head",
                    "fingerprint": "tested", "validated": {"behavioral": True}, "profile": "draft"}
        with patch.object(gate.scope, "committed_tree", return_value={}), \
                patch.object(gate.scope, "fingerprint", return_value="tested"), \
                patch.object(gate.scope, "working_tree", return_value={}), \
                patch.object(gate.scope, "classify_trees", return_value={"files": []}):
            self.assertIsNotNone(gate.reusable_receipt(previous, selection, "draft"))
            self.assertIsNone(gate.reusable_receipt(previous, selection, "pr"))
            self.assertIsNotNone(gate.reusable_receipt({**previous, "profile": "pr"}, selection, "draft"))

    def test_stale_or_failed_receipt_cannot_authorize_publication(self):
        path = self.root / "receipt.json"
        tested = {"status": "passed", "base": "origin/master", "target": "same", "diff_base_sha": "same"}
        for data, message in (({"status": "failed", "failure": "E2E unavailable"}, "E2E unavailable"),
                              ({**tested, "fingerprint": "old"}, "Sources changed")):
            path.write_text(json.dumps(data))
            with patch.object(gate, "RECEIPT", path), patch.object(gate, "source_fingerprint", return_value="new"), \
                    patch.object(gate, "git", return_value="same"):
                with self.assertRaisesRegex(gate.GateError, message):
                    gate.require_current_receipt()

    def test_failed_command_records_failure_without_success_claim(self):
        steps = []
        with patch.object(gate, "ROOT", self.root), self.assertRaises(gate.GateError):
            gate.execute("intentional-failure", ["python3", "-c", "raise SystemExit(3)"], self.root, steps)
        self.assertEqual(3, steps[0]["exit_code"])

    def backend_fixture(self, missing_coverage=False, fail_second=False, names=("A", "B")):
        projects = [f"tests/{name}.csproj" for name in names]
        (self.root / "tests").mkdir()
        (self.root / "src").mkdir()
        (self.root / "src" / "Product.csproj").write_text("<Project />")
        for name in names:
            (self.root / "tests" / f"{name}.csproj").write_text(f"<Project><PropertyGroup><AssemblyName>{name}</AssemblyName></PropertyGroup></Project>")
        report = self.trx().read_text()
        calls = []

        def execute(name, command, directory, steps, environment=None):
            if name == "coverage-metadata":
                items = [dict(Identity=str(path), Kind="Project", ProjectPath=str(path), Role="Production",
                              IsTestProject="true" if path.parent.name == "tests" else "false", AssemblyName=path.stem)
                         for path in gate.project_files(self.root)]
                data = {"TargetResults": {"CollectArchitectureInputs": {"Items": items}}}
                (directory / "coverage-metadata.log").write_text(json.dumps(data))
                return
            calls.append((name, command, environment))
            if fail_second and name == "backend-1":
                raise gate.GateError("controlled command failure")
            output = Path(command[command.index("--results-directory") + 1])
            output.mkdir()
            assembly = Path(command[2]).stem
            (output / "results.trx").write_text(report.replace("<Results>", f'<TestDefinitions><UnitTest><TestMethod codeBase="/bin/{assembly}.dll" /></UnitTest></TestDefinitions><Results>'))
            if not missing_coverage:
                (output / "test.cobertura.xml").write_text('<coverage><packages><package name="Product" /></packages></coverage>')

        return projects, calls, execute

    def e2e_fixture(self, executed=("Pole.E2E.Journey.Stub_scenario",),
                    excluded=("Pole.E2E.Journey.Lab_scenario(case: 1)", "Pole.E2E.Journey.Lab_scenario(case: 2)"),
                    listed=("Pole.E2E.Journey.Stub_scenario", "Pole.E2E.Journey.Lab_scenario(case: 1)",
                            "Pole.E2E.Journey.Lab_scenario(case: 2)")):
        projects, calls, execute = self.backend_fixture(names=("Pole.Tests.E2E",))
        listings = {"backend-0-list": list(listed), "backend-0-list-excluded": list(excluded)}

        def lanes(name, command, directory, steps, environment=None):
            if name in listings:
                calls.append((name, command, environment))
                lines = ["Test run for Pole.Tests.E2E.dll", "The following Tests are available:", *("    " + test for test in listings[name])]
                (directory / f"{name}.log").write_text("\n".join(lines) + "\n")
                return
            execute(name, command, directory, steps, environment)
            if name == "backend-0":
                report = Path(command[command.index("--results-directory") + 1]) / "results.trx"
                methods = "".join(f'<UnitTest><TestMethod codeBase="/bin/Pole.Tests.E2E.dll" className="{test.rsplit(".", 1)[0]}" name="{test.rsplit(".", 1)[1]}" /></UnitTest>'
                                  for test in executed)
                report.write_text(re.sub("<TestDefinitions>.*</TestDefinitions>", f"<TestDefinitions>{methods}</TestDefinitions>", report.read_text()))

        return projects, calls, lanes

    def test_pr_runs_e2e_on_stub_clusters_without_exactly_the_data_plane_scenarios(self):
        projects, calls, execute = self.e2e_fixture()
        output = self.root / "output"
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
            gate.run_backend(output, profile="pr")
        self.assertEqual(["backend-0-list", "backend-0-list-excluded", "backend-0"], [name for name, _, _ in calls])
        self.assertTrue(all(environment["POLE_E2E_KUBERNETES"] == "stub" for _, _, environment in calls))
        self.assertEqual(["--filter", "Requires=DataPlane"], calls[1][1][-2:])
        run = calls[2][1]
        self.assertEqual("Requires!=DataPlane", run[run.index("--filter") + 1])
        manifest = json.loads((output / "backend-manifest.json").read_text())
        self.assertEqual({"mode": "stub", "filter": "Requires!=DataPlane", "listed": 2,
                          "excluded": ["Pole.E2E.Journey.Lab_scenario"]}, manifest["e2e"])
        with patch.object(gate, "test_projects", return_value=projects):
            gate.check_backend_reports(output, self.root, "pr")
            with self.assertRaisesRegex(gate.GateError, "lab cluster mode"):
                gate.check_backend_reports(output, self.root, "full")

    def test_stub_e2e_run_must_execute_every_scenario_it_does_not_exclude(self):
        for executed in ((), ("Pole.E2E.Journey.Stub_scenario", "Pole.E2E.Journey.Lab_scenario")):
            with self.subTest(executed=executed):
                self.directory = tempfile.TemporaryDirectory()
                self.addCleanup(self.directory.cleanup)
                self.root = Path(self.directory.name)
                projects, _, execute = self.e2e_fixture(executed or ("Pole.E2E.Journey.Other",))
                with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                        patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"), \
                        self.assertRaisesRegex(gate.GateError, "exactly the unexcluded scenarios"):
                    gate.run_backend(self.root / "output", profile="pr")

    def test_stub_e2e_lane_fails_when_its_exclusion_filter_matches_nothing(self):
        projects, calls, execute = self.e2e_fixture(executed=("Pole.E2E.Journey.Stub_scenario", "Pole.E2E.Journey.Lab_scenario"),
                                                    excluded=())
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"), \
                self.assertRaisesRegex(gate.GateError, "matched no E2E scenarios"):
            gate.run_backend(self.root / "output", profile="pr")
        self.assertNotIn("backend-0", [name for name, _, _ in calls])

    def test_full_runs_every_e2e_scenario_on_the_lab(self):
        projects, calls, execute = self.e2e_fixture()
        output = self.root / "output"
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
            gate.run_backend(output, profile="full")
        self.assertEqual(["backend-0"], [name for name, _, _ in calls])
        self.assertEqual("lab", calls[0][2]["POLE_E2E_KUBERNETES"])
        self.assertNotIn("--filter", calls[0][1])
        self.assertEqual({"mode": "lab"}, json.loads((output / "backend-manifest.json").read_text())["e2e"])
        with patch.object(gate, "test_projects", return_value=projects), \
                self.assertRaisesRegex(gate.GateError, "stub cluster mode"):
            gate.check_backend_reports(output, self.root, "pr")

    SHARDED = ("Pole.E2E.Heavy.A", "Pole.E2E.Heavy.Lab(case: 1)", "Pole.E2E.Light.B", "Pole.E2E.Other.C")

    def sharded_run(self, shard, executed, output="output"):
        projects, calls, execute = self.e2e_fixture(executed=executed, excluded=("Pole.E2E.Heavy.Lab(case: 1)",),
                                                    listed=self.SHARDED)
        weights = {"Pole.E2E.Heavy": 100}
        # Other lanes' projects stay in the inventory: a shard must check only its own reports.
        projects = ["tests/A.csproj", "tests/Pole.Tests.Integration.csproj", *projects]
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"), \
                patch.object(gate, "load_shard_weights", return_value=lambda name: weights.get(name, 1)):
            gate.run_backend(self.root / output, profile="pr", lane="e2e", shard=shard)
        return projects, calls

    def test_lanes_partition_each_profile(self):
        projects = ["tests/A.Tests.csproj", "tests/A.Tests.Integration.csproj", "tests/Pole.Tests.Integration.csproj",
                    "tests/A.Tests.Kubernetes.csproj", "tests/Pole.Tests.Kubernetes.csproj", "tests/Pole.Tests.E2E.csproj"]
        with patch.object(gate, "test_projects", return_value=projects):
            lanes = {lane: gate.selected_projects("pr", lane=lane) for lane in ("fast", "integration", "e2e")}
            self.assertEqual({"fast": projects[:2], "integration": [projects[2]], "e2e": [projects[5]]}, lanes)
            for lane in ("kubernetes", "kubernetes-features"):
                self.assertEqual([], gate.selected_projects("pr", lane=lane))
            full = {lane: gate.selected_projects("full", lane=lane) for lane in gate.LANES if lane != "all"}
            self.assertEqual({**lanes, "kubernetes": [projects[4]], "kubernetes-features": [projects[3]]}, full)
            with self.assertRaises(gate.GateError):
                gate.selected_projects("pr", lane="unknown")

    def test_ci_matrix_runs_the_lanes_of_each_profile_in_parallel(self):
        pr = gate.ci_matrix("pr", shards=3)
        self.assertEqual(["fast", "integration", "e2e-1", "e2e-2", "e2e-3"], [job["name"] for job in pr])
        self.assertEqual(["1/3", "2/3", "3/3"], [job["shard"] for job in pr if job["lane"] == "e2e"])
        self.assertIn("--integration-max-parallel-threads 4", pr[1]["args"])
        self.assertFalse(any(job["lab"] for job in pr))
        full = gate.ci_matrix("full")
        self.assertEqual([("fast", "1/1", False), ("integration", "1/1", False), ("kubernetes", "1/1", True),
                          ("kubernetes-features", "1/1", True), ("e2e", "1/2", True), ("e2e", "2/2", True)],
                         [(job["lane"], job["shard"], job["lab"]) for job in full])
        self.assertEqual(["fast", "integration", "kubernetes", "kubernetes-features", "e2e-1", "e2e-2"], [job["name"] for job in full])
        self.assertEqual({"full"}, {job["profile"] for job in full})
        self.assertIn("--integration-max-parallel-threads 4", full[1]["args"])

    def test_shards_assign_whole_classes_deterministically_and_balance_heavy_ones(self):
        weights = {"Heavy1": 300, "Heavy2": 290, "Mid": 90}.get
        classes = {"Heavy1", "Heavy2", "Mid", "Small1", "Small2"}
        shards = gate.assign_shards(classes, 3, lambda name: weights(name, 5))
        self.assertEqual(shards, gate.assign_shards(set(sorted(classes, reverse=True)), 3, lambda name: weights(name, 5)))
        self.assertEqual(sorted(classes), sorted(name for shard in shards for name in shard))
        self.assertEqual([["Heavy1"], ["Heavy2"], ["Mid", "Small1", "Small2"]], shards)

    def test_repository_shard_weights_are_valid(self):
        for mode in ("stub", "lab"):
            weight = gate.load_shard_weights(mode)
            self.assertGreater(weight("Pole.Tests.E2E.RealtimeBrowserE2ETests"), weight("Unknown.Class"))
        heavy = "Pole.Tests.E2E.DatabaseBrowserE2ETests"
        self.assertGreater(gate.load_shard_weights("lab")(heavy), gate.load_shard_weights("stub")(heavy))

    def test_class_filter_matches_whole_class_names_only(self):
        self.assertEqual("FullyQualifiedName~A.B.|FullyQualifiedName~A.C+D.", gate.class_filter(["A.C+D", "A.B"]))
        for invalid in ("A|B", "A&B", "A(B)", "A=B", ""):
            with self.subTest(invalid=invalid), self.assertRaises(gate.GateError):
                gate.class_filter([invalid])

    def test_shard_specification_is_validated(self):
        self.assertEqual((2, 3), gate.parse_shard("2/3"))
        for value in ("0/3", "4/3", "1", "a/b", "1/0"):
            with self.subTest(value=value), self.assertRaises(gate.GateError):
                gate.parse_shard(value)
        with patch.object(gate, "ROOT", self.root), self.assertRaisesRegex(gate.GateError, "Only the e2e lane"):
            gate.run_backend(self.root / "output", profile="pr", lane="fast", shard="1/2")

    def test_e2e_shard_runs_only_its_classes_with_the_stub_filter(self):
        _, calls = self.sharded_run("2/2", ("Pole.E2E.Light.B", "Pole.E2E.Other.C"))
        run = calls[-1][1]
        self.assertEqual("(Requires!=DataPlane)&(FullyQualifiedName~Pole.E2E.Light.|FullyQualifiedName~Pole.E2E.Other.)",
                         run[run.index("--filter") + 1])
        manifest = json.loads((self.root / "output" / "backend-manifest.json").read_text())
        self.assertEqual(("e2e", "2/2"), (manifest["lane"], manifest["shard"]))
        evidence = manifest["e2e"]
        self.assertEqual(["Pole.E2E.Light", "Pole.E2E.Other"], evidence["classes"])
        self.assertEqual(["Pole.E2E.Light.B", "Pole.E2E.Other.C"], evidence["planned"])
        self.assertEqual((4, ["Pole.E2E.Heavy.Lab"], "Requires!=DataPlane"),
                         (evidence["listed"], evidence["excluded"], evidence["filter"]))

    def test_full_e2e_shard_runs_every_scenario_of_its_classes_on_the_lab(self):
        executed = ("Pole.E2E.Heavy.A", "Pole.E2E.Heavy.Lab")
        projects, calls, execute = self.e2e_fixture(executed=executed, listed=self.SHARDED)
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom") as headroom, \
                patch.object(gate, "load_shard_weights", return_value=lambda name: 100 if name.endswith("Heavy") else 1) as weights:
            gate.run_backend(self.root / "output", profile="full", lane="e2e", shard="1/2")
        weights.assert_called_once_with("lab")
        self.assertTrue(all(call.kwargs["include_lab"] for call in headroom.call_args_list))
        run = calls[-1][1]
        self.assertEqual("FullyQualifiedName~Pole.E2E.Heavy.", run[run.index("--filter") + 1])
        evidence = json.loads((self.root / "output" / "backend-manifest.json").read_text())["e2e"]
        self.assertEqual(("lab", [], list(executed)), (evidence["mode"], evidence["excluded"], evidence["planned"]))
        self.assertNotIn("filter", evidence)

    def test_fast_and_integration_lanes_run_and_check_only_their_own_projects(self):
        projects, calls, execute = self.backend_fixture(names=("A", "Pole.Tests.Integration", "Pole.Tests.E2E"))
        for lane, expected in (("fast", projects[:1]), ("integration", projects[1:2])):
            with self.subTest(lane=lane), patch.object(gate, "ROOT", self.root), \
                    patch.object(gate, "test_projects", return_value=projects), \
                    patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
                calls.clear()
                output = self.root / f"output-{lane}"
                self.assertEqual(expected, list(gate.run_backend(output, profile="pr", lane=lane)))
                self.assertEqual(expected, [command[2] for _, command, _ in calls])
                manifest = json.loads((output / "backend-manifest.json").read_text())
                self.assertEqual(("passed", lane, expected), (manifest["status"], manifest["lane"], manifest["projects"]))

    def test_e2e_shard_must_execute_exactly_its_planned_scenarios(self):
        with self.assertRaisesRegex(gate.GateError, "run shard 2/2 of .* exactly the unexcluded scenarios it planned"):
            self.sharded_run("2/2", ("Pole.E2E.Light.B",))

    def lane_receipts(self):
        receipts = self.root / "lanes"
        projects = ["tests/A.Tests.csproj", "tests/Pole.Tests.Integration.csproj", "tests/Pole.Tests.E2E.csproj"]
        counts = {"total": 1, "passed": 1}
        plans = {"1/2": (["Pole.E2E.Heavy"], ["Pole.E2E.Heavy.A"]),
                 "2/2": (["Pole.E2E.Light", "Pole.E2E.Other"], ["Pole.E2E.Light.B", "Pole.E2E.Other.C"])}
        data = {}
        for lane, shard, project in (("fast", "1/1", projects[0]), ("integration", "1/1", projects[1]),
                                     ("e2e", "1/2", projects[2]), ("e2e", "2/2", projects[2])):
            receipt = {"version": 1, "head": "sha", "profile": "pr", "lane": lane, "shard": shard, "status": "passed",
                       "projects": [project], "tests": {project: counts}}
            if lane == "e2e":
                classes, planned = plans[shard]
                receipt["e2e"] = {"mode": "stub", "filter": "Requires!=DataPlane", "listed": 4, "suite": "suite",
                                  "excluded": ["Pole.E2E.Heavy.Lab"], "shard": shard, "classes": classes, "planned": planned}
            data[f"{lane}-{shard.replace('/', '-')}"] = receipt
        return receipts, projects, data

    def write_lanes(self, receipts, data):
        shutil.rmtree(receipts, ignore_errors=True)
        for name, receipt in data.items():
            (receipts / name).mkdir(parents=True)
            (receipts / name / gate.LANE_RECEIPT).write_text(json.dumps(receipt))

    def test_lane_receipts_must_cover_every_ci_job_and_project_exactly_once(self):
        receipts, projects, data = self.lane_receipts()
        with patch.object(gate, "test_projects", return_value=projects):
            self.write_lanes(receipts, data)
            gate.check_backend_lanes(receipts, self.root, "pr", shards=2)
            broken = {
                "missing shard": ({k: v for k, v in data.items() if k != "e2e-2-2"}, "differ from the pr CI jobs"),
                "other commit": ({**data, "fast-1-1": {**data["fast-1-1"], "head": "other"}}, "different commits"),
                "failed lane": ({**data, "integration-1-1": {**data["integration-1-1"], "status": "failed"}}, "did not pass"),
                "lane inventory": ({**data, "fast-1-1": {**data["fast-1-1"], "projects": []}}, "different project inventory"),
                "skipped tests": ({**data, "integration-1-1": {**data["integration-1-1"],
                                   "tests": {projects[1]: {"total": 2, "passed": 1}}}}, "no successful counters"),
                "overlapping shards": ({**data, "e2e-2-2": {**data["e2e-2-2"], "e2e": {
                    **data["e2e-2-2"]["e2e"], "classes": ["Pole.E2E.Heavy", "Pole.E2E.Other"]}}}, "overlap"),
                "uncovered scenario": ({**data, "e2e-2-2": {**data["e2e-2-2"], "e2e": {
                    **data["e2e-2-2"]["e2e"], "planned": ["Pole.E2E.Light.B"]}}}, "cover every unexcluded"),
                "different listing": ({**data, "e2e-2-2": {**data["e2e-2-2"], "e2e": {
                    **data["e2e-2-2"]["e2e"], "suite": "other"}}}, "different scenario listings"),
                "lab mode": ({**data, "e2e-1-2": {**data["e2e-1-2"], "e2e": {
                    **data["e2e-1-2"]["e2e"], "mode": "lab"}}}, "stub cluster mode"),
            }
            for case, (lanes, message) in broken.items():
                with self.subTest(case=case):
                    self.write_lanes(receipts, lanes)
                    with self.assertRaisesRegex(gate.GateError, message):
                        gate.check_backend_lanes(receipts, self.root, "pr", shards=2)

    def full_lane_receipts(self):
        receipts, projects, data = self.lane_receipts()
        counts = {"total": 1, "passed": 1}
        for lane, project in (("kubernetes", "tests/Pole.Tests.Kubernetes.csproj"),
                              ("kubernetes-features", "tests/A.Tests.Kubernetes.csproj")):
            projects.append(project)
            data[f"{lane}-1-1"] = {**data["fast-1-1"], "lane": lane, "projects": [project], "tests": {project: counts}}
        for receipt in data.values():
            receipt["profile"] = "full"
            if "e2e" in receipt:
                receipt["e2e"].update(mode="lab", excluded=[])
                del receipt["e2e"]["filter"]
        data["e2e-1-2"]["e2e"]["planned"].append("Pole.E2E.Heavy.Lab")
        return receipts, projects, data

    def test_full_lane_receipts_must_cover_every_ci_job_and_project_exactly_once(self):
        receipts, projects, data = self.full_lane_receipts()

        def without(name):
            return {key: value for key, value in data.items() if key != name}

        def shard(name, **changes):
            return {**data, name: {**data[name], "e2e": {**data[name]["e2e"], **changes}}}

        everything = {**data["fast-1-1"], "lane": "all", "projects": projects, "tests": {p: {"total": 1, "passed": 1} for p in projects}}
        repeated = {**data["kubernetes-1-1"], "projects": [projects[3]] * 2}
        extra = {**data["kubernetes-1-1"], "projects": [projects[3], projects[4]]}
        broken = {
            **{f"missing {name}": (without(name), "differ from the full CI jobs") for name in data},
            "repeated job": ({**data, "again": data["kubernetes-1-1"]}, "differ from the full CI jobs"),
            "single job of the old form": ({"all": everything}, "differ from the full CI jobs"),
            "old job beside the new ones": ({**data, "all": everything}, "differ from the full CI jobs"),
            "other commit": ({**data, "kubernetes-1-1": {**data["kubernetes-1-1"], "head": "other"}}, "different commits"),
            "pull request receipt": ({**data, "fast-1-1": {**data["fast-1-1"], "profile": "pr"}}, "did not pass the full"),
            "project repeated in its job": ({**data, "kubernetes-1-1": repeated}, "exactly once"),
            "project of another job": ({**data, "kubernetes-1-1": extra}, "different project inventory"),
            "missing scenario": (shard("e2e-1-2", planned=["Pole.E2E.Heavy.A"]), "cover every unexcluded"),
            "scenario that ran twice": (shard("e2e-2-2", classes=["Pole.E2E.Heavy", "Pole.E2E.Light", "Pole.E2E.Other"],
                                              planned=["Pole.E2E.Heavy.A", "Pole.E2E.Light.B", "Pole.E2E.Other.C"]), "overlap"),
            "stub clusters": (shard("e2e-2-2", mode="stub"), "lab cluster mode"),
            "excluded scenarios": (shard("e2e-2-2", filter="Requires!=DataPlane"), "lab cluster mode"),
        }
        with patch.object(gate, "test_projects", return_value=projects):
            self.write_lanes(receipts, data)
            gate.check_backend_lanes(receipts, self.root, "full")
            for case, (lanes, message) in broken.items():
                with self.subTest(case=case):
                    self.write_lanes(receipts, lanes)
                    with self.assertRaisesRegex(gate.GateError, message):
                        gate.check_backend_lanes(receipts, self.root, "full")

    def test_lane_receipt_records_only_a_passed_run_of_its_lane(self):
        _, calls = self.sharded_run("1/2", ("Pole.E2E.Heavy.A",))
        output = self.root / "output"
        destination = self.root / "receipt" / gate.LANE_RECEIPT
        with patch.dict(os.environ, {"GITHUB_SHA": "sha"}):
            gate.write_lane_receipt(output, destination, "pr", "e2e")
            receipt = json.loads(destination.read_text())
            self.assertEqual(("sha", "e2e", "1/2", "passed"), (receipt["head"], receipt["lane"], receipt["shard"], receipt["status"]))
            self.assertEqual(["Pole.E2E.Heavy.A"], receipt["e2e"]["planned"])
            self.assertNotIn("steps", receipt)
            with self.assertRaisesRegex(gate.GateError, "passed run of this profile and lane"):
                gate.write_lane_receipt(output, destination, "pr", "fast")

    def test_backend_lane_runs_every_project_sequentially_with_the_same_collector(self):
        projects, calls, execute = self.backend_fixture()
        output = self.root / "output"
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
            result = gate.run_backend(output)
        self.assertEqual(projects, list(result))
        self.assertEqual(projects, [command[2] for _, command, _ in calls])
        for _, command, environment in calls:
            self.assertIn("--collect:Code Coverage;Format=Cobertura", command)
            for argument in ("--no-build", "--no-restore", "--nologo", "-maxcpucount:1", "-nodeReuse:false"):
                self.assertIn(argument, command)
            self.assertNotIn("--filter", command)
            self.assertIn("POLE_TEST_EVIDENCE_DIRECTORY", environment)
        manifest = json.loads((output / "backend-manifest.json").read_text())
        self.assertEqual("passed", manifest["status"])
        self.assertTrue(manifest["coverage"])
        self.assertEqual(["Product"], manifest["coverage_settings"]["assemblies"])
        self.assertEqual(["Product"], manifest["coverage_modules"][projects[0]])

    def test_backend_parallelism_overlaps_independent_projects(self):
        projects, calls, execute = self.backend_fixture()
        rendezvous = threading.Barrier(2)

        def simultaneous(*args, **kwargs):
            if args[0].startswith("backend-"):
                rendezvous.wait(timeout=5)
            execute(*args, **kwargs)

        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=simultaneous), patch.object(gate, "capture_headroom"):
            result = gate.run_backend(self.root / "output", limits=dict.fromkeys(gate.GROUPS, 2))
        self.assertEqual(set(projects), set(result))
        self.assertEqual(2, len(calls))

    def test_integration_parallelism_uses_standard_runner_settings_only_for_central_suite(self):
        projects, calls, execute = self.backend_fixture(names=("Pole.Tests.Integration", "Feature.Tests.Integration"))
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
            gate.run_backend(self.root / "output", integration_max_parallel_threads=3)
        central = next(command for _, command, _ in calls if command[2] == projects[0])
        feature = next(command for _, command, _ in calls if command[2] == projects[1])
        self.assertEqual(["--", "xUnit.MaxParallelThreads=3"], central[-2:])
        self.assertNotIn("--", feature)
        self.assertIn("-maxcpucount:1", central)

    def create_lab_test_scripts(self):
        directory = self.root / "infrastructure/kubernetes-lab/tests"
        directory.mkdir(parents=True)
        for name in ("recovery.sh", "backup-recovery.sh", "seaweedfs.sh"):
            (directory / name).touch()

    def test_pr_gate_does_not_require_cluster_commands(self):
        self.create_lab_test_scripts()
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "ARTIFACTS", self.root / "quality"), \
                patch.object(gate, "RECEIPT", self.root / "receipt.json"), \
                patch.object(gate, "git", return_value="base"), patch.object(gate, "source_fingerprint", return_value="unchanged"), \
                patch.object(gate, "test_projects", return_value=["tests/A.csproj"]), patch.object(gate, "capture_headroom"), \
                patch.object(gate, "execute") as execute, patch.object(gate, "format_command", return_value=None), \
                patch.object(gate, "read_vitest", return_value={"total": 1, "passed": 1}), patch("builtins.print"), \
                patch.object(gate, "read_ui_junit", return_value={"total": 1, "passed": 1}), \
                patch.object(gate, "run_backend"), \
                patch.object(gate, "load_template_report", return_value=complete_report()):
            gate.run_full("origin/master", "pr")
        names = [call.args[0] for call in execute.call_args_list]
        shell_files = [Path(call.args[1][1]).name for call in execute.call_args_list if call.args[1][0] == "bash"]
        self.assertIn("recovery.sh", shell_files)
        self.assertNotIn("backup-recovery.sh", shell_files)
        self.assertNotIn("seaweedfs.sh", shell_files)
        self.assertNotIn("lab-verify", names)
        self.assertNotIn("resource-audit", names)
        self.assertIn("frontend-tests", names)
        self.assertIn("frontend-ui-tests", names)
        self.assertIn("openapi-snapshot", names)

    def test_failed_backend_command_retains_failure_manifest_and_headroom(self):
        projects, calls, execute = self.backend_fixture(fail_second=True)
        output = self.root / "output"
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom") as snapshots:
            with self.assertRaisesRegex(gate.GateError, "controlled command failure"):
                gate.run_backend(output)
        manifest = json.loads((output / "backend-manifest.json").read_text())
        self.assertEqual("failed", manifest["status"])
        self.assertEqual([projects[0]], list(manifest["tests"]))
        self.assertEqual("failed-backend", snapshots.call_args.args[1])

    def test_missing_coverage_blocks_backend_success(self):
        projects, _, execute = self.backend_fixture(missing_coverage=True)
        with patch.object(gate, "ROOT", self.root), patch.object(gate, "test_projects", return_value=projects), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "capture_headroom"):
            with self.assertRaisesRegex(gate.GateError, "coverage"):
                gate.run_backend(self.root / "output")

    def test_existing_backend_results_cannot_be_reused_as_new_evidence(self):
        output = self.root / "output"
        output.mkdir()
        (output / "backend-manifest.json").write_text('{}')
        with patch.object(gate, "ROOT", self.root), self.assertRaisesRegex(gate.GateError, "fresh directory"):
            gate.run_backend(output)

    def test_full_gate_uses_the_common_backend_lane(self):
        self.create_lab_test_scripts()

        def emit_template_report(name, command, *args):
            if name == "feature-template":
                output = Path(command[-1])
                output.mkdir(parents=True)
                (output / "results.trx").write_text("generated feature evidence")
                report = complete_report()
                report["fingerprint"] = "unchanged"
                (output / "result.json").write_text(json.dumps(report))

        with patch.object(gate, "ROOT", self.root), patch.object(gate, "ARTIFACTS", self.root / "quality"), \
                patch.object(gate, "RECEIPT", self.root / "receipt.json"), \
                patch.object(gate, "git", return_value="base"), patch.object(gate, "source_fingerprint", return_value="unchanged"), \
                patch.object(gate, "test_projects", return_value=["tests/A.csproj"]), patch.object(gate, "capture_headroom"), \
                patch.object(gate, "execute", side_effect=emit_template_report) as execute, \
                patch.object(gate, "format_command", return_value=None), \
                patch.object(gate, "read_vitest", return_value={"total": 1, "passed": 1}), patch("builtins.print"), \
                patch.object(gate, "read_ui_junit", return_value={"total": 1, "passed": 1}), \
                patch.object(gate, "run_backend") as backend:
            gate.run_full("origin/master")
        commands = [call.args[1] for call in execute.call_args_list]
        verify = commands.index(["bash", "infrastructure/kubernetes-lab/lab.sh", "verify"])
        for name in ("backup-recovery.sh", "seaweedfs.sh"):
            live_test = ["bash", str(self.root / "infrastructure/kubernetes-lab/tests" / name)]
            self.assertGreater(commands.index(live_test), verify)
        backend.assert_called_once()
        template_calls = [call for call in execute.call_args_list if call.args[0] == "feature-template"]
        self.assertEqual(1, len(template_calls))
        self.assertEqual("scripts/check_feature_template.py", template_calls[0].args[1][1])
        self.assertTrue((Path(template_calls[0].args[1][-1]) / "results.trx").is_file())
        self.assertEqual([], list(backend.call_args.args[0].rglob("*.trx")),
                         "Generated reports must not trip the backend's fresh-directory or assembly-inventory guards.")
        self.assertEqual("passed", json.loads((self.root / "receipt.json").read_text())["status"])

    def test_failed_generated_feature_blocks_full_gate_success(self):
        def execute(name, *args):
            if name == "feature-template":
                raise gate.GateError("controlled template validation failure")

        with patch.object(gate, "ROOT", self.root), patch.object(gate, "ARTIFACTS", self.root / "quality"), \
                patch.object(gate, "RECEIPT", self.root / "receipt.json"), \
                patch.object(gate, "git", return_value="base"), \
                patch.object(gate, "source_fingerprint", return_value="unchanged"), \
                patch.object(gate, "test_projects", return_value=["tests/A.csproj"]), \
                patch.object(gate, "capture_headroom"), patch.object(gate, "format_command", return_value=None), \
                patch.object(gate, "execute", side_effect=execute), patch.object(gate, "run_backend") as backend:
            with self.assertRaisesRegex(gate.GateError, "controlled template validation failure"):
                gate.run_full("origin/master")
        backend.assert_not_called()
        self.assertEqual("failed", json.loads((self.root / "receipt.json").read_text())["status"])

    def test_headroom_drops_native_messages_specs_and_credentials(self):
        output = self.root / "output"
        output.mkdir()
        state = self.root / "state.json"
        state.write_text(json.dumps({"tools": {"kubectlPath": "kubectl"}, "targets": [
            {"key": "private-canary", "kubeconfigPath": "credentials-canary", "context": "context"}]}))
        nodes = {"items": [{"spec": {"token": "spec-canary"}, "status": {"conditions": [
            {"type": "Ready", "status": "True", "message": "message-canary"},
            {"type": "DiskPressure", "status": "False"}]}}]}
        with patch.object(gate, "ROOT", self.root), patch.dict(gate.os.environ, {"POLE_K8S_LAB_STATE": str(state)}), \
                patch.object(gate.subprocess, "run", return_value=subprocess.CompletedProcess([], 0, json.dumps(nodes).encode())):
            gate.capture_headroom(output, "before-backend")
        data = (output / "headroom-before-backend.json").read_text()
        self.assertNotIn("canary", data)
        self.assertTrue(json.loads(data)["targets"][0]["nodes"][0]["Ready"])
        self.assertFalse(json.loads(data)["targets"][0]["nodes"][0]["DiskPressure"])


class EvidenceHistoryTests(unittest.TestCase):
    """Real Git histories: what may happen to a branch and its target while local evidence stays valid."""
    MOVED = "The merge base with origin/master changed"

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.directory = Path(directory.name)
        self.root, self.other = self.directory / "work", self.directory / "other"
        self.published = []
        real_run = subprocess.run

        def run(command, *args, **options):
            if command[0] == "gh":
                self.published.append(command)
                return subprocess.CompletedProcess(command, 0)
            return real_run(command, *args, **options)

        def execute(name, command, *_):
            if name == "automation":
                Path(command[-1]).write_text(json.dumps({"total": 1, "failed": 0}))

        # The developer's own Git settings, such as commit signing, must not reach these repositories.
        for replacement in (
                patch.dict(os.environ, {"GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1"}),
                patch.object(gate, "ROOT", self.root), patch.object(gate, "ARTIFACTS", self.root / ".artifacts/quality"),
                patch.object(gate, "RECEIPT", self.root / ".artifacts/quality/receipt.json"),
                patch.object(gate, "source_fingerprint", side_effect=lambda: gate.scope.fingerprint(gate.scope.working_tree(self.root))),
                patch.object(gate, "test_projects", return_value=["tests/A.csproj"]),
                patch.object(gate, "run_shell_tests"), patch.object(gate, "run_backend"),
                patch.object(gate, "capture_headroom"),
                patch.object(gate, "read_vitest", return_value={"total": 1, "passed": 1}),
                patch.object(gate, "read_ui_junit", return_value={"total": 1, "passed": 1}),
                patch.object(gate, "load_template_report", return_value=complete_report()),
                patch.object(gate.subprocess, "run", side_effect=run)):
            replacement.start()
            self.addCleanup(replacement.stop)
        execution = patch.object(gate, "execute", side_effect=execute)
        self.execute = execution.start()
        self.addCleanup(execution.stop)

        subprocess.run(["git", "init", "-q", "--bare", "-b", "master", str(self.directory / "origin")], check=True)
        for clone in (self.other, self.root):
            subprocess.run(["git", "clone", "-q", str(self.directory / "origin"), str(clone)], check=True,
                           stderr=subprocess.DEVNULL)
            for name, value in (("user.name", "Evidence test"), ("user.email", "evidence@example.invalid")):
                self.git("config", name, value, cwd=clone)
            if clone == self.other:
                self.commit("base", {".gitignore": ".artifacts/\n", "README.md": "base\n", "app.fs": "let app = 1\n",
                                     "lib.fs": "let lib = 1\n", "notes.txt": "trailing \n"}, cwd=clone)
                self.git("push", "-q", "origin", "master", cwd=clone)
        self.start = self.git("rev-parse", "HEAD")
        self.git("switch", "-q", "-c", "task")
        self.commit("first", {"app.fs": "let app = 2\n"})
        self.commit("second", {"lib.fs": "let lib = 2\n"})
        self.git("push", "-q", "origin", "task")

    def git(self, *args, cwd=None):
        return subprocess.check_output(["git", *args], cwd=cwd or self.root, text=True, stderr=subprocess.DEVNULL).strip()

    def commit(self, message, files, cwd=None):
        for name, content in files.items():
            ((cwd or self.root) / name).write_text(content)
        self.git("add", ".", cwd=cwd)
        self.git("commit", "-qm", message, cwd=cwd)

    def merge_on_target(self, *changes, branch="master"):
        """Another session merges into the target, and this worktree sees it."""
        for files in changes or ({"other.txt": "1\n"}, {"other.txt": "2\n"}):
            self.commit("other work", files, cwd=self.other)
        self.git("push", "-q", "origin", branch, cwd=self.other)
        self.git("fetch", "-q", "origin")

    def run_gate(self, base="origin/master", profile="draft"):
        with patch("builtins.print"):
            gate.run_selected(base, profile)
        receipt = json.loads(gate.RECEIPT.read_text())
        self.assertEqual("passed", receipt["status"])
        return receipt

    def command(self, *argv):
        with patch.object(gate.sys, "argv", ["quality_gate.py", *argv]), \
                patch.object(gate.sys, "stdout", new_callable=io.StringIO) as output, \
                patch.object(gate.sys, "stderr", new_callable=io.StringIO) as errors:
            code = gate.main()
        return code, output.getvalue() + errors.getvalue()

    def open_pr(self, base="master"):
        """The branch is pushed first, so only the evidence can refuse the pull request."""
        self.git("push", "-q", "--force", "origin", "HEAD")
        return self.publish(*(("--base", base) if base else ()))

    def publish(self, *arguments):
        body = self.directory / "body.md"
        body.write_text("Reviewed change")
        self.published.clear()
        code, output = self.command("open-pr", "--title", "Example", "--body-file", str(body), *arguments)
        self.assertEqual(code == 0, len(self.published) == 1)
        for command in self.published:
            self.assertIn("--draft", command)
            requested = arguments[1] if arguments else "master"
            self.assertEqual(requested, command[command.index("--base") + 1])
        return code, output

    def assert_accepted(self, base="master"):
        code, output = self.command("verify")
        self.assertEqual(0, code, output)
        self.assertEqual(0, self.open_pr(base)[0])
        return output

    def assert_refused(self, message, base="master"):
        for code, output in (self.command("verify"), self.open_pr(base)):
            self.assertEqual(1, code)
            self.assertIn(message, output)
            self.assertNotIn("Traceback", output)
        return output

    def assert_reuse(self, expected, base="origin/master"):
        self.assertEqual(expected, "reused" in self.run_gate(base))

    def test_an_unchanged_history_keeps_the_evidence_and_says_nothing_about_the_target(self):
        self.run_gate()
        self.assertNotIn("moved", self.assert_accepted())
        self.assertEqual(0, self.open_pr(None)[0], "master is the default target")

    def test_a_pull_request_needs_the_tested_files_committed_and_pushed(self):
        self.commit("third", {"app.fs": "let app = 3\n"})
        self.run_gate()
        code, output = self.publish()
        self.assertEqual((1, True), (code, "Push the tested commit" in output), output)
        (self.root / "app.fs").write_text("let app = 4\n")
        self.run_gate()
        code, output = self.publish()
        self.assertEqual((1, True), (code, "Commit the tested changes" in output), output)

    def test_new_commits_on_the_target_keep_the_evidence_and_are_named(self):
        self.run_gate()
        self.merge_on_target()
        output = self.assert_accepted()
        self.assertIn("2 new commits", output)
        self.assertIn(f"still starts at {self.start[:9]}", output)
        self.commit("documentation", {"README.md": "changed\n"})
        self.assert_reuse(True)

    def test_a_rebase_needs_a_new_run_and_the_message_names_both_merge_bases(self):
        self.run_gate()
        self.merge_on_target()
        self.git("rebase", "-q", "origin/master")
        output = self.assert_refused(self.MOVED)
        self.assertIn(f"from {self.start[:9]} to {self.git('rev-parse', 'origin/master')[:9]}", output)
        self.assert_reuse(False)

    def test_a_rebase_that_leaves_the_same_files_needs_a_new_run(self):
        self.run_gate()
        tree = self.git("rev-parse", "HEAD^{tree}")
        self.merge_on_target({"app.fs": "let app = 2\n"})
        self.git("rebase", "-q", "origin/master")
        self.assertEqual(tree, self.git("rev-parse", "HEAD^{tree}"))
        self.assert_refused(self.MOVED)
        self.assert_reuse(False)

    def test_a_merge_of_the_target_needs_a_new_run_also_when_it_leaves_the_same_files(self):
        self.merge_on_target()
        for strategy in ("ort", "ours"):
            with self.subTest(strategy=strategy):
                self.git("switch", "-q", "-C", strategy, "origin/task")
                self.run_gate()
                tree = self.git("rev-parse", "HEAD^{tree}")
                self.git("merge", "-q", "-s", strategy, "-m", "merge", "origin/master")
                self.assertEqual(strategy == "ours", tree == self.git("rev-parse", "HEAD^{tree}"))
                self.assert_refused(self.MOVED)
                self.assert_reuse(False)

    def test_a_changed_file_needs_a_new_run_whether_the_target_moved_or_not(self):
        for target_moves in (False, True):
            with self.subTest(target_moves=target_moves):
                self.run_gate()
                if target_moves:
                    self.merge_on_target()
                self.commit("more", {"app.fs": f"let app = {3 + target_moves}\n"})
                self.assert_refused("Sources changed")
                self.assert_reuse(False)

    def test_evidence_for_one_target_does_not_open_a_pull_request_for_another(self):
        self.git("push", "-q", "origin", f"{self.start}:refs/heads/parent")
        self.git("fetch", "-q", "origin")
        self.run_gate()
        self.assertEqual(self.start, self.git("merge-base", "origin/parent", "HEAD"))
        code, output = self.open_pr("parent")
        self.assertEqual(1, code)
        self.assertIn("run --base origin/parent", output)
        self.assert_accepted()
        self.assert_reuse(False, "origin/parent")

    def test_evidence_for_a_bare_commit_does_not_open_a_pull_request(self):
        self.run_gate(self.start)
        self.assertEqual(0, self.command("verify")[0])
        code, output = self.open_pr()
        self.assertEqual(1, code)
        self.assertIn("run --base origin/master", output)

    def test_a_base_name_that_means_another_branch_now_is_refused(self):
        self.git("push", "-q", "origin", f"{self.start}:refs/heads/parent")
        self.git("branch", "-q", "--set-upstream-to", "origin/master")
        self.run_gate("@{u}")
        self.assert_accepted()
        self.git("fetch", "-q", "origin")
        self.git("branch", "-q", "--set-upstream-to", "origin/parent")
        self.merge_on_target()
        # The files and the merge base with the parent stay the same, but the diff against master does not.
        self.git("merge", "-q", "-s", "ours", "-m", "merge", "origin/master")
        self.assert_refused("@{u} now means refs/remotes/origin/parent")
        self.assert_reuse(False, "@{u}")

    def stack(self):
        self.git("switch", "-q", "-c", "parent", "origin/master", cwd=self.other)
        self.merge_on_target({"parent.txt": "1\n"}, branch="parent")
        self.git("switch", "-q", "-c", "stacked", "--no-track", "origin/parent")
        self.commit("stacked", {"app.fs": "let app = 5\n"})
        self.run_gate("origin/parent")

    def test_a_stacked_branch_follows_the_same_rule_for_its_parent(self):
        self.stack()
        self.merge_on_target({"parent.txt": "2\n"}, branch="parent")
        self.assertIn("(1 new commit)", self.assert_accepted("parent"))
        self.assert_reuse(True, "origin/parent")

    def test_a_rewritten_target_needs_a_new_run(self):
        self.stack()
        self.git("commit", "-q", "--amend", "-m", "rewritten", cwd=self.other)
        self.git("push", "-q", "--force", "origin", "parent", cwd=self.other)
        self.git("fetch", "-q", "origin")
        self.assert_refused("rewritten target", "parent")
        self.assert_reuse(False, "origin/parent")

    def test_a_target_that_no_longer_exists_is_refused_with_its_name(self):
        self.stack()
        self.git("push", "-q", "origin", "--delete", "parent")
        self.git("fetch", "-q", "--prune", "origin")
        self.assert_refused("The target origin/parent does not exist", "parent")
        with patch("builtins.print"), self.assertRaisesRegex(gate.GateError, "origin/parent does not exist"):
            gate.run_selected("origin/parent", "draft")

    def test_a_target_without_a_common_history_is_refused(self):
        self.run_gate()
        self.git("switch", "-q", "--orphan", "unrelated", cwd=self.other)
        self.commit("unrelated", {"other.txt": "1\n"}, cwd=self.other)
        self.git("push", "-q", "--force", "origin", "unrelated:master", cwd=self.other)
        self.git("fetch", "-q", "origin")
        self.assert_refused("0 merge bases")

    def test_several_merge_bases_are_refused(self):
        self.run_gate()
        self.merge_on_target()
        before = self.git("rev-parse", "origin/master")
        self.git("fetch", "-q", "origin", cwd=self.other)
        self.git("merge", "-q", "-m", "take the task", "origin/task", cwd=self.other)
        self.merge_on_target()
        self.git("merge", "-q", "-m", "take the old target", before)
        self.assertEqual(2, len(self.git("merge-base", "--all", "origin/master", "HEAD").splitlines()))
        self.assert_refused("2 merge bases")
        with patch("builtins.print"), self.assertRaisesRegex(gate.GateError, "2 merge bases"):
            gate.run_selected("origin/master", "draft")

    def test_a_receipt_without_target_or_merge_base_is_refused(self):
        receipt = self.run_gate()
        for field in ("target", "diff_base_sha"):
            with self.subTest(field=field):
                gate.RECEIPT.write_text(json.dumps({name: value for name, value in receipt.items() if name != field}))
                self.assert_refused("older version of the gate")
                self.assert_reuse(False)

    def test_the_complete_gate_checks_whitespace_only_in_the_change_of_the_branch(self):
        self.merge_on_target({"notes.txt": "trailing\n"})
        self.run_gate(profile="pr")
        check = next(call.args[1] for call in self.execute.call_args_list if call.args[0] == "diff-check")
        self.assertEqual(0, subprocess.run(check, cwd=self.root, capture_output=True).returncode)
        self.commit("own whitespace", {"lib.fs": "let lib = 3 \n"})
        self.assertNotEqual(0, subprocess.run(check, cwd=self.root, capture_output=True).returncode)


if __name__ == "__main__":
    unittest.main()
