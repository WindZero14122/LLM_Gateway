# Microsoft To Do / Microsoft Graph API 调研（2026-09-23）

## 结论

Microsoft To Do 没有一套独立于 Microsoft Graph 的公开 REST 基址。对外集成应使用 Microsoft Graph v1.0：

```text
https://graph.microsoft.com/v1.0
```

核心资源是 `todoTaskList`（任务列表）、`todoTask`（任务）、`checklistItem`（任务内清单项）和
`linkedResource`（来源应用链接），并支持 delta 增量同步。官方概览见：

- https://learn.microsoft.com/en-us/graph/todo-concept-overview
- https://learn.microsoft.com/en-us/graph/api/resources/todo-overview?view=graph-rest-1.0

## 主要接口

| 能力 | HTTP | 路径（`/me` 适用于当前登录用户） | 常用权限 |
| --- | --- | --- | --- |
| 获取任务列表 | GET | `/me/todo/lists` | `Tasks.Read` |
| 创建任务列表 | POST | `/me/todo/lists` | `Tasks.ReadWrite` |
| 读取列表详情 | GET | `/me/todo/lists/{listId}` | `Tasks.Read` |
| 修改/删除任务列表 | PATCH / DELETE | `/me/todo/lists/{listId}` | `Tasks.ReadWrite` |
| 获取列表中的任务 | GET | `/me/todo/lists/{listId}/tasks` | `Tasks.Read` |
| 创建任务 | POST | `/me/todo/lists/{listId}/tasks` | `Tasks.ReadWrite` |
| 读取任务 | GET | `/me/todo/lists/{listId}/tasks/{taskId}` | `Tasks.Read` |
| 修改任务 | PATCH | `/me/todo/lists/{listId}/tasks/{taskId}` | `Tasks.ReadWrite` |
| 删除任务 | DELETE | `/me/todo/lists/{listId}/tasks/{taskId}` | `Tasks.ReadWrite` |
| 获取清单项 | GET | `/me/todo/lists/{listId}/tasks/{taskId}/checklistItems` | `Tasks.Read` |
| 新增清单项 | POST | `/me/todo/lists/{listId}/tasks/{taskId}/checklistItems` | `Tasks.ReadWrite` |
| 修改/删除清单项 | PATCH / DELETE | 同上 `{checklistItemId}` | `Tasks.ReadWrite` |
| 获取来源链接 | GET | `/me/todo/lists/{listId}/tasks/{taskId}/linkedResources` | `Tasks.Read` |
| 新增来源链接 | POST | `/me/todo/lists/{listId}/tasks/{taskId}/linkedResources` | `Tasks.ReadWrite` |
| 列表增量同步 | GET | `/me/todo/lists/delta` | 按官方端点权限表申请 |
| 任务增量同步 | GET | `/me/todo/lists/{listId}/tasks/delta` | 按官方端点权限表申请 |

列表和任务的基本操作与返回状态码可分别参考官方的 [任务列表接口](https://learn.microsoft.com/en-us/graph/api/resources/todotasklist?view=graph-rest-1.0)、
[任务接口](https://learn.microsoft.com/en-us/graph/api/resources/todotask?view=graph-rest-1.0)、
[创建任务](https://learn.microsoft.com/en-us/graph/api/todotasklist-post-tasks?view=graph-rest-1.0)、
[更新任务](https://learn.microsoft.com/en-us/graph/api/todotask-update?view=graph-rest-1.0) 和
[删除任务](https://learn.microsoft.com/en-us/graph/api/todotask-delete?view=graph-rest-1.0)。

## 任务数据模型

`todoTask` 支持标题、正文、分类、重要性、状态、开始时间、截止时间、提醒时间、是否开启提醒、重复规则、完成时间等字段；状态包括 `notStarted`、`inProgress`、`completed`、`waitingOnOthers` 和 `deferred`。任务还可以挂清单项、附件/扩展和来源链接。来源链接可保存来源应用名、显示名、外部 ID 和网页地址，适合把网关生成的任务与原始会话或工作项关联起来。

官方资源说明：[todoTask](https://learn.microsoft.com/en-us/graph/api/resources/todotask?view=graph-rest-1.0)、
[checklistItem](https://learn.microsoft.com/en-us/graph/api/resources/checklistitem?view=graph-rest-1.0)、
[linkedResource](https://learn.microsoft.com/en-us/graph/api/resources/linkedresource?view=graph-rest-1.0)。

## 权限与 OAuth

- 个人桌面应用优先使用 delegated permission（用户授权），只读申请 `Tasks.Read`，需要创建/修改/删除时申请 `Tasks.ReadWrite`。
- 需要操作用户共享任务时，可评估 `Tasks.Read.Shared` 或 `Tasks.ReadWrite.Shared`。
- 应用权限 `Tasks.Read.All` / `Tasks.ReadWrite.All` 面向组织租户的跨用户场景，通常需要管理员同意，权限范围和风险明显高于单用户 delegated permission。
- 不能只看总权限表：具体 To Do 端点的权限矩阵还会限制 application permission。官方“为当前用户创建、更新或删除任务”的端点页面明确列出部分 application 操作不支持，因此桌面个人场景应使用 `/me` + delegated permission，不要把应用权限当成个人登录的替代品。

权限名称和可用账户类型以官方 [Microsoft Graph permissions reference](https://learn.microsoft.com/en-us/graph/permissions-reference) 为准；每个操作仍应同时核对自己的接口页面。

桌面端登录建议使用 Microsoft Entra OAuth 2.0 authorization code + PKCE，并通过 MSAL 完成授权和令牌缓存。授权端点、token 端点、`redirect_uri` 一致性、`state` 和 `code_verifier` 等要求见官方 [OAuth 2.0 authorization code flow](https://learn.microsoft.com/en-us/entra/identity-platform/v2-oauth2-auth-code-flow)。桌面 public client 不应把 client secret 固化在程序中。

## 增量同步

首次同步可以读取任务列表及每个列表的任务；后续保存服务端返回的 `@odata.nextLink` 和最终 `@odata.deltaLink`，下次直接使用服务端给出的链接继续同步。任务 delta 支持增量的新增、修改和删除；列表 delta 可捕获列表的新增、删除和移除。应按页面要求处理分页，保留 delta token，不要只依赖定时全量轮询。

- [任务列表 delta](https://learn.microsoft.com/en-us/graph/api/todotasklist-delta?view=graph-rest-1.0)
- [任务 delta](https://learn.microsoft.com/en-us/graph/api/todotask-delta?view=graph-rest-1.0)

## 兼容性与限制

1. 官方 To Do 接口页面显示 Global、US Government L4/L5 支持；“由 21Vianet 运营的中国云”在多个 To Do 接口上标记为不支持。部署到中国云环境前必须按实际租户和云实例验证，不能把公共云文档结果直接当成中国云可用。
2. 内置列表（例如默认任务列表、Flagged emails）不能像自定义列表一样随意重命名或删除。
3. 新集成应使用 `todoTask` 资源和 `/todo` 路径，不要基于历史 `baseTask` 接口设计。
4. 官方文档的“最低权限”是逐接口给出的；读取、写入、共享任务、跨用户服务的权限不能混用后凭经验推断。

## PowerShell 最小调用示例

下面示例假设 `$accessToken` 已由 OAuth 登录取得，未包含登录过程：

```powershell
$headers = @{ Authorization = "Bearer $accessToken" }

# 获取当前用户的任务列表
$lists = Invoke-RestMethod `
  -Method Get `
  -Uri 'https://graph.microsoft.com/v1.0/me/todo/lists' `
  -Headers $headers

# 在指定列表中创建任务
$payload = @{
  title      = '来自网关的任务'
  importance = 'normal'
  status     = 'notStarted'
  body       = @{
    content     = '任务正文'
    contentType = 'text'
  }
} | ConvertTo-Json -Depth 5

$task = Invoke-RestMethod `
  -Method Post `
  -Uri "https://graph.microsoft.com/v1.0/me/todo/lists/$listId/tasks" `
  -Headers $headers `
  -ContentType 'application/json' `
  -Body $payload
```

## 对当前 LLM Gateway 的接入建议

如果后续要接入本项目，建议把 Microsoft To Do 作为独立的 OAuth 连接器，而不是复用 OpenAI/Codex OAuth 的 token、scope 或回调协议：

1. 新增 Microsoft 账号连接记录，区分 `provider = MicrosoftToDo`，保存租户类型、账号标识、授权 scope、过期时间和加密后的 refresh token。
2. 使用 MSAL 的 public-client + PKCE 浏览器登录；个人账号和组织账号的 authority 选择应由产品需求决定。
3. 第一阶段只申请 delegated `Tasks.ReadWrite`，支持列出列表、创建任务、更新任务和删除任务；确实需要共享任务时再单独加 shared scope。
4. 第二阶段加入 delta 同步和冲突处理，持久化每个列表的 delta link；不要在网关请求链路里同步阻塞调用 Microsoft Graph。
5. 对中国云单独做能力探测和清晰错误提示；不要把“OAuth 登录成功”误判为“To Do API 一定可用”。

本次仅完成官方资料调研和文档记录，没有使用真实 Microsoft 账号调用 Graph，也没有验证当前租户的权限、云实例或接口可用性。

