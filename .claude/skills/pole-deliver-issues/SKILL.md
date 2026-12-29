---
name: pole-deliver-issues
description: Coordinate a Pole epic or a batch of GitHub issues through prioritization, separate issue sessions or bounded delegation in separate worktrees, verified pull requests, and authorized sequential merges. Use for an epic with several child issues, multi-issue delivery or an explicit team-lead workflow; use feature or fix-bug for an ordinary single implementation.
---

# Pole Issue Delivery

The primary agent coordinates delivery, applies agreed product decisions and owns acceptance
of delegated work. Under [delegated decisions](../../../docs/feature-workflow.md#delegated-decisions) it settles most
questions itself and asks the maintainer the rest. Compose bounded assignments; do not create persistent agent personas.

Read `AGENTS.md`, [agent delivery](../../../docs/agent-delivery.md), and the relevant feature
documentation. Those sources own engineering rules, canonical examples and publication gates.
Use the `pole-github-issue-planning` skill for issue analysis, the `pole-test-runner` skill for verification,
and the `pole-post-task-review` skill for review when those stages apply.

## Choose the coordination mode

- **Epic with separate sessions:** the default for an epic with three or more child issues or shared contracts,
  because the maintainer can open and discuss each issue. This session coordinates and does not write code; each
  child issue runs in its own session with the `feature` or `fix-bug` skill. Follow
  [Coordinate an epic](#coordinate-an-epic).
- **Delegated agents:** for a batch of well-defined issues that need no separate discussion. Follow
  [Delegate with a concrete brief](#delegate-with-a-concrete-brief).

Scope, verification, review and merge rules below apply to both modes.

## Coordinate an epic

Follow the [epic rules](../../../docs/feature-workflow.md#epics) for ownership, messages and merging.

1. Update the [primary checkout](../../../docs/feature-workflow.md#parallel-sessions). Read the epic, its child issues and `.claude/notes/epic-<n>.md` there. Verify the recorded
   state against GitHub before relying on it.
2. Agree with the maintainer on the order, dependencies, shared contracts and the pull request that makes the
   feature available. Mark each child issue `mockup first` or `no mockup`, and name anything the epic session
   should decide differently from [delegated decisions](../../../docs/feature-workflow.md#delegated-decisions).
   Publish all of it as a draft [plan](../../../docs/feature-workflow.md#plan-page) in a comment on the epic issue,
   with a data-flow diagram of the whole feature. Wait for the maintainer's explicit approval, then mark the
   comment `(approved <date>)`. Start no implementation before that.
3. For each child issue ready to start, start its session in the background, within the shared
   [capacity](../../../docs/feature-workflow.md#parallel-sessions). Its first prompt names the issue, the epic
   notes path, this session's name, the settled decisions, the dependencies and whether a mockup comes first.
   By default, start a dependent issue after its dependency merges; a short
   [stacked pull request](../../../docs/feature-workflow.md#epics) is the exception.
4. Review each child plan against the epic's plan and the code. Approve it, or return it with concrete changes;
   ask the maintainer only what delegated decisions reserves for them. Pass mockups to the maintainer.
5. When an issue session reports an event, verify it in GitHub or the code, update the epic notes, then notify
   only the sessions it affects.
6. Merge approved child pull requests one at a time, as the
   [epic rules](../../../docs/feature-workflow.md#epics) describe, and report each merge to the maintainer briefly.
   Then [clean up](../../../docs/feature-workflow.md#parallel-sessions) the issue session and its worktree.
7. When an issue session stops without a message, read its state. If it waits for a permission prompt, tell the
   maintainer which session to open; do not perform the blocked action for it. If it only waits for CI, a review or a
   lab run and still has a free step, tell it to go on.
8. Keep the epic notes to the current handoff, a table of issues (state, session, branch, pull request) and the
   decisions. Rewrite them instead of appending a log.

## Establish scope and choose work

- Respect the requested stage: discussion, investigation, implementation, PR publication or merge.
  Discussion-only and “stage 1” requests do not authorize later stages. Preserve permissions already
  granted in the conversation; only request missing authorization when that action is ready.
- Read current issues and repository state. Propose a small coherent batch based on user value,
  dependencies, risk and overlap; do not select tasks merely because they are easy to parallelize.
- For each issue, identify the owning feature, observable acceptance criteria, exclusions and
  dependencies. Check the [issue readiness sections](../pole-github-issue-planning/SKILL.md#issue-template)
  against current evidence, deriving them during triage for older issues. Assign independent,
  authorized work while the maintainer decides the questions blocking other tasks.
  Examples of choices affecting contracts or lifecycle include
  identity, name uniqueness, deletion/recreation, authorization and startup/admission ordering.
  Use current project context rather than assuming production compatibility or frontend priority.
- Keep architectural decisions in their owning documentation and reference them from the brief.
  Future plans such as IaC do not authorize implementing unrelated infrastructure.

## Delegate with a concrete brief

Use the [assignment template](references/templates.md#agent-assignment) for each independent writer.
Give each writer its own worktree and its own task branch.
Launch writers with the Agent tool and `isolation: "worktree"`, or point them at a worktree created
with `git worktree add`; record the resulting absolute path in the assignment. Read-only explorers
and reviewers share the primary checkout. Run at most three delegated agents at a time, and continue
a delegated agent with SendMessage instead of starting a fresh one when its context is still useful.
Aim for one reviewable PR per issue; explicitly agree on a different split when dependencies require it.
Route shared contract edits through one owner or order the dependent tasks instead of allowing
competing designs. Choose available agents/models for the task, without fixed model names.

Include exact canonical source files, not just a request to “follow repository style.” Require the
representative-slice checkpoint from agent delivery before replicating a new endpoint pattern.
The primary agent inspects the actual slice and corrects mistakes before they spread; this internal
checkpoint is not an extra user approval gate.

Track issue, owner, worktree/branch, base commit, dependencies, current phase, review findings and
verification evidence in ignored task notes. Treat an agent's completion message as a handoff to
inspect, not proof that acceptance criteria or checks passed.

## Coordinate verification and fixes

Follow [test scheduling](../../../docs/testing.md#parallelism-across-worktrees). Test isolation and
host capacity are separate concerns: Docker tests can overlap across worktrees; Kubernetes-backed
runs are isolated too, but queue them by default because they are heavy. The primary agent schedules
heavy runs across the whole batch. Within one worktree, preserve build/output and test-project
serialization rules. The selected quality-gate command retains its own group scheduling.

Use focused checks during development and the selected local verification before publication, exactly as
specified in agent delivery. Missing infrastructure, inherited failures, or a draft PR do not waive
that gate. Before scheduling a rerun, inspect the worker’s evidence and apply the
[retry guidance](../../../docs/agent-delivery.md#diagnose-before-retrying-a-failed-run).
Use scoped recovery; do not reset a shared lab while
other runs are active. Reproduce bugs at the relevant boundary, fix their cause and retain meaningful
regression coverage. Repeated defects should improve the existing rule, test or canonical example.

Inspect startup and the real user flow when the change crosses those boundaries: passing handler
or manifest tests alone cannot establish that the API starts or a browser displays a successful write.

## Review, publish and integrate

- Record real selected-run evidence with the existing quality-gate commands. Source or base changes
  require renewed evidence under that gate; never relabel an old successful run as current.
- Publish within the [Git rules](../../../AGENTS.md#git-and-delivery) and the user's limits for the batch,
  through the documented PR wrapper, which opens a draft. Each PR needs its own evidence and explanation.
  An agent must not open a draft while required local tests are blocked.
- Complete self-review, then the required independent read-only review of the draft PR diff. Give the
  reviewer acceptance criteria, base/target, actual checks and remaining uncertainties. After each review
  that requests changes, continue the same reviewer for the fixes, under the repository's limit on full
  re-reviews; the primary agent owns finding resolution. The reviewer
  publishes its review as the review bot; after its approval, `pr_review.py mark-ready` marks the
  PR ready without waiting for CI.
  Keep fixing CI failures. Never hand the bot token to implementation agents.
- If merge is authorized, by the maintainer or by delegated decisions, use the dependency order. Rebase
  onto the actual merged base, resolve
  conflicts deliberately, satisfy the selected local gate and await green CI for the exact head before
  each merge. Broad and infrastructure changes and changed Kubernetes tests also need a
  [lab run of that head](../../../docs/agent-delivery.md#local-and-ci-gate-profiles); start a full
  CI run after the approval and green PR CI.
  Use a head-match guard and preserve linear history. Honor “do not merge” independently
  of permission to implement or publish.

## Explain the result

Use the [PR handoff template](references/templates.md#pr-handoff). Explain the problem, resulting
behavior and end-to-end flow, important files, test evidence and material limitations for each PR.
If the user asks to discuss PRs one at a time, present one and wait before advancing that discussion.

Apply the failure-first summary rule from agent delivery: current failed or unavailable suites and
known causes come first. Distinguish an observed failure, a reproduced cause and a hypothesis.
After a successful complete rerun, describe historical failures as historical rather than repeatedly
reporting them as current blockers. Progress updates should identify changed facts or the remaining
dependency; use one CI watcher per run instead of repeatedly launching network status commands.
