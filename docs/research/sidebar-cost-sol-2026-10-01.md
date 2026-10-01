# 侧栏成本与 GPT-6.1 Sol 兼容验证（2026-10-01）

## 范围与官方资料

- [Codex 模型说明](https://learn.chatgpt.com/docs/models)：模型 ID 为 `gpt-6.1-sol`，账号套餐、工作区设置和客户端发布会影响可用性，不把目录存在等同于推理可用。
- [Codex 更新记录](https://learn.chatgpt.com/docs/changelog)：0.159.1 添加 6.1 Sol 默认目录，0.159.3 是本轮核实的新版客户端标识。
- [DeepSeek 官方价格时段](https://api-docs.deepseek.com/zh-cn/quick_start/pricing/)：北京时间工作日 09:00–12:00、14:00–18:00 为峰段（中国法定节假日除外），其他时段、周末、节假日为谷段。调休周末仍按其明示周末规则处理。
- [国务院办公厅 2026 年放假通知（北京市政府转载）](https://www.beijing.gov.cn/zhengce/zhengcefagui/202511/t20251104_4258873.html)：用于节假日排除。未知年份不推测峰谷或跨年切换，需新通知更新日历。

## 6.1 Sol 真实 A/B

用户授权使用已保存的 OAuth 凭据。在内存中解密同一个未过期的 Codex access token，只发送至原固定官方 HTTPS Codex Responses 端点；禁止重定向、不刷新 token、不写数据库、不使用 SIWC 模型目录凭据推理，不记录响应正文或账号标识。

| 请求版本 | 模型 | HTTP | 文本 | 完成事件 | 结果 |
|---|---|---:|---|---|---|
| 0.156.1 | gpt-6.1-sol | 400 | 无 | 无 | 上游拒绝该模型 |
| 0.159.3 | gpt-6.1-sol | 200 | 有 | response.completed | 成功 |

请求模型、账号、提示词、端点和档位相同，仅调整 `Version` 和相匹配的 User-Agent。此次复现确认旧推理兼容标识是本机故障原因；不是 model slug 错误，也不是需要把 SIWC 目录 token 移入推理。

实现将内置推理与目录版本统一为 0.159.3。高级自定义 profile 仍保留显式覆盖，不静默覆盖用户指定的端点/客户端。修复后从实际运行配置建立 `CodexResponsesExecutor`，调用正式 `CodexOAuthModelTestService`：Text、Streaming、ToolCalling、Vision 全部 Passed。所有探针有截止时间，未更新用户模型能力或生产账本。此验证不等同于已安装版或 Codex 桌面会话验收。

## 成本与配额口径

- 最近 12 小时 `[now-12h, now)` 的全网关数据，SQLite 时间筛选一次读取，未截断为最近 10,000 条。现有账本无项目归属，不把全局成本误标为当前项目成本。
- 排除 RequestId 或 PublicModelId 以 `test-` 开头的记录。总量 = 输入 + 输出，缓存为输入子集，不重复相加。所有已记录上游尝试的消耗均参与，包括竞争池落选尝试。
- 成功率按逻辑请求：`Succeeded` 且 HTTP 2xx；速度复用已知输出 Token / 可测生成时间的加权口径。成本沿用请求价格快照、既有 CNY 换算及部分已知值规则；说明放在 tooltip，无价格/用量不显示假零。
- OpenAI 周期额度复用供应商详情的本地管理端点和已存 quota snapshot，只由服务器解析 OAuth 凭据。前端使用回环 Local API Key，不把上游 OAuth token 搬到侧栏。
- Antigravity 只放“周期限额 · 暂未适配”占位卡。不读取其凭据、不请求其限额端点、不使用示例百分比冒充实际额度。
- 统计/额度/时钟分别 10s/60s/1s，成本页不可见、侧栏隐藏或最小化时停止并取消轮询；恢复时刷新。旧任务不得覆盖新一轮页面状态。

## 验证记录

- 首轮全量回归 742/742，通过统计窗口、诊断排除、race 消耗、峰谷与假期、未知数据、格式顺序、配额解析、Antigravity 不触网及 Codex 兼容回归。
- 最终全量745/745；WinUI Release及自包含安装包构建成功。隔离原生窗口验证宽窄/深浅色、320 DIP布局、空数据、额度圆环、Antigravity占位及切tab暂停；隔离UI不读取生产数据库或发出上游请求，不代替已安装版完整导航验收。
- UI、最终构建、安装器与 Git 交付状态以 `HANDOFF.md` 本版本记录为准。未自动安装或重启生产网关；关机请求已取消。
