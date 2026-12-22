# Delivery templates

Fill only the fields that help the current assignment. Link canonical rules rather than copying them.

## Agent assignment

- **Issue and user outcome:** issue link, problem and observable acceptance criteria.
- **Scope and decisions:** owning feature, exclusions, the agent-ready part of the issue, agreed decisions with their source, and any question blocking other work.
- **Workspace:** absolute worktree, branch, base commit, owned files/areas and dependencies.
- **References:** required feature docs and exact compiled canonical files for the boundaries being changed.
- **Failure cases:** expected errors, tenant boundaries, races, lifecycle/startup behavior relevant to this task.
- **Early checkpoint:** representative complete slice to return before repeating a new pattern.
- **Verification:** focused behavior checks, prerequisites and a request to the primary agent for heavy-run scheduling;
  selected local publication verification and review remain mandatory under `docs/agent-delivery.md`.
- **Authority and handoff:** permitted actions, whether the agent may publish its PR, whether merge is authorized, remaining blockers,
  actual diff and log/report paths. Return to the primary agent before actions requiring its acceptance.

## PR handoff

If a required suite currently fails or cannot run, the first sentence names it and explains the
known cause or missing prerequisite; say diagnosis is pending when the cause is unknown.

- **Problem and outcome:** concrete before/after behavior and the issue addressed.
- **Components and flow:** the [plan page](../../../../docs/feature-workflow.md#plan-page) as implemented, with its
  Mermaid diagram updated: trigger → validation/admission → persistence/events → external effects or visible
  result. Use only the stages this change has. Omit the diagram when no data flow changes.
- **Changed versus the plan:** each difference and its reason, or "none". Link the plan comment.
- **Read first:** three to five files in reading order, with the decision or invariant to inspect in each.
- **Verification changes:** removed or skipped tests, suppressed diagnostics, longer timeouts and edits to
  `scripts/` or `.github/workflows/`, each with its reason. Omit when there are none.
- **Evidence:** tested source/base, selected gate receipt, counts and failures/skips, review findings
  and resolutions, CI run/head when available. Label focused checks separately from publication evidence.
- **Limits and state:** known risks, deliberately separate work, current PR state and any missing authorization.

Write the PR description for someone who has not read the conversation. Scale detail to the diff;
do not copy internal agent scheduling or the complete discussion into it.
