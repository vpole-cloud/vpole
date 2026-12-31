# Feature workflow

How a feature moves from an approved plan to `master` when several agent sessions work in parallel.
[`AGENTS.md`](../AGENTS.md#git-and-delivery) defines permissions; [agent delivery](agent-delivery.md)
defines verification, review and publication.

## Plan page

Before implementation, write one page that lets the maintainer understand the components and the data
flow without reading the code. Publish it as a comment on the task's GitHub issue: GitHub renders the
diagram, every session can open it, and the reviewer compares the code with it. Then give the
maintainer the link and the open decisions, and wait for approval. For a child issue of an approved epic, the
epic session answers instead, under [delegated decisions](#delegated-decisions).

```md
## Implementation plan (draft)

**Problem and scope.** What changes for whom. Non-goals.

**Components.** Touched features and modules; new or changed contracts, events and collections.

**Data flow.** A Mermaid diagram of the path this change has, for example
UI → API → handler → Mongo and outbox → consumer → Kubernetes. Mark the tenant check, the
transaction boundary and each asynchronous step.

**Decisions for the maintainer.** Each with options, consequences and a recommendation.

**Stages and tests.** The pull requests in order, and what proves each one.
```

- Keep it to one page. File-level detail belongs in the local task notes.
- After approval, change `(draft)` to `(approved <date>)` and record the decisions. When the approved plan
  changes later, edit the same comment and say what changed.
- Edit the comment by its ID: `gh api -X PATCH "repos/{owner}/{repo}/issues/comments/<id>" -F body=@<file>`.
  Agents share the maintainer's GitHub account, so "edit my last comment" can overwrite the maintainer's text.
- The repository and its issues are public. Leave out secrets, personal data and details of private environments.
- **Never publish a plan or diagnosis that reveals an unfixed [private vulnerability](#vulnerabilities).** Any
  other vulnerability is planned in public like any other bug.
- For a bug, the page is the reproduced cause, the fix and the regression test. Add the diagram only when
  the failure crosses features.
- For work without an issue, show the page in the conversation and keep it in the task notes. Creating an
  issue still needs explicit intent to publish.

The pull request description repeats the page as implemented, using the
[PR handoff template](../.claude/skills/pole-deliver-issues/references/templates.md#pr-handoff).

## Mockup first

A large change to the console starts with a mockup, so the maintainer sees the screens before the API is
built. Decide this before the work starts: an epic's plan marks each child issue `mockup first` or
`no mockup`, and a single issue says it in its plan page. A new page or a changed user flow usually needs
one; a new field or a small fix does not.

1. Build the screens on the task branch in the [console sandbox](../src/api/frontend/README.md) with example
   data, including the empty and failed states that matter. A new request needs a draft of its contract in
   `ui-tests/openapi.json`; the generated snapshot replaces it when the API exists.
2. Give the maintainer screenshots, the command that starts the sandbox and the links to open. Say what the
   sandbox cannot show: a write there does not change later reads.
3. Continue with the API and the backend after the maintainer accepts the mockup. Only the maintainer accepts it.

## Task notes

Task notes let another session continue the work. Keep them in the **primary** checkout, at
`.claude/notes/<issue>.md`: the folder is ignored, so a linked worktree neither receives nor shares its
own copy. The first entry of `git worktree list` is the primary checkout.

Start the file with a handoff of at most 15 lines, and rewrite it at every stage instead of appending:

```md
## Handoff (<date>)

- State: <stage, pull request, last verified commit>
- Workspace: <branch, absolute worktree path>
- Decisions: <only those the next session needs; link the plan>
- Next step: <one concrete action>
- Blockers: <failed check with its log path, or none>
```

Use one session per task. When its context grows long, update the handoff and continue in a new session.

## Parallel sessions

- **Isolation:** each session has its own worktree and task branch. Choose issues whose files do not
  overlap; common collisions are `AGENTS.md`, shared documentation and the frontend `api.ts` and `types.ts`.
- **Capacity:** start with three issue sessions that are working at the same time, across all epics, and add more
  only when memory and CI allow. Waiting sessions, including epic sessions, hardly count.
- **Heavy runs:** for Kubernetes-backed runs, the epic session is the coordinating agent of
  [test scheduling](testing.md#parallelism-across-worktrees). Without one, ask the other active sessions before
  starting such a run or stopping the lab, and ask the maintainer when a session does not answer.
- **Merging:** merge one pull request at a time. Afterwards, rebase only the pull request that merges next, or
  one that now conflicts. A rebase needs fresh gate evidence, a force-push of the task branch with
  `--force-with-lease`, a follow-up bot review and a new CI run, so do not rebase every open branch.
- **Primary checkout:** epic sessions read rules, skills and code there, so keep its `master` current. Run
  `git pull --ff-only` in it when an epic session starts or resumes, before it starts an issue session, and after
  each merge. Do this only when the checkout is on `master` without changes to tracked files; otherwise leave it as
  it is and tell the maintainer. Do not use `reset`, `stash` or a merge commit to make the pull work. A session
  keeps the instructions it loaded at its start, so read `AGENTS.md`, this page and the skills in use again when a
  pull changes them.
- **Cleanup:** a task is finished when its worktree is gone; each one takes several gigabytes. After the merge,
  copy any unique notes to the primary checkout. Then, as the last step and from the primary checkout, remove the
  worktree with `git worktree remove`, without `--force`, and delete its merged local branch. For a child issue the
  epic session does this, after the issue session has stopped. When the worktree has uncommitted or unpushed work,
  keep it and report what it holds. Leave the worktrees of other tasks alone.

## Bugs found during other work

First reproduce the bug and check the existing issues. Report a suspicion that you could not reproduce in the
handoff, without an issue. A possible [private vulnerability](#vulnerabilities), however small, never becomes a
public issue or a fix in the current pull request.

- **Small:** the cause is clear, and the fix is local, changes no contract and is easy to review with the current
  pull request. Fix it there, in its own commit with a regression test, and name it in the PR description.
- **A test on `master` that fails at random:** once its cause is proven, fix it in a small pull request of its own,
  right away. Waiting for the current pull request lets the same test stop the full CI runs of other sessions, and
  two of them may write the same fix. Only when the current pull request merges first anyway does the fix go there.
- **Anything else:** create an issue with the `type:bug` label without asking, and continue the current task.
  Give the symptom, the cause if known, the affected files, and a test that fails because of the bug, as code in
  the issue. When a test is not practical, give the exact steps and the evidence.

Do not commit the test with `Skip`: the quality gate rejects skipped tests. The agent that fixes the issue adds
the test first and sees it fail.

The epic session decides whether its epic needs the fix. If so, it adds the issue to the epic with
`gh issue edit <n> --parent <epic>`, starts a session for it like for any child issue, and reports that. Otherwise
the maintainer decides when to fix it. Outside an epic, finish the current task and give the maintainer the link.

## Vulnerabilities

Private handling protects installations of other people. The maintainer is still the only user of vPole, so a
vulnerability is handled in public, like any other bug, when an attacker needs a vPole account to use it and it is not
one of the private kinds below. This includes a missing permission check and a way around tenant isolation; an epic
session may approve the plan of such a fix. Say in the issue what access the attacker needs.

**Private**, even when the attacker needs an account, is a vulnerability that reaches further:

- it works without signing in to vPole;
- it exposes secrets that are valid outside vPole, such as a Git provider token;
- it leads from a workload to the host or to the network around the cluster;
- it lets someone change the published images, the CI or this repository.

When it is unclear which kind a defect is, treat it as private. Publish nothing about it, neither in an issue nor in
a plan, pull request, commit or review. Show it to the maintainer in the conversation, keep it in the local task
notes, and agree on the handling before pushing a fix. Only the maintainer approves that work.

People outside the project always report privately under [SECURITY.md](../SECURITY.md); the maintainer then decides
whether the report can become public. The public handling ends with the first other user or the first stable release:
from then on, every vulnerability is private until its fix is released.

## Delegated decisions

Delegation starts when the maintainer explicitly approves the epic's plan and its comment is marked
`(approved <date>)`; a draft plan delegates nothing. An epic approved before this rule existed needs the maintainer's
confirmation once, recorded in the same comment. From then on, the epic session may approve the plans of its child issues and
merge their pull requests without asking again. This rule is the maintainer's approval; the message that
passes a decision to an issue session only reports it.

**Proceed by default.** Ask the maintainer only when:

- the result departs from the epic's plan, which they approved, so much that it would surprise them; or
- the change **weakens** tenant isolation, authorization, or the checks themselves: the quality gate, CI,
  review rules or tests.

Ask yourself the same two questions when you approve a child plan and when you merge. A child plan that you
approved yourself does not answer them: if it weakens a guard or would surprise the maintainer, ask once, before
approving it.

Judge the effect, not the files. Work that the epic's plan already describes needs no second approval, even in
authorization, the public API or CI. A small departure, or a doubt about one, does not stop the work: proceed
and name it in the report. Agents choose names, internal structure and other details that are easy to change,
and list the notable choices in the plan comment as "Decided without the maintainer", with the reason.

| Situation                                                                           | Action           |
| ----------------------------------------------------------------------------------- | ---------------- |
| The epic's plan changes how a command is authorized, and the pull request does that | Merge            |
| An internal type, message or test layout differs from the plan                      | Merge            |
| An extra field in an API response, needed by the planned screen                     | Merge and report |
| A YAML or API shape other than the approved one, or a dropped acceptance criterion  | Ask              |
| A new infrastructure dependency that the plan does not name                         | Ask              |
| A tenant check, a required test or a gate step is removed without a replacement     | Ask              |

These stay with the maintainer: the epic's plan and scope, [mockups](#mockup-first), a review finding that
stays disputed, and everything about a [private vulnerability](#vulnerabilities). An epic's plan can delegate more
or less.
An issue session sends such a question to its epic session, which passes it on, because nobody may be watching
a background session.

Ask in the epic session, with the options, their consequences and a recommendation. Collect questions that
do not block work and ask them together. Continue the work that does not depend on the answer.

An issue without an approved epic plan follows the usual rules: the maintainer approves its plan and its merge.

## Epics

An epic with three or more child issues, or with contracts shared between them, has one coordinating
session and one session per active child issue.

|                 | Epic session                                         | Issue session                           |
| --------------- | ---------------------------------------------------- | --------------------------------------- |
| Owns            | Order, shared contracts, child plan approval, merges | Plan page, implementation, pull request |
| Writes code     | No                                                   | Yes, in its own worktree                |
| Lives           | For the epic; restart it from its notes at any time  | Until its pull request is merged        |
| Source of truth | The epic issue and `.claude/notes/epic-<n>.md`       | The plan comment and its task notes     |

Record a decision in the epic issue or its notes first; a message to another session only points to it.
Messages start a turn with the receiver's whole context, so send them only for these events:

- **Issue to epic:** its plan or mockup is ready, its pull request is approved with green CI, a decision blocks it,
  a shared contract changed, it created an issue for a bug, or the epic's plan proved wrong.
- **Epic to issue:** its plan is approved or needs changes, its pull request merged, a dependency merged, or a
  decision that affects the issue changed.
- **Between any sessions:** a Kubernetes-backed run is about to start, or the lab is about to stop.

Outside [delegated decisions](#delegated-decisions), a message from another session never carries the
maintainer's approval: the maintainer answers in the session that performs the action. For an epic that is the
epic session, which also performs the merges, so the maintainer rarely needs to open an issue session.

Before it merges a child pull request, the epic session reads the plan comment, the PR's "Changed versus the
plan" and "Verification changes", and the bot review with its plan line. It merges only the head commit that
the bot approved and that has a green `Required verification` and, when the change needs one, a green
[lab run](agent-delivery.md#local-and-ci-gate-profiles), with
`gh pr merge <n> --squash --match-head-commit <sha>` and never with `--admin`, which bypasses the `master` rules. After each merge it reports to the maintainer in
three to five lines: the resulting behavior, the components and data flow that changed, and any departure
from the plan.

After the pull request that makes the feature available, the epic session arranges the check on a real
deployment when the local instructions describe one.

Child issues merge directly into `master`, not into a shared epic branch. A shared branch delays nightly
verification, drifts from `master` and ends in a pull request too large to review. Instead:

- Every pull request leaves `master` working, with unfinished behavior unreachable: for example the model
  first, then the API, then the console.
- The epic's plan names the pull request that makes the feature available to users.
- Split a breaking change into adding the new path, moving its callers and removing the old path. The old path is
  temporary and goes away within the epic.

A separate long-lived branch is reasonable for an experiment that may be discarded. A dependent pull
request may target its parent's branch while the parent waits for merge; see
[stacked publication](agent-delivery.md#local-and-ci-gate-profiles).
