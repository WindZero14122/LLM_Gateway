# 跨 Harness 项目记忆方案规范 (Cross-Harness Project Context Specification)

## 1. 架构目标与定位

在多 Agent 协同施工体系中，同一工程项目经常由多个不同的 Harness（如 Codex、OpenCode、Claude Code、Cursor、Windsurf 等）接力或并行开发。传统上，开发规范、项目设计原则与任务记忆通常绑定在特定 Harness 宿主内部（例如某一客户端私有的 SQLite/Markdown/Vector 存储），导致切换 Harness 时容易发生：
1. **规范丢失**：新 Harness 无法及时获知项目的最新开发规范、架构红线和必读文档；
2. **状态脱节**：无法获知上一 Harness 刚才完成了什么、留下了什么阻塞问题、下一个阶段重点聚焦于什么；
3. **工作树与分支分歧**：多工作树（Worktree）或多机环境下缺乏全局项目维度的任务对齐。

本方案在 **LLM Gateway** 网关层建立中央项目上下文服务：
- **网关统一存储**：维护项目（Project）、工作区（Workspace）、工作流（Workstream）、文档索引（Document）、会话（Session）、检查点（Checkpoint）与变更提案（Proposal）；
- **标准 MCP 协议交互**：提供项目上下文、检查点、变更提案以及项目长期记忆工具；
- **项目专用凭据与权限隔离**：支持 `sk-project-` 凭据前缀，自动隔离非本项目的工具权限与数据可见性；
- **工作区安全路径策略**：沿用经过严格门禁的路径判定规则，防止跨目录路径穿越与敏感文件泄露；
- **项目长期记忆**：在 SQLite 中保留项目记忆文本和模型标识向量；由网关通过配置的 Embedding 模型生成向量，MCP 客户端只传文本。

### Quick Start (0.75.6)

Register the workspace roots in the same gateway project, set its default active workstream, and issue project credentials. Enable MCP in the gateway; select the [Harness config template](../templates/harness-configs), set `LLM_GATEWAY_PROJECT_KEY` in the client process, and use this first message:

> First call `project_context_open` with `workspacePath` set to the absolute project root. Follow the returned standards, focus, and workflow.

Pass exactly one of `workspacePath` (an exact, registered root on the gateway host) and `workspaceId`. Omit `clientSessionKey` for a fresh session. If the client's path differs from the gateway's path, pass the registered ID. Client trust and tool approvals still apply.

- `Bootstrap.CoreStandards` contains up to six recent, unarchived `scope=project` memories tagged `development-standard`. It includes IDs and bounded excerpts; the official documents in `RequiredDocuments` still take precedence. The startup lookup does not call Embedding.
- `Bootstrap.Focus` comes from the selected active workstream and its last checkpoint. Selection prefers an explicit ID, then the project default, then an unambiguous workspace or project-wide workstream. `Bootstrap.Workflow` explains documents, checkpoints, and proposals.
- `project_memory_store` defaults to `scope=workspace` as before; `scope=project` saves with null workspace and workstream IDs. `restrictToWorkspace=true` includes this workspace and project-shared items in both search modes. Unfiltered search still covers the full project. No SQLite migration is needed.
- A successful `open` payload is limited to 32 KiB. Optional legacy plan/checkpoint details may be shortened with a warning; mandatory document entries are not silently dropped.
- Sidebar projects are reconciled into project memory through the `inspiration_project_context_links` mapping table. The sidebar project ID is the durable identity; deleting a sidebar project archives its project-context project and keeps a tombstone so a later sync cannot recreate it. The project-memory page creates both sides, the workspace, the default active workstream, and the mapping in one SQLite transaction.

### Desktop and CLI administration

The desktop app exposes **项目记忆** in the navigation pane and a **管理记忆** shortcut in Settings. The page lists project-shared and workspace-scoped records, supports project and workspace filters, content/tag search, creation, and archive, and uses `ProjectMemoryManagementService` from the embedded gateway. It never writes SQLite directly. Choosing **作为开发规范** stores a project-shared memory with the `development-standard` tag, which makes it eligible for the bounded `project_context_open` startup bundle.

For headless administration, the Project Context CLI accepts:

```text
memory list <projectId> [--workspace <workspaceId>] [--query <text>] [--limit <n>]
memory store <projectId> <content> [--scope project|workspace] [--workspace <workspaceId>] [--tags <a,b>]
memory forget <projectId> <memoryId>
```

CLI stores are text-only by design. The gateway generates and records embeddings through the existing configured Embedding model; a missing or failed embedder preserves the text and reports the keyword-search fallback warning.

---

## 2. 核心数据模型与存储体系

数据库表统一前缀 `project_context_*`，由 EF Core 迁移 `202611070025_ProjectContextSchema` 管理：

```
┌────────────────────────────────────────────────────────┐
│                   ContextProject                       │
│ (Id, Name, Revision, DefaultWorkstreamId, IsArchived)  │
└───────────┬────────────────────────────────┬───────────┘
            │ 1:N                            │ 1:N
            ▼                                ▼
┌───────────────────────┐        ┌───────────────────────┐
│   ContextWorkspace    │        │   ContextWorkstream   │
│ (RootPath, MachineId) │        │ (Objective, Phase)    │
└───────────┬───────────┘        └───────────┬───────────┘
            │                                │
            └───────────────┬────────────────┘
                            ▼
                ┌───────────────────────┐
                │    ContextSession     │
                │ (ClientKey, Harness)  │
                └───────────┬───────────┘
                            │
            ┌───────────────┴───────────────┐
            ▼                               ▼
┌───────────────────────┐       ┌───────────────────────┐
│   ContextCheckpoint   │       │    ContextProposal    │
│ (Completed, Remaining)│       │ (ProposedPayloadJson) │
└───────────────────────┘       └───────────────────────┘
```

1. **ContextProject (`project_context_projects`)**：代表一个工程实体，支持单调递增的 Revision。
2. **ContextWorkspace (`project_context_workspaces`)**：记录工作区物理根路径（NormalizedRootPath）与所在机器标识，支持多工作树（Worktree）与不同开发机。
3. **ContextWorkstream (`project_context_workstreams`)**：当前聚焦的任务主线，包含 Objective（目标）、Phase（当前阶段，如 Planning / Execution / Review）、Scope（范围标签）与 AcceptanceCriteria（验收条件）。
4. **ContextDocument (`project_context_documents`)**：项目规范文档索引，支持两种来源（仓库文件 `RepositoryFile` 或网关持久化正文 `GatewayText`），三种读取模式：
   - `Always`：会话开启时必须阅读；
   - `Conditional`：根据当前 Phase、ModuleTags 或 TargetPaths 规则动态触发必读；
   - `Reference`：作为参考文档索引，由 Agent 按需查阅。
5. **ContextTextRevision (`project_context_text_revisions`)**：针对网关原生保存的正文提供不可变哈希版本快照，支持未来向量化与历史回溯。
6. **ContextSession (`project_context_sessions`)**：记录具体 Harness 实例的会话状态与最后活跃时间。
7. **ContextCheckpoint (`project_context_checkpoints`)**：不可变任务交接检查点，记录 Summary、Completed、Remaining、Blockers、NextSteps 与 Git 状态。
8. **ContextProposal (`project_context_proposals`)**：规范与目标修改提案，确保多人或多 Agent 修改规范具有审阅与幂等性保护。
9. **ContextCredential (`project_context_credentials`)**：项目专属凭据（存储 SHA-256 哈希），授权范围如 `context:read`、`context:write`。
10. **ContextEvent (`project_context_events`)**：单调自增游标事件流，支持长连接或轮询感知并发更新。

---

## 3. 标准 MCP 工具定义

从桌面「项目记忆」组生成的新配置使用 `/mcp/project-memory`，旧 `/mcp` 配置仍兼容。客户端使用 `Authorization: Bearer sk-project-...` 鉴权；桌面生成的 JSON / TOML 不绑定工作区。首次调用 project_context_open 时传入已登记的工作区绝对路径或 ID；已导入的旧配置仍可用原工作区请求头。

Codex：在凭据窗口选择「Codex 添加条目 / TOML」。桌面端「设置 → MCP 服务器 → 添加服务器」中的名称、传输方式和 URL 按窗口填写。客户端没有 HTTP 标头输入框时，复制 TOML 到本机 ~/.codex/config.toml，重启 Codex。每个项目的服务器名不同，不要为不同项目复用同一名称。TOML 含密钥，不要提交或分享。

| 工具名 | 用途 | 关键参数 | 返回值 |
|---|---|---|---|
| `project_context_open` | 开启项目会话，获取必读文档与当前焦点 | `workspaceId`, `clientSessionKey`, `workstreamId?`, `phase?`, `moduleTags?` | `sessionId`, `requiredDocuments`, `latestCheckpoint`, `eventCursor` |
| `project_document_read` | 分页读取必读文档或规范正文 | `sessionId`, `documentId`, `pageToken?` | `content`, `isComplete`, `nextPageToken`, `contentSha256` |
| `project_context_changes` | 增量拉取最新事件与文档变更 | `sessionId`, `afterCursor`, `limit` | `events`, `changedDocuments`, `nextCursor` |
| `project_checkpoint_append` | 记录任务交接检查点 | `sessionId`, `idempotencyKey`, `summary`, `completed`, `remaining`, `blockers`, `nextSteps` | `checkpointId`, `eventCursor` |
| `project_change_propose` | 提交开发规范或工作流目标变更提案 | `sessionId`, `idempotencyKey`, `targetKind`, `proposedPayloadJson`, `justification` | `proposalId`, `status` |
| `project_memory_store` | 保存跨会话的项目决定与事实 | `sessionId`, `content`, `tags?` | `memoryId`, `hasVector`, `warning?` |
| `project_memory_search` | 以语义检索项目记忆，向量不可用时按关键词回退 | `sessionId`, `query`, `limit?`, `restrictToWorkspace?` | `searchMode`, ranked results, `warning?` |
| `project_memory_forget` | 归档一条项目记忆 | `sessionId`, `memoryId` | `forgotten` |

---

## 4. 权限隔离与安全策略

1. **凭据识别与过滤**：
   - `McpEndpoint` 拦截进入 `/mcp` 的请求；
   - 若凭据以 `sk-project-` 开头，解析其 SHA-256 哈希并查询 `ContextCredential`；
   - 通过 `ProjectContextMcpAccessFilter` 拦截：
     - 在 `tools/list` 响应中，仅向项目凭据暴露项目上下文工具（屏蔽宿主私有的识图、联网搜索与灵感库工具）；
     - 在 `tools/call` 请求中，阻止项目凭据调用非项目工具；
     - 注入当前请求的 `ContextCredential` 上下文供服务层进行工作区与项目归属鉴权。
2. **工作区边界与路径保护**：
   - 复用 `ProjectPathPolicy` 安全规范，禁止跨根目录访问（如 `..` 穿越）、禁止访问敏感目录（`.git`、`.env`、证书密钥等），限制单文档最大 1 MiB。

---

## 5. 跨 Harness 协作工作流

不同 Harness 协同施工流程如下：

```
[Agent 1: Codex CLI / Desktop]
1. `project_context_open` 确认当前处于 Execution 阶段，必读 AGENTS.md；
2. 读取 AGENTS.md 规范完成功能开发与单元测试；
3. `project_checkpoint_append` 写入完成点："完成了核心模块重构，通过 32 项测试；待进行端到端验证"；
4. 退出会话。

[Agent 2: OpenCode / Cursor / Claude Code]
1. 在同一工程打开新会话，执行 `project_context_open`；
2. 立即在 `latestCheckpoint` 看到 Agent 1 的进展与留存事项；
3. 接续完成端到端验证，更新下一个检查点。
```

---

## 6. 向量记忆范围

- 记忆默认在项目内共享，workspace 过滤可收窄到当前工作区并包含显式标记为项目共享的记忆；不同项目之间不互相检索。
- 每条向量记录绑定供应商模型身份、上游模型 ID 与向量维度，只在同一向量空间内计算余弦相似度。旧版本产生但没有模型标识的向量留存为关键词可检索记录。
- Embedding 由用户在模型选择器的“Agent 长期记忆”设置中指定。未指定时按候选公开 ID 排序后自动选首个可用直连 Embedding 模型。
- 上游调用失败、未配置模型或数据维度不兼容时，保存内容并使用 SQLite 范围内的关键词检索；结果标注实际 `searchMode` 和 fallback warning。
- 内容限制 16 KiB，向量维度限制 8192，检索最多检查项目最新的 2000 条有效记录并返回最多 20 条。MCP 项目凭据按项目权限过滤，并校验调用会话属于该凭据。
- Agent 只应保存稳定、有长期价值的决定、约束、事实和偏好，不保存凭据或临时日志。Embedding 上游会接收原始记忆文本和搜索查询。
