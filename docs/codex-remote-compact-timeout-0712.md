# 0.71.2 Codex remote compact 短超时 504 修复

## 根因

失败追溯码为 `GW-d910e838951c4b2694332b64895dcd05`，对应 Gateway 0.71.1。
诊断记录显示该请求是 portable context 下的 remote compact：

- provider kind：`OpenAiCompatibleApiKey`
- protocol：`ChatCompletions`
- provider timeout：10 秒
- 上游请求：1,598,179 字节、303 条 message、非流式
- 上游 attempt 在约 9,993 ms 被取消，端点随后记录 504 `upstream_timeout`

普通推理与 compact 当时共用同一个供应商超时。compact 需要总结完整会话，10 秒不足以完成该请求。

## 修复

- `UpstreamRequestTimeoutPolicy.ResolveSeconds` 增加 compact 参数。
- compact 的有限超时最低为 300 秒；配置为 `null` 时继续保持不限时，配置大于 300 秒时保留原值。
- 非 compact 请求继续使用原供应商超时，普通交互不会被放宽。
- `ResponsesEndpoint` 通过现有 `isCompactionTurn` 接入该策略，并在诊断中记录实际 `gateway.provider_timeout_seconds`。

## 验证

- 定向策略与 Responses 端点测试：22/22 通过。
- 全量 Release 测试：2620/2620 通过，0 跳过。
- 完整解决方案 Release 构建：0 错误，仅既有 `WMC1506`。
- `eng/Validate-Project.ps1` 通过 `0.71.2 / 0.71.2.0`。

## 安装器

- x64：`LLMGateway-Setup-0.71.2-x64.exe`，67,331,585 字节。
- ARM64：`LLMGateway-Setup-0.71.2-arm64.exe`，62,446,842 字节。
- 两份安装器的 FileVersion 均为 `0.71.2.0`，仅构建、未安装。
- 已上传 OpenList `/天翼家庭盘/WindowsSoftware/LLM Gateway`，远端文件名与大小复核一致；未上传哈希清单。

## 说明

独立的 `codex/acp-api-0720` / 0.72.0 分支不包含本次 compact 超时修复。0.71.2 是本报错所在 0.71.x 线的热修复版本，不应仅凭版本号假定 0.72.0 已包含该改动。
