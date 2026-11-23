---
name: project-context
description: Load cross-harness project standards, current focus, required documents, and handoff state from LLM Gateway. Use when starting work in this repository, resuming another harness's task, searching durable project memory, or recording a checkpoint and reusable development standard.
---

# Project Context

Use LLM Gateway Project Context as the shared source of truth for repository standards, current focus, and handoff state across Codex, OpenCode, Claude Code, Cursor, and other harnesses. Do not depend on a harness-specific memory feature.

## Overview

This skill turns one startup call into a portable project briefing. It combines project-wide standards, the active objective, recent handoff state, required documents, and a minimal workflow so a new harness can continue work without importing local chat history.

## Start Here

At the start of a new task, call:

```text
project_context_open(workspacePath="<ABSOLUTE_REGISTERED_WORKSPACE_ROOT>", task="<CURRENT_TASK>")
```

- `workspacePath` must be the current workspace's absolute root and must already be registered with the project.
- `workspaceId` is optional for compatibility when the harness cannot provide the current absolute root.
- `clientSessionKey` is optional. Omit it to let the gateway generate a session key; reuse an explicit value only when the harness must preserve a stable key.
- `workstreamId` is optional. Omit it when the gateway can select the current active workstream.

Apply the response in this order:

1. Read `Bootstrap.CoreStandards` and treat it as the current project-wide development baseline.
2. Read `Bootstrap.Focus` for the active objective and latest handoff summary.
3. Follow `Bootstrap.Workflow` as the compact operating checklist for this session.
4. Read every item in `RequiredDocuments`; the gateway has already selected the applicable documents.
5. Search durable memory when prior decisions or constraints may affect the task.

Load `project_document_read` pages until `IsComplete` is true. Do not start implementation before the applicable documents and standards are loaded.

## Standard Workflow

```text
project_context_open(workspacePath=current absolute root)
  -> Bootstrap.CoreStandards
  -> Bootstrap.Focus
  -> Bootstrap.Workflow
  -> project_document_read required documents
  -> project_memory_search for task-specific decisions
  -> implement and verify
  -> project_checkpoint_append
  -> project_memory_store for durable standards only
```

Before ending a substantial turn, append a factual checkpoint with completed work, remaining work, blockers, next steps, and changed paths. The next harness must be able to continue from the checkpoint and the current focus without local conversation history.

## Memory Scope

`project_memory_store` accepts a `scope` value:

- `workspace` is the default. Use it for decisions local to the current worktree or workspace.
- `project` stores project-wide shared memory without requiring the record to stay bound to one workspace. Use it for development standards, architecture constraints, stable cross-workspace decisions, and project-wide focus context.

Startup standards require both project scope and the `development-standard` tag:

```text
project_memory_store(
  sessionId=sessionId,
  content="Durable project-wide development rule or architecture constraint",
  scope="project",
  tags=["development-standard"]
)
```

Only memories written this way are promoted into `Bootstrap.CoreStandards`. Keep each item concise and specific so startup context remains small.

Use `project_memory_search` with `restrictToWorkspace=true` when searching from a worktree. This includes:

- memories bound to the current workspace;
- explicitly project-scoped shared memories, including startup standards.

Records created before explicit scopes remain searchable through the gateway's compatibility behavior. Omitting `scope` on new writes keeps the existing workspace-scoped behavior.

Store stable decisions, constraints, verified facts, and preferences. Never store credentials, tokens, transient logs, raw request or response bodies, or duplicated task narration.

## Tool Reference

### `project_context_open`

Parameters:

- `workspacePath`: Absolute registered workspace root. Prefer this for a new or default harness.
- `workspaceId`: Optional registered workspace ID for compatibility.
- `clientSessionKey`: Optional session key; the gateway generates one when omitted.
- `workstreamId`: Optional explicit workstream.
- `task`, `phase`, `moduleTags`, `targetPaths`, `harnessName`: Optional task-selection hints.

Returns the session identity, workspace/project metadata, workstream selection, required documents, latest checkpoint, Git state, event cursor, warnings, and the startup `Bootstrap` object:

- `Bootstrap.CoreStandards`: Concise project-wide standards promoted from `scope=project` memories tagged `development-standard`.
- `Bootstrap.Focus`: Current active objective and recent handoff state.
- `Bootstrap.Workflow`: Minimal instructions for starting, updating focus, and capturing durable standards.

If `Ready` is false, present `AvailableWorkstreams` to the user and reopen with the chosen `workstreamId`.

### `project_document_read`

Parameters: `sessionId`, `documentId`, optional `pageToken`.

Returns one page at a time. Continue until `isComplete` is true and honor the returned content hash and revision.

### `project_memory_search`

Parameters: `sessionId`, `query`, optional `limit` (default 10), `minScore` (default 0), and `restrictToWorkspace`.

Use `restrictToWorkspace=true` inside a worktree to search current-workspace plus project-shared memories. Use `false` only when the task intentionally needs the full project memory set.

Returns the actual `searchMode`, ranked results, tags, and an optional fallback warning. Vector search falls back to keyword search when embeddings are unavailable.

### `project_memory_store`

Parameters: `sessionId`, `content` (maximum 16 KiB UTF-8), optional `scope`, and up to 32 `tags` of at most 64 characters each.

Use `scope="workspace"` or omit `scope` for local memory. Use `scope="project"` for shared standards and constraints. Add `development-standard` only to concise rules that should appear in every new harness's startup package.

### `project_checkpoint_append`

Parameters: `sessionId`, `idempotencyKey`, `summary`, and optional `completed`, `remaining`, `blockers`, `nextSteps`, and `changedPaths`.

Checkpoints are immutable. Keep them factual, short, and sufficient for another harness to resume without reading the prior conversation.

### `project_change_propose`

Use this instead of unilaterally changing governed documents or workstream objectives.

Parameters: `sessionId`, `idempotencyKey`, `targetKind`, `proposedPayloadJson`, `justification`, `expectedRevision`, and optional `targetId`.

### `project_context_changes`

Parameters: `sessionId`, `afterCursor`, and optional `limit`.

Use before a long-running continuation or when another harness may be editing the same project.

### `project_memory_forget`

Parameters: `sessionId`, `memoryId`.

This archives memory within the authenticated project. It does not delete data from another project.

## Rules

- Prefer one `project_context_open` call over a user-managed checklist of startup searches.
- Treat `Bootstrap` as derived orientation, not a replacement for applicable required documents.
- Keep project-wide standards concise; one memory should express one durable rule or constraint.
- Preserve project scope for knowledge that must survive worktree changes.
- Do not promote temporary task state into `Bootstrap.CoreStandards`.
- Do not claim completion from checkpoint text alone; verify the current files, tests, and external state.
