# Cross-Harness Project Context

This repository uses LLM Gateway Project Context as the source of truth for development standards, current focus, and handoff state. Do not rely on harness-private memory.

Starter prompt for every new session:

`Start by calling project_context_open with this repository's absolute workspacePath, then follow Bootstrap before reading or editing files.`

1. Open the project with `project_context_open(workspacePath="<ABSOLUTE_REGISTERED_WORKSPACE_ROOT>")`. `workspaceId` and `clientSessionKey` are optional compatibility inputs; omit them when the gateway can resolve the workspace and generate the session key.
2. Apply `Bootstrap.CoreStandards`, then `Bootstrap.Focus`, then `Bootstrap.Workflow`. Read every applicable `requiredDocuments` item before implementation.
3. Search with `project_memory_search(sessionId, query, restrictToWorkspace=true)` inside a worktree. This returns current-workspace memories plus explicitly project-shared memories.
4. Store a durable startup standard with `project_memory_store(sessionId, content, scope="project", tags=["development-standard"])`. Omit `scope` or use `scope="workspace"` for worktree-local memory. Never store credentials, transient logs, or raw request/response bodies.
5. Before ending a substantial turn, call `project_checkpoint_append` with factual summary, completed, remaining, blockers, nextSteps, and changedPaths. Update a governed objective through `project_change_propose` instead of overwriting it.
