# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import io
import json
import subprocess
import sys
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import verified_base  # noqa: E402

COMMIT, CANCELLED, VERIFIED, OLDER, UNRELATED = (letter * 40 for letter in "edcba")


def master_run(head, **changes):
    return {"head_sha": head, "event": "push", "head_branch": "master", "conclusion": "success", **changes}


class VerifiedBaseTests(unittest.TestCase):
    def base(self, runs, fail=None, raw=None):
        def command(argv, **_):
            line = " ".join(argv)
            if fail and fail in line:
                return subprocess.CompletedProcess(argv, 1, "", "unavailable")
            if argv[0] == "gh":
                return subprocess.CompletedProcess(argv, 0, raw or json.dumps({"workflow_runs": runs}), "")
            older, newer = argv[2:]
            self.assertEqual(COMMIT, newer)
            if older == UNRELATED:
                return subprocess.CompletedProcess(argv, 1, "", "not a valid object")
            return subprocess.CompletedProcess(argv, 0, older, "")

        output = io.StringIO()
        with patch.object(subprocess, "run", command), redirect_stdout(output), redirect_stderr(io.StringIO()):
            code = verified_base.main(["--commit", COMMIT])
        return code, output.getvalue().strip()

    def test_newest_verified_ancestor_is_the_base_after_cancelled_pushes(self):
        # The API lists only successful runs, so the cancelled push is absent from its response.
        self.assertEqual((0, VERIFIED), self.base([master_run(VERIFIED), master_run(OLDER)]))

    def test_runs_that_do_not_verify_an_earlier_master_commit_are_ignored(self):
        for name, run in {
            "fork branch named master": master_run(CANCELLED, event="pull_request"),
            "another branch": master_run(CANCELLED, head_branch="feature"),
            "cancelled": master_run(CANCELLED, conclusion="cancelled"),
            "the pushed commit itself": master_run(COMMIT),
            "commit outside master": master_run(UNRELATED),
        }.items():
            with self.subTest(name):
                self.assertEqual((0, VERIFIED), self.base([run, master_run(VERIFIED)]))

    def test_nightly_and_manual_runs_verify_master(self):
        for event in ("schedule", "workflow_dispatch"):
            with self.subTest(event):
                self.assertEqual((0, VERIFIED), self.base([master_run(VERIFIED, event=event), master_run(OLDER)]))

    def test_unknown_base_fails_without_output(self):
        for name, options in {"no run": {"runs": []}, "api fails": {"runs": [], "fail": "gh api"},
                              "unreadable": {"runs": [], "raw": "<html>"},
                              "unexpected": {"runs": [], "raw": '{"message": "rate limited"}'}}.items():
            with self.subTest(name):
                self.assertEqual((1, ""), self.base(**options))

    def test_workflow_selects_everything_without_a_verified_base(self):
        workflow = (Path(__file__).parents[2] / ".github/workflows" / verified_base.WORKFLOW).read_text()
        step = workflow[workflow.index("id: scope"):workflow.index("id: reuse")]
        self.assertIn('if verified="$(python3 scripts/verified_base.py --commit "$GITHUB_SHA")"; then\n'
                      '              REVIEW_BASE="$verified"\n            else\n'
                      '              force=(--force-behavioral)\n', step)
        self.assertIn("FORMAT_BASE: ${{ needs.selection.outputs.base }}", workflow)


if __name__ == "__main__":
    unittest.main()
