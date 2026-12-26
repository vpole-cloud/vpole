# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import contextlib
import importlib.util
import io
import json
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest
from types import SimpleNamespace
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("cleanupcode", Path(__file__).parents[1] / "cleanupcode.py")
cleanup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(cleanup)


class CleanupCodeTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.root = Path(self.directory.name)
        self.git("init", "-q")
        self.git("config", "user.name", "Cleanup test")
        self.git("config", "user.email", "cleanup@example.invalid")
        (self.root / ".gitignore").write_text(".artifacts/\n")
        (self.root / ".editorconfig").write_text("root = true\n[*]\nindent_size = 4\n")
        (self.root / ".config").mkdir()
        (self.root / ".config/dotnet-tools.json").write_text(json.dumps({"tools": {
            cleanup.TOOL: {"version": "1.2.3", "commands": ["jb"]}}}))
        (self.root / cleanup.SETTINGS).write_text('''<ResourceDictionary
            xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
            <String x:Key="/Default/CodeStyle/CodeCleanup/Profiles/=Safe/@EntryIndexedValue">&lt;Profile name="Pole Safe Cleanup"&gt;&lt;CSReformatCode&gt;True&lt;/CSReformatCode&gt;&lt;/Profile&gt;</String>
            </ResourceDictionary>''')
        self.path = self.root / "file with spaces.cs"
        self.path.write_text("class A{ }\n")
        self.git("add", ".")
        self.git("commit", "-qm", "baseline")

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.root, text=True)

    def runner(self, command, **kwargs):
        self.assertEqual(["dotnet", "tool", "run", "jb", "--", "cleanupcode"], command[:6])
        self.assertNotIn("Pole.slnx", command)
        self.assertIn("--profile=Pole Safe Cleanup", command)
        self.assertIn("--no-build", command)
        self.assertIn("--disable-settings-layers=GlobalAll;GlobalPerProduct;SolutionShared;SolutionPersonal;ProjectShared;ProjectPersonal", command)
        copied = Path(next(arg.split("=", 1)[1] for arg in command if arg.startswith("--settings="))).parent
        self.assertNotEqual(self.root, copied)
        self.clean(command, kwargs["stdout"], lambda text: text.replace("class A{ }", "class A { }"))
        return SimpleNamespace(returncode=0)

    @staticmethod
    def clean(command, log, rewrite, skipped=()):
        """Imitate the released tool: name every file, and format the files that are not skipped."""
        end = next(index for index, arg in enumerate(command) if arg.startswith("--settings="))
        for name in command[6:end]:
            source = Path(name)
            if source.name in skipped:
                log.write(f"<CleanupCode>\\{source.name} - Skipping. Generated file\n".encode())
                continue
            log.write(f"<CleanupCode>\\{source.name}\n".encode())
            source.write_text(rewrite(re.sub(" {2,}", " ", source.read_text())))

    def report(self):
        return json.loads(next((self.root / ".artifacts").rglob("report.json")).read_text())

    def test_check_detects_formatting_without_modifying_source_or_index(self):
        index = self.git("write-tree")
        self.assertEqual(1, cleanup.run(self.root, [self.path.name], execute=self.runner))
        self.assertEqual("class A{ }\n", self.path.read_text())
        self.assertEqual(index, self.git("write-tree"))
        report = json.loads(next((self.root / ".artifacts").rglob("report.json")).read_text())
        self.assertEqual("needs-formatting", report["status"])
        self.assertEqual([self.path.name], report["changed"])

    def test_write_formats_without_staging_and_second_check_is_clean(self):
        index = self.git("write-tree")
        self.assertEqual(0, cleanup.run(self.root, [self.path.name], True, execute=self.runner))
        self.assertEqual("class A { }\n", self.path.read_text())
        self.assertEqual(index, self.git("write-tree"))
        self.assertEqual(0, cleanup.run(self.root, [self.path.name], execute=self.runner))

    def test_tool_failure_never_applies_partial_output(self):
        def fail(command, **kwargs):
            self.runner(command, **kwargs)
            return SimpleNamespace(returncode=17)

        self.assertEqual(17, cleanup.run(self.root, [self.path.name], True, execute=fail))
        self.assertEqual("class A{ }\n", self.path.read_text())

    def test_partially_staged_source_is_refused_before_invoking_tool(self):
        self.path.write_text("class B{ }\n")
        self.git("add", self.path.name)
        self.path.write_text("class C{ }\n")
        index = self.git("write-tree")
        with self.assertRaisesRegex(ValueError, "partially staged"):
            cleanup.run(self.root, [self.path.name], True, execute=lambda *a, **k: self.fail("tool ran"))
        self.assertEqual(index, self.git("write-tree"))

    def test_concurrent_edit_is_preserved_without_overwriting_other_sources(self):
        other = self.root / "other.cs"
        other.write_text("class A{ }\n")

        def edit(command, **kwargs):
            self.runner(command, **kwargs)
            self.path.write_text("class UserEdit { }\n")
            return SimpleNamespace(returncode=0)

        with self.assertRaisesRegex(ValueError, "changed during"):
            cleanup.run(self.root, [self.path.name, other.name], True, execute=edit)
        self.assertEqual("class UserEdit { }\n", self.path.read_text())
        self.assertEqual("class A{ }\n", other.read_text())

    def test_editorconfig_hierarchy_is_copied_and_changes_in_rules_invalidate_run(self):
        nested = self.root / "feature"
        nested.mkdir()
        rules = nested / ".editorconfig"
        rules.write_text("[*.cs]\nindent_size = 2\n")
        source = nested / "new.cs"
        source.write_text("class A{ }\n")

        def edit(command, **kwargs):
            copied = Path(next(arg.split("=", 1)[1] for arg in command if arg.startswith("--settings="))).parent
            self.assertEqual("[*.cs]\nindent_size = 2\n", (copied / "feature/.editorconfig").read_text())
            rules.write_text("[*.cs]\nindent_size = 8\n")
            return self.runner(command, **kwargs)

        with self.assertRaisesRegex(ValueError, "changed during"):
            cleanup.run(self.root, ["feature/new.cs"], True, execute=edit)
        self.assertEqual("class A{ }\n", source.read_text())

    def test_profile_rejects_semantic_tasks_before_tool_can_run(self):
        settings = self.root / cleanup.SETTINGS
        settings.write_text(settings.read_text().replace(
            "&lt;/Profile&gt;", "&lt;RemoveCodeRedundancies&gt;True&lt;/RemoveCodeRedundancies&gt;&lt;/Profile&gt;"))
        with self.assertRaisesRegex(ValueError, "only CSReformatCode"):
            cleanup.run(self.root, [self.path.name], execute=lambda *a, **k: self.fail("tool ran"))

    def test_missing_editorconfig_root_marker_cannot_inherit_machine_rules(self):
        (self.root / ".editorconfig").write_text("[*.cs]\nindent_size = 4\n")
        with self.assertRaisesRegex(ValueError, "root = true"):
            cleanup.run(self.root, [self.path.name], execute=lambda *a, **k: self.fail("tool ran"))

    def test_tool_manifest_change_during_run_cannot_apply_mixed_versions(self):
        def change_version(command, **kwargs):
            self.runner(command, **kwargs)
            manifest = self.root / ".config/dotnet-tools.json"
            manifest.write_text(manifest.read_text().replace("1.2.3", "1.2.4"))
            return SimpleNamespace(returncode=0)

        with self.assertRaisesRegex(ValueError, "changed during"):
            cleanup.run(self.root, [self.path.name], True, execute=change_version)
        self.assertEqual("class A{ }\n", self.path.read_text())

    def test_symlinks_and_non_csharp_files_are_not_formatted(self):
        link = self.root / "linked.cs"
        link.symlink_to(self.path)
        for path in [link.name, ".editorconfig"]:
            with self.subTest(path=path), self.assertRaisesRegex(ValueError, "regular C#"):
                cleanup.run(self.root, [path], execute=self.runner)

    def test_patch_for_missing_final_newline_is_applyable(self):
        self.path.write_text("class A{ }")

        def newline(command, **kwargs):
            self.clean(command, kwargs["stdout"], lambda text: text.replace("class A{ }", "class A { }\n"))
            return SimpleNamespace(returncode=0)

        self.assertEqual(1, cleanup.run(self.root, [self.path.name], execute=newline))
        patch = next((self.root / ".artifacts").rglob("format.patch"))
        subprocess.run(["git", "apply", "--check", str(patch)], cwd=self.root, check=True)

    def test_later_batch_failure_does_not_apply_earlier_formatted_files(self):
        second = self.root / "second.cs"
        second.write_text("class A{ }\n")
        calls = []

        def fail_second(command, **kwargs):
            calls.append(command)
            self.runner(command, **kwargs)
            return SimpleNamespace(returncode=0 if len(calls) == 1 else 19)

        with patch.object(cleanup, "BATCH_CHAR_LIMIT", 1):
            self.assertEqual(19, cleanup.run(self.root, [self.path.name, second.name], True, execute=fail_second))
        self.assertEqual(2, len(calls))
        self.assertEqual("class A{ }\n", self.path.read_text())
        self.assertEqual("class A{ }\n", second.read_text())

    def assert_rejected(self, tool, message, *names):
        """Neither mode may accept the run, and no source may change."""
        names = names or (self.path.name,)
        before = {name: (self.root / name).read_bytes() for name in names}
        for write in (False, True):
            with self.subTest(write=write), self.assertRaisesRegex(ValueError, message):
                cleanup.run(self.root, list(names), write, execute=tool)
            self.assertEqual("incomplete", self.report()["status"])
            shutil.rmtree(self.root / ".artifacts")
        self.assertEqual(before, {name: (self.root / name).read_bytes() for name in names})

    def test_tool_that_does_nothing_is_not_a_passed_check(self):
        self.assert_rejected(lambda command, **kwargs: SimpleNamespace(returncode=0), "did not format")

    def test_expired_tool_is_not_a_passed_check_and_its_message_is_shown(self):
        def expired(command, **kwargs):
            kwargs["stdout"].write(b"The product cannot be started because it is expired.\n")
            return SimpleNamespace(returncode=0)

        errors = io.StringIO()
        with contextlib.redirect_stderr(errors):
            self.assert_rejected(expired, "did not format")
        self.assertIn("because it is expired", errors.getvalue())

    def test_tool_that_only_names_the_files_is_not_a_passed_check(self):
        def idle(command, **kwargs):
            end = next(index for index, arg in enumerate(command) if arg.startswith("--settings="))
            for name in command[6:end]:
                kwargs["stdout"].write(f"<CleanupCode>\\{Path(name).name}\n".encode())
            return SimpleNamespace(returncode=0)

        self.assert_rejected(idle, "did not format")

    def test_skipped_file_is_not_a_passed_check(self):
        (self.root / "Skipped.cs").write_text("// <auto-generated/>\nclass A{ }\n")

        def skip(command, **kwargs):
            self.clean(command, kwargs["stdout"], lambda text: text.replace("class A{ }", "class A { }"),
                       skipped={"Skipped.cs"})
            return SimpleNamespace(returncode=0)

        self.assert_rejected(skip, r"skipped .*Skipped\.cs", self.path.name, "Skipped.cs")

    def test_file_that_shares_its_name_with_a_cleaned_file_cannot_be_missed(self):
        for directory in ("first", "second"):
            (self.root / directory).mkdir()
            (self.root / directory / "Same.cs").write_text("class A { }\n")

        def miss_one(command, **kwargs):
            shortened = [arg for arg in command if not arg.endswith("second/Same.cs")]
            self.clean(shortened, kwargs["stdout"], lambda text: text)
            return SimpleNamespace(returncode=0)

        self.assert_rejected(miss_one, r"did not name .*second/Same\.cs", "first/Same.cs", "second/Same.cs")

    def test_warning_about_a_file_of_the_run_and_any_error_are_not_a_passed_check(self):
        for message in ("Warning: Failed to save document {file}", "Error: cannot continue",
                        "--- EXCEPTION #1/1 [LoggerException]"):
            def fail(command, message=message, **kwargs):
                self.clean(command, kwargs["stdout"], lambda text: text)
                kwargs["stderr"].write((message.format(file=command[6]) + "\n").encode())
                return SimpleNamespace(returncode=0)

            with self.subTest(message=message):
                self.assert_rejected(fail, re.escape(message.split(" {")[0]))

    def test_error_after_output_without_a_line_break_is_not_a_passed_check(self):
        def fail(command, **kwargs):
            self.clean(command, kwargs["stdout"], lambda text: text)
            kwargs["stdout"].write(b"Finished")
            kwargs["stderr"].write(b"Error: cannot continue")
            return SimpleNamespace(returncode=0)

        self.assert_rejected(fail, "Error: cannot continue")

    def test_errors_of_the_tool_survive_a_full_disk_of_the_temporary_copies(self):
        """On that disk the tool saves a truncated file with exit code 0, and only its warning tells it."""
        def outside_the_copies(command, **kwargs):
            errors = Path(kwargs["stderr"].name)
            self.assertTrue(errors.is_relative_to(self.root / ".artifacts/cleanupcode"), errors)
            return self.runner(command, **kwargs)

        self.assertEqual(0, cleanup.run(self.root, [self.path.name], True, execute=outside_the_copies))

    def test_warning_about_the_shared_cache_of_a_parallel_run_is_not_a_failure(self):
        def busy(command, **kwargs):
            # The tool writes warnings to stderr, and their line break can come after the next line of stdout.
            errors = kwargs["stdout"] if kwargs["stderr"] == subprocess.STDOUT else kwargs["stderr"]
            errors.write(b"Warning: Operation not permitted on IsolatedStorageFileStream. The process cannot "
                         b"access the file '/home/user/.local/share/IsolatedStorage/LicenseData'")
            settings = next(arg.split("=", 1)[1] for arg in command if arg.startswith("--settings="))
            kwargs["stdout"].write(f"Custom settings layer is mounted. Used file {settings}\n".encode())
            return self.runner(command, **kwargs)

        self.assertEqual(0, cleanup.run(self.root, [self.path.name], True, execute=busy))
        self.assertEqual("class A { }\n", self.path.read_text())

    def test_tool_that_stops_working_in_a_later_batch_is_not_a_passed_check(self):
        (self.root / "second.cs").write_text("class A{ }\n")
        calls = []

        def first_only(command, **kwargs):
            calls.append(command)
            return self.runner(command, **kwargs) if len(calls) % 2 else SimpleNamespace(returncode=0)

        with patch.object(cleanup, "BATCH_CHAR_LIMIT", 1):
            self.assert_rejected(first_only, "did not format", self.path.name, "second.cs")
        self.assertEqual(4, len(calls))

    def test_file_missed_in_a_later_batch_is_not_covered_by_the_same_name_in_an_earlier_one(self):
        for directory in ("first", "second"):
            (self.root / directory).mkdir()
            (self.root / directory / "Same.cs").write_text("class A { }\n")

        def miss_second(command, **kwargs):
            shortened = [arg for arg in command if not arg.endswith("second/Same.cs")]
            self.clean(shortened, kwargs["stdout"], lambda text: text)
            return SimpleNamespace(returncode=0)

        with patch.object(cleanup, "BATCH_CHAR_LIMIT", 1):
            self.assert_rejected(miss_second, r"did not name .*second/Same\.cs", "first/Same.cs", "second/Same.cs")

    def test_formatter_sample_never_reaches_the_repository_or_the_report(self):
        self.assertEqual(0, cleanup.run(self.root, [self.path.name], True, execute=self.runner))
        self.assertEqual([self.path.name], self.report()["changed"])
        self.assertEqual("", self.git("status", "--porcelain", "--untracked-files=all").replace(
            f' M "{self.path.name}"\n', ""))

    def test_write_repeats_the_tool_until_its_output_is_stable(self):
        def two_steps(command, **kwargs):
            self.clean(command, kwargs["stdout"], lambda text: text.replace(
                "class A\n{ }", "class A\n{\n}").replace("class A{ }", "class A\n{ }"))
            return SimpleNamespace(returncode=0)

        self.assertEqual(0, cleanup.run(self.root, [self.path.name], True, execute=two_steps))
        self.assertEqual("class A\n{\n}\n", self.path.read_text())
        self.assertEqual(0, cleanup.run(self.root, [self.path.name], execute=two_steps))

    def test_write_that_never_becomes_stable_fails_and_writes_nothing(self):
        other = self.root / "other.cs"
        other.write_text("class A{ }\n")

        def grow(command, **kwargs):
            self.clean(command, kwargs["stdout"], lambda text: text.replace("class A{ }", "class A { }"))
            for name in command[6:]:
                if name.endswith("other.cs"):
                    Path(name).write_text(Path(name).read_text() + "// more\n")
            return SimpleNamespace(returncode=0)

        with self.assertRaisesRegex(ValueError, r"not stable .*: other\.cs$"):
            cleanup.run(self.root, [self.path.name, other.name], True, execute=grow)
        self.assertEqual("class A{ }\n", self.path.read_text())
        self.assertEqual("class A{ }\n", other.read_text())

    def test_early_access_build_is_rejected_before_tool_can_run(self):
        manifest = self.root / ".config/dotnet-tools.json"
        for version, accepted in (("2026.3.0-eap08", False), ("2026.3.0-rc01", False), ("2026.3.2", True),
                                  ("2026.3.0.2", True), ("2026.*", False)):
            with self.subTest(version=version):
                manifest.write_text(json.dumps({"tools": {cleanup.TOOL: {"version": version, "commands": ["jb"]}}}))
                if accepted:
                    self.assertEqual(version, cleanup.validate_settings(self.root))
                else:
                    with self.assertRaisesRegex(ValueError, "released version"):
                        cleanup.run(self.root, [self.path.name], execute=lambda *a, **k: self.fail("tool ran"))


if __name__ == "__main__":
    unittest.main()
