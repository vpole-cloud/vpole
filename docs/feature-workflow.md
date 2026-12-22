# Feature workflow

How a feature moves from an approved plan to `master` when several agent sessions work in parallel.
[`AGENTS.md`](../AGENTS.md#git-and-delivery) defines permissions; [agent delivery](agent-delivery.md)
defines verification, review and publication.

## Plan page

Before implementation, write one page that lets the maintainer understand the components and the data
flow without reading the code. Publish it as a comment on the task's GitHub issue: GitHub renders the
diagram, every session can open it, and the reviewer compares the code with it. Then give the
maintainer the link and the open decisions, and wait for approval.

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
- **Never publish a plan or diagnosis that reveals an unfixed vulnerability**, such as a tenant isolation bypass
  or credential exposure, on an issue or in a pull request. Show it to the maintainer in the conversation, keep it
  in the local task notes, and agree on private handling under [SECURITY.md](../SECURITY.md) before pushing a fix.
  When unsure whether a defect is a vulnerability, treat it as one.
- For a bug, the page is the reproduced cause, the fix and the regression test. Add the diagram only when
  the failure crosses features.
- For work without an issue, show the page in the conversation and keep it in the task notes. Creating an
  issue still needs explicit intent to publish.

The pull request description repeats the page as implemented, using the
[PR handoff template](../.claude/skills/pole-deliver-issues/references/templates.md#pr-handoff).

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
- **Capacity:** start with three sessions and add more only when memory allows.
- **Heavy runs:** for Kubernetes-backed runs, the epic session is the coordinating agent of
  [test scheduling](testing.md#parallelism-across-worktrees). Without one, ask the other active sessions before
  starting such a run or stopping the lab, and ask the maintainer when a session does not answer.
- **Merging:** merge one pull request at a time. Afterwards, rebase only the pull request that merges next, or
  one that now conflicts. A rebase needs fresh gate evidence, a force-push that the maintainer approves, a
  follow-up bot review and a new CI run, so do not rebase every open branch.
- **Cleanup:** after the merge, copy any unique notes to the primary checkout, then, as the last
  step and from the primary checkout, remove the session's own worktree with `git worktree remove`, without
  `--force`. Leave other worktrees alone.

## Epics

An epic with three or more child issues, or with contracts shared between them, has one coordinating
session and one session per active child issue.

|                 | Epic session                                                | Issue session                           |
| --------------- | ----------------------------------------------------------- | --------------------------------------- |
| Owns            | Order, shared contracts, cross-issue decisions, merge order | Plan page, implementation, pull request |
| Writes code     | No                                                          | Yes, in its own worktree                |
| Lives           | For the epic; restart it from its notes at any time         | Until its pull request is merged        |
| Source of truth | The epic issue and `.claude/notes/epic-<n>.md`              | The plan comment and its task notes     |

Record a decision in the epic issue or its notes first; a message to another session only points to it.
Messages start a turn with the receiver's whole context, so send them only for these events:

- **Issue to epic:** its pull request merged, a shared contract changed, or the epic's plan proved wrong.
- **Epic to issue:** a dependency merged, or a decision that affects the issue changed.
- **Between any sessions:** a Kubernetes-backed run is about to start, or the lab is about to stop.

A message from another session never carries the maintainer's approval. The maintainer approves a plan,
a force-push or a merge in the session that performs it.

Child issues merge directly into `master`, not into a shared epic branch. A shared branch delays nightly
verification, drifts from `master` and ends in a pull request too large to review. Instead:

- Every pull request leaves `master` working, with unfinished behavior unreachable: for example the model
  first, then the API, then the console.
- The epic's plan names the pull request that makes the feature available to users.
- Split a breaking change into adding the new path, moving its callers and removing the old path.

A separate long-lived branch is reasonable for an experiment that may be discarded. A dependent pull
request may target its parent's branch while the parent waits for merge; see
[stacked publication](agent-delivery.md#local-and-ci-gate-profiles).
