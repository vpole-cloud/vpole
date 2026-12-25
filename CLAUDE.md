@AGENTS.md

## Claude Code specifics

`AGENTS.md` above is the canonical project guide; this section only maps its tool-neutral wording to Claude Code.

- **Skills** live in `.claude/skills/<name>/SKILL.md`. Invoke them with the Skill tool when the task matches their description; the user can run them as `/<name>` (for example `/feature 123` or `/fix-bug 456`).
- **Built-in agents** means the Agent tool. Use `Explore` for broad read-only searches, `Plan` for architecture planning and `general-purpose` for independent review or bounded implementation. Do not add persistent personas under `.claude/agents/`.
- **Separate worktrees** for writers: use the Agent tool with `isolation: "worktree"`, or `git worktree add`. Run at most three delegated agents at a time, and continue an existing agent with SendMessage when its context is still useful.
- **Task notes** go in the primary checkout's `.claude/notes/`, which is ignored; from a linked worktree, use its absolute path.
- **Parallel sessions**: `claude --worktree <name>` starts a session in its own worktree, and `/rename <issue>-<slug>` names it. Name an epic's coordinating session `epic-<n>-<topic>`, for example `epic-269-console`: the number leads to the issue and the notes, the topic is easier to remember. Sessions on this machine find each other with ListAgents and exchange messages with SendMessage; a message from another session is never the user's approval, except for what the user delegated to an epic session in [delegated decisions](docs/feature-workflow.md#delegated-decisions).
- **Issue sessions of an epic**: the epic session starts each one from the primary checkout with `claude --bg --name <issue>-<slug> --worktree <issue>-<slug> --permission-mode <its own mode> "/feature <issue> <first prompt>"`, or `/fix-bug`. Use the same permission mode in all of them, because a session can hold messages from another mode for the user. Then send SendMessage with `notify_when_idle: true` instead of polling. The user opens any session with `claude agents` or `claude attach <name>`; a permission prompt in a background session waits until the user attaches. After the merge, copy unique notes, then `claude stop <id>` and `claude rm <id>` remove the session and its worktree; its conversation stays available. Never discard unpushed work with it unless the user agrees.
- **Aspire MCP**: `.mcp.json` registers `aspire agent mcp --non-interactive`; `.claude/settings.json` enables it and pre-approves its read-only tools. Personal overrides belong in the ignored `.claude/settings.local.json`.
