# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import copy
import io
import json
import re
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stdout
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import verified_merge  # noqa: E402

COMMIT, BEFORE, HEAD, TREE = "c" * 40, "b" * 40, "a" * 40, "t" * 40
RUN_URL = "https://github.com/example/repo/actions/runs/7"


def test_run(number=1, conclusion="success", status="completed", **changes):
    return {"id": number, "run_number": number, "event": "pull_request", "head_sha": HEAD, "status": status,
            "conclusion": conclusion, "html_url": RUN_URL, **changes}


def report_job(conclusion="success", step="success"):
    return {"name": "Backend report", "conclusion": conclusion,
            "steps": [{"name": "Set up job", "conclusion": "success"},
                      {"name": "Confirm that the run tested master", "conclusion": step}]}


class FakeCommands:
    """Answers the git and gh commands for one push; tests change a single fact."""

    def __init__(self):
        self.pulls = [{"number": 5, "merged_at": "2026-12-22T00:00:00Z", "merge_commit_sha": COMMIT,
                       "base": {"ref": "master"}, "head": {"sha": HEAD}}]
        self.runs = [test_run()]
        self.jobs = [report_job(), {"name": "Frontend", "conclusion": "success"}]
        self.parents, self.head_tree, self.merge_base = BEFORE, TREE, BEFORE
        self.fail = None
        self.raw = None

    def __call__(self, command, **_):
        line = " ".join(command)
        if self.fail and self.fail in line:
            return subprocess.CompletedProcess(command, 1, "", "unavailable")
        return subprocess.CompletedProcess(command, 0, self.answer(line), "")

    def answer(self, line):
        if line.startswith("gh api"):
            if self.raw is not None:
                return self.raw
            if "/jobs?" in line:
                return json.dumps({"jobs": self.jobs})
            return json.dumps(self.pulls if line.endswith("/pulls") else {"workflow_runs": self.runs})
        return {f"git rev-parse {COMMIT}^@": self.parents,
                f"git rev-parse {COMMIT}^{{tree}}": TREE,
                f"git rev-parse {HEAD}^{{tree}}": self.head_tree,
                f"git merge-base {BEFORE} {HEAD}": self.merge_base,
                f"git fetch --quiet --no-tags origin {HEAD}": ""}[line]


class VerifiedMergeTests(unittest.TestCase):
    def decide(self, commands, event="push", before=BEFORE):
        with tempfile.TemporaryDirectory() as directory, patch.object(subprocess, "run", commands), \
                redirect_stdout(io.StringIO()):
            output, summary = Path(directory) / "output", Path(directory) / "summary"
            self.assertEqual(0, verified_merge.main(["--event", event, "--commit", COMMIT, "--before", before,
                                                     "--github-output", str(output), "--summary", str(summary)]))
            return output.read_text(), summary.read_text()

    def test_identical_verified_tree_is_reused_and_names_its_run(self):
        output, summary = self.decide(FakeCommands())
        self.assertEqual("verified=true\n", output)
        self.assertIn(RUN_URL, summary)

    def test_any_missing_proof_selects_the_normal_run(self):
        pull = FakeCommands().pulls[0]
        cases = {
            "no pull request": {"pulls": []},
            "two pull requests": {"pulls": [pull, copy.deepcopy(pull)]},
            "not merged": {"pulls": [{**pull, "merged_at": None}]},
            "another merge commit": {"pulls": [{**pull, "merge_commit_sha": HEAD}]},
            "another base": {"pulls": [{**pull, "base": {"ref": "feature"}}]},
            "several pushed commits": {"parents": HEAD},
            "merge commit": {"parents": f"{BEFORE}\n{HEAD}"},
            "different tree": {"head_tree": "d" * 40},
            "head behind master": {"merge_base": "d" * 40},
            "no run": {"runs": []},
            "run of another head": {"runs": [test_run(head_sha=COMMIT)]},
            "run of another event": {"runs": [test_run(event="push")]},
            "failed run": {"runs": [test_run(conclusion="failure")]},
            "running": {"runs": [test_run(conclusion=None, status="in_progress")]},
            "newer failed run": {"runs": [test_run(1), test_run(2, conclusion="failure")]},
            "behavioral job skipped": {"jobs": [{"name": "Backend report", "conclusion": "skipped", "steps": []}]},
            "behavioral job missing": {"jobs": [{"name": "Frontend", "conclusion": "success"}]},
            "run against another base": {"jobs": [report_job(step="skipped")]},
            "run without the master step": {"jobs": [{**report_job(), "steps": []}]},
            "pull request lookup fails": {"fail": "/pulls"},
            "fetch fails": {"fail": "git fetch"},
            "run lookup fails": {"fail": "/runs?"},
            "job lookup fails": {"fail": "/jobs?"},
            "unreadable response": {"raw": "<html>"},
            "unexpected response": {"raw": '{"message": "rate limited"}'},
        }
        for name, changes in cases.items():
            with self.subTest(name):
                commands = FakeCommands()
                for key, value in changes.items():
                    setattr(commands, key, value)
                output, summary = self.decide(commands)
                self.assertEqual("verified=false\n", output)
                self.assertIn("Behavioral suites run:", summary)

    def test_only_a_push_can_reuse_evidence(self):
        def unexpected(command, **_):
            raise AssertionError(f"{command} must not run")

        for event in ("schedule", "workflow_dispatch", "pull_request"):
            with self.subTest(event):
                self.assertEqual("verified=false\n", self.decide(unexpected, event, before="")[0])

    def test_timeout_selects_the_normal_run(self):
        def hang(command, **options):
            raise subprocess.TimeoutExpired(command, options["timeout"])

        self.assertEqual("verified=false\n", self.decide(hang)[0])

    def test_workflow_keeps_the_names_and_conditions_this_proof_depends_on(self):
        workflow = (Path(__file__).parents[2] / ".github/workflows" / verified_merge.WORKFLOW).read_text()
        report = workflow[workflow.index("  backend-report:"):workflow.index("  frontend:")]
        self.assertIn(f"name: {verified_merge.BEHAVIORAL_JOB}\n", report)
        self.assertIn(f"- name: {verified_merge.MASTER_STEP}\n        if: github.base_ref == 'master'\n", report)
        self.assertIn("needs: [selection, backend]", report)
        self.assertIn("if: needs.selection.outputs.behavioral == 'true'", report)
        step = workflow[workflow.index("id: reuse"):workflow.index("- name: Upload selection evidence")]
        self.assertIn('--event "$GITHUB_EVENT_NAME"', step)
        self.assertIn("continue-on-error: true", step)
        for output in ("behavioral", "automation", "template", "template_format"):
            self.assertRegex(workflow, re.escape(
                f"{output}: ${{{{ steps.reuse.outputs.verified == 'true' && 'false' || steps.scope.outputs.{output} }}}}"))


if __name__ == "__main__":
    unittest.main()
