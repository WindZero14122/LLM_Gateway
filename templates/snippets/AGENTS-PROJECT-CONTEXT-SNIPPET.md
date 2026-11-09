# Cross-Harness Project Memory Instructions

This repository participates in the LLM Gateway Cross-Harness Project Context system.
All agents (Codex, OpenCode, Claude Code, Cursor, etc.) must follow these rules:

1. **Session Opening & Mandatory Specifications**:
   - At the beginning of any turn, call MCP tool `project_context_open(workspaceId="<WORKSPACE_ID>", clientSessionKey="<SESSION_OR_THREAD_KEY>", harnessName="<HARNESS_NAME>")`.
   - Inspect the returned `requiredDocuments` list.
   - For every document marked `Always` or matching the current phase/files, call `project_document_read(sessionId, documentId)` and adhere to the project specifications before making code edits.
   - Inspect `latestCheckpoint` to understand recent accomplishments, remaining tasks, and open blockers.
   - Search durable project decisions with `project_memory_search(sessionId, query)` when the task may depend on earlier decisions or constraints.

2. **Progress Recording & Checkpoints**:
   - Before completing your turn, call `project_checkpoint_append(sessionId, idempotencyKey, summary, completed, remaining, blockers, nextSteps, changedPaths)`.
   - Record factual achievements and concrete next steps to allow the next agent (in this or another harness) to seamlessly continue without loss of context.
   - Store stable, reusable decisions and project facts with `project_memory_store(sessionId, content, tags)`; never store credentials, transient logs, or duplicated task narration.

3. **Specification Governance**:
   - Do not unilaterally overwrite architecture or development guidelines. If a change to core rules is necessary, call `project_change_propose` with clear justification.
