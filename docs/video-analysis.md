# 视频分析接口（第一阶段）

内部调用方通过 DI 获取 `VideoAnalysisService`，调用 `AnalyzeAsync(VideoAnalysisRequest, CancellationToken)`。本阶段只接受可用的直连 Gemini OAuth 或 Chat Completions API Key 模型；竞争池、Codex OAuth、其他协议明确拒绝。普通代理的既有路由不受这一内部服务限制影响。

## 设置

主窗口模型选择器的“视频分析设置”支持默认模型、供应商模型的传输格式、音轨实测声明、大小、并发与总超时。设置保存在已有 `app_settings`，没有数据库 schema 迁移：

| 键 | 默认值 / 语义 |
| --- | --- |
| `Video.AnalysisModel` | 未设置；调用方也可显式传公开模型 ID |
| `Video.ModelProfiles` | `{}`；稳定 providerModelId 到 Automatic / GeminiInline / QwenOmni / Generic 的映射 |
| `Video.AudioVerifiedModels` | `[]`；用户在完成真实音轨测试后显式声明的 providerModelId，不等于模型自述或探针结果 |
| `Video.MaxInlineBytes` | 6 MiB；允许下调，所有输入按实际字节限制 |
| `Video.MaxConcurrentRequests` | 1；范围 1–4，覆盖下载和模型执行，忙时返回 429 |
| `Video.TimeoutSeconds` | 120；范围 1–600，覆盖下载、响应头和完整响应体 |

SQLite 单次查询读取完整设置，界面使用事务内比较并保存，拒绝覆盖过期编辑。损坏设置不会静默覆盖：运行时保留上一个快照并标记错误，分析入口拒绝执行，修复配置后重新加载。

## 输入与真实来源

请求含 `ModelPublicId`（可空以使用默认）、`Video`、可选 `MimeType` / `Instruction`、`RequireAudio` 和可选 `SourceId`。

- `Video` 可为视频 Base64 Data URL 或公网 HTTPS URL，不读取本地路径。
- 分析服务首期仅支持可读取 ISO BMFF 元数据的 MP4 / MOV（`video/mp4` / `video/quicktime`）。普通 Chat / Responses 代理的格式范围不因此收窄。其他容器需后续预处理阶段转换。
- 远程素材必须受限下载后内联，两种供应商均如此；最多 3 次 HTTPS 重定向，所有 DNS 结果必须为公网地址，连接固定到已检查的 IP。没有 Content-Length 时同样限制实际读取字节。
- 根据实际源字节计算 `sha256:` 素材标识。调用方提供 `SourceId` 时必须与计算值一致。
- 读取 `mvhd` 时长及轨道 `hdlr`，拒绝无视频轨道、异常结构、非正时长和超过 2 小时的素材。这是容器元数据检查，不是媒体解码或音画真实性验证；不执行 FFmpeg。

Gemini 使用 `inlineData`；Qwen Omni 使用视频 Data URL、文本输出、`reasoning_effort=none` 与 JSON Object 输出。自动识别仅匹配实际供应商和精确模型；显式 profile 可以用于已验证的兼容端点，但不能跨供应商协议误用。

## 结果与失败

结果的 `schema_version` 为 1，包含 summary / segments / warnings，以及由网关计算的 `source_id`、`input_mode=native_video`、`time_basis=source`、`duration_ms`。每段使用整数毫秒 `[start_ms,end_ms)`，最多 128 段，开始时间非递减，结束时间不得超出实际源元数据时长。

上游必须以 `finish_reason=stop` 完成且没有拒绝。缺少或错误的 schema version、未知内容块、拒绝内容块、缺少必填字段、错误类型或越界时间线均拒绝。失败不自动重新上传，已产生的模型用量继续记账。

`audio_track_present` 表示容器声明含音轨，`audio_support_verified` 表示当前模型有用户保存的实测声明，`audio_evidence_present` 表示本次返回非空声音描述或转写。三者分别表示不同证据，不能互相替代。`RequireAudio=true` 时三项均需成立；源无音轨时模型返回声音证据也被拒绝。

模型时间点仍是候选位置，不承诺帧级精度，返回 `timestamps_are_model_estimates` 和 `container_metadata_not_decoder_validation` 警告。正式剪辑之前仍须预处理和局部复核。

详细请求日志只写结构化脱敏副本：遮蔽视频数据、内联媒体及 URL 用户凭据、query、fragment；无法解析的正文省略。原始请求传输保持不变。

## 验证边界

本地集成测试贯通真实 Host、服务、内部执行、代理及临时 SQLite 账本；供应商网络使用本地 stub。设置页通过链接真实对话框源码的独立 WinUI fixture 验证。真实 Gemini Cloud Code Assist 和 Qwen 账号的画面、音轨、顺序及时间定位仍需标准素材实测；本地测试不把它们宣布为已验证。
