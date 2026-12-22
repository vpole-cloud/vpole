# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

import io
import json
import subprocess
import sys
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from pathlib import Path
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import pr_review  # noqa: E402

TOKEN = "github_pat_example_secret"
HEAD = "a" * 40


class FakeGitHub:
    """Answers gh calls like GitHub and records every argv, environment token and payload."""

    def __init__(self, login="vpole-bot", heads=(HEAD,), draft=True, reject_comments=False, fail_user=False,
                 review_error=None, fail_ready=False, bot_reviews=(), threads=(), files=("docs/testing.md",)):
        self.login, self.heads, self.draft = login, list(heads), draft
        self.reject_comments, self.fail_user = reject_comments, fail_user
        self.review_error, self.fail_ready = review_error, fail_ready
        self.bot_reviews = list(bot_reviews)
        # Threads: (id, author, originating review id, resolved); review ids are 1-based positions in bot_reviews.
        self.threads = list(threads)
        self.files = list(files)
        self.resolved = []
        self.calls = []

    def __call__(self, argv, cwd=None, env=None, capture_output=None, text=None, input=None):
        payload = json.loads(input) if input else None
        env = env or {}
        self.calls.append({"argv": argv, "token": env.get("GH_TOKEN"), "payload": payload,
                           "overrides": sorted(key for key in pr_review.GH_OVERRIDES if key in env and key != "GH_TOKEN")})
        args = argv[1:]

        def answer(stdout="", code=0, stderr=""):
            return subprocess.CompletedProcess(argv, code, stdout, stderr)

        if args[:2] == ["api", "user"]:
            return answer(stderr=f"HTTP 401 Bad credentials {TOKEN}", code=1) if self.fail_user else answer(self.login + "\n")
        if args[:2] == ["repo", "view"]:
            return answer("vpole-cloud/vpole\n")
        if args[:2] == ["api", "--paginate"] and "/files?" in args[2]:
            return answer("".join(name + "\n" for name in self.files))
        if args[:2] == ["api", "--paginate"]:
            return answer("".join(json.dumps({"id": index, "state": state, "commit_id": commit}) + "\n"
                                  for index, (state, commit) in enumerate(self.bot_reviews, 1)))
        if args[:2] == ["api", "graphql"]:
            if "resolveReviewThread" in args[3]:
                self.resolved.append(args[5].removeprefix("id="))
                return answer(json.dumps({"data": {"resolveReviewThread": {"thread": {"isResolved": True}}}}))
            nodes = [{"id": thread, "isResolved": resolved, "comments": {"nodes": [
                {"author": {"login": author}, "pullRequestReview": {"databaseId": review}}]}}
                     for thread, author, review, resolved in self.threads]
            return answer(json.dumps({"data": {"repository": {"pullRequest": {"reviewThreads": {
                "pageInfo": {"hasNextPage": False}, "nodes": nodes}}}}}))
        if args[0] == "api" and args[1].endswith("/reviews"):
            if self.reject_comments and payload.get("comments"):
                return answer(stderr="HTTP 422 Line could not be resolved", code=1)
            if self.review_error:
                return answer(stderr=self.review_error, code=1)
            return answer(json.dumps({"html_url": "https://example.test/review"}))
        if args[0] == "api" and "/pulls/" in args[1]:
            head = self.heads.pop(0) if len(self.heads) > 1 else self.heads[0]
            return answer(json.dumps({"state": "open", "draft": self.draft, "head": {"sha": head}}))
        if args[:2] == ["pr", "ready"]:
            return answer(stderr="HTTP 403 Resource not accessible", code=1) if self.fail_ready else answer()
        raise AssertionError(f"unexpected gh call {args}")

    def posted(self):
        return [call["payload"] for call in self.calls if call["argv"][1] == "api" and call["argv"][2].endswith("/reviews")]

    def readied(self):
        return any(call["argv"][1:3] == ["pr", "ready"] for call in self.calls)


class PullRequestReviewTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.root = Path(self.directory.name)
        self.token_file = self.root / "review-bot-token"
        self.token_file.write_text(TOKEN + "\n")

    def tearDown(self):
        self.directory.cleanup()

    def submit(self, github, verdict="approve", head=HEAD, body="No findings remain.", comments=()):
        output, errors = io.StringIO(), io.StringIO()
        body_file = self.root / "body.md"
        body_file.write_text(body)
        argv = ["submit", "--pr", "7", "--verdict", verdict, "--head", head, "--body-file", str(body_file)]
        if comments:
            comments_file = self.root / "comments.json"
            comments_file.write_text(json.dumps(list(comments)))
            argv += ["--comments-file", str(comments_file)]
        inherited = {"GITHUB_TOKEN": "maintainer-token", "GH_HOST": "other.example", "GH_REPO": "other/repo"}
        with patch.object(pr_review, "TOKEN_FILE", self.token_file), patch.dict(pr_review.os.environ, inherited), \
                patch.object(pr_review.subprocess, "run", side_effect=github), \
                redirect_stdout(output), redirect_stderr(errors):
            result = pr_review.main(argv)
        for call in github.calls:
            self.assertNotIn(TOKEN, " ".join(call["argv"]))
            self.assertEqual(TOKEN, call["token"])
            self.assertEqual([], call["overrides"])
        self.assertNotIn(TOKEN, output.getvalue() + errors.getvalue())
        return result, errors.getvalue()

    def test_approval_is_bound_to_the_reviewed_head_and_leaves_readiness_to_the_primary_agent(self):
        github = FakeGitHub()
        self.assertEqual((0, ""), self.submit(github))
        [review] = github.posted()
        self.assertEqual(("APPROVE", HEAD, []), (review["event"], review["commit_id"], review["comments"]))
        self.assertIn(f"Reviewed head: `{HEAD}`", review["body"])
        self.assertFalse(github.readied())

    def mark_ready(self, github):
        output, errors = io.StringIO(), io.StringIO()
        with patch.object(pr_review, "read_token", side_effect=AssertionError("mark-ready read the bot token")), \
                patch.object(pr_review.subprocess, "run", side_effect=github), \
                redirect_stdout(output), redirect_stderr(errors):
            result = pr_review.main(["mark-ready", "--pr", "7"])
        self.assertTrue(all(call["token"] is None for call in github.calls))
        return result, output.getvalue() + errors.getvalue()

    def test_mark_ready_requires_the_bots_latest_review_to_approve_the_current_head(self):
        github = FakeGitHub(login="maintainer", bot_reviews=[("CHANGES_REQUESTED", "b" * 40), ("APPROVED", HEAD)])
        result, output = self.mark_ready(github)
        self.assertEqual(0, result, output)
        ready = next(call["argv"] for call in github.calls if call["argv"][1:3] == ["pr", "ready"])
        self.assertEqual(["--repo", "vpole-cloud/vpole"], ready[-2:])
        for reviews in ([], [("APPROVED", "b" * 40)], [("APPROVED", HEAD), ("CHANGES_REQUESTED", HEAD)],
                        [("DISMISSED", HEAD)]):
            github = FakeGitHub(login="maintainer", bot_reviews=reviews)
            result, output = self.mark_ready(github)
            self.assertEqual(1, result)
            self.assertIn("does not approve head", output)
            self.assertFalse(github.readied())

    def test_mark_ready_resolves_only_bot_threads_the_approval_confirmed(self):
        threads = [("T1", "vpole-bot", 1, False), ("T2", "vpole-bot", 2, False), ("T3", "vpole-bot", 1, True),
                   ("T4", "vpole-bot", 3, False), ("T5", "maintainer", 1, False)]
        github = FakeGitHub(login="maintainer", threads=threads,
                            bot_reviews=[("CHANGES_REQUESTED", "b" * 40), ("CHANGES_REQUESTED", "c" * 40), ("APPROVED", HEAD)])
        result, output = self.mark_ready(github)
        self.assertEqual(0, result, output)
        self.assertEqual(["T1", "T2"], github.resolved)
        self.assertIn("Resolved 2 vpole-bot review thread(s)", output)
        resolve = [index for index, call in enumerate(github.calls) if "resolveReviewThread" in " ".join(call["argv"])]
        ready = next(index for index, call in enumerate(github.calls) if call["argv"][1:3] == ["pr", "ready"])
        self.assertLess(max(resolve), ready)
        refused = FakeGitHub(login="maintainer", threads=threads, bot_reviews=[("APPROVED", HEAD), ("CHANGES_REQUESTED", HEAD)])
        self.assertEqual(1, self.mark_ready(refused)[0])
        self.assertEqual([], refused.resolved)

    def test_mark_ready_names_changed_verification_files(self):
        gate, workflow = "scripts/quality_gate.py", ".github/workflows/kubernetes-lab.yml"
        github = FakeGitHub(login="maintainer", bot_reviews=[("APPROVED", HEAD)],
                            files=[workflow, "docs/scripts/notes.md", gate, gate])
        result, output = self.mark_ready(github)
        self.assertEqual(0, result, output)
        self.assertIn(f"WARNING: pull request #7 changes its own verification; tell the maintainer before merge:\n"
                      f"  {workflow}\n  {gate}\n", output)
        self.assertNotIn("docs/scripts/notes.md", output)
        self.assertTrue(github.readied())
        # The filter must also return the old path, so moving a gate file elsewhere is still reported.
        [listing] = [call["argv"][1:] for call in github.calls if "/files?" in " ".join(call["argv"])]
        self.assertEqual(["api", "--paginate", "repos/vpole-cloud/vpole/pulls/7/files?per_page=100",
                          "--jq", ".[] | .filename, (.previous_filename // empty)"], listing)
        unaffected = FakeGitHub(login="maintainer", bot_reviews=[("APPROVED", HEAD)])
        self.assertNotIn("WARNING", self.mark_ready(unaffected)[1])

    def test_mark_ready_runs_only_with_the_primary_agents_account(self):
        github = FakeGitHub(bot_reviews=[("APPROVED", HEAD)])
        result, output = self.mark_ready(github)
        self.assertEqual(1, result)
        self.assertIn("primary agent's own account", output)
        self.assertFalse(github.readied())

    def test_mark_ready_reports_an_already_ready_or_failed_transition(self):
        github = FakeGitHub(login="maintainer", draft=False, bot_reviews=[("APPROVED", HEAD)])
        result, output = self.mark_ready(github)
        self.assertEqual(0, result)
        self.assertTrue(output.endswith("Pull request #7 is already ready for review.\n"), output)
        self.assertFalse(github.readied())
        github = FakeGitHub(login="maintainer", fail_ready=True, bot_reviews=[("APPROVED", HEAD)])
        result, output = self.mark_ready(github)
        self.assertEqual(1, result)
        self.assertIn("gh pr ready failed: HTTP 403", output)

    def test_check_verifies_the_account_without_publishing(self):
        github = FakeGitHub()
        output = io.StringIO()
        with patch.object(pr_review, "TOKEN_FILE", self.token_file), \
                patch.object(pr_review.subprocess, "run", side_effect=github), redirect_stdout(output):
            self.assertEqual(0, pr_review.main(["check"]))
        self.assertIn("valid for vpole-bot on vpole-cloud/vpole", output.getvalue())
        self.assertEqual([["api", "user"], ["repo", "view"]], [call["argv"][1:3] for call in github.calls])

    def test_findings_request_changes_without_marking_ready(self):
        github = FakeGitHub()
        comment = {"path": "scripts/pr_review.py", "line": 3, "body": "Handle the empty case."}
        self.assertEqual(0, self.submit(github, "request-changes", body="One finding.", comments=[comment])[0])
        [review] = github.posted()
        self.assertEqual("REQUEST_CHANGES", review["event"])
        self.assertEqual([{**comment, "side": "RIGHT"}], review["comments"])
        self.assertFalse(github.readied())

    def test_rejected_line_comments_move_into_the_review_body(self):
        github = FakeGitHub(reject_comments=True)
        comment = {"path": "docs/testing.md", "line": 900, "body": "Outside the diff."}
        self.assertEqual(0, self.submit(github, "comment", body="Summary.", comments=[comment])[0])
        rejected, accepted = github.posted()
        self.assertEqual(1, len(rejected["comments"]))
        self.assertNotIn("comments", accepted)
        self.assertIn("`docs/testing.md:900`: Outside the diff.", accepted["body"])

    def test_other_review_failures_are_not_retried(self):
        github = FakeGitHub(review_error="HTTP 502 Bad Gateway")
        comment = {"path": "docs/testing.md", "line": 3, "body": "Note."}
        result, errors = self.submit(github, "comment", body="Summary.", comments=[comment])
        self.assertEqual(1, result)
        self.assertIn("HTTP 502", errors)
        self.assertEqual(1, len(github.posted()))

    def test_missing_token_fails_closed_without_calling_github(self):
        self.token_file.unlink()
        github = FakeGitHub()
        result, errors = self.submit(github)
        self.assertEqual(1, result)
        self.assertIn("missing", errors)
        self.assertEqual([], github.calls)

    def test_rejected_token_or_another_account_publishes_nothing(self):
        for github, message in ((FakeGitHub(fail_user=True), "rejected"), (FakeGitHub(login="maintainer"), "not 'vpole-bot'")):
            result, errors = self.submit(github)
            self.assertEqual(1, result)
            self.assertIn(message, errors)
            self.assertEqual([], github.posted())
            self.assertFalse(github.readied())

    def test_a_review_of_an_older_head_is_not_posted(self):
        github = FakeGitHub(heads=("b" * 40,))
        result, errors = self.submit(github)
        self.assertEqual(1, result)
        self.assertIn("review the current head", errors)
        self.assertEqual([], github.posted())

    def test_review_text_containing_the_token_is_refused(self):
        github = FakeGitHub()
        result, errors = self.submit(github, body=f"Leaked {TOKEN}")
        self.assertEqual(1, result)
        self.assertIn("contains the bot token", errors)
        self.assertEqual([], github.calls)


if __name__ == "__main__":
    unittest.main()
