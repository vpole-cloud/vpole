---
name: feature
description: Plan and implement a Pole feature from a GitHub issue or user brief. Use when a change needs explicit scope, staged implementation, verification, and a human approval gate before code changes.
argument-hint: "<issue-id or brief>"
---

# Pole Feature Delivery

Accept a GitHub issue ID or a user brief: $ARGUMENTS

Check the [agent-ready work and maintainer decisions](../pole-github-issue-planning/SKILL.md#issue-template)
against current dependencies and evidence. For older issues or direct briefs, derive the same split during planning.
Only the work affected by an unanswered question needs to wait for that decision.

## Understand And Plan

1. Read the ticket when supplied, then inspect the affected code, nearby patterns, contracts, and focused Pole documentation.
2. Resolve repository facts directly. Use parallel exploration only for substantial independent read-heavy areas; the primary agent owns decisions and synthesis.
3. Decide whether the change needs a [mockup first](../../../docs/feature-workflow.md#mockup-first); an epic's plan already says it for its child issues. Write the [plan page](../../../docs/feature-workflow.md#plan-page) with its data-flow diagram, including compatibility, migration concerns and material risks when they apply. Publish it on the issue unless it reveals a [private vulnerability](../../../docs/feature-workflow.md#vulnerabilities), then give the user the link and the decisions that need an answer.
4. Wait for explicit approval before implementing: from the user or, for a child issue of an approved epic, from its epic session under [delegated decisions](../../../docs/feature-workflow.md#delegated-decisions). Tell the epic session when the plan is ready. Discussion and read-only exploration are allowed before this gate.
5. After approval, verify the working tree and create or switch to the task branch before implementation edits.
6. Mark the plan page approved with its decisions, and start the [task notes](../../../docs/feature-workflow.md#task-notes) with their handoff so another session can resume.

## Implement

- Work in small vertical stages that remain buildable and independently reviewable.
- Use the [first-slice checkpoint](../../../docs/agent-delivery.md#review-the-first-slice-before-repeating-it)
  to select maintained references and record the comparison before repeating a new pattern.
- Follow the `pole-add-feature-slice` skill when the work crosses feature layers, plus focused tenancy, outbox, Kubernetes, or frontend skills when applicable.
- Keep one primary writer. Delegate implementation only when ownership is disjoint and the coordination benefit is clear.
- When a test protects a rule, such as a permission or a refused value, take the protection away once and see the test fail for that reason.
- End each stage with the smallest meaningful verification chosen through the `pole-test-runner` skill, then rewrite the handoff in the task notes.
- End a turn only when every next step waits for somebody or something else. A running CI, review or lab run is no reason to stop while another step is free. A step that still needs an approval is not free.
- Handle an unrelated bug as [bugs found during other work](../../../docs/feature-workflow.md#bugs-found-during-other-work) describes.
- If evidence invalidates the approved plan or expands scope materially, stop that part and return with the new facts to the user or, for a child issue, to the epic session. Continue through small departures and record them.

## Complete

Use the `pole-post-task-review` skill over the complete diff. Report implemented scope, files changed, test evidence, skipped checks, compatibility or migration effects, and residual risks.

Describe the pull request with the [PR handoff template](../pole-deliver-issues/references/templates.md#pr-handoff): the plan page as implemented, with its updated diagram and the differences from the plan.

Commit, push the task branch and open its pull request as [`AGENTS.md`](../../../AGENTS.md#git-and-delivery) allows; ask before the actions it reserves for the user. In an epic, the epic session merges: tell it when the bot has approved the head and CI is green, and whether the change needs a [lab run](../../../docs/agent-delivery.md#local-and-ci-gate-profiles) and which one covers this head.

## Delivery Gate

Use the [publication gate](../../../docs/agent-delivery.md#local-and-ci-gate-profiles) for the complete PR diff and the
[failure reporting rules](../../../docs/agent-delivery.md#failure-first-summaries-and-lasting-fixes) for current blockers.
