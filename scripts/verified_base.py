#!/usr/bin/env python3
# Copyright (C) 2026 Victor Shnaider and vPole contributors
# SPDX-License-Identifier: AGPL-3.0-only

"""Print the last master commit whose `Test` run succeeded, as the review base of a master push.

A newer push cancels the running verification of the previous one. Comparing a push only with the commit
before it would then let a documentation push hide unverified code from the cancelled push. Comparing with
the last verified commit selects the checks for everything that has not passed yet.

The command fails without output when it cannot find that commit; the caller then selects all behavioral
suites.
"""

import argparse
import sys

from verified_merge import WORKFLOW, NotVerified, api, run

# A pull request run can also report the branch name master, when its fork uses that name.
MASTER_EVENTS = ("push", "schedule", "workflow_dispatch")


def is_ancestor(older, newer):
    try:
        return run("git", "merge-base", older, newer) == older
    except NotVerified:
        # A run may name a commit that is not in this clone.
        return False


def verified_base(commit):
    try:
        runs = api(f"actions/workflows/{WORKFLOW}/runs?branch=master&status=success&per_page=100")["workflow_runs"]
        for item in runs:
            candidate = item["head_sha"]
            if (item["event"] in MASTER_EVENTS and item["head_branch"] == "master" and item["conclusion"] == "success"
                    and candidate != commit and is_ancestor(candidate, commit)):
                return candidate
    except (KeyError, TypeError) as error:
        raise NotVerified("GitHub returned an unexpected response") from error
    raise NotVerified("no earlier master commit has a successful Test run")


def main(arguments=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--commit", required=True, help="the pushed master commit")
    args = parser.parse_args(arguments)
    try:
        print(verified_base(args.commit))
    except NotVerified as reason:
        print(f"No verified base for this push: {reason}.", file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
