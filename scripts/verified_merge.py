#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

"""Decide whether a push to master repeats the exact tree that its pull request already verified.

A squash merge of an up-to-date pull request creates a commit with the same tree as the pull request
head, so running the behavioral suites again proves nothing new. The push may reuse that evidence only
when all of these hold:

- the event is a push, so pull requests, manual and nightly runs always verify for themselves;
- the pushed commit is the single squash commit of one merged pull request;
- the head tree equals the pushed tree, and the head already contained the previous master commit;
- the latest `Test` run of that head succeeded and executed the behavioral suites against `master`. A
  pull request run tests the merge of its head and base. That merge equals the head tree only for a base
  the head contains, so a run made while the pull request targeted another branch proves nothing here.

Anything else, including an unavailable API, selects the normal run. Identity comes from Git objects and
GitHub's run records, never from artifacts that a pull request's own workflow produced.
"""

import argparse
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent
WORKFLOW = "kubernetes-lab.yml"
# This job runs only when every behavioral suite was selected, and needs all backend lanes. It skips this
# step when the pull request targets a branch other than master.
BEHAVIORAL_JOB = "Backend report"
MASTER_STEP = "Confirm that the run tested master"
TIMEOUT_SECONDS = 60


class NotVerified(Exception):
    """The push needs its own verification."""


def run(*command):
    try:
        result = subprocess.run(command, cwd=ROOT, capture_output=True, text=True, timeout=TIMEOUT_SECONDS)
    except (OSError, subprocess.TimeoutExpired) as error:
        raise NotVerified(f"{' '.join(command[:2])} did not complete: {type(error).__name__}") from error
    if result.returncode != 0:
        raise NotVerified(f"{' '.join(command[:2])} failed: {result.stderr.strip()}")
    return result.stdout.strip()


def api(path):
    try:
        return json.loads(run("gh", "api", f"repos/{{owner}}/{{repo}}/{path}"))
    except ValueError as error:
        raise NotVerified("GitHub returned an unreadable response") from error


def merged_pull(commit):
    pulls = [pull for pull in api(f"commits/{commit}/pulls")
             if pull["merged_at"] and pull["merge_commit_sha"] == commit and pull["base"]["ref"] == "master"]
    if len(pulls) != 1:
        raise NotVerified(f"{len(pulls)} merged pull requests produced this commit instead of one")
    return pulls[0]


def require_same_tree(commit, before, head):
    if run("git", "rev-parse", f"{commit}^@") != before:
        raise NotVerified("the push is not a single commit on the previous master")
    run("git", "fetch", "--quiet", "--no-tags", "origin", head)
    if run("git", "rev-parse", f"{commit}^{{tree}}") != run("git", "rev-parse", f"{head}^{{tree}}"):
        raise NotVerified("the merged tree differs from the pull request head")
    if run("git", "merge-base", before, head) != before:
        raise NotVerified("the pull request head did not contain the previous master")


def successful_run(head):
    runs = [item for item in api(f"actions/workflows/{WORKFLOW}/runs?event=pull_request&head_sha={head}&per_page=100")
            ["workflow_runs"] if item["head_sha"] == head and item["event"] == "pull_request"]
    if not runs:
        raise NotVerified("the pull request head has no Test run")
    latest = max(runs, key=lambda item: item["run_number"])
    if latest["status"] != "completed" or latest["conclusion"] != "success":
        raise NotVerified(f"the latest Test run of the pull request head is {latest['conclusion'] or latest['status']}")
    jobs = api(f"actions/runs/{latest['id']}/jobs?filter=latest&per_page=100")["jobs"]
    reports = [job for job in jobs if job["name"] == BEHAVIORAL_JOB]
    if [job["conclusion"] for job in reports] != ["success"] or [
            step["conclusion"] for step in reports[0]["steps"] if step["name"] == MASTER_STEP] != ["success"]:
        raise NotVerified("the pull request run did not execute the behavioral suites against master")
    return latest


def verified_run(event, commit, before):
    """Return the pull request and its run that verified this exact tree, or raise NotVerified."""
    if event != "push":
        raise NotVerified(f"a {event} run always verifies for itself")
    try:
        pull = merged_pull(commit)
        head = pull["head"]["sha"]
        require_same_tree(commit, before, head)
        return pull["number"], successful_run(head)["html_url"]
    except (KeyError, TypeError) as error:
        raise NotVerified("GitHub returned an unexpected response") from error


def append(path, text):
    if path:
        with path.open("a") as stream:
            stream.write(text + "\n")


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--event", required=True, help="the GitHub event that started this run")
    parser.add_argument("--commit", required=True, help="the pushed master commit")
    parser.add_argument("--before", required=True, help="the previous master commit; empty unless the event is a push")
    parser.add_argument("--github-output", type=Path)
    parser.add_argument("--summary", type=Path)
    args = parser.parse_args(arguments)
    try:
        number, url = verified_run(args.event, args.commit, args.before)
    except NotVerified as reason:
        verified, message = False, f"Behavioral suites run: {reason}."
    else:
        verified = True
        message = (f"Behavioral suites are not repeated for this push: pull request #{number} verified "
                   f"the identical tree in {url}.")
    print(message)
    append(args.summary, message)
    append(args.github_output, f"verified={str(verified).lower()}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
