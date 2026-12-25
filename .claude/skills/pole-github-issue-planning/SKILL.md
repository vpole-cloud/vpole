---
name: pole-github-issue-planning
description: Draft, deduplicate, prioritize, or publish well-scoped GitHub issues for Pole.
---

# Pole GitHub Issue Planning

Use this skill to turn repo knowledge into useful GitHub issues without creating noisy or duplicate backlog items.

Work in draft/review mode unless the user explicitly asks to create issues or approves a concrete list. Publishing is an external write and requires that authorization even when the drafts are complete. The one standing exception is a reproduced bug [found during other work](../../../docs/feature-workflow.md#bugs-found-during-other-work).

## Discovery Workflow

1. Inspect the relevant implementation and only the docs that govern that area.
2. Search open and recently closed GitHub issues for the same behavior, terminology, and affected component.
3. Merge overlapping candidates and discard ideas without a concrete problem or verifiable outcome.
4. Rank by user or security impact, bug likelihood, roadmap leverage, scope clarity, and available validation.
5. Use parallel read-only scans only when several independent repository areas genuinely need exploration.

## Issue Quality Bar

A useful issue has:

- A concrete problem, not just a broad theme.
- A reason it matters for users, operators, contributors, or maintainers.
- A scoped implementation target.
- Acceptance criteria that can be verified.
- Test or validation expectations.
- Related files, docs, or concepts when known.
- Existing repository labels that describe it accurately.

Avoid broad cleanup, UI, or testing tickets without a specific failure mode or target behavior. Keep issues independently implementable; use an epic only when coordination across multiple tickets is intrinsic.

## Issue Template

Use this body shape unless GitHub issue templates require something else:

```md
## Problem

## Why It Matters

## Proposed Scope

## Agent-ready work

- <Independent task with a known outcome and satisfied dependencies.>

## Maintainer decisions

- <Question for the maintainer?> Blocks <specific task>. <Why the choice matters.>

## Acceptance Criteria

## Technical Notes

## Tests / Validation

## Related Areas
```

Fill both readiness sections in the issue body. Use “None” when a section is empty.
For work waiting only on another issue, name that dependency under Proposed Scope.
Resolve questions answerable from code, docs or an existing decision before drafting.
For example, documenting current deletion behavior can be agent-ready while changing it
waits on “Should deleting the group also delete its resources?”

When authorized to update the issue, record the maintainer’s answer and move newly
unblocked work into Agent-ready work once its dependencies are satisfied. Otherwise
prepare the revised text locally. Readiness describes scope. The existing plan and
publication approvals still apply.

## Publishing

Before creating issues:

- Re-run the duplicate search against current GitHub state.
- Verify every requested label and milestone exists; do not create metadata without separate approval.
- Use the available GitHub connector when present, otherwise `gh`.
- Create only the approved drafts.
- Link every child issue to its epic as a GitHub sub-issue: `gh issue create --parent <epic>`, or
  `gh issue edit <n> --parent <epic>` for an existing issue. Text such as “Part of #195” alone does not create the
  link, so the issue is missing from the epic's progress and from views grouped by epic. An issue has one parent;
  mention other related epics in the text.
- Return created issue URLs and any skipped candidates with reasons.
