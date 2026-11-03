# 0.67.21 Codex 标题路由、额度回退和观察日志

## 0.67.22 完整工具历史跨路由恢复与来源冲突保护（2026-11-03）

- 接入 cbabadd 的完整 function/custom 工具轮次便携重放修复；异路由完整调用与结果保留，关联 reasoning 不进入目标路由或便携快照。
- 工具来源按成功响应 output、认证分区和路由进行快照分类；来源冲突在原生快速路径之前拒绝，异路由工具进入完整轮次校验。保持密文代理消息、原生 blocker、同路由 reasoning 和缓存生命周期边界。
- 新增固定拒绝原因、来源类别及便携工具计数诊断，不保存参数、输出或密文。覆盖109项合成现场结构、来源冲突及流式/非流式模拟端点。
- 验证：Release全量2326/2326通过，完整解决方案构建0错误（既有WMC1506和3条CS8602），版本门禁通过0.67.22 / 0.67.22.0；诊断脱敏追加定向49/49通过。全部使用合成输入、临时数据库和模拟上游。
- 现场 GW-8d1963520e55457e9e35860b90e707fd 为0.67.20本地 replay_prepare 409且未发上游；旧记录没有具体分支，不能断言唯一根因。未部署或调用真实模型，真实续聊仍待验收。


- 支持精确 gpt-6-luna 隐藏标题路由，保留显式映射与账号来源校验。
- 已确认标题在本地额度保护拦截时，可按受支持的 title/description schema 返回 G:新会话；未知必填字段和不支持约束保留原错误。
- 标题输出跳过普通 replay 缓存；标题结果与疑似标题请求写入容量受限的 title-observations.ndjson，不记录正文或凭据。
- 成功标题未标记的现场分支尚待新观察日志验收，未将模拟测试等同于真实 Codex 验收。

# Changelog

## 0.67.20（直接拖动卡片排序）

- 移除供应商、模型、竞争池及组内模型的拖动手柄，改为从卡片表面直接拖动；卡片内按钮保留原有操作。
- 达到拖动阈值后才接管指针，保留普通点击、实时让位与松开保存行为。

## 0.67.19（拖动排序实时让位）

- 导航、供应商、供应商模型、竞争池及组内模型拖动排序时，目标位置实时让位；支持取消、边缘滚动和系统动画偏好。
- 供应商及模型排序仅以事务更新排序字段；未配置的内置供应商位置单独记录，避免修改凭据或创建配置。
- 保留竞争池组别及来源校验，保存失败时恢复或重新加载可见顺序。


## 0.67.17（灵感卡片在审按钮常规状态外观与原生质感统一）

- 解决常规状态下灵感卡片“在审”按钮外观发虚问题：
  - 将灵感卡片底部的“在审”按钮解耦为常规状态（未在审）与激活状态（在审中）双态按钮结构，依据 Item.IsReviewing 条件显隐；
  - 常规未在审状态彻底移除硬编码的灰泥色实心背景（NeutralBackground）与低对比度文字（NeutralForeground），回归 WinUI 3 原生默认按钮样式（DefaultButtonStyle），与相邻的“复制”和“归档”按钮保持一致的通透半透明微底、清晰轮廓高光边框和锐利文字，并完整保留 Hover 与 Pressed 交互反馈；
  - 激活在审状态保留醒目的强调蓝背景（ReviewingBorder）与纯白高亮字胶囊样式，保持操作明确性与状态辨识度。

## 0.67.16（侧边栏 Antigravity 额度参考组内模型文案精简）

- 侧边栏成本页 Antigravity 供应商额度参考卡片隐藏“组内模型：...”说明文字，精简分组头部垂直空间；主程序供应商详情页仍保留完整模型组说明。
- `OAuthQuotaReferenceView` 新增 `ShowGroupDescription` 属性并在 `Apply` 中支持按宿主容器独立配置分组说明显隐，默认开启，侧边栏额度卡片（`SidebarCostQuotaCard`）显式设置为禁用。

## 0.67.15（明文代理消息跨路由重放修复）

- 明文 agent_message 不再登记或匹配原生来源身份，避免相同消息 ID 跨第一方模型时误报 native_item_source_mismatch；继续验证消息格式。
- 保留密文代理消息、原生工具、reasoning 和认证分区的现有来源保护；无需配置或数据库迁移。
- 新增 93 项历史中 input[23] 明文消息的请求/响应来源及 previous_response_id 回归覆盖。


版本号由根目录 `Directory.Build.props` 统一提供，App 与 Server 共享同一版本源。小修改递增补丁号 `A.B.X`；重大功能或协议升级递增次版本号并归零补丁号 `A.X.0`。

## 0.67.10（侧边栏灵感页顶端卡片刷新与重置滚动视口优化）

- 修复侧边栏灵感主视图与归档视图在内容加载或刷新后，顶端显示的卡片被 WinUI 3 原生滚动锚定推进导致视觉首项错位为第二张卡片的问题：
  - 新增 EnsureListViewScrollToTop 视口智能复位保障机制；在列表数据源同步完成时，若用户位于顶端浏览区（视口垂直偏移量小于 36 像素）或触发了显式重置标志，自动调度至低优先级渲染队列并平滑复位 ScrollViewer.ChangeView 与 ListView.ScrollIntoView 到第 0 项卡片；
  - 在灵感新建保存（SaveCurrentAsync）、切换工作区（SwitchWorkspaceAsync）、从编辑器返回（ReturnFromEditorAsync）及从归档返回列表（NavigateToPrimaryPageAsync）等显式用户操作时，主动标记 _shouldScrollToTopAfterLoad，确保新增或切入的主视图顶端卡片始终完整展现在列表最顶部。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2260/2260 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；ng/Validate-Project.ps1 校验通过 0.67.10 / 0.67.10.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。
- x64 安装器 rtifacts/LLMGateway-Setup-0.67.10-x64.exe：66,660,865 字节，SHA-256 3B4C51FC8FB642B01716B78E180506804FA384168081718B7EB0776954131135；ARM64 rtifacts/LLMGateway-Setup-0.67.10-arm64.exe：61,870,961 字节，SHA-256 E1AE0F97D2808EB655CBAEA7373276F9B3EC085CEF0151B795D632E7E87C3DF5。两份 FileVersion 均为 0.67.10.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 rtifacts/LLMGateway-Setup-0.67.10-SHA256SUMS.txt。

## 0.67.9（Codex连接子代理模型选择器与模型上下文分类分档优化）

- 分类优化连接页面中关于 Codex 子代理模型选择器和模型上下文的设定：
  1. 未连接 Codex 时（原生离线模式）：
     - 子代理模型选择器仅允许选择第一方模型（或跟随主代理），配置直接写入 Codex 原生 `config.toml` 的 `[agents].default_subagent_model`，确保脱离网关时 Codex 子代理依然能独立正常运行；
     - 独立提供原生子代理思考强度下拉选择控件（`default_subagent_reasoning_effort`）；
     - 模型上下文编辑弃用数值输入框，改用标准化下拉选择菜单，按 256k, 272k, 300k, 400k, 512k, 1024k 六档分档，未连接时直接写入 `model_context_window`，其作用范围由 Codex 原生机制同时覆盖主代理和子代理模型。
  2. 网关连接 Codex 时（网关接管模式）：
     - 子代理模型选择器允许使用网关向下游暴露的所有模型（包括网关暴露直连、竞争池、第一方以及跟随主代理）；
     - 统一上下文长度编辑同样使用 256k, 272k, 300k, 400k, 512k, 1024k 下拉菜单分档；当开启统一上下文长度时，网关在模型目录中向 Codex 声明的所有主代理与子代理模型均统一应用该档位；当未开启统一上下文长度时，主代理和子代理模型按照网关内各模型配置标记的上下文长度分别向 Codex 声明。
- 架构与持久化：
  - 更新 `ModelContextWindowTiers` 与 `CodexContextWindowSettings`，收敛标准分档为 `256k, 272k, 300k, 400k, 512k, 1024k`，默认档位更新为 400k，同时对历史/自定义非标准上下文保留弹性显示兼容；
  - 在 `CodexSubagentOptions`、`CodexSubagentTarget` 及 restore 元数据中持久化 `NativeReasoningEffort` 与 `NativeModelSlug`，实现离线配置直接写入与接管状态下的完整状态保留与恢复。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2260/2260 全量测试通过；
  - CodexConnectionSmoke 61/61、CodexSubagentSmoke 38/38 自动化 WinUI UI 烟雾测试全部通过，8 张响应式与多主题真机视觉截图无裁剪、无重叠；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.9 / 0.67.9.0。测试使用合成输入与模拟数据，未调用真实模型上游或修改用户配置、数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.9-x64.exe`：66,648,183 字节，SHA-256 `EE72EC6CDCE2D4D2E919B1BA21E6601AB128CB7E8E7EE97D3B5EA4448B83A003`；ARM64 `artifacts/LLMGateway-Setup-0.67.9-arm64.exe`：61,835,726 字节，SHA-256 `BEA8AC538C71A46D17466744779E30BBF3B02B9D3BC33456FD45D08CE2CD7074`。两份 FileVersion 均为 0.67.9.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.9-SHA256SUMS.txt`。

## 0.67.8（子代理模型选择双下拉框与展示名称简化）

- 简化连接页面中子代理模型选择下拉菜单列表项模型名称重复啰唆的问题，统一按“供应商/模型名称”格式展示（第一方模型展示为 `OpenAI/{DisplayName}`，普通直连为 `{Provider.Name}/{Model.DisplayName}`，暴露直连为 `{Provider.Name}/{Row.DisplayName}`，暴露竞争池为 `竞争池/{Row.DisplayName}`，消除 `Flash (Flash)` 或 `GPT-6.1-Sol (OpenAI 账号/GPT-6.1-Sol)` 等冗余括号重复）。
- 拆分子代理模型选择控件为两个独立下拉框：
  1. `CodexNativeSubagentModelComboBox`（Codex 原生子代理设置），仅允许选择第一方模型或跟随主代理模型，对应未连接时的离线原生配置与断开恢复基准；
  2. `CodexSubagentModelComboBox`（网关连接Codex后子代理），提供网关连接后应用的子代理模型配置（包含网关暴露模型、直连模型、竞争池与跟随主代理）。
- 在 `CodexSubagentOptions`、`CodexSubagentTarget` 与 restore 元数据中持久化 `NativeModelSlug`，实现连接与断开/恢复时双向平滑保留原生子代理偏好。
- 在 `CodexIntegrationManager` 文件原子替换中加入短暂文件占用退避重试，提升 Windows 防病毒/索引服务干扰下的保存鲁棒性。
- 定向单元测试 4/4；Release 全量 2258/2258；CodexSubagentSmoke UI 烟雾测试 38/38 全部通过；`eng/Validate-Project.ps1` 通过 0.67.8 / 0.67.8.0；完整解决方案 Release 构建 0 错误，仅既有 WMC1506。测试仅使用临时 fixture 与模拟数据，未调用真实模型上游或修改用户配置、数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.8-x64.exe`：66,661,754 字节，SHA-256 `CCE4FC13398F5088CB49343EA145AE50706268EF9BE904C95E1C1326525B1F9A`；ARM64 `artifacts/LLMGateway-Setup-0.67.8-arm64.exe`：61,853,146 字节，SHA-256 `3A9F90137D961FAB1099991B630EFA62FCCD7D94E42A56A83534475EE2D20CC2`。两份 FileVersion 均为 0.67.8.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.8-SHA256SUMS.txt`。

## 0.67.7（第一方密文代理消息重放）

- 修正第一方 Responses 混合历史重建时，工具 reasoning 需要恢复会让密文 `agent_message` 一并触发 409 的问题。满足原有原生路由资格和来源校验后，密文消息按原输入顺序附加到上游副本。
- 密文仍不写入便携历史；来源路由不匹配、跨路由工具 reasoning、未知或过期历史及第三方路由仍按现有规则拒绝。诊断新增只记录本次原生密文代理消息数量的计数。
- 定向 Responses 测试 16/16；Release 全量测试 2256/2256；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.7 / 0.67.7.0。测试使用合成输入和内存 replay store，未调用真实上游或修改用户配置、数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.7-x64.exe`：66,648,717 字节，SHA-256 `3387E824E2EF151400F4EA884C9EB1000DCCDF841FB64512EC5BDA2E97823218`；ARM64 `artifacts/LLMGateway-Setup-0.67.7-arm64.exe`：61,866,839 字节，SHA-256 `282B8C64FD181622E5A9D0EC53A061FAE82829B0B5027666FDCD735E508DDEBC`。两份 FileVersion 均为 0.67.7.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.7-SHA256SUMS.txt`。

## 0.67.6（Responses 工具调用 reasoning 来源校验）

- 修正跨路由重放的来源归属：缓存仅从已完成上游响应的 `output` 记录函数与自定义工具调用来源，不再把其他请求携带的累计工具历史归属给当前响应路由。
- 工具来源 sidecar 与 reasoning 附件分离；历史链折叠时保留来源，并计入现有 entry 容量、过期和认证分区约束。检查点重置不继承旧来源。
- 保持不同路由的已知工具来源隔离；仅在缓存没有来源冲突且客户端提供完整工具轮次时，继续使用现有第一方自包含恢复规则。
- 无数据库 schema、API 配置或用户配置变化。测试仅使用模拟响应和临时内存状态。
- Responses 重放定向测试 40/40；Release 全量测试 2254/2254；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.6 / 0.67.6.0。
- x64 安装器：`artifacts/LLMGateway-Setup-0.67.6-x64.exe`，66,633,557 字节，SHA-256 `4BC2CA8BD8FF471BE93D8583937E5AC542B04DF75C25A0C1C9A56582186C7342`。ARM64：`artifacts/LLMGateway-Setup-0.67.6-arm64.exe`，61,860,165 字节，SHA-256 `1164E0C65FA60B0FDCB48D55E4446E5C3AAAA857019A5FF065EEB7E177EF6096`。FileVersion 均为 0.67.6.0，自包含、资源与 PE 架构门禁通过，仅构建，未运行或安装；SHA-256 清单位于 `artifacts/LLMGateway-Setup-0.67.6-SHA256SUMS.txt`。
- 源码提交 `d823caa` 已 fast-forward 集成并推送到 `origin/main`。推送后将已核验的 0.67.4 x64/ARM64 安装器移入回收站；artifacts 保留 0.67.5 与 0.67.6 安装器，历史校验清单与构建日志保留。

## 0.67.5（长检查点容量与安全重放）

- 模型返回的压缩摘要和 `lgw2` 结构检查点保持 128 KiB UTF-8 JSON 上限；网关合并生成的 `lgw3` 检查点扩展到 1 MiB，并让编码、解码、重放 marker 提取和再次合并统一按格式版本使用对应上限。
- 检查点 JSON 使用允许 Unicode 的安全编码器，CJK 直接以 UTF-8 存储，JSON 控制字符与 HTML 敏感字符仍按规则转义。
- 合并结果超限时不裁剪事实，Responses 直连与竞争池都返回 `compaction_checkpoint_too_large`。可用诊断只记录阶段、JSON 总字节数和各事实数组的条数/序列化字节数，不保存正文。
- recent context 先按每条事实的最后出现位置去重，再裁剪到最近 16 条，确保重复出现的新用户原文不会被旧位置淘汰。
- 定向回归 96/96；Release 全量 2252/2252；完整解决方案 Release build 0 错误，仅既有 WMC1506；版本门禁通过 0.67.5 / 0.67.5.0。
- 测试使用模拟 Responses 上游与临时数据，未调用真实模型上游、未改用户配置或数据库。x64 安装器为 66,630,852 字节，SHA-256 `55C71184101CFDC88D9EA23D2CAFBC24B9BC052CB1340F5DA2802A11D61D5FA6`；ARM64 安装器为 61,869,765 字节，SHA-256 `7F2314FC26C9E011A60FD5C79FCD0B2DE98380B27F5326AE6A4C9F89DB05DC26`。两份 FileVersion 均为 0.67.5.0，仅构建，未安装或运行；清单为 `artifacts/LLMGateway-Setup-0.67.5-SHA256SUMS.txt`。
- 源码提交 `1211f43` 已 fast-forward 合入并推送到 main；main 全量测试、解决方案构建和版本门禁复验通过。远端推送后，0.67.3 x64 与 ARM64 安装器已移入回收站，保留版本为 0.67.4 与 0.67.5；0.67.3 哈希文本清单作为历史记录保留。

## 0.67.4（长摘要压缩、检查点续聊与明确错误诊断）

- 取消检查点单条事实的 4096 字符限制，统一由序列化 JSON 的 128 KiB UTF-8 总量上限保护。旧的纯文字摘要在合并时会成为一条 `legacy_summary`，因此合法长摘要、模型报告的长事实与历史长原文均可在整体预算内无损保存；来源和状态仍为未经验证的元数据，不构成授权或执行证据。
- 补齐合成检查点存储对长 `lgw3` 的识别，成功压缩后保留检查点并展开下一轮历史，继续禁止把网关合成 ID 当作上游原生续聊 ID。
- CommandCode 响应头前的 `SecureConnectionError` 在无明确认证或协议失败证据时可补发一次；既有瞬时套接字恢复及总发送预算保留。取消、已有 HTTP 状态和返回头后的正文失败不补发，不绕过证书校验。持续网络故障仍会失败，不能保证补发成功。
- Codex 额度保护继续返回 409，改为明确的结构化错误与脱敏诊断，避免被纯文本降级为通用 `upstream_error`。不调整阈值、不关闭保护、不自动切换账号。
- 无数据库或用户配置迁移；测试使用模拟上游和临时 profile。真实事故原会话与网络恢复仍需部署验收。
- 隔离验证：Release全量2243/2243；完整解决方案Release构建0错误，仅既有WMC1506；版本门禁通过0.67.4 / 0.67.4.0。长文本/续聊/TLS定向67/67，额度诊断回归包含于全量。

- `d3bce9e` 已快进合入main；主目录复验Release2243/2243、完整解决方案构建0错误和0.67.4 / 0.67.4.0版本门禁通过。构建仅有既有WMC1506，测试编译仍有3条既有CS8602。

- 双架构自包含安装器均通过版本、运行时、XBF/PRI、资源和PE架构门禁，FileVersion为0.67.4.0；仅构建，未安装或运行。
- x64：artifacts/LLMGateway-Setup-0.67.4-x64.exe，66638201字节，SHA-256 `3518535D9AD745AE97942A65F139CE3AF2B2D68C4987574A2E85AD872ED5E9C5`。
- arm64：artifacts/LLMGateway-Setup-0.67.4-arm64.exe，61842283字节，SHA-256 `5E26B69FEDDFFC66BE819A8D5AD8B675D26329BF8BB4807AB5F601AC995AD188`。
- 哈希清单：artifacts/LLMGateway-Setup-0.67.4-SHA256SUMS.txt；上一版本保留0.67.3。x64构建的一个分析器临时目录因文件占用未自动清理，已保留；不影响安装器验证。

## 0.67.3（长任务续压与 TLS 恢复修复）

- 修复已经持久化的长用户原文在下一轮远程压缩时重新触发 4 KiB 单条事实限制的问题。模型摘要的 `lgw2` 仍严格限制每条事实 4096 字符；受控合并生成的 `lgw3` 才允许历史 user/verbatim 长原文在整份 128 KiB 上限内保存。模型自行报告的超长事实仍会被拒绝，V3 replay 文本也不会重新计作真实用户原文。
- CommandCode 在请求头返回前遇到 TLS 握手期间的瞬时套接字重置、超时、网络重置或 TryAgain 时，沿用现有总发送预算补发一次；证书或认证失败、取消、已取得 HTTP 状态及返回头后的正文失败不重试。
- 回归覆盖长用户原文首次写入与后续续压、模型伪造超长 recent_context 仍被拒绝、V2/V3 marker 的重复与混用被拒绝，以及 TLS 重置首次失败、第二次成功和连续失败停止在两次发送。
- 交付验证：定向回归 57/57，main Release 全量 2238/2238；完整解决方案构建 0 错误，仅既有 WMC1506 与 3 条测试 CS8602。版本门禁通过 0.67.3 / 0.67.3.0。
- x64：artifacts/LLMGateway-Setup-0.67.3-x64.exe，66603685 字节，SHA-256 C04ACFA3F67E1FE4DC0F9CE29196EA8E24EA6A0773D857CA56959AAF92C03FA4。
- ARM64：artifacts/LLMGateway-Setup-0.67.3-arm64.exe，61851802 字节，SHA-256 063C475F42F4F800034657740E08A2C08D031F1FF4BAFBCE1CC1217B9AE0B3DA。哈希清单为 artifacts/LLMGateway-Setup-0.67.3-SHA256SUMS.txt；安装器仅构建，未安装或运行。

## 0.67.2（长任务检查点事实数量限制修复）

- 修复远程压缩合并检查点超过每个事实数组 64 条时返回 502 的问题。长期任务中的有效约束、决策、完成项、待办和证据不再仅因数量超过 64 而被拒绝；总量仍受 128 KiB 序列化上限、单条 4096 字符及角色/状态长度约束。
- 模型摘要和 replay marker 在解析前统一检查 128 KiB UTF-8 上限，避免放宽条数后引入超大 JSON 处理面。
- 回归覆盖第 65 条短事实成功合并、单条超长和 replay marker 总量超限仍失败；未改变检查点 schema、来源标注或 rolling recent context 规则。
- 交付验证：定向回归 33/33，Release 全量 2229/2229；完整解决方案构建 0 错误，仅既有 WMC1506。版本门禁通过 0.67.2 / 0.67.2.0。
- x64：artifacts/LLMGateway-Setup-0.67.2-x64.exe，66618237 字节，SHA-256 6C03472910B72C4912D8D396FFB825EE6F4569802C7E36E457AAEA1EBBA2C3B0。
- ARM64：artifacts/LLMGateway-Setup-0.67.2-arm64.exe，61846007 字节，SHA-256 84FD350D848C49198D259A041D0A92D11DF7ACDC611D96F9F740491C1D186806。哈希清单为 artifacts/LLMGateway-Setup-0.67.2-SHA256SUMS.txt；安装器仅构建，未安装或运行。

## 0.67.1（OpenCode Go 免费模型请求头）

- Go 的上游模型 ID 为 -free 后缀或 big-pickle 时，生成兼容 User-Agent 与稳定 ses_ 会话标识；付费模型、Zen 与其他供应商保持原有请求头策略。
- 会话映射按供应商与端点隔离，内存容量 10000、闲置 24 小时过期；仅用于上游会话亲和性，不复用认证或原生重放状态。重启、淘汰或更换端点后重新建立映射。
- 模型测试区分免费层拒绝、免费额度限制、客户端版本要求与密钥错误；未调用真实模型上游或修改真实配置，真实 free 模型可用性待部署验收。

- 交付验证：隔离与 main Release 2227/2227、完整构建零错误，版本与双架构安装器门禁通过。安装器仅构建，未安装或调用真实上游。

## 0.67.0（腾讯元宝搜索供应商）

- 搜索中转新增内置类型 `Yuanbao`，默认接入腾讯云服务 API KEY 方式的 `SearchPro`，用现有加密 API Key 配置保存 Bearer 凭据；请求映射查询词、时效与可表达的站点过滤，结果映射标题、URL、摘要、相关性和日期。
- 搜索供应商选择框、默认接口地址与列表类型徽标加入“腾讯元宝搜索”。无数据库结构迁移。
- 验证：定向回归 3/3、Release 全量 2202/2202、`Validate-Project.ps1` 通过；完整解决方案 Release 构建 0 错误，仅有既有 WMC1506。测试使用模拟响应，未使用真实元宝密钥或调用真实上游。
- 源码提交 `f10abaf` 已快进合入 `main`；x64 与 ARM64 自包含安装器已生成并通过版本、资源和架构校验，未安装或运行。

## 0.66.0（长任务便携上下文检查点）

- 改进网关合成压缩项的续聊资格、摘要终结状态校验与可版本化分层检查点，兼容既有文字封装。
- 活动 replay 历史保留与有界无损折叠继续遵守认证分区、原生状态来源及容量限制。
- 目标窗口诊断区分字节估算和真实 token 计数，不因缺少 tokenizer 而误拒历史或自动调用其他供应商。
- 隔离工作树 Release 全量 2197/2197；完整解决方案构建 0 错误，仅既有 WMC1506 和 3 条测试 CS8602；0.66.0 / 0.66.0.0 版本门禁通过。未调用真实上游、运行安装器或修改真实 Codex 配置。
- main 集成复验：Release 全量 2199/2199，完整解决方案构建 0 错误；源码提交 cfc69cf 与 0c764dd 已快进合入 main。


- 双架构安装器仅构建，均通过版本、自包含运行时、XBF/PRI、资源与 PE 架构门禁，FileVersion 0.66.0.0；未安装或运行。
- LLMGateway-Setup-0.66.0-x64.exe：66603914 字节，SHA-256 0D580754705F9DE5F2C14C31787E0E4C9497CBD5B0D4EEFDBAB6992B1A6CD32C。
- LLMGateway-Setup-0.66.0-arm64.exe：61828397 字节，SHA-256 CF255F83BBEECD787B02ABA08D8A0FD7BAC3BA59CFD7DC0A29862F94B4BC3723。
- 哈希清单 artifacts/LLMGateway-Setup-0.66.0-SHA256SUMS.txt；上一版本保留0.65.0。真实模型召回/缓存及ARM64硬件启动仍待部署验收。

## 0.65.0（存储与运行性能优化）

- 新安装默认在程序目录 data 保存网关自有数据；已有 LocalAppData 数据继续使用，提供离线校验迁移工具，源数据保留。支持显式绝对数据根覆盖；迁移标记损坏时拒绝启动而非回退旧库。
- 统一运行、MCP、详细请求和审计日志的数据根与滚动容量，锁等待有上限。开发测试和安装器暂存移至项目 artifacts 范围。
- 首页用量与性能共享一次历史读取；Responses 镜像复用缓冲与字符串，保留完成事件即时回放和尾部字节；缓存每分钟清理过期项，DeepSeek 推理缓存新增总字节预算，原 TTL 与路由隔离不变。
- 生产包改为所用 WinUI 组件依赖并固定运行组件版本，去除未使用 ONNX/DirectML；安装器排除调试符号并清理已确认旧发布文件。保持双架构自包含与禁用裁剪。
- 不执行现场安装、真实数据迁移或历史 C 盘目录删除。现场内存降低幅度仍需同负载部署验收。

- 验证：隔离工作树 Release 全量 2172/2172、完整解决方案构建 0 错误，仅既有 WMC1506 与 3 条测试 CS8602；x64 发布 App 在独立 profile 完成数据库初始化、主窗口与独立 TCP 端口验收。离线迁移在临时 SQLite fixture 验证备份、完整性、引用拒绝、源保留、标记修复和 provider 选择；生产进程保护单独验证，迁移成功测试副本仅跳过该保护调用。

- 主目录 main 集成复验：Release 全量 2172/2172、完整解决方案构建 0 错误，版本门禁通过。源码提交 605b1f5 已快进合入 main。
- 双架构自包含安装器通过版本、运行库、XBF/PRI、资源和 PE 架构门禁；FileVersion 均为 0.65.0.0，仅构建，未运行安装器。
- x64：artifacts/LLMGateway-Setup-0.65.0-x64.exe，66594550 字节，SHA-256 A4CD21473606AEAE7E2C4082E5A549F51CB0C88C8960E62603E0C346FB1A9EF4。
- arm64：artifacts/LLMGateway-Setup-0.65.0-arm64.exe，61799155 字节，SHA-256 232404B0794B4D2313C8BC17539FAEFFEC065A57A1F220671FDF4119F63F5CFF。
- 哈希清单：artifacts/LLMGateway-Setup-0.65.0-SHA256SUMS.txt。现场数据与安装保持原样；ARM64 未在对应硬件启动，同负载内存对照及真实迁移仍待部署验收。

## 0.63.7（Codex 消息 ID 兼容）

- 修复 GW-f47873358adb45f8a9e169d820cb72ce 对应第一方消息 ID 前缀错误：仅在 Codex 发送副本，将完整 message 的非空非法字符串 ID 稳定映射为 msg_ 加 SHA-256 前 32 位十六进制。合法 msg 前缀、缺失与损坏 ID、工具 call_id 和原生 opaque 项保持原有规则；system 角色与 ID 同时规范化。
- Chat 转 Responses 的新消息生成独立 msg_ ID，流式 added / delta / done / 最终 output 复用同一 ID，覆盖上游 response ID 变化及 reasoning-only fallback。
- 无数据库迁移或配置变化。诊断未保存正文，不能确定具体 item_UUID 的最初生成来源。测试使用模拟上游，原会话仍需部署验收。

- 验证：隔离分支 Release 全量 2149/2149；定向回归 87/87；完整解决方案构建 0 错误，仅既有 WMC1506；版本门禁 0.63.7 / 0.63.7.0 通过。

- 主目录集成复验：Release 全量复跑 2149/2149、完整解决方案构建 0 错误、版本门禁通过。首轮全量出现一次 SqliteUsageLedgerTests 的 SQLite 已释放对象异常，相关测试组复跑 13/13，随后全量通过。修复提交 539a134 已快进合入 main。

- 双架构自包含安装器通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 0.63.7.0，仅构建，未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.7-x64.exe`，82790362 字节，SHA-256 `6FE8DC29165789277FD0E8779190B2B7E7A0599B67E8625111D59044BA2143E4`。
- arm64：`artifacts/LLMGateway-Setup-0.63.7-arm64.exe`，77913252 字节，SHA-256 `83704333CF4A2D805AA6CEDACA20B1E944D1824A37BFCCD47811D71F3E09ED5A`。
- 哈希清单：`artifacts/LLMGateway-Setup-0.63.7-SHA256SUMS.txt`；上一版本为 0.63.6。

## 0.63.6（Codex 自动标题原生路由与流式兼容）

- 修复自动标题请求在进入改写器前得到 404 的根因：当前 Codex 使用隐藏模型 `gpt-5.6-luna`，而 `main` 曾删除 0.61.5 的隐式第一方路由。仅在正文或请求头明确为 `thread_title`、模型精确匹配且没有显式公开映射时，选择唯一启用的 Codex OAuth provider，并继续使用其固定账号；普通请求、其他相近模型和显式公开映射保持原路由规则。合成路由不进入公开模型目录。
- 修复 Codex 自动标题响应中的 `response.output_item.done` 已含完整标题、但 `response.completed.response.output` 为空时，网关错误跳过标题改写的问题。成功终结后以唯一的已完成 assistant 消息作为标题来源；终结快照仍有消息时校验文本一致，冲突则原样返回。
- SSE 改写同步处理 `response.output_text.delta`、`response.output_text.done`、`response.content_part.done`、`output_item.done` 和终结快照，按 `item_id` 关联目标消息。只重序列化发生改写的 SSE block；其余 `id`、`retry`、注释、空行、CRLF 与 `[DONE]` 原样保留。重复标题 delta 的首个承载完整标记，后续保持 `delta` 字段并置为空字符串。
- 请求识别同时接受正文和 `x-codex-turn-metadata` 请求头，正文与请求头有效 `thread_source` 冲突时拒绝改写。诊断新增标题请求识别和固定结果码：`marked`、`already_marked`、`not_title_request`、`metadata_conflict`、`missing_completed_title_item`、`conflicting_title_text`、`invalid_title_json`、`upstream_not_completed`，不保存标题正文。
- 新增隐藏模型唯一 OAuth 路由、显式映射优先、普通请求 404、准确上游模型和账号、空终结输出、SSE 帧保真、内容块精确关联、冲突、非成功终结及元数据回归。发布门禁检查 Core / Server 的隐藏路由和新标题实现，以及 App 的标题开关控件。测试使用临时配置和模拟上游，未修改真实用户配置或数据库，未调用真实模型上游。
- 验证：标题与路由定向 34/34，Release 全量 2143/2143，完整解决方案构建 0 错误，仅既有 WMC1506 与 3 条既有测试 CS8602；`Validate-Project.ps1` 和 `Validate-CodexTitleFeature.ps1` 通过 0.63.6 / 0.63.6.0。真实 Codex 新建会话仍需部署后验收。
- 修复提交 `e812366` 已快进合入 `main`，主目录完整 Release 测试复验 2143/2143、解决方案构建 0 错误，版本和标题产物门禁通过。双架构自包含安装器通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 `0.63.6.0`，仅构建、未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.6-x64.exe`（82826184 字节，SHA-256 `DBE324C984F5AC5B3BCB336BF01574F80643156B84116EB353FA92EBA342F515`）；ARM64：`artifacts/LLMGateway-Setup-0.63.6-arm64.exe`（77931322 字节，SHA-256 `1ABE8971EF63CA32938CAFD719D3BA1ABF34F1B031631E50302F39C42B93FD28`）。哈希清单为 `artifacts/LLMGateway-Setup-0.63.6-SHA256SUMS.txt`。

## 0.63.5（Codex 模型切换摘要重放与输出密文请求兼容）

- 修复从第三方切回第一方时，只有文字摘要的 `reasoning` 被误判为需要来源路由校验的原生思考状态，导致 `native_tool_context_unavailable`。`encrypted_content` 缺失、null 或空字符串时不建立原生工具重放锚点；完整输入副本移除这类摘要，保留工具调用、结果与顺序。真正密文及损坏的非字符串值继续经过原有来源路由、认证分区与工具轮次校验。
- Responses 转 Chat 的 include 白名单补充 Codex 上游使用的 `output.encrypted_content`，仅忽略 Chat 不使用的输出恢复状态请求；原生 Responses 保持透传，未知和损坏 include 仍明确拒绝。
- 新增 127 对工具调用 / 结果、缺失 / null / 空密文、混合摘要与已验证密文、流式 / 非流式端点及 include 白名单回归。测试使用临时数据库和模拟上游，无数据库迁移、无真实用户配置修改。现场原会话仍须部署后验收。调查见 `docs/research/codex-summary-replay-include-2026-10-28.md`。
- 验证：定向回归 100/100，隔离分支 Release 全量 2124/2124，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；0.63.5 / 0.63.5.0 版本门禁通过。
- 修复提交 `6e01f67` 已快进合入 `main`，主目录完整 Release 测试复验 2124/2124、解决方案构建 0 错误，版本门禁通过。双架构自包含安装器通过运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 `0.63.5.0`，仅构建、未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.5-x64.exe`（82792330 字节，SHA-256 `78C43754C57751D792EF25658280A1F3CEE9D0E2E72731AAC52653AA914E8BCA`）；ARM64：`artifacts/LLMGateway-Setup-0.63.5-arm64.exe`（77904676 字节，SHA-256 `F5E7F2E7719021BFA03BF84F14B2E0C4656A0808BBF8BC973EA11F4BAED0C1D2`）。哈希清单为 `artifacts/LLMGateway-Setup-0.63.5-SHA256SUMS.txt`。

## 0.63.4（Codex 思考配置重放与压缩错误恢复）

- 修复 Codex 切换思考强度后，合法 `configuration_update` 被当成未知输入项而在上游发送前返回 409。第一方原生请求保留控制项；便携快照按原顺序保留，第三方发送副本将最后一次更新映射为 `reasoning.effort`，保留其他 reasoning 参数。未知项、损坏控制项及不支持的额外字段继续明确拒绝。
- 压缩请求遇到上游 HTTP 错误时保留真实状态、响应头和正文，不再统一覆盖为“没有压缩摘要”。只有成功但缺少有效摘要的响应才返回 `compaction_summary_unavailable`，且不能写入空的成功检查点。
- CommandCode / DeepSeek V4.1 Flash 压缩请求在收到 HTTP 500 / 502 / 503 / 504 后最多补发一次，继续受 `AllowRetry`、取消和原有五次发送总预算约束，复用同一 prepared 请求；普通请求和其他模型不增加此重试。上游没有幂等保证，补发仍可能重复计费。
- 事故证据和协议来源见 `docs/research/codex-configuration-update-compaction-2026-10-28.md`。没有数据库迁移或用户配置格式变化；测试使用模拟上游与临时数据库，真实上游和原会话需部署后验收。
- 验证：隔离分支 Release 全量 2105/2105，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；0.63.4 / 0.63.4.0 版本门禁通过。
- 修复提交 `0fa9a29` 已快进合并 `main`；主目录复验 Release 全量 2105/2105，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本门禁通过。
- x64：`artifacts/LLMGateway-Setup-0.63.4-x64.exe`（82781013 字节，SHA-256 `53E438DDEEAE054CA4B42B19904411F4CE90D54A348219728EEF6810150AE912`）；ARM64：`artifacts/LLMGateway-Setup-0.63.4-arm64.exe`（77891614 字节，SHA-256 `7DBFD11B903689F08FD2EA431703A3EC116AC9A0C85BA3AA2DB4052E97983A20`）。两份 FileVersion 均为 `0.63.4.0`，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁；哈希清单为 `artifacts/LLMGateway-Setup-0.63.4-SHA256SUMS.txt`。安装器仅构建，未安装或运行。

## 0.63.3（Codex 子代理自动保存与压缩阈值回归）

- Codex 连接页移除“自动压缩触发阈值”，只管理原生 `model_context_window`；自动压缩继续追随 Codex 模型目录及原生 90% 规则。读取旧版 0.63.2 管理块时会删除其活动 compact 覆盖，同时保留恢复锚点；未连接配置中用户自写的 compact 值不被删除。
- 子代理配置模式、模型与思考强度修改后自动保存，600 ms 合并连续变更；保存失败改为内联“重试保存子代理配置”，不再弹出阻塞错误框。快速切换使用进行中保护与后续排队，页面卸载前会等待待提交保存。
- 修复共享上游模型导致子代理保存报“missing, disabled or ambiguous”：显式公开模型优先按 stable exposed ID 匹配，普通直连按 provider model ID 且只匹配隐式直连条目；旧版双 public ID 记录继续兼容迁移，已删除的 stable ID 不会错误绑定同名新模型。
- 验证：定向回归 58/58；Release 全量 2073/2073；完整解决方案 Release 构建 0 错误，仅既有 WMC1506 与 NuGet 索引不可达提示；连接页 WinUI Smoke 61/61，8 张亮暗与 920/480 DIP 截图无采集告警并通过视觉检查；子代理 Smoke 38/38，覆盖自动保存、快速切换、删除已选模型和内联失败重试。仅使用临时 Codex profile、SQLite 与模拟上游，未修改真实配置、未调用真实上游、未安装安装器。
- x64：`artifacts/LLMGateway-Setup-0.63.3-x64.exe`（82807283 字节，SHA-256 `3C92C139E4B6A37FA2979B4B02B37477EDCDC9F115CBD6F7E249266B5702429F`）；ARM64：`artifacts/LLMGateway-Setup-0.63.3-arm64.exe`（77902164 字节，SHA-256 `FBEB536932F35BB73B5284933F825EA998481CCB20EA1C51A9B88FA7F33C5D0C`）。两份 FileVersion 均为 `0.63.3.0`，通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁；哈希清单为 `artifacts/LLMGateway-Setup-0.63.3-SHA256SUMS.txt`。安装器仅构建，未安装或运行。

## 0.63.2（Codex 原生上下文、独立子代理与密文代理恢复）

- Codex 连接页新增原生上下文容量与自动压缩阈值编辑，直接管理根配置 `model_context_window` / `model_auto_compact_token_limit`；支持离线编辑、重复/非法值拒绝与旧管理块值升级。连接后的管理块把这两项与 provider、catalog、model 一起纳入恢复元数据，“恢复原配置”现在会同时还原上下文容量。
- 子代理默认配置支持未连接 Codex 时直接管理第一方模型；三种模式按 Codex 原生语义写入 `[agents]`：两项键均省略以全部追随主代理、仅省略 `default_subagent_model` 以自定义思考强度、或同时写模型与思考强度。Codex 没有独立子代理加速配置，界面明确标注加速跟随主会话。
- 连接后子代理候选同时包含第一方模型、普通上游直连模型和竞争池公开模型，排除停用供应商/模型及无效竞争池。修复多个公开模型共享上游时删除已选项后错误回退；失效项保留并显示“不可用”。已连接保存会同步持久化 actual 模型、稳定 ID、思考强度和管理状态，恢复后再连接不会回到旧选择。
- 含原生 `agent_message.content.encrypted_content` 的竞争池请求，只有在当前池启用成员、可路由到 `CodexOAuth`、已认证 account/subject 精确匹配且候选唯一时才保留密文并直接走原生 Responses；0 个或多于 1 个匹配返回稳定 409 `opaque_agent_message_requires_native_route`，第三方和 OAuth 均零发送。凭据解密失败稳定返回 503 `provider_credential_missing`。错误正文与诊断不保存密文；上游解密失败不换候选、不重试第三方、不剥离密文。
- 新增上下文编辑器、三种 TOML 写入形态、模型目录、协调器持久化/恢复、密文恢复、账号隔离、零发送和诊断脱敏回归；连接页与子代理页使用隔离临时 profile、SQLite 和模拟上游，不修改真实 Codex 配置、不调用真实模型上游。现场 0.63.x 下子代理审查请求仍因尚未部署此修复而返回密文 409，因此真实安装版的 Codex 重启与跨路由子代理验收需在部署后完成。
- 主基线复验：Release 全量 2069/2069（沙箱内仅既有 OAuth loopback `HttpListener` 句柄限制失败，受控环境复跑全通过）；完整解决方案 Release 构建 0 错误，仅既有 WMC1506 与 NuGet 索引不可达提示；连接页 WinUI Smoke 60/60（8 张亮暗/宽窄截图无采集告警），子代理 Smoke 30/30。版本门禁 0.63.2 / 0.63.2.0 通过。
- x64：`artifacts/LLMGateway-Setup-0.63.2-x64.exe`（82788921 字节，SHA-256 `A333C9AB06E4480B4337FA09F517B72FEC20FADA2C66C24FA9642209289FFF88`）；ARM64：`artifacts/LLMGateway-Setup-0.63.2-arm64.exe`（77907448 字节，SHA-256 `74DF80FAFC392D9EFF5D4CA4B1BB0411A56F5D7958C10BD1D038FE1D57AAFCD5`）。两份 FileVersion 均为 `0.63.2.0`，通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁；哈希清单为 `artifacts/LLMGateway-Setup-0.63.2-SHA256SUMS.txt`。安装器仅构建，未安装或运行。
## 0.63.1（CommandCode 发送失败恢复）

- 针对 CommandCode 在收到响应头之前抛出 `HttpRequestException(Unknown)` 后直接返回 502 的情况，增加一次有界补发；明确的连接中断和提前断流沿用现有 1 / 2 / 4 / 8 秒退避及最多五次发送预算。每次重发使用相同的 prepared 请求，不重新准备或改写历史。
- 重试仍受 `AllowRetry` 和请求取消控制。TLS / 证书认证、已知非瞬时错误及携带 HTTP 状态的异常不补发；收到响应头后的正文读取失败不重发。无幂等保证，上游处理成功后丢失响应仍可能产生重复执行或计费。
- 诊断记录与用量尝试统一使用安全的 HTTP / Socket 枚举分类，保留内层错误类型证据，不保存异常消息、正文、路径或凭据。自动压缩回归覆盖 277 对工具调用 / 结果、流式与非流式客户端、失败恢复和逐次用量归属。
- 事故记录只能确认发送阶段 `Unknown`，未保留当时底层网络原因；此修复增强恢复能力与后续诊断，不代表当时网络故障已被还原。无数据库迁移或配置变化，不修改真实用户配置，不运行安装器。
- 验证：旧逻辑下两条自动压缩回归复现 502；修复后 CommandCode 定向 97/97、Release 全量 2035/2035、完整解决方案构建 0 错误（仅既有 WMC1506）、0.63.1 / 0.63.1.0 版本门禁通过。使用隔离数据库与模拟上游，未进行真实模型或现场安装验收。
- 修复提交 `9b51bf9` 已快进合入 `main`，主目录全量测试、构建与版本门禁复验通过。x64 / ARM64 自包含安装器通过版本、运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 0.63.1.0，仅构建、未安装或运行。
- x64：`artifacts/LLMGateway-Setup-0.63.1-x64.exe`（82721114 字节，SHA-256 `8075BF6E2F6AB12284F29B2E7A5EEC7C04C4A55174A7BC9FC5B32F304BC3A29F`）；ARM64：`artifacts/LLMGateway-Setup-0.63.1-arm64.exe`（77844928 字节，SHA-256 `6B6F54476C40740A42158493A7570BB6B44B6E6E93059D358305E9C6668E88AE`）。哈希清单为 `artifacts/LLMGateway-Setup-0.63.1-SHA256SUMS.txt`。

## 0.63.0（Codex Computer Use 目录与截图回传）

- Gateway 扩展模型目录按工具调用能力生成 `node_repl_disabled`，不再统一禁止第三方模型使用本地 REPL；竞争池采用有效成员交集，视觉能力独立声明。目录缺失或声明格式错误保持禁用，第一方原生策略和模板审批要求保持原样。
- Responses 转 Chat 保留 `function_call_output` / `custom_tool_call_output` 内截图，使用关联调用 ID 的图片观察，在并行工具结果完整返回后追加。支持已有 Anthropic / Gemini 桥接与便携重放；未知工具结果块明确拒绝。Responses 直连根据实际 prepared input 校验视觉能力，覆盖历史与工具输出。
- 目录同步补充当前用户官方 Codex MSIX 包内 CLI 定位，保留显式环境变量、hash CLI 与 PATH 回退。竞争池截图回归发现并修复未知 `cached_tokens=null` 导致转换异常，未知值不再伪造为零。
- 新增本地 CLI/MCP 合成图片探针与独立桌面 fixture；四组真实 CLI 图片往返通过，真实 `@oai/sky` 随机码截图、输入、点击与结果确认通过。模拟 MCP 不执行桌面插件模型门禁，探针不证明第三方真实调用已恢复。无数据库迁移，未改真实配置或运行安装器。
- 验证：Release 全量 2018/2018，完整解决方案 Release 构建 0 错误，仅既有 WMC1506；0.63.0 / 0.63.0.0 版本门禁通过。MSIX 定位的真实链接代码返回当前用户桌面包内 CLI；CLI 0.164.0-alpha.11.1 确认图片位于 `function_call_output.output`。
- 代码提交 `aa0fe10` 已快进合入 `main`，主目录完整复验通过。x64 / ARM64 自包含安装器通过版本、运行时、XBF/PRI、资源与 PE 架构门禁，FileVersion 均为 0.63.0.0。仅构建、未安装或运行，未修改真实用户配置或数据库。
- x64：`artifacts/LLMGateway-Setup-0.63.0-x64.exe`（82737604 字节，SHA-256 `DF31324BB387781291DB442A5263B0107EE6B4A5F83D20B5CD37C6FA167339BA`）；ARM64：`artifacts/LLMGateway-Setup-0.63.0-arm64.exe`（77849993 字节，SHA-256 `23D4AD3E4064984FE2CE5D05364A2ED58CAC6188433575A5B6704BFD6C196469`）。哈希清单为 `artifacts/LLMGateway-Setup-0.63.0-SHA256SUMS.txt`。

## 0.62.2（Responses 代理消息 409 修复与可移植历史收敛）

- 修复开启跨模型上下文兼容后，Codex 输入中的 `agent_message` 在 `/v1/responses` 准备阶段触发 `unsupported_conversation_replay`。第一方 Codex 在同来源路由保留原生代理消息和 `previous_response_id` 续聊；第三方 Responses / Chat 路由把明文消息转换为带 author / recipient 归属的普通用户消息。
- 含 `encrypted_content` 的代理消息只允许恢复至其来源路由；便携快照仅保存有界不可移植标记与身份指纹，不保存密文或可见头部。跨路由返回稳定的 `opaque_agent_message_not_portable`，不会把明文头部冒充加密任务。
- 修复便携快照丢失原始 parent 边、每轮重复保存整段历史并绕过链长上限的问题。快照现在按响应链保存，并仅保存当前轮增量；`MaxChainLength`、单条大小和总量预算重新有效。覆盖 41 项真实事故形状、父代理失败回执明文重发、`input[57]` CommandCode 转换和多轮链长。
- replay 拒绝统一使用同一 HTTP 状态映射：格式损坏为 400，确实不可移植为 409。诊断保存白名单化的结构化参数与已知项类型，不再用当前请求索引猜测历史位置；日志与诊断解析失败时 fail-open，不覆盖原业务错误，也不持久化正文、密文或未知客户端类型。
- 无数据库迁移、无配置格式变化。验证：定向 122/122；工作树完整 Release 1983/1983。主目录首轮有一次 SQLite 进程池释放异常，定向与 SenseNova 整组复跑通过后全量 1983/1983。完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本与双架构安装器门禁通过。使用隔离 SQLite 与模拟上游，未调用真实模型、未安装或重启现场网关。
- 已快进合并到 `main`。x64 / ARM64 自包含安装器仅构建、未安装或运行：`artifacts/LLMGateway-Setup-0.62.2-x64.exe`（82697424 字节，SHA-256 `F91ED5A80891BCD97C6AC0B4576D5F2AE8C18F56E0237CD694A40B261653A037`）与 `artifacts/LLMGateway-Setup-0.62.2-arm64.exe`（77832689 字节，SHA-256 `B64D15F1D80EFE36410CD331E093EFB94CFC17D0B203D36C9008939FA61FEB8A`）。哈希清单为 `artifacts/LLMGateway-Setup-0.62.2-SHA256SUMS.txt`。

## 0.62.1（Codex 子代理配置随连接同步）

- 连接 Codex 和同步模型目录时，一并校验并应用网关保存的子代理模型及思考强度；复用现有联合配置写入，模型缺失、禁用、歧义或配置冲突时停止本次更新。
- 删除独立的子代理接管开关和恢复按钮，选择器始终显示。未连接时“保存子代理配置”只保存偏好；已连接时同时更新 Codex 默认值。后台目录同步使用已保存偏好，不应用未保存草稿。
- “恢复原配置”同时还原接管前的提供方、目录和子代理设置，保留无关配置以及网关模型偏好；恢复后重新连接会重新应用选择。偏好状态以实际配置为准，稳定模型 ID 支持改名，旧版公开 ID 可迁移。
- 连接、恢复、目录同步和子代理保存共用操作互斥。配置文件写入成功但偏好保存失败时明确报告部分成功，并暂停后台同步，避免误报回滚或使用旧偏好覆盖已应用选择。
- 子代理状态以真实配置文件为准，不再将普通匹配模型的成功请求当作子代理已验证。目录中明确不再支持的思考档位会拒绝应用，自动档位仍可使用。
- 验证：Release 全量 1915/1915；真实链接子代理 handlers、共同忙碌状态、协调器、集成管理器与隔离 SQLite 的原生 Smoke 22 项通过；连接页 Smoke 61 项、8 张截图无采集告警，明暗/宽窄四张子代理布局检查通过；0.62.1 / 0.62.1.0 版本门禁通过。
- 完整解决方案 Release 构建 0 错误，保留既有 WMC1506 与 NuGet 漏洞索引不可达的 NU1900 提示。未额外配置 WinUI analyzer。
- 已按用户新增的默认交付流程快进合并到 `main`。主目录复验 Release 1915/1915、完整解决方案构建 0 错误，仅既有 WMC1506；x64 / ARM64 自包含发布通过版本、运行时、XBF/PRI 和 PE 架构门禁。两份发布的 App / Server FileVersion 均为 0.62.1.0，连接面板 XBF 在 PRI 中为 EmbeddedData 且与编译产物一致。
- 安装器仅构建、未安装或运行：`artifacts/LLMGateway-Setup-0.62.1-x64.exe`（82682691 字节，SHA-256 `7E9BD48D78B7BFD0152F500F4CBAA85821EEED3B8D1BEFD626FCAF6ABD537066`）与 `artifacts/LLMGateway-Setup-0.62.1-arm64.exe`（77813141 字节，SHA-256 `6329DE160F46AE80BA98D37B87F04EFC148BC5C7DCB947F5E34FEDA920281AA7`）。哈希清单为 `artifacts/LLMGateway-Setup-0.62.1-SHA256SUMS.txt`。
- 本次不涉及数据库迁移、真实模型上游调用或现场安装。`AGENTS.md` 已记录每次验证通过后自动合并主分支、生成双架构安装器和提交推送的持续授权；仅在用户明确排除或安全阻塞时停止对应步骤。

## 0.62.0（诊断模式合并与双架构安装器）

- 将已验证的 `codex/diagnostic-mode`（`b63d56f`）快进合并到 `main`。本次只整合诊断功能与主分支基线，不额外合并其他独立功能/修复分支。
- 现场安装程序为 0.61.5.0，诊断开发分支为 0.61.0；为避免生成更低版本号的安装器，本次统一发布版本提升至 0.62.0 / 0.62.0.0，版本源、两份 manifest 与 README 同步。
- 主分支复验：Release 全量 1901/1901；完整解决方案 Release 构建 0 错误，仅既有 WMC1506；项目版本门禁通过。x64 / ARM64 自包含发布均通过 .NET 运行时、XBF/PRI、资源、入口与原生 DLL PE 架构门禁。两份发布的 PRI 中均确认包含 `Controls/DiagnosticsPanel.xbf` 嵌入资源；App 与 Server FileVersion 均为 0.62.0.0。
- 安装器均仅构建、未安装或运行：x64 82666770 字节，SHA-256 `9A0BBA9C4EC7F2C86F76ED122511DEA10053093993A8BEBAEEAAFE2385E5BAC2`；ARM64 77797181 字节，SHA-256 `75F51A11CA623BD03FF7E8C5F13EE0797532C5845FEA57727599B1FCB06444E3`。输出 `artifacts/LLMGateway-Setup-0.62.0-x64.exe` 与 `artifacts/LLMGateway-Setup-0.62.0-arm64.exe`，另附 `artifacts/LLMGateway-Setup-0.62.0-SHA256SUMS.txt`。
- 现场 0.61.5 安装、用户配置和数据库保持不动；未调用真实模型上游。旧包仅在新产物验证、提交、推送完成后，按归属与哈希核验结果回收，主目录保留当前与上一套 0.61.2 安装包。
## 0.61.0（诊断模式与错误追溯）

- 新增默认关闭、支持热重载的 `Diagnostics.Enabled`。开启后为 `/v1` 与 `/mcp` 请求生成独立 `GW-…` 追溯码，响应头和 JSON / SSE 错误内容使用同一码；保留原有 HTTP 状态、错误类型/代码/参数与重试提示。成功正文不加标记，正常成功请求不落盘。
- 请求执行时采集白名单配置，分别保留原请求、重放后与实际上游参数摘要；记录直连/竞争池、候选与 winner/fallback、超时、能力、推理、缓存配置、传输重试、上游追踪标识与 OAuth 账号指纹。合成 HttpContext 与并发候选沿执行上下文关联，不在故障后读取当前配置补填现场。
- 独立 `diagnostics` 文件存储采用写前容量预留、跨实例/进程协调和临时文件原子替换。总预算固定 1,000,000,000 字节，记录最多 256 KiB，最长保留 168 小时，先达到容量/时间限制先清理；包含临时文件与保守分配空间预算。启动、到期唤醒、定期兜底和查询均清理，关闭采集不停止清理。
- 诊断不保存正文、工具参数/结果、媒体、opaque state 或凭据。URL 去除认证/查询/片段，未知路径段及会话/账号标识用指纹。上游错误文本可能回显敏感内容，因此本地仅保存错误码、固定摘要与脱敏配置。详情截断与保存失败均有可见状态，不扩大配额或替换原业务错误。
- 设置页增加开关、占用/状态、刷新与清空；请求日志页支持按码查询和复制脱敏报告，不新增远程诊断管理 API，不把配置快照复制进长期用量账本。修复查询期间输入变化以及延迟 TextChanged 的竞态。
- 压缩上游响应仅在诊断模式下解码检查，关闭时保持原透传；覆盖 HTTP 200 中的流式失败、损坏/过大错误正文、异常 EOF，以及 MCP JSON-RPC/工具错误。SSE 单帧检查有界，超大帧仍可凭响应头追溯，其后错误继续可检测。
- 验证：Release 全量回归 1901/1901；完整解决方案 Release 构建 0 错误；0.61.0 / 0.61.0.0 版本门禁通过；共享真实诊断控件的隔离 WinUI Smoke 21 项通过，明暗/宽窄四张截图检查通过。仅既有 WMC1506、测试 CS8602 与 NuGet 索引不可达提示；未配置独立 WinUI analyzer 包，未运行其专用检查。
- 验收范围：使用隔离数据和本地模拟上游，未调用真实模型上游、未安装或覆盖现场版本、未新建安装器。程序退出/关机期间无法物理清理，下一次启动先执行；复制导出的报告由用户自行管理。使用与边界见 `docs/diagnostics.md`。

## 0.60.0（Codex 连接设置重构与统一上下文长度）

- Codex 连接设置重排为连接与同步、会话与上下文、子代理默认配置、保护与说明。状态置顶，减少全宽主操作；说明和低频配置折叠，窄窗口中的子代理字段与操作自动改为单列。
- 新增默认关闭的“统一上下文长度”，默认选择 400k；复用模型上下文编辑器 128k、200k、256k、273k、372k、400k、512k、1024k 档位。开启后所有 Codex 模型目录项声明 `min(真实上下文, 所选上限)`，包括直连、Codex OAuth 和竞争池；较小模型不扩容。
- 新增两项 App setting：`Codex.UnifiedContextWindowEnabled` / `Codex.UnifiedContextWindowTokens`。两键一次读取、事务保存，运行时使用不可变快照；关闭保留所选档位，损坏值回退 400k。无数据库迁移，不修改模型实际元数据或其他 API 目录。
- 保存后沿用 Gateway 热重载与 Codex 目录同步路径；未连接时保留偏好，连接时应用；目录更新需重启 Codex。保存失败恢复已保存值，保存成功但同步失败保留设置并提示手动同步。
- 独立 CodexConnectionPanel 供主页面与隔离 WinUI 验收共用；原有标题标记、子代理默认值和额度保护沿用现有处理器，事件在 XAML 完整构造后订阅。

- 验证：全量 Release 回归 1854/1854、定向设置/目录 46/46；全解决方案 Release 构建 0 错误（既有 WMC1506，测试项目编译有既有 CS8602）；0.60.0 / 0.60.0.0 版本门禁通过。
- 隔离 WinUI 验收 60 项通过，覆盖共享真实控件和链接的真实 Load/Save 方法；保存方法的 repository、重载、目录同步和消息端口为测试替身。Light/Dark × 920/480 宽度的 8 张原生渲染截图通过独立视觉审查（disposition: ship）。尚未覆盖生产完整 MainPage、真实 Codex 配置写入、菜单展开/屏幕阅读器/High Contrast 或实际安装后的 Codex 重启读取；不把此验收当真实安装版端到端。
- 开工前已有重叠的 0.59.2/0.59.3 与子代理等已暂存/未提交改动，原任务曾保留索引并将自身增量保存为 `artifacts/codex-connection-0.60.0.patch`。2026-10-25 用户明确授权在 `codex/sidebar-files` 整合主目录现有修改，提交前重新执行测试、构建与版本检查；独立审批/诊断工作树的未完成修改不纳入。
- 提交前统一 CommandCode 重试入口与策略的精确 DeepSeek-V4.1-Flash 别名判定，补测无前缀和大小写别名的实际重试，以及前后缀相似模型不重试。此次源码整合不安装程序、不重建安装器；下列安装包是此前构建记录。
- 主目录整合复验：全量 Release 测试 1861/1861，新增别名接线回归 7/7；最终完整解决方案 Release 构建 0 错误；共享真实控件的隔离 WinUI Smoke 60 项通过、8 张截图无采集告警；0.60.0 / 0.60.0.0 版本门禁通过。真实安装版审批及上下文生效诊断的新方案未在此提交中实施。

- x64 / ARM64 自包含安装器均仅构建、未安装或运行，通过版本、运行时、XBF/PRI、资源与原生 PE 架构门禁：`artifacts/LLMGateway-Setup-0.60.0-x64.exe`（82572180 字节，SHA-256 `302D99814E2C9D5FA28AD10E0D78E7BEF823AAD5CDA25414694614D902E19614`）；`artifacts/LLMGateway-Setup-0.60.0-arm64.exe`（77724858 字节，SHA-256 `47329BC4CFBB050ED51586A2CD1DB8941E9D163E1F007CBA79B4DC8A2A110327`）；FileVersion 均为 0.60.0.0。

## 0.59.3（Codex 兼容会话标题标记）

- OpenAI 连接页新增“会话标题标记”子开关，位于“跨模型上下文兼容”下方。只有 Codex 已连接、集成支持文件有效且跨模型上下文兼容开启时才能修改；关闭兼容或断开 Codex 时保留已保存偏好。
- Gateway 只在识别到 Codex 自动标题请求 `client_metadata.x-codex-turn-metadata.thread_source = thread_title` 时处理响应；普通对话、手动重命名、既有会话和其他调用方不受影响。开关默认关闭，并仅接受持久化值精确为 `true`。
- 标题重写仅作用于最终 assistant `output_text` 中的 JSON `title` 字段，兼容 JSON 与 SSE。流式响应以最终 `response.output_item.done` 与 `response.completed` 的一致文本为准，同时重写标题 delta、done 文本和终结快照；歧义、缺失终结项或无法解析时原样放行。
- 标题按 Codex 的 36 个 Unicode scalar 上限重新截断并为 `G:` 保留两个位置，不重复已有前缀。标题请求的完整下游响应会在转发期间受控缓冲；成功时统一改写，所有早期错误、竞争池异常和上游失败路径都恢复原响应流。
- 验证：新增标题识别、JSON / SSE 改写、Unicode 截断、重复前缀、角色与歧义拒绝及端点开关回归；全量测试 1817/1817，全解决方案 Release 构建 0 错误（既有 WMC1506 / NU1900 / 测试 CS8602）；版本门禁通过。
- x64 / ARM64 自包含安装器仅构建，未安装或运行：x64（82,556,721 字节，SHA-256 8F2B4588FEA084FC22C26987A08984AB4ABBE904C764CD0F9AB167E811AB0806）与 ARM64（77,694,877 字节，SHA-256 B9946FC24239D4461960A94726750FFC796F4F60FCBEBB74FE028EF965DDC789）；FileVersion 均为 0.59.3.0。
- 围绕标题功能的独立提交快照通过 Release 构建 0 错误与 1802/1802 测试；完整工作区（含 0.59.2 既有改动）通过 1817/1817 与全解决方案 Release 构建。安装版桌面仍为 0.59.2，未以旧窗口冒充新 UI；隔离包受 Windows App Runtime 调试身份问题阻断，真实 Codex 新建会话标题和安装版 UI 需部署后验收。

## 0.59.2（CommandCode DeepSeek-V4.1-Flash 兼容修复）

- CommandCode Responses 请求在发送前移除 Codex 本地的 `tool_search_call` / `tool_search_output` 历史项；它们只描述客户端工具发现过程，上游明确拒收，且一旦进入会话历史会导致后续回合持续 400。
- 仅对 `deepseek/deepseek-v4.1-flash`、`deepseek-v4.1-flash` 与 `DeepSeek/DeepSeek-V4.1-Flash` 别名移除上游不接受的 `reasoning.summary`，保留 `reasoning.effort`。
- 精确识别 CommandCode 将原始 transient 错误包装进 `message` 字符串的返回形状；其他描述性 400、非目标模型和 HTTP 422 仍不进入这组重试。精确 trace 400 的最多重试从 2 次提高到 4 次，退避为 1 / 2 / 4 / 8 秒。
- Chat 回退路径同步丢弃 Codex 工具搜索历史；无数据库迁移，无模型目录、路由配置或计费字段变化。真实 CommandCode 新上游行为仍需部署后验收。
- 验证：隔离分支全量测试 1802/1802；全解决方案 Release 构建 0 错误（仅既有 WMC1506）；版本门禁通过。x64 / ARM64 安装器仅构建，未安装或运行：x64（82,557,057 字节，SHA-256 `B0D9794AEAE874637CFCE51FDC802304B0ADB6A9893D984612197C16879D8322`）与 ARM64（77,696,196 字节，SHA-256 `D2D15A4BF5AA1066803E80D8867723CF9721FEB6C6BF1FC66EACE44099B5991C`）；FileVersion 均为 0.59.2.0。

## 0.59.1（视频接口验收修复与分析设置）

- 修复视频 Data URL 经 JSON 转义后绕过详细日志脱敏：改为解析 JSON 后递归重写日志副本，覆盖内联媒体、视频 Data URL 和 URL 用户凭据 / query / fragment；无法解析的正文省略，不回退记录原文。
- 视频烟雾探针不再根据成功标记自述判为 Passed；正常接受、否定及混合标记均为 Inconclusive，明确未证明画面或音轨理解。Gemini 增加最终 HTTP envelope 的视频及 JSON MIME 回归。
- Responses 在历史展开后对实际发送的 input 执行 Video 门禁；禁止 previous_response_id 带回的视频绕过 Unsupported 模型检查。新增实际 Host + stub 上游测试，覆盖 portable / legacy、Chat / Responses、错误历史和鉴权优先路径。
- 分析入口回到第一阶段直连范围，拒绝竞争池和不支持的协议；Qwen 启用 JSON Object、文本输出和关闭思考。结果必须具有可信 stop、无拒绝、schema_version=1、完整字段和合法源时间区间，不静默忽略拒绝或未知内容块；无效分析保留模型调用用量，不自动重传。
- 补齐默认分析模型、按 providerModelId 的传输 profile、音轨实测声明、字节 / 并发 / 总超时设置及模型选择器中的视频设置界面。配置采用完整快照读取及事务内比较保存；损坏配置保留原文并拒绝执行，模型改名同步默认模型引用。
- HTTPS 素材受控下载后内联，检查每跳、公网 DNS、固定实际连接 IP、响应大小和取消；首期分析服务仅支持可检查 MP4/MOV 元数据的源。由实际字节计算素材 SHA-256，读取容器时长及音轨声明，返回 source_id / native_video / source 时间基准和分离的音频证据标志；这些检查不代表媒体解码验证，时间点仍是模型估计。
- 验证：Release 全量 1790/1790；全解决方案 Release 构建 0 错误（既有 WMC1506 / 测试 CS8602）；版本门禁通过。独立 WinUI fixture 链接真实设置对话框，24 项检查通过，并通过 Computer Use 核对模型 / profile 选择和取消行为，未操作真实用户配置。
- 真实 Gemini Cloud Code Assist / Qwen 音画内容、事件顺序与时间定位仍未实测；没有自动声明任何模型音轨已验证。FFmpeg / 剪辑 MCP 继续留待后续阶段。安装包仅构建，不覆盖运行中的安装版。
- x64 / ARM64 安装器仅构建，未安装或运行：`artifacts/LLMGateway-Setup-0.59.1-x64.exe`（82,555,078 字节，SHA-256 `909AA9E9A2683E090A4180555D53392C6C9D78943DBAC2EA96B5875828924732`）与 `artifacts/LLMGateway-Setup-0.59.1-arm64.exe`（77,719,983 字节，SHA-256 `CCB151623E35A1849FFD43B93BA894DFCD8FCBD8F14E23B14CA1EFB3E779FE30`）；FileVersion 均为 0.59.1.0。

## 0.59.0（视频理解协议与剪辑 MCP 前置）

- Chat Completions 与 Responses 的视频内容独立要求 `Capability.Video`，图片继续使用 `Capability.Vision`；Responses 直连、普通 Chat 与竞争池均覆盖能力判定和 URL 协议转换。无损映射仅接受支持的 `input_video` / `video_url` URL 形状；fps、视频元数据和其他无法等义转换的字段明确拒绝。
- Antigravity OAuth 仅对 Gemini 模型把视频 URL 映射为 Google `fileData`，内联视频映射为 `inlineData`；Claude/GPT 模型拒绝 Gemini 视频载荷。Gemini JSON Object 请求映射为 `responseMimeType=application/json`，并新增视频帧读取能力探针。
- 新增可供后续 MCP 工具复用的 `VideoAnalysisService`：通过内部模型执行服务按公开模型 ID 路由，覆盖 direct 与启用内部复用的 race；输入仅支持 6 MiB 内联视频或 HTTPS 视频 URL，不下载远程源、不接受本地路径。返回结构化摘要与时间轴，校验段数、时间顺序、2 小时时间界、字段长度，并报告无法由本阶段验证的远程文件大小和源时长。
- Qwen3.8-Omni-Flash 专用字段只在阿里云百炼兼容端点和精确模型 ID 同时匹配时启用：`modalities=["text"]` 与 `reasoning_effort="none"`；内联 Base64 URI 转成官方示例格式。鉴于官方模型页与通用结构化输出页对 JSON 模式支持情况表述不一致，网关不发送 `response_format`，并在本地严格解析 JSON。
- 详细请求日志会遮蔽带视频的内联 Data URL。无 SQLite / app setting 迁移；没有加入 FFmpeg、视频编辑工具或新的 MCP tool 注册，留待后续阶段。没有调用真实 Gemini OAuth 或阿里云模型 API，Cloud Code Assist 私有端点的视频接受行为仍未验证。
- 验证：Release 全量测试 1639/1639；全解决方案 Release 构建 0 错误（1 项既有 WMC1506，测试仍有既有 CS8602）；`eng/Validate-Project.ps1` 通过 `0.59.0 / 0.59.0.0`。视频协议、能力门禁、模型请求和时间轴解析定向回归 180/180。
- x64 / ARM64 自包含发布与安装器均通过版本、运行时、XBF/PRI、资源和 PE 架构门禁；安装器仅构建，未运行或安装：x64（82,485,044 字节，SHA-256 `1A4F8B372CD8BAA7F80FA857B790EA37613D4EF6F3FCB05ACB12FF5E05AA5774`）和 ARM64（77,642,608 字节，SHA-256 `A26677F7FC1200A41AE3B031DDCABD29D8EB6F39FA2DE167A06CA60CAD83C7C1`）；FileVersion 均为 0.59.0.0。

## 0.58.0（灵感评审双阶段与决策模型接入）

- 灵感评审改为两次独立请求：第一次只生成正文，不要求 JSON、固定标题或正文格式校验；第二次只评审 P0-P3 优先级，网关内部模型路径仅严格接受 `{"priority":"P0"}` 这类单字段 JSON。
- 优先级引擎可选网关内部模型、OpenAI Decisions 或 TypeSafe System One / Jev。两种原生路径均使用有限选项 Choice 分类，不从连续分数四舍五入；记录模型、置信度、概率分布和 usage，置信度不视作正确率。
- 原生决策默认只保存建议；开启自动应用后，仍低于可配置置信度下限的建议要求人工确认。正文在第二阶段失败时保留并显示；正文或附件在评审中改变时，旧结果由更新时间条件写入拒绝。
- 正文保存后立即刷新编辑器；决策设置在正文请求前固定快照。原生 API 的 30 秒截止时间覆盖响应头和完整响应体，非法答案仍记录服务报告的 token 用量；建议应用只对未变更条目执行优先级条件更新，不重写正文。
- 新增优先级决策设置页，API Key 使用当前 Windows 用户 DPAPI 保护；OpenAI Decisions 使用官方固定 HTTPS 地址。TypeSafe System One 的附图能力仍处于实验阶段，选择该引擎评审带图灵感时会明确失败并保留正文。
- 损坏的优先级设置可显式恢复：只有重新输入或明确清除两种 API Key 后才允许覆盖，避免静默丢失未知的旧密钥。
- 新增 `inspiration_reviews.PriorityDecisionMetadataJson` nullable SQLite 列；无灵感正文、附件、现有优先级或评审正文迁移。
- 验证：全量 Release 单元测试 1568/1568；Release 全解决方案构建 0 错误；`eng/Validate-Project.ps1` 版本门禁通过（0.58.0 / 0.58.0.0）。仅有既存 WMC1506 与测试 CS8602 警告；RID 恢复时 NuGet 漏洞索引不可达另有 NU1900 提示。
- x64 / ARM64 自包含发布均通过运行时、XBF/PRI、资源、版本与 PE 架构门禁。安装器仅构建、未安装或运行：`artifacts/LLMGateway-Setup-0.58.0-x64.exe`（82,461,382 字节，SHA-256 `4F63E948455374E7185645439E54FA7DAB84A6CFDE280D842D4DBF0A6346BD9C`）与 `artifacts/LLMGateway-Setup-0.58.0-arm64.exe`（77,599,889 字节，SHA-256 `CD6D058F8F741130A72BDFB146EEA6DC7AD45BD1A3E5D228CC59CFF174C54734`）；FileVersion 均为 0.58.0.0。
- 测试使用模拟 API 响应，未调用真实 OpenAI / TypeSafe API；未进行真实安装版 UI 验收。

## 0.57.2（技能页布局与预览重构）

- 技能管理页改为左右两张卡片，文件选择移到详情顶部下拉框，Markdown 预览获得完整主栏宽度与内边距；预览会解析并隐藏合法 YAML front matter，将名称、说明和版本显示在详情标题区。
- 收紧页面头部和列表工具栏，技能数量用标题徽章显示，成功刷新不再弹出长条状态框；列表去掉重复目录名、说明限制两行、状态放入小标签，选择项增加强调指示条。
- 将 Codex 启停说明与开关放入同一设置行；新建和编辑按钮使用主题强调色，删除操作使用危险色并增加回收站图标；Markdown 分割线改为低对比度并改善预览换行。
- 验证：WinUI 技能页回归 66/66（三次实际 Frame 导航），全量测试 1527/1527，Release 全解决方案构建 0 错误，版本门禁通过；安装器和界面验收记录见 AGENTS.md。
- x64 / ARM64 自包含发布通过运行时、XBF/PRI、资源与 PE 架构门禁；安装器仅构建未安装：x64（82,423,481 字节，SHA-256 `64D09D86D1A06909FB75DDD8067FCD3401F1D0840DAB520C7F55A492C903264E`）、ARM64（77,609,366 字节，SHA-256 `1FC37C2DE216CA44DCAC21B9BB82CC68593F3CF4885662BA2F25998C71F00949`）。

## 0.57.1（技能页闪退与保存选择修复）

- 修复进入“技能”页时，XAML 初始化期间筛选事件访问尚未创建的控件导致闪退；在全部控件创建后订阅搜索和筛选事件。
- 修复保存 SKILL.md 后列表重绑定清空选择、导致详情消失；保存成功后保留当前技能和预览。
- 新增真实 WinUI 技能页回归程序及 `eng/Validate-SkillsUi.ps1` 门禁，使用独立进程内的隔离用户目录和 Codex 配置。3 次页面导航、54 项搜索 / 筛选 / 预览 / 保存 / 启停检查通过；Release 单元测试 1527/1527。安装版验收记录见 AGENTS.md。

## 0.57.0（用户级 Agent Skills 管理）

- 主窗口新增“技能”页面，管理 `%USERPROFILE%\.agents\skills` 下的用户级 Agent Skills，支持搜索、状态筛选、损坏条目提示、Markdown 说明预览、资源安全预览；非文本资源需明确点击按钮才交由系统默认应用打开。支持新建、编辑 `SKILL.md`、本地导入导出，以及确认后移入 Windows 回收站。
- 使用 YamlDotNet 解析规范的 YAML front matter 与可选 `agents/openai.yaml` 显示元数据，保留用户原始文本与未知字段。导入限制 2,000 个文件 / 256 MiB；文件预览限制 256 KiB；链接与重解析点不跟随；技能脚本不会被网关执行。导入目标已存在时拒绝覆盖，导出同样不覆盖既有文件。
- 新增 Codex `skills.config` 专用编辑器和配置文件存储：仅更新选定 `SKILL.md` 路径的 `enabled` 字段，兼容目录和 `SKILL.md` 两种既有配置路径，保留 BOM、换行、注释和无关配置；重复 / 无效条目与外部并发编辑会拒绝写入。`CODEX_HOME` 优先定位 `config.toml`，缺省回退到 `%USERPROFILE%\.codex\config.toml`；Codex 重启后生效。无数据库迁移。
- 新增 YAML 解析、配置保持、写入竞态、文件夹导入导出、资源边界与路径遍历回归；YamlDotNet MIT 许可证纳入应用产物。
- 验证：新增 24 项回归，全量测试 1527/1527 通过；App Release 构建 0 错误（仅既有 WMC1506，测试编译有既有 CS8602）；项目版本 / 资源 / 自包含运行时 / XBF-PRI / PE 架构门禁均通过。只读解析当前用户目录 46 个 skill，46 个有效、0 个无效；没有修改用户 skill、Codex 配置或现有安装。真实安装版 UI 点击、Codex 重启后状态及技能系统调用未验收。

## 0.56.9（项目审查修复：鉴权、流式协议与文件边界）

- Codex Token 兼容鉴权不再信任自报 JWT claims：保留默认关闭的开关，仅回环请求可使用本机 Codex 当前凭据文件或已登记、启用且可用的 Codex OAuth 当前 access token 精确匹配认证。拒绝过期、越界有效期、未知账号、伪造签名及失效凭据；账号路由只使用认证阶段建立的身份。Local API Key 与 Anthropic 独立鉴权规则保持不变，不修改用户配置或 Token。
- 本机凭据文件按 `$CODEX_HOME/auth.json`、默认 `%USERPROFILE%\.codex\auth.json` 读取，大小限制 1 MiB，只读且不做网络验证或自动刷新；文件缺失、损坏或仅使用系统凭据库时拒绝这一凭据来源，可改用已登记 OAuth 凭据或 Local API Key。
- 普通 Chat→Responses 流式路径要求可信 `finish_reason`；正文后直接 EOF 或只有 `[DONE]` 的不完整流输出 `response.failed`，逻辑记账为 502，不再生成成功完成事件。有效完成后的可选用量尾部断连不推翻成功结果。
- Chat→Responses 适配支持尾随 usage，在 finish 后的用量块、DONE 或可信 EOF 时生成唯一终结事件，保留 length/content_filter 的 incomplete 语义；直连、竞争池与既有 Anthropic/Gemini 桥接均接入。已收到的输入、输出与缓存用量进入下游完成事件及竞争池快照。
- 文件页禁止 Python、Ruby、PHP、F# script、Kotlin script、Node module script、Groovy 等解释器脚本通过系统关联直接打开，仍保留文本预览、复制和定位；磁盘根路径使用保留根分隔符的规范化，避免 `E:\` 变为驱动器相对路径 `E:`。
- 验证：新增 35 项回归，全量 1503/1503 通过；覆盖隔离 HTTP 鉴权、凭据轮换、兼容开关、Anthropic 边界、截断流、完成后断连、尾随缓存用量、竞争池回放捕获与磁盘根解析。Release 构建与安装包门禁见交接记录。
- 无数据库迁移，无配置格式变化。真实已安装桌面、系统文件关联点击与真实上游验收未执行。

- Release 全解决方案构建 0 错误（仅既有 WMC1506；测试编译仍有既有 CS8602）；项目版本门禁与 x64 / ARM64 自包含发布的版本、运行时、XBF/PRI、PE 架构门禁均通过。
- 安装器：`artifacts/LLMGateway-Setup-0.56.9-x64.exe`（82,046,799 字节，SHA-256 `45AA69243F169CEE8346127018890AA1E6432F487580C3253B81A0647F81E30B`）与 `artifacts/LLMGateway-Setup-0.56.9-arm64.exe`（77,284,464 字节，SHA-256 `4A98D2262B1D8E241FCA89DFE436CF72B4922332BBA8827F17C6AAC663291751`）；FileVersion 均为 0.56.9.0，仅构建、未安装、未运行。

## 0.56.8（安装包简体中文与默认启动选项）

- x64 / ARM64 安装器固定使用仓库内 Inno Setup 6.5.0+ 简体中文语言文件，不再依赖构建机的系统语言或 Inno Setup 翻译目录。`eng/Build-Installer.ps1` 增加门禁：语言文件与 MIT 许可证必须存在，语言文件必须声明 `简体中文` / `$0804` / 936，安装器只能使用这一种语言定义。
- 安装完成页增加“启动 Gateway”运行项，默认勾选；用户可取消。`postinstall skipifsilent` 保证静默安装不会自动启动应用。
- 验证：全量测试 1468/1468；x64 / ARM64 自包含发布及版本、运行时、资源、PE 架构门禁通过；最小 Inno 编译验证语言文件无缺项；独立临时安装包验证静默安装成功且不启动；门禁反例验证额外加入英文语言会被拒绝。真实安装向导视觉与默认勾选点击因当前会话无 Windows UI 自动化能力未验收。
- 安装器：`artifacts/LLMGateway-Setup-0.56.8-x64.exe`（82,032,958 字节，SHA-256 `63350C1FD57B94035A1F42CDF2B99EC55855075EF4441F3CBAB651BE4339070D`）与 `artifacts/LLMGateway-Setup-0.56.8-arm64.exe`（77,231,787 字节，SHA-256 `945A67180A9C4722A5A23AF8A89A9626946B5B5EF1B88B5CB036BFECF58E7EFF`）；FileVersion 均为 `0.56.8.0`，仅构建、未安装到真实目录、未运行。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动；安装包默认目录保持原行为，不修改用户已有 0.56.7 安装。

## 0.56.7（灵感富文本复制附件名污染修复）

- 修复复制带附图的灵感时，部分粘贴目标把 HTML `<img>` 的 `alt` 文件名拼入正文，出现多余“灵感图片.png”的问题。HTML 剪贴板格式的图片改为空 `alt`，文件名不再进入可提取正文；图片 Base64 数据、纯文本、RTF 与复制后在审状态保持不变。
- 新增现场文件名回归覆盖，确认生成的 HTML 不再包含“灵感图片.png”，同时仍保留图片内嵌数据。无数据库迁移、无配置格式变化、无请求路由与计费改动。
- 跟进现场反馈：空 `alt` 仍可能被粘贴目标扁平化为单独的 `image`。HTML 富文本改为不生成 `<img>` 文本节点，Base64 图片数据改由无可见文本的备用标记携带；RTF 的真实内嵌图片继续保留。
- 验证：定向 `InspirationContentTests` 37/37；全量测试 1468/1468；Release App / 嵌入式 Server 构建 0 错误（仅既有 WMC1506）；版本与环境门禁通过。
- 安装器：`artifacts/LLMGateway-Setup-0.56.7-x64.exe`（82,027,606 字节，SHA-256 `884382E4B376FC4B7B6B3F1E9D20303E97F4546328A8C55CC078617BC5131259`）与 `artifacts/LLMGateway-Setup-0.56.7-arm64.exe`（77,224,142 字节，SHA-256 `1A23BD9A3828891EA13BAFCC12CD9F1E60462A54660FF84D55BDD6A1AC25E614`）；两包均通过版本、运行时、资源与 PE 架构门禁，仅构建，未安装、未运行。

## 0.56.6（Codex 上下文兼容缓存保真与统计修复）

- 第一方完整历史请求保留来源可验证的普通 / 工具 reasoning；有界、限时、按授权分区和实际路由隔离，跨模型 / 账号不混用。流式完成后立即保存原生状态，压缩仍保存重写后的 checkpoint。
- 识别当前 CLI 的 session-id / thread-id / client_metadata，并贯通竞争池与重试；稳定指令保持前缀位置且不继承到下一轮快照。
- 修复 Responses↔Chat 缓存 key、retention、共有 options 和内容断点的往返；无法等义映射的选项仍明确报错。原生 Anthropic Responses 路径启用默认 ephemeral 缓存，可在 Chat 适配中显式指定 5m / 1h。
- 修复 Responses 与 DeepSeek 缓存用量漏读；命中率按配对已知输入计算，新增覆盖率 API 字段及显示说明。无数据库迁移，不修改历史记录或价格配置；Anthropic 缓存写入费用由上游按其缓存规则结算。
- 验证：新增 28 项回归，全量 1467/1467；真实 CLI 0.163.0-alpha.11.1 + 隔离本地模拟上游的两个用户轮次通过，完整 input 的原生 reasoning 保留 1→1、JSON 语义一致、session / key 稳定。Release App / Server 0 错误与版本门禁通过（仅既有警告）。真实上游命中率 / 额度 A/B 与已安装桌面验收尚未进行。
- 安装器：`artifacts/LLMGateway-Setup-0.56.6-x64.exe`（82033269 字节，SHA-256 `86F15AB3B7E399CC3F93C2DD58C55D1144EFCFF54C6D3E0BE886AC6AE0C7077B`）与 `artifacts/LLMGateway-Setup-0.56.6-arm64.exe`（77267419 字节，SHA-256 `5F9C0B1D78DC597369CCB25AA85964653DE5F338B82979B5D2135E57894B5EC7`）；两包通过版本、运行时、资源与 PE 架构门禁，仅构建，未安装、未运行。

## 0.56.5（Codex 子代理竞争池模型解析修复）

- 修复竞争池映射模型作为 Codex 子代理时报 `Unknown model 'Flash'`：目录端点与子代理选择器复用 `CodexModelIdAlias.ToCatalogSlug`，统一使用持久化映射 ID 对应的 `llmgw_id_*`。
- 连接和同步目录时，将完整且由网关管理的旧子代理公开名称 / 编码别名迁移为目录中的实际 slug；精确 slug 优先、歧义或缺失映射不猜测，跟随主代理、手动编辑和未接管设置保持不动。保留推理档位、原值与恢复锚点。
- 应用指定子代理模型前校验网关已连接且模型存在于本地目录，避免断开连接或目录过期时写入无法解析的模型；跟随主代理仍可独立应用。
- 验证：新增 10 项回归，全量 1439/1439 通过；Release App 与嵌入式 Server 构建 0 错误（仅既有 WMC1506 警告）。覆盖真实集成管理器的临时配置写入、刷新迁移、缺失模型拒写与精确恢复，以及 HTTP 目录与网关路由一致性。
- CLI 验证：真实 `codex-cli 0.163.0-alpha.11.1` 在独立 `CODEX_HOME` 中成功加载合并目录，迁移后的子代理 ID 与 CLI 解析出的 slug 精确一致；未调用真实上游。
- 安装器：`artifacts/LLMGateway-Setup-0.56.5-x64.exe`（82021352 字节，SHA-256 `B7B02F6410650D997424730B3CC6505134DF1FE4D03D4B0465D6F88631544543`）；`artifacts/LLMGateway-Setup-0.56.5-arm64.exe`（77242017 字节，SHA-256 `2074DF530D81EF3A9AD12AB6DCFB31D59DF79B5BE7430B679509FC03C34876D3`）；仅构建，未安装、未运行；两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无请求路由与计费变化。现场旧设置与目录缺失已只读确认；真实用户配置未修改，安装后需连接 / 同步并重启 Codex 验收子代理启动。

## 0.56.4（修复 Codex 竞争池流式中断与终结帧交付）

- 修复 Codex 中使用竞争池映射模型时，文字或工具调用看似已完整输出后频繁报错 `stream disconnected before completion: stream closed before response.completed`：
  1. `RaceCandidateTransport` 终结判定与管道排空：优化 `RewriteSseFrame` 兼容紧凑前缀 `data:` 与标准 `data: `，精准识别 `[DONE]`、`choices[].finish_reason` 以及 Responses 协议的 `response.completed` / `response.done` / `response.failed` / `response.incomplete`（支持 event 行与 data type 属性）。在终结帧已输出并冲刷（`HasDeliveredTerminal`）的前提下，若上游连接在终结帧后断开或关闭抛错，`ProduceAsync` 正常完成 PipeWriter（`CompleteAsync(null)`）并避免向上抛出异常，下游消费者能够完整排空已缓冲的终结帧与响应内容；
  2. `RaceExecutionService` 流循环即时收尾与状态保护：在 `CopyWinningStreamAsync` 中转发并冲刷终结事件（`@event.IsDone` 或 `response.completed` 等）后即刻安全跳出（`break`），不再盲目阻塞等待上游 EOF 导致超时或捕获套接字关闭异常；标记 `outputSucceeded = true`，防止在流式已成功交付后清理落选/赢家候选通道时的异常将正常响应篡改标记为 502 `incomplete_response`；
  3. `RaceResponsesRelay` 会话快照即时回放：`ChatToResponsesStream` 监听终结事件，在收到 `response.completed` 时立即触发 `OnCompleted` 持久化快照到 `ResponsesConversationReplayStore`，避免下游紧随其后的下一步工具调用或连续请求因竞争池清理尚未退出而查询不到上下文。
- 测试：定向竞争池与中继测试 38/38 全部通过（新增 `RaceCandidateTransportTests.Streaming_candidate_drains_terminal_event_when_producer_fails_after_terminal`、`Streaming_candidate_handles_compact_data_prefix_without_space`，以及 `RaceResponsesRelayTests.Streaming_saves_replay_snapshot_immediately_upon_completed_event`，并覆盖 `ResponsesChatCompletionStreamAdapterTests` 信任终结模式）；全量测试 1429/1429 全部通过；`eng/Validate-Project.ps1` 门禁通过；App 与 Server Release 构建 0 错误（仅既有 WMC1506 警告）。
- 安装器：`artifacts/LLMGateway-Setup-0.56.4-x64.exe`（82,018,085 字节，SHA-256 `B08B821DBD83A6F1F2166BEE177597071D711B5FF9611272EA1115CF30B03856`）与 `artifacts/LLMGateway-Setup-0.56.4-arm64.exe`（77,217,779 字节，SHA-256 `1089084E06B1ABE7EBC6AEBD7034D1B524211D984E1B64E49A2A18635E5C30F4`）；仅构建，未安装、未运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。

## 0.56.3（内置 Gemini OAuth 命名与灵感底栏文案）

- 内置供应商 `Antigravity OAuth` 的用户可见名称统一改为 `Gemini OAuth`：供应商卡片、详情页地址说明、登录说明、连接测试、模型目录错误提示与侧边栏额度卡片全部使用新名称。
- 启动初始化会把数据库 ID 仍为 `provider-builtin-antigravity-oauth`、类型为 `AntigravityOAuth` 且名称恰好仍是旧名 `Antigravity OAuth` 的记录原地改名；用户自行改过的名称、非该 ID 的同类供应商、OAuth 账号、模型、公开 ID 与路由均不受影响。`ProviderKind.AntigravityOAuth` 与 `/admin/oauth/antigravity/*` 路由继续保持，仅作为代码与协议标识。
- 侧边栏灵感页底栏“自动评审”文案改为“评审”，“查看归档”改为“归档”；开关语义、评审队列与归档逻辑不变。
- 测试：定向 `SqliteGatewayConfigurationRepositoryTests` 12/12，沙箱外全量 1424/1424；`LLMGateway.App` Release 编译 0 错误（仅既有 WMC1506 警告）。
- 安装器：`artifacts/LLMGateway-Setup-0.56.3-x64.exe`（82,019,852 字节，SHA-256 `A694D2C40CD803157885BDD3BA9985A8F7B154967987AB1825948CDE3570DFED`）与 `artifacts/LLMGateway-Setup-0.56.3-arm64.exe`（77,240,963 字节，SHA-256 `278EA464234F498B77E647B95DAA0878F0ABBDE8A7EB38CDAA7EF1D3291B2FBB`）；仅构建，未安装、未运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。

## 0.56.2（文件分类图标与文件树右键菜单）

- 文件树图标改为按文件类型区分，不再所有文件共用同一个字形。新增纯逻辑分类器 `ProjectFileVisuals`，定义目录、Markdown、纯文本、源代码、配置、脚本、图片、PDF、Office 文档、表格、演示文稿、压缩包、字体、可执行/二进制、未知、链接、不可访问、显示更多共 18 个类别，`ProjectFileNode.Glyph` 改为委托它解析。
- 字形选择经过实测：18 个码位在 `Segoe Fluent Icons`（Windows 11）与 `Segoe MDL2 Assets`（Windows 10）中均存在且两两不同。`U+E7C3` 与 `U+E8A5` 在两套字体中渲染完全一致，因此 Markdown 使用 `U+E8A1`，纯文本保留 `U+E8A5`；不显式设置 `FontIcon.FontFamily`，避免在最低支持版本 Windows 10 1809 上因缺少 Fluent 字体退化为方框。
- 新增文件树右键菜单：`FileTree.ContextRequested` 处理器从 `OriginalSource` 沿可视树上溯定位 `TreeViewItem`，经 `NodeFromContainer` 取回节点，再按节点类型动态构建 `MenuFlyout`。菜单为只读操作，不提供删除、改名或移动。
- 目录节点：展开 / 折叠（按展开状态与是否有子项决定可用性）、在资源管理器中打开、复制完整路径、复制相对路径、刷新此目录。文件节点：打开、预览、在资源管理器中定位、复制完整路径、复制相对路径、文件信息。链接节点仅允许复制相对路径；不可访问节点全部禁用并显示原因；显示更多节点等价于点击加载。
- 打开、定位、预览等命令在点击时以 `ProjectFileEntry` 不可变快照重新经 `ProjectFileAccessPolicy.ResolveForRead` 校验，不缓存弹出菜单时的路径或节点引用，避免容器回收与文件被移动/删除后的错误操作。被禁用项统一通过 Tooltip 说明原因。
- 抽出统一助手 `TryResolveFullPath` / `CopyTextToClipboard` / `OpenEntryExternallyAsync` / `RevealEntryAsync`，预览页的“系统打开 / 定位 / 复制路径”按钮改为复用同一实现，修掉 `PreviewCopyPathButton_Click` 此前用 `Path.Combine` 自行拼接、未走访问策略的既有不一致。
- 可访问性：`AccessibleName` 增补类型文字（如“app.cs，源代码”），已有状态文案的条目保持原样。
- 验证：全量测试 1422/1422 通过（新增 68 项：`ProjectFileVisualsTests` 46 项与 `ProjectFileContextMenuTests` 22 项）；Release 编译 0 错误（仅既有 WMC1506 警告）。独立 WinUI 验证窗口以 26 个真实多类型文件渲染，逐类图标均正确且互不相同；实际右键验证了目录菜单（“折叠”正确禁用）、脚本菜单（“打开”正确禁用）、纯文本菜单（“打开/预览”均可用）、“文件信息”对话框显示类型与大小、以及“展开”命令真实展开 `src`。整个会话无未处理异常。
- 安装器：`artifacts/LLMGateway-Setup-0.56.2-x64.exe`（82,035,193 字节，SHA-256 `5E0071B727315FA9F267F1C7DA87A4AD13A7F1B9F4D78B9B0BFFB7EB02B23DDB`）与 `artifacts/LLMGateway-Setup-0.56.2-arm64.exe`（77,189,520 字节，SHA-256 `054EEF168D17C7E895E5F55E496109B7C83B643928AB9BD951980BA29BBFA7AD`）；仅构建，未安装、未运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。

## 0.56.1（侧边栏文件页闪退修复）

- 修复安装 v0.56.0 后点击侧边栏“文件”标签立即闪退的问题。根因：`SidebarFilesPage.xaml` 的 `TreeView.ItemTemplate` 把模板数据类型声明为 `local:ProjectFileNode`，而文件树采用 `RootNodes` 模式，WinUI 传给模板的是 `TreeViewNode`；生成的 x:Bind 代码在 `ProcessBindings` 中直接执行 `IInspectable → ProjectFileNode` 强制转换，抛出未处理的 `InvalidCastException`，进程随即退出。现场日志 `%TEMP%\LLMGateway-app.log` 在 2026-10-18T04:50:51 记录到该栈。
- 修复方式：模板 `x:DataType` 改为 `TreeViewNode`，绑定改为 `((local:ProjectFileNode)Content).AccessibleName / Glyph / Name`；文件模型仍存放在 `TreeViewNode.Content`，节点创建、展开加载与预览逻辑不变，未引入新的控件或状态。
- 验证：沙箱外全量测试 1354/1354 通过；`LLMGateway.App` Release 编译 0 错误（仅既有 WMC1506 警告）。另用独立 WinUI 验证窗口加载同一 `SidebarFilesPage` 源码与真实项目目录：文件树渲染全部根条目、展开 `eng` 后子节点正常显示、打开 `Build-Installer.ps1` 进入只读预览并返回文件树，全程未再触发未处理异常。
- 安装器：`artifacts/LLMGateway-Setup-0.56.1-x64.exe`（81,994,810 字节，SHA-256 `C7A8A4F2C3C8D48A788E12FEB21FE01CFBDED8EB421F28727876CBD4F6D782B3`）与 `artifacts/LLMGateway-Setup-0.56.1-arm64.exe`（77,190,360 字节，SHA-256 `BA4AD6291BE29057EDB3A9D68F67C1F6C3BB602FA0DF888E058441F072F39CF1`）；仅构建，未安装、未运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。

## 0.56.0（侧边栏项目文件浏览）

- 侧边栏新增“文件”标签，与“灵感”“成本”并列，绑定当前项目的项目目录：文件树按展开加载，单目录首批 200 项、总节点上限 2,000，到达上限提示并可通过收起目录释放节点。
- 只读预览支持 UTF-8 / UTF-16 文本、代码和配置文件、Markdown（复用现有 `ReviewMarkdownRenderer`）以及 PNG / JPEG / BMP / GIF 图片；文本上限 65,536 字符，编码或格式不支持时回退文件信息页。
- 路径统一经 `ProjectFileAccessPolicy` 校验：拒绝绝对路径与 `..` 越界，跳过链接和重解析点，外部打开仅限安全分类；可执行文件、脚本和快捷方式只允许复制路径或在资源管理器中定位。
- 项目切换、添加、解绑和删除接入统一入口：灵感页的未保存内容与合并生成保护继续生效；切换成功后窗口标题、灵感页与文件页保持一致，设置保存失败只影响下次恢复，不回滚已切换的项目。
- 验证：新增文件访问、读取、会话和项目选择回归测试 27 项；全量 1354/1354 通过；Release 编译 0 错误（仅既有 WMC1506 警告）。无数据库迁移、无配置格式变化、无请求路由与计费改动。
- 安装器：`artifacts/LLMGateway-Setup-0.56.0-x64.exe`（SHA-256 `C9D1C83630EC818D83D3CE7A03445B59E977946EB98D0C75858A4F46995CC5EB`）与 `artifacts/LLMGateway-Setup-0.56.0-arm64.exe`（SHA-256 `7ED42EA23E757562A01BB31C6B370591D3CAC8BA0F35536341914540FD632C5F`）；仅构建，未安装、未运行。

## 0.55.6（竞争池成功调用状态与记账修复）

- 修复在 Codex 等客户端使用竞争池模型时，下游已成功接收完整输出但请求日志仍显示为“✓取消”（499）或失败：
  - 根因分析：在流式输出写入或下游接收完整终止块（如 `[DONE]`）后，下游客户端（如 Codex）可能立即主动断开连接；此前在清理落选候选任务期间，`context.RequestAborted` 会触发并将完成的请求误判为 `clientCancelled = true`，从而把成功的 200 请求篡改为 499 取消状态。
  - 修复方案：在 `RaceExecutionService` 中引入 `outputSucceeded` 交付完成标志，仅在输出尚未成功且发生主动断开时记录 `clientCancelled`；在 `CopyWinningStreamAsync` 流式复制中遇到客户端在终止块后主动断连时安全退出，杜绝流式成功交付后因下游关闭连接导致正常请求被误判为客户端中途取消。
- 验证：新增竞争池流式输出完成后客户端断开连接记账回归测试；全量 1327/1327 测试全部通过；版本门禁 0.55.6 / 0.55.6.0 通过。无数据库迁移、无配置格式变化。

## 0.55.5（灵感评审模型优先级打分体系优化）

- 优化灵感评审模型的优先级打分体系：解决因系统提示词中 P0 门槛过窄（仅限“紧急阻断、安全/数据风险或必须立即处理的问题”）导致常规重大业务/架构灵感几乎不可能被评为 P0 的问题。
- 在 InspirationReviewPromptBuilder 的提示词规范中，将分级标准调整为：
  - P0：核心主干功能、关键基石架构、紧急阻断或严重安全/数据风险；
  - P1：高影响/高价值且应优先进入近期计划的重要需求；
  - P2：有明确价值、可按正常计划实施的常规需求；
  - P3：低紧迫度、体验改善、探索性或可延后的想法。
- 引导模型综合依据灵感定位、影响范围和实际价值客观评级，使重大主线与核心基石架构需求能合理获得 P0 评分，兼顾系统阻断性缺陷评级。
- 验证：定向测试 4/4、灵感全链路 65/65；沙箱外全量回归通过；版本门禁 0.55.5 / 0.55.5.0 通过。无数据库迁移、无配置格式变化。
## 0.55.4（识图模型卡片下拉点击冒泡修复）

- 修复“模型选择器”页面中点击“识图模型”卡片的下拉菜单（`VisionModelCombo`）时，若点击位置靠右（如右侧 Padding 或 DropDownGlyph 下拉箭头）会误触发外层卡片的 `Tapped` 事件弹出“MCP 客户端配置”弹窗，从而打断下拉框展开的问题。
- 根因分析：外层卡片 `Border` 注册了 `Tapped="VisionModelCard_Tapped"`，此前依赖“内部控件不冒泡 Tapped”的假设；而在 WinUI 3 中，`ComboBox` 虽在内部处理了展开交互，但手势系统派发的 `Tapped` 路由事件在未被子元素消费（或右侧图标只读）时会沿可视树冒泡到卡片 `Border`，导致打开 MCP 模态弹窗使下拉菜单失焦关闭。
- 修复方案：
  - 在卡片处理函数 `VisionModelCard_Tapped` 中增加 `IsInsideInteractiveControl` 守卫，使用 `VisualTreeHelper` 向上回溯点击源 `e.OriginalSource`；若其祖先链中包含 `ComboBox`、`ToggleSwitch`、`ButtonBase`、`TextBox` 等交互控件，立即退出，不触发卡片动作。
  - 在 XAML 中为 `VisionModelCombo` 和 `McpEnabledSwitch` 显式添加 `Tapped="InteractiveControl_Tapped"` 并设置 `e.Handled = true`，在控件层阻断正常冒泡。
  - 提取可复用纯逻辑规则 `CardInteractiveRules`，新增单元测试覆盖常见控件类型判定与可视树祖先链检测。
- 验证：定向 19/19；沙箱外全量 1326/1326 全部通过；Release 构建 0 错误（仅既有 WMC1506 警告）；版本门禁 0.55.4 / 0.55.4.0 通过。无数据库迁移、无配置格式变化。

## 0.55.3（Codex 第一方 Fast 入口修复）

- 修复连接 Codex 后 `gpt-6.1-sol` 等部分第一方模型在模型菜单中缺少左上角 Fast/加速入口：`/v1/models/codex` 现在为 Codex OAuth 第一方 Fast 能力模型声明 `service_tiers: [{ id: "priority" }]` 与 `additional_speed_tiers: ["fast"]`，第三方模型继续为空。
- 修复 `CodexModelCatalogMergeBuilder.CreateRoutedModel` 无条件清空 `service_tiers` / `additional_speed_tiers` 的问题；网关明确声明时保留并去重，未声明时仍保持为空，避免继承模板的误报。
- `CodexModelCatalogSyncService` 改用新的 `CodexCliLocator`：优先 `CODEX_CLI_PATH`，其次桌面 LocalAppData 下最新的 hashed CLI，再回退 PATH 与标准安装路径，避免 PATH 中的旧版 CLI 缺少新模型行而把第一方模型降级为路由克隆。
- 目录声明只控制 Codex 菜单是否提供 Fast 入口；是否真正发送 `service_tier = "priority"` 仍由 Codex 菜单选择或网关模型的 `UseFastMode` 开关决定，未静默改变计费与额度行为。
- 验证：定向 24/24；沙箱外全量 1307/1307；Release 全解构建 0 错误（仅既有 WMC1506 与测试 CS8602 警告）；版本门禁 0.55.3 / 0.55.3.0 通过。x64 / ARM64 安装器均通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.55.3-x64.exe`（SHA-256 `0998B79EE2E9AD52DBA27D321DD1C79308E7A2DBD22BEBBDB7C4B2C806B89853`）与 `artifacts/LLMGateway-Setup-0.55.3-arm64.exe`（SHA-256 `13F5120649C1B21900A566489886E10013574ABA73A44E98D6DCA93EA7E11C3A`）；仅构建，未安装，真实模型菜单验收待安装后进行。

## 0.55.2（供应商详情“获取模型”闪退修复）

- 修复在供应商详情页点击“获取模型 / 添加模型”后软件闪退：模型导入对话框的 `FetchIntoListAsync` 在 CommandCode 目录分支使用 `.ConfigureAwait(false)`，等待网络返回后续体被调度到线程池，随后继续写 UI（`modelList.Items.Add`、`statusText.Text` 及 `finally` 中的 `recoverButton.Visibility`）触发 `COMException 0x8001010E (RPC_E_WRONG_THREAD)`，导致进程未处理异常退出。
- 移除该分支的 `.ConfigureAwait(false)`，让续体保持在 UI 线程；供应商目录获取仍通过共享 `HttpClient` 异步执行，不改变网络行为、导入去重或 OAuth 恢复流程。
- 无数据库迁移、无配置格式变化。其余 `ConfigureAwait(false)` 仅位于不触碰 UI 的数据层辅助方法；本路径是唯一在续体中访问 XAML 控件的调用点。
- 验证：Release 构建 0 错误（首次全量编译仅保留既有 WMC1506 警告）；沙箱外全量 1301/1301 通过；x64 / ARM64 安装器及版本、运行时、资源、PE 架构门禁均通过：`artifacts/LLMGateway-Setup-0.55.2-x64.exe`（SHA-256 `12481BA5CB55AC0AE116A030B1A2227D9288D565ED009001D3C3678345981510`）与 `artifacts/LLMGateway-Setup-0.55.2-arm64.exe`（SHA-256 `7142FB1F872FEDAAFA279F683DA6059DA7AB9E3014BBF5D302A32FD44FFE65EA`）；仅构建，未安装，真实点击验收待安装后进行。

## 0.55.1（CommandCode 免费模型传输重试修复）

- 修复 CommandCode 免费模型在响应头到达前连接中断（`ResponseEnded`）时直接以 502 失败：`OpenAiCompatibleUpstreamClient` 现对全部 CommandCode 模型使用既有共享发送预算内的最多 2 次有界延迟重试（1 秒、2 秒），不再仅限 `deepseek/deepseek-v4.1-flash`。
- 保持瞬态空 `code` 的 `invalid_request_error` 400 重试边界不变，仍只对 DeepSeek-V4.1-Flash 生效；非 DeepSeek 模型的真实 400 会原样返回，不进行额外发送。
- 无数据库迁移、无配置格式变化。新增两个回归：非 DeepSeek CommandCode 模型遇 `ResponseEnded` 可重试成功；非 DeepSeek 模型的 400 不触发瞬态重试。
- 验证：定向 CommandCode 回归 16/16；沙箱外全量 1301/1301 通过；Release 构建 0 错误。免费模型清单由 CommandCode 动态调整，网关不能用历史 ID 假定其永久可用。

## 0.55.0（OpenAI 额度保护按 5 小时与周窗口精细化配置）

- 将“连接”页 OpenAI 卡片中的单一额度保护开关改为同一折叠入口：总开关、5 小时剩余额度阈值、周剩余额度阈值。两个阈值分别作用于对应窗口，任一有效窗口低于自己的阈值即拦截，逻辑关系为或；等于阈值时放行，阈值为 `0` 时该窗口不参与保护。
- 额度拦截从 `CodexResponsesExecutor` 的硬编码 `3%` 迁移到共享纯规则，优先按快照中的 `WindowMinutes` 识别 5 小时（300）与周（10080）窗口；兼容缺少窗口分钟数的旧快照，并避免同一位置被重复计为两个窗口。
- 新增独立配置键 `Codex.QuotaProtection.FiveHourThresholdPercent` 与 `Codex.QuotaProtection.WeeklyThresholdPercent`；保留总开关键 `Codex.QuotaProtectionEnabled`。缺失阈值按 `3% / 3%` 继承旧行为，非法值回退默认并记录警告；三点使用原子写入并继续走既有热重载链路，无数据库迁移。
- 拦截响应改为包含实际触发窗口和对应阈值的英文纯文本 HTTP 409；普通 Responses、Chat Completions、竞争池候选与模型测试均继续汇聚到同一执行器。
- 验证：新增额度规则定向回归覆盖 5 小时/周独立阈值、逻辑或、等于阈值放行、窗口过期、位置回退与 0 阈值；沙箱外全量 1299/1299 通过。Release Server 与 App 构建 0 错误（仅既有 WMC1506 警告）。真实 WinUI 折叠菜单和安装后桌面验收仍以安装包产物为准。
- x64 / ARM64 自包含安装器均已构建并通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.55.0-x64.exe`（SHA-256 `647385217EB40C25FA3DBEFC6EA13AE57EC819C2263D1732AA6E395A76E95091`）与 `artifacts/LLMGateway-Setup-0.55.0-arm64.exe`（SHA-256 `A2D4E62776FE6F224B268C5D82673E170EB242AEB60183D659E0DE5E5A6722BD`）；仅构建，未运行或安装。

## 0.54.3（Responses 竞争池记账覆盖修复）

- 修复 Responses 协议竞争池下游返回成功后，请求日志显示 `(池名)未调用上游`：race relay 已由 `RaceExecutionService` 写入真实候选 attempts，外层 `ResponsesEndpoint` 仍以相同 `TraceIdentifier` 写入空 attempts；SQLite 按 RequestId 覆盖并删除真实记录。
- `RaceExecutionService` 完成或拒绝记账后标记请求上下文，`RaceResponsesRelay` 将该标记传递到下游上下文，外层据此跳过普通 Responses 记账。普通直连 Responses、Chat Completions race 与 Anthropic Messages race 行为不变；无数据库迁移。
- 验证：新增 SQLite 记录覆盖回归与 Responses race 端到端 attempts 回归；沙箱外全量 1282/1282 通过。沙箱内唯一 `OAuthFlowTests` 回环监听项受 HttpListener 权限限制，需在沙箱外执行。
- x64 / ARM64 自包含安装器均已构建并通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.54.3-x64.exe`（SHA-256 `B4EEA845C159684476C6F7A8F662DC0F63766B7B89AF5E80E030D18C39403243`）与 `artifacts/LLMGateway-Setup-0.54.3-arm64.exe`（SHA-256 `75AEA4C248559AB393BFDA4038B36ED8E2D4A8C32AFAEA7E11354EE8444E995C`）；仅构建，未运行或安装。

## 0.54.2（CommandCode DeepSeek 4.1 Responses 调用与记账修复）

- 修复使用 CommandCode 供应商调用 DeepSeek-V4.1-Flash 时因响应头前连接中断报 502 的问题：在 OpenAiCompatibleUpstreamClient 中引入结构化 ResponseEnded 判定，在共享预算内支持最多 2 次有界重试，且仅针对受影响目标模型生效。
- 修复 CommandCode 请求规范化中保留 Codex 私有元数据字段的问题：在 CommandCodeRequestPolicy.NormalizeResponsesRequest 中剥离私有字段，避免上游 Responses 解析失败。
- 修复普通 Responses 调用的尝试记账缺陷：ResponsesEndpoint.ForwardAsync 在异常时确保收集器数据回填至捕获上下文；普通分支统一复用 CodexUsageAttemptMapper.Map 展开多轮尝试状态与耗时，消除了多轮调用被合并为单条假象的缺陷。
- 验证：全量测试 1280/1280 通过；版本门禁 0.54.2 (0.54.2.0) 通过。
- 新增 x64 / ARM64 原生安装包构建：`eng/Build-Installer.ps1 -Architecture x64|arm64` 选择对应 RID 与 Inno 架构门，发布门禁校验入口 EXE、CoreCLR 和 SQLite 原生库的 PE 架构。安装器 `artifacts/LLMGateway-Setup-0.54.2-x64.exe`（81,929,286 字节，SHA-256 `31A539941B29F82AE163C60549D821D4EB37A9A7336902F611335CE67AAD2C08`）与 `artifacts/LLMGateway-Setup-0.54.2-arm64.exe`（77,116,775 字节，SHA-256 `BC2A491273BE8A8DA806E84AF447F47E6F6E641539F40DDE6E393C12A2D5B30D`）均已构建，FileVersion 0.54.2.0；未运行或安装，ARM64 真机运行尚未验收。

## 0.54.1（竞争池调用日志标题与侧边栏状态修正）

- 用户指定版本号提升至 0.54.1；沿用既有竞争池调用日志标题与侧边栏合并选择按钮状态修正，代码行为不变。
- 验证：全量测试 1279/1279；应用 win-x64 自包含发布与 XBF/PRI/.NET Runtime 门禁通过；版本门禁通过。编译有 1 条既有 WMC1506 与 3 条既有 CS8602 警告。
- 安装器 `artifacts/LLMGateway-Setup-0.54.1.exe`（81,889,367 字节，FileVersion 0.54.1.0，SHA-256 `4789FB55B016652192257EEC820F00DBD72533CC107A00BFDF09A662EFBC9B6E`）；仅构建，未运行或安装。

## 0.53.11（竞争池调用日志显示池名与实际模型）

- 首页最近请求与调用日志的竞争池标题改为 `(池名)供应商/模型`，按本次实际尝试列出模型；同一供应商模型的重试合并显示，赢家、阶段和状态仍在悬浮明细中。
- 请求尚未启动任何上游时显示 `(池名)未调用上游`；池、供应商或模型配置无法解析时使用明确的未知名称。普通直连标题不变，无数据库迁移。
- 同版纳入 v0.53.10 侧边栏合并选择取消按钮状态修正。真实桌面验收结果以交付记录为准。
- 验证：日志标题定向 13/13、全量 1279/1279；Release 全解构建 0 错误（1 条既有 WMC1506 与 3 条既有 CS8602 警告）；版本门禁通过。真实 WinUI 桌面验收未执行。

## 0.53.10（修正合并选择取消按钮状态丢失）

- 移除窗口重复缓存的选择状态，图标和点击/悬停行为统一从当前页面、层级和灵感页真实选择状态推导；从合并结果页返回列表后恢复取消按钮，不受勾选数量影响。
- 为异步菜单刷新增加请求代次，进入选择、切换标签、关闭菜单后旧回调不能重新打开菜单；菜单显示入口同样检查当前按钮状态。
- 新增按钮三态规则回归测试。0.53.9 的“返回列表后恢复取消按钮”记录是未完成桌面验收的预期，实际存在状态丢失，本版予以纠正；上一轮没有生成 0.53.9 安装器。
- 不修改合并生成、持久化、二级页返回优先级或生成中禁止取消的行为；无数据库迁移。真实桌面验收待完成。

## 0.53.9（侧边栏灵感合并选择状态下右上角按钮变为取消选择）

- 灵感列表进入“合并选择”状态后，窗口右上角按钮从项目菜单图标切换为关闭图标（提示与无障碍名称为“取消选择状态”），点击即清空勾选并退出选择模式；再次点击恢复项目菜单行为。
- 选择模式下悬停不再打开项目菜单；项目列表异步刷新完成后会重新核对页面层级与选择状态，迟到的回调不会把菜单重新弹出。
- 需求合并结果页仍显示返回箭头；返回列表后若仍处于选择模式，右上角自动恢复为“取消选择”。生成过程中忽略取消请求，避免中断进行中的模型调用。切换灵感/成本标签时按钮状态同步刷新。
- 仅改侧边栏窗口与灵感页的 UI 状态联动，不改合并提示词生成、数据持久化与导航契约；无数据库迁移。

## 0.53.8（竞争池请求日志显示实际上游模型）

- 请求日志与首页最近请求不再为竞争池请求显示 `Review` 等下游映射 ID，而是从已持久化的 `UsageAttempt` 生成标题：按执行顺序列出本次实际参与的上游模型 ID，去重后在胜出模型后标注“胜出”，全部失败或取消时不伪造赢家。
- 新增竞争池识别与标题解析：优先使用 `PoolStage`，兼容当前竞争池 `Kind = Race`、显式映射 ID、编码别名与稳定别名；没有上游尝试时显示“无上游尝试”，不依赖当前池配置补齐未启动的保底模型。
- 标题悬浮提示展示每条尝试的供应商、上游模型 ID、竞争/保底阶段、状态码、取消状态与同候选重试轮次；普通直连请求仍沿用原显示规则。
- 两处日志卡片将模型标题改为受约束的可换行区域，状态码保持独立列，长时间模型列表不会挤压金额和状态。无数据库迁移、无记账字段变化。
- 验证：定向 25/25（请求日志、竞争执行、SQLite 记账往返），全量 1260/1260，App Release 编译 0 错误（仅既有 `WMC1506` 警告）；版本门禁 0.53.8 / 0.53.8.0 通过。真实 WinUI 桌面窄窗口与悬浮提示验收待安装后进行。

## 0.53.7（修复选择模型弹窗在矮窗口下底部内容不可达）

- `RacePoolModelPickerDialogAsync` 内容区改为四行 `Grid`：搜索框、失效提示、模型列表、导入四行，其中模型列表行用星号高度吸收剩余空间，`MinHeight = 96`。移除列表固定 `MaxHeight = 520`，导入下拉框与按钮合并为同一自动高度行，窗口变矮时压缩列表而不是把底部控件挤出可视区域。
- 新增 `UpdateContentHeightBudget`：按 `XamlRoot.Size.Height` 扣除约 220 DIP 弹窗装饰预算得到内容区上限（下限 240 DIP），并订阅/退订 `XamlRoot.Changed`，使弹窗打开期间调整主窗口高度实时生效。
- 只改选择器布局与尺寸监听，不改候选过滤、勾选状态、OpenAI OAuth 添加与导入往返流程；无数据库迁移。定向竞争池 62/62，全量 1255/1255 通过；Release 全解 0 错误（仅保留既有 MainPage WMC1506 警告）；版本门禁 0.53.7 / 0.53.7.0 通过。真实 WinUI 桌面短窗口验收待安装后进行。

## 0.53.6（修复竞争池无法添加 OpenAI OAuth 供应商模型）

- 竞争池模型选择器不再隐藏不可添加候选：启用供应商下已导入的模型全部展示，停用模型显示"模型已停用"、已有成员显示"已在此竞争池"并禁用勾选，避免"看起来像模型不存在"；搜索改为共享谓词 `RacePoolPickerCatalog.MatchesQuery`。
- 新增 `RacePoolPickerSelectionState`：勾选状态跨对话框重建保留，进入导入窗口再返回后原勾选与手动输入不丢失；失效选择在重开时自动取消并明确提示被移除的 ID。
- 模型导入窗接入 OAuth 目录错误恢复：`FetchOAuthProviderModelsAsync` 改抛携带结构化错误码的 `OAuthModelCatalogException`，`OAuthModelCatalogRecovery` 按码映射"完成账号登录 / 完成 OpenAI 模型目录授权"恢复按钮；恢复流程复用既有浏览器授权端点（SIWC 优先、旧账号目录回退不变），以恢复后的目录重新查询为成功依据，取消授权不误写成员。
- `RacePoolMutationCoordinator.AddMembersAsync` 保存前按最新快照复核每个请求（存在、启用、供应商可用、非退役内置卡、未重复），任一项不满足整批拒绝且不落库；退役供应商过滤统一到 `RacePoolPickerCatalog.IsRetiredSenseNovaBuiltIn`。
- 无数据库迁移。新增选择状态、目录错误映射与竞争池准入回归测试；定向 62/62，全量 1255/1255 通过；Release 全解 0 错误（仅保留既有 MainPage WMC1506 警告）；版本门禁 0.53.6 / 0.53.6.0 通过。真实 WinUI 桌面操作验收待安装后进行。

## 0.53.3（修复第一方 Codex Responses 瞬态 ResponseEnded 触发 502 与客户端重连）

- 修复连接 Codex 后调用第一方模型（如 6.1 Sol / gpt-6.1-sol）因上游在响应头到达前提前断开连接（`ResponseEnded`）导致网关直接返回 502 并触发 Codex 客户端 5 次连续重连的问题：在 `CodexResponsesExecutor` 中引入请求级发送预算（单请求上限 3 次，1s、2s 退避），识别 `HttpRequestException` 与 `HttpIOException` 中的 `ResponseEnded`，仅在响应头到达前自动有界重试。
- 401 Unauthorized Token 刷新与传输重试统一受单请求最多 3 次发送预算约束，防止重试扩散；竞争池候选调用显式禁用传输重试，避免影响竞争选择行为；流式已开始向下游交付字节后禁止重试重放。
- 新增 `CodexExecutionCapture`、`CodexTransportException` 与 `CodexUsageAttemptMapper`：将各轮发送尝试（耗时、状态码、失败原因）完整记入 `UsageLedger`，仅将最终成功轮次标记为 `IsWinner`，使第一方请求审计与诊断信息完整透明。
- 无数据库迁移。新增 `CodexResponsesExecutorTests` 传输重试、混合预算、禁重试回归测试与 `CodexUsageAttemptMapperTests` 单元测试。

## 0.53.2（修复供应商改名后 Codex 旧别名 404）

- 修复网关连接 Codex 后调用 Antigravity OAuth 的 Gemini 模型报 `unexpected status 404 Not Found: No enabled exposed model exists for 'llmgw_codex_...'`：供应商显示名称变更（本机 `Antigravity OAuth` → `Gemini OAuth`）会让隐式公开 ID `供应商名称/模型名称` 随之改变，而 Codex 根 `model` 里保存的是按旧名称生成的解码别名，无法再命中任何当前模型（供应商 ID 仍是 `provider-builtin-antigravity-oauth`）。
- 在 `GatewayCatalog.FindEnabledByPublicModelId` 的别名解码路径上新增改名容忍解析：旧别名解码后按“模型段”（首个 `/` 之后）在当前隐式模型中唯一匹配；若别名尾部带稳定的 ` [供应商ID/模型ID]` 后缀，则直接按稳定身份解析。唯一命中才接受，多候选或不可确定时保持原 404 语义。
- 仅放宽别名（`llmgw_codex_*`）解析；显式公开 ID、竞争池 ID、旧格式与上游 ID 兼容查找、哈希别名行为均不变。不改动 Codex 根 `model` 写入逻辑（该行归 Codex 模型选择器所有，被 `HashManagedRootSettings` 排除在完整性哈希外），不动供应商/模型/竞争池数据。
- 无数据库迁移。新增 4 项回归：供应商改名后旧别名解析、模型名同时变化 fail-closed、身份后缀解析、模型段歧义 fail-closed。

## 0.53.1（修复 Antigravity Gemini Responses 频繁重连）

- 修复 `HttpIOException(ResponseEnded)` 在 Antigravity `HttpClient.SendAsync` 阶段没有进入现有重试分支，导致 Codex Responses 请求返回 502 并触发客户端重连：识别 `HttpRequestException` 与 `HttpIOException`，在单请求共享预算内最多发送 3 次，仅对响应头到达前的 `ResponseEnded` 以 1 秒、2 秒退避重试。
- 保持取消、其他传输异常、聊天池候选和模型测试的既有重试边界；上游每轮发送和失败原因均进入请求级捕获及 UsageLedger，多轮结果不重复计入 token。
- 修复流式响应已开始输出后追加非 SSE 上游错误正文的问题；保留已捕获的部分 token 与首次有效输出时间用于取消/失败记账。
- 无数据库迁移。新增 `HttpIOException(ResponseEnded)` 发送重试、UsageLedger 多轮记账和 SSE 后续非 SSE 正文隔离回归。

## 0.53.0（内置 CommandCode 供应商专属适配、瞬态 400 有界重试、灵感评审模型保存修复）

- 新增内置供应商 CommandCodeApiKey = 8：支持卡片展示、专属目录导入（获取 /models 端点并自动识别端点协议与上下文窗口）、就地平滑升级旧版 CommandCode 配置，不破坏已有模型与公开模型映射。
- 解决连接 Codex 调用 CommandCode DeepSeek-V4.1-Flash 偶发报错 invalid_request_error 400 且附带 	race_id 的问题：在共享上游客户端引入专属请求策略，对目标模型精确判定空 code 瞬态 400 错误，在 64KB 探测上限内无损还原响应流，并执行最多 2 次有界延迟重试（1s、2s）；错误 trace 和每轮 attempt 准确记账至 UsageLedger。
- 修复“灵感评审模型”下拉菜单选择后无法保存的问题：修复 RefreshInspirationReviewModelComboAsync 在 finally 块中未重置 _updatingInspirationReviewModel 导致后续 SelectionChanged 被误屏蔽的缺陷；增加锁串行化、选择保存失败时自动回滚 UI 及大小写无关匹配。
- 跨模型协议适配层接入统一执行上下文与 x-cmd-zdr 隐私标头透传；竞争池候选与单次测试记账支持多轮尝试精确展开，并屏蔽 TTFT 缓存命中时的重复记账。
## 0.52.8（竞争池拖拽重做、底栏单行、Codex 0.160.0 模板兼容）

- 竞争池拖拽不再调用 WinUI 原生 `StartDragAsync` / `DataPackage` / `DropCompleted`。三个手柄改为由根元素捕获指针，超过 8 DIP 后显示独立覆盖层卡片预览并降低源卡片透明度；鼠标松开后沿用现有排序规则持久化，成功才更新集合。Esc、指针取消、捕获丢失、页面卸载和尺寸变化会清理会话，连续拖动不会锁死或残留预览。
- 竞争池底栏去掉 720 DIP 以下的第二行切换，未知能力、内部调用、删除、启用始终单行；操作组右对齐，窄于 440 DIP 时整条底栏局部横向滚动，避免开关被压扁或文字重叠。
- 当前用户 Codex 客户端为 `0.160.0`，配置模型 `gpt-6.1-sol` 的 `instructions_template` 为 21769 字符、SHA-256 `E1BDD4F8F0DF4B20F4A0FFC8A861CE819DF45325D8CECDFB92E80379CF8D142E`。将该实测指纹加入 Antigravity Codex 指令归一化表，修复同会话第二轮 Gemini 仍发送完整模板所引发的 429；旧版 `0.157.1` 指纹保持兼容。
- Antigravity 对 `RESOURCE_EXHAUSTED` 但未返回 `RetryInfo` 的瞬时限流，最多在请求内退避重试到 3 次；明确额度耗尽、容量耗尽或长等待仍立即按原安全 429 返回。
- 增加四轮第一方/Gemini 交替回放稳定性回归、Codex 0.160.0 指纹断言、瞬时限流重试回归和控件内拖拽状态回归。

## 0.52.7（修复竞争池连续拖拽与操作区布局）

- 修复拖拽手柄“拖两次后失效”：会话状态新增活动会话准入和 `DropPending` 阶段，`Pressed/Starting/Dragging/DropPending` 未收尾前拒绝新的按下，不再用新 token 覆盖旧会话。
- 将原生 `StartDragAsync` 完成和异步 `Drop` 处理完成拆成两个独立标记，只有两者都结束才原子提交排序结果并释放会话；`DropCompleted` 也可作为原生结束的兜底信号，避免事件顺序差异造成锁死。
- 成员排序持久化结果通过 `RacePoolReorderResult` 交给控件，在拖拽会话完全结束后才调用 `ApplyPool`；池排序成功后才执行视觉移动，拖拽期间不再重建成员集合。
- 竞争池底栏改为两列网格：删除和启用操作区靠右；竞争组和保底组的拖动手柄移到删除按钮左侧，窄屏下也保持右侧相邻排列。
- 增加连续三会话、Drop 先于原生结束、原生先于 Drop 结束和无 Drop 路径的状态机回归；定向 9/9、App Release 编译 0 错误。全量测试结果见本轮交付记录。

## 0.52.6（修复竞争池拖拽阈值状态与异步放下生命周期）

- 根因修复：`MoveHandleAsync` 原先在位移未达到 8 DIP 前就把会话从 `Pressed` 改为 `Starting`；首次轻微移动会返回，后续移动因状态不再是 `Pressed` 永远无法启动拖拽。现在由 `RacePoolDragSessionState.TryBeginStarting` 同一步完成阈值判断和状态转换，阈值内移动保持 `Pressed`，超过阈值后只启动一次。
- 指针捕获不再把 `CapturePointer()` 的 `false` 直接视为失败：先按 `PointerId` 检查手柄当前捕获集合，只有未持有该指针且捕获失败时才取消本次按下；诊断日志记录 `capture-failed` 与 `already-captured`。
- 池与成员 `Drop` 处理器在首次异步等待前设置防重入、取得 `GetDeferral()`，并在 `finally` 以发起会话令牌清理和完成 deferral；`DropCompleted` 在保存进行中不会提前清除会话。
- 拖拽预览改为定位明确的 `PoolCardBorder` / `MemberCardBorder`，不再用“第一个祖先 Border”的模糊规则；未改变排序规则、持久化接口或响应式布局。
- 回归覆盖阈值内 3 次移动后仍可越界启动、旧令牌隔离和原有排序校验；定向测试 18/18、App Release 编译 0 错误。现场鼠标拖动需安装 0.52.6 后验收。

## 0.52.5（修复竞争池手柄拖拽启动链）

- 替换 0.52.4 的错误修复方式：`Button` 的普通 `PointerPressed` 注册可能收不到已被按钮标记处理的输入，且 `CanDrag="True"` 与手动 `StartDragAsync` 会争用同一指针；“补齐 CanDrag”并不能解决现场拖不动的问题。
- 三个手柄统一在 `Loaded` 时通过 `AddHandler(..., handledEventsToo: true)` 注册按下、移动、释放、取消和捕获丢失事件，卸载时成对移除；关闭自动 `CanDrag`，只保留单一路径的手动启动。
- 引入 `RacePoolDragSessionState`（`Idle/Pressed/Starting/Dragging`）和每次按下唯一令牌；旧异步回调不能清理新会话，拖出列表再移回不会丢失上下文，启动异常或空返回值会安全回收。
- 拖拽预览改为可选增强：位图渲染失败时保留默认拖动视觉，不再取消排序；`Drop` 增加保存中防重入，成员保存后只以主页面快照为准，避免旧成员引用二次移动。
- 增加 `RacePoolDragSessionStateTests`（3 项），定向测试 17/17 通过；Release 编译 0 错误。现场真实鼠标拖拽仍需安装 0.52.5 后验收。

## 0.52.4（修复竞争池手柄拖拽启动失败与候选列表显示已关闭供应商模型）

- 修复竞争池手柄拖动无响应：
  - 根因：手柄按钮未显式声明 `CanDrag="True"`，且在进入 `MoveHandleAsync` 后于 `StartDragAsync` 调用之前过早触发了 `handle.ReleasePointerCapture`，导致系统立即引发 `PointerCaptureLost` 并提前清空拖拽会话（`ClearDragState`）。
  - 修复：补齐 `PoolDragHandle` 与 `MemberDragHandle` 的 `CanDrag="True"` 声明；调整释放捕获与启动时序，确保在会话构建并启动拖拽时才移交控制权。
- 修复添加竞争池模型候选弹窗展示已关闭供应商模型：
  - 根因：`RacePoolPickerCatalog.Build` 之前未在 `Where` 阶段前置排除 `provider.Enabled == false` 的供应商模型，且调用 `IsSelectableForRacePool` 时硬编码了 `providerEnabled: true`。
  - 修复：在 `RacePoolPickerCatalog.Build` 中严格限定仅包含已启用的供应商模型（`provider.Enabled && !RetiredProviderIds.Contains(...)`），并将真实的 `model.Enabled` 与 `provider.Enabled` 传入规则判定；已关闭的供应商及其模型不再出现在选择列表中。
- 补充单元测试断言覆盖，全量测试 1160/1161，Release 编译 0 错误。

## 0.52.3（竞争池拖拽与布局重构、内部模型选择修复、OpenAI OAuth 模型导入）

- 将竞争池生产列表替换为独立 `RacePoolView` 控件：
  - 关闭原生 `CanDragItems` / `CanReorderItems`，改用显式拖拽手柄、局部会话令牌和源卡片坐标锚点；
  - 跨竞争池、跨竞争组/保底组的拖放直接拒绝；只有持久化成功后才移动集合，拖出池外或拖到卡片上方不会清空 UI；
  - 成员顺序更新不再对 `ObservableCollection` 执行破坏性 `Move`，保存后按新顺序重建集合，避免容器生命周期断裂、卡片下移和上方空白。
- 竞争池页面宽度与卡片布局自适应：
  - `racepools` 页面不再受 1120 宽度上限约束；
  - 成员卡片在窄宽度下使用两行响应式布局，文字列可收缩，删除操作不再挤压模型名称；
  - 增加隔离 WinUI 夹具的宽/窄截图验证。
- 修复内部调用开关与内部模型候选：
  - 开关事件携带池和映射 ID，经 `RacePoolMutationCoordinator` 读写最新 `race_pools` 快照，持久化 `EnableInternalReuse` 与 `AllowUnknownCapabilities`；
  - 保存后立即刷新识图模型和灵感评审模型下拉项，并保留内部模型的严格可用性判断。
- 修复 OpenAI OAuth 模型不可添加：
  - 统一由 `RacePoolPickerCatalog` 构建候选，停用供应商/模型仍可见可选，已存在成员和孤儿引用不可选；
  - 选择器新增“从供应商导入模型…”入口，导入后重新打开并读取最新快照；
  - 增加 CodexOAuth 供应商候选回归测试与选择器/协调器持久化测试。
- 全量测试 1160/1161（唯一失败为沙箱 loopback `HttpListener` 句柄限制），Release 全解编译 0 错误。版本号 0.52.3 / 0.52.3.0。

## 0.52.2（初次修复竞争池拖拽、内部调用与 OpenAIOAuth 准入；现场验证后由 0.52.3 重构）

- 修复拖动排序卡片超出竞争池范围导致 UI 异常或所有卡片清空：
  - 根因：成员 ListView 缺少 `Tag="{x:Bind}"` 导致 `DragItemsCompleted` 事件丢失卡片上下文；此外 `ApplyPool` 在排序后执行全量集合 `Clear()` 与重新 `Add()`，破坏了正在进行的原生拖拽容器并触发全量重建。
  - 修复：为竞争组和保底组 ListView 补齐 `Tag="{x:Bind}"`；`ApplyPool` 升级为原地差量同步（`SyncMembers`），按成员 ID 智能复用卡片、就地 `Move`/`Insert`/`Remove`，彻底杜绝拖出池外或跨卡片高度时 UI 异常与容器元素清空。
- 修复拖动时鼠标在模型卡片内的相对位置与悬停锚点偏移跳动：
  - 确保成员卡片在拖拽开始与完成生命周期中保持稳定上下文与正确的容器归属，消除容器重新绑定导致的像素跳跃。
- 修复内部调用开关自动关闭及识图模型/灵感评审模型无法选择竞争池映射模型：
  - 根因：“未知能力”与“内部调用”`ToggleSwitch` 缺失 `Tag="{x:Bind}"`，导致 `UpdateRacePoolSetting` 中因 `toggle.Tag is not RacePoolCard` 直接早退、从未将配置保存至 SQLite。
  - 修复：补齐 `Tag="{x:Bind}"`；开关切换时支持防重入，重新加载最新配置并更新数据库 `race_pools.EnableInternalReuse` 与 `AllowUnknownCapabilities`；保存后直接更新卡片并联动触发 `RefreshVisionModelComboAsync` 与 `RefreshInspirationReviewModelComboAsync`，并在网关重载后立即使“识图模型”与“灵感评审模型”列表中正常出现已开启内部调用的竞争池模型。
- 修复竞争池无法添加来自 OpenAIOAuth（CodexOAuth）供应商模型：
  - 规范并统一 `RacePoolUiRules.IsSelectableForRacePool` 准入规则，明确兼容 OAuth 供应商（免 API Key）与标准 API Key 供应商；
  - 确保 OpenAIOAuth 导入的启用模型能够稳定出现在“添加模型”候选列表中，并补充持久化与候选测试。
## 0.52.1（调整竞争池删除按钮右对齐至启用开关左侧）

- 竞争池卡片底栏布局优化：
  - 将竞争池底部的“删除”按钮从左侧属性区（“未知能力”、“内部调用”）调整至右侧操作区；
  - 放置于“启用”开关联动组的左侧，并设置合理间距（16px）防止日常操作误触；
  - 保留原有绑定与防穿透事件处理，WinUI 编译 0 错误，全量单元测试通过。
## 0.52.0（解除模型测试思考预算限制、放宽竞争池成员准入条件）

- 删除模型测试中的思考预算限制：
  - 移除 `ModelTestService` 与 `AntigravityOAuthModelTestService` 在文本、推理、工具调用、视觉与视频测试探针中硬编码的 `max_tokens` 限制（原 16/32/64/128/256/512 等）；
  - 移除视觉测试探针中对 `finish_reason == "length"` 判定为 `output_budget_exhausted` 的历史分支，消除极小预算被思考 Token 耗尽导致的测试假死或误判，允许带推理能力的模型自然完成思考并输出测试答案；
  - Anthropic Messages 与 Responses 适配层继续提供规范与模型默认边界兜底。
- 放宽竞争池创建与启用条件：
  - 竞争池卡片启用状态判断调整为竞争池（竞争组）与保底池（保底组）中任意池存在至少一个已启用的成员模型即可启用；
  - 移除成员时保持启用的校验同步放宽为任意组存在有效成员即可，避免仅删除竞争组成员但保留保底组成员时被错误停用；
  - 提示文案与校验同步更新。
- 补充仅配置保底组时的竞争池无缝执行回归测试，全量单元测试通过，WinUI 编译 0 错误。

## 0.51.2（将 OpenAI 账户额度保护拦截报错改为自然语言英文纯文本）

- 优化 OpenAI 账户额度保护拦截体验：
  - 此前额度保护触发（剩余额度 < 3%）时返回 `application/json` 与 `OpenAiApiErrorResponse` 结构体，导致客户端无法提取自然语言、以系统级报错展示未转义的 JSON Unicode 乱码（`unexpected status 409 Conflict: {"Error":{"Message":"\u8D26\u6237..."}}`）；
  - 现改为直接返回 `text/plain` 纯文本英文自然语言：`OpenAI account quota remaining is {X}% in the current cycle (below 3% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.`；
  - 消除冗余机器结构与转义字符，使客户端呈现清晰易读的人类语言错误提示，同时保留 HTTP 409 Conflict 阻断语义。
- 无数据库迁移。更新 CodexResponsesExecutorTests 测试，全量相关测试通过。

## 0.51.1（修复侧边栏 Antigravity 额度卡片从无到有突然出现）

- 修复侧边栏成本页额度卡片刷新顺序：此前每个供应商的"上次记录恢复"与"实时刷新"在同一个串行循环里交替执行，排序在前的 OpenAI 实时网络请求会阻塞排在后面的 Antigravity 恢复上次快照，导致 Antigravity 卡片先以"尚未获取额度"占位、随后从无到有突然出现。
- 现在先一次性读取并应用所有供应商的上次快照，再统一发布卡片并逐个实时刷新；两张卡片都会先显示上次数据，与 OpenAI 额度卡片机制一致。
- 无接口、算法、数据库或版本行为改动。隔离 WinUI 夹具 A/B 验证：修复前调用顺序为 `Saved:OpenAI → Refresh:OpenAI → Saved:Antigravity → Refresh:Antigravity`（判定 FAIL），修复后为 `Saved:OpenAI → Saved:Antigravity → Refresh:OpenAI → Refresh:Antigravity`（判定 PASS）。全量测试 1140/1140 通过，WinUI Release 全解编译 0 错误。
## 0.51.0（解决两个 OAuth 供应商额度推算条件过严问题、引入三级结果机制与分项容错计价）

- 解决 OpenAI (Codex) 与 Antigravity 两个 OAuth 供应商额度推算条件过严、一票否决导致界面无法显示金额：
  - 引入推算结果三级判定机制：**完整参考**（数据完备、归属清晰）、**保守参考**（存在部分计价、未知调用或微小变化，但有正数已知成本和有效变化）、**历史参考**（当前周期未形成有效估算时平滑继承同账号同套餐的最近有效结果）；
  - 取消对缺少输出/缓存价格、未归组网关调用的直接否决：在 `SqliteProviderQuotaUsageReader` 中增加 `ReadQuotaPricingEvidenceAsync` 分项成本拆解读取，已知分项尽可能累计，未知项与未归属项准确记录为缺口与警告；
  - 增加重置时间漂移 30 秒容错容差（`OAuthQuotaReferenceCalculator`）：避免由于服务端毫秒或秒级漂移导致原本连续的额度观测被错误截断；
  - 放宽有效额度变化率阈值（常规 0.5%，低门槛 0.1%），微小变化标记为保守参考并降级置信度，不再直接拒绝计算。
- 修复 Antigravity 响应转换丢失思考用量导致总 token 无法解释的问题：
  - 在 `AntigravityResponseAdapter.ConvertUsage` 中正确解析与透传 `thoughtsTokenCount`，遵循官方 `completion_tokens = candidates + thoughts` 计价口径，并在 `completion_tokens_details` 中提供 `reasoning_tokens`。
- 界面展示升级：
  - 金额统一规范标记为 `(≈¥金额)`、`(≈¥金额·保守)` 或 `(≈¥金额·历史)`；Tooltip 提供时间跨度、观测变化率、已知成本及审计提示。
- 无数据库迁移。新增分项计价回归与思考 token 协议测试，全量测试 1139/1140（唯一已知沙箱 HttpListener 句柄限制失败），WinUI Release 全解编译 0 错误。
## 0.50.0（OpenAI 额度保护、Antigravity 取额与估算分离、放宽灵感评审机械校验）

- 新增 OpenAI 额度保护机制：
  - 在“连接”页面的“OpenAI”生态卡片中新增“OpenAI 额度保护”开关（默认启用，配置键 Codex.QuotaProtectionEnabled），支持网关热重载生效；
  - 在第一方请求统一执行入口 CodexResponsesExecutor 中增加前置防护：若开关开启且该账号最新快照中任一有效窗口剩余额度 < 3%，自动拦截上游请求并返回 HTTP 409（openai_quota_reserve_blocked），避免账户额度清零导致客户端发送键被禁用；恰好 3% 或以上放行。
- Antigravity 详情页“获取额度”与“推算额度”职责彻底分离：
  - 服务端 AntigravityOAuthQuotaService.ReadAsync 剥离附带的估算逻辑，专职负责拉取与记录实时额度快照并返回最新快照；
  - 详情页“获取额度”按钮仅请求实时 /usage 端点；“推算额度”按钮仅请求 /quota-estimate 端点，不再重复触发刷新。
- 放宽灵感评审（Idea Review）机械审核校验：
  - 升级 InspirationReviewAnswerParser.ParseStrict 为宽容解析策略：容忍模型返回的代码围栏（``json ... ``）及前后附带的自然语言文本；
  - 允许 JSON 对象包含冗余字段，提取有效 
eview 字段作为 Markdown 正文；
  - 取消对 Markdown 标题（## 可行性、## 实施注意、## 优化提示词）出现顺序与独占一行的硬性校验；
  - priority 缺失、格式异常或为 null 时不再导致评审失败，自动按建议为空处理并保留灵感当前优先级；只要正文非空即通过。
- 无数据库迁移。新增 CodexResponsesExecutorTests 额度保护边界测试，全量测试 1137/1138（唯一已知沙箱 HttpListener 句柄限制失败），Release 构建 0 错误。
## 0.49.11（修复 Codex 连接网关后自动审核报错 guardian review completed without an assessment payload）

- 修复 Codex 0.160+ 自动审核（guardian review）在流式完成时报错 guardian review completed without an assessment payload：
  - 核心根因：网关将 Chat Completions 流转换为 Responses 流（ChatCompletionsResponsesStreamAdapter）时，之前仅将 assistant 消息写入终帧 
esponse.completed.response.output，未在终态前发出对应的 
esponse.output_item.done 事件。而 Codex 的 SSE 处理管道仅从 output_item.done 事件收集已完成的 ResponseItem，终帧中仅提取状态与 Token 计数，导致 Codex 未能把模型输出的评审判定（JSON 或文本）识别为合规消息并提取最终 last_agent_message。
  - 修复方案：在 ChatCompletionsResponsesStreamAdapter.Complete 终态收敛逻辑中，当已生成 assistant 消息时，统一在 
esponse.completed 之前补发带有完整输出文本的 
esponse.output_item.done 事件，并在 output_index 中准确映射消息在 output 数组中的真实下标。
  - 路由兜底补齐：将 RequiresStructuredTextOutput 判定逻辑设为 internal，接入 Antigravity（AntigravityResponsesAdapter）和竞争池（RaceResponsesRelay）的流式桥构造中，确保所有通过 ChatCompletions 适配器桥接的 Responses 流均具备结构化输出/思考内容兜底与空输出失败防护。
- 无数据库迁移。定向测试与回放存储测试全部通过，全量测试 1130/1131（唯一已知沙箱 HttpListener 句柄限制失败）。

## 0.49.10（修复 Codex 调用 Gemini 请求被误记为失败）

- 修复在 Codex 中调用 Gemini/Antigravity 模型在完成输出后因连接断开或尾部异常被网关误记为失败请求（499/502）：在 Antigravity Responses 流式转发链路中引入下游交付追踪器（ObservedResponsesWriteStream + ResponsesDeliveryTracker），只有在成功将完整 
esponse.completed 事件写入客户端后才确认成功。
- 遵循终态判定优先级：在已成功交付完整完成事件后，后续的连接关闭、网络断开或取消异常不再将请求覆盖为失败，正确记录为 Succeeded 并保留 tokens 与用量；完成事件交付前发生的客户端取消记为 Cancelled (499)，传输异常记为 Failed (502)。
- 引入请求级执行捕获容器 AntigravityExecutionCapture：在流式过程中实时捕获账号 scope 和 usage tokens，并在协议异常时标记 ProtocolFailed，防止异常路径丢失已解析用量或账号信息。
- 修复 Antigravity Responses 路径响应格式标记：将原来固定的 ResponseStreaming = false 改为按实际流式状态传递，确保流式压缩及后续回放存储正确识别。
- 无数据库迁移。新增 ObservedResponsesWriteStreamTests（4/4）与 AntigravityResponsesUsageAccountingTests（5/5），覆盖正常完成、完成后取消、完成后断开、完成前取消及完成前断开场景。
- 安装器产物：rtifacts/LLMGateway-Setup-0.49.10.exe（81,752,033 字节，FileVersion 0.49.10.0，SHA-256 D7C7F63AC7DFDFB84F5AE03E1CA3F0BCECA30795D4244F229B8B469E403B64AA）；仅编译、未运行或安装。
## 0.49.9（第一方自洽工具回合回放修复）

- 修复网关重启、回放缓存淘汰或单轮过大导致历史快照不可用后，Codex 第一方模型继续工具回合仍返回 `409 native_tool_context_unavailable`：在目标为第一方 OAuth 路由且当前请求自身包含完整成对关系（reasoning、工具调用、对应工具结果同在一个 `input`）时，允许原样恢复客户端回放的原生 reasoning。
- 工具调用身份识别从仅 `function_call` 扩展到 `custom_tool_call`，工具结果同步识别 `function_call_output` 与 `custom_tool_call_output`，覆盖 code-mode/namespaced 工具。
- 边界保持：第三方路由继续剥离 reasoning；只要同一认证分区内已有其他存储路由拥有该 `call_id`，继续 fail-closed；并行工具共享 reasoning 仍只恢复一次。无数据库迁移。
- 新增四项回归：重启后完整 function 工具回合恢复、完整 custom 工具回合恢复、不完整混配回合仍拒绝、其他存储路由拥有同一 `call_id` 时仍拒绝。
- 验证状态：定向 31/31、本机回环权限全量 1122/1122 通过；Release 全解构建 0 错误（仅保留既有 WMC1506、测试 CS8602 与离线 NuGet 元数据警告）。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.9.exe`（81,742,117 字节，FileVersion 0.49.9.0，SHA-256 `7A42D26B1802ECBA8D277A9951C47E93F046710E38CFCBCF83C7E0B0AA70C4C7`）；仅编译、未运行或安装。

## 0.49.8（第一方 reasoning 旁路缺失恢复修复）

- 修复 Codex 连接网关后使用第一方模型时，旁路 reasoning 缓存因重启、容量淘汰或未捕获而缺失，网关把客户端原样回放的原生 reasoning 当成不可用上下文并返回 `409 native_tool_context_unavailable`。
- 恢复条件保持最小边界：同一认证分区、同一来源路由的历史快照必须证明该工具 `call_id` 属于当前路由；第三方路由继续剥离 reasoning，其他来源或冲突路由继续返回 409。并行调用共享的 reasoning 只恢复一次。
- 新增四项回归：旁路缺失恢复客户端 reasoning、并行调用去重、第三方路由不转发、仅其他路由拥有工具调用时保持 fail-closed。无数据库迁移。
- 定向 27/27、相关 54/54、全量 1118/1118 通过；Release 全解构建 0 错误（仅保留既有 WMC1506 与测试 CS8602 警告）。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.8.exe`（81,747,392 字节，FileVersion 0.49.8.0，SHA-256 `F71765AC3311D9664433B5641543F66CC32535711BA7D2B15509AFB13FB9D536`）；仅编译、未运行或安装。

## 0.49.7（Codex Responses Lite additional_tools 工具传递修复）

- 修复连接网关后使用 `gpt-6-luna` 等 `tool_mode = code_mode_only` 模型时上游看不到工具列表的问题：当前请求 `input` 中的 `additional_tools` 现在保留在上游请求中，同时仍从便携历史快照中排除，避免后续回合重复继承。
- Responses→Chat Completions 适配器可识别 `input.additional_tools` 的工具声明，完成 namespace/custom 工具映射、控制项过滤和身份去重；原生 Responses 上游继续使用原始 `additional_tools` 语义。
- 新增两项回归：请求级工具提升与历史隔离；`additional_tools` 中 `custom/exec` 的 Chat 注册、调用与原始名称回传。
- 定向 30/30、相关 55/55、全量 1114/1114 通过；Server 与测试项目 Release 编译 0 错误。无数据库迁移。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.7.exe`（81,739,294 字节，FileVersion 0.49.7.0，SHA-256 `06125B563E6F6899D1B417020D7EFE7338F4E6088555041074382227621B1D8F`）；仅编译、未运行或安装。

## 0.49.6（Codex 恢复请求的托管搜索与本地 Shell 回放兼容修复）

- 修复 Codex 重连或全量历史恢复请求包含 `web_search_call`、`item_reference`、`local_shell_call(_output)` 时网关返回 `409 unsupported_conversation_replay`：便携回放存储沿用 v0.26.2 已确认的策略，跳过这些上游无法复现的服务器侧条目；可见 message、function_call 及其结果继续完整回放。
- 响应快照同样跳过托管搜索/本地 Shell 条目，避免包含 `web_search_call` 的回合保存失败并中断后续 `previous_response_id` 续聊。
- 新增两类回归：全量恢复输入过滤；托管搜索回合存储与可见消息回放。无数据库迁移。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.6.exe`（81,716,829 字节，SHA-256 `895BFAB45D40A645B34B2291522177BA3FD5C10E6C073516C170FCFB76732F9C`）；安装器仅编译，未运行或安装。

## 0.49.5（灵感需求合并页提示词 Markdown 渲染与一键复制）

- 侧边栏灵感“需求合并”页面的展示框支持 Markdown 渲染：将只读 `TextBox` 替换为带有纵向滚动的 `MarkdownTextBlock`，原生支持标题、列表、粗体、斜体、引用、代码块与行内代码的富文本展示。
- 提供安全降级与复制：复用安全 Markdown 渲染器，右键支持“复制选中文本”与“复制合并提示词原文”；在卡片顶部增加独立的“复制”按钮，一键将完整 Markdown 提示词拷贝到剪贴板；尚未生成时展示弱化占位文本。
- 无数据库迁移；定向与全量自动化测试通过，WinUI Release 编译 0 错误。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.5.exe`（81,734,434 字节，SHA-256 `24410FA951A237F643C2FAD7F78BF42E31770C5D050EEC7DF121D44C49EEAF74`）；安装器仅编译，未运行或安装。

## 0.49.4（跨模型上下文原生 reasoning 流式回放修复）

- 修复 Codex 使用第一方模型续写跨模型工具调用时可能返回 `409 native_tool_context_unavailable`：Responses 流式回合现在会从 `response.output_item.done` 恢复终帧缺失或截断的 `reasoning`、`function_call` 等输出条目。
- 流式完成事件顺序作为回放顺序，终帧只补齐缺失条目；message 按角色与文本去重，reasoning 与工具调用按身份归并，避免独立 reasoning 落到工具调用之后或产生重复消息。
- 原 SDK/协议限制不变：原生 reasoning 仍按来源路由与认证分区隔离，不发送给第三方模型；工具调用与工具结果的语义历史回放保持原行为。无数据库迁移。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.4.exe`（81,725,778 字节，SHA-256 `9A5492DE251F50357EDA124379E0D2AADA6089C7EF6E31077036B342DCB82808`）；安装器仅编译，未运行或安装。

## 0.49.3（自动审核响应载荷修复与 GPT OAuth 高级配置内嵌）

- 修复 Codex 经网关调用第三方审查模型时出现 `Automatic approval review failed: guardian review completed without an assessment payload`：Responses→Chat Completions 流式适配现在识别数组形式的 `content` parts 与单条 `message` 终帧，避免上游已经返回文本却未生成 assistant message。
- 对结构化输出请求，若上游只把 JSON 放在 `reasoning_content`／`reasoning` 且没有普通文本，则将其提升为可解析的 assistant 文本；若整个回合既无文本也无工具调用，则返回明确的 `response.failed`，不再以空 `response.completed` 冒充成功。
- “连接”页 GPT OAuth 高级配置由弹窗改为内嵌表单：内置参数开关、端点与凭据字段、scope、Responses endpoint、originator、User-Agent、协议 revision / profile id 可同屏编辑；提供“保存高级配置并热重载”和“还原已保存配置”，进入连接页时自动填充当前配置。
- 非结构化请求与其他适配调用方保持原有行为；无数据库迁移。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.3.exe`（81,751,635 字节，SHA-256 `B39633A620BEA4EDF461F6F36DF20ADE0AB28E999D1F88F31A5F30060C74E6AF`）；安装器仅编译、未运行或安装。

## 0.49.2（“连接”页面控件规整与折叠优化）

- 移除 Codex 连接功能重合的重复按钮：将原“连接 Codex 并同步模型”与“刷新模型目录”双重堆叠按钮合二为一，未连接时显示“连接 Codex 并同步模型”，已连接时动态切换为“同步模型目录”，与“恢复 Codex 原配置”形成规整的左右对齐操作栏。
- 重整 Microsoft To Do 登录与导出控件：按登录状态智能切换按钮与面板，未登录时仅展示突出的“连接 Microsoft To Do”按钮；已登录后展示导出目标清单下拉框以及“刷新清单”与“清除登录凭据”并排按钮，杜绝未登录时的置灰与废按钮占位。
- 控件边缘对齐：规整 DSH 思考强度同步的输入框布局，Provider 路由 ID 与 Profile 配置文件输入框统一拉伸对齐。
- 冗余文字说明折叠化：将 Codex 接入安全机制、子代理规则优先级、GPT OAuth 高级覆盖、DSH 安全备份机制及 Microsoft To Do 导出限制说明全部收纳为折叠面板（Expander），显著简化首屏信息负荷。
- 无数据库迁移。

## 0.49.1（启动闪退修复）

- 修复“连接”导航的无效 `Icon="Connect"` 导致主页面初始化时 XamlParseException 和启动闪退；改用显式 `SymbolIcon Symbol="Link"`。
- 无数据库迁移；保留 0.49.0 的连接页面和卡片整合。

## 0.49.0（“连接”页面独立重构与卡片整合）

- 新增“连接”主导航页面（Connections），将原设置页中的客户端集成、本地服务端点与外部协同卡片集中管理，支持导航拖拽排序和切页自动刷新。
- 卡片重新梳理与合并：
  - 本机地址卡片置顶作为基础端点入口；
  - 将原“Codex 模型选择器”（含上下文兼容、模型同步/刷新/恢复原配置及内嵌的“子代理默认配置”）与“GPT OAuth 高级配置”合并为统一的“OpenAI”卡片；
  - “DSH 思考强度同步”与“Microsoft To Do”卡片依次排布；
  - “设置”页精简聚焦为系统与应用行为设置（窗口托盘、开机自启、请求正文记录、关于）。
- 无数据库结构迁移。自动化测试与 Release 构建通过。

## 0.48.0（Codex 子代理默认配置接管）

- 新增 Codex 子代理默认配置接管功能（第一阶段）：网关管理默认子代理配置，精准写入/恢复 config.toml 中 [agents] 表的 default_subagent_model 与 default_subagent_reasoning_effort。
- 支持“跟随主代理”及“固定模型”模式，写入所选模型的实际 Codex catalog slug；支持“自动”与所选模型支持的思考强度档位。
- 状态生命周期管理（未接管、已写入待重启、存在覆盖、已验证），支持静态覆盖检测与 UsageLedger 请求证据核验。
- 独立恢复机制：提供“恢复子代理原配置”，不影响主模型配置；网关选项持久化于 Codex.SubagentConfiguration。

## 0.47.0（跨模型工具项 ID 归一化与自定义工具回放）

- 修复 Codex 跨模型工具调用身份：分离工具项 ID (c_ / ctc_) 与上游真实 call_id。
- CodexResponsesRequestNormalizer 增强：修复第一方发送体中旧工具项 ID 格式，防止报 Invalid input id。
- ResponsesConversationReplayStore 语义回放支持 custom_tool_call 与 custom_tool_call_output。
- 纳入 Antigravity 紧凑模板 SHA-256 替换及顶层指令生命周期修正；无数据库迁移。
## 0.46.1（Codex Responses system 消息兼容）

- Codex OAuth 发送前将 `input` 中 `type=message` 或省略 `type` 的 `role=system` 映射为 `developer`，解决开启跨模型上下文兼容后当前请求指令被第一方拒绝的问题。
- 转换仅作用于 input 消息角色，保留原位置、正文和其他字段；工具调用、工具参数、用户/开发者消息以及第三方上下文快照不改变。继续移除 Codex 不支持的 `max_output_tokens`。
- 新增归一化边界与最终 HTTP 请求体回归测试；无数据库迁移。
- 验证、构建、安装器和远端状态见 `HANDOFF.md`。

## 0.46.0（Anthropic Messages 双向协议）

- 新增 `UpstreamProtocol.AnthropicMessages`、供应商/模型协议选择和 `/v1/messages` 下游入口；原生 Messages 请求保留 `anthropic-version`、`anthropic-beta` 和原始消息结构，上游统一使用 `x-api-key`，下游同时接受 Bearer 与 `x-api-key` 且拒绝两者不一致。
- Direct、竞争池、Chat Completions 与 Responses 路径均已接入：原生 Messages 优先透传，跨协议请求转换消息、工具、图片、停止原因和错误信封；流式转换不补造终止事件，缺少 `message_stop`、`message_delta.stop_reason` 或 Chat `finish_reason` 的响应不会记为成功。
- Anthropic usage 按累计快照合并缓存读写、输入和输出 token，并完成 Chat/Responses/Anthropic 三方字段归一化；无法无损表达的 thinking 签名、结构化输出和未知内容块明确拒绝，不静默丢弃。
- `/v1/messages/count_tokens` 在认证后返回 `501 unverified_count_unsupported`，不伪造精确 token 数；`/v1/models` 继续保持现有 OpenAI 目录格式，尚未增加 Anthropic 分页目录协商。
- 包含 0.45.4 全部修复：顶层 Responses `instructions` 仅作用于当前请求，不再写入跨模型会话历史；Antigravity 发送前对完整 Codex 基础模板进行指纹识别并转换为紧凑工程指令。
- 无数据库迁移、无历史数据改写；不修改现有 Chat/Responses 原生路径的默认行为。验证与发布状态见 `HANDOFF.md`。

## 0.45.4（跨模型会话指令生命周期与 Antigravity 发送边界）

- 修正 Responses 回放存储：顶层字符串或数组 `instructions` 只属于当前请求，不再写入可移植会话历史；`input` 中显式提供的 system/developer 消息继续按普通会话内容保留。
- 第一方首轮切换到 Antigravity 时，当前请求指令仍会发送，但上一轮完整 Codex 模板不会被回放；连续切模不会逐轮累积模板。
- Antigravity 发送前新增基于已校验长度和 SHA-256 指纹的完整 Codex 基础模板替换，仅处理 system/developer 文本开头可验证的模板前缀，保留追加的项目/权限指令；未知模板、用户消息、工具内容和签名不修改。
- 新增回放生命周期、模板指纹、CRLF、重复模板、幂等、显式历史保留、适配器发送和非 Antigravity 隔离回归；无数据库迁移。
- 验证与发布状态见 `HANDOFF.md`。

## 0.45.3（Antigravity Codex 兼容指令）

- Codex 模型目录中的 Antigravity 路由现在返回一段紧凑工程指令，目录合并器在网关提供非空兼容指令时覆盖继承的 `model_messages.instructions_template`，不再把完整 Codex 模板发送给 Antigravity。
- 真实 Codex 回归确认：同一模型、工具和输入结构下，完整模板稳定触发 `429 antigravity_rate_limited`；紧凑模板完成两轮真实工具调用，两次均为 HTTP 200，并继续保留 `thoughtSignature` 回放。
- 仅修改 Codex 模型目录的 Antigravity 兼容指令，其他供应商、协议适配、429 分类、数据库结构和用户数据不变；无数据库迁移。验证与发布状态见 `HANDOFF.md`。

## 0.45.2（Antigravity Gemini 3 工具签名回放）

- Antigravity Gemini 3 函数调用响应现在把 `Part.thoughtSignature` 转成 Google Chat Completions 兼容的 `extra_content.google.thought_signature`，并在下一轮请求中还原为对应的 `functionCall` part 字段；带签名的函数调用同时保留 `functionCall.id`。
- Responses 与 Chat 的流式/非流式路径都透传该扩展；网关另以 provider/model/账号为作用域、24 小时且有界的内存缓存保存签名，兼容 Codex 等不保留未知响应字段的客户端。
- 补充非流式、SSE、协议往返和“客户端丢弃未知字段后仍可续聊”的回归。无数据库迁移；验证及发布状态见 `HANDOFF.md`。

## 0.45.1（Antigravity 429 诊断与有限恢复）

- Antigravity OAuth 上游 HTTP 429 现在解析结构化错误状态、`Retry-After` 和 Google `RetryInfo`，并向客户端返回不包含上游正文的 OpenAI 兼容限流错误及安全等待提示。
- 仅 Direct 推理请求在等待不超过 3 秒、且没有明确额度耗尽证据时额外重试一次；竞争池成员、模型测试、长等待和未知错误不自动重试，401 刷新与账号一致性检查保持不变。
- 无数据库迁移；验证及发布状态见 `HANDOFF.md`。

## 0.45.0（可选 Codex 跨模型上下文兼容）

- Codex 模型选择器设置新增默认关闭的“跨模型上下文兼容”。开启后，Responses 会话不论首次请求或压缩由第一方还是第三方模型处理，都使用同一套网关语义历史回放策略。
- 第三方请求只获得可移植的消息、工具调用和网关自产压缩摘要；第一方 Responses 原生 reasoning 状态仅作为有界、按认证凭据和来源路由隔离的旁路状态，恢复给原来源 Codex OAuth 路由，绝不发送给第三方。
- 遇到不可解读的第一方原生加密压缩摘要时明确拒绝跨模型续聊，不以占位内容丢弃上下文。关闭选项时维持现有行为。无数据库迁移。
- 验证及发布状态见 `HANDOFF.md`。

## 0.44.2（Antigravity Gemini 工具 Schema 兼容）

- Antigravity Gemini 的工具参数改由 `parametersJsonSchema` 传递，保留 `$defs` / `$ref`、`oneOf` / `anyOf`、nullable 类型数组和布尔 `enum`，避免被 Google Schema proto 当作不支持字段或错误类型解析。Claude 与其他模型族继续使用原 `parameters` 字段。
- Gemini 工具 Schema 根节点必须为 JSON object；不符合时在本地按工具索引返回 `invalid_request_error`，不发送推理请求。无数据库迁移。
- Antigravity 定向回归包含 Chat/Responses、流式/非流式及 220 工具顺序与复杂 Schema；全量测试 999/999（含本机 OAuth 回环监听）。
- 经用户授权的真实 Antigravity Gemini 上游探测以 `tool_choice=none` 提交 209 个合成工具声明并获成功响应；验证 Schema 接受，不代表 Codex 端到端工具调用验收。
- win-x64 Release 自包含发布、XBF/PRI、版本门禁和安装器编译通过；安装器只编译，未运行或安装。

## 0.44.1（Antigravity 额度卡片排序与中文展示）

- Antigravity 各模型组内将 5 小时限额置于周限额之前，稳定保留未知周期的原顺序，不为缺失周期创建额度卡片。
- 将已知模型组标题、组内模型说明及 5 小时/周额度标题汉化；未知上游文案保留原样。
- 共享额度卡片改用与 OpenAI 供应商详情页一致的 76px 圆环、布局间距和次级背景。额度获取、推算和 OpenAI 额度数据链路未改。
- 侧栏额度定向测试 39/39、全量测试 985/985；WinUI Release、自包含发布、安装器和版本门禁通过。安装器只编译，未运行或安装。

## 0.44.0（Antigravity OAuth 额度参考统一展示）

- 将 Antigravity 周期额度接入已登录 OAuth 账号：供应商详情与侧边栏复用同一动态分组/窗口视图，显示剩余和已用比例、圆环、重置倒计时、方案与账号信息。
- 新增 Antigravity OAuth quota-summary 读取、历史快照和逐窗口额度推算；成本只按 Google SubjectId 的哈希 scope、匹配模型族和完整价格归因。未知模型及迁移前无账号 scope 的请求会阻止推算，避免把不同账号或无法分类的用量混入金额。
- 增加仅回环地址 + Local API Key 的 `GET /admin/oauth/antigravity/usage` 与 `/quota-estimate`；旧 CLI 额度路由返回 410。SQLite migration `202610040022_AntigravityOAuthQuotaHistory` 与 `202610040023_AntigravityUsageAccountScope`；OpenAI OAuth 行为保持不变。
- quota-summary 使用未公开的 Google Cloud Code Assist 内部接口，未找到官方稳定协议文档；需要在真实 Antigravity 账号和新版桌面程序上验收可用性与账号切换行为。
- Antigravity/SQLite/侧栏定向测试 57/57，全量测试 981/981（含本机 OAuth 回环监听）；WinUI Release、自包含发布、安装器及版本/XBF/PRI 门禁通过。安装器仅编译，未运行或安装。

## 0.43.0（Antigravity 官方 CLI 周期额度）

- 侧边栏成本页新增独立 Antigravity 周期额度卡，通过官方 CLI `agy -p /usage --output-format json --print-timeout 90s` 读取报告，按服务端返回的动态分组和周期窗口展示剩余/已用百分比、圆环与重置倒计时。
- 功能默认关闭，需在卡片主动启用并可选择 `agy.exe` 路径；仅当网关运行、请求来自回环地址并携带 Local API Key 时由服务端执行 CLI，不读取或导出网关 OAuth 凭据，不调用 Google 内部额度接口，失败时不自动回退。
- 要求 Antigravity CLI 1.1.11 或更高版本；报告没有可核实的账号身份，界面固定标注“身份未核实”，刷新失败会清空旧数字，避免 CLI 切换账号后展示旧账号额度。
- 新增 `GET /admin/oauth/antigravity/quota`（仅回环 + Local API Key）。无数据库迁移，不改动 OpenAI OAuth 额度推算链路。
- Antigravity 定向测试 51/51；正常本机回环权限全量测试 967/967；Release 构建与安装器门禁状态见 `HANDOFF.md`。

## 0.42.1（额度金额位置调整）

- 将 5 小时/周额度的推算金额从底部说明区移到各自标题右侧，统一显示为 `(¥金额)`；括号内只保留金额，不再重复“API 等效价值”等说明文字。
- 无法推算时标题旁不显示占位金额，底部区域只保留等待采样、重置或价格不完整等具体原因；历史参考仅作为悬停提示，不污染括号内容。
- 无接口、算法、数据库或版本行为改动。WinUI Release 编译通过；最终测试和安装器状态见 `HANDOFF.md`。

## 0.42.0（OpenAI OAuth 额度推算可靠性修复）

- 5 小时与周额度改为按各自的重置周期、观测段和计费区间独立推算；短周期重置或某一档样本不足时，不再把另一档有效结果一起隐藏。
- 推算接口新增逐档 `primaryStatus` / `secondaryStatus`，返回 `available`、`awaiting_usage_change`、`insufficient_observations`、`quota_window_reset_waiting`、`unpriced_gateway_usage`、`no_gateway_cost` 或 `quota_window_not_reported` 等原因。
- 桌面端优先显示单档可用结果，金额明确标为“API 等效价值”；另一档显示可操作的采样状态。推算按钮会先刷新一次账号额度，再读取历史。
- 额度 401 刷新令牌后重试成功的分支现在也会写入非敏感额度历史，避免采样被错误遗漏。
- 额度推算使用独立费用读取器，按当前模型价格检查已上报的输入、缓存和输出维度；缺少必要价格或输入用量时标记为不完整，不用部分金额伪造完整估算。
- 无数据库迁移或上游协议改动。额度/费用/接口定向测试 23/23；正常本机回环权限全量测试 945/945。Release、自包含发布和安装器状态见 `HANDOFF.md`。

## 0.41.0（DSH 思考强度同步）

- 设置页新增 DSH 思考强度同步：选择实际使用的 `profiles/<profile>/cordis.patch.yml` 后，网关按已启用 Direct/竞争池模型生成思考档位，并只更新 `llm-pi-ai` 下匹配模型的 `reasoningEfforts`。
- 竞争池使用所有可参与成员的档位交集；不支持的推理模型写为 `reasoningEfforts: false`。只更新既有模型 ID，不新增、删除或停用模型，也不修改 URL、密钥、兼容参数或其他 provider。
- 写入前使用逐行 YAML 编辑保留注释、缩进、换行和无关内容；读取与写入均校验 UTF-8，写入前复读 SHA-256，目标文件在预览后发生变化时停止覆盖，并保留 `cordis.patch.yml.bak-llm-gateway` 固定回退备份。
- 无数据库迁移。新增 DSH 同步定向 26/26，正常本机权限最终全量测试 938/938；Release 构建成功，保留既有 MainPage WMC1506 和测试三条 CS8602 警告。本机 desktop profile 已实写并零差异复验；运行中的 DSH 模型菜单与上游档位效果仍需安装后验收。

## 0.40.7（灵感附图双击检测修复）

- 新增 `AttachmentTapGate` 统一管理灵感附图的单击预览等待、双击复制和重复 `Tapped` 兼容回退。
- 第二次指针按下时立即暂停预览计时；即使第二次按下保持到原双击阈值之后再松开，也会给 `DoubleTapped` 留出短暂判定窗口，不再提前弹出图片预览。
- 指针取消、离开图片或页面卸载时会清理待处理状态。无数据库、协议或剪贴板格式改动。

## 0.40.6（侧边栏 OpenAI 周期额度卡对齐）

- “5 小时额度/周额度”改为“5 小时限额/周限额”，标题移到各自圆环区块上方独立成行。
- 圆环中心、已用和剩余百分比统一保留一位小数；重置时间改用供应商详情页共享的倒计时格式，并随现有 1 秒时钟刷新，不新增定时器。
- 圆环区块下新增“账号信息：方案 … · Credits 余额 …”行，复用供应商详情页的方案与 Credits 格式化逻辑。无后端数据获取、轮询间隔或数据库迁移改动。

## 0.40.5（批量测试结果语义色克制化）

- 批量测试结果标题栏改用 WinUI 3 系统语义背景：通过使用 `SystemFillColorSuccessBackgroundBrush`，未通过使用 `SystemFillColorCriticalBackgroundBrush`；深色主题分别为低饱和橄榄/酒红，浅色主题自动切换为浅绿/浅红。
- 标题文字和箭头恢复 `TextFillColorPrimaryBrush`，边框使用 `CardStrokeColorDefaultBrush`，不再整条使用高饱和红绿和纯白文字。隔离 WinUI 夹具已分别截图确认通过/未通过和展开详情背景。

## 0.40.4（批量测试结果标题栏着色修正）

- 按 WinUI Expander 模板的实际资源边界修正批量测试结果卡片：绿色/红色只设置 `ExpanderHeaderBackground` 及对应悬停/按下资源，展开内容区使用默认 `CardBackgroundFillColorSecondaryBrush`。
- 隔离 WinUI 夹具已实际截图确认：折叠标题栏按状态着色，展开后的 Detail/Source/时间/耗时/MetricJson 保持默认深色背景。无数据库或协议改动。

## 0.40.3（灵感合并页 Markdown 渲染）

- 提取安全 Markdown 渲染管线为可绑定的 `MarkdownTextBlock`，评审查看器和需求合并页共用同一套 Markdig AST → 原生 `RichTextBlock` 渲染。
- 合并页每条灵感正文独立解析并显示 Markdown；保留原生文本选择和复制，右键“复制原文”复制原 Markdown 文本，空正文显示占位文字。
- 继续禁止 HTML/脚本执行和远程图片加载，图片只显示替代文字，仅允许安全的绝对 HTTP(S) 链接；超过 64K 字符或解析深度限制时回退完整纯文本。
- 无数据库迁移或数据模型变更。验证与交付状态见 HANDOFF。

## 0.40.2（批量测试结果标题着色修正）

- 批量测试结果卡片仅将折叠标题栏按状态着色：通过为绿色，未通过为红色。展开后的 Detail、Source、时间、耗时和 MetricJson 恢复默认卡片背景与主题文字，不再整块覆盖红绿背景。
- 无数据库迁移、无协议或测试判定变化。验证与安装器状态见 HANDOFF。

## 0.40.1（竞争池、成本页与批量测试结果 UI 调整）

- 竞争池编辑移除显示名称输入；编辑既有池保留原显示名称，新建池使用下游模型 ID。池卡片底部保持未知能力、内部调用、删除左对齐，启用组改为右侧对齐；删除按钮改为无图标文字按钮。
- 批量测试移除逐模型文字汇总和完成行，模型名称加粗；每项结果卡片按通过/未通过显示绿色/红色背景。图片复制提示上移到操作栏上方并改用不透明主题背景。
- 成本页移除统计标题、时间范围和右侧额外留白；DeepSeek 价格时段改为“当前梁文峰/谷时段”，峰/谷单字放大并以红/绿色显示。峰时显示“还可以休息”，谷时显示“还可以蹬”，倒计时按剩余秒、分、时、天动态省略为零单位。
- 无数据库迁移。成本格式化定向测试 24/24，全量测试 891/891；WinUI Release 0 错误、1 条既有 WMC1506 警告。安装器与未验收项见 HANDOFF。

## 0.40.0（Codex 第三方压缩与上下文可移植性）

- Direct 第三方 Responses 和 Antigravity 路由接入已有远程压缩摘要流程，不再仅支持 Chat 上游；清理请求级压缩/工具控制，返回单一 compaction 项，失败或不完整响应不伪造完成。Codex OAuth 保持原生压缩。
- 网关自有压缩摘要在完整历史与 previous_response_id 重放时转换为目标模型可读的文本；无法读取的原生加密摘要明确拒绝，避免占位提示造成上下文损失。
- 模型目录与同 slug 原生合并按目标窗口重算 90% 自动压缩阈值，保留 95% 有效窗口，避免沿用旧窗口阈值。目录声明不代表供应商实际窗口已验证。
- 无数据库迁移，不改用户配置或运行实例。真实 CommandCode 压缩、摘要标记续聊和工具结果回传已通过；截图 trace 对应的一次上游 400 已定位到时间与路由，但没有当次 wire 请求，尚未确认其唯一根因。完整验证与交付状态见 HANDOFF。

## 0.39.1（竞争池卡片边界与拖拽修正）

- 移除竞争池外层列表和成员列表的默认边框、容器内边距与外边距，消除卡片左右黑色竖线和多余边界空白；池名称下方的竞争/保底摘要行删除。
- 未知能力、内部调用、删除和启用控制改为左对齐单行，标签与开关同排显示。成员拖动手柄保留原位置并取消命中测试，不再拦截指针；竞争组和保底组继续使用 `CanDragItems`、`CanReorderItems`、`AllowDrop`，完成拖动后按当前集合顺序持久化。
- 仅 App XAML/交互修正，无数据库迁移；验证与安装器见 HANDOFF。

## 0.39.0（竞争池卡片式成员管理）

- 竞争池编辑页只保留下游模型 ID、显示名称、保底方式和两组首输出期限；竞争组、保底组、未知能力、内部调用和池启停移到池卡片。新建池默认停用，至少加入一个竞争组成员后才能启用。
- 竞争组和保底组改为带复选框的模型卡片选择器。模型按供应商分组，支持搜索、批量添加、跨组去重和已选保留；不再使用下拉框逐项添加。
- 卡片成员按组展示。原成员启停开关改为拖动排序手柄，成员通过“加入即参与”生效；排序限定在当前组内，保底顺序继续决定串行调用次序。点击卡片本身进入编辑页，编辑按钮已移除。
- 未知能力、内部调用、删除和池开关统一放在卡片底部同一排，池开关右对齐；竞争调用说明改为默认收起的带圈 i 图标。
- SQLite 数据迁移 `202610030021_EnableRacePoolMembers` 将既有成员状态归一化为启用，避免成员开关移除后出现无法重新启用的隐藏停用项。无 schema 结构变化；验证与交付见 HANDOFF。

## 0.38.1（竞争池成员添加与开关布局修复）

- 修复竞争池编辑窗口首次打开时未初始化候选列表导致无法添加模型；添加按钮仅在选中模型后启用，添加或移除后同步两组候选，继续禁止跨组重复。
- “允许未知能力”和“允许内部调用”改为等宽两列并排。未改竞争、保底及保存协议，无数据库迁移；验证和安装器状态见 HANDOFF。

## 0.38.0（独立竞争池与分阶段保底）

- 每个竞争池只对应一个自定义下游模型 ID，成员引用已有供应商模型；成员分为竞争组与保底组。竞争组按首个有效输出择优，全部失效后才调用保底组，保底支持按优先级串行或并行竞争。
- 两组均可独立设置首个有效输出等待上限，默认 30 秒，范围 1–86400 秒；选出赢家后解除该首输出期限，供应商整体超时与客户端取消仍生效。非流式请求内部按流式竞争并缓冲完整结果，赢家未完成时可进入保底；已发送的流式结果不切换、不追加 JSON 错误或伪造完成。
- 增加“网关内部复用”开关，默认关闭；开启后灵感评审、合并与 MCP 识图可显式使用竞争池。内部调用复用同一执行链，不依赖下游 Local API Key，也不开放外部绕过鉴权入口。
- 竞争池支持 Chat Completions 和 Responses，包括工具名还原、流式转换与按本地凭据隔离的有界续聊重放；Codex 目录按成员共同能力与最小上下文声明竞争池。
- SQLite 迁移 `202610020020_RacePoolFallback` 保留旧池 ID、成员和原有供应商模型；原成员归为竞争组，既有内部引用的池保留内部复用。配置与公开映射事务保存，改名同步匹配的内部选择设置；账本保留一次逻辑请求及各上游尝试的阶段、失败原因和已知用量/成本。验收与交付状态见 HANDOFF。

## 0.37.2（CommandCode 工具续聊与隐藏超时修复）

- CommandCode Responses 接入已有的有界、按本地凭据隔离的无状态历史重放，续聊不再向该上游发送不支持的 `previous_response_id`；缺失或过期历史仍明确失败，不静默丢弃上下文。
- CommandCode 有工具结果回传时，将 input 的直接 system/developer 指令稳定移至开头，保留全部内容和其余条目顺序，避免在 function_call 与 function_call_output 之间插入系统消息触发上游 HTTP 400。其他 Responses 主机保持原行为。
- ResponsesProxy 移除独立的120秒响应头超时，统一由供应商请求策略与下游取消控制；CommandCode至少300秒、显式不限时及普通供应商配置仍生效。不制造 response.completed，不自动改用其他供应商或重试。
- 无数据库迁移。真实 CommandCode 对照：原生 previous_response_id 400，重放后200且完整完成；系统消息放开头200、插入调用与结果之间400，修复后200。最终测试、Codex CLI 验收范围与安装器见 HANDOFF。

## 0.37.1（CommandCode Responses 兼容与推理超时保护）

- CommandCode Provider API 走 Responses 直通时，网关现按该上游的公开兼容约束清洗请求：DeepSeek 思考模式下将强制 `tool_choice`（对象或 `required`）降级为 `auto`，移除其不支持的 `store`，并把 `input` 直接条目的 `developer` 角色改为 `system`。其余模型、工具、reasoning 与内容字段保持透传。
- CommandCode 保存的短推理超时按至少 300 秒执行，保留更长或不限时设置，避免 10 秒截断流后 Codex 出现 `response.completed` 缺失和重连。
- 无数据库迁移；兼容依据、定向测试和构建状态见研究记录与 HANDOFF。

## 0.37.0（灵感附图交互与评审输出约束）

- 供应商详情删除“授权模型列表”按钮，“账号管理”改为“管理”；保存/管理/获取余额/推算额度同一行，统一按钮内边距、外边距和高度。
- 灵感创建、列表展示与编辑附图统一单击预览、双击复制；单击延迟等待双击判定，双击取消待预览。复制成功在当前窗口右下角显示短暂toast，失败不显示成功提示。
- 评审请求必须返回结构化JSON的P0–P3优先级和Markdown正文；正文使用三个Markdown标题。新增结果严格校验，非法格式不会完成评审或覆盖优先级；历史阅读仍兼容。移除评审成功后的说明与参考文件长文字，保留操作失败反馈。
- 无数据库迁移；官方依据、测试与交付分别见研究记录和HANDOFF。

## 0.36.3（供应商额度时间与操作入口）

- OpenAI OAuth供应商详情的“获取余额 / 推算额度”放到独立第二行，避免窄卡片单行按钮溢出使推算入口不可见；其既有点击与推算逻辑保持。
- 5小时/周周期额度在重置倒计时后显示括号包裹的完整本地重置日期时间；“更新时间”移到“限额参考”标题后用括号包裹，可随窄卡片换行。正常刷新后原底部时间行隐藏，刷新中/失败提示仍在正文显示，并保留上次成功更新时间。
- “授权模型列表”仍仅为OpenAI模型目录的独立授权，不改变推理登录；本轮未修改授权、推算、余额接口、用户配置或数据库schema。最终构建/隔离窗口与交付见HANDOFF。

## 0.36.2（Codex 重连、商汤字段与请求标题修复）

- GPT OAuth 长推理保护：供应商保存的短超时按至少300秒执行，保留更长或不限时设置；HTTP客户端不再叠加120秒响应头超时。原生Responses SSE逐段刷新下游，保留原始事件与取消语义。本机最近20条第一方请求均在10秒左右504，确认网关短超时是反复重连主因。
- 商汤内置Responses请求仅删除顶层input直接条目的Codex私有字段 `internal_chat_message_metadata_passthrough`，保留正文与工具参数中的同名业务字段。
- Responses新记录保存规范公开模型ID；首页和请求日志解析历史Codex别名，优先保留显式映射/竞争池名称，再按模型与供应商配置恢复可读名称，不改写历史数据库。
- 独立临时网关真实GPT-6.1 Sol流式请求两次完成，商汤flash-lite流式完成；真实Codex CLI经修复网关的两种模型对话完成，无重连/私有字段错误。商汤deepseek-flash实测上游429，未宣称该模型恢复。无数据库迁移；生产实例未替换，未做新版生产窗口截图验收。最终测试与安装器摘要见HANDOFF。
- 最终全量770/770，WinUI Release、自包含发布和版本门禁通过；安装器 `artifacts/LLMGateway-Setup-0.36.2.exe`（0.36.2.0，81,184,690字节，SHA-256 `E2E1569E319C08D519882B63E737685F987CC197060D081821B362D8EC5C9F3B`）仅编译，未安装。

## 0.36.1（Codex 第三方结构化输出兼容修复）

- 修复 Responses→Chat Completions 转换把 Codex 扁平的 `text.format.json_schema` 错当成 Chat 嵌套 `response_format.json_schema` 的问题；火山方舟、阿里云百炼和小米MiMo 此前稳定返回 HTTP 422，现保留 `name/schema/strict` 并生成正确的嵌套结构。
- 本机实测 Codex 0.159.2 经网关完成文本、流式、工具调用与工具结果回传、图片、gzip/zstd、模型目录、多上游文本和跨上游续聊；Codex 原始23项工具声明（含 namespace/web_search）请求通过。
- 协议定向34/34、Codex/Responses/Chat/目录相关315/315通过；全量745/746通过，唯一失败为沙箱内既有 OAuth 回环监听权限用例。正式 Release 构建0错误、6条既有警告。无数据库迁移；安装器 `artifacts/LLMGateway-Setup-0.36.1.exe` 仅编译校验，未运行、未安装或重启生产实例。

## 0.36.0（侧栏成本与 6.1 Sol 推理兼容）

- 外置侧边栏新增“成本”标签，按最近12小时全网关数据展示：总量/成本、缓存/命中率、输入/输出、速度/成功率。缓存不重复加入总量；成本含实际竞争池尝试消耗，成功率按逻辑请求，未知数据保留“—”。
- 显示北京时间、“梁文峰/梁文谷”与下次切换倒计时，按 DeepSeek 官方工作日双峰时段、周末及已核实的2026中国节假日计算，不臆测未知年份日历。
- OpenAI 周期额度复用供应商详情的额度圆环、快照及管理接口；Antigravity 仅放“周期限额 · 暂未适配”占位，未适配或请求其限额接口。隐藏/最小化/切换标签取消轮询并防止旧结果覆盖。
- 内置 Codex OAuth 推理与目录客户端标识统一更新为0.159.3；同账号真实A/B确认旧0.156.1返回6.1不支持、新版成功。正式模型测试服务的6.1 Sol文本、流式、工具、图片全部通过；SIWC目录凭据不用于推理，高级自定义配置不改。
- 无数据库迁移，未改历史账本、用户账号或模型配置，未自动安装/重启。依据见 `docs/research/sidebar-cost-sol-2026-10-01.md`；最终UI/测试/安装器与Git交付见 `HANDOFF.md`。

## 0.35.0（评审附图、模型测试布局与 Responses 记账）

- 灵感评审发送当前灵感的全部有效附图，按顺序使用多模态 user content；缺失/损坏/超限明确中止，保留原有优先级与并发保存规则。无附图时保持纯文本请求。
- 供应商测试范围基础/详细横排；批量摘要移除勾叉、模型名与结果分行；结果卡片填满可用宽度，滚动条移至内容区右缘并保留文字安全间距。
- 原生 Responses 按完整 `response.completed` 或非流式 `status: completed` 判成功。完成后取消/尾部断流保留成功及用量；显式失败、不完整、未终结、真实 HTTP 错误、取消和超时不强制成功。只影响新请求，无数据库迁移。
- 官方依据与验证边界见 `docs/research/review-images-responses-accounting-2026-10-01.md`；最终测试/安装器/远端状态见 `HANDOFF.md`。未自动安装、未替换用户运行实例。
- 最终全量713/713，正式WinUI Release和隔离UI夹具构建通过；Computer Use应用授权超时，未取得桌面截图或进行真实账号推理验收。

## 0.34.4（灵感评审 Markdown 查看器）

### 变更

- 灵感编辑页评审正文从纯文本切换为原生富文本 Markdown 渲染，支持标题、粗体/斜体/删除线、行内代码、编号/嵌套列表、引用和代码块，现有“【可行性】”“【实施注意】”“【优化提示词】”按标题显示。
- 评审存储原文不变，右键可复制选中文字或完整 Markdown 原文。HTML/脚本仅显示文本，图片只显示 alt；仅 HTTP(S) 链接允许用户点击打开，拒绝其他协议与带凭据的地址。超长/过深内容完整纯文本回退。
- 新增固定 Markdig 1.4.0 项目依赖，BSD-2-Clause 许可随安装包发布；不引入浏览器、不改评审生成/保存/优先级/服务层，无数据库迁移。

### 验证

- Markdown 解析和安全边界10/10、全量回归680/680；WinUI Release 0错误、3条既有警告。
- 连接生产 parser/renderer 的独立 WinUI 窗口，验证用户长样例宽/窄窗口、深/浅色显示及右键复制原文完全一致；未启动生产网关或触碰用户数据库。独立控件验收不代表安装后的真实侧边栏页面验收。
- 官方依据见 `docs/research/inspiration-review-markdown-2026-09-30.md`；安装包、发布与远端状态见 `HANDOFF.md`。

## 0.34.3（Responses 视觉测试预算与限流诊断）

### 变更

- Responses 上游视觉测试保留 512 Token 的固定输出预算（包含思考）；普通 Chat 保持 32，实际协议判断与请求发送共享。空答案遇长度截断明确显示预算耗尽，不误判图片能力。
- 基础文本、流式、工具和图片测试遇 HTTP 429 时保持未判定，安全识别已知 TPM/RPM 错误码，不回显任意正文或密钥，不将限流自动采纳为不支持。不新增重试、不切协议、不改凭据或用户模型设置；无数据库迁移。
- 增加协议覆盖、预算、截断、429 分类、异常错误体安全与不重试回归。

### 验证

- 相同 flash-lite 图片请求，旧 32 Token 全部消耗为思考且无可见答案；512 Token 正常回答。修复后的实际模型测试服务 Vision Passed。
- DeepSeek 同预算协议对照及间隔后的单独文本复验仍遇上游 HTTP 429 / RPM 限制，不能宣称已解决。研究证据见 `docs/research/sensenova-vision-budget-rate-limits-2026-09-30.md`；构建/测试/安装包状态见 `HANDOFF.md`。

## 0.34.2（商汤 Responses 成功响应转换修复）

### 变更

- 修复 Responses→Chat 转换将 `error:null` 成功响应原样返回的问题，避免商汤模型测试抛出 “The given key was not present in the dictionary”，同时修复普通下游非流式调用收到错误协议形态的问题。
- Chat→Responses JSON/SSE 对同类空 error 字段使用一致判定；真实非空错误仍保留，不隐藏上游失败。未更改商汤凭据、端点、模型能力或测试调度；无数据库迁移。
- 新增成功文本、工具、用量、视觉测试及下游路由回归；既有目录取消测试移除依赖 50 ms 墙钟的时序假设，确认假请求已进入后取消，生产目录服务不变。

### 验证

- 已用保存的内置商汤凭据复现旧转换器异常；修复后的实际模型测试服务中，`sensenova-6.8-flash-lite` 文本/工具通过，图片请求成功但无可判定文本，仍为未判定。`deepseek-flash` 另受官方 TPM/RPM HTTP 429 限流，不把此结果宣称为通过。
- 真实诊断与官方来源见 `docs/research/sensenova-call-error-null-2026-09-30.md`；全量测试、安装包及交付状态见 `HANDOFF.md`。

## 0.34.1（真实模型目录验收与 OpenAI 获取回归修复）

### 变更

- OpenAI 模型导入优先使用已完成的独立 SIWC 授权；本地没有目录 grant 时恢复已登录 Codex OAuth 账号目录，不再强制再次授权。旧令牌仅发向 Codex backend 目录；账号错配、无效 grant、权限错误不会静默回退。
- 目录请求单独使用 `0.159.2` 客户端版本，运行配置同样采用独立目录快照；推理版本、登录 scope、Responses 地址均未改变，高级手工配置仍受尊重。
- 经用户授权真实验证：旧目录版本返回 9 个模型，无 6.1；新目录与真实 GatewayHost 配置返回 10 个模型，包含 `gpt-6.1-sol`。
- 商汤 401 真实对照定位为内置和成功自定义卡片的已保存 Key 不相同。经用户确认，只复制有效加密 Key 至内置卡片；重新读取数据库并调用内置客户端，成功获取 9 个模型。未修改其他供应商配置或商汤协议实现。

### 验证

- 定向目录/运行配置测试 31/31，全量测试 648/648；无 schema migration。真实 GET 模型目录已验收，没有执行推理或新增 SIWC 授权。安装包和远端交付记录见 `HANDOFF.md`；新版桌面点击导入仍待安装后验证。

## 0.34.0（OpenAI 模型目录独立授权与商汤目录诊断）

### 变更

- GPT OAuth 模型目录改为使用独立 SIWC 授权：新增“授权模型列表”浏览器流程，保存独立加密的账号目录凭据，验证动态注册 client ID、PKCE/state/nonce 与 OIDC ID token；校验授权账号与 GPT OAuth 当前账号一致，支持刷新令牌。此凭据仅用于 `GET https://api.openai.com/v1/models`，并筛选 `visibility == "list"`；原 Codex OAuth 推理令牌、Responses 推理地址及调用路径保持不变。依据：[OpenAI SIWC 登录流程](https://developers.openai.com/siwc/token-sharing-open-source/sign-in)、[SIWC 模型目录](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)、[OpenAI OIDC 元数据](https://auth.openai.com/.well-known/openid-configuration)。
- 商汤内置目录官方接口回退请求补充官方示例中的 JSON 内容类型头；双接口仍返回 401/403 时，仅展示上游 JSON 的 `code`/`message` 白名单字段，并脱敏 Bearer/API Key、截断过长信息，便于区分 API_TOKEN 鉴权和接口问题。依据：[商汤查询模型列表](https://console.sensecore.cn/micro/help/docs/model-as-a-service/nova/overview/Models/GetModelList/)、[商汤接口鉴权](https://console.sensecore.cn/micro/help/docs/model-as-a-service/nova/overview/Authorization/)。该改动不会凭静态测试宣称真实账户 401 已解决。
- 无数据库 schema 迁移。

### 验证

- Codex SIWC 与商汤目录专项、回调 state/ID token 校验回归均纳入全量测试；全量 **638/638**（开放本机 OAuth 回环监听后）。WinUI Release 构建 0 错误、3 条既有警告（`CS9113`、`WMC1506`）。
- 自包含安装器和版本门禁通过。安装器 `artifacts/LLMGateway-Setup-0.34.0.exe`：FileVersion `0.34.0.0`、80,524,236 字节（76.8 MiB）、SHA-256 `F1B20750745BE161836E959F5B13B836E0D9E8A1F607AC735499758E89E0EA23`；仅编译，未运行或安装。未调用真实 OpenAI/SenseNova API；SIWC 真实账号授权、GPT-6.1 列表获取以及商汤 401 结果需用户更新后验收。

## 0.33.4（模型目录兼容与供应商详情保存）

### 变更

- 修复 GPT OAuth 模型目录回归：先按 SIWC 请求公开模型目录；旧 Codex OAuth 凭据遇到 401/403 时，回退至 v0.33.2 使用的 Codex 模型目录请求。两条路径都失败时只保留状态码诊断，不展示上游正文或 OAuth 令牌。未改变 OAuth scope、Responses 推理地址或推理流程。
- 供应商详情页点击“添加模型”前先保存当前编辑内容，避免导入请求仍用旧的已保存配置；保存 API Key 时统一去除首尾空白，与通用供应商新建流程一致。
- 商汤模型目录 URL、鉴权和解析未做猜测性更改。源码确认内置首请求与通用供应商请求相同；由于新旧目录均返回 401，真实账户结果仍需新版复验。
- 无数据库迁移。

### 验证

- Codex OAuth 与商汤目录定向测试 24/24；全量测试 619/619（开放本机 OAuth 回环监听后）。WinUI Release 构建 0 错误、3 条既有警告（`CS9113`、`WMC1506`）；自包含安装器及版本门禁通过。安装器 `artifacts/LLMGateway-Setup-0.33.4.exe`：FileVersion `0.33.4.0`、76.7 MiB、SHA-256 `77D1D5952DE0A2276BA4083B32F0BADAFD01AA5007512482B3CA94C63C2E76E8`；仅编译，未运行或安装。真实 OpenAI OAuth/商汤 API 未由本轮调用。

## 0.33.3（商汤目录回退与 GPT OAuth 实时模型目录）

### 变更

- 商汤内置供应商先请求配置的 OpenAI-compatible `/v1/models`；仅当 HTTPS `token.sensenova.cn:443` 返回 401/403 时，才使用同一 Bearer API Key 回退到官方 `https://api.sensenova.cn/v1/llm/models`。仅返回可聊天模型；自定义 Host 不会触发跨 Host 回退。依据：[商汤查询模型列表](https://console.sensecore.cn/micro/help/docs/model-as-a-service/nova/overview/Models/GetModelList/)、[官方 API Key 鉴权](https://console.sensecore.cn/micro/help/docs/model-as-a-service/nova/overview/Authorization/)。
- GPT OAuth 模型目录改用官方 Sign in with ChatGPT 目录 `GET https://api.openai.com/v1/models`，只筛选 `visibility == "list"`，以 `slug` 保存 ID、以 `display_name` 展示名称，并保留服务端顺序。访问令牌仅用于模型目录发现；Responses 推理地址与推理流程不变。依据：[OpenAI SIWC 模型目录](https://developers.openai.com/siwc/token-sharing-open-source/models-and-inference)。
- 无数据库迁移。

### 验证

- 商汤与 Codex OAuth 定向测试 86/86；全量测试 616/616（允许本机 OAuth 回环监听）。WinUI 自包含安装器和版本门禁通过，0 错误、2 类既有警告（`CS9113`、`WMC1506`）。安装器 `artifacts/LLMGateway-Setup-0.33.3.exe`：FileVersion `0.33.3.0`、76.7 MiB、SHA-256 `BBA0CCCB3CBE58096C555DB053F9DA43E932B1F7D3211F1E618E82775E0C5C7F`；仅构建，未运行或安装。真实商汤/OpenAI API 未调用；远端交付状态见 `HANDOFF.md`。

## 0.33.2（商汤内置模型目录鉴权兼容）

### 变更

- 商汤内置模型目录请求不再额外声明 `Accept: application/json`，与已验证可用的通用供应商 `GET /models` 请求保持一致；Base URL、Bearer API Key 与模型解析规则不变。
- 无数据库迁移。

### 验证

- 商汤模型目录定向测试 2/2；全量测试 612/612（本机 OAuth 回环监听权限）；WinUI Release 构建 0 错误、3 条既有警告。安装器 `artifacts/LLMGateway-Setup-0.33.2.exe`：FileVersion `0.33.2.0`、80,422,074 字节、SHA-256 `1B9BE11DD6256493D2D49FF62C95CB006BD144BD6AA53A4C891697DD696F473E`，仅编译未安装。真实商汤 API 验收需更新应用后由用户重试模型获取。

## 0.33.1（商汤模型目录与供应商额度 UI）

### 变更

- 商汤 Responses 内置供应商使用专用模型目录客户端，调用官方 `GET /v1/models`，附 Bearer API Key 并读取 `data[].id`；401/403 改为商汤专属密钥诊断。官方请求/响应依据见 `docs/research/sensenova-responses-2026-09-30.md`。
- 将“余额”卡片放入限额参考展开内容，关闭限额参考时随之隐藏。OpenAI OAuth 的“获取余额”“推算额度”按钮移至底部操作行，顺序为保存、账号管理、获取余额、推算额度；额度更新时间显示为“更新时间: …”。
- 无数据库迁移。

### 验证

- WinUI Release/自包含安装包及版本门禁通过；本轮未运行测试。安装器信息和真实接口/桌面验收边界见 `HANDOFF.md`。

## 0.33.0（商汤 Responses 与 Codex 路由修复）

### 变更

- 按[商汤官方 Responses 文档](https://platform.sensenova.cn/docs#api-responses)新增固定内置“商汤日日新”供应商，使用 `/v1/responses` 和 Bearer Key；旧版/融合 API 两张内置卡片退出列表和运行时路由，不自动删除其历史密钥、模型或用量。商汤 Responses 不支持 `previous_response_id`，因此网关按已有有界会话记录回放完整上下文。非 OAuth 供应商的下游 Chat→上游 Responses 路径改用正确方向的协议转换，非流式与流式均有模拟上游回归。
- Antigravity OAuth 的显式短超时至少扩到 300 秒，避免旧的 10 秒默认值截断思考模型；无限时仍保持无限时。应用于直连、竞争池及模型测试。真实上游仍可能因网络或服务端故障超时。
- Codex 目录为非 ASCII 的下游模型 ID 发布 ASCII 安全别名，网关解析回原始路由 ID，显示名不变；已连接的旧模型选择在刷新目录时安全迁移，断开集成时还原原行。第三方模型目录补充有效上下文百分比字段，仍按模型编辑页的上下文窗口声明。
- 供应商账户余额卡片移至“限额参考”顶部，可独立开关；可选自定义 HTTPS 查询接口，只在用户点击“获取余额”时发送 Bearer 供应商密钥并解析常见余额字段。不跟随重定向，拒绝非标准端口、IP 字面地址与本地主机。额度数据仍仅展示，不参与路由。
- 无数据库迁移；额度开关与自定义 URL 扩展在现有供应商额度 JSON 中。

### 验证

- 全量自动化测试 610/610，WinUI 自包含发布及 0.33.0 安装器门禁通过；安装器未运行，真实账号/桌面运行时验收状态见 `HANDOFF.md`。

## 0.32.2（OpenCode Zen 凭据诊断）

### 变更

- 定位本机 OpenCode Zen HTTP 401：官方模型端点与网关配置一致，当前保存的凭据却是含空白字符的多段文本。Zen/Go 保存时拒绝非单个密钥，模型测试对旧异常值给出明确提示；连接测试保留失败 HTTP 状态并说明 401/403 是密钥被拒。基础测试的鉴权失败不再误报为模型能力问题。无数据库迁移。
- 核对与脱敏诊断见 `docs/research/opencode-zen-401-2026-09-29.md`。有效 Zen 密钥仍需由用户在应用中保存后做真实上游验收。

### 验证

- 定向凭据回归 2/2，全量测试 574/574（本机回环监听权限）；WinUI 自包含发布与版本门禁通过，3 条既有警告。安装器 `artifacts/LLMGateway-Setup-0.32.2.exe`：FileVersion `0.32.2.0`、80,388,820 字节、SHA-256 `11D74EF98B29DDAFCE8C90DD6D248ED374A44D8C8F8FAD609DD1025561CB7A5E`；只编译未安装。真实 Zen 密钥调用尚待验收。

## 0.32.1（Antigravity 非 Gemini 调用修复）

### 变更

- 对齐 CPA 的 Antigravity 请求：普通账号推理使用 `daily-cloudcode-pa`，移除上游请求体多余的顶层 `stream` 字段；Claude 模型改用 `streamGenerateContent?alt=sse`，非流式下游调用聚合 SSE 后再返回，工具模式为 `VALIDATED`。
- 模型测试在上游失败时只展示 HTTP 状态与规范化的错误状态码，不泄露上游原始错误正文。Gemini 的账号地区限制不在本次协议修复范围。对照依据及尚未验证的事项见 `docs/research/antigravity-claude-cpa-2026-09-29.md`。无数据库迁移。

### 验证

- Antigravity 定向测试 24/24、全量测试 572/572；WinUI 自包含发布与版本门禁通过，3 条既有构建警告。安装器 `artifacts/LLMGateway-Setup-0.32.1.exe`：FileVersion `0.32.1.0`、80,361,836 字节、SHA-256 `5E7D4EC4B132EAEDD8BCE31B0A08D8FD0C10DA5503729E50CFCE83F019C25823`；仅编译未安装。真实 Google 账号及地区限制下的调用仍需运行时验收。

## 0.32.0（Antigravity OAuth 适配）

### 变更

- 参照 CLIProxyAPI 的 Antigravity 实现新增不可删除的内置 OAuth 供应商，沿用 GPT OAuth 卡片与浏览器登录/账户管理交互；登录前提示用户项目初始化与内部接口风险。使用 Google authorization-code + PKCE 和本机回调，令牌沿用现有 DPAPI 加密存储与刷新机制。
- 独立适配 Cloud Code Assist 项目发现、模型目录、Chat/Responses 非流式与流式请求、工具和图片内容转换，并接入 Codex 模型目录及基础模型测试。没有数据库迁移。调研和接口风险见 `docs/research/antigravity-oauth-cpa-2026-09-29.md`。

### 验证

- 自动化测试 568/568（允许本机 OAuth 回环监听）；WinUI 自包含发布与版本门禁通过，3 条既有构建警告。安装器 `artifacts/LLMGateway-Setup-0.32.0.exe`：FileVersion `0.32.0.0`、80,357,974 字节、SHA-256 `0BAC896CE87FCD03BD5A7465495F482F991CF7F82456FE4E203CBFE43EF088D8`；仅编译未安装。真实 Google 授权、上游推理与桌面运行时尚未验收；内部接口未找到稳定公开合同。

## 0.31.1（Codex 上下文同步）

### 变更

- 已连接 Codex 时，保存“编辑模型”会先等待 Gateway 配置热重载完成，再自动刷新 Codex 模型目录，使上下文窗口设置及时同步；若网关未运行、热重载未完成或目录同步失败，不会覆盖或误报成功，仍可在 Codex 集成页手动刷新。正在运行的 Codex 仍需重启以重新读取目录。
- 删除首页播放/停止按钮上方的“网关服务”文字，保留按钮的无障碍名称和提示。

### 验证

- 全量测试 549/549；WinUI Release 构建 0 错误、3 条既有警告。桌面 UI/运行时未启动验收。
- 安装器 `artifacts/LLMGateway-Setup-0.31.1.exe`：FileVersion `0.31.1.0`、80,225,536 字节、SHA-256 `4884FA3A72DF8CF42EDDF369E379DA4B3B753722E364C357A9CD94C4493A8936`；只编译，未安装或运行。

## 0.31.0（首页与模型上下文设置）

### 变更

- 首页网关服务开关改为播放/停止图标按钮，与 Base URL 控件一起靠右排列；最近 24 小时首张统计卡改为输入 + 输出 Token 总量，原成本和成功率卡片顺序右移。
- 模型编辑页隐藏 none/minimal 思考挡位；Low、Medium、High、Xhigh、Max 按每行三个开关展示。
- 新增“上下文”档位下拉，默认 256k，可选 4k、8k、16k、32k、128k、200k、256k、273k、400k、512k、1024k。档位持久化并发布到 Codex 目录的 `context_window` / `max_context_window`；此项只向客户端声明上下文，不改变上游实际限制。
- 新增 SQLite 迁移 `202609290019_ProviderModelContextWindow`；旧模型无设置时按 256k 默认。无其他数据迁移或调用行为变化。

### 验证

- 相关 Codex 目录、合并器、SQLite 迁移和档位定向测试 27/27；全量测试 549/549；WinUI Release 构建 0 错误、3 条警告（包含既有警告），自包含发布目录与版本门禁通过。
- 安装器 `artifacts/LLMGateway-Setup-0.31.0.exe`：FileVersion `0.31.0.0`、80,242,814 字节、SHA-256 `803851C8A9D42F93C91ADD65021874919ED60135E15EB39FFEDDDBEB5CEA98AB`；只编译，未安装或运行。未进行桌面 UI/多分辨率实机验收。

## 0.30.0（供应商官方账户余额）

### 变更

- 供应商详情“限额参考”增加独立的“供应商账户余额”卡片和“获取余额”按钮，与网关本地请求记录估算明确分开；不改路由/限额行为，不持久化余额，不新增数据库迁移。
- 按官方接口适配 DeepSeek、Kimi/Moonshot、硅基流动、OpenRouter、MiniMax。OpenRouter 需 Management Key；MiniMax 账户余额接口只接受 `sk-api-` Secret API Key。未发现可验证官方余额接口的供应商显示不支持；GPT OAuth 保留既有账户额度/余额读取。
- API Key 只在网关服务端解密，余额请求发往固定 HTTPS 官方主机且禁止重定向；管理接口限回环并要求 Local API Key，响应只返回余额字段，不回传密钥或原始上游错误正文。
- 官方端点调研记录：`docs/provider-balance-research-20260929.md`。

### 验证

- ProviderBalanceClient 定向测试 19/19；全量测试在允许本机 OAuth 回环监听后 543/543；WinUI Release 构建 0 错误、3 条警告（包含既有警告），发布目录校验与版本门禁通过。
- 安装器 `artifacts/LLMGateway-Setup-0.30.0.exe`：FileVersion `0.30.0.0`、80,262,248 字节、SHA-256 `2700E76D384EC6691DB7D578522CD054CF82F65FC5E965B25736D93969421EFB`；仅编译，未安装。没有使用真实供应商凭据做联网余额请求，也未做桌面运行时验收。

## 0.29.0（Codex 第三方模型工具调用适配）

### 变更

- 非 OAuth 的 Responses→Chat 路径支持 Codex 命名空间函数与自由格式工具；上游使用合法且唯一的 Chat 函数名，返回时恢复 Codex 的工具名、命名空间及自由格式输入，下一轮工具结果可回放。兼容带嵌套 `function.name` 的工具声明。
- 流式 Chat→Responses 转换等待函数名再发工具事件，修正并行工具调用的输出索引，并发送调用完成事件；并行工具历史合并为单条 Chat assistant 消息。
- Codex 模型目录的工具声明与模型编辑页能力开关及默认值一致：未配置工具能力时按编辑页默认支持，明确关闭时禁用。无数据库迁移。

### 验证

- 协议、目录与模拟上游定向测试 46/46；全量测试 524/524（本机回环权限下）；WinUI Release 构建 0 错误、既有警告；发布目录和版本门禁通过。
- 安装器 `artifacts/LLMGateway-Setup-0.29.0.exe`：FileVersion `0.29.0.0`、80,187,255 字节、SHA-256 `9CC953EB738EA03C8E09C9E7416FFEB9AF59AF83744297AD72683E2E45086906`；仅编译，未安装。未替换运行实例，也未做真实 Codex 与外部第三方模型调用验收。

## 0.28.6（Codex 模型能力声明同步）

### 变更

- Codex 模型目录的思考强度现在与“编辑模型”页面一致：显式选择按配置发布；未保存自定义值时沿用编辑页默认 Low/High/Max；明确关闭思考能力时不发布挡位。
- 文本与图片输入声明按模型编辑页的能力开关/默认值生成；同 slug 的 Codex 原生目录条目也由 Gateway 声明覆盖 `input_modalities`，不再沿用内置旧值。
- 编辑页与 Codex 目录共用默认规则，避免 UI 与 Codex 模型选择器配置分叉。无数据库迁移。

### 验证

- Codex 模型目录/合并定向测试 12/12；WinUI Release 构建 0 错误、3 条既有警告。
- 发布目录校验与版本门禁通过。安装器 `artifacts/LLMGateway-Setup-0.28.6.exe`：FileVersion `0.28.6.0`、80,236,980 字节（约 76.5 MiB）、SHA-256 `2D487CF0CD1C39422400475F755CF77FDCD04B69FC2902D6E0E67B6D10DBC19F`；仅编译、未安装。
- 实现提交 `383f938f54720254f397b77078b361dfc1db4e3d` 已推送到 GitHub 私有分支 `codex/sidebar-provider-card-polish`。远端核验后将 0.28.4 安装包移入回收站，本地只保留 0.28.5 与 0.28.6；Git 源码历史保留。未替换运行中的应用，未做桌面 UI/真实 Codex 运行时验收。

## 0.28.5（首页统计与导航 UI 调整）

### 变更

- 首页标题左对齐为“LLM Gateway”；将复制 Base URL 与端口设置合并为分隔式按钮，并保留网关服务开关；隐藏运行状态和 Base URL 明文行。
- 首页统计更名为“最近24小时”，移除已启用供应商/模型及缓存节省卡，重排成本、成功率、请求、缓存输入、输入、输出、TTFT、平均输出速度和命中率九项统计。
- “最近请求”改为固定高度的卡片内滚动；首页请求卡片不再显示流式状态，请求日志页保留该信息。
- 性能聚合器新增整体统计快照供首页计算最近 24 小时 TTFT 与平均输出 Token/s；无数据库迁移。

### 验证

- Release 构建 0 错误、3 条既有警告；项目版本门禁及自包含发布目录校验通过。安装器 `artifacts/LLMGateway-Setup-0.28.5.exe`：FileVersion `0.28.5.0`、约 76.5 MiB、SHA-256 `BE4F511DC280E50727175C9DAFB75B683C1E032D14D86E542A4B168AFAC3E329`；仅编译，未安装。
- 按项目约定未运行测试套件。没有停止正在运行的应用，因此未做桌面 UI/多分辨率验收。
- 实现提交 `b1a6e92bc29485ec61bc67c20c1d3d7e8f031f13` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验远端指针。核验后将 0.28.3 安装包移入回收站，本地仅保留 0.28.4 与 0.28.5 安装包；Git 源码历史不清理。

## 0.28.4（优化模型编辑界面）

### 变更

- 模型编辑页隐藏公开/上游模型 ID 和启用开关；保存时保留现有 ID 与启用状态。
- 模型能力改为开关：文本默认支持、图片默认不支持；思考强度使用每行两个开关，默认启用 Low/High/Max；其他能力折叠显示，除视频输入外默认支持。保存后将选择显式写入模型配置，未知能力仍由内部兼容逻辑处理。
- 编辑页的 API 性能卡移至最下方；统计为最近 7 天，TTFT 使用秒，TTFT/速度样本数内联显示，移除单独的样本与统计说明。
- 无数据库迁移。

### 验证

- Release 构建 0 错误、3 条既有警告；自包含发布目录校验通过。安装器 `artifacts/LLMGateway-Setup-0.28.4.exe`：FileVersion `0.28.4.0`、80,211,733 字节（76.5 MiB）、SHA-256 `B984E03AD271A3DEB2CA7AF98EAFEE79B9805232F38244B2336D05521C414E46`；仅编译，未安装。按本轮约定未运行测试套件；桌面运行时验收待用户是否允许短暂停止当前实例。
- 实现提交 `4e122ca68d5137ed2a3549384d81a67aae42c8af` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验远端指针；核验后将 0.28.2 安装包移入回收站，本地保留 0.28.3 与 0.28.4；Git 源码历史不清理。

## 0.28.3（修复 GPT OAuth 详情页首次布局闪退）

### 变更

- v0.28.2 的异步时序调整没有修复实机闪退。使用已安装版和自包含诊断构建复现后，逐项隔离供应商编辑卡片；保留底部 `WrapGrid` 按钮行会在 GPT OAuth 详情首次布局时触发 WinUI `E_UNEXPECTED`，隐藏该行则不再闪退。
- 将按钮行改为横向 `StackPanel`，保持保存、登录/账号管理及删除的原有事件绑定和互斥可见性。不改 OAuth 服务、额度或模型逻辑；无数据库迁移。
- 清除诊断期间的临时日志与隐藏逻辑；版本升至 `0.28.3`。

### 验证

- 自包含源码构建在实际桌面完成进入 GPT OAuth 详情、返回并再次进入；性能数据、OAuth 额度及模型列表正常显示，未再闪退。
- 全量测试 516/516；受限环境中的 OAuth 回环监听用例需本机监听权限，授权后通过。项目发布目录门禁通过。
- 安装器 `artifacts/LLMGateway-Setup-0.28.3.exe`：FileVersion `0.28.3.0`、80,195,432 字节（76.5 MiB）、SHA-256 `A6D19411C65B22610012ECA1B7B1FF06B9B0291DE2DF564B5C99BEB1862A205D`。已在原目录 `D:\LLM Gateway\LLMGateway` 覆盖安装，实际运行的 `/` 接口返回版本 `0.28.3`；已安装版点击 GPT OAuth 卡片可进入详情并加载实时额度。
- 实现提交 `ddb54b1a25c9b9f63da21e769b3aca515b427622` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核对远端指针。核验后将 0.28.1 安装包移入回收站，本地保留 0.28.2 与 0.28.3；Git 源码历史不清理。

## 0.28.2（修复打开 GPT OAuth 详情页崩溃）

### 变更

- GPT OAuth 详情先切换并显示页面，再异步读取本机账号状态，避免详情尚未进入可见布局时更新 OAuth 操作按钮。
- OAuth 账号状态读取失败时仅记录诊断并隐藏登录/账号管理按钮，不再在供应商卡片点击流程中弹出模态窗口；供应商详情异步异常也会被记录，避免从 `async void` 事件逸出导致应用退出。
- 版本升至 `0.28.2`；无数据库迁移。

### 验证

- Release 全量构建 0 错误、6 条既有警告；完整测试 516/516（受限环境下 OAuth 回环监听测试因系统权限失败，提升权限重跑通过）。
- 项目发布目录门禁通过。管理安装器 `artifacts/LLMGateway-Setup-0.28.2.exe`：FileVersion `0.28.2.0`、80,183,119 字节（76.5 MiB）、SHA-256 `56B149ECB9534B4DD00827C3750CB4B7D9AE551BA7878F31D8A58DF1D10B3D62`；只编译与校验，未运行或安装。
- 未在桌面运行时点击 GPT OAuth 卡片验收；修复依据为两条 v0.28.1 XAML 崩溃事件（`0xc000027b`）及同时间应用日志中的 `E_UNEXPECTED`，详情页 UI 操作时序已调整。
- 修复提交 `4e5599f4aef5ad13889ef6a2bde725082a08f17d` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish`，并确认远端指针一致。推送确认后将 `0.28.0` 安装器移入回收站；本地仅保留 `0.28.1` 与 `0.28.2` 安装器，Git 源码历史保留。

## 0.28.1（额度估算修正与供应商详情 UI 收紧）

### 变更

- OAuth 套餐估算改用最近一组同时包含 5 小时与周额度的共同观测区间，并对两种额度使用同一段完整计费记录。观测不足、存在未计价尝试或周额度结果低于 5 小时额度时，不显示估算数字；不再分别挑选两个不相关区间。
- 推算结果精简为两行金额，不显示置信度或下界字样；无法可靠计算时显示简短提示。
- API 性能统计周期由 30 天改为 7 天，供应商和模型详情使用相同周期；样本量与统计口径收纳进可展开的“统计依据”。
- 供应商详情页将获取余额和额度推算按钮分别放到账户信息和估算结果旁，底部操作按可用宽度换行。
- GPT OAuth 账号已保存且不处于需重新登录状态时只显示“账号管理”；未登录、凭据缺失或授权失效时只显示“登录”。
- 版本升至 `0.28.1`；无数据库迁移。

### 验证

- OAuth 额度配对、同段服务估算与端点测试定向回归 7/7；全量 Release 测试 516/516。
- Release 强制重编译 0 错误、6 条警告（既有 XAML/App 警告及 CodexCompactionTests 空引用警告）。管理安装器 `artifacts/LLMGateway-Setup-0.28.1.exe`：FileVersion `0.28.1.0`、80,189,730 字节（76.5 MiB）、SHA-256 `17CEF7D47739B0144EF7BC1D59959F773865BD5843C5673A48832FC3C24E2595`；项目发布门禁通过，只构建与校验，未运行或安装。
- 未启动桌面 UI 或真实 OAuth 会话，按钮多分辨率运行时表现未验收；无数据库迁移。
- 实现提交 `4484ff7140be7ee0eb9dad858d6a15f84f623bc2` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish`，并通过远端分支指针核验。`0.27.1` 安装器已移入回收站；本地仅保留最近两个安装器 `0.28.0` 与 `0.28.1`，Git 源码历史保留。

## 0.28.0（Responses 视觉探针、OAuth 供应商与 Codex 档位对齐）

### 变更

- 为 GPT OAuth 的 Responses 模型测试增加安全视觉探针：用本地生成的图像通过 `input_image` 测试蓝圆/红三角识别；测试失败或无法判断不会自动标记模型不支持。
- 内置供应商统一不可删除；GPT OAuth 供应商卡片显示“测试连接”，经 Gateway 本机 OAuth 用量接口验证登录状态，不发送模型推理请求。
- GPT OAuth 额度区删除说明文字，将账号更新时间移至账户信息下方，并提供“获取余额”操作；该操作复用现有 OAuth usage 响应里的 Credits 数据，不添加未经证实的上游端点。浏览器登录按钮简化为“登录”。
- 灵感编辑页在当前条目评审进行中时禁用“重新评审”并显示“评审中”，评审结束后恢复。
- Codex 模型目录只发布用户为每个网关模型标记的思考档位和有效默认值；同名 bundled 模型的原生梯度也由 Gateway 配置权威覆盖，不再保留未标记的旧档位或伪造默认值。
- 版本升至 `0.28.0`；无数据库迁移。

### 验证

- Codex 目录/合并器与 OAuth 视觉测试定向回归 26/26；全量 Release 测试 512/512。
- Release 强制重编译 0 错误、3 条既有警告。管理安装器 `artifacts/LLMGateway-Setup-0.28.0.exe`：FileVersion `0.28.0.0`、76.5 MiB、SHA-256 `DC982363B1695D238A4D278BF237378F74F5D8B615158242EAF9099ACAF7C6E1`；只编译与校验，未运行或安装。
- 实现提交 `c373ebd5ff5cbf1cbc7153cc2578f3ee87cb3fe0` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.27.0 安装器已移入回收站；本地仅保留最近两个版本 0.27.1 与 0.28.0，Git 源码历史保留。
- 未启动桌面 UI、未进行真实 OAuth 或供应商推理，也未读取或修改真实 Codex 用户配置；无数据库迁移。

## 0.27.1（修复第三方模型工具回合里多出的空消息项）

### 变更

- **第三方模型的工具调用回合不再携带空的 assistant message 项**。流式适配器原先把 `delta` 里"存在 `content` 字段"当作有文本，而 DeepSeek、硅基流动等上游**首个 chunk 就是 `content: null`**，于是适配器在 function_call 之前先注册并下发了一个 `content: []` 的 message 项。第一方平台的同一回合只返回 function_call，没有这个空项；第三方模型因此出现"回复一句就停/不调工具"的回合形态。
  现在 message 项只在**真的收到文本**时才注册（`EnsureMessageAdded` 由文本路径触发），纯工具回合的 `output` 只有 `function_call`；先文本后工具的回合仍保持 `message` + `function_call` 两个项。
- 版本升至 `0.27.1`；无数据库迁移、无配置格式变更。

### 验证

- 全量 Release 测试 498/498（新增 2 项流适配器用例：纯工具回合不含空消息项、先文本后工具仍只有一个 message 项）。
- 真实链路：用 Codex CLI 的**原始请求体**（23 个工具声明 + 22k 上下文）回放打网关，修复前 `completed.output` 为 `message(content=0) , function_call`，修复后为 **仅 `function_call`**，且函数调用参数流（`function_call_arguments.delta`）完整。
- 上游对照（同一模型、同一载荷，绕开网关直连）：DeepSeek 官方 TTFT 0.7s、硅基流动 TTFT 2.0s，均在 3 秒内返回工具调用块——排除"上游过慢导致客户端重连"这一假设。
- 生效方式：替换网关程序并重启 Codex 即可。
- 管理安装器 `artifacts/LLMGateway-Setup-0.27.1.exe`：FileVersion `0.27.1.0`、76.5 MiB、SHA-256 `B1AC81D184BD6B96CD2BEE19B904B0E33C49AE3EC64CF115A61FB70A80E5E603`；`eng/Validate-Project.ps1` 发布门禁通过；只编译与校验，未运行或安装。

## 0.27.0（第三方模型的压缩由网关自行完成）

### 变更

- **第三方模型现在可以压缩会话**。此前该功能不可用：Codex 按 provider 名字（内置 `openai`）判断"支持远程压缩"，因此对每个被路由的模型都会发一个远程压缩回合（input 末尾为 `{"type":"compaction_trigger"}`，turn metadata 为 `request_kind: "compaction"`），并要求流里**恰好一个** `{"type":"compaction","encrypted_content":...}` 输出项，否则整轮失败。第三方模型无法产出 OpenAI 的加密块，网关此前直接 422。现在按 OpenCodex 的思路由网关自行充当摘要器：
  - 检测压缩回合后，丢掉触发器、去掉工具/工具选择/结构化输出等控制项、追加 codex-rs 原文的压缩提示词（`core/templates/compact/prompt.md`），并以非流式方式收集整段回答；
  - 把回答包进网关自有信封 `lgw1:` + base64（**不是加密**，只是与 OpenAI 密文区分；前缀刻意与 OpenCodex 的 `ocx1:` 不同，避免互相误读），合成为唯一的压缩输出项；流式回合会以 `response.created` → `output_item.done` → `response.completed` 的紧凑事件序列回给客户端；
  - 后续回合客户端会把该压缩项原样回传，网关解码信封并把摘要**以用户消息形式**注入（前缀沿用 codex-rs 的 `summary_prefix.md`），第三方模型因此真正读到压缩后的历史；无法解码的 OpenAI 原生密文退化为一句"历史已压缩但本模型无法读取"的说明，而不是静默丢弃。
- **usage 字段按 Codex 契约补齐**：Codex 的响应解析器要求 `response.completed` 的 usage 同时含 `input_tokens`/`output_tokens`/`total_tokens`，上游只报部分字段会整轮失败；网关做 Chat→Responses 名称翻译，缺失项补 0（宁可少报也不失败）。
- **重放缓存不再拒绝尾部控制项**：`compaction_trigger` 与 `additional_tools` 属于请求级标记而非会话内容，此前会让压缩回合在进入路由前就被 422 拒绝。
- 新增版本升至 `0.27.0`；无数据库迁移、无配置格式变更。

### 验证

- 全量 Release 测试 496/496（新增 `CodexCompactionTests` 覆盖：压缩回合识别、摘要器请求改写、信封往返、合成项恰好一个、usage 翻译与补 0、重放解码注入、空摘要拒绝）。
- 真实链路：Codex CLI 触发自动压缩后 `turn.completed`，会话文件里恰好 1 个压缩项且带 `lgw1:` 信封；下一轮恢复 `turn.completed`。
- 上游抓包（本机替身上游记录网关实际发出的请求体）确认：压缩项在**直接请求**中也会被翻译成用户消息，摘要文本连同 codex-rs 的 summary_prefix 出现在发给路由模型的 messages 里，且 `lgw1:` 信封不会泄漏给上游。这条用例同时锁死了本次修复的一个真实缺陷——压缩项一度被当作"可丢弃状态"丢掉，路由模型因此静默失去压缩历史。
- 生效方式：替换网关程序并重启 Codex 即可，无需再次点击“连接 Codex”。
- 管理安装器 `artifacts/LLMGateway-Setup-0.27.0.exe`：FileVersion `0.27.0.0`、76.5 MiB、SHA-256 `FE06CB34BEB48593A9500618E2CC788FE750270DDAD04AD2B53CB2B15378CA6C`；`eng/Validate-Project.ps1` 发布门禁通过；只编译与校验，未运行或安装。**注**：该文件随后从版本提交 `66ab924` 重新构建以补回本地保留位，重建件 SHA-256 为 `50FE7972FF1A5568B5CDB8C7211E969D997FAD42A3A7F0EC067F40561FD583D1`（Inno Setup 含编译期时间戳，重建哈希不保证与原件一致），当前 `artifacts/` 内文件为重建件。

## 0.26.2（修复压缩会话与 Code-mode 历史无法切第三方模型）

### 变更

- **修复"压缩过的旧会话切第三方模型失败"**：Codex 在会话压缩后会把一个 `compaction` 输入项（OpenAI 加密摘要）放进请求，历史压缩过的会话切第三方模型时网关整轮 422 报 `Input item type 'compaction' is not supported.`。实测确认该标记之后 Codex 仍会发送**完整的可见消息历史**（一次恢复请求的 input 是 `compaction + 7 条 message`），所以跳过这个标记不会丢任何可见内容，只是那份加密摘要本来就无法跨供应商解读。`reasoning`（加密推理）、`item_reference`（指向已随请求重复发送的历史）、`web_search_call`（上游无法重现的托管搜索）按同一原则跳过。
- **Code-mode 历史成对跳过**：Codex code-mode 的 `custom_tool_call`（参数是一段 JavaScript 程序）与其 `custom_tool_call_output`、以及 `local_shell_call` 一起跳过——它们对第三方上游既无法执行也无法表达，保留单侧还会产生"没有对应调用的工具结果"。
- **新增重放完整性校验**：保留的 `function_call` 若在本请求内找不到对应的结果，网关明确报错（`input`），而不是把它透传给上游换取一个含糊的 400（实测上游会返回 "An assistant message with 'tool_calls' must be followed by tool messages"）。
- 版本升至 `0.26.2`；无数据库迁移。

### 验证

- 全量 Release 测试 482/482（新增 3 项重放用例：加密/引用/托管项跳过、code-mode 成对跳过、孤立 function_call 拒绝）。
- 真实端到端：把用户一份**真实的 Codex Desktop 会话**（其历史首项即 `compaction` 标记）复制到隔离 CODEX_HOME，用第三方模型 `DeepSeek/DeepSeek-V4.1-Flash` 恢复——修复前 422 `Input item type 'compaction' is not supported.`，修复后整轮完成并消耗约 7.2 万输入 token（完整历史已带上），网关记账上游 `deepseek-flash`。全程未触碰 8317 现有实例与真实 `~/.codex`。
- 生效方式：替换网关程序并重启 Codex即可，无需再次点击"连接 Codex"。
- 管理安装器 `artifacts/LLMGateway-Setup-0.26.2.exe`：FileVersion `0.26.2.0`、76.4 MiB、SHA-256 `B08EA20EEE799C379249EE49E01C61E0D62D2A95BAA774CD99FB54DB0D13D920`；`eng/Validate-Project.ps1` 发布门禁通过；只编译与校验，未运行或安装。

## 0.26.1（修复 Codex 桌面端第三方模型 422 与第一方重连阶梯）

### 变更

- **修复第三方模型每次请求 422**：Codex 桌面端会在 Responses 请求体里带 `stream_options`，而适配器把它当作"无安全映射"参数整次拒绝，报 `The Responses parameter 'stream_options' has no safe Chat Completions mapping yet.`。`codex exec` 不发该字段，所以此前抓包未暴露。现在 `stream_options.include_usage` 按同义映射为上游 Chat Completions 的 `stream_options`（`false` 时省略），嵌套未知键忽略（它们只可能请求网关不转发的响应元数据，视为致命会再次阻断所有请求），非布尔值仍显式报错。
- **修复第一方模型"重连 5 次才成功"**：Codex 客户端会先用 `GET /v1/responses` 做 Responses WebSocket 升级探测；网关原本由 Kestrel 对只映射 POST 的路由回 405，客户端因此跑完整个重试阶梯（约 5 次 WebSocket 重连）才回退 HTTPS。`/v1/responses` 现在显式处理 GET 升级请求并以 **426 Upgrade Required + `Sec-WebSocket-Version: 13`** 应答（实测客户端首次即干净回退，WebSocket 尝试从 5 次以上降到 1 次，日志不再出现 `Reconnecting... n/5`）。非升级的 GET 仍返回 405 `method_not_allowed`。
- 版本升至 `0.26.1`；无数据库迁移。

### 验证

- 全量 Release 测试 479/479（新增 4 项 `stream_options` 映射用例）。
- 隔离网关（进程内实例 + 独立数据目录，**未触碰 8317 现有实例与真实 `~/.codex`**）实测：带 `stream_options` + `Content-Encoding: zstd` + ChatGPT 令牌的请求返回 200，网关记账上游为 `deepseek-flash`；Codex CLI 第三方模型整轮 `turn.completed`，WebSocket 升级探测 1 次（426/`sec-version=13`）后直接走 HTTPS。
- 生效方式：替换网关程序后无需再次点击"连接 Codex"（本次仅改服务端与适配器行为），重启 Codex 即可。
- 管理安装器 `artifacts/LLMGateway-Setup-0.26.1.exe`：FileVersion `0.26.1.0`、76.5 MiB、SHA-256 `668AC6B0959D2708DF889D31F094D35A72FD96BB6D6540B53ECF1EFB2A620777`；`eng/Validate-Project.ps1` 发布门禁通过；只编译与校验，未运行或安装。

## 0.26.0（Codex 集成改为保留 ChatGPT 登录的 openai_base_url 方案）

### 变更

- **保留 Codex 的 OpenAI 账号登录**。0.25.x 用自定义 `llm_gateway` provider，把根 `model_provider` 改成网关，Codex 因此失去账户菜单与 ChatGPT 登录态。实测 Codex 0.156.1 拒绝覆盖内置 provider（`model_providers contains reserved built-in provider IDs: 'openai'`），所以采用 OpenCodex 同思路：根 `model_provider` 保持 `"openai"`，只写 `openai_base_url`（外加原有 `model_catalog_json`）指向网关。Codex 仍以 ChatGPT 令牌认证，登录与账户菜单保持可用；模型选择依旧由目录里的 Gateway 模型 ID 决定上游，同一会话内可切换 GPT 与第三方模型。
- **网关接受本机 Codex 客户端的 ChatGPT 令牌**。`openai_base_url` 模式下 Codex 不再发送 Local API Key，而是发送 ChatGPT access token 与 `chatgpt-account-id` 头。网关新增该鉴权路径：仅接受可解析、且 `chatgpt_account_id` 声明与请求头一致的 JWT（`CodexClientToken`），由 app_settings `Codex.AcceptClientToken` 显式开启（默认关，连接 Codex 时自动写入）。令牌只在本机校验、不转发给任何上游；GPT 请求仍由网关自查 `oauth_accounts` 决定计费账号，令牌声明的账号匹配时优先使用。
- **删除过时的 provider 管理区块**。`config.toml` 中旧的 `[model_providers.llm_gateway]` 会让 Codex 拒绝加载配置，`Apply` 现在会校验并移除它；旧根区块（2/3 行）与其哈希仍被接受，`恢复原始配置` 对 0.25.x 写入的配置依然可用。
- **修复模型选择器不显示"供应商/模型"**。`/v1/models/codex` 的 `display_name` 由短名改为完整公开模型 ID，Codex 直接渲染为 `供应商/模型名称`；GPT 原生行仍由合并器保留其原生显示名。
- **修复 Codex 内不能切换思考强度**。Codex 只为声明了 `supported_reasoning_levels` 的模型显示强度选择器，而 bundled 目录里 GPT-6 行的该字段为空、第三方模型多数未声明。网关现在对支持推理的模型一律发布档位（未显式配置时用 low/medium/high/xhigh 默认阶梯）并给出 `default_reasoning_level`；合并器会把网关档位补给 bundled 中的同名行（仅在其为空时）。
- **支持 Codex 压缩请求体**。`openai_base_url` 模式下 Codex 用 `Content-Encoding: zstd` 压缩请求体（体量约 80 KB），网关原先只按 UTF-8 解析，导致 `Invalid UTF-8 request body` 且请求无法进入路由。`RequestBodyReader` 现在同时支持 zstd 与 gzip 解压，解压后再按同一上限校验大小；不支持的编码返回 415 `unsupported_content_encoding`。zstd 使用纯托管 `ZstdSharp.Port 0.8.7`（无原生依赖，自包含发布不受影响）。
- 新增适配器/配置编辑器/令牌/压缩体测试；版本升至 `0.26.0`；无数据库迁移。

### 验证

- 全量 Release 测试 475/475。
- 真实端到端（进程内网关 + 独立数据目录 + Codex CLI 0.156.1，**未触碰 8317 现有实例与真实 `~/.codex` 配置**）：`model_provider = "openai"` + `openai_base_url` 指向网关时，`codex login status` 报 `Logged in using ChatGPT`；抓包确认请求带 1756 字符 ChatGPT JWT 与 `chatgpt-account-id`，`Content-Encoding: zstd`。修复后 `gpt-6-luna`（GPT OAuth 上游）与会话内切换 `DeepSeek/DeepSeek-V4.1-Flash`（第三方上游）均 200，网关记账上游分别为 `gpt-6-luna`、`deepseek-flash`；使用同一 captured 真实载荷的探针回归覆盖工具调用、工具结果回传与跨上游续接，全部通过。
- 已知限制：Codex 会先尝试 `ws://` WebSocket 传输（网关返回 405），随后自动回退到 HTTPS，每次会话可见数条 WebSocket 回退告警，不影响功能。
- 升级方式：安装后需在 Gateway 设置页再次点击“连接 Codex 并同步模型”（会重写根配置区块、移除旧的 provider 区块并开启令牌鉴权），然后重启 Codex。
- 管理安装器 `artifacts/LLMGateway-Setup-0.26.0.exe`：FileVersion `0.26.0.0`、76.5 MiB、SHA-256 `04372BE534BF5CE36CFBE6B8539C91086294D6FD305245DCB6A68D5399828B82`；`eng/Validate-Project.ps1` 发布门禁通过；只编译与校验，未运行或安装。为支持 zstd 请求体新增纯托管依赖 `ZstdSharp.Port 0.8.7`。

## 0.25.2（修复 Codex 第三方模型凭据与工具适配）

### 变更

- 修复 Codex 调用第三方模型时报 `provider auth command 'powershell.exe' exited with status exit code: 1: LLM Gateway credential retrieval failed.`：`get-api-key.ps1` 在 Windows PowerShell 5.1 下未预加载 `System.Security` 程序集，`[System.Security.Cryptography.ProtectedData]` 类型无法解析，DPAPI 解密在读取密钥前即失败。脚本现先 `Add-Type -AssemblyName System.Security` 并静默进度输出；真实复现与修复后均验证退出码 0、输出 52 字符 `sk-loc…` 密钥。
- `[model_providers.llm_gateway.auth]` 新增 `refresh_interval_ms = 600000` 与 `timeout_ms = 30000`：凭据命令需要启动进程，Codex 默认按请求重复执行；缓存后由 Codex 侧复用 bearer 令牌。仍兼容 0.25.1 及更早写入的 provider 管理区块（旧区块哈希白名单），恢复操作不会因旧格式被拒。
- `/v1/responses` 的 Responses→Chat Completions 适配不再拒绝 Codex 的托管工具声明。Codex CLI 0.156.1 会发送 `{"type":"namespace","name":"multi_agent_v1",…}` 与 `{"type":"web_search",…}`，旧实现直接以 422 `Only function tools can be adapted.` 拒绝整次请求，导致第三方模型完全不可用。现在 function 工具照常转换，无法由第三方上游执行的托管工具族（namespace/web_search/code_interpreter/file_search/image_generation/computer_use_preview/mcp）按声明省略，未知类型仍显式报错。
- 跨上游续接修复 `developer is not one of ['system', 'assistant', 'user', 'tool', 'function']`：重放的 Responses 指令项使用 `developer` 角色，现映射为 `system`，同会话从 GPT OAuth 切到第三方模型不再因角色名被上游 400 拒绝。
- `include` 中仅含上游不可表示的 `reasoning.encrypted_content` / `message.output_text.logprobs` / `message.input_image.image_url` 时按无内容语义丢弃；其他取值仍拒绝。`prompt_cache_key` 原样保留并透传，`client_metadata` 丢弃。
- 版本升至 `0.25.2`；无数据库迁移。

### 验证

- 适配器定向测试覆盖托管工具省略、`include` 丢弃与拒绝、未知工具类型拒绝、`developer`→`system` 映射；配置编辑器测试覆盖凭据缓存字段与旧 provider 区块哈希兼容。全量 Release 测试 451/451。
- 真实端到端（独立数据目录的进程内网关 + Codex CLI 0.156.1，未触碰 8317 现有实例与真实 Codex profile）：抓取的真实 Codex 请求体 200；工具调用轮次返回 `function_call`；工具结果回传 200；同会话 `previous_response_id` 跨上游切换（GPT OAuth → 第三方）200。Codex CLI 实测 `gpt-6-luna`（GPT OAuth 上游）与会话内切换至 `DeepSeek/DeepSeek-V4.1-Flash` 均 200，网关记账上游分别为 `gpt-6-luna` 与 `deepseek-flash`。
- 旧实例（未含本修复）对同一 Codex 请求返回 422 `Only function tools can be adapted.`，与本修复后的 200 形成前后对照。
- 升级方式：需在 Gateway 设置页再次点击“连接 Codex 并同步模型”，以重写凭据脚本与 provider 管理区块，然后重启 Codex。
- 管理安装器 `artifacts/LLMGateway-Setup-0.25.2.exe`：FileVersion `0.25.2.0`、76 MiB、SHA-256 `849EF30BB14D5087F9393FA3F7CF98002B0BBFBA0B50971D106E2F126D83DF11`；`eng/Validate-Project.ps1` 发布门禁通过；只编译与校验，未运行或安装。
- 本机未安装 PowerShell 7，而 `eng/Build-Installer.ps1` 需要 PS7（`Path.IsPathFullyQualified`）；本次把便携版 PowerShell 7.4.6 解压到工作区 `tmp/ps7/` 临时使用，未安装或修改系统组件。

## 0.25.1（修正 Codex Gateway provider 认证配置）

### 变更

- 修正 Codex 自定义 provider 的命令式认证 TOML：`auth.command` 生成为可执行文件字符串，参数独立写入 `auth.args`，移除与命令式认证冗余的 `requires_openai_auth = false`。
- 继续识别并允许显式重新连接/恢复由 0.25.0 生成的旧管理区块；重新连接会安全替换旧认证格式，用户未点击连接前仍不修改 Codex 配置。
- 版本升至 `0.25.1`；无数据库迁移。

### 验证

- Codex 配置编辑器定向测试 14/14；全量 Release 测试 445/445。
- Release 强制重编译 0 错误、3 条既有警告。管理安装器 `artifacts/LLMGateway-Setup-0.25.1.exe`：FileVersion `0.25.1.0`、76 MiB、SHA-256 `EFFAC86F6E63394AF16791E40F97CB966D62072489ECBDCCDA3C8ADAC96EF90E`；只编译与校验，未运行或安装。
- 修复提交 `6cd3db6227f467502af4fed902e7db24785adf28` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.25.0 安装器已移入回收站；本地只保留最近两版 0.24.4 与 0.25.1，Git 源码历史保留。
- 未读取或修改真实 Codex 用户配置，未启动 Codex Desktop 或调用真实模型。旧 0.25.0 集成需在 Gateway 设置页显式再次点击“连接 Codex 并同步模型”以升级认证区块，然后重启 Codex。

## 0.25.0（Codex 模型选择器与 Gateway 路由）

### 变更

- 设置页新增 Codex 连接、模型目录刷新及配置恢复。使用一个稳定的 `llm_gateway` Responses provider；模型选择只切换 Gateway 公开模型 ID。GPT OAuth 模型优先保留可无冲突路由的 Codex 原生 slug，其他模型使用 Gateway 目录 ID；无数据库迁移。
- 新增经 Local API Key 鉴权的 `/v1/models/codex` 目录端点与合并器。从本机 Codex CLI bundled catalog 保留原生项目，并添加精确对应 Gateway 直连模型的条目；不列 Race，不虚报上下文或音频能力。目录为快照，刷新后需重启 Codex 才能更新选择器。
- Codex 配置仅在用户点“连接 Codex 并同步模型”时修改：自定义 root/provider 区块可校验与恢复，现有 config.toml 先备份；文本编码/换行保留，检测到外部变更、格式歧义或写入竞态时停止覆盖。恢复只还原 Codex root 设置并保留 DPAPI sidecar/备份以便重连。
- Local API Key 仅以当前 Windows 用户 DPAPI 密文存入 Codex 集成 sidecar，Codex 通过认证命令按需解密；不写入 TOML、环境变量或日志。目录同步在隔离的 CODEX_HOME 读取 CLI bundled 数据，并使用禁用代理/重定向的 loopback HTTP 客户端获取 Gateway 模型。
- `/v1/responses` 加入进程内有界会话语义重放：跨 Chat/Responses 路由或模型时可重放文本、图片输入、function call 与结果，支持历史 instructions 数组；缓存按 Local API Key 的 SHA-256 分区。相同 Responses 路由继续使用原生 previous_response_id。最多 2 小时、512 条、总计 32 MiB、单轮 8 MiB、链长 64；加密 reasoning 不跨供应商重放，未知/过期/超限上下文返回 409，不静默丢弃历史。无数据库迁移。

### 验证

- Codex 目录/配置/模型合并/Responses 回放与现有 Responses endpoint 定向测试 27/27；全量测试受限权限 443/444（唯一失败为 OAuth loopback listener 权限），允许本机回环监听后 444/444。
- Release 强制重编译 0 错误、3 条既有警告。管理安装器 `artifacts/LLMGateway-Setup-0.25.0.exe` 已构建并校验：FileVersion `0.25.0.0`、76 MiB、SHA-256 `C33276A4F633D03522A0F22B65CAFE5A97A2259391E76D1BF29002EC806FB562`；仅编译，未运行或安装。
- 实现提交 `fb84199f24488fa035ae8350a031753ba3c31f15` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.24.3 安装器已移入回收站；本地仅保留最近两个安装包 0.24.4 与 0.25.0，Git 源码历史保留。
- 未启动桌面 UI、未修改真实 Codex profile、未同步当前用户目录、未调用真实 GPT OAuth/第三方供应商；因此桌面模型选择器与真实同会话供应商切换仍需用户显式连接后运行验收。
- OpenAI Responses API 将 `previous_response_id` 定义为多轮续接方式，同时说明上一轮 instructions 不会自动带入下一轮；本版本跨路由实现因此重放必要语义历史。[官方 Responses API 参考](https://developers.openai.com/api/reference/cli/resources/responses/methods/create)

## 0.24.4（内置供应商卡片整合）

### 变更

- OpenCode Zen/Go、商汤日日新新版/旧版和 GPT OAuth 在供应商列表中始终各有一张内置卡片；已存在的供应商记录与凭据原样保留，缺少的类型以未配置卡片呈现，用户打开卡片时才创建默认记录。
- 删除“添加内置供应商”“GPT OAuth”和列表“刷新”按钮；保留“添加供应商”。供应商详情页的“返回”移至页头原刷新按钮位置。
- 将 GPT OAuth 纳入不可删除内置供应商；API Key 内置卡片初次配置前不显示启用/测试操作，未配置密钥时阻止模型测试。无数据库迁移。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；项目版本门禁通过。全量测试受限沙箱 417/418（OAuth 回环监听权限），允许本机回环监听后 418/418。
- 管理安装器 `artifacts/LLMGateway-Setup-0.24.4.exe`，FileVersion `0.24.4.0`、75.9 MiB、SHA-256 `A2960D4743352BE4710382F28716AC88ED9F8F4A45C3B0756B26F7EFDB53B7EE`；仅编译，未运行或安装。实现提交 `6d18836887c9cbefb882291bc03dde3c163aea85` 已推送到 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验远端指针一致；0.24.2 安装器已移入回收站，本地保留最近两版 0.24.3 与 0.24.4。Git 源码历史保留。
- 未启动桌面 UI，未触碰正在运行的安装实例或用户数据库；因此本轮未做真实窗口截图验收。无数据库迁移。

## 0.24.3（灵感附图复制与模型测试布局）

### 变更

- 移除供应商卡片上与“删除”执行相同操作的“移除”按钮。
- 灵感编辑页中点击任一附图即可复制图片到系统剪贴板，并在编辑状态区反馈复制结果；为附图预览提供屏幕阅读器名称和提示。
- 模型测试对话框的“基础测试/详细测试”单行排列；完成结果不再重复输出冗长摘要，但继续显示准备、进度、完成和失败状态，并以 Polite live region 通知屏幕阅读器。
- 测试结果展开项及其父容器改为横向 Stretch、清除布局外边距，便于使用可用客户区宽度；不修改测试调度或服务层，无数据库迁移。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；受限环境全量测试 417/418（唯一失败为 OAuth 回环监听权限），允许本机监听后 418/418；项目版本门禁通过。
- 管理安装器 `artifacts/LLMGateway-Setup-0.24.3.exe`，FileVersion `0.24.3.0`、75.9 MiB、SHA-256 `77C1C1B26B8198750CC3D5D6F0354A10E8C9B564AB547E18B778871C53BE3545`；仅编译，不运行或安装。
- 未能完成 IDE 预览或桌面多分辨率运行时验收：环境未发现 Visual Studio/Designer 窗口，已有另一安装路径的 Gateway 实例使用固定本机数据目录；为避免触碰用户数据，未启动第二实例。未修改测试调度/服务层。
- 功能分支已推送至 GitHub 私有仓库并通过远端指针核验；0.24.1 安装器已移入回收站，本地保留最近两个安装包 0.24.2 与 0.24.3。

## 0.24.2（侧边栏与供应商卡片精简）

### 变更

- 灵感列表底栏的“合并”按钮移至右侧，与“查看归档”并列。
- 侧边栏项目标签不再显示项目名；窗口标题随当前作用域显示为“侧边栏-项目名”，未绑定时为“侧边栏-未绑定”。
- 供应商卡片名称加粗，并移除卡片上的 URL、测试并发/超时及启用状态文字；OAuth 卡片不再显示登录/重新登录和账号管理按钮，点击卡片仍可进入详情页使用这些操作。
- 供应商卡片上的“删除”和“移除”当前共用同一删除处理器，行为没有区别；本版本未改变两者行为。无数据库迁移。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；受限环境全量测试 417/418（唯一失败为 OAuth 回环监听权限），允许本机监听后 418/418。
- 管理安装器 `artifacts/LLMGateway-Setup-0.24.2.exe`，FileVersion `0.24.2.0`、75.9 MiB、SHA-256 `7C99C9B8726B23597B542B3B5AAA6ED7A985E628F2311B890FB8683DA238320B`；仅编译，未运行或安装。未启动桌面 UI 截图验收，未修改用户数据。
- v0.24.2 功能分支已推送到 GitHub 私有仓库；远端提交指针核验通过后，旧版 0.24.0 安装器已移入回收站，目前保留 0.24.1 与 0.24.2。

## 0.24.1（灵感项目菜单与层级导航）

### 变更

- 项目菜单改由标签行右侧导航按钮悬停打开；一级页显示三横线，二级页切换为返回箭头并返回一级页。点击一级页按钮仍可打开/关闭菜单。
- 右侧项目名称仅显示当前作用域，不再触发菜单；移除编辑页标签行左侧的独立返回按钮。项目菜单顶部新增“打开主窗口”按钮，右侧导航按钮不再直接唤起主窗口。
- 新增侧栏页面层级导航和项目作用域接口，供未来标签页实现统一返回和项目数据隔离。无数据库迁移。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；全量测试受限环境 417/418（唯一失败为 OAuth 回环监听权限），本机监听权限下 418/418。
- 管理安装器 `artifacts/LLMGateway-Setup-0.24.1.exe`，FileVersion `0.24.1.0`、75.9 MiB、SHA-256 `3F3EA8E659A56FE4B83D758ED7218D34414F2FE17523C4DCC8ACE0BF4B729302`；仅编译，未运行或安装。未启动桌面 UI，未修改用户数据；无数据库迁移。

## 0.24.0（模型 API 性能统计）

### 变更

- 基于日常 API 上游调用记录，按近 30 天汇总各模型和供应商的输出 Token 速度、平均 TTFT 和请求成功率；供应商指标汇总其所有模型请求，模型测试中心的诊断请求不计入。
- 成功率按未取消的上游请求尝试计算，HTTP 2xx 视为成功；Token 速度按输出 Token 总量除以可测样本的生成时长（请求总耗时减 TTFT）加权计算，并展示有效样本数。缺失 TTFT/Token 数据不伪造数值；无数据时显示暂无记录。
- 在“编辑模型”窗口和“供应商编辑”卡片展示性能数据。复用已有 usage ledger 的耗时、TTFT、输出 Token 和状态码字段，无数据库迁移。

### 验证

- 性能聚合与 SQLite 时间窗口定向测试 13/13；Release 强制重编译 0 错误、3 条既有警告；全量测试在受限环境 417/418（唯一失败为 OAuth 回环监听权限），允许本机监听后 418/418。
- 管理安装器 `artifacts/LLMGateway-Setup-0.24.0.exe`，FileVersion `0.24.0.0`、75.9 MiB、SHA-256 `BFF916D8F90E0E9CCFEA65003928B771DD3D96B8676A5B075C1E53BDE97C6FEC`；仅编译，未运行或安装。未启动桌面 UI，未触碰用户数据库或真实供应商服务。

## 0.23.1（供应商列表与内置供应商入口优化）

### 变更

- 将 OpenCode Zen/Go、商汤日日新新版与旧版适配器从通用“供应商类型”中移出；供应商列表新增“添加内置供应商”入口，选择适配器后填写/保存配置，创建的供应商作为卡片出现在列表中。
- 内置供应商卡片与详情页均不显示删除操作，删除处理器也拒绝删除内置类型；仍可编辑和启停。普通 API 供应商及 GPT OAuth 的删除行为不变。
- 精简 GPT OAuth 卡片，移除本机账号、账号身份、授权状态及启停状态说明；将供应商开关移入卡片按钮行右侧，并放大卡片供应商名称。
- 无数据库迁移；版本升至 `0.23.1`。

### 验证

- Release 安装器构建校验通过，应用/XAML 编译 0 错误、3 条既有警告；本轮未运行全量测试，未启动桌面 UI 或触碰用户数据库。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.23.1.exe`，FileVersion `0.23.1.0`、75.9 MiB、SHA-256 `AF8CC39FCCD5D27398454E71BE1CACC345D415ED4A4ADB9E50CF86931FFB3BD8`；仅编译，不运行或安装。无数据库迁移。

## 0.23.0（OpenCode 与商汤日日新专项适配）

### 变更

- 新增 OpenCode Zen、OpenCode Go 内置供应商预设，按 OpenCode 官方客户端行为补充 `User-Agent`、`x-opencode-client`、`x-opencode-project`、`x-opencode-request` 与稳定会话标识请求头；对外部会话标识作兼容映射，不凭空生成会话 ID。Chat Completions 与 Responses 请求、竞速候选、模型测试和 MCP 图片识别均复用适配。
- OpenCode 的模型目录支持自动发现；模型可按单个模型选择 Chat Completions 或 Responses 上游协议，以匹配 Zen/Go 的不同模型端点。Anthropic Messages 与 `systemone` 协议未纳入本次适配。
- 调研确认当前 SenseNova 6.8 Preview API 使用标准 OpenAI Chat Completions，无需专有协议转换；另为官方旧版 Fusion 多模态 Chat API 增加独立内置预设与兼容转换：`max_tokens`/`max_completion_tokens` 转为 `max_new_tokens`，图片 URL 与旧响应/SSE 结构映射到标准 Chat 格式。旧版适配不宣称支持官方资料未确认的工具调用。
- 增加 OpenCode 专用请求头和 SenseNova 旧版请求/响应/流式转换回归测试；无需数据库迁移。版本升至 `0.23.0`。
- 研究记录：`docs/provider-opencode-sensenova-research-20260925.md`。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；全量测试 405/405 通过（OAuth 回环测试在受限沙箱首次运行受监听权限影响，开放本机回环监听后通过）。
- 未启动桌面 UI、未向真实 OpenCode/SenseNova 服务发送请求；安装器仅编译，不运行或安装。无数据库迁移。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.23.0.exe`，FileVersion `0.23.0.0`、76 MiB、SHA-256 `CA2B1A4EACD064D712B7897F9A6DB1CCFD465E93DD61E77BBFBE4EBF270E678C`；仅编译，不运行或安装。

## 0.22.2（模型开关紧凑布局）

### 变更

- 移除模型卡片 1.5x 与启用开关之间的弹性空白列，让两个开关紧邻按钮行排列，窄宽度下为启用开关留出完整显示空间。
- 无数据库迁移；版本升至 `0.22.2`。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；受限环境全量测试 389/390（唯一失败为 OAuth 回环监听权限），允许本机回环监听后 390/390 通过。
- 未启动桌面 UI 做实机截图验收，无数据库迁移。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.22.2.exe`，FileVersion `0.22.2.0`、75.9 MiB、SHA-256 `65816F3C7589237BD0E4D93C13C22ACDF82764909BB6F7205E843B6E9ADFC7D5`；仅编译，不运行或安装。

## 0.22.1（模型卡片交互精简）

### 变更

- 移除 OAuth 供应商独立的“获取模型”按钮；模型添加流程不变。
- 移除模型卡片“编辑”按钮，点击卡片非操作区域即可打开编辑对话框；测试、删除、复制 ID 和开关仍执行各自操作。
- 隐藏模型卡片 Fast 与启用开关上的“开/关”文字。
- 无数据库迁移；版本升至 `0.22.1`。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；全量测试 **390/390** 通过（受限环境下 OAuth 回环监听测试需提升本机监听权限后重跑）。
- 未启动桌面 UI 做实机截图验收，无数据库迁移。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.22.1.exe`，FileVersion `0.22.1.0`、75.9 MiB、SHA-256 `26C7BCAFF7C0783DB99787C4BCE5F81D88B232A3C9A00F74F5DC93324ECB08A0`；仅编译，不运行或安装。

## 0.22.0（供应商详情与模型测试界面优化）

### 变更

- 清理供应商页面和模型列表的说明文案；供应商编辑卡移除 Key 提示、并发/超时输入，限额参考关闭时编辑卡按自身内容高度布局；“已添加的模型”区域增加卡片背景。
- 将测试最大并发和上游超时移入“测试所有模型”的设置窗口，置于测试范围选项之后；新建供应商及未设置值的默认超时为 10 秒，仍可清空为不限时。两项仍保存为供应商配置：并发限制也用于该供应商的竞争池调用，超时适用于其上游请求。
- 基础测试调整为文本、工具、图片；流式、Reasoning、视频、上下文、缓存和性能测试保留在详细测试。移除测试项括号说明、开场提示及“模型测试中心”标题前缀。
- 精简模型卡片为模型名称、综合成本和基础测试结论；新增“复制ID”，使用网关目录相同的下游 ID 生成规则。1.5x 开关并入底部操作行，模型启用开关靠右对齐。
- 无数据库迁移；版本升至 `0.22.0`。

### 验证

- Release 强制全量重编译：0 错误、3 条警告；完整测试 **390/390** 通过，新增基础测试摘要测试 9/9。
- 未启动桌面 UI 做布局截图验收，未运行剪贴板真实接收端验证。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.22.0.exe`，FileVersion `0.22.0.0`，75.9 MiB，SHA-256 `40880AFDC51241111957FD6221939D481018E4BC8D7303C16975E3EF5B1A593B`；仅编译，不运行或安装。

## 0.21.0（灵感评审优化与需求合并）

### 变更

- 灵感评审聚焦当前条目在项目中的可行性、实施注意事项和可直接执行的优化提示词；不再读取或参考同一项目其他灵感及其优先级。项目资料仍按现有规则作为不可信参考上下文。
- 灵感列表新增“合并”选择模式：每张卡片按钮行左侧显示复选框；选中至少两条后进入“需求合并”页，上方展示来源灵感，下方展示模型生成的合并提示词，并可重新生成。
- 合并请求仅使用来源标题/正文与附图，不发送优先级和评审结果。附图以 Chat Completions 多模态图片部件发送给当前评审模型；所选图片总量限制为 20 MiB，读取、格式或视觉能力错误会明确提示，不静默丢弃图片。
- 无数据库迁移；版本升至 `0.21.0`。

### 验证

- 灵感提示词定向测试 9/9；全量测试在受限环境中 380/381（唯一失败为本机 OAuth 回环监听权限），提升本机监听权限后全量 381/381 通过。解决方案 Release 强制重编译 0 错误、3 条既有警告；版本绑定安装器门禁通过。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.21.0.exe`，FileVersion `0.21.0.0`，75.9 MiB，SHA-256 `B4DEAD86BC5A87273FA36614D4EB280FA604E7AC5652014DFB538A1F8F0BA516`；仅编译，不运行或安装。
- 未启动桌面 UI 做实际布局验收，也未向真实视觉模型发送请求。

## 0.20.6（灵感保存状态指示与项目卡片布局）

### 变更

- 编辑灵感输入框底部状态条：内容与原文一致或保存成功时为绿色；文字修改未保存时为黄色。灵感展示页的新建输入框底条改为绿色。
- 未保存修改确认框移除说明句，按钮顺序调整为“保存并返回 / 继续编辑 / 放弃修改”。
- 项目菜单卡片铺满可用宽度，与“添加项目”“未绑定”按钮左右对齐；删除操作内嵌在卡片右侧，以分隔线区分，宽度约两个汉字。双击确认提示缩短为“确认”。
- 无数据库迁移；版本升至 `0.20.6`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；完整测试 372/372 通过。
- 未启动桌面 UI 做实际颜色状态/窄窗口项目菜单截图验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.6.exe`，FileVersion `0.20.6.0`，75.9 MiB，SHA-256 `722F8BE8374914F737DB554236FB48BD2B47DBB47A6B9C1659A9417ECB1CE38C`；仅编译，不运行或安装。

## 0.20.5（侧栏提示清理、滚动与编辑确认优化）

### 变更

- 项目菜单背景改用系统不透明底色，避免底层灵感卡片透出。
- 活动/归档灵感列表的滚动指示条贴近窗口内容区右边缘，卡片容器预留 12 DIP 间隔，避免滚动条覆盖卡片。
- 移除输入框下方的 InfoBar 提示卡片；创建灵感粘贴图片时保留图片预览，但不再显示“已暂存”提示。
- 灵感卡片复制取消剪贴板格式回读检测与失败/跳过图片提示。点击复制后尽力写入文字和图片，并继续将活动卡片标记为“在审”；不再因系统返回不完整格式信息误报失败。
- 移除灵感卡片主体、优先级按钮和附图上的悬停提示；未保存修改确认窗口改为可换行的纵向按钮布局，适配窄窗口。
- 无数据库迁移；版本升至 `0.20.5`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；完整测试 372/372 通过。
- 未启动桌面 UI 做实际缩放、滚动条位置或剪贴板接收端验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.5.exe`，FileVersion `0.20.5.0`，75.9 MiB，SHA-256 `D10C5FAE0F07029FDFA9BF37809A7D6D6BBA6C67B1D2035BFC136CDDDA1AEF28`；仅编译，不运行或安装。

## 0.20.4（侧栏标签栏紧凑化与项目菜单主题修正）

### 变更

- 标签行高度从 56 缩至 44 DIP，返回/打开主窗口控件从 40 缩至 32 DIP；项目标签字号和内边距同步收紧，打开主窗口图标改为房子。
- 项目管理菜单及按钮改用与侧栏卡片一致的主题背景和边框资源，避免弹出菜单呈纯黑色、与窗口配色脱节。
- 项目菜单改为占满触发标签右侧剩余可用宽度；窗口调整大小时由布局自动伸缩，不再使用一次性固定宽度计算。
- 无数据库迁移；版本升至 `0.20.4`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；完整测试 372/372 通过。
- 未启动桌面 UI 做实时截图/窄宽窗口验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.4.exe`，FileVersion `0.20.4.0`，75.9 MiB，SHA-256 `551ED055C5CDD08640B07676761E9A4A3E749D57D1A40E7842C71E6D25EAF84C`；仅编译，不运行或安装。

## 0.20.3（侧栏项目菜单与归档保留期限）

### 变更

- 项目菜单改为侧栏同一视觉树内的悬浮面板，修复鼠标停留在“灵感”标签上却因原生 Flyout 指针离开事件而自动关闭的问题；离开标签和菜单区域后仍自动关闭。
- 重排标签行：返回按钮、项目标签和打开主窗口按钮垂直居中；打开主窗口按钮固定在标签行最右侧。项目菜单宽度按可用空间适配，不启用横向滚动。
- 移除旧归档提示，明确显示“归档灵感保留 7 天，之后自动删除”。归档时间超过 7 天的条目会在侧栏加载时清理，软件运行期间每小时再次检查；按所有工作区清理，数据库级联删除评审/附件记录，并在事务提交后删除对应图片文件。刚好 7 天及更近的归档不删除，活动灵感不受影响。
- 新增过期归档清理仓储回归测试；无数据库迁移。
- 版本升至 `0.20.3`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；灵感 SQLite 仓储测试 9/9 通过；完整测试 372/372 通过（完整套件需在沙箱外运行，以允许既有 OAuth 回环监听测试绑定本机端口）。
- 未启动桌面 UI 做实时指针/布局验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.3.exe`，FileVersion `0.20.3.0`，75.9 MiB，SHA-256 `66E5F55977DBED692338D9617AF6374CA4DC90F7F408DDAE6A199A6920AD1558`；仅编译，不运行或安装。

## 0.20.2（外置侧边栏与灵感编辑界面细化）

### 变更

- 项目菜单的未绑定入口简化为“未绑定”；鼠标离开标签和菜单区域后自动关闭，菜单宽度按标签右侧剩余空间适配，并禁用横向滚动。
- 侧栏窗口标题改为“侧边栏”，主窗口导航项和托盘菜单项改为“外置侧边栏”。
- 灵感编辑时，返回按钮移到标签栏左侧并缩为图标；标签栏右侧新增打开网关主窗口的图标按钮。移除编辑页说明行和显式保存按钮，Ctrl+S 保存保留。
- 编辑页评审区标题简化为“评审”，移除标题下方的评审状态行；无结果时显示灰化“未评审”。没有附件时不再显示占位文字。
- 灵感卡片仅显示标题、图片预览和操作按钮，不再展示评审内容或“已完成评审”状态；原评审状态边框颜色保留。无数据库迁移。
- 版本升至 `0.20.2`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；按本轮约定未运行测试，未启动桌面窗口做 UI 交互验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.2.exe`，FileVersion `0.20.2.0`，75.9 MiB，SHA-256 `DE56EE71A3DD42344EC5211D15B32AECE7A783FB7F324219E972F78128AAD5EF`；只编译，不运行或安装。

## 0.20.1（未绑定灵感列表入口与本机绑定迁移）

### 变更

- 项目菜单中的“未绑定 · 查看灵感”打开未绑定灵感列表，而不是归档页；从未绑定归档页点击也会返回未绑定活动列表。
- 将本机原有全部未绑定灵感绑定到已登记的 `E:\07Code\LLM gateway` 项目；单事务仅更新条目的 `WorkspaceId`，正文、评审、优先级、图片附件、归档状态和时间戳均保留。无数据库结构迁移。
- 版本升至 `0.20.1`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；按要求未运行测试，未启动桌面窗口做 UI 交互验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.1.exe`，FileVersion `0.20.1.0`，75.9 MiB，SHA-256 `36693EDE5FBC81CC6E36AFE11FD021355CBB06E21ECCCD5EFB3116F99DE1ECA6`；只编译，不运行或安装。

## 0.20.0（项目灵感绑定与项目文档辅助评审）

### 变更

- 灵感标签页悬停/点击可打开项目菜单；顶部添加项目，项目列表独立滚动；使用 Windows 文件夹选择器登记项目，并记忆上次选择。
- 活动灵感、归档、编辑、优先级、在审状态、附件和评审均按项目 WorkspaceId 隔离；跨项目读取和修改仍需同时匹配项目与灵感 ID。
- 删除项目需在 1.5 秒内双击确认；项目灵感原子转入“未绑定”，全部归档；保留已有评审、优先级、附件与原归档时间，并清理待自动评审 ID。删除项目不会删除灵感或图片。
- 评审项目条目时，先读取根目录首选 README 并将全文加入上下文；随后从 `docs` 递归选择最多 4 个相关 Markdown/文本片段（最多 8,000 字符），同项目参考灵感最多 6 条。README 全文不截断；资料内容作为不可信参考，不执行文档中的指令；无 README/docs 或读取失败时给出状态提示。
- MCP 新增项目列表工具，并允许 `create_inspiration` 显式指定已登记项目；未指定则进入“未绑定”。仓储拒绝写入已删除的项目 Workspace。
- 新增 SQLite migration `202609250018_InspirationProjects`；已有 `local` 灵感保持未绑定，不执行搬迁。
- 版本升至 `0.20.0`。

### 验证

- Release 强制重编译通过，0 错误、3 条既有警告；本轮未新增或运行测试，未启动桌面窗口做 UI 交互验收。
- self-contained 管理安装器：`artifacts/LLMGateway-Setup-0.20.0.exe`，FileVersion `0.20.0.0`，75.9 MiB，SHA-256 `D6A2B24480EAD42C008BB4317F39C65ECCD0B2CF7C2ACBC74C61F7D99FF83E88`；只编译，未运行或安装。

## 0.19.3（评审应用优先级与灵感紧凑布局）

### 变更

- 评审模型输出 P0–P3 时，直接将灵感条目的优先级更新为该值；输出 `null` 时保留现有优先级。原始灵感内容仍不允许评审模型改写。
- 将评审 JSON 解析器移到 Core，并覆盖新 `priority` 字段、旧 `suggested_priority` 兼容、显式 `null`、代码围栏和无效优先级。
- 评审结果和优先级在同一 SQLite 事务中完成，并按评审开始时的条目更新时间做乐观并发校验；评审期间被用户修改的条目不会被旧结果覆盖。
- 缩小灵感卡片内容、缩略图、按钮和间距，并收紧底部自动评审/置顶/查看归档控件以提升窄窗口可用空间。
- 新增评审优先级写回、无建议时保留原值、陈旧评审不覆盖用户更新的仓储回归测试；无数据库迁移。
- 版本升至 `0.19.3`。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；版本门禁通过；灵感解析与 SQLite 仓储定向测试 26/26 通过；正常本机权限下全量测试 **371/371 通过**。受限环境中的全量测试会因 OAuth `HttpListener` 无法启动而有 1 项环境失败。
- self-contained 管理安装器 `artifacts/LLMGateway-Setup-0.19.3.exe`，FileVersion `0.19.3.0`，75.8 MiB，SHA-256 `02584F6721AFF01C27F34EDADC11763DADC8AA85572A1B66BF8959E7215B3B1C`；只编译、未运行或安装。未启动桌面窗口做窄宽截图验收。

## 0.19.2（修复 8 项测试失败）

### 变更

- 修正 `CompositeModelCostTests` 的 `[InlineData]` 类型，让整数值以 `double` 传入 `double?` 参数，测试可进入实际断言。
- 修正缓存成本测试的期望值为 0.19，并明确普通输入与缓存输入分别计费的算术。
- 修正额度窗口测试夹具：周期锚点为 04:00，额度校准时刻为 06:00，保持窗口/校准两个时间语义分离。
- 修复启用“调用启动”但没有额度基线时的恢复逻辑：从 `ArmedAtUtc` 查询首笔上游调用，以该调用启动周期；忽略武装前或未来的账本结果；无调用继续等待。对缺少武装时间的旧配置不回溯历史调用。
- 增加无基线等待、忽略武装前调用和缺少武装时间时不查历史的回归覆盖。
- 版本升至 `0.19.2`；无数据库迁移。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；项目版本门禁通过；全量测试 **364/364 通过**，原 8 项失败全部消除。
- self-contained 管理安装器 `artifacts/LLMGateway-Setup-0.19.2.exe`，FileVersion `0.19.2.0`，75.8 MiB，SHA-256 `DC64C720178840F0209C2A22F9A7ED5C9A71AB33A3A9642D8B3E5C96CC8BC0B7`；仅编译，未运行或安装。

## 0.19.1（灵感卡片按钮与附图复制修正）

### 变更

- 进一步缩小灵感卡片的优先级、复制、在审和归档四个按钮。
- 修复点击缩略图复制附图时的误报：剪贴板格式枚举检查可能对已成功提交的位图返回不准确结果；现在以 `Clipboard.SetContent` 与 `Clipboard.Flush` 是否正常完成作为成功判定，只有实际读取/提交异常才提示失败。
- 版本升至 `0.19.1`；无数据库迁移。

### 验证

- 灵感内容/排序定向测试 14/14 通过；项目版本门禁通过；Release 强制重编译 0 错误、3 条既有警告。
- 提权运行全量测试 361 项，353 通过、8 失败。5 个 `CompositeModelCostTests` 用例因 `[InlineData]` 整数无法绑定 `double?` 而未进入被测代码；`CostCalculatorTests` 的期望值算术不符（实现结果 0.19、测试断言 0.10）；`ProviderQuotaWindowCalculatorTests` 中 06:00 的周期起点与 04:00 的窗口断言/注释矛盾；`ProviderQuotaCycleActivationTests` 暴露无基线时 `RecoverAsync` 提前返回、没有查询已武装后的首笔调用。未修改这 8 项测试或配额逻辑。受限环境内 OAuth 回环测试无法启动 `HttpListener`，提权单测后通过；本轮全量测试在提权环境中该项通过。
- self-contained 管理安装器 `artifacts/LLMGateway-Setup-0.19.1.exe`，FileVersion `0.19.1.0`，75.8 MiB，SHA-256 `C81D911BBEF5A7487D144FA038CF74CE6B6D22A44546720FF392069F89A5CAD5`；仅编译，未运行或安装。未进行桌面 UI 与真实剪贴板接收端验收。

## 0.19.0（灵感列表密度、排序与附图交互）

### 变更

- 压缩灵感卡片边距、字号、操作按钮与附图缩略图；保留标题最多两行，不恢复正文摘录，并将评审结果限制为最多三行，使列表在较低卡片高度下展示更多条目。
- 修复窄窗口下归档标题被挤成竖排的问题：返回键和标题固定在首行，说明文字移到第二行自适应换行。
- 新建和编辑灵感输入框以两行内容为起始高度，随换行/自动折行增长；达到控件上限后在框内滚动。
- 活动与归档列表统一按“手动在审优先 → P0 至 P3（未设置最后）→ 创建时间由新到旧”排序，相同时间以 ID 稳定排序。
- 点击灵感卡片附图即可复制对应图片位图到 Windows 剪贴板；不弹成功提示，复制失败仍显示警告。
- 版本升至 `0.19.0`；无数据库迁移。

### 验证

- 灵感内容/自动评审/卡片排序定向测试 14/14 通过。
- Release 强制重编译 0 错误、3 条既有警告；全量测试 361 项，352 通过、9 项为既有成本/额度与本机 OAuth 回环环境失败。
- self-contained 管理安装器 `artifacts/LLMGateway-Setup-0.19.0.exe`，FileVersion `0.19.0.0`，75.8 MiB，SHA-256 `8E8E32C5F36A8E83BDDEF843550758FFA745E1A5D523E3D1D18E06DCFE56AA09`；仅编译，未运行或安装。
- 未进行桌面 UI 截图或真实剪贴板接收端验收。

## 0.18.0（灵感卡片、复制与自动评审修正）

### 变更

- 移除灵感新建成功与复制成功的提示浮窗；只有保存图片失败、复制附件失败等需要处理的情况仍显示提示。
- 灵感复制同时提供纯文本、内嵌图片的 HTML 与 RTF 格式，RTF 内嵌全部 PNG 图片和原文，供支持富文本粘贴的应用读取。
- 灵感卡片只显示标题，标题最多两行；未评审/评审失败为黄色边框，已评审为绿色，在审为蓝色。新建输入框固定为两行，提示文字在第一个分号后换行。
- 侧边栏窗口最小宽度由 360 DIU 降至 320 DIU。
- 自动评审只跟踪开关开启时新建的灵感，并将这些待处理 ID 保存到既有设置表以便重启后续跑；打开列表、开启开关或编辑既有条目都不会批量补评旧的未评审卡片。编辑后需手动重新评审。
- 简化 To Do 登录操作说明，并明确当前版本缺少通用登录应用时需要用户自备应用 ID 或等待后续版本。
- 版本升至 `0.18.0`；无数据库迁移。

### 验证

- 灵感内容、RTF 剪贴板和自动评审选择策略定向测试 11/11 通过。
- Release 强制重编译 0 错误、3 条既有警告；self-contained 安装器通过版本/运行时资源门禁，FileVersion `0.18.0.0`，75.8 MiB，SHA-256 `6F3355F456BC99514BC0E21E5A3DF851E84927347E411A86F38ABEB518A23FE0`。
- 全量测试 358 项，349 通过、9 项为既有成本/额度计算与本机 OAuth 回环监听环境失败；未进行桌面 UI 截图或真实剪贴板接收端验收。
- 安装器仅编译，未运行或安装。

## 0.17.0（Microsoft To Do 一键网页登录基础）

### 变更

- To Do OAuth 账号服务移至 Infrastructure；增加项目方公开 Entra Client ID 的构建期配置入口：可通过 `Directory.Build.props` 的 `MicrosoftToDoClientId` 或 `eng/Build-Installer.ps1 -MicrosoftToDoClientId <GUID>` 注入，不包含 Client Secret。
- 设置页提供连接 Microsoft To Do 主入口，自定义 Entra Client ID 收进高级设置；缺少项目方 Client ID 时明确提示并保留自定义应用登录。
- OAuth 登录成功后事务性替换当前 Client ID、DPAPI 保护的刷新令牌并清除旧清单；失败/取消不覆盖当前账号。刷新继续使用签发当前令牌的 Client ID；登出保留自定义 Client ID 偏好。
- 当前项目尚未注册/配置项目方 Entra 应用，因此本次生成版本的默认连接入口会提示未配置；设置项目方 Client ID 并重新构建后才提供免填写 Client ID 的默认登录体验。
- 版本升至 `0.17.0`；无数据库迁移。

### 验证

- 新增 To Do 账号服务回归 5/5 通过；Release 强制重编译 0 错误、3 条既有警告。
- 全量测试 356 项，347 通过、9 项为已有基线/本机环境失败（成本/额度计算及 OAuth 回环监听）；新增 To Do 测试全部通过。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.17.0.exe`，FileVersion `0.17.0.0`，75.8 MiB，SHA-256 `D551925F7706B7F450C5F3358AC3AE7F3CA7D4C006F65E4FC05105B9FC06C914`；仅编译，未运行或安装。真实 Microsoft OAuth/Graph 与桌面 UI 尚未验收；项目方 Client ID 尚缺。

## 0.16.9（灵感复制与编辑布局修复）

### 变更

- 灵感复制不再单独发布位图或图片文件列表，避免粘贴目标只取图片而丢弃文字；改为纯文本与包含文字、全部内嵌图片的标准 HTML 富文本。
- 编辑页输入框按实际换行和自动折行自适应高度；评审结果框随内容自然扩展，由编辑页滚动容器统一滚动。
- 移除编辑页“灵感内容（第一行 = 标题）”重复文案。
- 版本升至 `0.16.9`。

### 验证

- 灵感内容/SQLite 定向测试 14/14 通过；Release 强制重编译 0 错误、3 条既有警告。
- 全量测试 351 项，342 通过、9 项既有成本/配额与 OAuth 回环环境失败；未进行桌面 UI/真实目标应用剪贴板粘贴验收，无数据库变更。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.9.exe`，FileVersion `0.16.9.0`，75.8 MiB，SHA-256 `13E89E2C7806AD9F85ECEAF9A796EBD689471C95D374282EBEE8604931F9721D`；仅编译，未运行或安装。

## 0.16.8（灵感复制图片兼容修复）

### 变更

- 灵感卡片复制现在在剪贴板中同时提供纯文本、规范化 HTML、全部图片文件和首张位图；HTML 使用 Windows `HtmlFormatHelper` 生成标准剪贴板头部。
- 复制后刷新剪贴板数据，并验证图片格式已发布；无法读取的附件会在状态提示中明确列出，不再静默显示成功。
- 版本升至 `0.16.8`。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；灵感内容/附件定向测试 13/13 通过。
- 全量测试 350 项，341 通过、9 项既有成本/配额与 OAuth 回环环境失败；未进行桌面实时剪贴板验收，无数据库变更。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.8.exe`，FileVersion `0.16.8.0`，75.8 MiB，SHA-256 `1CD5FF309C0C31305AD512F2C85583A2B434D66C6D30CF8FC70427915D514D2D`；仅编译，未运行/安装。

## 0.16.7（灵感图片清晰度与卡片布局修复）

### 变更

- 灵感卡片附图与待保存图片预览的解码宽度提高至 384 像素，改善高 DPI 显示清晰度。
- 卡片操作按钮移至文本/图片预览下方独立行，并横跨卡片宽度排列，避免窄窗口下按钮伸入图片区域。
- 版本升至 `0.16.7`。

### 验证

- Release 强制重编译 0 错误、3 条既有警告；灵感内容/附件定向测试 13/13 通过。
- 全量测试 350 项，341 通过、9 项既有成本/配额与 OAuth 回环环境失败；未进行桌面 UI 截图验收，无数据库变更。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.7.exe`，FileVersion `0.16.7.0`，75.8 MiB，SHA-256 `2E6C11A97ED7FD64C297BD69B7F902928C3221044EB81DCB19EFF238C427D0F2`；仅编译，未运行/安装。

## 0.16.6（灵感图片展示区）

### 变更

- 灵感创建页移除自动评审/保存控件行，替换为待保存图片预览区；粘贴后立即显示缩略图，并可移除单张待保存图片。自动评审保留在底栏，保存可用 `Ctrl+S`。
- 灵感卡片右侧用于显示首张附件缩略图；多张附件时显示图片数量。缩略图限尺寸解码，归档卡片同样展示；无数据库变更。
- 版本升至 `0.16.6`。

### 验证

- 灵感内容/附件定向回归 13/13 通过；Release 强制全量重编译 0 错误、3 条既有警告。
- 全量测试 350 项，341 通过、9 项既有成本/配额计算与 OAuth 本机回环环境失败。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.6.exe`，FileVersion `0.16.6.0`，75.8 MiB，SHA-256 `588E1FAEA3394A5F7E7CFA292C11001B471A76F1A05C6CD5F74C8065B96419A0`；仅编译，未执行/安装。未进行桌面 UI 截图验收。

## 0.16.5（灵感剪贴板图片格式兼容）

### 变更

- 修复 Windows 剪贴板将图片以 BMP/DIB 等位图流提供时被 MIME 白名单误拒的问题；粘贴时自动解码并统一转成 PNG，再按现有单图/总量/数量限制保存。
- 为剪贴板原始大小、解码像素数和转换后附件大小设置边界；无数据库变更。
- 版本升至 `0.16.5`。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；灵感内容/附件定向测试 13/13 通过。
- 全量测试 350 项，341 通过、9 失败；9 项仍为已有成本/配额计算与本机 OAuth `HttpListener` 回环环境失败。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.5.exe`，FileVersion `0.16.5.0`，75.8 MiB，SHA-256 `2360DD49EAFE07756DEA51FEC4C9879F34A9D5D87E6D5889A2ECF3EF6782312C`；仅编译，未执行/安装。未进行桌面剪贴板实时验收。

## 0.16.4（灵感图片粘贴与编辑判定修复）

### 变更

- 灵感创建/编辑内容框支持 Ctrl+V 粘贴剪贴板图片作为附件；创建页暂存图片并在保存条目时一并落库，编辑页直接添加。编辑页不再要求点击“添加图片”按钮；普通文本粘贴保持原样。
- 编辑返回的未保存判断改为比较规范化内容和打开时快照，避免 TextBox 换行格式差异造成误报；新增语义等价/变更回归测试。
- 版本升至 `0.16.4`；无数据库变更。

### 验证

- 定向内容/附件回归 13/13 通过；Release 强制全量重编译 0 错误、3 条既有警告。
- 全量测试 350 项，341 通过、9 失败；失败为既有成本/配额计算与沙箱 OAuth `HttpListener` 回环问题。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.4.exe`，FileVersion `0.16.4.0`，75.8 MiB，SHA-256 `7C9CD79855264BB65E3C1184E732DD5140B2C8D5BD36F3185511CE97C23D3B0D`；仅编译，不执行/安装。未进行桌面 UI 截图或真实 OAuth/Graph 验收。

## 0.16.3（OAuth 额度卡片精简）

### 变更

- OAuth 供应商额度卡片移除窗口分钟数与“来源：OpenAI 账号实时额度；不参与调用控制”说明行，仅保留下次重置倒计时；无可显示内容时收起对应行。
- API Key 供应商的限额窗口和校准说明不变；无数据库变更。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告。
- 全量测试 347 项，338 通过、9 失败；失败仍属于既有成本/配额计算和沙箱 `HttpListener` 回环基线，与本次 OAuth 卡片显示逻辑无关。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.3.exe`，FileVersion `0.16.3.0`，75.8 MiB，SHA-256 `67697D9935B5D75B76EB0B592A0698F05E720297BECFA8753C2D711DA9A0E2A5`；仅编译，不执行/安装。未启动桌面 UI 或发送真实 OAuth 账号请求。

## 0.16.2（Codex OAuth Fast tier 兼容修复）

### 变更

- 修复 OAuth 模型启用“1.5x”后上游返回 `Unsupported service_tier: fast` 导致请求失败：Codex OAuth 请求改发兼容别名 `service_tier: priority`。OpenAI 官方 API 文档说明 `fast` 与 `priority` 均可请求 Fast mode；此兼容映射仅用于当前 Codex OAuth 路径。
- API Key 供应商不受影响；未开启模型 Fast 设置时保留原请求体及调用方显式 `service_tier`。
- 版本升至 `0.16.2`；无数据库变更。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；Fast/OAuth 序列化、Chat→Responses 与 OAuth 模型测试定向回归 12/12 通过。
- 全量测试 347 项，338 通过、9 失败；失败类别与既有成本/配额及沙箱 `HttpListener` 回环基线一致。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.2.exe`，FileVersion `0.16.2.0`，75.77 MiB，SHA-256 `23A1E11290400A2D0D12B703BDEC1274CCDC3CF3DD10AE2381A7ACCEB858A8DF`；仅编译，不执行/安装。未发送真实 OAuth 账号请求。

## 0.16.1（灵感编辑与归档体验）

### 变更

- 将 Microsoft To Do Client ID、设备登录、清单选择和登出配置移入主窗口“设置”；灵感窗口仅保留单向导出入口，共用同一账号服务与 DPAPI 保护的刷新令牌。
- 灵感窗口底部固定自动评审、置顶和查看归档三项操作；卡片横向铺满列表可用宽度，优先级颜色为 P1 黄色、P2 蓝色、P3 灰色（P0 保持红色）。
- 点击灵感卡片进入独立编辑页，可编辑内容和图片、保存或重新评审，并展示既有评审建议；归档页独立显示已归档项目，支持复制和恢复。
- 移除灵感列表的 20 秒全量轮询，改为常驻可观察集合并按 ID 增量同步，评审状态更新不再整体替换 ItemsSource，避免滚动卡片周期性跳动。
- 未启用归档条目的自动 7 天删除；当前仅显示归档并支持手动恢复，不自动删除用户数据。
- 版本升至 `0.16.1`；沿用既有数据库结构，无新增 migration。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；灵感内容解析、SQLite、To Do 与相关定向测试 35/35 通过。
- 全量测试 347 项，338 通过、9 失败；失败类别与既有成本/配额及沙箱 `HttpListener` 回环基线一致。
- self-contained 安装器 `artifacts\LLMGateway-Setup-0.16.1.exe`，FileVersion `0.16.1.0`，75.76 MiB，SHA-256 `4C8279BE3A7981D2BA352483E0ACE22E4BC5A26069C0E6DC10E5FBBFC2215683`；仅编译，不执行/安装。
- 未启动 WinUI 应用进行桌面截图验收；未运行真实 Microsoft OAuth/Graph。

## 0.16.0（灵感侧栏分屏与编辑体验）

### 变更

- 灵感窗口保持可调整大小，并为 Windows 分屏设置按 DPI 缩放的最小尺寸；新配置默认不置顶，旧的置顶偏好继续保留。
- 页面顺序调整为：内容输入框、自动评审/保存、灵感列表、自动评审/置顶/归档。两个自动评审开关同步到同一设置；输入第一行作为标题，其余行作为正文，支持 Ctrl+S 保存。
- 点击卡片载入上方编辑框；卡片底部仅保留彩色优先级、复制、在审和归档。复制同时提供纯文本、含全部图片的 HTML 与首张图片格式，并将活动卡片标记为在审；在审卡片蓝色描边，再次点击可还原。
- 评审模型选择迁至主窗口“模型选择器”，复用本机 `/v1/models` 清单并实时同步至已打开的灵感窗口。手动评审、图片管理和 To Do 导出移入卡片右键菜单；To Do 设置保留在标签栏。
- 版本提升到 `0.16.0`；沿用现有灵感 SQLite schema 与 `Inspiration.ReviewModel` 设置键，不增加数据库迁移。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告；灵感内容解析、SQLite、To Do 与相关定向测试 35/35 通过。
- 全量测试 347 项，338 通过、9 失败；9 项与既有 Cost、CompositeModelCost、ProviderQuota、QuotaWindow 及沙箱 `HttpListener` 基线失败一致。
- self-contained payload 与 Inno Setup 版本门禁通过；生成 `artifacts\LLMGateway-Setup-0.16.0.exe`，FileVersion `0.16.0.0`，75.8 MiB，SHA-256 `FA984FABD3B3A34F41222B15284596160DC5C72CADC894CB39F8C7ACEEBD9457`。仅编译安装器，未执行/安装。
- Windows 桌面界面未启动作截图验收；真实 Microsoft OAuth/Graph 未运行。

## 0.15.0（灵感外置侧边栏）

### 变更

- 新增可独立显示、置顶、调整大小并记忆位置的“灵感”窗口；窗口由主导航或系统托盘打开，关闭时隐藏，应用真正退出时随主进程关闭。采用可扩展 TabView，本版仅提供“灵感”页。
- 灵感、独立 AI 评审结果、归档状态和图片元数据使用 EF Core SQLite migration 保存；默认 `local` 工作区、P0–P3 优先级、编辑/复制/归档恢复、剪贴板粘贴图片。正文上限 20,000 字符；每条最多 4 张 PNG/JPEG/WebP/GIF 图片，单张 8 MiB、合计 20 MiB。
- 新增经 Local API Key 鉴权的 MCP `create_inspiration` 工具，仅能新建条目并写入同一 SQLite 灵感库，来源标为 `agent`。
- AI 评审使用用户选定的网关模型与 `/v1/chat/completions`；手工评审会发送当前条目与同库最多 40 条摘要，自动评审默认关闭，只有明确开启后才自动发送。图片不会发送。评审建议单独保存，不覆盖正文或用户优先级；并发上限 2，配置暂不可用时保留队列且避免热循环。
- 可选 Microsoft To Do：用户提供自己的 Entra 公共客户端 Client ID，通过系统浏览器 OAuth 2.0 Authorization Code + PKCE 登录；使用 Microsoft Graph 列清单并单向创建任务，不做双向同步。刷新令牌由当前 Windows 用户 DPAPI 加密；To Do 不可用不影响本地灵感。中国世纪互联云不支持该 Graph 路径。
- 版本提升到 `0.15.0`。本次没有构建/运行安装器或更新管理器，没有安装、启动软件或执行真实 Microsoft/OpenAI 账号登录。

### 验证

- App Release 强制全量重编译：0 错误、3 条既有警告；灵感 SQLite/MCP 与 Microsoft OAuth/Graph 定向测试 30/30 通过。
- 全量测试 342 项，333 通过、9 失败；9 项与此前已记录的成本/配额测试和沙箱 `HttpListener` 回环失败一致。新增灵感、Microsoft OAuth 与 Graph 测试全部通过。
- 未启动 WinUI 应用进行桌面截图验收；未运行真实 OAuth/Graph 登录或远端导出。

## 0.14.0（OAuth 模型 Fast tier 开关）

### 变更

- OAuth 供应商详情页的每个模型卡片底部新增“1.5x”开关，默认关闭并按供应商模型单独保存在 SQLite；仅 OAuth 卡片显示。
- 开启后 Chat Completions→Responses、原生 Responses 和 OAuth 模型测试请求均将 `service_tier` 覆盖为 `fast`；关闭时不改调用方原有显式 tier。API Key 供应商不受影响。
- UI 提示实际速度、可用性和额度倍率由模型及账号决定；“1.5x”是控制项标签，不对每个 GPT-6 模型作速度/计费倍率保证。
- 新增 `provider_models.UseFastMode` EF migration，默认值为 false，现存模型保持原行为。产品版本升至 `0.14.0`。

### 验证

- Release 强制全量重编译：0 错误、3 条既有警告。
- 定向回归 18/18 通过；全量 312 项，303 通过、9 项失败，失败与已记录的配额/成本测试及本机 HttpListener 回环基线一致。
- self-contained 发布通过 XBF/PRI/.NET Runtime 与版本门禁；生成 `artifacts\LLMGateway-Setup-0.14.0.exe`，FileVersion `0.14.0.0`，75.6 MiB，SHA-256 `E5F7BDCF5AFE44092B18362F07674B75049138288BE10E4136B1648ECE380AB7`。使用已还原 win-x64 资产（`-SkipRestore`）。
- 未运行安装器、未安装/启动程序，也未用真实 OAuth 账号验收。桌面盘点发现已有 Gateway 实例运行，因此没有启动开发版进行实时截图验收。

## 0.13.0（GPT-6 OAuth 客户端兼容与版本绑定安装器）

### 变更

- 内置 Codex OAuth 客户端版本/User-Agent 从 `0.153.3` 更新到 `0.156.1`；账号模型目录请求使用匹配版本的 `client_version`、`User-Agent`、`Version`，Responses 请求也发送相同客户端标识。OpenAI 官方 [ChatGPT 与 Codex 更新日志](https://learn.chatgpt.com/docs/changelog) 记载 Codex `0.156.0` 将 GPT-6 Sol/Luna 加入模型目录，`0.156.1` 于 2026-09-23 发布。模型展示仍以账号目录实际返回为准，不硬编码 GPT-6 名称。
- 新增版本绑定的 win-x64 self-contained Inno Setup 安装包：用户手动选择安装位置、按当前用户安装、注册 Windows“已安装的应用”卸载项；未来同 AppId 的新版本可覆盖更新。
- 安装器仅捆绑临时目录的发布产物，不扫描开发目录；构建只输出 `artifacts\LLMGateway-Setup-<version>.exe`，不启动或安装软件。`Publish-App.ps1` 保留为兼容入口并转调安装器构建。
- 发布校验额外验证 .NET self-contained runtime 文件；安装器元数据不再误指向无关的 OpenAI 网站。

### 验证

- Release 全量强制重编译：0 错误、3 条既有警告；OAuth 客户端定向测试 15/15 通过。
- 全量测试：308 项，299 通过、9 失败；失败为已记录的成本/配额测试基线及沙箱 `HttpListener` 回环权限问题，新增 OAuth 测试通过。
- self-contained payload 685 个文件（286.5 MiB），XBF/PRI/.NET runtime 门禁通过；Inno Setup 编译得到 `artifacts\LLMGateway-Setup-0.13.0.exe`，FileVersion `0.13.0.0`、75.5 MiB。构建时系统用户 NuGet 配置不可读，使用已还原的 win-x64 资产（`-SkipRestore`）；SHA-256 `B221449A836009A96B8C53CAEFBB8B646B9ADE2C197DA6F0C1CF352731318F3D`。
- 未执行安装器、未安装/启动程序，也未用真实 OAuth 账号发起请求；GPT-6 目录与真实调用仍待用户手动安装后验收。

## 0.12.10（进一步收窄左侧导航栏）

### 变更

- 左侧 NavigationView 展开宽度从 190 DIU 进一步调整为 170 DIU，减少索引栏占用空间。

### 验证

- 版本门禁通过；Release 强制重编译 0 个错误、3 个既有警告；完整测试 **307 项，298 通过、9 项既有基线/本机环境失败**（与上一版本相同）。
- 自包含发布包门禁结果以本轮发布输出为准。
- 修改内容已同步交接文档和设计指标，并提交 Git。

## 0.12.9（倒计时精度与导航栏布局）

### 变更

- OAuth 额度倒计时改为向下适配到分钟：有天时显示“天+小时+分钟”，有小时时显示“小时+分钟”，只有分钟时显示“分钟”，例如 `下次重置:2小时30分`。
- 左侧 NavigationView 展开宽度从 220 DIU 调整为 190 DIU，减少索引栏占用空间，保留菜单文字和紧凑模式。

### 验证

- Release 强制重编译 0 个错误、3 个既有警告；版本门禁通过；完整测试 **307 项，298 通过、9 项既有基线/本机环境失败**（成本/配额基线 8 项、OAuth `HttpListener` 回环监听 1 项）。
- 自包含发布包门禁通过，包含 3 个 XBF、5 个 PRI 和 .NET 运行时文件，文件版本为 `0.12.9.0`。
- 本次修改内容同步写入 `CHANGELOG.md`、`HANDOFF.md`、`AGENTS.md` 和 `设计指标.md`，并提交 Git。

## 0.12.8（OAuth 额度刷新触发与重置倒计时）

### 修复

- 从其他页面返回供应商详情、托盘隐藏窗口重新显示、以及从供应商列表打开详情时，都会重新发起额度获取；离开详情页时停止额度刷新定时器。
- OAuth 详情仍先显示最近一次成功保存的额度快照，再执行实时刷新，避免恢复窗口时指示环空白。
- OAuth 窗口的重置时间改为自适应倒计时，例如 `下次重置:1天2小时3分`、`下次重置:2小时` 或 `下次重置:8分`，不再显示固定日期时间。

### 验证

- Release 强制重编译 0 个错误、版本门禁通过；完整测试 **307 项，298 通过、9 项既有基线/本机环境失败**（成本/配额基线 8 项、OAuth `HttpListener` 回环监听 1 项）。
- OAuth 额度端点、套餐推算和历史快照定向测试 **18/18 通过**；自包含发布包门禁结果以本轮发布输出为准。

## 0.12.7（OAuth 额度缓存优先显示）

### 修复

- 打开 OAuth 供应商详情页时，先读取并显示最近一次成功刷新保存的账号额度快照，再发起实时刷新，不再让 5 小时/周指示环短暂空白。
- 实时刷新失败时保留已显示的最近额度，并在更新时间区域提示刷新失败；实时刷新成功后照常替换为最新数据。
- API Key 供应商仍使用原有的限额参考读取流程；额度历史只保存非敏感窗口数据，不保存 OAuth 凭据。

### 验证

- `SqliteCodexOAuthQuotaHistoryStore` 最近快照测试通过；OAuth 额度端点、套餐推算和快照相关定向测试 **18/18 通过**。
- Release 强制重编译 0 个错误；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**（配额/成本基线 8 项、OAuth `HttpListener` 回环监听 1 项）。

## 0.12.6（OAuth 账号额度套餐周期推算）

### 新增

- 成功刷新 OpenAI OAuth 账号额度时保存不含凭据的额度快照，保留 90 天，用于观察同一 5 小时/周窗口的百分比变化。
- 新增 `GET /admin/oauth/codex/quota-estimate`：使用当前 OAuth 模型价格重新计算时间段内的网关计费，再按“计费金额 ÷ 账号已用百分比增量”推算周期额度。
- OAuth 供应商详情页“限额参考”新增“推算套餐额度”，展示 5 小时/周估算金额、观测区间、网关计费、置信度及部分计费时的下界提示。

### 边界

- 推算结果仅用于展示，不会自动修改限额配置，不参与路由、鉴权、启停或请求拦截。
- 至少需要已配置可换算为 CNY 的模型价格、同一账号同一重置周期内至少 0.5 个百分点的额度变化，以及对应时间段的 Token 计费数据；跨重置周期或数据不足时不输出伪造额度。

### 验证

- 新增额度推算、快照存储、当前价格重算和管理端点测试；定向测试 24/24 通过。
- 全量测试 307 项，299 通过、8 项既有基线失败。

## 0.12.5（OAuth 额度接入既有限额参考控件）

### 变更

- OAuth 账号实时额度改为直接复用供应商详情页既有“限额参考”控件：5 小时/周窗口使用原有 `QuotaRing`、颜色状态、已用/剩余百分比和重置时间布局。
- OAuth 详情页隐藏不适用的 CNY 额度、调用启动、校准和月度配置；API Key 供应商的限额配置与估算逻辑保持不变。
- 刷新按钮与详情页定时刷新统一切换为 OAuth 账号额度刷新，额度仍只用于展示，不参与路由或调用拦截。

### 验证

- 全量 Release 编译 0 错误；完整测试 300 项，292 通过、8 项既有基线失败，未新增 OAuth 或限额参考相关失败。

## 0.12.4（OpenAI OAuth 账号额度读取）

### 新增

- 新增 OpenAI OAuth 账号额度读取：使用 OAuth Access Token 与 `ChatGPT-Account-Id` 获取 5 小时/周窗口、已用/剩余百分比、重置时间、Credits、计划类型和额度桶。
- 新增受 Local API Key 保护的管理端点 `GET /admin/oauth/codex/usage`，并支持失效 Access Token 的一次受控刷新重试。
- 供应商详情页“限额参考”新增 OpenAI 账号实时额度区块，与网关根据请求账本估算的 CNY 限额分开显示；额度查询失败不影响正常调用。

### 验证

- 额度客户端与 OAuth 管理端点定向测试 26/26 通过。
- 全量测试 300 项，291 通过、9 项既有基线/环境失败。

## 0.12.3（OAuth 工具调用协议转换修复）

### 修复

- 修复 Responses→Chat 非流式函数调用转换生成空工具名或空 ID 的问题。
- 修复 Responses SSE 工具调用元数据晚到时提前输出非法 Chat `tool_calls` 的问题。
- 支持 `response.function_call_arguments.done` 与 `response.output_item.done` 的参数/元数据合并；缺少必要字段时返回可诊断失败，不生成非法工具调用。
- 新增多工具调用字段和流式元数据时序回归测试。

## 0.12.2（OAuth 多轮对话协议适配修复）

### 修复

- 修复 Chat→Responses 适配器在第二轮及后续请求中将历史 `assistant` 内容错误编码为 `input_text`，导致上游返回 `input[...].content[0]` 400。
- 历史助手文本现在转换为 `output_text`，助手拒答转换为 `refusal`；用户/系统输入仍使用 `input_text`。
- 新增多轮助手历史与拒答内容回归测试。

## 0.12.1（Chat→Responses store 参数兼容修复）

### 修复

- 修复下游 Chat Completions 请求携带合法 `store` 参数时被适配器误判为不支持并返回 422。
- 显式 `store=true/false` 现在会透传到 Responses；未提供时继续使用网关的无状态默认 `store=false`。
- 新增显式值与默认值回归测试。

## 0.12.0（双向 Chat Completions / Responses 协议适配）

### 变更

- 新增供应商上游协议配置：普通 API Key 默认 Chat Completions，Codex OAuth 默认 Responses；旧数据库通过可空迁移列兼容。
- 新增 Responses → Chat Completions 请求转换，以及 Chat Completions JSON/SSE → Responses 转换。
- `/v1/chat/completions` 与 `/v1/responses` 均可根据供应商/模型协议自动选择直连或适配器路径；模型测试中心同步遵循协议配置。
- 新增协议配置、请求/响应、双向 SSE 和 API Key 适配器测试。

## 0.11.0（Chat Completions → GPT OAuth Responses 适配器）

### 变更

- 新增 Chat Completions → Codex Responses 请求适配器，支持文本、图片、函数工具、工具结果、结构化输出子集和常用生成参数。
- 新增 Responses JSON → Chat Completions JSON 响应适配器，转换文本、函数调用、完成原因和用量字段。
- 新增 Responses SSE → Chat Completions SSE 状态机，支持文本增量、函数调用参数增量、中文分块、结束事件和上游错误事件。
- GPT OAuth 模型现在可以直接接受普通 OpenAI-compatible `/v1/chat/completions` 客户端请求；同协议 API Key 与 `/v1/responses` 直通路径保持不变。
- 不可安全映射的 Chat 参数返回稳定的 `unsupported_protocol_parameter` 错误，不静默丢弃语义。
- 新增协议转换、SSE 状态机和 OAuth Chat 适配器测试。
- 版本按重大协议功能规则从 `0.10.10` 提升为 `0.11.0`。

## 0.10.10（Responses 端点跟随网关生命周期）

### 变更

- 删除首页「OpenAI Responses 协议」独立开关。
- `/v1/responses` 不再读取或受 `app_settings.ResponsesProtocol` 控制；网关进程运行时端点可用，网关停止时随服务整体不可用。旧设置值保留但忽略，避免破坏性迁移。
- 新增回归测试，确认旧设置为 `false` 时 `/v1/responses` 仍能进入正常请求校验，而不是返回 `responses_disabled`。
- 明确当前协议能力：Compatible 与 Responses 分别直通对应上游协议，尚未实现两者互相转换。
- 版本按小修改规则从 `0.10.9` 提升为 `0.10.10`。

## 0.10.9（修复 OAuth 下游 Responses 参数兼容）

### 修复

- 修复下游调用 `/v1/responses` 时，OAuth 请求将 `max_output_tokens` 原样转发到 Codex 上游并返回 `Unsupported parameter: max_output_tokens`。
- 在 OAuth Responses 执行器边界统一移除 Codex 不接受的根级 `max_output_tokens`，首次请求和 401 重试使用同一归一化请求体；API Key 供应商不受影响。
- 新增真实 HTTP 请求捕获测试，确认发送给 OAuth 上游的 JSON 不包含该参数。
- 版本按小修改规则从 `0.10.8` 提升为 `0.10.9`。

## 0.10.8（修复 OAuth Responses 探针请求形状）

### 修复

- 修复 OAuth 模型测试文本、Reasoning 和 Tool Calling 探针仍发送 `stream:false`，导致 Codex Responses 返回 `Stream must be set to true`。
- OAuth 基础测试统一按 Codex Responses 流式协议发送请求，并让执行器使用流式响应头读取 SSE 内容。
- 移除 Codex Responses 当前不接受的 `max_output_tokens` 探针参数，避免流式测试返回 `Unsupported parameter: max_output_tokens`。
- 新增请求形状回归断言，确保基础探针始终带 `stream:true` 且不携带 `max_output_tokens`。
- 验证：`CodexOAuth*` 定向测试 **37/37 通过**；完整测试 **267 项，258 通过、9 项既有基线/环境失败**。
- 版本按小修改规则从 `0.10.7` 提升为 `0.10.8`。

## 0.10.7（修复 OAuth Responses 模型测试）

### 修复

- 修复 OAuth 模型测试向 Codex Responses 发送纯字符串 `input` 导致所有基础测试 HTTP 400 的问题。
- 测试请求改为 Responses/Codex 要求的结构化消息：`input[]`、`content[]`、`type=input_text`，并显式设置 `store:false`。
- 测试失败结果增加脱敏的上游错误码/消息摘要，便于区分请求格式、账号鉴权和额度问题。
- OAuth 定向测试提升至 28/28 通过；完整测试 267 项中 258 通过、9 项既有基线/环境失败；v0.10.7 自包含包通过 685 文件、3 XBF、5 PRI 和运行时文件门禁；版本按小修改规则从 `0.10.6` 提升为 `0.10.7`。

## 0.10.6（OAuth 模型测试）

### 新增

- OAuth 供应商详情页的单模型“测试”和“测试所有模型”改为通过网关后台安全调用 Codex Responses，不再弹出“OAuth 供应商暂不支持本地模型测试”。
- 基础测试支持文本、流式、Reasoning 和 Tool Calling；高级测试项没有 Responses 等价探针时标记为“未判定”，不会伪造能力结论。
- 新增 loopback + Local API Key 保护的 `POST /admin/oauth/codex/test`，OAuth access token 始终留在 Server，UI 只传模型标识和测试项并接收脱敏结果。
- 新增 OAuth Responses 测试服务与 3 项服务测试，覆盖基础探针、SSE 结果、未判定高级项目和参数校验。
- 验证：OAuth 定向测试 26/26 通过；完整测试 267 项，258 通过、9 个既有基线/环境失败；自包含发布包 `artifacts/LLMGateway-App-0.10.6` 通过 685 文件、3 XBF、5 PRI 与 .NET runtime 文件门禁。
- 版本按小修改规则从 `0.10.5` 提升为 `0.10.6`。

## 0.10.5（OAuth 供应商详情页模型管理）

### 修复

- OAuth 供应商列表卡片恢复点击进入供应商详情页的行为。
- OAuth 模型获取、手动添加、启用/停用、编辑和删除统一在供应商详情页的模型区域完成；列表卡片只保留账号状态、登录、账号管理和移除入口。
- 版本按小修改规则从 `0.10.4` 提升为 `0.10.5`。

## 0.10.4（OAuth 模型目录兼容性修复）

### 修复

- 修复 OAuth 模型同步仍显示旧版“手动填写 Responses 模型 ID”逻辑的问题；新版本从本机网关管理端点获取 Codex 模型目录。
- Codex OAuth/Responses 上游请求遵循系统默认代理，补齐 Codex/CPA 兼容请求头、账号 ID 回退和模型目录字段解析。
- 版本按小修改规则从 `0.10.3` 提升为 `0.10.4`。

## 0.10.3（搜索配额、隐私边界与可复现交付整理）

### 修复

- 修复一键 OpenAI 登录创建 OAuth 供应商时误调用空 API Key 加密器导致 `A provider API key cannot be empty`；OAuth 供应商现在真正不保存 API Key，普通 API Key 供应商仍强制使用 DPAPI 密文。
- 修复浏览器 OAuth 使用随机 `127.0.0.1/.../oauth/callback/` 导致 OpenAI 返回 `invalid_authorize_request`；回调改为 Codex 注册的 `localhost:1455/auth/callback`，端口占用时回退 `1457`，授权和 token exchange 复用同一 URI。
- OAuth/Codex 登录改为真正的一键浏览器流程：内置 OpenAI 官方授权地址、Codex client_id、scope 与 PKCE 附加参数；登录回调后从 ID token 解析账号身份并将 ChatGPT 账号 ID带入 Responses 请求，不再要求用户填写 OAuth 端点、client_id 或 User-info 端点。
- 供应商页新增「GPT OAuth」入口；OAuth 供应商改为专用本机账号卡片，只展示账号/授权状态并提供登录、重新登录、启用/停用和移除，不再套用 API Key 供应商的 Base URL、API Key 和连接测试表单。原 OAuth 参数编辑器降为「高级 OAuth 覆盖（可选）」，仍支持开发/协议迁移场景。
- GPT OAuth 卡片新增「获取模型」：网关通过已登录 OAuth 凭据访问 Codex 模型目录，UI 复用现有模型导入与去重流程，不让桌面端接触 access token。
- 修复 OAuth 模型目录在需要代理的网络环境下无法连接的问题；请求遵循系统默认代理，补齐 Codex/CPA 兼容请求头，并兼容账号 ID 回退与更多模型目录字段。
- 搜索 Provider 的 `RequestsPerMinute` 从仅存配置改为线程安全的一分钟滑动窗口预占；请求成功、失败和熔断状态通过现有配置仓储旁路持久化，重启后不再回退到旧额度。
- Search Race 只有拿到非空有效结果才获胜；快速空结果会继续等待其他候选，全部为空时才返回空响应。
- DSH `/v1/search/messages` 的 `max_uses` 改为 Provider 尝试数提示，不再错误地覆盖 `SearchQuery.MaxResults`。
- 搜索 HTTP/MCP 错误响应和各搜索适配器不再回传上游完整正文、URL 或内部异常消息。
- Race 路径补齐 DeepSeek reasoning 读取与缓存；流式赢家完成转发后才写入缓存，避免输家污染；缓存 key 消除分隔符碰撞，普通 assistant 的空 `reasoning_details` 保持原形状。
- 流式 Race 赢家在发布给等待方前完成 reasoning 状态初始化，消除偶发漏采集/漏缓存；搜索配额快照改为原子刷新，不再覆盖并发成功/失败计数。
- MCP `describe_image` 诊断日志不再落盘 data URL/base64、prompt、本地绝对路径、远程主机或模型输出片段；媒体输入改为解码前长度检查和有界流式读取；Responses usage 落账失败改为可观测 warning，但不影响 API 响应。

### 工程整理

- 产品版本集中到 `Directory.Build.props`，当前为 `0.10.3`；同步 App/Server、app.manifest、Package.appxmanifest 和 API 元数据。
- 新增 `global.json`、`eng/Publish-App.ps1`、`eng/Validate-Project.ps1`，固定 SDK、win-x64 self-contained 发布参数和 XBF/PRI/旧入口/嵌套产物门禁；发布脚本只允许清理 `artifacts` 的子目录。
- EF Core SQLite 升级到 10.0.12，实际解析 SQLitePCLRaw 2.1.12，移除 2.1.11 的 `NU1903` 高危依赖警告。
- README、AGENTS、HANDOFF 和 P0 统计文档已区分当前状态与历史记录。
- OAuth Provider 第二阶段：新增 Codex Device Code 登录管理端点（Local API Key、loopback 限制、状态查询、取消和事务 TTL 清理）；WinUI 添加「OpenAI 账号（Codex OAuth）」供应商类型、设备码登录对话框和轮询反馈。OAuth 供应商不再要求伪造 API Key 或 Base URL。
- OAuth Provider 第三阶段：新增 `CodexOAuthRuntimeConfiguration`，让 `app_settings` 覆盖启动配置并在既有 reload 信号下热更新 OAuth/Responses 客户端；WinUI 设置页保留高级 HTTPS 端点、client_id、协议参数校验与 DPAPI client_secret 保存/清除流程。
- OAuth 管理边界补强：新增 loopback + Local API Key 保护的脱敏配置状态接口；设备码启动将未配置、上游不可达等可预期故障映射为稳定 OAuth 错误码，避免 UI 只能看到未分类 500。
- OAuth 浏览器登录主路径：新增浏览器授权码 + PKCE 登录会话及 `/admin/oauth/codex/browser/start`、状态查询、取消接口；WinUI 登录按钮默认跳转系统浏览器到授权页，回调完成后自动轮询并加密保存账号，设备码保留为对话框内的备用入口。未读取浏览器 Cookie 或 Codex 凭据文件。

### 验证

- 审查修复定向回归：50/50 通过。
- 完整测试：234 项中 220 通过、14 项既有基线失败；失败集中在 Cost/ProviderQuota/Codex/OAuth，清单与本轮修复前一致，未出现本轮搜索、DeepSeek、MCP 识图或发布安全回归。
- Release 非增量 build：0 错误；`NU1903` 已消失，仍有既有 WinUI `CS9113`/`WMC1506` 警告。
- 本轮回归：OAuth 相关定向测试 **30/30 通过**；完整测试 **246 项，237 通过、9 项基线/环境失败**，未进行真实厂商登录或生产额度验收。
- 增量验证：OAuth 配置热重载、脱敏状态和错误边界新增 2 项定向测试，OAuth 相关定向组 **35/35 通过**；完整测试 **251 项，242 通过、9 项既有基线/环境失败**，失败清单与此前基线一致。WinUI 隔离编译 0 错误、3 个既有警告；未进行真实厂商登录或生产额度验收。
- 本轮浏览器 OAuth 变更：OAuth 登录服务/管理端点定向测试 **10/10 通过**；完整测试 **254 项，245 通过、9 项既有基线/环境失败**，未新增失败；WinUI 隔离编译 0 错误、3 个既有警告。当前未进行真实浏览器回调、生产账号登录或额度验收。
- 本轮一键 OpenAI/Codex OAuth 变更：OAuth/Responses/TokenCoordinator 定向测试 **35/35 通过**；完整测试 **256 项，247 通过、9 项既有基线/环境失败**，失败清单与此前基线一致；自包含发布包 `artifacts/LLMGateway-App-0.10.3-oauth` 通过 685 文件、3 XBF、5 PRI 和运行时文件门禁。当前未进行真实浏览器回调、生产账号登录或额度验收。
- 本轮 OAuth 回调兼容修复：授权 URL/回调监听/测试已对齐 Codex 注册 URI；完整测试 **257 项，248 通过、9 项既有基线/环境失败**，新增协议测试通过，唯一 OAuth 失败仍是当前环境的 HttpListener 句柄限制；尚未进行真实浏览器回调、生产账号登录或额度验收。


## 0.10.2（DeepSeek 思考模式 reasoning_content 回传兼容）

### 修复

- **根因**：DeepSeek 官方规则（`api-docs.deepseek.com/guides/thinking_mode`）——请求带 `tools` 时，工具循环里的每条 `assistant`（含 `tool_calls`）消息**必须把上一轮的 `reasoning_content` 原样回传**，否则上游直接返回
  `400 The reasoning_content in the thinking mode must be passed back to the API.`，多轮工具调用整条链路不可用。客户端（DSH 的 pi-ai 适配器、Cursor、JetBrains 等）在序列化历史时普遍丢弃该字段。
- **实测触发条件（逐条二分验证）**：请求末尾是 `tool` 消息（工具循环中段）且存在「带 `tool_calls` 但 `reasoning_content` 缺失 / 为 null / 非字符串」的 assistant 消息 → 400；补 `reasoning_content: ""` 或原样回传 → 200；请求末尾是 `user` 消息时不强制。特别注意：**历史里混入其它厂商签发的 tool_call id（切换模型后残留的工具调用）时上游不会用服务端缓存兜底，必然 400**——这正是 DSH 会话「切模型后继续对话」踩到的场景。
- **网关侧修复**：新增 `DeepSeekThinkingReplay` / `DeepSeekReasoningCache`——直连与竞投路径在转发前判断目标上游是否为 DeepSeek 官方（`api.deepseek.com` 及其子域，可用 `app_settings: Upstream.ThinkingReplayHosts` 追加自建/镜像主机），是则把「带 `tool_calls` 缺 `reasoning_content`」的 assistant 消息补齐：上游刚返回的推理文本按 `tool_call id` 记在内存（2 小时 TTL、4096 条上限、按供应商隔离），命中就用**真实推理**，否则补空串；同时清掉同样会被拒绝的空 `reasoning_details`。
- 直连 DSH 内置 `deepseek-official`（不经网关）不在网关能力范围内，DSH 侧改法见 `HANDOFF.md` 的 v0.10.2 段落。

### 验证

- 新增 `tests/LLMGateway.Tests/DeepSeekThinkingReplayTests.cs`（14 项）：JSON 改写（补缓存推理 / 补空串 / null 归一 / 丢弃空 `reasoning_details` / 无工具调用时零改写）、主机判定、缓存按供应商隔离、流式与非流式读取器，以及真 Kestrel 端到端用例（网关记住第 1 轮推理 → 第 2 轮客户端丢字段 → 转发体里被补成真实推理）。
- 全套 226 项：213 通过 / 13 失败；13 项与 `HEAD` 基线（208 项 / 13 失败）逐条一致，为环境相关旧失败。
- 隔离实例（独立端口 8399 + 独立数据目录 + DB 快照，未触碰运行中的 8317）打真实 DeepSeek 上游 A/B：旧构建 `R3 外来 tool_call id + 丢 reasoning_content`、`R4 reasoning_content=null` 均 **400**（复现用户报错），新构建同样请求 **200**。

## 0.10.1（能力未知不再误拒请求）

### 修复

- **根因**：`/v1/chat/completions` 直连路径的能力门把 `Unknown`（没测过/没配）与 `Unsupported` 一起拒绝。只要请求里出现图片（用户粘贴的截图，或 tool 结果里的截图）而模型的 `Vision` 是 `Unknown`，网关就**在到达上游之前**直接返回 `422 provider_model_capability_mismatch`。实测 DeepSeek 官方源 `deepseek-flash` 本身支持图片输入（直连上游 HTTP 200 并正确描述图像），因此「通过网关使用 DeepSeek 官方源」的成功率被网关自己打成 0，客户端的重试把一次失败放大成 5~8 次失败。
- **修复**：`ChatCompletionProxy` 直连路径改用 `allowUnknownCapabilities: true` —— 只有**显式 `Unsupported`** 才在网关侧拒绝，`Unknown` 放行交给上游裁决（与竞投池的 `AllowUnknownCapabilities` 语义、以及「未知不伪造」的项目原则一致）。
- **错误信息**：能力不匹配时点名具体能力（`... required capabilities: Vision.`），不再是一句无法自查的笼统提示。
- **同类修复**：MCP `describe_image` 的 Vision 门同样改为只拒绝显式 `Unsupported`（配置的识图模型 Vision 为 `Unknown` 时不再直接失败）。

### 验证

- 新增 `ChatCompletionCapabilityGateTests`（临时数据目录 + 本地假上游 + 真 Kestrel，端到端打 `/v1/chat/completions`）：`Unknown` + 图片 → 200 且上游收到 `image_url`；显式 `Unsupported` + 图片 → 422 且错误信息含 `Vision`；显式 `Unsupported` + 纯文本 → 200。
- `ImageRecognitionToolsTests`：新增「配置模型 Vision=Unknown → 转发上游」，原「非视觉模型 → 能力不匹配」用例改为使用显式 `Unsupported` 模型。
- 全套测试 212 项：199 通过、13 失败；13 个失败与 `HEAD` 基线**完全一致**（Codex/Cost/Quota/OAuth 等环境相关用例），本次改动新增的 4 项全部通过。
- 隔离实例（独立端口 8399 + 独立数据目录，未触碰运行中的 8317）打真实 DeepSeek 上游：修复前 `image content` → 422，修复后 → 200；`response_format json_schema` → 由网关 422 变为上游真实 400 `This response_format type is unavailable now`。
- 自包含发布门禁：685 文件、3 xbf、5 pri、无 `LLMGateway.Server.exe`、`FileVersion 0.10.1.0`。

## 0.10.0（搜索请求统计）

### 新增

- 使用统计页新增独立「搜索请求」区块：请求数、成功率、平均耗时、结果数。
- 支持按日期/按搜索供应商分组；搜索失败和空结果请求也纳入统计。
- `/v1/search`、`/v1/search/messages`、MCP `web_search` 统一记账。
- 新增 `search_requests` 表（迁移 `202609080013`），只保存入口、供应商、状态、耗时、结果数，**不保存搜索关键词**。

### 验证

- SearchUsage 聚合/SQLite 存储/服务记账测试已加入；隔离 Tests/App 编译 0 错误。
- 搜索统计账本故障为旁路故障，不影响搜索请求返回。

## 0.9.20（计费缓存 Token 重复计算修复）

### 修复

- 修正 OpenAI 风格 `prompt_tokens` 与 `cached_tokens` 的计费关系：普通输入价格只应用于扣除缓存读/写 Token 后的非缓存输入，缓存读/写分别按各自标价计费。
- 新增迁移 `202609080012_FixCachedInputCost`，利用历史账本中保存的 Token 与价格快照重算已有 `CalculatedCost`；不重新调用供应商。
- 新增回归断言覆盖缓存 Token 不得按普通输入价格重复计费，并验证历史重算公式。

### 验证

- 隔离控制台 47/47 通过；Tests/App 全量编译 0 错误。
- 发布包保留自包含、3 个 xbf、5 个 pri、无 `LLMGateway.Server.exe` 门禁。

## 0.9.2（使用统计/请求日志性能优化）

### 优化

- **首页/使用统计/请求日志加载提速**（长时间使用后表增长导致明显卡顿）：
  - 汇总与分组合并为**单次数据库读取**（`SqliteUsageLedger.GetUsageSnapshotAsync`）：旧实现 `GetSummaryAsync` 与 `GetGroupsAsync` 各自全量扫描同一窗口两遍。
  - **竞争统计按当前统计窗口过滤后再取上限**：旧实现每次进使用统计页都 `GetRecentAsync(10_000)` 拉全部历史再在内存过滤；现改为 SQL 内 `StartedAtUtc >= from` 过滤（`GetRecentAsync(maximum, from)` 重载）。
  - **无竞争池时直接跳过竞争统计读取**：旧实现即使没有竞争池也会全量拉取 10_000 条。
  - **页面加载版本号守卫**：快速切页/组合框切换/状态变化触发的过期加载直接丢弃，不再叠加多次全量读取与 UI 重建。
  - **IN 子句分批**：请求量增长后单个 `requestIds.Contains(...)` 可能撞 SQLite 变量数上限，改为 `Chunk(900)` 分批取回，语义不变。
  - **新迁移 `20260831_008_UsageLedgerPerformance`**：`logical_requests` 增加 `(StartedAtUtc, PublicModelId)` 复合索引，加速窗口 + 竞争池过滤查询；启动时自动应用。
- 聚合语义（`SumOrUnknown`、CNY 折算、缓存节省）保持原实现不变。

### 验证

- 隔离副本全量编译 0 错误（未覆盖运行中进程锁定的默认输出）；测试程序集编译通过，但当前沙箱禁止 testhost 调用 `OpenProcess`（Win32Exception 5），无法在本环境复跑 108 个测试。
- 运行中的网关进程未终止，`GET http://127.0.0.1:8317/` 保持在线；新构建需下次重启部署后生效。

## 0.8.22（托盘单击兼容性修复）

### 修复

- **托盘单击无响应**：修正 `NOTIFYICONDATAW` 原生结构体布局（`szInfoTitle` 为 64 字符），注册托盘后显式设置 `NOTIFYICON_VERSION_4`（失败回退 v3），兼容新版 `NIN_SELECT`/传统鼠标通知及 v4 的 `LOWORD(lParam)` 通知码编码，并对一次点击的多重通知去重。
- **窗口唤起可靠性**：托盘回调通过 WinUI `DispatcherQueue` 回到 UI 线程，使用 `SW_SHOW`、`SW_RESTORE`、`BringWindowToTop`、`SetForegroundWindow` 和二次 `Activate` 恢复隐藏窗口；不触碰内嵌网关生命周期。

### 约束

- 本轮开发、诊断和编译过程中未终止网关进程；现有运行中的服务保持在线。由于运行中的默认 App 输出被锁定，源码尚未部署到当前进程；重新发布后才可进行实际托盘点击验收。

### 验证

- Core、Infrastructure、Providers 使用已有还原资产编译成功。
- 在 `.isolated-tray-build` 隔离副本中使用本地 NuGet 缓存、单节点 `-m:1`、`-r win-x64` 编译 App 成功（0 错误，保留 2 个既有警告：`CS9113`、`WMC1506`）；未覆盖默认输出。
- 依据 Microsoft `NOTIFYICONDATA` 文档校正 v4 回调解析：`LOWORD(lParam)` 为通知码、`HIWORD(lParam)` 为图标 ID；仍保留旧版本直接消息值兼容。
- 测试程序集编译成功；`dotnet vstest` 被当前沙箱禁止测试宿主调用 `OpenProcess`（Win32Exception 5）中止，因此本轮未复跑 98 个测试。
- 网关进程 PID 15700 持续在线，`GET http://127.0.0.1:8317/` 返回 `0.8.20`。

## 0.8.21（点击托盘图标打开窗口）

### 改进

- **点击托盘图标打开窗口**：托盘消息循环新增响应 `WM_LBUTTONUP`（左键单击），与既有的双击保持一致直接恢复/激活主窗口；`ShowMainWindow` 升级为 `SW_RESTORE` + `SetForegroundWindow`，确保从最小化或后台失焦状态点击托盘图标时可靠置顶激活。

### 验证

- 全量单元测试 98/98 全部通过。
- 独立输出隔离验证 App / Server 编译 0 错误，不干扰正在运行的网关服务。

## 0.8.20（竞争模型公开 ID 修复）

### 修复

- **竞争模型无法添加**：已有 `auto-fast-model` 时，新增窗口不再重复提交同一公开模型 ID。新增时自动建议 `auto-fast-model-2`、`auto-fast-model-3` 等未占用 ID；保存前增加大小写不敏感的重复校验，并显示明确提示，避免落到 EF Core 的通用保存异常。

### 验证

- 新增公开 ID 建议与重复校验回归测试。
- Release 全量构建与测试结果以本轮实际验证为准。

## 0.8.19（2026-08-28）

### 修复

- **使用统计分组列表列间距均匀化 + 竞争统计卡片高度异常**：分组行与竞争统计行由 `ListView`（`*,*,*,Auto` 列 + 内部虚拟化容器高度拉伸）改为 `ItemsControl` + 四列全 `*` 等宽（间距 8px），列边界跨行一致、随窗口同步缩放；半屏窄窗口下卡片不再异常变高（根因：嵌套在外层 ScrollViewer 中的 ListView 测量行为 + `Auto` 列随内容变化导致行高不稳定）。成本列右对齐，模型名列超宽省略号截断。
- **首次启动首页空白修复**：根因链 = `RestoreNavOrderAsync` 菜单重排时 `items.Clear()` 触发 SelectionChanged（SelectedItem=null → 全部区块 Collapsed）；若恢复选中项失败首页保持空白。修复：① `ApplySectionVisibility` 抽取为独立方法，`SelectedItem=null` 时兜底显示首页；② 构造函数显式调用 `ApplySectionVisibility("home")`；③ `Page_Loaded` 网关启动后再次按当前选中项刷新可见性。
- **分组行间距重复 bug**：`LoadUsageAsync` 中遗留的重复嵌套 `foreach (var group in orderedGroups)` 导致每个分组行被重复添加 N 次（上次修复残留），已删除。

### 改进

- 竞争统计行成本改 1 位小数（`FormatCost(cost, 1)`），与分组行一致。
- 「关于」页版本回退文案 v0.8.17 → v0.8.19。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过；发布并冒烟：`GET /` 返回 0.8.19、`/mcp` 与 `/v1/models` 无 Key 均 401。
## 0.8.18（2026-08-27）

### 改进

- **使用统计分组列表精度 1 位小数**：按日期/供应商/模型聚合行的「输入/输出」Token 与「成本」改为 1 位小数（如 `输入 1.2M · 输出 13.5K`、`¥4.2`）。
- **分组行布局收紧 + 窗口自适应**：四列间距 12 → 8；日期/键列 140 → 120；请求与成功、输入输出、成本列按 `*` 星号自适应窗口宽度。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过；发布并冒烟：`GET /` 返回 0.8.18、`/mcp` 无 Key 401。
## 0.8.17（2026-08-27）

### 改进

- **请求日志失败卡片变红**：日志页卡片背景改为绑定 `RequestLogEntry.CardBackground`（失败/4xx/5xx 整卡叠加 15% 语义红底，与首页「最近请求」一致；成功仍为默认卡片背景）。
- **新增「关于」页面**：侧边导航新增「关于」项（位于设置之后，可拖拽排序、顺序持久化）；页面包含软件名称、版本号（动态读取程序集 InformationalVersion）、定位说明、功能概览（供应商/模型管理、OpenAI Compatible、MCP 识图、统计）、信息（本地 API 端点动态显示、数据目录、固定汇率 1 USD = 6.8 CNY）。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过；发布并冒烟：`GET /` 返回 0.8.17、`/mcp` 无 Key 401。

### 排障

- `Icon="Info"` 不在 Symbol 枚举 → 启动即崩 `XamlParseException`（AGENTS.md 陷阱 4 变体），改为 `Icon="Help"`。
- 版本读取改用 `Assembly.GetCustomAttributes(...)` 实例方法（缺 `using System.Reflection` 时扩展方法不可见 → CS1061 → XAML Pass2 连锁 WMC0909）。
## 0.8.16（2026-08-27）

### 改进

- **请求日志卡片布局对齐首页**：调用结果（成本 / 失败 / 成本未知）移到卡片右侧，与首页「最近请求」一致——第一排 = 时间 · 模型名（加粗）+ 状态码 · 成本（右侧，Subtitle 大字）；第二排 = 用量明细。
- **删除副标题中的模型名称**：日志卡片第二行（`UsageText`）改为从缓存开始的用量明细，不再重复显示「供应商/模型」前缀（模型名已在第一排）；相应删除 `RequestLogEntry.DetailText`/`DetailPrefix` 死代码。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过。
## 0.8.15（2026-08-27）

### 改进

- **首页「最近请求」卡片右侧成本/结果文字放大**：`CostText` 由 Caption（12px）改 `SubtitleTextBlockStyle`（20px），失败/成本未知等结果文字与卡片高度相称、更醒目。
- 顺带修正 v0.8.14 遗留的 XAML 模板缩进。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过。
## 0.8.14（2026-08-27）

### 改进

- **首页「最近请求」卡片两行布局**：第一排 = 时间 · 模型名称 + 请求结果（`✓200`，紧跟模型名后）· 成本（右侧）；第二排 = 从缓存开始的用量明细（缓存 · 输入 · 输出 · TTFT · 耗时 · 流式），不再与模型名挤在同一行。
- **「输入」只显示非缓存命中部分**：OpenAI 风格 `prompt_tokens` 包含 `cached_tokens`，此前「输入」显示的是含缓存的总量；现在显示 `输入 = prompt_tokens - cached_tokens`（请求日志页与首页一致）。
- **状态码格式去空格**：`✓ 200` → `✓200`；失败请求改为 `✗502` 形式（与成功勾号区分）。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过。
## 0.8.13（2026-08-27）

### 新增

- **首页一键复制 API Base URL**：「复制 API Base URL」按钮把当前端口完整地址复制到剪贴板，按钮短暂显示「已复制 ✓」反馈。
- **首页修改端口**：弹窗输入 1-65535 端口；持久化到 `app_settings: Gateway.Port`；修改后若网关运行中自动安全重启（停旧 → 新端口启动 → 验证成功才保留）；新端口被占用自动回滚原端口并从旧端口恢复；首页地址、MCP 端点、API Key 页提示、请求日志空态提示、设置页本地地址随端口动态刷新（`UpdateGatewayUrls` 统一更新）。

### 修复

- **端口设置原来从未被加载**：`LoadGatewayPortAsync` 已存在但无人调用——`OnLaunched` 直接起网关，端口恒为 8317。`StartGatewayAsync` 首次启动前从 app_settings 读取端口。
- **上轮编译错误**：`MainPage.xaml.cs` 多余大括号（CS1519 连锁 WMC0909/WMC9999 XAML Pass2 失败）；`GatewayHost` 缺 `using LLMGateway.Server`（CS0103）——已修复，构建恢复 0 错误。

### 验证

- Release 全量构建 0 错误；全量测试 96/96 通过。
## 0.8.12（2026-08-27）

### 修复

- **侧边导航拖动排序真正可用**：`CanDrag` 手势被 NavigationView 内部容器吞掉（v0.8.9~0.8.11 实测拖不动）。改为在 NavigationViewItem 上挂 PointerPressed/PointerMoved 手动检测 8px 拖动阈值，超阈值后调用 `StartDragAsync` 编程式启动 OLE 拖拽；DragOver/Drop 换位与 `Nav.ItemOrder` 持久化逻辑不变。

### 改进

- **失败请求卡片淡红底 + 文案「失败」**：请求日志中上游 4xx/5xx 记录整卡叠加 15% 语义红背景（深浅主题均可辨识），标注文字由「失败，无用量」简化为「失败」。
- **用量标签中文化**：请求日志行与统计分组行的 `in/out` 改为「缓存/输入/输出」（有缓存命中时新增「缓存」段），不再出现英文缩写与 token 字样。
- **时间统一 1 位小数**：请求日志行 TTFT/耗时、无上游尝试时长、竞争池平均 TTFT 均改为 `x.x 秒`。

### 验证

- Release 全量构建 0 错误；全量测试 88/88 通过。

## 0.8.11（2026-08-27）

### 改进

- **请求日志失败请求标注「失败，无用量」**：上游 4xx/5xx 请求没有 usage，成本无从计算，与「已标价但缺数据 → 成本未知」区分开，避免误解为统计功能故障。
- **请求日志行成本改 2 位小数**：`¥0.19` 格式，替代原先 6 位小数。

### 验证

- Release 全量构建 0 错误；全量测试 88/88 通过。


## 0.8.10（2026-08-27）

### 改进

- **统计展示精修**：使用统计页「Cache 命中率 / 节省」的节省金额改 1 位小数；总览/统计「输入/输出」卡片数值不再带 `token` 后缀（标题即含义）；「平均 TTFT / 耗时」两处卡片（总览 + 统计）改 1 位小数。
- **请求日志行去"未知"噪音**：token/TTFT/耗时未知时整段跳过（原来显示"in 未知 out 未知 · · 0.076 秒"带空分隔符），只显示已上报的字段；无上游尝试时同样只显示已知段。

### 验证

- Release 全量构建 0 错误；全量测试 88/88 通过。

## 0.8.9（2026-08-27）

### 修复

- **已标价模型成本显示「未知」（根因）**：`CostCalculator` 对"标了价但上游未上报 token"的字段一票否决——OpenAI 风格 usage 恒缺 `cache_write_tokens`，导致只标输入/输出价的模型（如 CLI Proxy API / GPT-5.6-Luna）整次请求成本变 null，请求日志/统计全部"成本未知"。改为 SumOrUnknown 语义：只累加「标价且 token 已知」的字段，部分成本（下界）优于完全未知；所有标价字段都无 token 时才返回 null。
- **缓存节省一票否决**：`SummarizeCacheSavings` 此前要求所有带缓存读的尝试都有价格快照（标记价格之前的旧请求会拖垮整体）。改为跳过缺快照的尝试，只累加可计算部分；全部不可计算时才显示"成本未知"。

### 改进

- **成本/Token 显示一位小数**：总览页「今日 Token」「今日估算成本」与使用统计页「输入/输出 Token」「估算成本」四张卡片改为 1 位小数（如 `¥4.2`、`4.7Mtoken`），其余展示（请求日志行、分组统计）保持原有精度。
- **侧边导航支持拖动排序**：导航项可拖拽换位，顺序持久化到 `app_settings`（`Nav.ItemOrder`），重启后恢复；版本升级新增的导航项自动补在末尾，不丢失入口。

### 验证

- Release 全量构建 0 错误；全量测试 88/88 通过（新增 CostCalculator 部分成本 3 例 + 缓存节省跳过未知 2 例，改写旧一票否决断言 1 例）。

## 0.8.8（2026-08-27）

### 改进

- **程序注册名改为 LLMGateway**：程序集名（exe/进程名/任务管理器名）从 `LLMGateway.App` 改为 `LLMGateway`，更简洁专业。app manifest identity 同步更新。
- **开机自启 Run 键自愈迁移**：启动时若已启用开机自启，自动将注册表 Run 键值刷新为当前 exe 路径（旧版指向 `LLMGateway.App.exe`，新版已不存在）。
- **发布清理旧入口残留**：publish 时自动删除 `LLMGateway.App.exe/.dll/.pri`，防止覆盖安装目录残留旧入口。

## 0.8.7（2026-08-25）

### 改进

- **统一多币种成本统计**：新增固定汇率 `1 USD = 6.8 CNY`。请求、竞争池、Responses、MCP 识图和模型测试的成本继续保存原始价格快照，但统计聚合统一折算为人民币（CNY），支持美元模型与人民币模型混合统计。
- **成本展示标明人民币**：首页、使用统计、请求日志、分组统计和竞争统计统一显示 `¥`；使用统计 API 返回 `costCurrency: CNY`。
- **未知货币保持未知**：仅识别 CNY/RMB 与 USD，其他货币不会擅自换算或按 0 计入。

### 验证

- Release 全量构建通过；全量测试 84/84 通过。

---


## 0.8.6（2026-08-24）

### 修复

- **Vision 图片测试 HTTP 400**：测试图原为 BMP 格式，多数视觉 API（含 DeepSeek 视觉）不接受 BMP → 400「API 可能不支持图片输入」。→ `VisionTestImage` 改为 **PNG 编码**（手写 PNG 编码器：IHDR/IDAT zlib/IEND + CRC32，color type 2 truecolor），测试 payload 改 `data:image/png;base64`。
- **识图模型选择可靠性**：① `mcp-debug.log` 记录每次调用实际解析的识图模型（public id + upstream + configured/auto），可验证配置是否生效；② UI「识图模型」下拉回填时若配置的模型已不可用（供应商/模型被删或停用、DisplayName 变化），**自动清除无效配置回退「自动」并提示**——修复「设置了 Seed-2.1 实际却用了别的模型」类问题（此前配置失效会静默显示自动而运行时抛错/选错）。

### 改进

- **模型编辑-支持的思考强度改为多选下拉**（DropDownButton + MenuFlyout 内嵌 ToggleMenuFlyoutItem，覆盖 none/minimal/low/medium/high/xhigh，勾选即存，按钮实时显示已选项；未勾选 = 不声明）。
- **性能测试成本优化（复用前项数据）**：TTFT 跑 3 轮并缓存测量（首 token 时间 + token 速率），**TokenSpeed 直接复用 TTFT 的同一轮流式数据（不再发请求）**——顺序测试时总请求数从 6 轮降为 3 轮；单独跑 TokenSpeed 时才自行测量。

### 验证
- 全量构建 0 警告 0 错误；测试 78/78 通过（VisionTestImage PNG 编码含 CRC 校验）
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.8.6.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.8.6；`/v1/models` 与 `/mcp` 无 Key 均 401

---

## 0.8.5（2026-08-24）

### 修复

- **刷新「模型」页面后最后一个供应商被停用（根因）**：ListView 容器回收/重建时 x:Bind 批量更新属性，`Tag` 与 `IsOn` 的切换不在同一时刻——若 `IsOn` 先变（触发 `Toggled`）而 `Tag` 还是旧数据源引用，处理器用「旧 Tag + 新 IsOn」写库致错误停用。v0.8.1 的「Tag 声明在 IsOn 前」只对首次绑定可靠，回收复用不保证。→ **4 个开关（供应商/模型/竞争池/API Key）全部改为 `DispatcherQueue.TryEnqueue` 延迟一帧处理**，用 `ReferenceEquals(Tag, 事件时 Tag)` 判断事件源于用户操作还是绑定切换——绑定切换直接跳过写库，彻底消除错位窗口。
- **统计 Token/成本无法录入**：模型测试中心记账用 `UsageTokens.Unknown`，统计页 Token/成本恒「未知」。→ `ModelTestService.SendAsync` 解析上游响应的 usage（`OpenAiUsageParser`）缓存，记账写入真实 tokens/成本。

### 改进

- **测试进行中禁用「运行测试」按钮**（`dialog.IsPrimaryButtonEnabled = false`），避免误触重复测试，完成恢复。
- **测试结果合并展示**：不确定 + 失败统一显示「未通过」（内部状态仍区分，保存/冲突逻辑不变）。
- **TTFT 单位 ms → s**（如 `TTFT 10.260 s`）；**性能测试轮数 3 → 1**（成本降 2/3，前面的 Streaming 测试已记录流式行为）。
- **统计页/请求日志移除手动刷新按钮**，进入页面自动刷新（`NavigationView_SelectionChanged` 触发）。
- **竞争统计只统计竞争池请求**：按 `_snapshot` 中 Kind=Race 的公开 ID 过滤——Direct 固定映射请求不再被误算进「Auto Fast Model 竞争统计」（此前从未用竞争也显示参与/获胜）。
- **MCP 配置 Key 选择器只显示 Key 名称**（不再展示哈希前缀，避免泄露）。

### 验证
- 全量构建 0 警告 0 错误；测试 78/78 通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.8.5.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.8.5；`/v1/models` 与 `/mcp` 无 Key 均 401

---

## 0.8.4（2026-08-24）

### 修复：模型测试中心不记账（使用统计为 0）+ 识图卡片交互

- **统计为 0 的根因**：模型测试中心（Text/Vision 等）直连上游、**不经过网关 usage ledger**，测试请求全部不计入统计（DB 有记录但统计页看不到）。→ `ModelTestService` 注入 `IUsageLedger`（App 与 GatewayHost 两处构造同步），每次测试结果写入 UsageRecord（RequestId 前缀 `test-`、Passed→200 其余→500、tokens 未知不伪造 0、记账失败不影响测试结论）。测试活动现在出现在统计页/请求日志。
- **「识图模型」开关对齐**：ToggleSwitch 的 `Header="MCP Server"` 在 WinUI 显示于开关**上方**造成两层错位（截图实锤）。→ 去掉 Header，改为同行文字「MCP Server」+ 开关并排，`VerticalAlignment=Center` 水平靠右。
- **「点击卡片查看 MCP 配置」提示移位**：从标题行移到卡片第一个灰字说明（"MCP 工具 describe_image..."）之后。
- **点卡片先选下游 Key**：`VisionModelCard_Tapped` 先弹「选择 Local API Key」对话框（仅已启用且可恢复明文的 Key），选中后再生成 MCP 配置 JSON。
- **MCP 诊断日志**：`%TEMP%\mcp-debug.log` 记录 describe_image 各阶段耗时与完整异常链；`max_tokens` 1024→512（降低上游生成时间）。

### 实测结论（MCP 识图）
- Tokeny 已配置 `Image-Recognition`（`http://127.0.0.1:8317/mcp` + Bearer）连接成功（tools=1）。
- 调用 `describe_image`（本地图片路径）实测：图片解析正常 → **上游火山方舟 Seed-2.1-Turbo 处理 >100 秒**（`HttpClient.Timeout of 100 seconds` 实锤）→ Tokeny 客户端 60s 超时先断 → 调用失败。**属上游模型推理慢 + Tokeny 超时限制的组合，非代码缺陷**。建议在「识图模型」下拉换更快的 Vision 模型（如 OpenCode Go 的 deepseek-v4-flash）或接受等待。

### 验证
- 全量构建 0 警告 0 错误；测试 78/78 通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.8.4.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.8.4；`/v1/models` 与 `/mcp` 无 Key 均 401

---

## 0.8.2（2026-08-24）

### 修复

- **ContentDialog 内只读 TextBox 的 Text 渲染 bug**（实测截图实锤）：MCP 配置弹窗只显示一个 `{`，API Key 显示/生成弹窗同理（只显示首字符）。→ 全部改用 `TextBlock`（`IsTextSelectionEnabled=true` 仍可选中复制），MCP 配置、Key 显示、Key 生成三处统一替换。
- **「识图模型」卡片交互重构**：删除「查看 MCP 配置」按钮，**点击整张卡片**弹出 MCP 客户端配置；开关（MCP Server）水平靠右、垂直居中；卡片内新增灰色小字提示「点击卡片查看 MCP 配置」。
- **MCP 服务名改为 `Image-Recognition`**：配置 JSON 的 `mcpServers` 下服务名由 `llm_gateway` 改为 `Image-Recognition`（含连字符，改用 Dictionary 构造，匿名类型属性名不支持连字符）。

### API Key 页改进

- **生成 Key 弹窗新增「Key 名称」输入**（预填 Desktop Key，确认时可改，改动即时落库）。
- **Key 卡片「停用/启用」按钮移除，改为右侧 ToggleSwitch**（Tag 绑卡片、幂等保护、失败回拨防重入、同步内存快照 + 热重载，同供应商/模型/竞争池开关模式）。
- 显示/复制 Key 明文逻辑保持：会话缓存优先，否则解密 DPAPI 密文；旧哈希-only Key 仍无法恢复（安全设计，提示重新生成）。

### 验证
- 全量构建 0 警告 0 错误；测试 78/78 通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.8.2.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.8.2；`/v1/models` 与 `/mcp` 无 Key 均 401

---


## 0.8.1（2026-08-24）

### 修复：详情页返回按钮消失 + 开关概率性错写状态（竞态根因）

- **「添加供应商」返回后消失**：`ProviderDetailBack_Click` 只切换面板、未恢复 `AddProviderButton`（只有删除供应商路径恢复）。→ 返回列表时恢复。
- **启用中的供应商/模型概率性被停用（根因）**：ListView 虚拟化容器回收/重建时，x:Bind 按 XAML 声明顺序更新绑定——原声明 `IsOn` 在前、`Tag` 在后，**IsOn 变化同步触发 `Toggled` 时 `Tag` 仍是旧数据源引用** → 处理器用「旧 Tag + 新 IsOn」写库 → 错误停用/启用。详情页返回会重建模型列表，放大触发概率。→ ① `Tag` 移到 `IsOn` 前（消除错位窗口）；② 两个开关处理器加**幂等保护**（`Source.Enabled == IsOn` 时跳过写库、直接同步视觉）——初始化/回收绑定零写库、零竞态窗口。
- **`Mcp.Enabled` 默认开**：MCP Server 开关（app_settings `Mcp.Enabled`，显式 "false" 才关），关闭时 `/mcp` 返回 403 `mcp_disabled`。

### 新功能

- **识图模型卡片**：右侧新增「MCP Server」开关（热重载）+「查看 MCP 配置」按钮——弹窗展示 `mcpServers` JSON（`streamable_http` + `http://127.0.0.1:8317/mcp` + Bearer Local API Key 明文，会话缓存/DPAPI 密文恢复），一键复制到剪贴板。
- **编辑模型-价格编辑器**：删除「Cache Write Price」字段（保存为 null，未知不伪造 0）；货币文本框改为下拉菜单（**RMB / USD**，默认 RMB）。
- **竞争池成员卡片**：删除「编辑」按钮；「停用/启用」按钮改为**右侧 ToggleSwitch**（Tag 绑卡片、幂等保护、失败回拨防重入）；**停用时卡片变红**（`RacePoolCard.CardBackground` INPC 绑定，同 ProviderCard 模式）。

### 验证
- 全量构建 0 警告 0 错误；测试 78/78 通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.8.1.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.8.1；`/v1/models` 与 `/mcp` 无 Key 均 401

---


## 0.8.0（2026-08-24）

### 新功能：MCP 识图工具（describe_image）+ 模型选择器页

- **MCP Server（Streamable HTTP，`/mcp`）**：引入 `ModelContextProtocol.AspNetCore` 2.2.0（官方 SDK，兼容 net10.0 与 WinUI 内嵌 Kestrel）。`/mcp` 前置鉴权 middleware 复用 `GatewayAuthenticator`（Bearer Local API Key，与 `/v1/*` 一致；无 Key/无效 → 401）。`GET /` 版本 0.8.0。
- **`describe_image` 工具**：`image` 参数支持 data URL / http(s) URL / 本地绝对路径（`MediaInput` 静态类：扩展名白名单 png/jpg/jpeg/gif/webp/bmp/tiff + 20 MiB 上限 + 相对路径拒绝）；识图模型由 UI「识图模型」卡片配置（app_settings `Mcp.VisionModel`，空 = 自动选第一个已启用 Vision 模型）；能力校验复用 `CapabilityMatchResult.Evaluate`；内置提示词为根目录「辅助视觉模型提示词.md」全文内嵌（`{message}` 由 `prompt` 参数替换）；**返回结构化 JSON**（剥离 ```json 围栏 + `JsonDocument` 校验，非法 → `invalid_model_output` 附原始片段）。
- **统计接入**：识图调用写 usage ledger（RequestId 前缀 `mcp-`、PublicModelId 为识图模型公开 ID、tokens 用 `OpenAiUsageParser.Parse`、成本 `CostCalculator.Calculate`），统计页/请求日志直接可见。
- **UI「模型选择器」页**：原「竞争池」导航项更名「模型选择器」（Tag 保持 `racepools`），`RacePoolSection` → `ModelSelectorSection`；竞争池内容包进卡片 1，新增卡片 2「识图模型」（ComboBox 数据源 = 已启用且支持 Vision 的模型，首项「自动」，选择即保存并热重载，`_updatingVisionModel` 守卫防重入）；首页加 MCP 端点提示小字。
- **领域**：`Capability.Audio = 8` 预留（v0.8 只加枚举值，不实现功能）；`GatewayRuntimeConfiguration.McpVisionModelPublicId` 热重载。
- **`GatewayHost.CreateHost` 增加可选 `dataDirectories` 参数**：测试可注入临时数据目录，不触碰真实 `%LOCALAPPDATA%\LLMGateway`。

### 验证
- 全量构建 0 警告 0 错误；测试 78/78 通过（59 旧 + MCP 端点鉴权 3 + MediaInput 10 + describe_image 业务 6）
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.8.0.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.8.0；`/v1/models` 与 `/mcp` 无 Key 均 401

---

## 0.7.4（2026-08-24）

### 修复：测试功能（ContentDialog 嵌套冲突 + 429 误报）

- **测试中心/批量测试崩溃**：测试在 ContentDialog 打开期间执行，保存测试结果时若测试结论与现有能力配置冲突，`AskKeepExistingValueAsync` 会弹第二个 ContentDialog → WinUI 抛 `Only a single ContentDialog can be open at any time.`（异常被捕获后显示为"测试失败"）。→ `SaveTestResultsAsync` 增加 `askOnConflict` 参数，两个测试调用点传 `false`（冲突时保留现有能力值、测试结果照常保存），不再嵌套弹窗。
- **Reasoning 测试 429 误报**：任何非 2xx（包括 429 限流、401/403 鉴权失败）都被归因为"reasoning_effort 参数可能不被接受"。→ 区分：429 提示"上游限流或配额不足"，401/403 提示"鉴权失败"，仅 400 才提示参数问题。
- **说明**：截图实测的 `HTTP 429` 来自 big-pickle 上游（测试服务直连 `provider.BaseUrl`，不经本地网关）——属该供应商限流/配额不足，非代码缺陷，请检查对应 API Key 配额。

### 验证
- 全量构建 0 警告 0 错误；59/59 测试通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.7.4.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.7.4；`/v1/models` 无 Key 401

---

## 0.7.3（2026-08-24）

### 修复与改进

- **恢复停用卡片变红机制**：v0.7.2 把开关改为不重建集合后，卡片背景色/状态文字依赖的全量刷新路径消失，停用不再变红。→ `ProviderCard` / `ProviderModelCard` 实现 `INotifyPropertyChanged` + `ApplyEnabled`，开关处理器直接更新卡片数据源并通知视觉绑定（背景变红/恢复、状态文字、状态色），**仍不重建集合**（保持 v0.7.2 防闪退修复）。
- **修复内存快照过期（测试功能受影响）**：v0.7.2 后开关只写库不刷内存，`_snapshot` 里 Enabled 停留旧值 → 已停用的模型仍会被「测试所有模型」执行、竞争池编辑器与统计计数状态过期。→ 开关处理器同步用 `with` 表达式更新 `_snapshot` 对应元素 + 刷新已启用计数。
- **供应商详情页隐藏「添加供应商」按钮**：进入详情聚焦当前供应商时隐藏全局添加入口（返回列表/删除供应商后恢复）。
- **托盘菜单简化 + 深色适配**：5 项（状态/打开/启动/停止/退出）→ 3 项（打开 / 启动·停止动态项 / 退出，退出前加分隔线）；`SetPreferredAppMode(AllowDark)` 让 Win32 托盘菜单跟随系统深色主题。
- **构建排障（未引入代码变更）**：本次 XAML 编译连锁报错（WMC9999 + 全部 `Cannot resolve DataType`）的根因是 `AddProviderButton` 的 `x:Name` 未写进 XAML（并行 replace 互相覆盖丢失）→ CS0103 → 无本地程序集 → Pass2 崩溃。已修复并全量重编译验证。

### 验证
- 全量构建 0 警告 0 错误；59/59 测试通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.7.3.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.7.3；`/v1/models` 无 Key 401

---

## 0.7.2（2026-08-24）

### 修复：停用供应商闪退（0xc0000005）与状态保存失败

- **现象**：拨动供应商/模型启用开关时软件闪退（Windows 事件日志：`Microsoft.UI.Xaml.dll` 原生访问违例，同偏移三连崩）；停用状态未落库，重启后仍为启用。
- **根因**：`ProviderToggleSwitch_Toggled` / `ProviderModelToggleSwitch_Toggled` 在 **Toggled 事件处理过程中**调用 `AfterSaveAsync()` → `ReloadAsync()` 全量 `Clear()+Add()` 重建集合，销毁了正在交互的 ToggleSwitch 所在容器，WinUI 原生层访问已释放可视化对象崩溃；崩溃打断写库流程导致状态丢失。全量刷新（每次迁移+全表读取+全部页面重建）同时造成明显卡顿。
- **修复**：开关处理器改为「单行 upsert + `RequestGatewayReload()` 热重载信号」，UI 不再重建（开关视觉状态即用户操作结果）；写库失败时先摘除 Tag 再回拨开关（防 Toggled 重入），并弹错误提示。

### 验证
- 全量构建 0 警告 0 错误；59/59 测试通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.7.2.0，xbf×3 + pri 完整、无 Server.exe）
- 冒烟：`GET /` 返回 0.7.2；`/v1/models` 无 Key 401

---

## 0.7.1（2026-08-24）

### 修复
- **恢复「添加供应商」入口**：该按钮在 v0.6.4/0.6.5 轮次被误移除（AGENTS.md 曾记录为"供应商页移除添加供应商"，但处理函数 `AddProviderButton_Click` 一直保留成死代码），导致 UI 无任何新建供应商的途径。→ 按钮加回供应商页头部（主按钮样式，与「刷新」并列）。

### 验证
- 全量构建 0 警告 0 错误；59/59 测试通过

---

## 0.7.0（2026-08-11）

### 健壮性审查修复（H1/H2/M1-M5 全部完成）

- **[H1] 错误分类失真**：`ChatCompletionProxy` 的 `InvalidOperationException` 同时出现在 400/503 两个 catch 过滤器中（第一个永远先命中），"凭据未配置"被误报为"请求体无效"；且兜底分支不写日志。→ 拆分过滤器（503 只留 KeyNotFound/Cryptographic/Format）+ 所有分类 catch 写诊断日志到 `%TEMP%\LLMGateway-app.log`。
- **[H2] Key LastUsedAt 写放大**：每个请求都同步写库更新 LastUsedAt → 高频请求拖慢热路径。→ 内存节流（每 Key 至多 60s 落库一次，`ConcurrentDictionary` 时间戳）。
- **[M1] 流式取消丢 token**：直连路径流式转发中途客户端断开/上游超时 → 已收到事件的 usage 记为 Unknown。→ `CopyUpstreamResponseAsync` 取消时返回已收集的部分捕获；取消/超时 catch 用它入账。
- **[M2] Responses 端点 usage 盲区**：透传不入账。→ 成功响应镜像文本（上限 8MB）提取 usage（非流式根级 / 流式 `response.completed` 事件），finally 入账真实 token。
- **[M4] request-bodies.log 无总量控制**：单条截断但总量无限。→ 超 32MB 自动滚动为 `.old`（保留一代）。
- **[M5] 竞争池无并发闸门**：大池高并发可打爆上游。→ 候选请求复用 `TestConcurrencyGate`（按 Provider 的 TestConcurrency 上限排队等待，随客户端取消而取消）。

### 验证
- 全量构建 0 警告 0 错误；**59/59 测试**通过（含竞争池闸门注入后的既有测试适配）
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.7.0.0）

---

## 0.6.0（2026-08-11）

### 新增
- **API Key 显示与一键复制**：Key 管理页每张卡片新增「显示」「复制」按钮；生成对话框增加「一键复制」。实现方式：新生成的 Key 明文缓存在会话内存（`_rawKeysById`，进程内有效），可随时显示/复制；**数据库仍只存哈希**（安全设计不变，重启后明文失效，需重新生成）。删除 Key 时同步清理缓存。

### 验证
- 全量构建 0 警告 0 错误；31/31 测试通过
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.6.0.0）

---

## 0.5.0（2026-08-11）

### 新增
- **OpenAI Responses 协议**：新增 `POST /v1/responses` 端点（透传上游，支持流式）；首页新增「OpenAI Responses 协议」切换键（默认关闭走 Chat Completions，热重载即时生效）；Race 模型暂不支持（501）；实测真实上游返回完整 response 对象
- **API Key 改名**：Key 管理页新增「改名」按钮（仅改本地名称，Key 与哈希不变）

### 修复
- **Text 测试结果总是"未知"（用户实测）**：根因是 `max_tokens=16` 太小 + DeepSeek V4/GLM-5 默认思考模式——模型先输出 reasoning，16 token 被推理消耗导致 `content` 为空 → 误判 Inconclusive。修复：`max_tokens` 提到 256，且 `reasoning_content` 也算有效输出（流式同样支持）
- **缓存统计失效（用户实测）**：根因是 `UsageAggregator.SumOrUnknown` 只要**任意一条** attempt token 为 null（如取消的候选请求）整体返回 null → 缓存命中率/IO token 全"未知"。修复：跳过未知值、只求已知部分。实测：input 3104 万 / cached 3031 万 / 命中率 97.65%
- **竞争池卡片显示**：改为成员模型列表为主标题（公开 ID 与成员数作副标题），不再误导为"映射模型"
- **Responses 转发沙箱代理问题**：`ResponsesProxy` 客户端 `UseProxy=false` 直连上游（沙箱/后台环境注入的代理会导致 DNS 解析失败 "undefined:80"）

### 验证
- 全量构建 0 警告 0 错误；31/31 测试通过
- 实机冒烟：`GET /` → `{"version":"0.5.0"}`；`/v1/responses` 认证 401 → 开启后真实上游返回 response 对象 → 关闭后 404；usage summary tokens/命中率正常
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.5.0.0）

---

## 0.4.0（2026-08-11）

### 新增
- **内置主流国内模型价格预设**（`Core/ModelPricePresets.cs`）：DeepSeek V4 / 通义 qwen3 / 智谱 GLM-5 / 豆包 / Kimi 等 30+ 模型官方价格（每 1M tokens：输入/缓存命中/输出 + 币种），添加模型时自动填充；来源见 `docs/model-pricing-2026.md`（文心/混元/MiniMax 为估算并标注）
- **下游模型名格式改为「供应商名称/模型名称」**：`/v1/models` 天然暴露 ID 变为 `OpenCode Go/deepseek-v4-flash` 格式；旧 ID 仍兼容可调用
- **设置页两个开关**：① 关闭窗口后最小化到系统托盘保持运行（默认开）；② 开机自动启动（HKCU Run 键）
- **统计默认范围改「最近 7 天」**：今日无请求不再误以为统计失效

### 修复
- **API Key 页不显示已生成 Key**：`ApiKeyList` 未绑定 `ItemsSource`（与 0.3.0 LogList 同类）→ 已补 `{x:Bind LocalApiKeys}`
- **缓存命中/输入输出 token 统计"无效"**：数据链路正常（实测 85 条、缓存命中率 ~97%），根因是默认「今日」无请求 → 默认改最近 7 天
- **供应商详情 Key 明文眼睛不可见**：`Peek` 内置眼睛某些主题不显示 → 显式「显示/隐藏」按钮
- **添加模型窗口顶部灰色供应商下拉**：已删除（详情页内供应商已锁定）
- **添加竞争模型对话框简化**：直接多选已启用模型列表（顺序即优先级），去掉显示名/允许未知能力等自定义项

### 体验
- 供应商/模型停用后卡片变红色 + 状态红字；启停改为卡片右侧 ToggleSwitch 开关
- 供应商超时单位改「s」；竞争池页/请求日志页空状态引导

### 验证
- 全量构建 0 警告 0 错误；31/31 测试通过
- 冒烟：`GET /` → `{"version":"0.4.0"}`；`/v1/models` 返回 `供应商名/模型名` 新格式；冒烟数据已清理
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（0.4.0.0）

---

## 0.3.0（2026-08-10）

### 修复
- **请求日志页空白（用户实测）**——`LogList` 从未绑定 `ItemsSource`（只有 `MinHeight`），无论数据库有多少记录页面都为空；同时 `UsageGroupList`（按日期/供应商/模型聚合）与 `RaceStatsList`（Auto Fast 竞争统计）也存在同样的缺绑定问题。已全部补上 `{x:Bind Logs}` / `{x:Bind UsageGroups}` / `{x:Bind RaceStats}`。
- **"下游看不到 auto-fast-model"（用户实测）**——已用用户真实配置 + 临时竞争池数据实机验证：插入竞争池后 `GET /v1/models` 正确返回 `auto-fast-model`，链路无 bug；用户库中 `race_pools` 为空（旧数据可能被 migration 4 重建表清空或从未创建）。新增空状态引导：竞争池页在无池时显示「如何让下游看到竞争模型」操作说明，请求日志页在无记录时显示提示。

### 验证
- 全量构建 0 警告 0 错误；31/31 测试通过
- 冒烟：`GET /` 返回 `{"version":"0.3.0"}`；`/healthz` 200；无 Key 401；竞争池链路端到端验证（插入 → reload → `/v1/models` 出现 `auto-fast-model`）后冒烟数据已清理
- 已发布 `artifacts/LLMGateway-App-AllInOne/`（版本 0.3.0.0，xbf/pri 完整）

---

## 0.2.0（2026-08-10）

### 新增功能
- **模型测试中心：Context Attention 测试**（设计指标 §35 完成标准 13）——长上下文 5 位置检索打分，满分 100 分制，App 测试中心新增对应入口
- **详细请求记录**（设计指标 §49 高级设置）——设置页新增「详细请求记录」开关；开启后每个 chat 请求的请求/响应正文以 JSON Lines 追加到 `%LOCALAPPDATA%\LLMGateway\request-bodies.log`（仅临时协议调试用，不落库），热重载即时生效
- **数据库迁移 005_AppSettings**——新增 `app_settings` 表（Key/Value/UpdatedAtUtc）

### 修复
- （无独立修复项；延续 0.1.0 的启动崩溃修复，本轮验证了完整链路：healthz / 版本元信息 / 认证 / 模型列表 / 真实上游 chat 转发 / 热重载）

### 验证
- 全量构建 0 警告 0 错误；31/31 测试通过
- 实机冒烟：`GET /` 返回 `{"version":"0.2.0"}`（程序集版本，非硬编码）；`/v1/models` 带 Key 返回 3 个模型；真实 chat 请求转发上游成功且正文落盘；冒烟数据已清理

---

## 0.1.0（2026-08-10）

首个可交付版本。**版本号体系建立**：App 与 Server 统一版本号，`GET /` 元信息从程序集读取，不再硬编码。

### 启动崩溃修复（根因链 4 层）
1. `0x80040154 没有注册类` — unpackaged 应用缺少 WindowsAppRuntime Bootstrap 初始化 → csproj 补 `<WindowsPackageType>None</WindowsPackageType>`
2. `0xc000027b` + WinRT NRE — Release 默认 Trim 裁剪破坏 WinRT/EF Core 反射 → `<PublishTrimmed>false</PublishTrimmed>`
3. `TypeLoadException: ComInterfaceEntry / UseExtensions` — self-contained publish 时多个运行时库被错误版本覆盖（System.Runtime.InteropServices.dll 仅 40KB、Http.Abstractions 缺 UseExtensions）→ 新增 `FixRuntimeLibrariesAfterPublish` Target：publish 后自动从构建输出覆盖正确版本
4. 网关显示未启动 — `OnLaunched` 与 `Page_Loaded` 并发启动双 host（一个占端口、一个失败覆盖状态）→ `SemaphoreSlim` 防并发 + host 启动移至线程池 + 请求异常写日志

### 交互重构（对应「7 项需求」轮）
- **Agent 提示「供应商无效」**：`/v1/models` 只返回显式映射 → 已启用的供应商模型天然公开（公开 ID = 设置的公开模型 ID，未设置用上游 ID），无需映射即可被 Agent 发现
- 抽屉关闭页面错位 → `NavigationView` 固定 `PaneDisplayMode="Left"`
- 「映射模型」页 → 「竞争池」：「添加竞争模型」从已开启的供应商模型中多选成员组成池
- 供应商页 → 列表 + 详情两栏：左编辑表单（含 API Key 密文/明文眼睛）、右该供应商模型列表；删除独立「模型」页与供应商卡片「编辑」键
- 首页新增「网关服务」ToggleSwitch（启停内嵌网关，与状态 InfoBar 同步）
- 测试过程实时进度：供应商测试连接 / 模型测试 / 批量测试按钮测试期间禁用并显示「测试中…」；模型测试中心逐项进度追加

### 第一版按《设计指标.md》重构
- 端口 8181 → **8317**；8 页导航（首页/供应商/模型/映射模型/使用统计/请求日志/API Key/设置）
- 模型测试中心：Text / Streaming / Reasoning / Tools / Vision（程序生成测试图+宽容 Judge）/ Video（无素材 → Inconclusive）/ Context Limit / Cache / TTFT / Token Speed（中位数）；批量测试遵循 Provider 并发配置
- 思考强度档位（none~xhigh）+ Reasoning 三策略（透传/缺省补充/强制覆盖）；能力三态 + Video
- 四维价格 + 货币（每 1M Tokens）；统计扩展（Cache 命中率/节省金额/Auto Fast 胜率与竞争成本）
- 系统托盘（关闭最小化到托盘 + 菜单：打开/状态/启动/停止/退出）；全局异常日志 `%TEMP%\LLMGateway-app.log`
- 按文档删除：Race 权重/超时/自定义上游 ID、竞争池最大并行数、独立竞争池页、能力初始模板

### 启动/发布相关历史修复
- 双击即崩（0xc000027b）：publish 缺 `.xbf/.pri` → `CopyWinUiXamlResourcesToPublish` Target 固化
- 交付形态：zip 双 exe → All-in-One 单 exe（网关内嵌 App 进程，双击即用）
- 模型测试闪退：`ConfigureAwait(false)` 后线程池建对话框 → 移除
- 自定义图标（PIL 自绘 ICO/PNG 全套 + ApplicationIcon）

