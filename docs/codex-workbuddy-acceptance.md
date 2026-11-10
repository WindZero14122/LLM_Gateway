# Codex 下游使用 WorkBuddy 验收（0.70.10）

日期：2026-11-10。基线 a34d536 / 0.70.9，任务分支 codex/workbuddy-channel-fix。未修改用户现有 Codex 配置、登录态选择、工作目录或主会话。

## 实际定位

本机 codex-cli 0.157.1 自定义 provider、wire_api=responses，使用独立 CODEX_HOME、只读沙箱、合成工作目录和隔离 HTTP 网关。正式上游为当前已登录国内账号的 glm-5.3-flash。

首个真实请求包含 reasoning={summary:auto}；网关原先要求 effort 必填，返回 422，未发上游。修复为 effort 可选，显式传入时仍要求有效非空字符串。

跨过该校验后，上游返回 11128。Codex CLI 当前身份声明首段与已有 You are Codex 规则不同。仅对已知完整两句身份声明做精确前缀适配，其余约 17 KB 系统提示、安全与权限段、用户内容和工具定义保持原样。适配后相同客户端完整返回 CODEX_WORKBUDDY_OK。

桌面 Codex 已观察到的 text.verbosity 无 format 形状，原转换要求 format 必填。修复为独立解析：format 存在时继续转换格式，verbosity 为 low/medium/high 时映射至 Chat verbosity，非法值仍拒绝。

## 验证

- 新增 16 项回归，Release 全量 2529/2529 通过，0 跳过；保留既有三条 CS8602。
- 真实 CLI 普通回复：exit=0，正文逐字为 CODEX_WORKBUDDY_OK。
- 真实 CLI 原生 get_goal 调用：只读获取无活动目标，实际 function_call_output 为 goal=null；第二个请求回传结果后完整输出 CODEX_WORKBUDDY_TOOL_OK，exit=0。没有创建目标。
- 首次 shell fixture 测试被 Codex 自身沙箱拒绝，不能算文件读取成功；没有放宽或绕过沙箱。get_goal 的 ephemeral 模式只返回不支持提示，随后改为独立 home 内持久测试会话完成正常执行。
- 用真实 CLI 请求附加桌面 verbosity-only 参数，实际 HTTP Responses 非流式和流式均 200，正文逐字为 CODEX_DESKTOP_SHAPE_OK。
- 现有自定义/命名空间工具映射、工具历史和不透明状态保护测试均包含在全量回归；没有新增密文解码或放宽来源校验。

## 边界

CLI 验收中的临时模型名未注册至原生 Codex 元数据目录，CLI 发出 fallback metadata 提示，但模型生成、工具往返和终态均成功。正式目录同步仍沿用网关既有机制。

未切换正在运行的 Codex 桌面主模型，未在桌面真实会话完成截图验收；“桌面形状”是参数对照，不等同桌面现场通过。长会话压缩、custom 工具和子代理的真实上游执行仍待专项验收，不能把通用回归视为它们的现场结果。跨账号/路由密文状态继续按既有规则拒绝。

原始请求、账号副本、测试 CODEX_HOME 和 CLI 输出只存忽略的 artifacts/codex-workbuddy 或隔离 host 目录，不提交或上传。

配置依据：已获取官方 https://developers.openai.com/codex/config-reference/，自定义 provider 使用 Responses。真实请求与本机 CLI 帮助作为具体运行证据。

## 发布状态

完整解决方案 Release 0 错误，仅既有 WMC1506；版本门禁通过 0.70.10 / 0.70.10.0。双架构安装器通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁：x64 67,309,332 字节，ARM64 62,415,908 字节，已保存在主工作区 artifacts。仅构建，未安装或切换现有 Codex 主模型。两份 OpenList 上传均返回工具错误，远端归档未确认，保留本地产物；没有上传校验清单或验收数据。
