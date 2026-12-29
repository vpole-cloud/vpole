---
name: fix-bug
description: Diagnose and fix a Pole bug from a GitHub issue or reproduction report. Use when the workflow should prove the failure, identify the root cause, obtain approval, and make the smallest verified correction.
argument-hint: "<issue-id or bug report>"
---

# Pole Bug Fix

Accept a GitHub issue ID or a concrete bug report: $ARGUMENTS

## Diagnose Before Editing Production Code

1. Read the ticket when supplied and trace the affected flow through the `pole-flow-docs` skill without writing documentation unless requested.
2. Reproduce the failure at the cheapest boundary that still proves the bug. When the issue contains a failing test, start from it.
3. State the root cause with file and symbol references, the proposed regression-test seam, the minimal fix, affected contracts, and focused validation.
4. If a deterministic regression test is not feasible, explain the limiting boundary and propose the strongest available evidence instead.
5. If the bug is or may be a [private vulnerability](../../../docs/feature-workflow.md#vulnerabilities), publish nothing and show the diagnosis to the user. Otherwise, for an issue, publish this diagnosis as its [plan page](../../../docs/feature-workflow.md#plan-page); add a data-flow diagram only when the failure crosses features.
6. Wait for explicit approval before editing repository files: from the user or, for a child issue of an approved epic, from its epic session under [delegated decisions](../../../docs/feature-workflow.md#delegated-decisions). Only the user approves work on a private vulnerability. Then keep the [task notes](../../../docs/feature-workflow.md#task-notes) current so another session can resume.

## Fix And Verify

- After approval, verify the working tree and create or switch to the task branch before implementation edits.
- Use the [first-slice checkpoint](../../../docs/agent-delivery.md#review-the-first-slice-before-repeating-it)
  when introducing a new or repeated pattern; isolated fixes retain its documented exemption.
- Add a focused regression test and run it to demonstrate the expected failure before changing production code.
- Make the smallest change that addresses the demonstrated cause, not adjacent cleanup. Handle another bug as [bugs found during other work](../../../docs/feature-workflow.md#bugs-found-during-other-work) describes.
- Make the regression test pass and run the focused owning suite selected through the `pole-test-runner` skill.
- Broaden intermediate validation when the changed boundary or risk requires it; the selected publication verification below is mandatory.
- End a turn only when every next step waits for somebody or something else. A running CI, review or lab run is no reason to stop while another step is free. A step that still needs an approval is not free.
- Use the `pole-post-task-review` skill on the complete diff and correct clear in-scope defects.

Report the reproduction, root cause, change, regression evidence, other checks, skipped checks, and remaining risk.

Describe the pull request with the [PR handoff template](../pole-deliver-issues/references/templates.md#pr-handoff).

Commit, push the task branch and open its pull request as [`AGENTS.md`](../../../AGENTS.md#git-and-delivery) allows; ask before the actions it reserves for the user. In an epic, the epic session merges: tell it when the bot has approved the head and CI is green, and whether the change needs a [lab run](../../../docs/agent-delivery.md#local-and-ci-gate-profiles) and which one covers this head.

## Delivery Gate

Follow `docs/agent-delivery.md` for selection from the complete PR diff. Run `python3 scripts/quality_gate.py plan` and `run --profile draft`: docs/proven formatting use structural checks; templates use generated-code checks; behavioral or unproven changes run every fast project, the touched features' own tests and changed frontend checks, while PR CI runs the complete `pr` profile. Broad/infrastructure work also needs a green full CI run before the merge, not a local `--profile full`. Use `--profile pr` only to reproduce CI. Selected tests require zero failures/skips; unavailable unselected infrastructure does not block reduced verification. Reuse behavioral results only through the gate's committed same-base safe-delta proof, recording both SHAs; never relabel stale results manually. Use `verify` and the publication wrapper, which opens a draft; after the independent reviewer's bot approval, `pr_review.py mark-ready` marks it ready.

If tests fail, the first sentence of every summary must identify the failing tests and explain the known cause (or say it is still unknown). Report unavailable selected infrastructure as a blocker, never as a passed test.
