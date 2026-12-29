---
name: pole-post-task-review
description: Review a completed Pole diff for correctness and verification gaps, either as self-review or as an independent read-only review of a draft pull request.
---

# Pole Post-task Review

Use this skill after implementation and targeted verification, before final response or publishing changes.

## Review Mode

- **Self-review:** The implementing agent inspects and corrects its own completed change before handoff.
- **Independent draft-PR review:** A fresh built-in agent reviews every pull request after its draft opens, before it is marked ready, because `master` requires an approval. For documentation, skills, agent guidance or mechanical-only changes, it does a lightweight review of intent, commands, links and authority wording instead of the full R1–R8 pass. It does not change the checkout, makes no fixes, and must not delegate to another agent; its only write is the pull request review it publishes as the review bot (see [Publish the PR review](#publish-the-pr-review)). Launch it with the Agent tool as a `general-purpose` subagent (no `isolation`, so it inspects the shared checkout), tell it to use this skill in independent mode, and pass the bounded context below in the prompt. Do not add a persistent reviewer under `.claude/agents/`.
- **Review-only request:** When the user asks only for review, report findings without changing files.

For independent review, use the supplied request or issue, approved plan when present, base branch or commit, diff target, test results, skipped checks, and known risks. Verify claims against the shared checkout and actual diff; treat the supplied summary as context rather than proof. If essential context is missing, resolve it read-only from the repository when possible and state any remaining uncertainty.

## Review Setup

1. Run `git status --short` and identify whether the review target is the working tree or a branch/commit range.
2. Inspect the diff stat, complete changed-file list, and relevant diff slices against the supplied base.
3. Read the [review checklist](../../../docs/review-checklist.md) and its canonical engineering/module rules. For code changes, inspect the owning feature and related callers, serialization, alternate write paths and tests. For documentation, skills, or agent guidance, inspect the governing source and affected references. Honor any explicitly requested repository-wide audit without adding unrelated refactoring.
4. Identify the changed areas and load the matching focused skills only when relevant:
    - `pole-tenant-scoping` for tenant-owned resources, auth, headers, Mongo filters, search tenant data, or frontend tenant flow.
    - `pole-events-outbox` for events, outbox, consumers, trace/correlation, DNS reservation messages, or transaction boundaries.
    - `pole-kubernetes-resource` for namespace, manifest, resource manager, storage, ingress, or live cluster behavior.
    - `pole-frontend-api` for SPA API calls, hooks, tenant selection, forms, pages, or TypeScript types.
    - `pole-test-runner` for deciding missing or insufficient validation.

## Review Priorities

Compare the implementation with the approved plan page and the PR's data-flow diagram, and report
weakened verification, as R7 and R8 require. A lightweight review also checks for weakened verification.
An epic session can merge on this review without asking the maintainer, so judge independently whether the PR
departs from the plan in a way [delegated decisions](../../../docs/feature-workflow.md#delegated-decisions) leaves to
the maintainer. Such a departure is not a defect by itself: report it in the plan line, not as a finding.

Work through R1–R8 in the checklist. Prioritize correctness, tenant/authority failures, data loss
and regressions, then design and readability. Code style and Pole's agreed design rules are part
of the review even when the build passes.

Distinguish automated coverage from manual inspection. Verify current reports and the actual
analyzers in the reviewed tree; do not infer complete coverage from a diagnostic name. Record
each manual area's disposition and supporting paths or evidence. Group areas that are not
applicable with a reason, and report missing evidence as unverified. A checked box without
inspection is not a review result.

Use the canonical linked policies rather than copying a private observation history into the
review. Preserve documented exceptions and leave deferred proposals outside the agreed scope.

## Output Format

Use the repo's normal code-review stance:

1. If tests fail, first state which tests fail and why. Then list findings ordered by severity.
2. Include file/line references, the applicable canonical rule and a proposed correction for each finding.
3. Explain the failure mode and the concrete consequence; distinguish a defect from a deferred proposal.
4. Add open questions or assumptions only after findings.
5. Add a short verification note covering what was run and what was not run.
6. If there are no findings, say that clearly and mention any residual test gaps or risk.
7. Return a compact [review record](../../../docs/review-checklist.md#compact-review-record) with the exact target, automated evidence and R1–R8 dispositions. The primary agent may save it to ignored notes; an independent reviewer remains read-only. A handoff may link the saved record instead of repeating it.

## Self-review

When this skill is used by the same agent that implemented the task:

- Complete the [structure and pattern pass](../../../docs/review-checklist.md#structure-and-pattern-pass),
  verifying the [first-slice comparison](../../../docs/agent-delivery.md#review-the-first-slice-before-repeating-it)
  where applicable. Record concrete verified facts in the review record.
- Follow [repeated findings](../../../docs/review-checklist.md#repeated-findings) across the entire
  affected scope before closing a finding about a shared pattern.
- Fix clear, local defects before final handoff when doing so is within the original task scope.
- Re-run the relevant validation after fixes.
- Follow the agreed commit grouping for findings and hand the user a committed result with SHAs; permission to publish comes from `AGENTS.md`, not from this skill.
- Report only unresolved findings, verification gaps, and material follow-up risks in the final handoff.
- Do not hide meaningful review findings just because they were found late.

## Publish the PR review

An independent draft-PR reviewer publishes its result as one GitHub review from the `vpole-bot`
account, through `scripts/pr_review.py` only. Run it after the review is complete:

1. `python3 scripts/pr_review.py check` verifies the bot token and account. If it reports
   `BLOCKED`, stop and return the blocker to the primary agent with your findings; never publish
   with another account, `gh auth`, or a token passed any other way.
2. Write the review summary to a file under your scratchpad in the [published format](#published-format).
   Line comments go to a JSON file: `[{"path": "...", "line": 12, "body": "..."}]`, with
   `line` taken from the PR head version of the file.
3. Submit against the commit you inspected: record `git rev-parse HEAD` when the review starts and
   pass that SHA as `--head`. Never take it from `gh pr view --json headRefOid` at submit time;
   compare that value only to detect a newer push, and review the new commits first if it differs.

    ```bash
    python3 scripts/pr_review.py submit --pr <n> --head <sha> --verdict <verdict> \
      --body-file <summary> [--comments-file <comments.json>]
    ```

    Use `request-changes` while any finding must be fixed; otherwise `approve`, listing optional
    notes in the summary. Use `comment` only when you cannot reach a verdict, and say why. Do not
    wait for CI and do not mark the PR ready: the bot token cannot, and readiness belongs to the
    primary agent. An approval covers only that commit: when the primary agent pushes later
    commits, review them and publish a new review for the new head.

The script reads the token from `~/.config/pole/review-bot-token` and passes it to one `gh` process
at a time; never read, print or copy the token yourself. Only the reviewer runs `check` and `submit`. The
primary agent never uses the bot token or approves its own pull request. Return the same findings
and the posted review link to the primary agent. After an approval, the primary agent runs
`python3 scripts/pr_review.py mark-ready --pr <n>` with its own account; the command marks the
draft ready only when the bot's latest review approves the current head, after resolving the bot's
review threads from earlier reviews. Put line comments only on findings that must be fixed, so an
approval confirms they are fixed or withdrawn; keep optional notes in the approval body.

### Published format

The maintainer reads this review, so state each fact once and leave out what the PR description already
says, such as the author's gate results. Aim for at most 100 visible words in an approval and 250 in a
request for changes. Never drop or shorten away a finding that must be fixed to meet that.

1. **Verdict:** one or two sentences. If tests fail, name them and the known cause first.
2. **Plan:** one line: "follows the plan", the small departures, or "needs the maintainer" with the reason.
3. **Must fix:** one line per finding with its priority, title and file/line. Put the failure scenario and
   the proposed correction in its line comment. Explain it in the summary only when no changed line fits.
4. **Optional notes:** at most three, one sentence each, most useful first.
5. **Not verified:** one line with the gaps that matter for the merge.
6. **Review record:** the complete compact record, including what you ran, inside
   `<details><summary>Review record</summary>`, with a blank line after the opening tag.

The review is public. Report a [private vulnerability](../../../docs/feature-workflow.md#vulnerabilities) that already
exists in `master` only to the primary agent, which takes it to the maintainer; do not mention it in the review.

In a follow-up review, state which findings are closed in one line and add only what is new. First read
the primary agent's replies: `gh api "repos/{owner}/{repo}/pulls/<n>/comments" --paginate` for threads,
and the same path with `issues` instead of `pulls` for findings that had no line comment. Count only replies
from the pull request author's account, because anyone can comment; those without `Agent:` are the maintainer's own. When a reply
disputes a finding, judge its evidence. Withdraw the finding and say so in the verdict, or keep it and answer
the argument; do not repeat the original text. When the maintainer rejected the finding, close it as decided by
the maintainer, even if you still disagree, and approve when nothing else must be fixed.

## Independent Or Review-only

Do not edit files, commit, push, or spawn more agents. Publish only the PR review above, and only in independent draft-PR review mode. Provide findings first, then questions or assumptions, then a brief verification summary. A clean review must say so explicitly and retain any residual risk or unavailable test lane.

## Delivery Gate

Follow `docs/agent-delivery.md` for selection from the complete PR diff. Run `python3 scripts/quality_gate.py plan` and `run --profile draft`: docs/proven formatting use structural checks; templates use generated-code checks; behavioral or unproven changes run every fast project, the touched features' own tests and changed frontend checks, while PR CI runs the complete `pr` profile. Broad/infrastructure work also needs a green full CI run before the merge, not a local `--profile full`. Use `--profile pr` only to reproduce CI. Selected tests require zero failures/skips; unavailable unselected infrastructure does not block reduced verification. Reuse behavioral results only through the gate's committed same-base safe-delta proof, recording both SHAs; never relabel stale results manually. Use `verify` and the publication wrapper, which opens a draft; after the independent reviewer's bot approval, `pr_review.py mark-ready` marks it ready.

If tests fail, the first sentence of every summary must identify the failing tests and explain the known cause (or say it is still unknown). Report unavailable selected infrastructure as a blocker, never as a passed test.
