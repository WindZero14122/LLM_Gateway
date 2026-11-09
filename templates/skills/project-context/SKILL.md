---
name: project-context
description: Access cross-harness project context, development specifications, and progress checkpoints from LLM Gateway. Use at the start of any task in this project to load mandatory documents, verify current workstream focus, and append handoff checkpoints before finishing.
---

# Project Context Skill (Cross-Harness Memory)

This skill connects the active coding agent (Codex, OpenCode, Claude Code, Cursor, etc.) to the centralized project context maintained by LLM Gateway. It ensures development specifications, required guidelines, and task progression are shared across all harnesses without binding memory to a specific agent harness.

## When to Use

1. **Task Initialization**: At the beginning of any development, bugfix, or refactoring task in this repository.
2. **Context Synchronization**: When you need to read required project specifications, design rules, or current workstream objectives.
3. **Task Completion & Handoff**: Whenever you complete a milestone, step, or turn, before ending work, to record what was done and what remains.
4. **Specification Proposals**: When code changes necessitate updating project documents or workstream goals.
5. **Long-term Memory**: Search for relevant durable project decisions and store new stable decisions, constraints, and discoveries that will help future sessions.

## Standard Lifecycle

```
[Start Task]
     │
     ▼
1. Call `project_context_open(workspaceId, clientSessionKey, ...)`
     │
     ▼
2. Read Required Documents with `project_document_read(sessionId, documentId)`
     │
     ▼
3. Review `latestCheckpoint` & current `workstream` focus
     │
     ▼
3a. Search relevant prior decisions with `project_memory_search(sessionId, query)`
     │
     ▼
[Execute Task & Verify with Tests/Build]
     │
     ▼
4. (Optional) Check for concurrent updates with `project_context_changes(sessionId, afterCursor)`
     │
     ▼
5. Record progress with `project_checkpoint_append(sessionId, idempotencyKey, summary, completed, remaining, blockers, nextSteps, changedPaths)`
     │
     ▼
[End Turn]
```

## Tool Reference

The following tools are provided by the `llm-gateway-project` MCP server:

### 1. `project_context_open`
Opens a project session for the active workspace.
- **Parameters**:
  - `workspaceId`: Workspace ID assigned during registration (or discoverable via CLI/env).
  - `clientSessionKey`: Unique identifier for the agent session (e.g. conversation ID, turn UUID, or harness process ID).
  - `workstreamId` (optional): Explicit workstream ID if the workspace contains multiple active workstreams.
  - `task` (optional): Brief description of the task being attempted.
  - `phase` (optional): Current development phase (e.g., `Planning`, `Execution`, `Review`).
  - `moduleTags` (optional): List of relevant module tags (e.g. `["auth", "server"]`).
  - `targetPaths` (optional): Key file paths you plan to inspect or modify.
  - `harnessName` (optional): Name of the active harness (e.g. `codex`, `opencode`, `claude-code`).
- **Returns**: `sessionId`, `projectName`, `workstream`, `requiredDocuments` (list of mandatory documents), `latestCheckpoint`, `eventCursor`.

### 2. `project_document_read`
Reads the content of a required or reference document.
- **Parameters**:
  - `sessionId`: Session ID returned by `project_context_open`.
  - `documentId`: ID of the document from `requiredDocuments`.
  - `pageToken` (optional): Token for paginated reads if the document exceeds the single-page budget.
- **Returns**: Document content, total bytes, SHA-256, and whether the document is complete.

### 3. `project_context_changes`
Polls for document or workstream changes made by other agents since the last event cursor.
- **Parameters**:
  - `sessionId`: Active session ID.
  - `afterCursor`: Last observed event cursor.
  - `limit`: Max events to return (default 50).
- **Returns**: List of events, updated documents, and new cursor.

### 4. `project_checkpoint_append`
Appends an immutable structured checkpoint for handoff and progress tracking.
- **Parameters**:
  - `sessionId`: Active session ID.
  - `idempotencyKey`: Unique string (UUID or hash) to prevent duplicate appends.
  - `summary`: One or two sentences describing current status and achievements.
  - `completed`: Array of completed items in this turn.
  - `remaining`: Array of outstanding items.
  - `blockers`: Array of current blockers or impediments.
  - `nextSteps`: Array of recommended next actions for the next turn/agent.
  - `changedPaths`: List of files modified or created.

### 5. `project_change_propose`
Proposes an update to project specifications or workstream objective.
- **Parameters**:
  - `sessionId`: Active session ID.
  - `idempotencyKey`: Unique idempotency key.
  - `targetKind`: 1 = Document, 2 = Workstream, 3 = Project.
  - `targetId`: ID of the document or workstream being updated.
  - `expectedRevision`: Revision number currently observed.
  - `proposedPayloadJson`: JSON string containing proposed changes.
  - `justification`: Reason for the proposed change.

### 6. `project_memory_search`
Searches long-term project memories by semantic similarity, with keyword fallback when the Embedding model is unavailable.
- **Parameters**: `sessionId`, natural-language `query`, optional `limit` (default 10), `minScore` (default 0), and `restrictToWorkspace` (default false; project memories are shared across workspaces).
- **Returns**: `searchMode`, ranked memory text, score, tags, and an optional fallback warning.

### 7. `project_memory_store`
Stores durable project knowledge. The gateway generates the embedding using the configured Embedding model; agents send text only.
- **Parameters**: `sessionId`, `content` (maximum 16 KiB UTF-8), and optional `tags`.
- **Returns**: Memory ID, whether vector indexing succeeded, and an optional warning. The memory remains searchable by keywords when vector generation fails.

### 8. `project_memory_forget`
Archives a memory within the authenticated project.
- **Parameters**: `sessionId`, `memoryId`.
- **Returns**: Whether the memory was archived.

Store durable decisions, stable preferences, verified project facts, and constraints. Do not store credentials, tokens, transient logs, or duplicated task narration. Changing the configured Embedding model keeps old memories; only matching model identities share a vector space, while keyword search can still find older items.
