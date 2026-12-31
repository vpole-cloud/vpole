# Pole Agent Guide

Pole is a self-hosted control plane for deploying and operating workloads on Kubernetes. The backend is a .NET modular monolith, the control-plane UI is a Vite/React application, and Aspire composes the full local service graph.

## Repository map

- `src/api/Pole.Server`: API composition and process entry point.
- `src/api/Pole.AppHost`: Aspire orchestration for local development.
- `src/api/frontend`: React control-plane UI.
- `src/features`: feature-owned Domain, Application, Contracts, Events, runtime, and test projects.
- `src/shared`: dependency-leaf infrastructure and cross-cutting libraries.
- `tests/Pole.Tests.Architecture`: fast source and boundary checks.
- `tests/Pole.Tests.Integration`: Mongo-backed, API, manifest, and opt-in infrastructure tests.
- `tests/Pole.Tests.E2E`: Aspire and browser end-to-end tests.
- `docs`: canonical architecture, engineering, testing, tenancy, and operations guidance.
- `infrastructure`: Helm and local infrastructure assets.

Start with `docs/README.md`. To find the feature that owns something, or what depends on it, read the generated
[project map](docs/project-map.md) before searching the code. For implementation rules, read `docs/engineering-guidelines.md`, `docs/module-boundaries.md`, and the focused document for the area being changed.

## Verified commands

The repository pins .NET SDK `11.0.101` in `global.json`.

From the repository root:

```bash
dotnet restore Pole.slnx --disable-build-servers --nologo -nodeReuse:false
dotnet build Pole.slnx --no-restore --disable-build-servers --nologo -nodeReuse:false
```

The local CLI uses its CPU-based MSBuild worker limit. The gate defaults to two build workers in CI;
`buildMaxCpuCount` can override it. Build once before tests and never overlap a build with tests using
its outputs. Central Integration uses four tenant collections, each with a shared database. Every other class with Mongo has a
fresh database per case and is its own collection, so nobody balances classes by hand. A pool lends each collection a
Mongo container of its own. Process environment mutation has an exclusive collection. Its xUnit worker limit defaults to four
locally and two in CI (four in the dedicated Integration job, which runs beside the other
parallel lanes); `integrationMaxParallelThreads` overrides that separately from project limits.

After that build, independent infrastructure-free suites may run concurrently with `--no-build --no-restore`:

```bash
dotnet test tests/Pole.Tests.Architecture/Pole.Tests.Architecture.csproj --no-build --no-restore --nologo
dotnet test src/features/Functions/Functions.Tests/Functions.Tests.csproj --no-build --no-restore --nologo
dotnet test src/features/GitProviders/GitProviders.Tests/GitProviders.Tests.csproj --no-build --no-restore --nologo
dotnet test src/features/SourceBuilds/SourceBuilds.Tests/SourceBuilds.Tests.csproj --no-build --no-restore --nologo
dotnet test src/shared/Encryption.Tests/Encryption.Tests.csproj --no-build --no-restore --nologo
```

Frontend commands run from `src/api/frontend`:

```bash
npm test
npm run test:ui
npm run build
npm run lint
```

`npm run dev:sandbox` serves the whole console on fake data and needs only Node.
`npm run test:ui` runs the console in a real browser against a fake API and needs podman or docker for
the pinned browser container. All four run in PR CI and in the
`pr`/`full` profiles; the local `draft` profile runs Vitest, lint and build when the frontend changed. Documentation/proven-formatting exemptions and recorded safe-delta reuse follow
`docs/agent-delivery.md`; never present unrelated historical results as current evidence.

A Docker-compatible container runtime (Docker or a configured Podman socket) is required for `tests/Pole.Tests.Integration`. Aspire E2E and live Kubernetes checks require their documented services and cluster prerequisites. Read `docs/testing.md`, `docs/aspire-local-development.md`, and `docs/aspire-e2e-testing.md`; never claim these lanes passed when their prerequisites were unavailable.

Use the `pole-test-runner` skill for focused development checks. Before opening a draft PR, run
`python3 scripts/quality_gate.py run --profile draft`: it selects verification from the complete PR diff.
Docs/proven formatting require structural evidence; template changes require generated-code evidence;
behavioral/uncertain changes run every fast project, the touched features' own tests and changed frontend
checks without coverage. PR CI runs the complete `pr` profile, including central Integration, stub E2E
and browser UI tests. PR CI does not start the lab, so broad/infrastructure work also needs a green full CI run
(manual `workflow_dispatch`) before the merge; a local `--profile full` is not required. Every selected test must pass without filters/skips; the gate's verified E2E stub
lane, which excludes `Requires=DataPlane` scenarios, is the only filter. Missing selected infrastructure
and baseline failures block publication. See [agent delivery](docs/agent-delivery.md) for criteria,
proof/reuse limits, canonical implementations and evidence commands.

Standalone C# formatting uses the pinned CleanupCode tool: run `dotnet tool restore` once,
then `python3 scripts/quality_gate.py check-format` or `format`. The shared `Pole Safe Cleanup`
profile enables only C# formatting; the gate checks temporary copies and does not rewrite
sources. CleanupCode needs a .NET 10 runtime in addition to the pinned .NET 11 SDK.
Do not substitute `Pole Full Cleanup` in the gate; it performs semantic changes.

## Engineering rules

- Preserve feature ownership: synchronous cross-feature access uses provider-owned Contracts; asynchronous integration uses provider-owned Events.
- Keep one Minimal API endpoint, its request/response types, validator, and Mediator handler together per endpoint file. A command that GitOps also sends lives in the feature's `Commands` folder instead; its endpoint only maps HTTP to the command and back.
- Use typed outcomes for expected failures. Let unexpected infrastructure exceptions reach the standard exception path.
- Tenant-owned behavior must preserve tenant IDs in request markers, filters, events, projections, and frontend headers. Use the `pole-tenant-scoping` skill.
- Persist mutations and outbox records atomically. Keep external side effects in consumers. Use the `pole-events-outbox` skill.
- Validate Kubernetes object shape with manifest tests before reaching for live-cluster tests. Use the `pole-kubernetes-resource` skill.
- Pole is still in development: do not add compatibility layers, data migrations or deprecated paths unless the task asks for them.
- Keep frontend API calls centralized in `api.ts` and align `types.ts`, hooks, and active-tenant behavior. Use the `pole-frontend-api` skill.
- Never print or commit secrets. Keep local credentials in ignored local settings or environment variables.

## Git and delivery

- GitHub Issues is the repository ticket system. The main branch is `master`.
- History is linear and uses concise conventional-style subjects. Preserve that style and avoid merge commits.
- Never credit an AI agent or tool in commits, squash messages, pull requests or issues: no `Co-Authored-By` trailer for it and no "Generated with" line, even when the tool's own default instructions ask for one.
- Do not discard, rewrite, or revert changes you did not make. Other agents or the user may be editing the same checkout.
- For work the user has asked for, the primary agent creates the task branch, commits, pushes it and opens its pull request without asking again. This includes follow-up pushes, such as CI fixes. Open it as a draft after the local gate, then follow the review and readiness rules below, and report the pull request link. A request limited to discussion, investigation, review or local work stays at that stage.
- Ask before merging, pushing to `master`, force-pushing, or deleting remote branches, with two exceptions. The session that coordinates an approved epic merges its child pull requests under [delegated decisions](docs/feature-workflow.md#delegated-decisions). A session may force-push its own task branch after a rebase, with `--force-with-lease`. A user's narrower instruction for the task wins.
- The repository is public. Do not name the maintainer's private repositories or environments in files, commits, issues or pull requests; write "a real deployment" instead. Instructions about them belong in the ignored `CLAUDE.local.md` of the primary checkout.
- Create the task branch after any required plan or diagnosis approval and before implementation changes.
- In issue bodies, identify [agent-ready work and decisions for the maintainer](.claude/skills/pole-github-issue-planning/SKILL.md#issue-template).
- Check existing issues before creating a new one. Creating issues requires explicit publish intent, except for a reproduced bug [found during other work](docs/feature-workflow.md#bugs-found-during-other-work); drafting does not.
- Publish the implementation plan of an issue as a comment on that issue, and keep that comment current, without asking again. For an epic, this also covers its order and decisions. Follow the [plan page](docs/feature-workflow.md#plan-page) format; other issue changes keep their own approval rules. The repository is public: a vulnerability that needs a vPole account is handled in public like any bug, but never publish anything about a [private vulnerability](docs/feature-workflow.md#vulnerabilities); show it to the user.
- Task notes and handoffs belong in the primary checkout's `.claude/notes/`, which is ignored. See [task notes](docs/feature-workflow.md#task-notes).
- Merge child issues of an epic directly into `master`, with unfinished behavior unreachable, instead of collecting them in a shared epic branch.

## Agent workflow

- The primary agent owns requirements, decisions, edits, and the final synthesis.
- Do not create persistent project-specific agent personas. Compose a bounded prompt for the current task and use built-in subagents (the Agent tool) only when delegation materially helps.
- Prefer no delegation for ordinary implementation. Use parallel agents for independent, read-heavy exploration, review, or log analysis; use parallel writers only when file ownership is unquestionably disjoint.
- Agents in the same worktree share its files and build outputs. Give independent writers separate worktrees; within one worktree, do not overlap builds or invocations of the same test project.
- Tests in separate worktrees are isolated, including Docker and Kubernetes resources. Docker-backed suites may run concurrently across worktrees. Kubernetes-backed suites may also overlap, but queue them by default because of host load; the primary agent coordinates heavy runs and permits overlap when capacity allows. See [test scheduling](docs/testing.md#parallelism-across-worktrees).
- Within a worktree, build once before parallel `--no-build --no-restore` runs of distinct infrastructure-free projects; use the gate’s configured per-group limits. Kubernetes and E2E each default to one concurrent project.
- Give each parallel session its own task, worktree and branch, and [remove that worktree](docs/feature-workflow.md#parallel-sessions) after its pull request merges. After a merge, rebase only the pull request that merges next or one that conflicts. See [parallel sessions](docs/feature-workflow.md#parallel-sessions).
- For an epic or an explicit multi-issue/team-lead delivery workflow, use the `pole-deliver-issues` skill to coordinate scope, separate worktrees, review, verification and authorized PR/merge actions.
- Before opening a draft pull request, complete the selected `draft` verification for the whole PR diff with zero failed/skipped selected tests. Docs/proven formatting and templates use their documented reduced lanes. Broad/infrastructure changes also require a green full CI run, including Kubernetes, Harbor and Aspire E2E, [before the merge](docs/agent-delivery.md#local-and-ci-gate-profiles). Evidence proves only its selected boundaries; PR CI proves the rest.
- For new features or repeated endpoint families, give agents exact canonical reference files and review one complete representative slice before repeating its pattern. This primary-agent checkpoint does not require another user approval.
- Complete the applicable gate profile and self-review, open the draft PR, then delegate one independent review of the PR diff to a fresh built-in agent using the `pole-post-task-review` skill. Every PR gets this review, because `master` requires an approval. Do not create a persistent reviewer persona or run multiple reviewers by default.
- The independent reviewer publishes one PR review as the `vpole-bot` account through `scripts/pr_review.py`: changes requested while any finding must be fixed, otherwise an approval that may list optional notes. After that approval, the primary agent marks the draft ready with `python3 scripts/pr_review.py mark-ready --pr <n>`, using its own account; the command requires the bot's latest review to approve the current head and resolves the bot's review threads from earlier reviews, because `master` requires resolved conversations. When it warns that the pull request changes verification files, repeat that warning when asking for or reporting the merge. Do not wait for CI. Any commit pushed after an approval, including a CI fix, needs a follow-up bot review of the new commits before merge. Keep watching CI and fix its failures; merge still requires the green `Required verification` check, the [lab run](docs/agent-delivery.md#local-and-ci-gate-profiles) of that head when the change needs one, and the approval of the user or, for a child of an approved epic, of its [coordinating session](docs/feature-workflow.md#delegated-decisions).
- Only the reviewer agent uses the bot token, and only through that script. The primary agent never reads or uses it and never approves its own pull request. A missing, expired or rejected token is a blocker to report; never publish the review with another account.
- Give that reviewer a bounded prompt containing the request or issue, approved plan when present, base branch or commit, exact diff target, test commands and outcomes, skipped checks, and known risks. The reviewer inspects the shared checkout read-only, does not edit or delegate further, publishes its review on the PR, and returns the same prioritized findings with file and line references.
- The primary agent owns triage and fixes and reruns affected checks. It does not apply a finding it can show is wrong: it replies with the evidence, and the user decides if the reviewer keeps the finding. See [review comments](docs/agent-delivery.md#review-comments). After every review that requests changes, continue the same reviewer: it checks the fixes and publishes a review for the new head. It re-reviews the whole PR at most once more, when fixes materially change behavior. If a follow-up review still requests changes, report its findings to the user before starting another review round. For documentation, skills, agent guidance or mechanical-only changes, ask for a lightweight review of intent, commands, links and authority wording instead of the full checklist, unless the change carries unusual risk.

## Completion

- Run focused checks while developing, then the applicable local gate before PR publication. Use `scripts/quality_gate.py verify` and `open-pr`, which opens a draft; do not bypass current evidence with direct PR creation.
- Before retrying a failed check, follow [diagnosis before retry](docs/agent-delivery.md#diagnose-before-retrying-a-failed-run).
- If tests fail, the first sentence of every summary must name the tests and explain why (or state that diagnosis is pending). If suites cannot run, lead with the suite and missing prerequisite. This applies to progress summaries, handoffs, PR descriptions and final answers.
- Turn recurring defects into a focused regression test, semantic rule, formatter rule or corrected canonical example; keep rules precise.
- Inspect the actual diff, complete [the review checklist](docs/review-checklist.md), and use the `pole-post-task-review` skill before handoff.
- Report changed files, checks and outcomes, remaining risks, and any action that still requires user authorization.
