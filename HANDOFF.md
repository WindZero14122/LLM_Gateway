# LLM Gateway 开发交接文档

## 2026-11-01 当前交接：0.67.10 侧边栏灵感页顶端卡片刷新与重置滚动视口优化

- 修复侧边栏灵感主视图与归档视图在内容加载或刷新后，顶端显示的卡片被 WinUI 3 原生滚动锚定推进导致视觉首项错位为第二张卡片的问题：
  - 新增 EnsureListViewScrollToTop 视口智能复位保障机制；在列表数据源同步完成时，若用户位于顶端浏览区（视口垂直偏移量小于 36 像素）或触发了显式重置标志，自动调度至低优先级渲染队列并平滑复位 ScrollViewer.ChangeView 与 ListView.ScrollIntoView 到第 0 项卡片；
  - 在灵感新建保存（SaveCurrentAsync）、切换工作区（SwitchWorkspaceAsync）、从编辑器返回（ReturnFromEditorAsync）及从归档返回列表（NavigateToPrimaryPageAsync）等显式用户操作时，主动标记 _shouldScrollToTopAfterLoad，确保新增或切入的主视图顶端卡片始终完整展现在列表最顶部。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2260/2260 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；ng/Validate-Project.ps1 校验通过 0.67.10 / 0.67.10.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。
- x64 安装器 rtifacts/LLMGateway-Setup-0.67.10-x64.exe：66,660,865 字节，SHA-256 3B4C51FC8FB642B01716B78E180506804FA384168081718B7EB0776954131135；ARM64 rtifacts/LLMGateway-Setup-0.67.10-arm64.exe：61,870,961 字节，SHA-256 E1AE0F97D2808EB655CBAEA7373276F9B3EC085CEF0151B795D632E7E87C3DF5。两份 FileVersion 均为 0.67.10.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 rtifacts/LLMGateway-Setup-0.67.10-SHA256SUMS.txt。

## 2026-11-01 当前交接：0.67.9 Codex连接子代理模型选择器与模型上下文分类分档优化

- 分类优化连接页面中关于 Codex 子代理模型选择器和模型上下文的设定：
  1. 未连接 Codex 时（原生离线模式）：
     - 子代理模型选择器仅允许选择第一方模型（或跟随主代理），配置直接写入 Codex 原生 config.toml 的 [agents].default_subagent_model，确保脱离网关时 Codex 子代理依然能独立正常运行；
     - 独立提供原生子代理思考强度下拉选择控件（default_subagent_reasoning_effort）；
     - 模型上下文编辑弃用数值输入框，改用标准化下拉选择菜单，按 256k, 272k, 300k, 400k, 512k, 1024k 六档分档，未连接时直接写入 model_context_window，其作用范围由 Codex 原生机制同时覆盖主代理和子代理模型。
  2. 网关连接 Codex 时（网关接管模式）：
     - 子代理模型选择器允许使用网关向下游暴露的所有模型（包括网关暴露直连、竞争池、第一方以及跟随主代理）；
     - 统一上下文长度编辑同样使用 256k, 272k, 300k, 400k, 512k, 1024k 下拉菜单分档；当开启统一上下文长度时，网关在模型目录中向 Codex 声明的所有主代理与子代理模型均统一应用该档位；当未开启统一上下文长度时，主代理和子代理模型按照网关内各模型配置标记的上下文长度分别向 Codex 声明。
- 架构与持久化：
  - 更新 ModelContextWindowTiers 与 CodexContextWindowSettings，收敛标准分档为 256k, 272k, 300k, 400k, 512k, 1024k，默认档位更新为 400k，同时对历史/自定义非标准上下文保留弹性显示兼容；
  - 在 CodexSubagentOptions、CodexSubagentTarget 及 restore 元数据中持久化 NativeReasoningEffort 与 NativeModelSlug，实现离线配置直接写入与接管状态下的完整状态保留与恢复。
- 自动化测试与质量门禁：
  - 定向单元测试与全量 LLMGateway.Tests 2260/2260 全量测试通过；
  - CodexConnectionSmoke 61/61、CodexSubagentSmoke 38/38 自动化 WinUI UI 烟雾测试全部通过，8 张响应式与多主题真机视觉截图无裁剪、无重叠；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；ng/Validate-Project.ps1 校验通过 0.67.9 / 0.67.9.0。
- x64 安装器 rtifacts/LLMGateway-Setup-0.67.9-x64.exe：66,648,183 字节，SHA-256 EE72EC6CDCE2D4D2E919B1BA21E6601AB128CB7E8E7EE97D3B5EA4448B83A003；ARM64 rtifacts/LLMGateway-Setup-0.67.9-arm64.exe：61,835,726 字节，SHA-256 BEA8AC538C71A46D17466744779E30BBF3B02B9D3BC33456FD45D08CE2CD7074。两份 FileVersion 均为 0.67.9.0，通过自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未安装或运行。清单位于 rtifacts/LLMGateway-Setup-0.67.9-SHA256SUMS.txt。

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

## 2026-11-01 当前交接：0.67.8 子代理模型选择双下拉框与展示名称简化

- 基线 `origin/main@4be45a5`，隔离分支 `codex/subagent-dropdown-names`，工作树 `.worktrees/subagent-dropdown-names`。
- 简化连接页面中子代理模型选择下拉菜单列表项模型名称重复啰唆的问题，统一按“供应商/模型名称”格式展示（第一方模型展示为 `OpenAI/{DisplayName}`，普通直连为 `{Provider.Name}/{Model.DisplayName}`，暴露直连为 `{Provider.Name}/{Row.DisplayName}`，暴露竞争池为 `竞争池/{Row.DisplayName}`，消除 `Flash (Flash)` 或 `GPT-6.1-Sol (OpenAI 账号/GPT-6.1-Sol)` 等冗余括号重复）。
- 拆分子代理模型选择控件为两个独立下拉框：
  1. `CodexNativeSubagentModelComboBox`（Codex 原生子代理设置），仅允许选择第一方模型或跟随主代理模型，对应未连接时的离线原生配置与断开恢复基准；
  2. `CodexSubagentModelComboBox`（网关连接Codex后子代理），提供网关连接后应用的子代理模型配置（包含网关暴露模型、直连模型、竞争池与跟随主代理）。
- 在 `CodexSubagentOptions`、`CodexSubagentTarget` 与 restore 元数据中持久化 `NativeModelSlug`，实现连接与断开/恢复时双向平滑保留原生子代理偏好。
- 在 `CodexIntegrationManager` 文件原子替换中加入短暂文件占用退避重试，提升 Windows 防病毒/索引服务干扰下的保存鲁棒性。
- 定向单元测试 4/4；Release 全量 2258/2258；CodexSubagentSmoke UI 烟雾测试 38/38 全部通过；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.8 / 0.67.8.0。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.8-x64.exe`：66,661,754 字节，SHA-256 `CCE4FC13398F5088CB49343EA145AE50706268EF9BE904C95E1C1326525B1F9A`；ARM64 `artifacts/LLMGateway-Setup-0.67.8-arm64.exe`：61,853,146 字节，SHA-256 `3A9F90137D961FAB1099991B630EFA62FCCD7D94E42A56A83534475EE2D20CC2`。FileVersion 均为 0.67.8.0，已通过资源、运行时和 PE 架构门禁，仅构建，未安装或运行。清单为 `artifacts/LLMGateway-Setup-0.67.8-SHA256SUMS.txt`。

## 2026-11-01 当前交接：0.67.7 第一方密文代理消息重放

- 基线 `origin/main@4be45a5`，隔离分支 `codex/agent-message-native-recovery`，工作树 `.worktrees/agent-message-native-recovery`。
- 追溯码 `GW-9467d29bc81449a2bfbd550adef205bd` 显示 0.67.4 直接路由为 CodexOAuth / gpt-6.1-sol，在 `replay_prepare` 因 `input[86].type` 产生 409，未发送上游。输入有 87 项、4 条 `agent_message`、1 个密文块。现场没有记录具体 reasoning 内容或 replay 缓存状态，因此不能确定唯一触发分支。
- 在第一方原生重放资格与来源验证通过后，语义重建会把当前输入中的密文 `agent_message` 按位置附加到上游副本。便携快照继续排除密文并携带 blocker；工具 reasoning 仍通过来源附件、成功输出调用来源和自包含轮次校验。其他路由的相同原生项、第三方密文重放、跨路由 reasoning 继续拒绝。
- 诊断只新增脱敏的原生密文代理消息数量。无数据库、API 或用户配置迁移。
- 定向 Responses 测试 16/16；Release 全量 2256/2256；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.7 / 0.67.7.0。
- 源码修复提交为 `efe0236`（`fix(codex): preserve encrypted agent messages on native replay (0.67.7)`）。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.7-x64.exe`：66,648,717 字节，SHA-256 `3387E824E2EF151400F4EA884C9EB1000DCCDF841FB64512EC5BDA2E97823218`；ARM64 `artifacts/LLMGateway-Setup-0.67.7-arm64.exe`：61,866,839 字节，SHA-256 `282B8C64FD181622E5A9D0EC53A061FAE82829B0B5027666FDCD735E508DDEBC`。FileVersion 均为 0.67.7.0，已通过资源、运行时和 PE 架构门禁，仅构建，未安装或运行。清单为 `artifacts/LLMGateway-Setup-0.67.7-SHA256SUMS.txt`。
- main 推送并核验 0.67.7 双架构产物后，已把 0.67.5 x64（66,630,852 字节，SHA-256 `55C71184101CFDC88D9EA23D2CAFBC24B9BC052CB1340F5DA2802A11D61D5FA6`）与 ARM64（61,869,765 字节，SHA-256 `7F2314FC26C9E011A60FD5C79FCD0B2DE98380B27F5326AE6A4C9F89DB05DC26`）安装器移入回收站。当前只保留 0.67.6、0.67.7 双架构 EXE；历史校验清单继续保留。

## 2026-11-01 当前交接：0.67.5 长检查点容量与安全重放

- 基线 `main@fae57db`，隔离分支 `codex/compaction-budget-0675`，工作树位于 `work-temp/compaction-budget-0675`。
- 计划与实现：模型摘要及 `lgw2` 仍为 128 KiB UTF-8 JSON，合并生成的 `lgw3` 为 1 MiB；JSON encoder 采用安全 Unicode allowlist，recent context 按最后出现位置去重。
- 超限不裁剪；Responses 直连和竞争池返回 `compaction_checkpoint_too_large`，可选诊断只含阶段、分项字节数和条数。
- 验证：定向回归 96/96；Release 全量 2252/2252；完整解决方案 Release build 0 错误，仅既有 WMC1506；`eng/Validate-Project.ps1` 通过 0.67.5 / 0.67.5.0。测试仅用模拟上游与临时数据；没有调用真实模型上游，也没有修改用户配置或数据库。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.5-x64.exe`：66,630,852 字节，SHA-256 `55C71184101CFDC88D9EA23D2CAFBC24B9BC052CB1340F5DA2802A11D61D5FA6`；ARM64 `artifacts/LLMGateway-Setup-0.67.5-arm64.exe`：61,869,765 字节，SHA-256 `7F2314FC26C9E011A60FD5C79FCD0B2DE98380B27F5326AE6A4C9F89DB05DC26`。FileVersion 均为 0.67.5.0，仅构建、未安装或运行。清单位于 `artifacts/LLMGateway-Setup-0.67.5-SHA256SUMS.txt`。
- 两份已验证安装器已从隔离 worktree 复制到主目录 `artifacts/`。推送并核对 `origin/main` 后，`LLMGateway-Setup-0.67.3-x64.exe`（66,603,685 字节，SHA-256 `C04ACFA3F67E1FE4DC0F9CE29196EA8E24EA6A0773D857CA56959AAF92C03FA4`）与 `LLMGateway-Setup-0.67.3-arm64.exe`（61,851,802 字节，SHA-256 `063C475F42F4F800034657740E08A2C08D031F1FF4BAFBCE1CC1217B9AE0B3DA`）已移入回收站。0.67.3 SHA-256 文本清单保留；artifacts 当前只保留 0.67.4 与 0.67.5 两个安装器版本族。
- 源码提交 `1211f43 fix(codex): expand merged checkpoint capacity (0.67.5)` 已 fast-forward 合入 `main`。main 根目录复验 Release 全量 2252/2252、完整解决方案 build 0 错误（仅既有 WMC1506）、`eng/Validate-Project.ps1` 通过 0.67.5 / 0.67.5.0，安装器清单与本地文件 SHA-256 一致。
- 源码与交接记录已推送 `origin/main`，远端指针已核验一致。当前本地与远端保留 0.67.4、0.67.5 两个安装器版本族，历史 0.67.3 SHA-256 文本清单继续保留。

## 2026-10-31 当前交接：0.67.4 压缩、续聊与额度诊断

- 隔离分支：`codex/compact-recovery-final-0674`，基线 `fd178b1`。主目录仅有既有未跟踪 work-temp/；原有 `checkpoint-tls-recovery-0674` 工作树保留。
- 修复：删除单事实 4096 字符文本门槛，保留整份128KiB UTF-8 JSON和角色/状态32字符限制；长摘要、普通事实和原文可在总预算内往返。长 lgw3 可被检查点存储识别，合成 ID 仍禁止原生续接。
- CommandCode 无深入失败证据的响应头前 SecureConnectionError 可补发一次。明确认证/I/O失败无瞬时socket证据时仍拒绝；已有瞬时socket策略、总发送预算和证书校验保留。
- Codex额度保护仍409，但返回 `codex_quota_protection_blocked` 和 `quota_protection_error`，诊断标识本地阶段及额度窗口/余量/阈值，不再只显示通用upstream_error。
- 现场证据与解释边界见 `docs/research/compact-recovery-2026-10-31.md`。尤其 GW-3a1b... 无事故额度快照，不能证明精确额度；TLS诊断只保存分类，不能证明具体内层异常。
- 新回归对0.67.3源码有8项失败；修复后定向67/67，全量Release2243/2243。额度回归首轮有一个测试断言误以为trace_id为JSON字段，已按产品既有message追加追溯码的格式修正并通过全量。
- 未运行安装器、未修改真实配置或数据库、未调用真实模型上游。安装器与main集成结果在完成后记入本版交付记录。
- 隔离完整解决方案Release构建0错误，仅既有WMC1506；版本门禁0.67.4 / 0.67.4.0通过。
- 修复提交`d3bce9e`已快进合入main；主目录复验Release2243/2243、完整解决方案构建0错误和版本门禁通过。双架构安装器已生成并通过门禁，详见本节交付记录。

- 双架构自包含安装器均通过版本、运行时、XBF/PRI、资源和PE架构门禁，FileVersion为0.67.4.0；仅构建，未安装或运行。
- x64：artifacts/LLMGateway-Setup-0.67.4-x64.exe，66638201字节，SHA-256 `3518535D9AD745AE97942A65F139CE3AF2B2D68C4987574A2E85AD872ED5E9C5`。
- arm64：artifacts/LLMGateway-Setup-0.67.4-arm64.exe，61842283字节，SHA-256 `5E26B69FEDDFFC66BE819A8D5AD8B675D26329BF8BB4807AB5F601AC995AD188`。
- 哈希清单：artifacts/LLMGateway-Setup-0.67.4-SHA256SUMS.txt；上一版本保留0.67.3。x64构建的一个分析器临时目录因文件占用未自动清理，已保留；不影响安装器验证。

## 2026-10-31 当前交接：0.67.3 长任务续压与 TLS 恢复（待交付）

### 工作区状态

- 项目目录：`E:\07Code\LLM gateway`
- 分支：`codex/checkpoint-tls-recovery-0673`
- 基线：`main@37a6ee9`（`docs(release): finalize 0.67.2 delivery`）
- 当前版本源已提升为 `0.67.3` / `0.67.3.0`。
- 修复提交 `c92932a` 已快进合入 `main`；交付文档提交为 `19bd301`，均已推送 `origin/main`。
- 当前现场安装仍是 `D:\LLM Gateway\LLMGateway` 的 `0.67.2.0`，未部署本分支。

### 现场错误与证据

- `GW-55245af9a46c4865995609f7efed7012`：诊断记录为 `upstream_request_failed`，上游状态 0、耗时约 3502 ms、唯一传输尝试分类 `SecureConnectionError`。请求未取得 HTTP 响应，不能从脱敏诊断进一步区分证书、握手或连接重置；按代码现场判断是 TLS 握手期间的瞬时网络故障。
- `GW-ca7d17eddc624db4ac95d9096c40eb50`：上游已返回 HTTP 200、耗时约 49337 ms，随后网关在本地合并/编码检查点时失败，最终改写为 502 `compaction_summary_unavailable`。诊断未保存正文，因此不能证明具体是哪一条事实；代码证据覆盖已持久化长用户原文再次压缩，以及模型报告超长事实两种路径。
- 两个追溯码对应的诊断文件位于 `C:\Users\WindZero\AppData\Local\LLMGateway\diagnostics\`。诊断不保存请求正文、密钥、Token 或原始异常消息。

### 已完成实现

- `src/LLMGateway.Core/CodexCompactionText.cs`
  - 模型生成的普通事实与 `lgw2` 摘要仍限制为每条 4096 字符，角色和状态限制为 32 字符。
  - 最近四条真实 wire user 消息仍逐字保存，不裁剪。
  - 受控合并通过 `TryMergeAndEncode` 原子生成 `lgw3`，只有该格式允许已持久化的 `user/verbatim` 长原文在整份 128 KiB 检查点上限内继续续压；普通 `Encode` 不接受超长事实。
  - 模型自行填写 `user/verbatim` 但不在可信集合中的超长 `recent_context` 仍被拒绝。
  - `TryDecodeMergedCheckpoint` 只接受 `lgw3`；V2/V3 replay marker 重复、混用或不成对时拒绝。V3 replay 文本不会重新进入真实 wire 用户消息集合。
- `src/LLMGateway.Server/CodexCompactionRelay.cs`、`src/LLMGateway.Server/CodexCompaction.cs`
  - relay 通过原子合并编码入口生成检查点；最近用户消息提取同时排除 V2 与 V3 replay 文本。
- `src/LLMGateway.Providers/CommandCodeRequestPolicy.cs`
  - 仅对请求头返回前的 `SecureConnectionError`，且内层存在 `ConnectionReset`、`ConnectionAborted`、`TimedOut`、`NetworkReset` 或 `TryAgain` 套接字证据时，允许第一次恢复发送。
  - 证书/认证失败、取消、已取得 HTTP 状态、返回头后的正文失败、非 CommandCode 或关闭重试的请求均不重试；沿用现有总发送预算，最多再发一次。
- 测试：
  - `tests/LLMGateway.Tests/CodexCompactionTests.cs` 新增长用户原文首次写入、后续续压、伪造超长 recent context、V2/V3 混杂 marker 与 V3 来源隔离回归。
  - `tests/LLMGateway.Tests/CommandCodeTransportRecoveryTests.cs` 新增 TLS 搭手重置首次失败后成功、连续失败停在两次、无套接字证据不重试等回归。
- 文档与版本：
  - 已修改 `Directory.Build.props`、两个 App manifest、`CHANGELOG.md`、`README.md`、`AGENTS.md` 和 `docs/research/codex-portable-checkpoints-2026-10-30.md`。
  - `README.md` 已按计划写入 0.67.3 安装器路径，但安装器尚未实际生成；若最终不生成安装器，需要回退该段或保持明确未交付状态。
  - `HANDOFF.md` 已更新本次分支的现场证据、改动边界、验证结果、继续步骤与剩余风险。

### 已完成的验证

- 定向回归：`57/57` 通过（`CodexCompactionTests` + `CommandCodeTransportRecoveryTests`）。
- Release 全量：`2238/2238` 通过，0 失败、0 跳过；仅有测试文件既有的 3 条 `CS8602` 警告。
- 完整解决方案 Release 构建：成功，`0` 错误，仅既有 `WMC1506` 与 3 条测试 `CS8602` 警告。
- 版本门禁：`eng\Validate-Project.ps1` 通过 `0.67.3 / 0.67.3.0`。
- 上述验证均使用本地测试、模拟传输和临时数据，未调用真实模型上游，未安装或运行安装器。
- 独立审查发现的“模型可凭标签获得长文本额度”“merged 解码器接受 V2”“replay marker 非配对”均已修复并由新增回归覆盖。
- 主目录 `main` 复验 Release 全量 2238/2238、完整构建 0 错误、版本门禁 0.67.3 / 0.67.3.0。
- x64 安装器 `artifacts/LLMGateway-Setup-0.67.3-x64.exe`，66603685 字节，SHA-256 `C04ACFA3F67E1FE4DC0F9CE29196EA8E24EA6A0773D857CA56959AAF92C03FA4`；ARM64 安装器 `artifacts/LLMGateway-Setup-0.67.3-arm64.exe`，61851802 字节，SHA-256 `063C475F42F4F800034657740E08A2C08D031F1FF4BAFBCE1CC1217B9AE0B3DA`。两份 FileVersion 均为 0.67.3.0，仅构建，未安装或运行。

### 必须继续完成

1. 在 `codex/checkpoint-tls-recovery-0673` 复跑最终定向回归：

   ```powershell
   dotnet test tests\LLMGateway.Tests\LLMGateway.Tests.csproj -c Release --no-restore --filter "FullyQualifiedName~CodexCompactionTests|FullyQualifiedName~CommandCodeTransportRecoveryTests" --logger "console;verbosity=minimal"
   ```

2. 复核 `git diff --check` 与只包含以下任务文件的 diff，确认无密钥、Token、用户数据库或无关修改：
   `AGENTS.md`、`CHANGELOG.md`、`Directory.Build.props`、`README.md`、`docs/research/codex-portable-checkpoints-2026-10-30.md`、两个 App manifest、`CodexCompactionText.cs`、`CommandCodeRequestPolicy.cs`、`CodexCompactionRelay.cs`、`CodexCompaction.cs`、两个测试文件。
3. 提交并推送上述交付文档；推送后核对本地与 `origin/main` SHA。
4. 按仓库规则只保留当前与上一版本安装器，不删除来源不确定的文件。

### 风险与未验收项

- 现场诊断不保存正文，因此无法证明 `GW-ca7d...` 精确命中的是“历史长用户原文”还是“模型自行报告的超长事实”；当前修复是有代码证据的最小边界修复。
- 真实 CommandCode TLS 故障不可在本地稳定复现；测试仅证明分类、重试次数和请求头前边界，部署后仍需观察新的追溯码与 `SecureConnectionError` 是否下降。
- 未对真实长任务重新压缩、真实上游调用、安装器安装或现场程序重启做验收。
- 源码、交付文档与安装器均已完成；最终交接提交推送后须核对本地与 `origin/main` SHA。

更新时间：2026-10-29
项目目录：E:\07Code\LLM gateway
当前源码版本：**v0.63.6**（版本源：Directory.Build.props）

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

## v0.63.6 Codex 自动标题原生路由与流式兼容（2026-10-29）

- 两条独立断点共同导致现场失败。第一，当前 Codex 自动标题使用隐藏模型 `gpt-5.6-luna`；0.61.5 曾实现的隐式第一方路由提交 `fe5dd14` 未进入当前 `main`，0.63.5 在目录找不到公开映射时直接返回 404，标题响应从未进入 `G:` 改写。第二，真实流可在 `response.output_item.done` 给出完整标题、终结 `response.output` 为空，旧改写器要求两处都存在且一致，因此即使路由成功也会 fail-open 原样透传。
- 隐式标题路由只在正文或请求头明确为 `thread_title`、模型精确匹配 `gpt-5.6-luna` 且没有显式公开映射时启用；只选择启用、有效、凭据或刷新材料存在的唯一 Codex OAuth provider，并通过仓库既有 provider 固定账号解析发送。显式映射优先，普通请求仍为 404，合成模型不进入公开目录。多候选择 409，认证身份不符 403，账号或凭据不可用 503。
- 标题响应以成功终结后的唯一 complete assistant 消息为来源。终结快照存在标题时校验一致，冲突则 fail-open；空终结输出允许完成项单独提供标题。SSE 按 `item_id`、`output_index` 与 `content_index` 改写目标 delta / text done / content part done / output item done / terminal，只重序列化被修改 block，完整保留其他 `id`、`retry`、注释、空行、CRLF 和 `[DONE]`。重复标题 delta 后续置为空字符串。
- 请求识别兼容正文和 `x-codex-turn-metadata` 请求头，有效 `thread_source` 冲突时拒绝。诊断记录开关快照、识别来源状态和白名单结果码，不保存用户提示、标题正文或完整响应。无数据库迁移、无配置格式变化。
- 现场 0.63.2 的 `Codex.PortableContextEnabled` 与 `Codex.SessionTitlePrefixEnabled` 均为 `true`。使用当前 Codex CLI 0.165.0-alpha.1.2、临时 profile 和本机模拟上游验证标题请求同时在正文与请求头携带 `thread_source=thread_title`，因此仅读正文不是本机实测根因。
- 验证：标题与路由定向 34/34；隔离工作树与主目录 `main` 的 Release 全量均为 2143/2143；完整解决方案 Release 构建 0 错误，仅既有 WMC1506 和测试 CS8602；版本门禁 0.63.6 / 0.63.6.0、标题源码与产物门禁通过。
- 修复提交 `e812366` 已快进合入 `main`。双架构自包含安装器均通过运行时、XBF/PRI、资源和 PE 架构门禁，FileVersion 均为 `0.63.6.0`，仅构建、未安装或运行。x64：`artifacts/LLMGateway-Setup-0.63.6-x64.exe`，82826184 字节，SHA-256 `DBE324C984F5AC5B3BCB336BF01574F80643156B84116EB353FA92EBA342F515`；ARM64：`artifacts/LLMGateway-Setup-0.63.6-arm64.exe`，77931322 字节，SHA-256 `1ABE8971EF63CA32938CAFD719D3BA1ABF34F1B031631E50302F39C42B93FD28`。哈希清单为 `artifacts/LLMGateway-Setup-0.63.6-SHA256SUMS.txt`。
- `GW-c780db10dbbe4c21852ba3b4653a6895`、`GW-20d441675ce9471caa6d0938a1b12d7d`、`GW-319b71eca1674aee8f000b5aaed1569a` 是本次评审子代理触发的既有密文代理恢复 409，不属于标题改写失败；标题调查未保存正文或密文。

## 当前修复范围（v0.63.0 Codex Computer Use）

- `/v1/models/codex` 根据工具调用能力输出 `node_repl_disabled`；竞争池沿用有效成员的能力交集。扩展模型合并时只采用显式布尔声明，旧目录缺失/损坏声明继续禁用；原生模型策略与模板 `node_repl_auto_review_required` 保留。
- Responses 工具结果中的 `input_image` 转换为关联调用 ID 的图片观察消息，在并行工具结果收齐后发送。文本结果保持工具角色，便携快照保存原始语义，图片不会回写为合成用户历史。直连 Responses 的视觉门禁检查实际 prepared input，覆盖跨路由重放与工具输出。
- MSIX CLI 定位只查当前 Windows 用户已注册的官方包；显式环境变量与既有 hash CLI 保持优先，注册结果不明确时回退 PATH。真实链接代码已返回当前安装包内 `codex.exe`。
- 新增 `eng/Validate-CodexComputerUse.mjs` 和独立 WinForms fixture。真实 CLI 0.164.0-alpha.11.1 的四组本地 MCP 图片回传通过；普通模拟 MCP 不执行桌面插件模型门禁，不能把这个探针当作门禁解除的实测。真实 `@oai/sky` 已完成随机码截图、输入、点击与结果文件闭环。
- 竞争池截图集成测试额外暴露 `cached_tokens=null` 导致克隆失败；适配器跳过未知缓存计数，保留实际 token 总数，不虚构零命中。
- 无数据库迁移、不修改用户审批配置。现场安装、真实用户目录同步与第三方模型桌面端到端调用待部署验收。发布证据见 CHANGELOG。
- 代码提交 `aa0fe10` 已快进合入 `main`；主目录完整 Release 复验 2018/2018、解决方案构建 0 错误，仅既有 WMC1506；0.63.0 / 0.63.0.0 版本门禁通过。
- 双架构自包含安装器通过版本、运行时、XBF/PRI、资源与 PE 架构门禁，FileVersion 均为 0.63.0.0。x64：`artifacts/LLMGateway-Setup-0.63.0-x64.exe`，82737604 字节，SHA-256 `DF31324BB387781291DB442A5263B0107EE6B4A5F83D20B5CD37C6FA167339BA`；ARM64：`artifacts/LLMGateway-Setup-0.63.0-arm64.exe`，77849993 字节，SHA-256 `23D4AD3E4064984FE2CE5D05364A2ED58CAC6188433575A5B6704BFD6C196469`。仅构建、未安装或运行；清单为 `artifacts/LLMGateway-Setup-0.63.0-SHA256SUMS.txt`。

## 历史修复范围（v0.62.2 Responses 代理消息重放）

- 两条现场 409 均由 `agent_message` 在 Responses 准备阶段被旧白名单拒绝。第一方 Codex 现在在同来源路由保留原生代理消息并继续 `previous_response_id`；第三方 Responses / Chat 路由将明文代理消息转换为保留 author / recipient 的普通用户消息。
- 含 `encrypted_content` 的代理消息仅可在来源路由恢复。便携快照只保存有界阻断标记与身份指纹，跨路由返回 `opaque_agent_message_not_portable`；绝不持久化密文或把可见消息头当成完整任务。
- 便携快照存储修复：保留原始 parent 边，按响应链追加当前轮，而不是从已展开 JSON 重复建立根节点。链长、单条与总量预算均重新生效；事故中的 41 项历史与父代理失败回执重发有回归。
- 状态码与诊断收敛：格式损坏返回 400，不可移植返回 409；诊断保存结构化参数与已知项类型，不再用当前请求索引猜历史位置；日志解析失败不影响原响应。
- 验证：定向 122/122；工作树完整 Release 1983/1983。主目录首轮出现一次 SQLite 已释放对象异常，定向与 SenseNova 整组复跑通过后全量 1983/1983。完整解决方案 Release 构建 0 错误，仅既有 WMC1506；版本门禁与双架构安装器门禁通过。无数据库迁移或配置格式变化。未调用真实模型、未安装或重启现场网关。

## 当前提交范围（v0.60.0 主目录既有修改整合）

- 按用户明确要求，整合 `codex/sidebar-files` 主目录中已经完成的暂存与未暂存修改：CommandCode / DeepSeek 请求兼容、Codex 会话标题标记、连接设置面板与统一上下文声明、子代理默认值状态修复及相关回归。
- 提交前复核修正 CommandCode 重试入口的别名判定：与请求策略复用同一精确模型匹配，支持无前缀别名，拒绝前后缀相似模型；补充实际发送重试回归。
- 本次只提交和推送源码，不安装或覆盖现场程序，不重建安装器。下方旧安装器哈希是此前构建记录，不代表包含本次提交前的小修正。
- 审批内部模型路由和目录生效诊断的新方案仍保留在独立 `codex/approval-context-fix` 工作树，尚未完成、验证或提交，不属于本次整合。
- 当前分支的源码版本保持既有 `0.60.0`；其他分支及现场较新版本不回退。本次验证结果见 CHANGELOG 的主目录整合记录。

## 历史交付状态（v0.56.9 项目审查五项修复）

- Codex Token 认证改为可信本机凭据 / 已登记 OAuth access token 的精确匹配，仅回环可用并拒绝过期；路由只读取已认证身份。保留原开关和 Local API Key，不修改真实凭据，不自动刷新或联网验证。仅系统凭据库存储且没有本地 auth.json 时，需要已登记 OAuth 凭据或 Local API Key。
- 普通 Chat→Responses 缺少可信 finish 时输出失败并记账 502；尾随 usage 纳入最终事件，直连、竞争池及 Anthropic/Gemini 桥接接入，保留 incomplete 与完成后尾部断连兼容。竞争池快照包含最终用量。
- 文件页解释器脚本禁止系统关联直接打开，保留预览；磁盘根路径保留根分隔符，不再按驱动器当前目录解析。
- 验证：新增 35 项回归，全量 1503/1503 通过；涵盖隔离 HTTP、凭据轮换、开关和 Anthropic 边界、截断与尾随用量、竞争池捕获、脚本菜单和根目录路径。无数据库迁移，无配置格式变化。
- Release 全解决方案构建 0 错误，仅既有 WMC1506；测试编译保留既有 CS8602。x64 / ARM64 自包含发布及版本、运行时、XBF/PRI、PE 架构门禁通过；项目版本门禁为 0.56.9 / 0.56.9.0。
- 安装器：`artifacts/LLMGateway-Setup-0.56.9-x64.exe`（82,046,799 字节，SHA-256 `45AA69243F169CEE8346127018890AA1E6432F487580C3253B81A0647F81E30B`）与 `artifacts/LLMGateway-Setup-0.56.9-arm64.exe`（77,284,464 字节，SHA-256 `4A98D2262B1D8E241FCA89DFE436CF72B4922332BBA8827F17C6AAC663291751`）；两包 FileVersion 均为 0.56.9.0，仅构建、未安装、未运行。
- 真实用户配置与已有安装保持不动；真实上游、安装版 WinUI 点击与脚本关联行为未验收。

## 历史交付状态（v0.56.8 安装包简体中文与默认启动选项）

- x64 / ARM64 Inno Setup 安装器使用仓库内 `installer\ChineseSimplified.isl`（Inno Setup 6.5.0+，简体中文 `$0804` / 936）；MIT 许可证与固定来源分别保存在 `installer\ChineseSimplified.LICENSE.txt`、`installer\ChineseSimplified.SOURCE.md`。后续构建不再依赖 Inno Setup 的 `Languages` 目录。
- `installer\LLMGateway.iss` 安装完成页增加 `[Run] Filename: "{app}\LLMGateway.exe"; Description: "启动 Gateway"`，默认勾选；`postinstall skipifsilent` 保证静默安装不启动。
- `eng\Build-Installer.ps1` 强制检查语言文件、许可证、唯一简体中文语言定义和启动项 `[Run]`；额外英文语言会阻断安装包构建。
- 验证：全量测试 1468/1468；x64 / ARM64 自包含发布与版本、XBF/PRI、运行时、PE 架构门禁通过；最小 Inno 编译通过；独立 AppId 临时包静默安装成功且未启动；反例门禁通过。真实安装向导中文截图与完成页默认勾选点击未验收（当前会话 Computer Use 不可用）。
- 安装器：`artifacts/LLMGateway-Setup-0.56.8-x64.exe`（82,032,958 字节，SHA-256 `63350C1FD57B94035A1F42CDF2B99EC55855075EF4441F3CBAB651BE4339070D`）与 `artifacts/LLMGateway-Setup-0.56.8-arm64.exe`（77,231,787 字节，SHA-256 `945A67180A9C4722A5A23AF8A89A9626946B5B5EF1B88B5CB036BFECF58E7EFF`）；FileVersion 均为 `0.56.8.0`，仅构建，未安装到真实目录、未运行。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。安装包默认安装目录保持原 `{localappdata}\Programs\LLMGateway`；现有 `D:\LLM Gateway\LLMGateway` 0.56.7 安装未替换。

## 历史交付状态（v0.56.7 灵感富文本复制附件名污染修复）

- 修复复制带附图的灵感时，部分粘贴目标把 HTML 图片的 `alt` 文件名拼入正文，出现多余“灵感图片.png”。`InspirationClipboardHtml.CreateDocument` 使用空 `alt`，附件名不再进入可提取正文；Base64 内嵌图片、纯文本、RTF 与复制后在审状态保持不变。
- 新增 `Clipboard_html_omits_generated_attachment_name_from_text_payload`，并加强多附件 HTML 回归，明确验证 `灵感图片.png` 等文件名不进入剪贴板 HTML。无数据库迁移、无配置格式变化、无请求路由与计费改动。
- 现场跟进发现空 `alt` 仍可能被扁平化为 `image`；HTML 富文本改为无 `<img>` 的备用 `data-image-src` 标记，不产生可见或可提取的图片占位词。RTF 仍承载真实内嵌图片，纯文本保持不变。
- 验证：定向 `InspirationContentTests` 37/37；全量 1468/1468；Release App / 嵌入式 Server 构建 0 错误（仅既有 WMC1506）；版本与环境门禁通过。真实粘贴目标与已安装桌面验收待完成。
- 安装器：`artifacts/LLMGateway-Setup-0.56.7-x64.exe`（82,027,606 字节，SHA-256 `884382E4B376FC4B7B6B3F1E9D20303E97F4546328A8C55CC078617BC5131259`）与 `artifacts/LLMGateway-Setup-0.56.7-arm64.exe`（77,224,142 字节，SHA-256 `1A23BD9A3828891EA13BAFCC12CD9F1E60462A54660FF84D55BDD6A1AC25E614`）；两包均通过版本、运行时、资源与 PE 架构门禁，仅构建，未安装、未运行。

## 当前交付状态（v0.56.6 Codex 缓存保真与统计修复）

- 完整历史的第一方 / 原生 Responses 请求保留同授权分区、同实际路由验证过的 reasoning；portable 快照仍不含原生 opaque 状态。旧状态过期 / 淘汰时只移除无法验证的部分，不阻止新轮次重新预热。流式终结时即时保存来源信息，压缩保存重写后的 checkpoint。
- CodexSessionAffinity 统一读取当前 CLI 的 session-id、thread-id、client_metadata 和 cache key，贯通直连、适配、竞争池与重试。不要重新引入每轮随机 session 或按 request-id 作为会话标识。
- 缓存参数在 Responses↔Chat 中按共有语义往返；Responses-only 预热 / 请求级 12h→Chat 等无等义映射仍拒绝，内容断点可保留 12h。原生 Anthropic Responses 适配启用 ephemeral 缓存；服务端 Chat 适配在可识别稳定会话（含 cache key 回退）时启用同一默认策略，纯协议转换仍为显式启用。显式 5m / 1h 由原生 cache_control 指定，OpenAI key 不发送到 Anthropic。
- usage API 新增配对样本 / 输入覆盖率字段；旧汇总 Token 总量不变，命中率按配对样本计算。无数据库迁移，无历史记录回写；不要把未知缓存填 0。
- 验证：新增 28 项回归，全量 1467/1467；真实 CLI 0.163.0-alpha.11.1 的两个用户轮次已在独立 CODEX_HOME / 本地模拟端点通过，reasoning 保留 1→1、语义一致、session/key 稳定。Release App 与嵌入式 Server 0 错误、版本门禁通过；完整审查与合成证据位于 artifacts/cache-audit-20261022（Git 忽略）。没有发送真实上游模型请求，没有更新已安装网关，实际缓存 / 额度 A/B 与桌面现场验收仍待进行。
- 安装器：`artifacts/LLMGateway-Setup-0.56.6-x64.exe`（82033269 字节，SHA-256 `86F15AB3B7E399CC3F93C2DD58C55D1144EFCFF54C6D3E0BE886AC6AE0C7077B`）；`artifacts/LLMGateway-Setup-0.56.6-arm64.exe`（77267419 字节，SHA-256 `5F9C0B1D78DC597369CCB25AA85964653DE5F338B82979B5D2135E57894B5EC7`）；仅构建，两包均通过版本、运行时、资源与 PE 架构门禁；未运行、未安装。
- 竞争池继续采用 Chat 中间态，分别在实际候选上缓存；不承诺跨模型共享 KV 缓存或等同于第一方原生 Responses 的全部状态能力。不同提供商无法等义映射的协议参数仍明确拒绝。

## 历史交付状态（v0.56.5 Codex 子代理竞争池模型解析修复）

- 修复竞争池映射模型作为 Codex 子代理时报 `Unknown model 'Flash'`：目录端点与子代理选择器复用 `CodexModelIdAlias.ToCatalogSlug`，统一使用持久化映射 ID 对应的 `llmgw_id_*`。
- 连接和同步目录时，将完整且由网关管理的旧子代理公开名称 / 编码别名迁移为目录中的实际 slug；精确 slug 优先、歧义或缺失映射不猜测，跟随主代理、手动编辑和未接管设置保持不动。保留推理档位、原值与恢复锚点。
- 应用指定子代理模型前校验网关已连接且模型存在于本地目录，避免断开连接或目录过期时写入无法解析的模型；跟随主代理仍可独立应用。
- 验证：新增 10 项回归，全量 1439/1439 通过；Release App 与嵌入式 Server 构建 0 错误（仅既有 WMC1506 警告）。覆盖真实集成管理器的临时配置写入、刷新迁移、缺失模型拒写与精确恢复，以及 HTTP 目录与网关路由一致性。
- CLI 验证：真实 `codex-cli 0.163.0-alpha.11.1` 在独立 `CODEX_HOME` 中成功加载合并目录，迁移后的子代理 ID 与 CLI 解析出的 slug 精确一致；未调用真实上游。
- 安装器：`artifacts/LLMGateway-Setup-0.56.5-x64.exe`（82021352 字节，SHA-256 `B7B02F6410650D997424730B3CC6505134DF1FE4D03D4B0465D6F88631544543`）；`artifacts/LLMGateway-Setup-0.56.5-arm64.exe`（77242017 字节，SHA-256 `2074DF530D81EF3A9AD12AB6DCFB31D59DF79B5BE7430B679509FC03C34876D3`）；仅构建，未安装、未运行；两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无请求路由与计费变化。现场旧设置与目录缺失已只读确认；真实用户配置未修改，安装后需连接 / 同步并重启 Codex 验收子代理启动。

## 历史交付状态（v0.56.4 修复 Codex 竞争池流式中断与终结帧交付）

- 修复在 Codex 中使用竞争池映射模型时，文字或工具调用看似已完整输出后频繁报错 `stream disconnected before completion: stream closed before response.completed`：
  - 终结判定与管道排空：`RewriteSseFrame` 增强对紧凑前缀 `data:` 与标准 `data: ` 的兼容，精准识别 `[DONE]`、`choices[].finish_reason` 以及 Responses 协议的 `response.completed` / `response.done` / `response.failed` / `response.incomplete`。在终结帧已输出并冲刷（`HasDeliveredTerminal`）后，若上游连接中断或关闭抛错，`ProduceAsync` 正常完成 PipeWriter（`CompleteAsync(null)`）并不向外抛出异常，下游消费者能完整排空已缓冲的终结帧与响应内容；
  - 流循环即时收尾与状态保护：在 `RaceExecutionService.CopyWinningStreamAsync` 中转发并冲刷终结事件（`@event.IsDone` 或 `response.completed` 等）后即刻安全跳出（`break`），不再盲目阻塞等待上游 EOF 导致超时或捕获套接字关闭异常；标记 `outputSucceeded = true`，防止在流式已成功交付后清理落选/赢家候选通道时的异常将正常响应篡改标记为 502 `incomplete_response`；
  - 会话快照即时持久化：`RaceResponsesRelay.ChatToResponsesStream` 监听终结事件，在收到 `response.completed` 时立即触发 `OnCompleted` 持久化快照到 `ResponsesConversationReplayStore`，避免下游紧随其后的下一步工具调用或连续请求因竞争池清理尚未退出而查询不到上下文。
- 验证：定向竞争池与中继测试 38/38 全部通过（新增 `RaceCandidateTransportTests.Streaming_candidate_drains_terminal_event_when_producer_fails_after_terminal`、`Streaming_candidate_handles_compact_data_prefix_without_space`，以及 `RaceResponsesRelayTests.Streaming_saves_replay_snapshot_immediately_upon_completed_event`，并覆盖 `ResponsesChatCompletionStreamAdapterTests` 信任终结模式）；沙箱外全量测试 1429/1429 全部通过；`eng/Validate-Project.ps1` 门禁通过；App 与 Server Release 构建 0 错误（仅既有 WMC1506 警告）。
- 安装器：`artifacts/LLMGateway-Setup-0.56.4-x64.exe`（82,018,085 字节，SHA-256 `B08B821DBD83A6F1F2166BEE177597071D711B5FF9611272EA1115CF30B03856`）与 `artifacts/LLMGateway-Setup-0.56.4-arm64.exe`（77,217,779 字节，SHA-256 `1089084E06B1ABE7EBC6AEBD7034D1B524211D984E1B64E49A2A18635E5C30F4`）；仅构建，未安装或运行。两包均通过版本、运行时、资源与 PE 架构门禁。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。

## 历史交付状态（v0.56.3 内置 Gemini OAuth 命名与灵感底栏文案）

- 内置供应商 `Antigravity OAuth` 的用户可见名称统一改为 `Gemini OAuth`：供应商卡片、详情页地址说明、登录说明、连接测试、模型目录错误提示与侧边栏额度卡片全部使用新名称。
- 启动初始化会针对数据库 ID `provider-builtin-antigravity-oauth`、`Kind = AntigravityOAuth` 且名称恰为旧名 `Antigravity OAuth` 的记录做原地改名；用户自行改过的名称、其他同类供应商、OAuth 账号、模型和路由都不受影响。`ProviderKind.AntigravityOAuth` 和 `/admin/oauth/antigravity/*` 继续作为稳定的代码与协议标识。
- 灵感页底栏文案改为“评审”“归档”，开关状态、评审队列、合并与归档行为不变。
- 验证：定向 `SqliteGatewayConfigurationRepositoryTests` 12/12；沙箱外全量 1424/1424；`LLMGateway.App` Release 编译 0 错误（仅既有 WMC1506 警告）；版本门禁 0.56.3 / 0.56.3.0 通过。安装器 `artifacts/LLMGateway-Setup-0.56.3-x64.exe`（82,019,852 字节，SHA-256 `A694D2C40CD803157885BDD3BA9985A8F7B154967987AB1825948CDE3570DFED`）与 `artifacts/LLMGateway-Setup-0.56.3-arm64.exe`（77,240,963 字节，SHA-256 `278EA464234F498B77E647B95DAA0878F0ABBDE8A7EB38CDAA7EF1D3291B2FBB`）；仅构建，未安装或运行。
- 无数据库迁移、无配置格式变化、无请求路由与计费改动。真实安装版桌面点击验收待安装后进行。

## 历史交付状态（v0.56.2 文件分类图标与文件树右键菜单）

- 文件树图标按文件类型区分：新增纯逻辑分类器 `ProjectFileVisuals`，覆盖目录、Markdown、纯文本、源代码、配置、脚本、图片、PDF、Office 文档、表格、演示文稿、压缩包、字体、可执行/二进制、未知、链接、不可访问、显示更多共 18 类；`ProjectFileNode.Glyph` 改为委托该分类器。
- 字形经实测选定：18 个码位在 `Segoe Fluent Icons` 与 `Segoe MDL2 Assets` 中均存在且两两不同；`U+E7C3` 与 `U+E8A5` 同形，故 Markdown 用 `U+E8A1`、纯文本用 `U+E8A5`；不显式设置 `FontIcon.FontFamily`，避免 Windows 10 1809 上因缺 Fluent 字体显示为方框。
- 新增文件树右键菜单（只读，不含删除/改名/移动）：目录节点为展开/折叠/在资源管理器中打开/复制完整路径/复制相对路径/刷新此目录；文件节点为打开/预览/定位/复制完整路径/复制相对路径/文件信息；链接仅可复制相对路径；不可访问节点禁用并显示原因；显示更多等价于点击。禁用项均配 Tooltip。
- 命中方式：`FileTree.ContextRequested` 从 `OriginalSource` 沿可视树上溯找到 `TreeViewItem`，经 `NodeFromContainer` 取节点后按类型构建 `MenuFlyout`；找不到节点即静默不弹，避免未处理异常。
- 安全边界：所有打开/定位/预览命令点击时以 `ProjectFileEntry` 快照重新经 `ProjectFileAccessPolicy.ResolveForRead` 校验，不缓存节点引用或旧路径；抽出统一助手后预览页三个按钮复用同一实现，同时修掉复制路径未走访问策略的既有不一致。
- 验证：全量测试 1422/1422 通过（新增 68 项：`ProjectFileVisualsTests` 46 项与 `ProjectFileContextMenuTests` 22 项）；Release 编译 0 错误（仅既有 WMC1506 警告）。独立 WinUI 验证窗口用 26 个真实多类型文件确认逐类图标正确且互不相同；真实右键验证了目录菜单、脚本菜单禁用态、纯文本菜单可用态、“文件信息”对话框与“展开”命令，全程无未处理异常。
- 安装器：`artifacts/LLMGateway-Setup-0.56.2-x64.exe`（82,035,193 字节，SHA-256 `5E0071B727315FA9F267F1C7DA87A4AD13A7F1B9F4D78B9B0BFFB7EB02B23DDB`）与 `artifacts/LLMGateway-Setup-0.56.2-arm64.exe`（77,189,520 字节，SHA-256 `054EEF168D17C7E895E5F55E496109B7C83B643928AB9BD951980BA29BBFA7AD`）；仅构建，未运行或安装。两包均通过版本、运行时、资源与 PE 架构门禁。
- 未验证：真实安装版 0.56.2 的桌面点击；320 DIP 窄窗口、多 DPI、大目录与图片解码现场表现沿用既有未验证项。安装器生成不代表已安装或已验收。

## 当前交付状态（v0.56.1 侧边栏文件页闪退修复）

- 修复点击侧边栏“文件”标签立即闪退：`SidebarFilesPage.xaml` 的 `TreeView.ItemTemplate` 曾把模板数据类型声明为 `local:ProjectFileNode`，而文件树采用 `RootNodes` 模式，WinUI 传入模板的是 `TreeViewNode`；生成的 x:Bind 代码在 `ProcessBindings` 中直接执行 `IInspectable → ProjectFileNode` 强转，抛出未处理的 `InvalidCastException`，进程退出。现场日志 `%TEMP%\LLMGateway-app.log` 在 2026-10-18T04:50:51 记录到该栈。
- 修复方式：模板 `x:DataType` 改为 `TreeViewNode`，绑定改为 `((local:ProjectFileNode)Content).AccessibleName / Glyph / Name`；文件模型仍在 `TreeViewNode.Content`，节点创建、展开加载与预览逻辑不变。无控件或状态新增。
- 验证：沙箱外全量测试 1354/1354 通过；`LLMGateway.App` Release 编译 0 错误（仅既有 WMC1506 警告）。另用独立 WinUI 验证窗口加载同一 `SidebarFilesPage` 源码与真实项目目录，文件树渲染全部根条目、展开 `eng` 后子节点正常显示、打开 `Build-Installer.ps1` 进入只读预览并返回文件树，全程未触发未处理异常。
- 安装器：`artifacts/LLMGateway-Setup-0.56.1-x64.exe`（81,994,810 字节，SHA-256 `C7A8A4F2C3C8D48A788E12FEB21FE01CFBDED8EB421F28727876CBD4F6D782B3`）与 `artifacts/LLMGateway-Setup-0.56.1-arm64.exe`（77,190,360 字节，SHA-256 `BA4AD6291BE29057EDB3A9D68F67C1F6C3BB602FA0DF888E058441F072F39CF1`）；仅构建，未运行或安装。两包均通过版本、运行时、资源与 PE 架构门禁。
- 未验证：真实安装版 0.56.1 桌面窗口点击；320 DIP 窄窗口、多 DPI、大目录与图片解码现场表现沿用 0.56.0 未验证项。未安装前本机运行中的仍是 0.56.0。

## 当前交付状态（v0.56.0 侧边栏项目文件浏览）

- 侧边栏新增“文件”标签，与“灵感”“成本”并列；文件页绑定当前项目的 `FolderPath`，用按展开加载的文件树浏览直属条目，点击文件进入二级预览页，共享返回按钮回到文件树。
- 读取层：`LocalProjectFileSource` 后台枚举当前目录，单目录快照上限 10,000 项、首批 200 项、树节点上限 2,000；文本读取 256 KiB / 展示 65,536 字符，图片编码上限 20 MiB，不支持时回退文件信息页。
- 安全边界：`ProjectFileAccessPolicy` 拒绝绝对路径与 `..` 越界、跳过链接和重解析点；`ProjectFileShellService` 仅通过 Windows 默认应用打开安全分类，可执行文件、脚本与快捷方式只能复制路径或资源管理器定位。
- 项目一致性：项目切换、添加、解绑、删除统一经 `TrySelectProjectAsync`；灵感页的未保存内容、编辑页与合并生成保护继续生效，阻止原因在可见标签显示；设置保存失败只影响下次恢复，不回滚已切换状态。
- 验证：新增 27 项定向测试（路径策略、读取、会话、项目选择）；全量 1354/1354 通过；`LLMGateway.App` Debug / Release 编译 0 错误（仅既有 WMC1506 警告）。无数据库迁移、无请求路由与计费改动。
- 安装器：`artifacts/LLMGateway-Setup-0.56.0-x64.exe`（78.2 MiB，SHA-256 `C9D1C83630EC818D83D3CE7A03445B59E977946EB98D0C75858A4F46995CC5EB`）与 `artifacts/LLMGateway-Setup-0.56.0-arm64.exe`（73.6 MiB，SHA-256 `7ED42EA23E757562A01BB31C6B370591D3CAC8BA0F35536341914540FD632C5F`）；仅构建，未运行或安装。两包均通过版本、运行时、资源与 PE 架构门禁。
- 未验证：真实桌面窗口交互、320 DIP 窄窗口、100% / 150% / 200% DPI、大目录与图片解码现场表现。安装器生成不代表已安装或已验收。

## 当前交付状态（v0.55.6 竞争池成功调用状态与记账修复）

- 修复在 Codex 等客户端使用竞争池模型时，下游已成功接收完整输出但请求日志仍显示为“✓取消”（499）或失败：
  - 根因分析：在流式输出写入或下游接收完整终止块（如 `[DONE]`）后，下游客户端（如 Codex）可能立即主动断开连接；此前在清理落选候选任务期间，`context.RequestAborted` 会触发并将完成的请求误判为 `clientCancelled = true`，从而把成功的 200 请求篡改为 499 取消状态。
  - 修复方案：在 `RaceExecutionService` 中引入 `outputSucceeded` 交付完成标志，仅在输出尚未成功且发生主动断开时记录 `clientCancelled`；在 `CopyWinningStreamAsync` 流式复制中遇到客户端在终止块后主动断连时安全退出，杜绝流式成功交付后因下游关闭连接导致正常请求被误判为客户端中途取消。
- 验证：新增竞争池流式输出完成后客户端断开连接记账回归测试；全量 1327/1327 测试全部通过；版本门禁 0.55.6 / 0.55.6.0 通过。无数据库迁移、无配置格式变化。

## 当前交付状态（v0.55.5 灵感评审模型优先级打分体系优化）

- 优化灵感评审模型的优先级打分体系：解决因系统提示词中 P0 门槛过窄（仅限“紧急阻断、安全/数据风险或必须立即处理的问题”）导致常规重大业务/架构灵感几乎不可能被评为 P0 的问题。
- 在 InspirationReviewPromptBuilder 的提示词规范中，将分级标准调整为：
  - P0：核心主干功能、关键基石架构、紧急阻断或严重安全/数据风险；
  - P1：高影响/高价值且应优先进入近期计划的重要需求；
  - P2：有明确价值、可按正常计划实施的常规需求；
  - P3：低紧迫度、体验改善、探索性或可延后的想法。
- 引导模型综合依据灵感定位、影响范围和实际价值客观评级，使重大主线与核心基石架构需求能合理获得 P0 评分，兼顾系统阻断性缺陷评级。
- 验证：定向测试 4/4、灵感全链路 65/65；沙箱外全量回归通过；版本门禁 0.55.5 / 0.55.5.0 通过。无数据库迁移、无配置格式变化。
## 当前交付状态（v0.55.4 识图模型卡片下拉点击冒泡修复）

- 修复“模型选择器”页面中点击“识图模型”卡片的下拉菜单（`VisionModelCombo`）时，若点击位置靠右（如右侧 Padding 或 DropDownGlyph 下拉箭头）会误触发外层卡片的 `Tapped` 事件弹出“MCP 客户端配置”弹窗，从而打断下拉框展开的问题。
- 根因分析：外层卡片 `Border` 注册了 `Tapped="VisionModelCard_Tapped"`，此前依赖“内部控件不冒泡 Tapped”的假设；而在 WinUI 3 中，`ComboBox` 虽在内部处理了展开交互，但手势系统派发的 `Tapped` 路由事件在未被子元素消费（或右侧图标只读）时会沿可视树冒泡到卡片 `Border`，导致打开 MCP 模态弹窗使下拉菜单失焦关闭。
- 修复方案：
  - 在卡片处理函数 `VisionModelCard_Tapped` 中增加 `IsInsideInteractiveControl` 守卫，使用 `VisualTreeHelper` 向上回溯点击源 `e.OriginalSource`；若其祖先链中包含 `ComboBox`、`ToggleSwitch`、`ButtonBase`、`TextBox` 等交互控件，立即退出，不触发卡片动作。
  - 在 XAML 中为 `VisionModelCombo` 和 `McpEnabledSwitch` 显式添加 `Tapped="InteractiveControl_Tapped"` 并设置 `e.Handled = true`，在控件层阻断正常冒泡。
  - 提取可复用纯逻辑规则 `CardInteractiveRules`，新增单元测试覆盖常见控件类型判定与可视树祖先链检测。
- 验证：定向 19/19；沙箱外全量 1326/1326 全部通过；Release 构建 0 错误（仅既有 WMC1506 警告）；版本门禁 0.55.4 / 0.55.4.0 通过。无数据库迁移、无配置格式变化。

## 当前交付状态（v0.55.3 Codex 第一方 Fast 入口修复）

- 修复连接 Codex 后 `gpt-6.1-sol` 等第一方模型缺少模型菜单左上角 Fast/加速入口。根因：同步器优先使用 PATH 中旧版 CLI（本机 0.157.1），其 bundled catalog 无 `gpt-6.1-sol`，合并器按网关专属模型克隆并清空 `service_tiers` / `additional_speed_tiers`；桌面实际 CLI 0.162 已内置该 slug 且声明 priority/fast。
- `/v1/models/codex` 为 Codex OAuth 第一方 Fast 能力模型输出 `priority` / `fast`，显式开启 `UseFastMode` 的模型同样声明，未知及 Daybreak slug 不声明；非第一方模型保持空数组。合并器保留网关声明并去重，未声明时不继承模板。
- CLI 定位改为 `CODEX_CLI_PATH` → LocalAppData 最新 hashed CLI → PATH → 标准安装路径；不改变 Codex 请求协议、数据库 schema 或模型 Fast 开关默认值。目录声明只提供菜单入口，实际请求 tier 仍由用户选择或 `UseFastMode` 决定。
- 验证：定向 24/24；沙箱外全量 1307/1307；Release 全解构建 0 错误（仅既有 WMC1506 与测试 CS8602 警告）；版本门禁 0.55.3 / 0.55.3.0 通过。x64 / ARM64 安装器均通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.55.3-x64.exe`（SHA-256 `0998B79EE2E9AD52DBA27D321DD1C79308E7A2DBD22BEBBDB7C4B2C806B89853`）与 `artifacts/LLMGateway-Setup-0.55.3-arm64.exe`（SHA-256 `13F5120649C1B21900A566489886E10013574ABA73A44E98D6DCA93EA7E11C3A`）；仅构建，未安装，真实 WinUI 模型菜单需在安装本版并重启 Codex 后验收。

## 当前交付状态（v0.55.2 供应商详情“获取模型”闪退修复）

- 修复供应商详情页点击“获取模型 / 添加模型”后闪退：模型导入对话框的 `FetchIntoListAsync` 在 CommandCode 目录分支使用 `.ConfigureAwait(false)`，续体被调度到线程池后继续写 UI（`modelList.Items.Add`、`statusText.Text`、`finally` 中的 `recoverButton.Visibility`），触发 `COMException 0x8001010E (RPC_E_WRONG_THREAD)` 未处理异常退出。
- 现场日志 `%TEMP%\LLMGateway-app.log` 在 2026-10-15T14:33–14:35 记录三段相同崩溃栈，均指向 `UpdateRecoveryButton` → `FetchIntoListAsync`。
- 移除该分支的 `.ConfigureAwait(false)`，续体保持 UI 线程；网络请求仍走共享 `HttpClient` 异步执行，目录协议、导入去重与 OAuth 恢复流程不变。无数据库迁移、无配置格式变化。
- 审计确认其余 `ConfigureAwait(false)` 仅在数据层或不访问 XAML 的方法中；本路径是唯一在 UI 续体里访问控件的调用点。
- 验证：Release 构建 0 错误（仅既有 WMC1506 警告）；沙箱外全量 1301/1301 通过。x64 / ARM64 自包含安装器均已构建并通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.55.2-x64.exe`（SHA-256 `12481BA5CB55AC0AE116A030B1A2227D9288D565ED009001D3C3678345981510`）与 `artifacts/LLMGateway-Setup-0.55.2-arm64.exe`（SHA-256 `7142FB1F872FEDAAFA279F683DA6059DA7AB9E3014BBF5D302A32FD44FFE65EA`）；仅构建，未安装，安装版真实点击验收待完成。

## 上一版交付状态（v0.55.1 CommandCode 免费模型传输重试修复）

- 修复 CommandCode 免费模型响应头前断连（`ResponseEnded`）直接报 502：`OpenAiCompatibleUpstreamClient` 将传输重试从仅 DeepSeek-V4.1-Flash 扩展到全部 CommandCode 模型，单请求最多发送 3 次、退避 1s / 2s；已有 401/429 与瞬态 400 边界不变。
- 瞬态空 `code` 的 `invalid_request_error` 400 仍只对 `deepseek/deepseek-v4.1-flash` 重试，其他 CommandCode 模型 400 原样返回；无数据库迁移、无配置格式变化。
- 现场只读核验：`inclusionai/ling-3.1-flash:free` 已被 CommandCode 退役并返回 403；`poolside/laguna-s-2.1-free` 当时返回上游 429；`stealth/glyph-cluster:free` 与 `meta/muse-spark-1.3-contributor` 返回 200。免费模型会动态上下线，不能把历史 ID 当作永久可用。
- 验证：定向 16/16；沙箱外全量 1301/1301；Release 构建 0 错误。真实 Codex 会话与安装版仍需后续验收。

## 当前交付状态（v0.55.0 OpenAI 额度保护精细阈值）

- “连接”页 OpenAI 卡片的额度保护改为同一折叠入口：启用总开关、5 小时剩余额度阈值、周剩余额度阈值。两个窗口分别使用自己的阈值，任一有效窗口低于阈值即拦截；等于阈值放行，阈值为 `0` 时该窗口不参与保护。
- 新增 `Codex.QuotaProtection.FiveHourThresholdPercent`、`Codex.QuotaProtection.WeeklyThresholdPercent`；保留 `Codex.QuotaProtectionEnabled`。旧安装缺少新键时默认 `3% / 3%`，非法值回退默认并记录警告；三个设置原子写入并复用热重载，无数据库迁移。
- 拦截规则抽为 `CodexQuotaProtectionRules`，优先按 `WindowMinutes` 识别 300 分钟与 10080 分钟窗口；缺少分钟数的旧快照按主/次位置回退且每个位置最多消费一次。HTTP 409 自然语言响应包含实际窗口与配置阈值。
- 验证：定向 29/29；沙箱外全量 1299/1299；Release Server 与 App 构建 0 错误（仅既有 WMC1506 警告）。安装包与真实 WinUI 折叠菜单验收见本轮交付记录。
- x64 / ARM64 自包含安装器均已构建并通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.55.0-x64.exe`（SHA-256 `647385217EB40C25FA3DBEFC6EA13AE57EC819C2263D1732AA6E395A76E95091`）与 `artifacts/LLMGateway-Setup-0.55.0-arm64.exe`（SHA-256 `A2D4E62776FE6F224B268C5D82673E170EB242AEB60183D659E0DE5E5A6722BD`）；仅构建，未运行或安装，真实 WinUI 折叠菜单与保存/热重载验收仍待安装。

## 当前交付状态（v0.54.3 竞争池 Responses 记账修复）

- 修复 Responses 协议竞争池成功调用在请求日志显示 `(池名)未调用上游`：`ResponsesEndpoint` 在 race 分支转交 `RaceResponsesRelay` 后，外层 `finally` 仍按同一 `TraceIdentifier` 写入 `Attempts=[]` 的普通记录；SQLite 以 RequestId 为主键，后写空记录删除了 `RaceExecutionService` 已写入的真实 attempts。
- 现在竞争执行只在自身完成或拒绝记账后标记请求上下文；Relay 将标记传递到下游上下文，`ResponsesEndpoint` 不再重复写入。Chat Completions 与 Anthropic Messages 的 race 入口原本就由 `RaceExecutionService` 独占记账，不改变其行为；无数据库迁移。
- 新增 SQLite 覆盖语义回归、Responses 竞争池端到端 attempts 回归；沙箱外全量 1282/1282 通过，沙箱内唯一 `OAuthFlowTests` 回环监听项受 HttpListener 权限限制，需在沙箱外执行。
- x64 / ARM64 自包含安装器均已构建并通过版本、运行时、资源与 PE 架构门禁：`artifacts/LLMGateway-Setup-0.54.3-x64.exe`（SHA-256 `B4EEA845C159684476C6F7A8F662DC0F63766B7B89AF5E80E030D18C39403243`）与 `artifacts/LLMGateway-Setup-0.54.3-arm64.exe`（SHA-256 `75AEA4C248559AB393BFDA4038B36ED8E2D4A8C32AFAEA7E11354EE8444E995C`）；仅构建，未运行或安装，真实 WinUI 请求日志页面待安装后验收。

## 上一版交付状态（v0.54.1 发布包）
- 用户指定版本号提升到 0.54.1，四段版本为 0.54.1.0；功能代码沿用 v0.53.11，未改请求日志、竞争池执行或侧边栏行为。
- 全量测试 1279/1279；应用 win-x64 自包含发布与 XBF/PRI/.NET Runtime 门禁通过；`Validate-Project.ps1` 通过。编译有 1 条既有 WMC1506 与 3 条既有 CS8602 警告。
- 安装器：`artifacts/LLMGateway-Setup-0.54.1.exe`（81,889,367 字节，FileVersion 0.54.1.0，SHA-256 `4789FB55B016652192257EEC820F00DBD72533CC107A00BFDF09A662EFBC9B6E`），仅构建，未运行或安装。无数据库迁移。
- 本地回退包保留 `artifacts/LLMGateway-Setup-0.53.11.exe`（81,933,805 字节，FileVersion 0.53.11.0）；旧版 `0.53.10` 安装包已在 0.54.1 提交、推送和校验后按保留规则移除。

## 上一版交付状态（v0.53.11 竞争池调用日志标题）

- 首页最近请求与调用日志共用 `RequestLogModelText.Resolve`；竞争池标题按 `(池名)供应商/模型` 列出实际尝试，池名由公开映射的 `RacePoolId` 读取，模型标签使用当前供应商与模型目录名称。同一供应商模型重试去重，赢家、阶段、状态和轮次仍在 Tooltip。
- 没有任何已记录尝试时显示 `(池名)未调用上游`；缺少当前竞争池/供应商/模型配置时分别显示“未知竞争池 / 未知供应商 / 未知模型”。仅凭当前池成员配置不补造调用记录；无数据库迁移。
- 同版纳入 v0.53.10 侧边栏取消选择按钮状态修正与异步菜单请求代次保护。
- 验证：日志标题定向 13/13、全量 1279/1279；Release 全解构建 0 错误（1 条既有 WMC1506 与 3 条既有 CS8602 警告）；`Validate-Project.ps1` 通过。沙箱内测试宿主挂起，沙箱外全量通过。
- 真实 WinUI 桌面未安装本版验收。`artifacts/LLMGateway-Setup-0.53.11.exe` 在本轮开始前已存在（81,933,805 字节，时间为 2026-10-14），本轮未覆盖、未验证其是否由当前源码生成，也未安装。

## 上一版交付状态（v0.53.10 合并选择按钮纠正）

- 用户反馈上一版未达目标；发现进入二级页清空窗口缓存状态，返回列表误显示菜单。当前按钮直接读取页面的真实选择状态，三级行为仍按“二级页返回 > 一级灵感取消选择 > 项目菜单”排序。
- 异步项目菜单增加请求代次，进入选择、切换标签、关闭菜单后旧请求失效；显示入口同时检查状态。新增纯状态规则回归测试，不修改合并模型调用或数据库。
- 上一轮没有生成或安装 0.53.9 安装器；开始本轮时 artifacts 最新为 0.53.7。未确认用户安装版本，不将现场反馈归因于旧版本。
- 验证：Release 全解构建 0 错误、4 条既有警告；沙箱内测试宿主连接超时，沙箱外全量 1276/1276 通过（新增 16 项状态与迟到请求规则用例）。安装器版本/运行时/XBF/PRI 门禁通过。
- 安装器：`artifacts/LLMGateway-Setup-0.53.10.exe`（78.1 MiB，FileVersion 0.53.10.0，SHA-256 `E56B2F9F4E7648CE382EC874BF4ABEEE3E1B5F56E4687855A31F072F1CBC175A`），仅构建，未安装、未启动。因真实窗口验收受阻，本轮保留本地修改，未提交或推送完成版本。
- 待完成：真实 WinUI 进入/取消选择、返回结果页、标签往返、悬停与迟到菜单回调验收；本轮 computer-use 的 node_repl 不可用，不能据单元测试或编译判定用户目标已完成。

## 上一版交付状态（v0.53.9，返回恢复行为存在缺口）

- 灵感列表进入合并选择状态后，侧边栏窗口右上角按钮变为关闭图标（提示/无障碍名称“取消选择状态”），点击清空勾选并退出选择模式；退出后恢复项目菜单三态。
- `InspirationPage` 新增 `MergeSelectionStateChanged` / `IsMergeSelectionActive` / `CancelMergeSelection()`，通知统一挂在 `UpdateMergeSelectionBindings()`；合并结果页仍为返回箭头，返回列表自动恢复取消按钮，生成中忽略取消。
- `InspirationWindow` 悬停打开菜单在选择模式下被禁用，异步刷新完成后复核页面层级与选择状态，防止迟到回调重新弹出菜单。
- 验证：Release 全解编译 0 错误（仅既有 WMC1506 与测试 CS8602 警告）；全量测试 1260/1260（沙箱内 OAuth 回环 HttpListener 权限失败项在沙箱外复跑 4/4 通过）；版本门禁 0.53.9 / 0.53.9.0。
- 待完成：安装 0.53.9 后在真实 WinUI 侧边栏窗口验收——进入/退出选择模式按钮切换、悬停不弹菜单、合并结果页返回后按钮恢复、成本标签来回切换状态正确、窄窗口与高 DPI 下图标可读。未运行或安装安装器产物。

## 上一版交付状态（v0.53.8 竞争池日志显示实际上游模型）

- 竞争池请求日志不再显示下游映射 ID（例如 `Review`），改为列出本次实际参与竞争/保底的上游模型 ID，并在赢家后标注“胜出”；尝试去重、按首次出现顺序显示，全部失败时不虚构赢家。
- `RequestLogModelText` 从持久化的 `UsageAttempt` 生成标题和悬浮明细；优先使用 `PoolStage`，兼容 `Kind = Race` 与编码/稳定别名。没有 attempt 时显示“无上游尝试”，不从当前池配置补未启动模型。悬浮明细包含供应商、上游模型、竞争/保底阶段、状态码、取消状态与重试轮次。
- `MainPage.xaml` 两处日志模板将模型标题改为受约束的可换行区域；普通直连请求显示规则不变，`PublicModelId` 仍用于审计与统计。无数据库迁移、无协议或记账字段变化。
- 验证：定向 25/25，全量 1260/1260，App Release 编译 0 错误（仅既有 MainPage WMC1506 XAML 警告）；版本门禁 0.53.8 / 0.53.8.0 通过。
- 待完成：安装 0.53.8 后在真实 WinUI 窗口验收竞争池日志长模型列表的换行、悬浮提示、窄窗口和 100%/150%/200% DPI；未运行或安装安装器产物。

## 上一版交付状态（v0.53.7 选择模型弹窗矮窗口自适应）

- RacePoolModelPickerDialogAsync 内容区由纵向 StackPanel + 列表固定 MaxHeight = 520 改为四行 Grid（搜索 Auto、提示 Auto、列表星号行 MinHeight = 96、导入行 Auto），导入下拉框与按钮合并到同一自动高度行；新增 UpdateContentHeightBudget 按 XamlRoot.Size.Height 扣除约 220 DIP 弹窗装饰预算设置 content.MaxHeight（下限 240 DIP），并在 ShowAsync 前后订阅/退订 XamlRoot.Changed，使主窗口在弹窗打开期间改高度时布局实时重算。
- 未改动候选过滤、勾选状态保留、OpenAI OAuth 添加与导入往返流程；无数据库迁移、无协议改动。
- 验证：定向竞争池 62/62；全量测试 1255/1255；Release 全解编译 0 错误（仅保留既有 MainPage WMC1506 XAML 警告）。安装器产物 artifacts/LLMGateway-Setup-0.53.7.exe，版本门禁 0.53.7 / 0.53.7.0 通过。
- 待完成：真实 WinUI 桌面验收——正常、矮、最大化窗口、弹窗打开期间缩放窗口、100%/150%/200% DPI 下最后一个模型可勾选、导入控件与“添加所选 / 取消”始终可达、调整窗口不丢勾选。

## 上一版交付状态（v0.53.6 竞争池 OpenAI OAuth 模型添加流程修复）

- 修复“竞争池模型不能添加 OpenAI OAuth 供应商的模型”。准入规则本身一直允许 CodexOAuth（既有单测覆盖），根因是四个流程缺口，本版全部闭合：
  - **候选可见性**：RacePoolModelPickerDialogAsync 不再只渲染 CanSelect 项；启用供应商下已导入模型全部展示，停用/已在池项禁用勾选并显示“模型已停用 / 已在此竞争池”原因；搜索统一走 RacePoolPickerCatalog.MatchesQuery。
  - **选择状态跨对话框保留**：新增纯 C# RacePoolPickerSelectionState（大小写无关 ID 集合 + Reconcile/ResolveSelectedModels），由 AddRacePoolMembersAsync 在一次添加操作内持有；进入导入窗再返回不再丢勾选，失效选择在重开时自动取消并提示被移除 ID。
  - **OAuth 目录授权恢复入口**：FetchOAuthProviderModelsAsync 对管理端点非成功响应抛结构化 OAuthModelCatalogException(code, message)（中文文案不变）；新增 OAuthModelCatalogRecovery.ResolveAction 把 oauth_account_missing/oauth_login_required 映射为账号登录、仅 Codex 的三个 codex_siwc_* 码映射为模型目录独立授权，其余（网络/429/格式/停用/未知）不自动登录。导入窗据此显示恢复按钮，关闭自身后复用既有 StartOAuthBrowserLoginAsync(provider, modelCatalogOnly) 浏览器流程（严格单个 ContentDialog 生命周期），重新打开导入窗并以再次查询结果判定成功；取消授权保留输入不误写成员。SIWC 优先与旧 Codex 账号目录回退逻辑未改动。
  - **保存前最新快照复核**：RacePoolMutationCoordinator.AddMembersAsync 用 RacePoolUiRules.IsSelectableForRacePool 逐项校验存在/启用/供应商可用/非退役内置卡/未重复，任一项失败整批拒绝且不调用 SaveRacePoolAsync；退役 SenseNova 判断统一到 RacePoolPickerCatalog.IsRetiredSenseNovaBuiltIn。
- 手动输入的模型 ID 在关窗/恢复往返中按原文保留；目录刷新后消失的已选上游 ID 不静默丢弃，留待下次查询恢复。
- 无接口协议、数据库迁移、认证凭据存储、竞争算法、拖拽或第一方 Prompt Cache 链路改动。
- 验证：定向 RacePool/恢复映射 62/62；全量测试 1255/1255；Release 全解编译 0 错误（仅保留既有 MainPage WMC1506 XAML 警告）；ng/Validate-Project.ps1 版本门禁 0.53.6 / 0.53.6.0 通过。
- 待完成：安装本版本后在真实 WinUI 窗口验收——OpenAI OAuth 已导入模型加入竞争组/保底组并重启后仍在；停用/已有成员原因可见；勾选→导入→返回选择保留；取消授权不误加；桌面验收与真实竞争调用运行验收均未执行。

## 历史交付状态（v0.53.4 稳定身份别名体系与竞争池输家异步清理解耦）

- 修复连接 Codex 后模型因供应商/显示名称改名或历史映射变化报 404 Not Found: No enabled exposed model exists：
  - ExposedModel 扩展只读 StableId，并在 GatewayRuntimeConfiguration 初始化时由数据库主键注入。
  - CodexModelIdAlias 新增 llmgw_id_<StableId> 稳定 Slug 生成与提取逻辑；CodexModelCatalogEndpoint 导出模型目录时优先生成稳定 Slug，使导出的路由别名脱离易变的显示名称。
  - GatewayCatalog.FindEnabledByPublicModelId 增加稳定 Slug 优先解析分支，精准定位当前启用的 ExposedModel 或底层 Implicit 模型。
- 修复竞争池模型调用中的频繁重连与 502：
  - RaceExecutionService.SelectStageAsync 解耦输家清理与赢家首字节输出的关键路径依赖：一旦出现首个有效输出赢家，立即解除阻塞返回给调用方开始流式交付，取消与其他候选的资源清理在后台完成，消除慢输家对下游连接的拖延。
- 验证与质量：
  - 无数据库迁移。新增 2 项稳定 Slug 解析与改名容忍单元测试；全量自动化测试 1239/1239 均通过。
  - Release 全解编译通过（0 错误，仅 4 条原有警告）；ng\Validate-Project.ps1 静态版本门禁 0.53.4 / 0.53.4.0 通过。
## 历史交付状态（v0.53.3 第一方 Codex Responses 瞬态 ResponseEnded 有界重试）

- 修复连接 Codex 后调用第一方模型（如 6.1 Sol / gpt-6.1-sol）因上游连接在响应头到达前提前断开（`ResponseEnded`）导致网关直接返回 502 并触发 Codex 客户端 5 次连续重连的问题：在 `CodexResponsesExecutor` 中引入请求级发送预算（单请求上限 3 次，1s、2s 退避），识别 `HttpRequestException` 与 `HttpIOException` 中的 `ResponseEnded`，仅在响应头到达前自动有界重试。
- 401 Unauthorized Token 刷新与传输重试统一受单请求最多 3 次发送预算约束，防止重试扩散；竞争池候选调用显式禁用传输重试，避免影响竞争选择行为；流式已开始向下游交付字节后禁止重试重放。
- 新增 `CodexExecutionCapture`、`CodexTransportException` 与 `CodexUsageAttemptMapper`：将各轮发送尝试（耗时、状态码、失败原因）完整记入 `UsageLedger`，仅将最终成功轮次标记为 `IsWinner`，使第一方请求审计与诊断信息完整透明。
- 无数据库迁移。定向测试与全量测试通过；Release 全解构建 0 错误；版本门禁 0.53.3 / 0.53.3.0 通过。

## 历史交付状态（v0.53.2 修复供应商改名后 Codex 旧别名 404）

- 修复连接 Codex 后调用 Antigravity OAuth 的 Gemini 模型报 `unexpected status 404 Not Found: No enabled exposed model exists for 'llmgw_codex_...'`：供应商显示名称被改名（本机 `Antigravity OAuth` → `Gemini OAuth`）会让隐式公开 ID `供应商名称/模型名称` 随之变化，而 Codex 根 `model` 中保存的是按旧名称生成的解码别名，解码后无法命中任何当前模型（供应商 ID 仍为 `provider-builtin-antigravity-oauth`，可经网关 `/v1/models` 与审计日志核对）。
- `GatewayCatalog.FindEnabledByPublicModelId` 在“别名解码精确命中”之后新增改名容忍解析：按别名“模型段”（首个 `/` 之后）在当前隐式模型中唯一匹配；若别名尾部带稳定的 ` [供应商ID/模型ID]` 后缀，则直接按稳定身份解析。仅唯一命中才接受，多候选或不可确定时返回 null（保持 404，不猜测）。
- 仅放宽别名（`llmgw_codex_*`）解析路径；显式公开 ID、竞争池 ID、旧格式与上游 ID 兼容查找、哈希别名行为均不变。刻意不改 Codex 根 `model` 写入：该行归 Codex 模型选择器所有，并被 `HashManagedRootSettings` 排除在完整性哈希之外（本机复算该块 SHA-256 与配置记录一致，证明该行非网关写入）。
- 无数据库迁移。新增 4 项回归：供应商改名后旧别名解析（复刻本机 ID）、模型显示名同时变化 fail-closed、身份后缀按稳定 ID 解析、模型段歧义 fail-closed。
- 验证：定向 `GatewayCatalogTests` 8/8；全量测试 1231/1231（受控权限下 loopback 监听项亦通过）；Release 全解 0 错误（仅保留既有 3 条测试 CS8602 与 1 条 MainPage WMC1506 警告）；版本门禁 0.53.2 / 0.53.2.0 通过。
- 安装器：`artifacts/LLMGateway-Setup-0.53.2.exe`（81,865,459 字节，FileVersion 0.53.2.0，SHA-256 `30057B9BD8AE978045FF6CEA7E5F767493D6E70BCFFC42640597B6B719A6309B`）；仅编译，未运行或安装。
- 待完成：重启网关与 Codex 后，用钉死在本机 config.toml 的旧别名（`llmgw_codex_QW50aWdyYXZpdHkgT0F1dGgv...`）实际发起 `/v1/responses` 验收；上游是否成功另计（审计日志近期该供应商存在 429 `cloud_code_assist`，与本 404 无关）。哈希别名与模型名同时改名仍不可解，需在 Codex 中重新选择模型。

## 历史交付状态（v0.53.1 Antigravity Gemini Responses 重连修复）

- 修复本机日志中 `HttpIOException(ResponseEnded)` 在 Antigravity `HttpClient.SendAsync` 阶段没有进入现有传输重试分支的问题。与 `HttpRequestException(ResponseEnded)` 共用请求预算，最多 3 次发送，退避 1 秒、2 秒；只在响应头到达前重试，不重放已开始交付的响应流。401、429 继续共享同一预算，取消、其他错误、竞争池候选与模型测试不扩大重试范围。
- 失败发送轮次与原因写入请求级执行捕获和 UsageLedger；非流式 Responses 也携带执行捕获，流中断或取消时保留已捕获的 tokens、首次有效输出时间与 OAuth 账号 scope。
- 修复竞争池 Responses bridge 已发出转换后 SSE 时继续追加非 SSE 错误正文的情况；丢弃尾随错误数据，避免输出混合协议。
- 无数据库迁移。`HttpIOException(ResponseEnded)` 重试和三轮记账、Race SSE/JSON 隔离、流式终态与协议映射回归通过。
- 验证：定向 85/85；全量测试在沙箱中 1226/1227，唯一失败为 loopback `HttpListener` 权限限制，该项在受控权限下单独复跑 1/1 通过；Release 全解 0 错误（保留既有 WMC1506 和三条 CS8602 警告）；版本门禁 0.53.1 / 0.53.1.0 通过。
- 安装器：`artifacts/LLMGateway-Setup-0.53.1.exe`（81,874,784 字节，FileVersion 0.53.1.0，SHA-256 `BE80F0D426B9EB7A3B20ECBA21273F739F1C8E247D0C6C8242F71B99180CC6DB`）；仅编译，不运行或安装。

## 历史交付状态（v0.53.0 内置 CommandCode 供应商专属适配、瞬态 400 有界重试、灵感评审模型保存修复）

- 新增内置供应商 CommandCodeApiKey = 8：支持卡片展示、专属目录导入（获取 /models 端点并自动识别端点协议与上下文窗口）、就地平滑升级旧版 CommandCode 配置，不破坏已有模型与公开模型映射。
- 解决连接 Codex 调用 CommandCode DeepSeek-V4.1-Flash 偶发报错 invalid_request_error 400 且附带 	race_id 的问题：在共享上游客户端引入专属请求策略，对目标模型精确判定空 code 瞬态 400 错误，在 64KB 探测上限内无损还原响应流，并执行最多 2 次有界延迟重试（1s、2s）；错误 trace 和每轮 attempt 准确记账至 UsageLedger。
- 修复“灵感评审模型”下拉菜单选择后无法保存的问题：修复 RefreshInspirationReviewModelComboAsync 在 finally 块中未重置 _updatingInspirationReviewModel 导致后续 SelectionChanged 被误屏蔽的缺陷；增加锁串行化、选择保存失败时自动回滚 UI 及大小写无关匹配。
- 跨模型协议适配层接入统一执行上下文与 x-cmd-zdr 隐私标头透传；竞争池候选与单次测试记账支持多轮尝试精确展开，并屏蔽 TTFT 缓存命中时的重复记账。
- 验证结果：全量测试 1209/1210（唯一失败为沙箱 loopback HttpListener 权限限制），Release 全解 0 错误，版本门禁 0.53.0 / 0.53.0.0 通过。
- 安装器产物：rtifacts/LLMGateway-Setup-0.53.0.exe（81,866,813 字节，FileVersion 0.53.0.0，SHA-256 F3949C61C54A00CFC726E3536AC56A8313D65B1B4764D6569265BA8F48A7FD10）；仅编译，未运行或安装。

## 历史交付状态（v0.52.8 竞争池拖拽重做、底栏单行、Codex 0.160.0 模板兼容）

- 将竞争池原生拖放替换为控件内指针拖动：根元素捕获、8 DIP 阈值、覆盖层卡片预览、源卡片半透明、Esc/捕获丢失/卸载/尺寸变化取消；松开后等待现有持久化结果，成功才移动集合。连续拖动不再依赖 `StartDragAsync` 或 `DropCompleted` 配对。
- 竞争池底栏四个控件固定单行；删除/启用右对齐，窄窗口整条底栏局部横向滚动，不再换行挤压开关。隔离 WinUI 夹具已实际启动并截图验证宽窗口单行、窄窗口 `FooterPanel` 保持 `440x40`。
- 实测 Codex `0.160.0` / `gpt-6.1-sol` 模板长度 21769、SHA-256 `E1BDD4F8F0DF4B20F4A0FFC8A861CE819DF45325D8CECDFB92E80379CF8D142E`，已加入 Antigravity 指令归一化指纹；这解决同会话第二/第四次 Gemini 请求未压缩完整模板导致的 429。
- Antigravity 瞬时限流在无 `RetryInfo` 时最多退避重试 3 次；四轮第一方/Gemini 交替回放回归验证顶层旧指令不继承、历史不重复、第一方 reasoning 不进入第三方。
- 验证结果：定向 72/72；全量 1171/1172，唯一失败项为沙箱 loopback HttpListener 权限限制，沙箱外单独重跑通过；Release 全解 0 错误，仅既有 MainPage WMC1506 警告。
- 安装器产物：`artifacts/LLMGateway-Setup-0.52.8.exe`（81,852,570 字节，FileVersion 0.52.8.0，SHA-256 `62954B9829B02E46EC1F951978E26D8C7D9D51BD0771F50182BB522D5E67F402`）；仅编译，未运行或安装。真实鼠标验收仍待安装后进行。

## 历史交付状态（v0.52.7 修复竞争池连续拖拽与操作区布局）

- 修复连续拖拽失效：`RacePoolDragSessionState` 在 `Idle` 之外拒绝新的按下，新增 `DropPending`；不再允许新 token 覆盖尚未收尾的旧会话。
- 将原生拖拽与异步 Drop 的完成拆分为两个状态标记，两者都完成后才调用 `TryFinalize`，随后才应用排序结果；`DropCompleted` 可作为原生结束兜底，按 token 忽略过期事件。
- `MainPage` 不再在成员保存回调内立即重建 `ObservableCollection`，而是返回 `RacePoolReorderResult`，由 `RacePoolView` 在会话收尾后应用权威池快照，避免拖放尚未完成时容器被重建。
- 底栏操作区改为 Grid 右对齐；竞争组和保底组成员手柄移动到删除按钮左侧，并补齐窄屏两行布局。
- 验证：`RacePoolDragSessionStateTests` 9/9；全量测试 1169/1170，唯一失败项为沙箱 loopback HttpListener 句柄限制，单独在沙箱外重跑该项已通过；Release 全解编译 0 错误，版本门禁 0.52.7 / 0.52.7.0 通过。
- 安装器产物：`artifacts/LLMGateway-Setup-0.52.7.exe`（81,835,352 字节，FileVersion 0.52.7.0，SHA-256 `9670E9BD3B000D21C71FDB3538276748D21A717A669EAA1ECC8680A40A415416`）；仅编译，未运行或安装。
- 待完成：安装 `artifacts/LLMGateway-Setup-0.52.7.exe` 后使用普通权限进行真实鼠标验收；管理员模式不支持 `StartDragAsync`。

## 历史交付状态（v0.52.6 修复竞争池拖拽阈值状态与异步放下生命周期）

- 定位到 0.52.5 现场仍拖不动的确定性根因：`MoveHandleAsync` 在计算 8 DIP 位移前调用 `TryBeginStarting`。首次阈值内移动会把会话锁在 `Starting`，之后所有移动都因阶段不匹配被忽略；释放清理又不会结束 `Starting`。
- 将阈值判断移入 `RacePoolDragSessionState.TryBeginStarting(token, deltaX, deltaY, threshold)`：阈值内保持 `Pressed`，达到阈值才原子式进入 `Starting`；新增连续 1/3/7.99 DIP 后 8 DIP 可启动的回归。
- 修正捕获判断：先检查 `PointerCaptures` 是否已持有同一 `PointerId`，只有未持有且捕获失败才取消；日志区分 `already-captured` 与 `capture-failed`。
- 两个异步 `Drop` 处理器在首个 await 前防重入并取得 deferral，`finally` 按发起令牌清理并完成 deferral；`DropCompleted` 在保存期间不提前清除。预览目标改为明确的池/成员卡片 Border。
- 验证：定向 18/18、App Release 编译 0 错误；真实鼠标拖动仍需安装 0.52.6 后确认。
- 安装器产物：`artifacts/LLMGateway-Setup-0.52.6.exe`（81,849,144 字节，FileVersion 0.52.6.0，SHA-256 `AC5FFE9DA46C8B3B0899C4637ECE247AD18A1C4D3CBC342F99E4664EBD9A8878`）；仅编译，未运行或安装。

## 当前交付状态（v0.52.5 竞争池手柄拖拽启动链修复）

- 纠正 0.52.4 的错误假设：给 `Button` 增加 `CanDrag="True"` 并不能修复手柄拖不动；按钮可能自行处理 `PointerPressed`，自动拖拽又可能与手动 `StartDragAsync` 争用同一指针。
- `RacePoolView` 的三个手柄改为在 `Loaded` 时使用 `AddHandler(..., handledEventsToo: true)` 注册指针事件，`Unloaded` 成对移除；关闭 `CanDrag`，统一走 8 DIP 阈值后的手动启动。
- 新增纯 C# `RacePoolDragSessionState`：`Idle/Pressed/Starting/Dragging` 与每次按下令牌。旧回调不能清理新会话；捕获移交不再提前清空会话；拖出列表再移回仍可继续；启动异常安全回收。
- 预览位图失败改为降级而非取消排序；`Drop` 增加保存中防重入；成员保存继续以 `MainPage` 应用后的权威快照为准，避免旧成员引用二次移动。
- 验证：`RacePoolDragSessionStateTests` 3/3，定向规则与会话 17/17，全量 1163/1164（唯一已知失败为沙箱 loopback HttpListener 句柄限制），Release 编译 0 错误；隔离夹具已用最新源码启动无异常。真实鼠标拖动不属于自动化验收，安装后需现场确认。

## 历史交付状态（v0.52.4 修复竞争池手柄拖动启动与候选列表排除已关闭供应商模型）

- 本轮完成两项关键修复：
  1. **手柄拖拽启动修复**：为手柄补齐 `CanDrag="True"`，修正 `MoveHandleAsync` 中过早释放指针捕获触发 `PointerCaptureLost` 导致拖拽中断的漏洞，使池手柄与成员手柄可以稳定拉起拖拽会话。
  2. **排除已停用供应商模型**：`RacePoolPickerCatalog.Build` 前置严格过滤 `provider.Enabled` 并传入真实属性，已关闭的供应商及其所属模型不再出现在添加弹窗中。
- 验证：定向 14/14 通过，全量 1160/1161 通过（唯一已知失败为沙箱 loopback HttpListener 限制），Release 编译 0 错误，静态项目版本校验 0.52.4 / 0.52.4.0 通过。

## 历史交付状态（v0.52.3 竞争池拖拽/自适应布局重构、内部模型联动修复、OpenAI OAuth 模型导入）

- 本轮以 `RacePoolView` 重写生产竞争池列表，替换 v0.52.2 的原生拖拽实现：
  1. **拖拽越界/拖到卡片上方不再清空或产生空白**：关闭原生 `CanDragItems` / `CanReorderItems`，用显式拖拽句柄、局部令牌和源卡片渲染预览；跨池/跨阶段拒绝，持久化成功后才移动集合，成员顺序保存后按新顺序重建集合。
  2. **拖拽锚点一致**：按下时记录源卡片坐标，`StartDragAsync` 与渲染位图共用同一坐标，避免鼠标视觉跳动。
  3. **卡片宽度自适应**：竞争池页面解除 1120 宽度上限；成员卡片在窄宽度下切换两行布局，文字列可收缩，删除操作不再挤压模型名称。
  4. **内部调用/识图/灵感评审联动**：开关事件携带池和映射 ID，经 `RacePoolMutationCoordinator` 持久化最新 `race_pools` 快照；保存后立即刷新内部模型下拉项。
  5. **OpenAI OAuth 模型可添加**：候选统一由 `RacePoolPickerCatalog` 构建；选择器提供“从供应商导入模型…”入口，导入后重新打开并读取最新快照；新增 CodexOAuth 候选回归测试。
- 验证：定向 35/35，全量 1160/1161（唯一失败为沙箱 loopback HttpListener 句柄限制），Release 全解编译 0 错误，静态版本校验 0.52.3 / 0.52.3.0 通过。隔离 WinUI 夹具宽/窄截图正常退出，未安装或运行安装程序。
- 安装器产物：`artifacts/LLMGateway-Setup-0.52.3.exe`（81,844,457 字节，FileVersion 0.52.3.0，SHA-256 `C8CFC4BA10A9542ECF4896087C01131A92EE398892ED61F55CB7B473F4D8F092`）。
- v0.52.2 记录修正：该版本是最初修复提交，但用户现场验证仍出现卡片下移/空白、宽度不自适应和 OAuth 模型不可添加；v0.52.3 已替换其拖拽与选择器实现。

## 历史交付状态（v0.52.1 调整竞争池删除按钮右对齐至启用开关左侧）

- 本轮完成竞争池卡片交互布局优化：
  1. **竞争池删除按钮右对齐**：将卡片底部原本位于左侧属性开关（“未知能力”、“内部调用”）右侧的“删除”按钮移至右侧操作区，靠右对齐并放置在“启用”开关左侧。
  2. **视觉节律与防误触安全间距**：右侧容器采用分层水平布局，删除按钮与启用组之间保持 16px 间距，完整保留 Tag="{x:Bind Source}"、Click="RacePoolDelete_Click" 与 Tapped="RacePoolInteractive_Tapped" 防穿透处理。
- 全量单元测试 1141/1141 全部通过，WinUI 编译 0 错误，静态版本校验通过。
## 历史交付状态（v0.52.0 解除模型测试思考预算限制、放宽竞争池成员准入条件）

- 本轮完成两项功能改进与体验优化：
  1. **删除模型测试中的思考预算限制**：移除 `ModelTestService` 与 `AntigravityOAuthModelTestService` 探针在文本、推理、工具、视觉与视频测试中注入的硬编码 `max_tokens` 限制；移除视觉测试中将 `finish_reason == "length"` 视为 `output_budget_exhausted` 的分支，允许带推理能力的模型自然完成思考并输出答案。
  2. **放宽竞争池创建与启用条件**：卡片启用与删除成员校验放宽为竞争池（竞争组）与保底池（保底组）中任意池存在至少一个已启用的成员模型即可；更新相关提示文案与单元测试。
- 全量单元测试 1141/1141 全部通过，项目静态验证通过。

## 历史交付状态（v0.51.2 将 OpenAI 账户额度保护拦截报错改为自然语言英文纯文本）

- 问题：额度保护触发（有效周期剩余额度 < 3%）时原先返回 `application/json` 且包裹在 `OpenAiApiErrorResponse` 中，导致客户端（Codex 桌面端）在 HTTP 409 时将整个 Body 格式化为 `unexpected status 409 Conflict: {"Error":{"Message":"\u8D26\u6237..."}}`，呈现未转义的 Unicode 乱码与生硬机器结构。
- 修复：`CodexResponsesExecutor` 拦截时直接返回 `text/plain; charset=utf-8` 纯文本英文自然语言消息：`OpenAI account quota remaining is {X}% in the current cycle (below 3% safety threshold). Upstream requests are automatically blocked to prevent account exhaustion from disabling the send button.`，使客户端直接展示人类可读的自然语言报错，并保留 HTTP 409 阻断语义。
- 验证状态：`CodexResponsesExecutorTests` 定向测试（7/7）与 Responses 相关测试（225/225）全部通过。无数据库迁移。

## 历史交付状态（v0.51.1 修复侧边栏额度卡片刷新顺序）

- 问题：侧边栏成本页中，每个供应商的"上次记录恢复"与"实时刷新"原先在同一个串行循环中交替执行。供应商按 SortOrder 排序，OpenAI（SortOrder 0）在 Antigravity（SortOrder 10）之前，因此 OpenAI 的实时网络读取会阻塞 Antigravity 恢复上次快照；Antigravity 卡片先以"尚未获取额度"占位，等 OpenAI 刷新完成后才从无到有突然出现。
- 修复：`SidebarCostPage.RefreshQuotasAsync` 现在先在独立循环中为所有供应商读取并应用上次快照，之后才清空并重新发布卡片，最后逐个执行实时刷新。两张卡片都会先显示上次数据，与 OpenAI 额度卡片机制一致。
- 证据：隔离 WinUI 夹具（`tmp/sidebar-cost-preview`，假数据、无数据库/网络）以调用顺序记录 A/B 验证。修复前 `Saved:OpenAI → Refresh:OpenAI → Saved:Antigravity → Refresh:Antigravity`（FAIL）；修复后 `Saved:OpenAI → Saved:Antigravity → Refresh:OpenAI → Refresh:Antigravity`（PASS）。
- 验证状态：全量测试 1140/1140 通过；WinUI Release 全解编译 0 错误（仅保留既有 MainPage WMC1506 警告）。无接口、算法、数据库迁移或版本行为改动。未安装部署，未启动生产 App。

## 历史交付状态（v0.51.0 解决两个 OAuth 供应商额度推算条件过严问题）

- 功能更新：
  1. 引入额度推算三级结果机制：支持完整参考、保守参考与历史参考。当存在缺价、未知调用或微小额度变化时，不再一票否决整个周期，而是按已知分项尽可能累计，降级为保守参考并保留审计警告。
  2. 在 `SqliteProviderQuotaUsageReader` 中实现 `ReadQuotaPricingEvidenceAsync` 分项成本拆解读取，保留已知输入、输出和缓存分项成本。
  3. 增加重置时间漂移 30 秒容错容差（`OAuthQuotaReferenceCalculator`），避免由于服务端毫秒或秒级漂移导致原本连续的额度观测被错误截断。
  4. 修复 Antigravity 响应转换丢失思考用量：在 `AntigravityResponseAdapter.ConvertUsage` 中正确解析与透传 `thoughtsTokenCount`，遵循官方 `completion_tokens = candidates + thoughts` 计价口径，并在 `completion_tokens_details` 中提供 `reasoning_tokens`。
  5. 界面展示升级：金额统一规范标记为 `(≈¥金额)`、`(≈¥金额·保守)` 或 `(≈¥金额·历史)`；Tooltip 提供时间跨度、观测变化率、已知成本及审计提示。
- 验证状态：定向测试 195/195 通过，全量测试 1139/1140（唯一已知沙箱 HttpListener 句柄限制失败），WinUI Release 构建 0 错误。无数据库迁移。

## 历史交付状态（v0.50.0 OpenAI 额度保护、Antigravity 估算分离、放宽灵感评审机械校验）

- 功能更新：
  1. 在“连接”页面的“OpenAI”卡片中新增“OpenAI 额度保护”开关（默认启用，配置键 Codex.QuotaProtectionEnabled），支持网关热重载立即生效。
  2. 在第一方请求统一执行入口 CodexResponsesExecutor 中实现额度保护拦截：当保护开启且该账号最新快照中任一有效窗口剩余额度 < 3% 时，阻断请求并返回 HTTP 409（openai_quota_reserve_blocked），保护账户免于清零并防止客户端发送键被禁用；恰好 3% 或以上放行。
  3. Antigravity 详情页“获取额度”与“推算额度”职责彻底分离：服务端 AntigravityOAuthQuotaService.ReadAsync 剥离附带的估算，只读写实时快照；详情页点击“推算额度”仅请求 /quota-estimate，不再重复请求 /usage。
  4. 放宽灵感评审机械审核（InspirationReviewAnswerParser.ParseStrict）：兼容带代码围栏输出、前后自然语言、多余 JSON 字段；移除 Markdown 标题顺序与独占一行的硬性拦截；优先级缺失、非法或为 null 时按无建议处理并保留条目当前优先级，只要有效评审文本非空即算通过。
- 验证状态：定向测试与回归测试（InspirationContentTests 36/36、CodexResponsesExecutorTests 7/7、AntigravityOAuthQuota 12/12）全部通过，全量测试 1137/1138（唯一已知沙箱 HttpListener 句柄限制失败），Release 构建 0 错误。无数据库迁移。

## 历史交付状态（v0.49.11 修复 Codex 自动审核 guardian assessment payload 丢失）

- 根因：Codex 0.160+ 的自动审核执行器依赖 last_agent_message 解析结构化评审决策（parse_guardian_assessment）。而 Codex SSE 解析层仅在收到 
esponse.output_item.done 时将其记录为输出项，在收到 
esponse.completed 时仅读取状态与用量。网关 ChatCompletionsResponsesStreamAdapter 此前仅对工具调用补发 output_item.done，assistant 消息只填充在 
esponse.completed.response.output 中，导致 Codex 无法识别出最终审核消息，从而触发 guardian review completed without an assessment payload 拒绝。
- 修复：
  1. 在 ChatCompletionsResponsesStreamAdapter.Complete() 中，当 _messageAdded 为 true 时，在发出 
esponse.completed 之前，向下游补发对应的 
esponse.output_item.done 事件，保留准确的 output_index。
  2. 扩展 Antigravity 和竞争池流式路径，传入请求级 RequiresStructuredTextOutput 判定，使两者的流式桥同样具备结构化输出校验与空流失败防护能力。
- 验证状态：定向测试 14/14 通过，全量测试 1130/1131 通过（唯一失败为既有沙箱 HttpListener 句柄限制），Release 编译 0 错误。无数据库迁移。

## 历史交付状态（v0.49.10 修复 Codex 调用 Gemini 请求被误记为失败）

- 根因：Codex 经 Responses 访问 Antigravity/Gemini 流式模型时，未接入 ResponsesDeliveryTracker 监听真实下游写入。当上游输出完成事件后，Codex 主动关闭连接或尾部断开触发异常，finally 块会将请求误归结为 499 取消或 502 失败，且异常退出时可能丢失 tokens。
- 修复：在 Antigravity Direct 流式路径装配 ObservedResponsesWriteStream，复用 ResponsesDeliveryTracker 追踪下游写入；结合 AntigravityExecutionCapture 实时记录 tokens 与账号 scope。严格按照完成状态优先级结算：成功交付完成事件后，尾部取消与断开不再改写 Succeeded 状态；完成前取消记 499，传输断开记 502。
- 格式对齐：纠正 Antigravity Responses 路径硬编码 ResponseStreaming = false 问题，按实际流式状态标记。无数据库迁移。
- 验证状态：定向 9/9（4+5），全量 1130/1131（唯一已知沙箱 HttpListener 句柄限制失败），Release 构建 0 错误（11 既有告警），版本校验通过。
- 安装器产物：rtifacts/LLMGateway-Setup-0.49.10.exe（81,752,033 字节，FileVersion 0.49.10.0，SHA-256 D7C7F63AC7DFDFB84F5AE03E1CA3F0BCECA30795D4244F229B8B469E403B64AA）；仅编译、未运行或安装。

## 历史交付状态（v0.49.9 第一方自洽工具回合回放修复）

- 根因：v0.49.8 的 fallback 仍要求进程内历史快照存在并证明 `call_id` 属于当前路由；网关重启、缓存淘汰、单轮 >8 MiB 未入库后，客户端虽完整回放 `reasoning + function_call/custom_tool_call + 对应结果`，仍会返回 `409 native_tool_context_unavailable`。
- 修复：先保留 route-key 与分区证明；证明不可用时，仅当目标是 CodexOAuth 第一方路由且当前请求自身包含同一 `call_id` 的完整成对工具回合，才恢复客户端原样回放的原生 reasoning。若同一认证分区的任何已存储路由拥有该 `call_id`，继续 fail-closed；第三方路由继续剥离 reasoning。
- 工具身份识别扩展到 `function_call` 与 `custom_tool_call`，工具结果识别 `function_call_output` 与 `custom_tool_call_output`；并行工具共享 reasoning 仍只插入一次。无数据库迁移。
- 验证状态：定向 31/31、本机回环权限全量 1122/1122 通过；Release 全解构建 0 错误（仅保留既有 WMC1506、测试 CS8602 与离线 NuGet 元数据警告）。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.9.exe`（81,742,117 字节，FileVersion 0.49.9.0，SHA-256 `7A42D26B1802ECBA8D277A9951C47E93F046710E38CFCBCF83C7E0B0AA70C4C7`）；仅编译、未运行或安装。
- 未验证项：尚未安装到运行中的 `D:\LLM Gateway\LLMGateway`，真实 Codex 第一方工具循环需在 0.49.9 上复测。
- 新增 4 项回归：重启后完整 function 工具回合恢复、完整 custom 工具回合恢复、不完整混配回合拒绝、其他存储路由拥有同一 `call_id` 时拒绝。

## 历史交付状态（v0.49.8 第一方 reasoning 旁路缺失恢复修复）

- 根因：`ResponsesConversationReplayStore.PreparePortableRequest` 在原生 reasoning 旁路缓存缺失时，只要客户端回放了 reasoning 就直接返回 `409 native_tool_context_unavailable`。真实失败会话全程使用同一 `gpt-6.1-sol` 路由，且客户端完整回放了原生 reasoning，说明旁路缓存可能在重启、容量淘汰或未捕获后不可用。
- 修复：旁路缓存命中时仍优先使用已验证 reasoning；缓存缺失但同一认证分区、同一来源路由的历史快照证明工具 `call_id` 属于当前路由时，恢复客户端原样回放的原生 reasoning。第三方路由继续剥离 reasoning，其他来源或冲突路由继续 fail-closed，并行工具共享的 reasoning 仅恢复一次。
- 新增回归：旁路缺失恢复、并行调用去重、第三方路由不转发、仅其他路由拥有工具调用时保持 409。无数据库迁移。
- 验证状态：定向 27/27、相关 54/54、全量 1118/1118 通过；Release 全解构建 0 错误（仅保留既有 WMC1506 与测试 CS8602 警告）。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.8.exe`（81,747,392 字节，FileVersion 0.49.8.0，SHA-256 `F71765AC3311D9664433B5641543F66CC32535711BA7D2B15509AFB13FB9D536`）；仅编译、未运行或安装。
- 未验证项：运行中的 `D:\LLM Gateway\LLMGateway` 尚未更新到 0.49.8；真实 Codex 第一方模型工具循环需安装该版本后复测并回填结果。

## 历史交付状态（v0.49.7 Codex Responses Lite additional_tools 工具传递修复）

- 根因：`gpt-6-luna` 等模型的模型目录声明 `tool_mode = code_mode_only`，Codex 会把直接工具隐藏，只在当前请求的 `input` 前缀放置 `additional_tools` 工具定义（含 `functions` namespace 下的 `exec` / `wait`）。便携上下文准备阶段此前将 `additional_tools` 当作请求级标记整体跳过，导致上游既没有顶层 `tools`，也看不到该定义。
- 修复：`ResponsesConversationReplayStore` 现在把当前请求的 `additional_tools` 原项按前缀位置保留到上游请求中；历史快照和后续回合仍排除该请求级控制项。Responses→Chat 适配器同步识别 `input.additional_tools`，注册并转换其中的 namespace/custom 工具、跳过控制项并对重复身份去重。
- 新增回归：请求级工具提升与历史隔离；`additional_tools` 内 `custom/exec` 的 Chat 注册、调用回传和原始名称映射。无数据库迁移。
- 验证状态：定向 30/30、相关 55/55、全量 1114/1114 通过；Server 与测试项目 Release 编译 0 错误（仅保留既有测试 CS8602 警告）。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.7.exe`（81,739,294 字节，FileVersion 0.49.7.0，SHA-256 `06125B563E6F6899D1B417020D7EFE7338F4E6088555041074382227621B1D8F`）；仅编译、未运行或安装。
- 未验证项：尚未安装到运行中的 `D:\LLM Gateway\LLMGateway` 实例，也未在真实 Codex 子代理线程中复测 Luna 工具调用；该运行实例启动后请做一次 `exec` 工具冒烟并把结果回填。

## 历史交付状态（v0.49.6 Codex 恢复请求的托管搜索与本地 Shell 回放兼容修复）

- 根因：Codex 在重连或恢复时会回放完整 input。线程先发生 `web_search_call` 后，后续恢复请求把该条目重新送入网关；便携回放白名单不认识 `web_search_call`，`AppendConversationInput` 直接抛出 `409 unsupported_conversation_replay`。会话记录已确认失败回合前存在两条 `web_search_call`，且错误发生在恢复请求上。
- 修复：`ResponsesConversationReplayStore` 对 `item_reference`、`web_search_call`、`local_shell_call`、`local_shell_call_output` 采用 v0.26.2 已确认的可丢弃策略：输入回放跳过这些上游无法复现的服务器侧条目，响应快照同样跳过，避免托管搜索回合保存失败。可见 `message`、`function_call` 与 `function_call_output` 不受影响。
- 新增回归：全量恢复输入过滤（message/function_call 保留，四类条目剔除）；托管搜索回合可保存并回放可见 assistant 文本。
- 验证状态：定向 22/22、相关 81/81、正常回环权限全量 1112/1112 通过；Server Release 与 WinUI Release 编译 0 错误（仅保留既有 WMC1506 警告）。无数据库迁移。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.6.exe`（81,716,829 字节，FileVersion 0.49.6.0，SHA-256 `895BFAB45D40A645B34B2291522177BA3FD5C10E6C073516C170FCFB76732F9C`）；仅编译、未运行或安装。
- 未验证项：尚未把 0.49.6 安装到运行中的实例，也未在真实 Codex 线程中复测该恢复请求；当前运行实例仍为 0.49.5。

## 历史交付状态（v0.49.5 侧边栏灵感需求合并页 Markdown 渲染与快捷复制）

- 需求与实现：侧边栏灵感需求合并页面原本使用只读 `TextBox` 展示合并生成的提示词，无法渲染 Markdown 标题、列表、粗体、代码块等结构。现将展示框替换为嵌套于 `ScrollViewer` 内的原生 `MarkdownTextBlock`，完全复用项目安全 Markdown 解析与渲染管线。
- 复制与交互增强：保留 `MarkdownTextBlock` 自带的右键菜单（支持“复制选中文本”与“复制合并提示词原文”）；同时在卡片头部增加显式“复制”按钮，支持一键完整拷贝 Markdown 提示词，复制后状态栏实时反馈；合并生成前或失败时展示半透明弱化占位文本。
- 边界与安全：继承 `ReviewMarkdownRenderer` 安全沙箱限制（仅允许绝对 HTTP/HTTPS 链接，不执行脚本与 HTML，超长/过深纯文本回退）；不改动任何模型请求体、数据库存储或合并算法。
- 验证状态：定向测试 66/66、全量自动化测试 1109/1110（唯一失败为沙箱环境 loopback HttpListener 权限，与本次 UI 改动无关）；WinUI Release 与 Server Release 编译 0 错误；安装器 `artifacts/LLMGateway-Setup-0.49.5.exe` 构建通过（81,734,434 字节，FileVersion 0.49.5.0，SHA-256 `24410FA951A237F643C2FAD7F78BF42E31770C5D050EEC7DF121D44C49EEAF74`）。
- 未验证项：安装器仅编译，未在当前运行的生产实例中自动覆盖安装。

## 当前交付状态（v0.49.4 跨模型上下文原生 reasoning 流式回放修复）

- 根因：Codex 第一方 Responses 流会把 `reasoning` 与 `function_call` 作为 `response.output_item.done` 事件发出，而终帧 `response.completed.response.output` 可能为空、截断或只保留部分条目。网关旧实现只读取终帧 output，旁路推理缓存因此缺少工具调用对应的原生状态；下一轮工具结果回来时触发 `409 native_tool_context_unavailable`。
- 修复：`ResponsesConversationReplayStore.ParseCompletedResponse` 现在在同一流中收集终帧 output 与 `response.output_item.done`，以流式完成事件顺序作为回放顺序；终帧只补齐缺失条目，message 按角色与文本去重，reasoning/function_call 按条目身份归并，避免丢条目或重复消息。
- 新增回归：覆盖空终帧、仅保留工具调用的部分终帧、带 `output_index` 的部分终帧，并保持既有完整终帧语义历史测试不增加重复消息。
- 交互边界不变：原生 reasoning 仍只按精确来源路由与认证凭据分区恢复；第三方模型只收到可移植语义历史；无数据库迁移。
- 验证状态：定向 20/20、相关 42/42 通过；Server Release 与 WinUI Release 编译 0 错误（仅保留既有 WMC1506 警告）；正常回环权限下全量测试 1110/1110 通过。沙箱内同套全量测试为 1109/1110，唯一失败为沙箱缺失 Loopback HttpListener 权限。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.4.exe`（81,725,778 字节，FileVersion 0.49.4.0，SHA-256 `9A5492DE251F50357EDA124379E0D2AADA6089C7EF6E31077036B342DCB82808`）；仅编译、未运行或安装。
- 未验证项：尚未把 0.49.4 安装到运行中的实例，也未在真实 Codex 第一方工具续聊中复测该流形态。

## 当前交付状态（v0.49.3 自动审核修复与 GPT OAuth 高级配置内嵌）

- 根因：Codex 0.160 的自动审核（guardian）通过 Responses 请求第三方审查模型时，网关的 Chat Completions→Responses 流式适配只在 `delta.content` 为字符串时生成 assistant message；上游已返回文本时下游仍可能拿到空的 `response.completed`，Codex 随即以“completed without an assessment payload”判失败。
- 修复：适配器识别数组形式 `content` parts、单条 `message` 终帧；结构化输出请求在只有 `reasoning_content`／`reasoning` 时提升为 assistant 文本；既无文本也无工具调用的回合改为显式 `response.failed`。非结构化请求与其他调用方行为不变。
- UI：GPT OAuth 高级配置从弹窗改为“连接”页内嵌表单，支持内置默认开关、OAuth 端点与凭据、Responses 协议参数同屏编辑、保存热重载与还原；连接页刷新时自动填充当前配置。
- 验证状态：定向 14/14、相关 20/20 通过；Server Release 与 WinUI Release 编译 0 错误（仅保留既有 WMC1506 警告）；全量 1106/1107（唯一失败为沙箱环境缺失 Loopback HttpListener 权限，与本次改动无关）；无数据库迁移。
- 安装器产物：`artifacts/LLMGateway-Setup-0.49.3.exe`（81,751,635 字节，FileVersion 0.49.3.0，SHA-256 `B39633A620BEA4EDF461F6F36DF20ADE0AB28E999D1F88F31A5F30060C74E6AF`）；仅编译、未运行或安装。
- 未验证项：需要在真实 Codex 会话中触发一次自动审核，确认不再出现 guardian assessment payload 错误；本轮未安装新版本或执行真实上游审查。

## 当前交付状态（v0.49.2 “连接”页面控件规整与折叠优化）

- 按钮与交互重整：
  - OpenAI 卡片：移除冗余的“刷新模型目录”按钮，主按钮根据连接状态动态切换为“连接 Codex 并同步模型”或“同步模型目录”，与“恢复 Codex 原配置”左右 50/50 等宽排列。
  - Microsoft To Do 卡片：根据 _hasMicrosoftToDoCredentials 状态动态控制面板与按钮；未登录时只展示主连接按钮，已登录时展示目标清单选择与“刷新清单”、“清除登录凭据”等宽按钮组。
  - DSH 卡片：Provider 路由 ID 与配置文件选择框统一采用拉伸对齐，规整视觉边距。
- 冗余说明折叠化：
  - OpenAI 卡片引入“接入说明与凭据安全机制”折叠面板；
  - 子代理配置引入“优先级与覆盖规则说明”折叠面板；
  - GPT OAuth 整体升级为“GPT OAuth 高级配置（可选）”折叠面板；
  - DSH 引入“同步机制与安全备份说明”折叠面板；
  - Microsoft To Do 引入“使用说明与版本限制”折叠面板。
- 验证状态：
  - 全量测试 1103/1104 通过（唯一 1 项失败为沙箱环境缺失 Loopback HttpListener 权限）；
  - WinUI Release 构建 0 错误；
  - 安装器产物：`artifacts/LLMGateway-Setup-0.49.2.exe`（81,734,491 字节，SHA-256 `F554D736E2B3CC9E5C0D41F534A24FBCDED4FA867670F77668028BDEA3982FF7`）；
  - ng/Validate-Project.ps1 校验通过（版本 0.49.2 / 0.49.2.0）；
  - 无数据库结构迁移。

## 历史交付状态（v0.49.1 启动修复）

- 根因：原“连接”导航使用 WinUI 不支持的 `Icon="Connect"`，MainPage.InitializeComponent 抛出 XamlParseException；本机日志与 Windows APPCRASH 同时覆盖 0.48.0/0.49.0。
- 修复：使用显式 `<SymbolIcon Symbol="Link" />`；无数据库迁移或网关协议变化。
- Release 全量测试 1104/1104（正常回环权限）；WinUI Release、自包含发布、XBF/PRI/版本门禁通过，仅保留既有 WMC1506 警告。
- 安装器：`artifacts/LLMGateway-Setup-0.49.1.exe`，FileVersion 0.49.1.0，81,729,814 字节，SHA-256 `2FCD082C4CF886CA6E8A13B83072AA63717FD8FC3DF22E18A23B0C527228F93A`。
- 已沿用 `D:\LLM Gateway\LLMGateway` 安装（退出码 0），启动真实安装程序并截图验证首页和连接页；内嵌服务启动，回环根端点 HTTP 200，版本 0.49.1。程序留在运行状态。未执行真实上游推理回归。
- 用户已明确允许把已有 6 个 0.49.0 版本/文档改动与本次修复一起提交推送。

## 历史交付状态（v0.49.0 源码主线）

- 新增“连接”主导航页面（Connections）与生态卡片重组：
  - 侧边栏导航增加“连接”项（Tag: connections，默认排布在搜索中转与设置之间），原生支持拖拽排序与历史保存兼容。
  - 按照系统层级重排卡片：1) 本机地址（全局基础入口）；2) OpenAI（深度融合“Codex 模型选择器”与“GPT OAuth 高级配置”两张卡片为统一生态卡片）；3) DSH 思考强度同步（本地 AI 工作台集成）；4) Microsoft To Do（外部云端生产力协同）。
  - “设置”页精简聚焦，仅保留“窗口与启动”、“详细请求记录”及“关于”系统级行为卡片。

## 历史交付状态（v0.48.0 源码主线）

- 实现 Codex 子代理默认配置接管功能（第一阶段）：
  - 核心编辑模块 `CodexSubagentConfigEditor` 与 `CodexTomlUtility`：支持安全、可逆、保真地编辑 `config.toml` 中的 `[agents]` 段落。
  - 支持“跟随主代理”及“固定模型”模式，写入所选模型的实际 Codex catalog slug；支持“自动”与所选模型支持的思考强度档位。
  - 状态生命周期管理（未接管、已写入待重启、存在覆盖、已验证），支持静态覆盖检测与 `UsageLedger` 请求证据核验。
  - 独立恢复机制：提供“恢复子代理原配置”，不影响主模型配置；网关选项持久化于 `Codex.SubagentConfiguration`。
- 测试与构建验证：
  - 新增 `CodexSubagentConfigEditorTests`（17/17），全量自动化测试 **1103/1103** 全部通过（沙箱内 OAuth 回环权限测试除外）。
  - WinUI Release 构建 0 错误、1 条既有 WMC1506 警告；自包含发布与工程验证门禁通过。
  - 安装器 `artifacts/LLMGateway-Setup-0.48.0.exe` 编译完成，未运行或安装。

## 产物记录（v0.48.0）

- 安装器：`artifacts/LLMGateway-Setup-0.48.0.exe`，FileVersion `0.48.0.0`，81,735,422 字节，SHA-256 `02A6C513E95CB3F08EC7725206ABA86655825DF5AACF79BC9E81EA387652776E`。

## 历史交付状态（v0.47.0 源码主线）

- 彻底修复跨模型切换时第一方模型因工具项 ID 格式报错 `Invalid 'input[...].id': Expected an ID that begins with 'fc'` / `'ctc'`：
  - 新增 `ResponsesToolItemIdentity`，解耦工具项 ID 与上游调用 `call_id`。
  - Chat→Responses 流式与非流式转换分别产生标准 `fc_` / `ctc_` 项 ID，保留原 `call_id`。
  - `CodexResponsesRequestNormalizer` 增强：修复第一方发送体 input 中格式不匹配的工具项 ID。
  - `ResponsesConversationReplayStore` 语义回放支持 `custom_tool_call` 与 `custom_tool_call_output`，保留 `namespace`。
- 完整包含并纳入未提交的 0.45.4 修复（Antigravity 模板指纹平滑替换、顶层 `instructions` 生命周期修正）。
- 定向测试与回归测试通过，Release 编译 0 错误、4 条既有警告；安装器 `artifacts/LLMGateway-Setup-0.47.0.exe` 编译完成，未运行或安装。

## 产物记录（v0.47.0）

- 安装器：`artifacts/LLMGateway-Setup-0.47.0.exe`，FileVersion `0.47.0.0`，81,686,528 字节，SHA-256 `3061BF6B55084940629D085990317EC853AFCD16F3470335804218B67F8DF0CF`。
## 当前交付状态（v0.46.1 源码主线）

- Codex OAuth Responses 发送前将 `input` 中的 system 消息映射为 developer，兼容第一方对显式 system 消息的限制；转换保留位置、文本内容和其他消息字段，非消息项不处理。
- 归一化器同时继续删除不支持的 `max_output_tokens`；定向测试 **7/7**、全量测试 **1084/1084**。Release 自包含构建、XBF/PRI、版本门禁和安装器编译通过；保留既有 `MainPage.xaml` WMC1506 1 条警告。
- 无数据库迁移。安装器仅编译，未运行、未安装或替换正在运行的实例；未用真实 Codex CLI 做同会话切模验收。

## 产物记录（v0.46.1）

- 安装器：`artifacts/LLMGateway-Setup-0.46.1.exe`，FileVersion `0.46.1.0`，81,700,051 字节，SHA-256 `F9604C858757BF7BD1925BC9F00AD3B2C330FFEC0421CABE1ACF82C669EA74B0`。

## 历史交付状态（v0.46.0 源码主线）

- 新增 Anthropic Messages 上下游协议：`UpstreamProtocol.AnthropicMessages`、`POST /v1/messages`、`x-api-key` 上游认证、原生 `anthropic-version`/`anthropic-beta` 透传，以及 Direct、竞争池、Chat Completions、Responses 的 JSON/SSE 双向转换。
- 原生 Anthropic 流严格等待 `message_stop`；Chat→Anthropic 严格等待 `finish_reason`，并在 usage 尾块之后再终止。缺少有效终态、异常断流、thinking 签名、未知内容块和结构化输出均明确失败或拒绝，不伪造完成、不静默丢语义。
- Anthropic usage 已归一化输入、输出、缓存读写和总 token；`/v1/messages/count_tokens` 认证后返回 `501 unverified_count_unsupported`。无数据库迁移，现有协议默认路径、版本兼容和用户数据不变。
- 已合入 v0.45.4 的会话指令生命周期与 Antigravity 模板指纹替换逻辑：顶层 `instructions` 不持久化入回放存储，发送前匹配 SHA-256 基础模板并替换为紧凑版本。
- Anthropic 定向测试 **45/45**；非沙箱权限全量测试 **1070/1070**。Release 解决方案构建 0 错误，保留既有 `MainPage.xaml` WMC1506 1 条警告；自包含 win-x64 发布、XBF/PRI/版本门禁和安装器编译通过。
- 未使用真实 Anthropic/Claude Code 客户端做端到端验收，未部署或安装新版；`/v1/messages/count_tokens` 的 501 回退和 `/v1/models` 的 OpenAI 格式兼容性仍需真实客户端确认。
- 实现边界与验证摘要见 `docs/research/anthropic-messages-protocol-2026-10-04.md`。

## 产物记录（v0.46.0）

- 安装器：`artifacts/LLMGateway-Setup-0.46.0.exe`，FileVersion `0.46.0.0`，81,689,867 字节，SHA-256 `300748BE5699EADB6AA2E59F73E0A2825C4DAA7125663AA0A45E09F03EF6A899`。
- 合并 0.45.4 后重新打包安装器：`artifacts/LLMGateway-Setup-0.46.0.exe`，FileVersion `0.46.0.0`，81,685,504 字节，SHA-256 `2DC710265772B91534399CD5CBD86FACE6ED557F299B8ECA3C3F9538A660E753`。
- win-x64 Release 自包含发布、XBF/PRI、版本和运行时门禁通过；安装器仅编译校验，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.45.3 源码主线）

- Codex 模型目录中的 Antigravity 直接路由和全 Antigravity 竞争池改用紧凑工程指令；目录合并器仅在网关返回非空 `base_instructions` 时覆盖路由模型继承的 `model_messages.instructions_template`，其他模型保留完整模板。
- 真实对照确认：相同模型、22 个工具和输入结构下，完整 Codex 指令稳定触发 `429 antigravity_rate_limited`；紧凑指令完成真实两轮工具调用，两次 HTTP 200，第二轮输入约 129k token，`thoughtSignature` 回放保持有效。
- 定向目录/合并器测试 **18/18**；Debug 与 Release 全量测试均为 **1030/1030**（需允许 OAuth 回环监听）。Release 构建 0 错误，保留既有 `MainPage.xaml` WMC1506 1 条及 `CodexCompactionTests` CS8602 3 条警告；自包含 win-x64 发布、XBF/PRI、版本门禁和安装器编译通过。无数据库迁移；未改其他供应商、协议适配或 429 分类。
- 对照实验记录见 `docs/research/antigravity-codex-instructions-2026-10-04.md`：完整 Codex 指令 21,459 字符时稳定 429；同一模型、工具和输入结构下压缩到 94/739 字符时 HTTP 200，真实工具续聊输入约 129k token 且 `thoughtSignature` 保持有效。

## 历史产物记录（v0.45.3）

- 安装器：`artifacts/LLMGateway-Setup-0.45.3.exe`，FileVersion `0.45.3.0`，81,563,724 字节，SHA-256 `4922FB866A906376A9F3A1E41778118B2BECF71704C25F75067E9F072DA0EBA1`。
- win-x64 Release 自包含发布、XBF/PRI、版本和运行时门禁通过；安装器仅编译校验，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.45.2 源码主线）

- Antigravity Gemini 3 工具调用现在读取 part 级 `thoughtSignature`，转换为 Google Chat Completions 兼容的 `extra_content.google.thought_signature`；下一轮请求按真实签名还原 `functionCall` 同级 `thoughtSignature`，并在带签名回放时保留 `functionCall.id`。
- Responses/Chat 的流式与非流式路径均透传最小化的签名扩展；网关增加按 provider、上游模型、OAuth 账号和 call id 隔离的 24 小时有界内存回放缓存，覆盖 Codex 不保留未知响应字段的情况。缓存不持久化，不合成缺失签名。
- 流式多工具调用按事件序号分配独立 index/id，非流式缺少上游 response id 时使用随机响应 id，避免签名缓存串用；通用协议转换只白名单转发 `google.thought_signature`，不传播任意 `extra_content`。
- 定向测试 **94/94**；全量测试 Debug/Release 均为 **1029/1029**（需允许 OAuth 回环监听）。WinUI Release 构建 0 错误，保留既有 `MainPage.xaml` WMC1506 1 条及 `CodexCompactionTests` CS8602 3 条警告；自包含 win-x64 发布、XBF/PRI、版本门禁和安装器编译通过。
- 安装器仅编译，未运行或安装；真实 Antigravity 账号、Codex 客户端和外部工具续聊尚未在本轮复验，需安装后以脱敏样本验收。

## 产物记录（v0.45.2）

- 安装器：`artifacts/LLMGateway-Setup-0.45.2.exe`，FileVersion `0.45.2.0`，81,562,251 字节，SHA-256 `3D2DE448F8EA59756B0F09CFBB3CCDED248BDFBFF7167B266031D0309E723D25`。
- win-x64 Release 自包含发布、XBF/PRI、版本和运行时门禁通过；安装器仅编译校验，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.45.1 源码主线）

- Antigravity OAuth 上游 HTTP 429 现在解析安全的结构化状态、`Retry-After` 和 Google `RetryInfo`，下游收到不含上游正文的 OpenAI 兼容限流错误与经验证的等待提示。
- 仅 Direct 推理在等待不超过 3 秒且没有明确额度耗尽证据时额外重试一次；竞争池成员、模型测试、长等待、显式额度耗尽、未知结构和已取消请求不重试。401 令牌刷新、账号一致性检查和已交付输出后不切换规则保持不变。无数据库迁移。
- 定向测试 **36/36**；全量测试 **1018/1018**（需允许 OAuth 回环监听）。WinUI Release 构建 0 错误，保留既有 `MainPage.xaml` WMC1506 1 条及 `CodexCompactionTests` CS8602 3 条警告；自包含 win-x64 发布、XBF/PRI、版本门禁和安装器编译通过。
- 安装器仅编译，未运行或安装；桌面程序、真实 Antigravity 上游和实际 Codex 客户端 429 展示未在本轮验收。截图对应请求的具体原因仍需以真实脱敏样本确认。

## 产物记录（v0.45.1）

- 安装器：`artifacts/LLMGateway-Setup-0.45.1.exe`，FileVersion `0.45.1.0`，81,575,266 字节，SHA-256 `7559846466F72F2132950EAFA939A51BAF74CA3E00235A35715187F082D706FD`。
- win-x64 Release 自包含发布、XBF/PRI、版本和运行时门禁通过；安装器仅编译校验，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.45.0 源码主线）

- 设置页 Codex 模型选择器新增默认关闭的“跨模型上下文兼容”开关，持久化并由网关热重载生效。开启后，Responses Direct/竞争池请求统一先生成 provider-neutral 语义历史，再发给所选模型；包括由第一方模型开启的会话和压缩回合。关闭时沿用既有 provider/route 回放策略。无数据库迁移。
- 会话快照和第一方 reasoning 旁路状态在进程内有界保存，并按认证凭据分区；原生 reasoning 还按精确来源路由隔离，在 Codex OAuth 请求展开的历史中存在对应工具结果时恢复，覆盖多轮续聊。并行工具调用支持共享及分组 reasoning 状态；第三方请求只收到语义历史。网关自产摘要解码为文本；第一方原生加密摘要无法读取时返回明确不可移植错误，不丢弃上下文或伪装成功。
- 定向测试 **44/44**；全量测试 **1006/1006**（需允许 OAuth 回环监听）。WinUI Release 构建 0 错误，保留既有 `MainPage.xaml` WMC1506 1 条警告；自包含 win-x64 发布目录、XBF/PRI 与版本门禁、安装器编译通过。
- 安装器仅编译，未运行或安装；桌面程序未启动，未做 UI 截图、真实 Codex CLI 同会话切模或真实上游工具回合验收。端点测试使用临时数据库和伪造 OAuth executor，不访问生产数据或外部模型。

## 历史产物记录（v0.45.0）

- 安装器：`artifacts/LLMGateway-Setup-0.45.0.exe`，FileVersion `0.45.0.0`，81,558,033 字节，SHA-256 `D9DBD35B33CC878ADD3A611A682B531D2DCB5A6BCC46C7370E83EF4476DDDBA5`。
- win-x64 Release 自包含发布、XBF/PRI、版本和运行时门禁通过；安装器仅编译校验，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.44.2 源码主线）

- Antigravity Gemini 工具参数通过 `parametersJsonSchema` 原样传递，保留 `$defs/$ref`、`oneOf/anyOf`、nullable 类型数组和布尔 `enum`；Claude 与其他模型族仍使用既有 `parameters` 字段。Gemini schema 根节点非 object 时按工具索引返回本地 `invalid_request_error`，不发上游请求。无数据库迁移。
- Chat 与 Responses 的流式/非流式路径均有回归；220 个复杂 schema 声明顺序保持测试通过。全量测试 **999/999**（需允许 OAuth 回环监听）。
- 用户授权的真实账号上游探测经生产请求适配器提交 209 个合成声明，覆盖报错中的高索引与 Schema 结构，`tool_choice=none`，上游返回成功；未执行工具。该验证确认 Schema 被接受，不是完整 Codex→Gateway→Gemini 工具调用回合验收。
- win-x64 Release 自包含发布、XBF/PRI、版本门禁和安装器编译通过；保留既有 `MainPage.xaml` WMC1506 及测试 `CodexCompactionTests` 三条 CS8602 警告。桌面程序未启动，安装器未运行或安装。

## 产物记录（v0.44.2）

- 安装器：`artifacts/LLMGateway-Setup-0.44.2.exe`，FileVersion `0.44.2.0`，81,537,622 字节，SHA-256 `83C5F0F11E21EC599A751223D553478D0CE879057C068BA2AB611BCB2382644A`。
- 自包含发布、版本/XBF/PRI 门禁通过；安装器仅编译，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.44.1 源码主线）

- Antigravity 各模型组内将 5 小时额度排在周额度之前；已知模型组标题、模型列表说明和周期名汉化，未知周期与服务端文案保留。详情页和侧边栏继续共用展示组件。
- 额度卡片视觉对齐 OpenAI 详情页：76px 圆环、16px 环与文字间距、次级卡片背景。额度获取、估算、账号状态和 OpenAI 额度获取未改。
- 侧栏额度定向测试 **39/39**；全量测试 **985/985**（沙箱内 OAuth 回环监听测试失败，提升本机权限后全量通过）。
- WinUI Release、自包含发布、XBF/PRI、版本及安装器门禁通过；保留既有 `MainPage.xaml` WMC1506 1 条及 `CodexCompactionTests` CS8602 3 条警告。
- 桌面 GUI 截图未验收：App 启动时直接打开当前用户 `%LOCALAPPDATA%\LLMGateway` 数据目录并托管内嵌网关；本轮未启动或安装，避免访问现有实例和用户数据。真实 Antigravity 账号请求也未在本轮验证。

## 产物记录（v0.44.1）

- 安装器：`artifacts/LLMGateway-Setup-0.44.1.exe`，FileVersion `0.44.1.0`，81,507,728 字节，SHA-256 `253C4B5A6377BAEC2E39C31DB54DC6F986F80D1A61C2C2C7C9FFAF698E66C114`。
- Release 自包含发布和版本/XBF/PRI门禁通过；安装器仅编译校验，未运行、未安装或替换正在运行的实例。

## 历史交付状态（v0.44.0 源码主线）

- Antigravity OAuth 额度与 OpenAI OAuth 共用供应商详情额度视图和侧边栏额度卡片，按响应中的动态分组和额度窗口展示百分比、圆环与重置倒计时；附方案、账号信息和可用额度推算。
- 网关只通过 Antigravity OAuth 服务读取 quota-summary；调用由回环地址 + Local API Key 保护，UI 不读取或导出 OAuth token。额度快照按 provider/account/SubjectId 哈希 scope 存储，请求账本也保存哈希 scope；费用推算要求模型族匹配、窗口观测可比、完整价格且不能有未归属请求。
- 新端点为 `GET /admin/oauth/antigravity/usage` 和 `/admin/oauth/antigravity/quota-estimate`；旧的 CLI 路由返回 410。SQLite migration：`202610040022_AntigravityOAuthQuotaHistory`、`202610040023_AntigravityUsageAccountScope`。OpenAI OAuth 逻辑未改。
- 验证：Antigravity / SQLite / 侧栏定向测试 **57/57**；全量测试 **981/981**（包含本机 OAuth 回环监听）；WinUI Release 与自包含发布成功，0 错误，保留既有 `MainPage.xaml` WMC1506 1 条及测试 `CodexCompactionTests` CS8602 3 条警告；XBF/PRI、版本及安装器门禁通过。
- 风险与未验证项：Google Cloud Code Assist quota-summary 是未公开接口，官方协议文档与稳定性未核实；尚未使用真实 Antigravity 账号请求，也未启动新版桌面程序做截图或账号切换验收。需由用户在更新版上确认 Google 账号行为。

## 历史产物记录（v0.44.0）

- 安装器：`artifacts/LLMGateway-Setup-0.44.0.exe`，FileVersion `0.44.0.0`，81,532,743 字节，SHA-256 `B60D98A993D27192FC78FF28F49B48BC061F7FF789D4BD06E7289741176E15EA`。
- 自包含发布、XBF/PRI/运行时文件与版本门禁通过；安装器仅编译校验，未运行、未安装、未替换正在运行的实例。

## 历史交付状态（v0.43.0 源码主线）

- 侧边栏成本页新增独立 Antigravity 周期额度卡：通过官方 CLI `agy -p /usage --output-format json --print-timeout 90s` 读取 JSON usage 报告，按动态分组和周期窗口展示剩余/已用比例、圆环和重置倒计时；默认关闭，需用户主动启用并可选择 `agy.exe` 路径。
- 仅当网关运行、请求来自回环地址并携带 Local API Key 时，服务端才执行 CLI；不读取或导出网关 OAuth 凭据、不调用 Google 内部额度接口、失败不自动回退。要求 CLI ≥ 1.1.11，低于该版本 `/usage` 会被解释为模型提示词。
- 报告没有可核实账号身份，卡片固定标注“身份未核实”，刷新失败清空旧数字；不改动 OpenAI OAuth 额度推算。无数据库迁移。Antigravity 定向测试 51/51，正常本机回环权限全量 967/967；Release 构建 0 错误，保留既有 MainPage WMC1506 与测试三条 CS8602 警告。
- 未验证项：未运行真实 `agy.exe`，未做桌面卡片截图、账号切换与安装后验收；Google FAQ 明确提示第三方软件复用 Antigravity 登录存在账号封禁风险，本功能只调用官方 CLI，不触碰登录凭据。

## 历史产物记录（v0.43.0）

- 安装器：`artifacts/LLMGateway-Setup-0.43.0.exe`，FileVersion `0.43.0.0`，81,459,617 字节，SHA-256 `6ABB4D34BB1407B40B280644C630B478E166C3E89EE70AC68378074A16E2619A`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换正在运行的生产实例。

## 历史交付状态（v0.42.1 源码主线）

- OpenAI OAuth 的 5 小时/周推算金额移到对应额度标题右侧，统一显示为 `(¥金额)`，括号内不再包含“API 等效价值”“历史参考”等说明。
- 只有金额可用时标题旁才显示括号；无法推算时标题旁留空，底部说明区保留等待采样、重置、缺价或未返回窗口等具体原因。历史参考改为金额悬停提示。
- 无接口、算法、数据库或版本行为改动。Release 全量测试 945/945；WinUI Release 编译 0 错误，保留既有 MainPage WMC1506 警告。

## 产物记录（v0.42.1）

- 安装器：`artifacts/LLMGateway-Setup-0.42.1.exe`，FileVersion `0.42.1.0`，81,441,072 字节，SHA-256 `7A8126433CE9B5454380582C903B10B8C06041A6D5460E036851453F6C4874C6`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换正在运行的生产实例。

## 历史交付状态（v0.42.0 源码主线）

- OpenAI OAuth 套餐额度推算改为 5 小时/周两档独立寻找最新可比观测段：各自按重置边界、窗口长度和计费区间计算；短周期重置或单档样本不足时不会连带隐藏另一档有效结果。最新段暂时不足时会回退到更早的有效段，并标记为历史参考。
- `/admin/oauth/codex/quota-estimate` 新增 `primaryStatus` / `secondaryStatus`，返回 `available`、`awaiting_usage_change`、`insufficient_observations`、`quota_window_reset_waiting`、`unpriced_gateway_usage`、`no_gateway_cost` 或 `quota_window_not_reported`。桌面端显示单档金额或对应等待原因，金额明确标为“API 等效价值”。
- 推算按钮先刷新一次账号额度再读取历史；额度 401 刷新令牌后重试成功的分支也会写入非敏感额度历史。额度费用读取增加完整性检查：已上报的输入、缓存读写和输出维度缺少价格时，不使用部分金额冒充完整估算。
- 无数据库迁移，无上游协议改动。额度/费用/接口定向测试 23/23；正常本机回环权限全量测试 945/945；Release 构建 0 错误，保留既有 MainPage WMC1506 与测试三条 CS8602 警告。
- 已知边界：账本仍只按供应商汇总历史成本，尚未记录 OAuth 账号身份；同一供应商配置更换账号后，旧账号请求可能进入新账号的估算区间。本轮用输入/输出/总 Token 完整性检查和“历史参考”标记降低误用风险，但账号切换隔离仍是后续迁移项。

## 产物记录（v0.42.0）

- 安装器：`artifacts/LLMGateway-Setup-0.42.0.exe`，FileVersion `0.42.0.0`，81,409,530 字节，SHA-256 `A7DDB2AA5F2E6A33EC2C9687EB29D2B70BF90619FCA255B64C002E4B810C3953`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换正在运行的生产实例。

## 历史交付状态（v0.41.0 源码主线）

- 设置页新增「DSH 思考强度同步」：用户选择实际 `%USERPROFILE%\.dsh\profiles\<profile>\cordis.patch.yml` 与 `llm-pi-ai` 下的 provider 路由（默认 `llm-gateway`），从网关已启用 Direct/竞争池模型生成档位；竞争池取所有可参与成员交集，无档位模型写 `reasoningEfforts: false`。
- 同步只更新目标 provider 中 ID 已存在的模型，不新增、删除或停用模型，不改 URL、密钥、兼容参数和其他 provider。逐行 YAML 编辑保留注释、缩进、CRLF/LF 和无关内容；不采用 YAML 重新序列化。
- 文件读取校验 UTF-8/BOM；预览后写入前复读 SHA-256，文件被并发修改则停止覆盖；写入成功前保留固定备份 `cordis.patch.yml.bak-llm-gateway`。选择器只读取本机 profile，不联网，不读取 DSH 凭据或会话。
- 无数据库迁移。新增文件/档位/配置编辑定向 26/26；正常本机权限最终全量 938/938；Release 构建成功，保留既有 MainPage WMC1506 与 `CodexCompactionTests` 三条 CS8602 警告。本机 `C:\Users\WindZero\.dsh\profiles\desktop\cordis.patch.yml` 已实写并零差异复验，固定备份为同目录 `cordis.patch.yml.bak-llm-gateway`；未启动新版桌面 UI，未调用真实模型，也未验证运行中的 DSH 菜单显示或上游对每个档位的实际效果。

## 产物记录（v0.41.0）

- 安装器：`artifacts/LLMGateway-Setup-0.41.0.exe`，FileVersion `0.41.0.0`，81,418,452 字节，SHA-256 `50AA52049E9B74ECC99310314A0003D896D79A10956F0655B776E7822100B57D`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换正在运行的 `D:\LLM Gateway` 实例。

## 历史交付状态（v0.40.7 源码主线）

- 灵感附图手势新增 `AttachmentTapGate`：第一次 `Tapped` 进入延迟预览，第二次 `PointerPressed` 暂停计时；第二次保持到原双击阈值之后松开时仍保留 50ms 判定宽限，`DoubleTapped` 取消预览并复制。重复 `Tapped` 提供兼容复制回退，指针取消/离开/捕获丢失及页面卸载会清理待处理状态。
- `AttachmentTapGateTests` 定向 10/10；正常本机权限全量 912/912；WinUI Release 构建 0 错误、既有 MainPage WMC1506 警告。隔离 WinUI 夹具用真实输入复现“首击后 300ms 按下、保持 400ms 释放”，结果 `预览0 复制1`，随后单击 `预览1 复制1`。无数据库迁移、协议或剪贴板格式改动。

## 产物记录（v0.40.7）

- 安装器：`artifacts/LLMGateway-Setup-0.40.7.exe`，FileVersion`0.40.7.0`，81,342,279字节，SHA-256`90FE7FAB12AEEBB0A4D9C6A9106F7A82367B1820BB2EC61CCEC92D706A4B06A7`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例。

## 历史交付状态（v0.40.6）

- 侧边栏成本页的 OpenAI 周期额度卡对齐供应商详情页：5 小时/周标题独立成行，圆环中心、已用与剩余百分比统一一位小数，重置时间复用 `ProviderQuotaText.ResetCountdown` 并由成本页现有 1 秒 ticker 刷新。
- 圆环区块下新增方案与 Credits 账号信息行，供应商详情页和侧边栏共用 `ProviderQuotaText` 的百分比、Credits 与账号信息格式化；无后端获取、轮询间隔或数据库迁移改动。
- 定向 `SidebarCostPresentationTests` 34/34、正常本机权限全量测试 902/902；WinUI Release 构建 0 错误、既有 MainPage WMC1506 警告。隔离成本页夹具在真实 320 DIP 下完成深色/浅色截图，长倒计时和账号信息均自然换行。

## 产物记录（v0.40.6）

- 安装器：`artifacts/LLMGateway-Setup-0.40.6.exe`，FileVersion`0.40.6.0`，81,358,369字节，SHA-256`7D813F64A085E341BF60EF2DB804B8ADE20BAA73C6A5620F5852B10FF0A74C6A`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例。

## 历史交付状态（v0.40.5 源码主线）

- 批量测试结果标题栏使用 WinUI 3 系统语义背景：通过 `SystemFillColorSuccessBackgroundBrush`，未通过 `SystemFillColorCriticalBackgroundBrush`。深色主题为 `#393D1B` / `#442726`，浅色主题自动使用 `#DFF6DD` / `#FDE7E9`，不再使用高饱和自定义红绿。
- 标题栏文字、悬停/按下文字和箭头使用 `TextFillColorPrimaryBrush`，边框使用 `CardStrokeColorDefaultBrush`；展开详情继续使用默认 `CardBackgroundFillColorSecondaryBrush`。隔离 WinUI 夹具已分别截图确认通过/未通过和展开详情。全量测试892/892，WinUI Release 0错误、既有MainPage WMC1506警告。

## 产物记录（v0.40.5）

- 安装器：`artifacts/LLMGateway-Setup-0.40.5.exe`，FileVersion`0.40.5.0`，81,366,943字节，SHA-256`00A1C4F82DB578427AA8F9EFE963DD86FBF3C4E606C7843B2BF590EA9F2D3BDB`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例。

## 历史交付状态（v0.40.4 源码主线）

- 批量测试结果卡片的绿色/红色只覆盖折叠标题栏：本地覆盖 `ExpanderHeaderBackground`、悬停/按下前景和边框资源；Expander 内容背景显式恢复 `CardBackgroundFillColorSecondaryBrush`，详情文字恢复主题主文字色。
- 隔离 WinUI 夹具已启动并截图验证：通过标题栏为绿色，展开后的 Detail/Source/时间/耗时/MetricJson 为默认深色卡片背景。全量测试892/892，WinUI Release 0错误、既有MainPage WMC1506警告；无数据库迁移或协议变化。

## 产物记录（v0.40.4）

- 安装器：`artifacts/LLMGateway-Setup-0.40.4.exe`，FileVersion`0.40.4.0`，81,373,614字节，SHA-256`8FDF518F521554D6974B5A1A149F9154B992D0222C09CE52A504BE5691B4DE68`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例。

## 历史交付状态（v0.40.3 源码主线）

- 新增可绑定的 `MarkdownTextBlock`，评审查看器和需求合并页共用 Markdig AST → 原生 `RichTextBlock` 渲染。合并页每条灵感独立解析，保留选择与“复制原文”，空正文显示“（无正文）”；HTML/脚本不执行，图片只显示 alt，仅允许安全绝对 HTTP(S) 链接，64K/深度超限回退完整纯文本。
- 失败评审错误和空评审结果改为明确纯文本回退；无数据库迁移、数据模型或协议改动。Markdown 定向 11/11、普通本机权限全量 892/892；WinUI Release 0 错误，保留既有 MainPage WMC1506 和测试三条 CS8602 警告。

## 产物记录（v0.40.3）

- 安装器：`artifacts/LLMGateway-Setup-0.40.3.exe`，FileVersion`0.40.3.0`，81,347,567字节，SHA-256`0400D0037A903B8BD4A5456EC102319723C01692E510882824FD8761ABA99CA3`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例；未做桌面点击、右键菜单、剪贴板或合并页长内容运行时验收。

## 历史交付状态（v0.40.2 源码主线）

- 批量测试结果卡片的状态颜色只作用于折叠标题栏：通过为绿色、未通过为红色。展开后的详情区恢复 `CardBackgroundFillColorDefaultBrush` 和主题主文字色，保留原有 Detail/Source/时间/耗时/MetricJson 内容。
- 无数据库迁移，未修改测试判定、请求协议或保存流程。全量测试891/891，WinUI Release 0错误、既有MainPage WMC1506警告。

## 产物记录（v0.40.2）

- 安装器：`artifacts/LLMGateway-Setup-0.40.2.exe`，FileVersion`0.40.2.0`，81,356,820字节，SHA-256`6483A838E4D3ADE5F0C21EF2CEF98326FDD583195F0CDE9BE33298E6E309B162`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例。

## 历史交付状态（v0.40.1 源码主线）

- 竞争池编辑器移除“显示名称”；新建池以修剪后的下游模型ID作为显示名，编辑既有池保留原值。池卡片底栏的启用组右对齐，删除改为无图标文字按钮，其余操作顺序和点击处理不变。
- 批量测试结果不再显示逐模型文字汇总或完成行，测试期间只显示当前模型状态；模型名加粗，结果卡片通过为绿色、非通过为红色。图片复制提示上移48 DIP并改用不透明主题背景，不再遮挡底部操作栏。
- 成本页移除统计标题、时间范围和32px右侧额外留白；DeepSeek价格区改为“当前梁文峰/谷时段”，峰/谷单字20px红/绿，峰时“还可以休息”、谷时“还可以蹬”。倒计时覆盖秒、分、时、天边界并省略零单位。
- 无数据库迁移，未修改DeepSeek时段业务规则、测试判定和竞争执行逻辑。定向24/24、全量891/891，WinUI Release 0错误、既有MainPage WMC1506警告；本轮未做真实桌面点击/截图或安装后验收。

## 产物记录（v0.40.1）

- 安装器：`artifacts/LLMGateway-Setup-0.40.1.exe`，FileVersion`0.40.1.0`，81,320,051字节，SHA-256`CCB52504C63EC9C9E55BAC2E3B777E59D55784718E1645CA996FD17B80494F75`。
- 自包含发布和版本门禁通过，仅编译校验，未运行、未安装、未替换生产实例。

## 历史交付状态（v0.40.0，原始400未闭环）

- Direct非CodexOAuth供应商的远程压缩统一进入摘要与单compaction输出流程，包含CommandCode Responses和Antigravity；CodexOAuth保留原生路径。字符串input也追加摘要指令，工具、结构化输出和压缩turn metadata不会进入摘要调用；缺终结、失败和incomplete响应不伪造完成。
- 网关lgw1摘要在完整input与previous_response_id重放时转换为文本，包括切回第一方；非网关加密摘要只保留给CodexOAuth，其他路由明确409，不以占位句丢弃历史。非法Base64/UTF8拒绝。compaction成功后缓存只保留摘要并断开旧parent，避免恢复旧长历史；同第一方原生续聊状态不变。
- Codex目录与同slug原生合并显式使用目标窗口90%的自动压缩阈值、95%有效窗口，竞争池取成员保守窗口。窗口声明不验证供应商真实容量；原生加密摘要无缝跨供应商迁移和桌面同窗口边界切换未验收。已压缩全文不能因大窗口切换恢复。
- 本机精确trace匹配2026-10-03 16:02:24.943的客户端错误；ReadOnly账本匹配CommandCode请求16:02:20.686起、4244ms、HTTP400。没有失败wire正文，不能认定其唯一根因。真实上游最小compaction_trigger请求返回200但不是compaction项，因此压缩协议缺陷成立、截图400没有复现。审查详见`docs/research/codex-context-portability-2026-10-03.md`。
- 隔离随机端口网关真实CommandCode：压缩200+completed+单compaction；摘要含CONTEXT_OK，摘要回放200并保留标记；工具调用和previous_response_id工具结果回传均200+completed。只在内存解密既有凭据，不写明文；生产8317、用户配置和数据库未修改。
- 最终全量878/878通过（正常本机OAuth回环权限），TRX：`tmp/codex-context-validation/tests/codex-context-final.trx`；首次沙箱877/878，唯一失败为既有OAuth本地监听权限。WinUI自包含发布和版本门禁通过；既有MainPage WMC1506、测试三条CS8602警告保留。无数据库迁移。
- 按用户2026-10-03明确要求，v0.40.0已完成本地提交，保留全部候选改动和验证证据；当前分支`codex/codex-context-portability`，尚未部署，不清理旧安装包。下一步仍需要失败回合脱敏请求形状/安全wire捕获或新版可复现回合，不默认开启正文日志。
- 候选安装器仅编译、未运行、未安装；最终文件信息见下方候选产物记录，不代表事故已闭环。

## 候选产物记录（v0.40.0）

- 安装器：`artifacts/LLMGateway-Setup-0.40.0.exe`，FileVersion `0.40.0.0`，81,342,620字节。
- SHA-256：`353F7B88B69AE47EF46EB11940B45E5C7C1F3F96E7A5BBE53D1D0B451B7C7F8D`。冻结源码后再次构建成功，Release、自包含发布及版本门禁通过。
- 仅编译、未运行、未安装，生产实例未替换。原始400未闭环；本轮按用户要求提交源码，不删除更早安装包。

## 当前交付状态（v0.39.1 源码主线）

- 外层竞争池ListView和两组成员ListView去除默认Border、Padding及ItemContainer间隔，卡片左右黑线和多余空白消失；池名称下摘要行已删除。
- 底部未知能力、内部调用、删除、启用改为左对齐单行，标签与开关同排。拖动图标`IsHitTestVisible=false`，不拦截原生列表拖拽；两组继续启用CanDragItems/CanReorderItems/AllowDrop，DragItemsCompleted按集合顺序保存Stage/Priority并热重载。
- 本轮只改App XAML与交互，无迁移。WinUI Release自包含发布和版本门禁通过，保留既有MainPage WMC1506警告；全量测试862/862，TRX位于`tmp/race-pool-card-validation/0.39.1-full/`。
- 安装器`artifacts/LLMGateway-Setup-0.39.1.exe`，FileVersion`0.39.1.0`，81,345,248字节，SHA-256`893B32E85CDCD6B92C6D2412C83CA71E0BC10BA392CBF66DBFC2714B43F09357`；仅编译校验，未运行、未安装、未替换生产实例，未push。当前环境仍无Computer Use/node_repl，不宣称拖动或安装后截图验收。

## 历史交付状态（v0.39.0 源码主线）

- 竞争池编辑页移除成员控件、未知能力、内部调用与保存时的成员重建；编辑现有池原样保留成员，新建池成员空且默认停用。两组添加改为可搜索、按供应商分组的复选模型卡片，支持批量添加和跨组去重。
- 池卡片按组展示成员，删除成员开关并在原位置放组内拖动排序手柄。点击卡片非交互区域进入编辑，删除按钮、添加按钮、成员列表和开关阻止冒泡。底部操作同排顺序为未知能力、内部调用、删除、池开关；原提示改为默认收起的带圈i说明。
- 移除最后一个竞争成员会自动停用池，空池不能手动启用。数据迁移`202610030021_EnableRacePoolMembers`将既有成员统一置为启用；不改表结构，历史请求和账本不改写。
- 相关定向测试53/53；全量测试在受限环境861/862（仅既有OAuth回环监听权限失败），以正常本机权限复跑862/862，TRX位于`tmp/race-pool-card-validation/full-privileged/`。代码侧变更没有新增测试失败。
- 正式WinUI Release与0.39.0自包含发布/版本门禁通过，保留既有MainPage WMC1506警告；隔离RacePoolUI预览构建0警告/0错误。当前环境不能调用Computer Use/node_repl，本轮未做截图、真实点击、拖动或安装后桌面验收。
- 安装器`artifacts/LLMGateway-Setup-0.39.0.exe`，FileVersion`0.39.0.0`，81,371,538字节，SHA-256`4D3380C728094466FCDCD3D5A4CB2CC3FFA146CB1AAC934D392A0FDC6A67E5DA`；仅编译校验，未运行、未安装、未替换生产实例，未push。

## 历史交付状态（v0.38.1 源码主线）

- 根因是RacePoolEditorDialog创建两个ComboBox后没有首次调用RefreshAvailableChoices，候选为空但添加按钮启用。现在在ShowAsync前初始化；SelectionChanged控制按钮，仅选中有效候选才可添加。添加/移除继续同步两组并排除重复。
- “允许未知能力”和“允许内部调用”改为等宽两列，不改默认值与保存逻辑。版本源与两份manifest同步0.38.1，无迁移，未触碰生产实例/用户库，未安装或push。
- 竞争池/UI规则定向测试28/28，TRX位于`tmp/race-pool-editor-validation/tests/`；未运行本轮全量测试。这些测试不等同于WinUI点击回归。Computer Use初始化仍返回`node_repl is unavailable for this model`，本轮不宣称截图、真实点击或安装后UI验收。
- 正式WinUI Release、自包含发布与版本门禁通过，保留既有MainPage WMC1506与测试三条CS8602警告。首轮受限发布停止后，以正常本机权限重新发布成功。安装器`artifacts/LLMGateway-Setup-0.38.1.exe`，FileVersion`0.38.1.0`，81,317,016字节，SHA-256`7FF9DD22D3CBFDC7123DB10DF9E53CBBD0893DAC3E6B480EBFE880B3820041C2`；仅编译校验，未运行或安装，没有清理旧安装包。

## 历史交付状态（v0.38.0 源码主线）

- 每池一个自定义公开模型ID；成员引用既有ProviderModel，不再按成员显示/创建池映射。竞争组按首个有效输出获胜，全部失败后才启动保底组；保底支持Priority串行或并行竞争，成功后停止后续串行尝试。成员模型/供应商启用状态与请求能力在执行前过滤，普通Direct保持单映射、不自动Failover。
- 两组首输出期限默认30秒、范围1–86400秒，包含供应商并发闸门等待。候选发布winner前解除首输出期限，供应商完整请求超时与客户端取消保留；客户取消不进入保底。非流式下游内部按流式TTFT竞争并缓冲完整响应，失败后可保底；已交付流式结果不得切换、追加JSON错误或伪造完成，断流记失败并Abort。
- CandidateTransport复用Direct供应商适配器，包括Chat/Responses/OAuth协议、凭据和可选旧成员上游ID覆盖；使用有界Pipe且在写首帧前唤醒reader，避免大于64KiB首帧背压死锁。共享Chat→Responses完成正文修为规范output_text内容对象，MeaningfulOutput补工具arguments结构递归，纯工具调用可赢、协议噪音仍不计首输出。
- Responses池使用既有工具名称转换、有界且按本地凭据/池分区的无状态续聊重放，缺失历史409，不把previous_response_id发给随机winner。Codex目录按成员共同能力和最小上下文声明池；池保存/启停/删除按既有集成门禁在热重载后刷新目录。
- 内部复用每池默认关，开启才进入灵感评审/合并及MCP视觉的内部候选；可信进程内入口复用相同执行链，不依赖Local API Key、不开放HTTP鉴权绕过。关闭后保留已保存选择并明确不可用，不自动切换选择。
- SQLite migration `202610020020_RacePoolFallback`；原池公开ID和成员顺序保留，原成员归Competition、保底空；已有内部引用的池保留复用。SaveRacePoolAsync单事务保存池/映射并验证引用和ID冲突，改公开ID只同步匹配的Inspiration.ReviewModel/Mcp.VisionModel。上游尝试新增PoolStage/FailureReason；每调用只记一次逻辑请求，保留已启动的竞争/保底尝试、已知usage/成本，不伪造未知用量。
- 最终正常本机回环权限全量 **862/862**，TRX `tmp/race-pool-validation/final/WindZero_LAPTOP-EEROLNCA_2026-10-02_17_11_42_net10.0.trx`。受限环境此前859/860，仅既有OAuth监听权限失败；之后加入2个100KB首帧回归。覆盖串行/竞争保底、首输出期限解除、客户端取消、断流不切换、非流式断流保底、同供应商gate释放、清理异常账本、工具/续聊、旧库迁移和事务改名。保留既有CodexCompactionTests三条CS8602警告。
- 正式WinUI Release、自包含发布、XBF/PRI/运行时及版本门禁通过，保留既有MainPage WMC1506警告；两份应用manifest、README与统一版本源已同步。安装器 `artifacts/LLMGateway-Setup-0.38.0.exe`，FileVersion `0.38.0.0`，**81,359,414字节**，SHA-256 `CA9304D4D0761F08561C361F999B2B29B315843988BEAF592A974FAD35B0662F`。仅编译、未运行/安装；没有清理旧安装器。
- 隔离WinUI预览链接实际RacePoolEditorDialog源码并使用tmp/race-pool-ui-preview/fixture-data假数据，构建0错误/0警告，启动后已关闭。Computer Use入口返回`node_repl is unavailable for this model`，未完成截图/点击保存/宽窄主题验收，不把编译或进程启动称为UI实测。未启动生产App、核查当前运行版本、迁移用户库、调用真实供应商或真实Codex；用户部署后仍需新会话验收，pool replay缓存不跨进程保留。
- 本地功能分支 `codex/race-pool-fallback`，不push、不改写原历史。设计与限制见 `docs/race-pool-upgrade-20261002.md`；网上主源搜索本轮无可用结果，未据此声称外部证据。

## 历史交付状态（v0.37.2 源码主线）

- 本轮只读 `GET /` 确认生产已是0.37.1，进程路径 `D:\LLM Gateway\LLMGateway\LLMGateway.exe`，不是旧交接中的0.37.0。本轮不运行安装器、不停生产实例、不修改用户配置或历史数据库。
- 独立随机端口与独立数据目录、使用已存CommandCode加密凭据的真实单变量对照：工具首次返回完整completed；原生previous_response_id续聊400，完整历史200。接入历史重放后发现本轮instructions被插在function_call与结果之间，同样400；仅移至开头便200。丢弃reasoning或调用条目id的对照均200，未以这些猜测为依据删字段。
- `ResponsesEndpoint` 对精确CommandCode主机的Responses路由开启既有无状态重放，保留缓存限额/TTL/凭据分区/跨路由隔离；`CommandCodeResponsesRequestNormalizer` 仅在有function_call_output时稳定前置直接system消息（developer沿用旧转换），其余项和正文不变。最终真实首次调用、previous_response_id工具续聊和完整历史续聊全部HTTP200、收到response.completed。
- `ResponsesProxy` 之前仍有独立120秒响应头期限，与CommandCode至少300秒及显式不限时冲突；现设InfiniteTimeSpan，由端点供应商CTS统一控制。普通供应商1秒超时仍504，不限时仅由客户端取消产生499，新增端点回归覆盖。
- 实际Codex CLI 0.159.2经最终隔离网关、CommandCode DeepSeek-V4.1-Flash max两轮完成，exit0/turn.completed、无重连/invalid_request，工具调用及拒绝结果回传均成功。只读Get-Location被CLI自身执行策略拒绝，不能声称shell命令执行成功。首次旧形状复验出现重连/502，最终验收不代表消除任意网络或上游故障。未改真实Codex配置。
- 无数据库迁移。最终定向 **60/60**、全量正常本机权限 **807/807**，TRX `tmp/commandcode-validation/tests/commandcode-targeted-final.trx`、`commandcode-full-local.trx`。受限环境805项时仅既有OAuth回环监听权限用例失败，提升权限后的最终全量无失败；保留既有CodexCompactionTests三条CS8602警告。研究与命令/证据见 `docs/research/commandcode-responses-followup-2026-10-01.md`。
- 正式Release、自包含发布、XBF/PRI/运行时与版本门禁通过，保留既有MainPage WMC1506警告。安装器 `artifacts/LLMGateway-Setup-0.37.2.exe`，FileVersion `0.37.2.0`，81,252,077字节，SHA-256 `1D974BE0E67E2DE477B6500F38F14E9C7257A8A04E734F560CB70BC2A5B9C98F`；仅编译、未运行或安装。最终GET确认生产仍0.37.1。只做本地提交、不push、不清理旧安装器；安装后用新Codex会话复测，旧previous_response_id缓存不会跨网关进程保留。

## 当前交付状态（v0.37.1 源码主线）

- 本机会话实际错误为工具调用结果回传后的 CommandCode HTTP 400（`invalid request error trace_id: d8215230...`），同时账本记录约10秒的HTTP 504；客户端随后报 `stream closed before response.completed`。公开兼容证据指向 CommandCode Responses 端点拒绝对象/`required` 形式的强制 `tool_choice`，且不适合第一方 `store`/`developer` 形状；10秒配置则正好覆盖其思考回合耗时。
- `ResponsesEndpoint.ForwardAsync` 现在只对精确主机 `api.commandcode.ai` 应用窄兼容层：对象或 `required` 的 `tool_choice` 降为 `auto`，移除 `store`，`input` 直接条目的 `developer` 角色改为 `system`，其余模型、工具、reasoning 和正文保持不变。`UpstreamRequestTimeoutPolicy` 对该主机把已保存短超时按至少300秒执行，`null` 仍不限时。
- 无数据库迁移；未修改其他供应商的Responses透传。依据与数据缺口见 `docs/research/commandcode-responses-compat-2026-10-01.md`。
- 定向 **23/23**、提升本机回环监听权限后的全量 **797/797** 通过；正式 `eng/Build-Installer.ps1 -SkipRestore` 完成 Release、自包含发布、XBF/PRI和版本门禁，安装包 `artifacts/LLMGateway-Setup-0.37.1.exe`，FileVersion `0.37.1.0`，81,219,806字节，SHA-256 `60A6AAF102CE214322F62F5FF0D7537ED0BC40C6A453BB3B28957859775BB200`。安装包仅编译，未运行或安装；当前生产实例仍为v0.37.0，真实CommandCode工具回合需部署后复验。

## 历史交付状态（v0.37.0 源码主线）

- 删除供应商详情目录授权按钮与仅UI使用的处理器，管理文案缩短；保存/管理/获取余额/推算额度统一一行与Padding16,8/Margin0,4，原账户/按钮可见性仍沿用，不清理独立SIWC服务或已存授权。
- 灵感创建、展示、编辑附图要求单击预览/双击复制，双击必须取消首次单击待预览并防冒泡；成功复制当前窗口右下角toast，失败不可显示成功。图片数据/删除/粘贴/文字复制在审规则保持。
- 评审强制外层JSON review/priority，优先级必须P0-P3，review正文为Markdown三标题；schema与本地校验两层约束，非法结果不写完成、不覆盖已有优先级；历史阅读兼容。删除成功后长说明/参考文件列表，保留失败反馈。无数据库迁移。
- 依据见 `docs/research/inspiration-gestures-review-contract-2026-10-01.md`。全量测试 **783/783**（本机回环权限），记录 `tmp/inspiration-0.37.0-tests/WindZero_LAPTOP-EEROLNCA_2026-10-01_16_02_19_net10.0.trx`；覆盖非法/缺失优先级、重复字段、Markdown标题顺序、代码围栏/行内代码与标记语言、请求schema及附图请求。保留既有测试CS8602警告。
- 原生供应商隔离窗口直接提取生产XAML、复用QuotaRing/ProviderQuotaText；Computer Use验证400 DIP深色、680 DIP浅色两种组合，保存/管理/获取余额/推算额度均完整同一行，高度37 DIP，宽度随文案变化。标题更新时间和重置完整时间仍正确。
- 原生附图隔离窗口链接生产AttachmentImageInteraction，不读用户数据库；创建使用内存PNG，展示/编辑使用固定PNG文件。三个阶段单击均显示完整等比预览，双击均复制成功且取消待预览，剪贴板实际解码192×120；成功toast自动隐藏，缺失文件只触发失败提示、不增加成功数。最后确认根布局右下角toast与双击后无预览。验收发现的小窗口预览裁切已在生产实现修复，按可用空间等比缩放；临时夹具资源和toast行跨度问题仅在tmp修复。
- 最终正式Release、自包含发布、XBF/PRI与版本门禁通过，0错误，保留既有MainPage WMC1506警告。安装器 `artifacts/LLMGateway-Setup-0.37.0.exe`，FileVersion `0.37.0.0`，81,232,669字节，SHA-256 `D7187AF4BEB7C6CB5BA001C6A635BE2D1D0449B6CE43B0135DDB98C8EEA74A70`；只编译，未运行或安装。预览尺寸修复后的最终包以上述哈希为准。
- 本轮只读GET确认当前用户实例0.36.3；未更换生产实例、操作用户灵感、迁移数据库或调用真实评审模型。隔离窗口与自动化通过不等同于安装后生产页面/真实模型验收。上游不支持schema或未遵守格式时评审明确失败，已有优先级保留；无自动重试。本轮仅本地提交，不push。

## 历史交付状态（v0.36.3 源码主线）

- 用户截图“推算额度”并未删除：原横向StackPanel同时放保存/账号/目录授权/余额/推算按钮，窄卡片将后两项挤出可见区域。“获取余额/推算额度”现在独立第二行，沿用全部既有handlers/visibility/disabled状态，不采用此前首布局崩溃的WrapGrid。
- `ProviderQuotaText`负责格式：标题Run显示 `（更新时间：yyyy-MM-dd HH:mm:ss）`，OAuth5小时/周重置倒计时显示 `下次重置:倒计时（yyyy-MM-dd HH:mm:ss）`，按本机本地时间，剩余不足一分钟向上取整，已过重置显示即将重置但仍保留实际时间。正常更新时间不再占底部正文，加载/缓存刷新/失败状态仍保留；刷新失败保留上次成功标题时间，切换供应商清空标题。
- 授权模型列表按钮的本机实现是独立SIWC目录授权，凭据DPAPI另存，仅用于获取模型目录；当前CodexOAuth模型目录另有已登录账号backend回退，所以日常已能获取列表时不需要重新授权。本轮仅解释此功能，未改变授权实现/权限，未点击真实授权、余额或推算接口。
- 改动仅App展示、版本与文档，无数据库迁移。本轮不为简单文案/布局镜像添加测试；未运行全量测试，不自动安装/停止当前用户实例，不push。
- 隔离原生WinUI预览直接提取生产 `QuotaReferenceSection` 与 `ProviderDetailActionsPanel` XAML、复用生产QuotaRing及ProviderQuotaText，固定模拟数据不读用户账号。Computer Use实际检查400/680 DIP窗口和深/浅主题四种组合：标题更新时间、两条重置时间完整；周重置行在窄窗自动换行；获取余额/推算额度在第二行完整可见（推算按钮82×33 DIP，行内右端172 DIP）。夹具的名字作用域、动态XAML类型注册、诊断LayoutUpdated循环和静态背景问题已仅在tmp修复；不将夹具截图称为安装后生产验收。
- 正式 `eng/Build-Installer.ps1 -SkipRestore` 完成 Release、自包含发布、XBF/PRI与版本门禁；0错误，保留既有WMC1506警告。安装器 `artifacts/LLMGateway-Setup-0.36.3.exe`，FileVersion `0.36.3.0`，81,224,419字节，SHA-256 `F17C1F317CAE06DD6F7895C9EE426019C50CF62F531174976B231AB745A6843C`；只编译、未运行或安装。本轮只读GET显示生产0.36.2，源码/安装包0.36.3仍需用户部署。

## 历史交付状态（v0.36.2 源码主线）

- 当前生产版本本轮只读GET确认是0.36.1；保存的OpenAI和商汤超时均10秒。只读查询最近20条OpenAI请求，全部504，耗时10015～10338ms，未获得output usage。截图中的缺response.completed由网关提前取消解释，不归咎于客户端网络。
- CodexOAuth执行策略将已配置的短推理超时提升至至少300秒，保留更长与null不限时；CodexResponsesClient命名HTTP客户端改为无限超时，由provider策略及客户端取消控制期限。原生Responses每段写入后FlushAsync，原始字节保持，不制造完成事件。上游无终结/断流/取消仍按既有tracker判断，不把200当成功。
- 商汤内置Responses只清理input数组直接对象的internal_chat_message_metadata_passthrough，无论null/object值；不递归删除content和arguments业务JSON。默认其他供应商与CodexOAuth仍原样透传该字段。
- Responses新账本写canonical exposed.PublicModelId；App统一标题解析兼容已保存alias，显式映射/竞争池优先，implicit ID按目录命名规则重算，最后按已保存attempt恢复provider/model名称；不改历史DB与协议响应model。
- 当前已保存凭据仅复制加密provider/OAuth配置到忽略目录的独立临时库，生产数据未写入；临时随机Local API Key只在进程环境中使用。GPT-6.1 Sol两次真实SSE HTTP200/completed（4303/3034ms，首段2070/1839ms），flash-lite HTTP200/completed（1825ms，首段1418ms），deepseek-flash HTTP429未完成。不得把flash-lite通过等同deepseek-flash恢复。
- 实际桌面端bundled Codex CLI经独立CODEX_HOME与修复临时网关：Sol和flash-lite均exit0、turn.completed、答复标记命中，无重连、无私有字段错误。PATH里的npm Codex缺可选平台依赖，未重装；用已安装桌面端codex.exe继续完成验证。没有更改当前Codex配置或现有聊天。正式CLI验收限短文本对话，不宣称本轮全部工具往返/截图。
- 首轮全量768/768，含模拟11秒响应在保存10秒超时下完成、SSE阻塞读取前flush、严格商汤私有字段和日志名称测试。日志resolver随后补两例，最终结果和包交付尾注随后记录。无migration，不自动安装/停止生产实例，不自动push。
- 协议依据与数据缺口见 `docs/research/codex-reconnect-sensenova-titles-2026-10-01.md`。
- 最终验证：全量 **770/770**（本机回环权限），结果 `tmp/codex-reconnect-tests/codex-reconnect-0.36.2.trx`；正式WinUI Release与自包含发布、XBF/PRI、版本门禁通过。初次SkipRestore因临时探针还原缺win-x64资产失败，正式脚本重新还原后成功；存在既有WMC1506警告。
- 最终安装器 `artifacts/LLMGateway-Setup-0.36.2.exe`，FileVersion `0.36.2.0`，81,184,690字节，SHA-256 `E2E1569E319C08D519882B63E737685F987CC197060D081821B362D8EC5C9F3B`；只编译，未运行/安装。生产仍0.36.1，未做新版生产UI截图。上一轮0.36.1修改独立检查点 `bf52fc7` 已保留；本轮本地提交，不push或清理历史安装包。

## 历史交付状态（v0.36.1 源码主线）

- Codex 第三方兼容实测发现 Chat Completions 上游的结构化输出稳定复现 `json_schema response_format requires a json_schema object`：Responses 扁平 `text.format` 被按 Chat 嵌套 `response_format` 解析。`OpenAiProtocolAdapter` 现在按方向转换，保留 `name/schema/strict`，同时兼容已嵌套输入。
- 真实运行中的0.36.0网关复现：DeepSeek 结构化输出200，火山方舟/Seed-2.1-Turbo、阿里云百炼/Qwen3.8-Flash、小米MiMo/MiMo-v2.6-Flash均422。修复源码新增定向回归；未改安装中的0.36.0实例，因此生产端修复尚未部署验收。
- Codex 0.159.2 经8317实测：文本、SSE、函数工具调用与 `function_call_output` 回传、Vision、gzip/zstd、`/v1/models` 与 `/v1/models/codex`、三个第三方模型文本、跨上游 `previous_response_id` 续聊均通过；Codex 23项原始工具声明请求200并完成。
- 验证：协议定向34/34、相关回归315/315通过；全量745/746通过，唯一失败为沙箱内既有 OAuth 回环监听权限用例。正式 Release 构建0错误、6条既有警告。无 schema migration、无 UI 改动，未重启或替换用户实例。
- 安装器 `artifacts/LLMGateway-Setup-0.36.1.exe`，FileVersion `0.36.1.0`，81,187,777字节，SHA-256 `5240A7E8CC9EC193448AEB4F4C7D3B9112B1DA522391C2D4859AB0FAFE947696`；只编译、未运行或安装。

## 历史交付状态（v0.36.0 源码主线）

- 外置侧栏新增成本页，最近12小时全网关统计为半开窗口 `[now-12h, now)`，SQL限定时间只读一次、不截断最近10000条，排除两类 `test-` 标识。卡片固定总量/成本、缓存/命中率、输入/输出、速度/成功率；输入包含缓存、总量不重复相加。消耗覆盖所有实际尝试，成功率只算逻辑 `Succeeded` + 2xx，速度复用加权指标。未知数据不假零，部分已知成本语义以tooltip说明。
- 峰谷按DeepSeek官方北京时间工作日09–12/14–18及周末/节假日规则；2026假期来自国务院办公厅正式通知。春节首日跨9天的切换已补回归；未知年度/跨未知年度不虚构结果。用户文案为“梁文峰/梁文谷”。
- OpenAI额度通过原有本地管理接口和已存账户绑定快照，UI不读取OAuth access token。Antigravity仅预留UI、不读取凭据、不发限额请求。统计10s/额度60s/时钟1s，成本页隐藏或侧栏最小化时取消；恢复刷新，防止过期任务覆盖。
- 6.1 Sol以已保存同一未过期Codex凭据、同请求/档位/端点真实A/B：0.156.1为HTTP400且拒绝模型，0.159.3为HTTP200、有文本及response.completed。因此内置目录/推理兼容标识统一0.159.3，保留高级显式profile；不将SIWC目录token移入推理。正式运行配置+CodexResponsesExecutor+CodexOAuthModelTestService真实Text/Streaming/ToolCalling/Vision均Passed，不写生产账本或模型能力。
- 模块分工：子代理实现App/统计与时钟，主代理修复推理标识、真实验证、格式与安全回归并整体验收。首轮全量742/742；最终UI/发布包/远端结果随后追加。无schema migration；未自动安装或重启用户实例，取消关机仍有效。
- 研究依据见 `docs/research/sidebar-cost-sol-2026-10-01.md`。源码、构建、安装、真实后端探针与Codex桌面会话验收分别说明，真实探针通过不意味着用户已安装此版本。
- 最终全量回归 **745/745**，记录为忽略目录 `tmp/sidebar-cost-test-results/sidebar-cost-0.36.0-final.trx`。正式WinUI Release、自包含发布、版本与XBF/PRI门禁通过，0错误/3条既有CS9113/WMC1506警告；测试另有3条既有nullable警告。首次安装包SkipRestore缺Server RID assets，完整restore重建后成功，不涉及源码修复。
- 原生隔离成本页链接生产页面/额度卡，使用模拟数据而非生产数据库：宽窄窗口、320 DIP最小内容宽度、深浅色、卡片顺序、长供应商名换行、额度圆环与Antigravity无百分比占位均已观察。空数据Token/成本为0、命中率/速度/成功率为“—”；切走tab超过60秒统计和额度计数保持不变，Antigravity请求计数恒为0。最初夹具把物理像素当DIP，修正夹具DPI缩放后复验；生产侧栏已有最小宽度缩放，未修改它。不等同于已安装版侧栏完整导航、真实账号额度或Codex桌面会话验收。
- 安装器 `artifacts/LLMGateway-Setup-0.36.0.exe`，FileVersion `0.36.0.0`，81,194,967字节，SHA-256 `634502414C1CB63BEE7AF3033B7EE240CD8865B31993D59276BBC71AA492D9B2`；只编译、未运行或安装。用户生产实例未停止，凭据与配置未修改；取消关机有效。远端和安装包保留结果另记尾注。
- 隔离原生生命周期补验：延迟30秒且忽略取消的旧任务全部返回后，InFlight=0、Cancelled=3，总量仍为新结果13.2K而非旧999M。隐藏窗口前后Stats=13、Quota=5、Antigravity=0保持一致；恢复窗口再次刷新。隔离窗口已关闭，没有操作用户生产窗口；独立最小化动作和生产导航未现场验收。
- 交付尾注：实现提交 `099fffb52726df5bcfc949721a0c018f1e6476d9` 已同步私有GitHub分支 `codex/sidebar-provider-card-polish`，精确远端指针核验一致。仅本次命令使用OpenSSL TLS后端并保留证书校验，未改全局配置。核验后先预览，仅将 `LLMGateway-Setup-0.34.4.exe` 移入Windows回收站，可恢复；保留0.35.0/0.36.0，源码历史、用户数据库和凭据不动，忽略目录临时探针与安装包未上传。本尾注另作独立文档提交。

## 当前交付状态（v0.35.0 源码主线）

- 当前灵感评审请求使用多模态 user content 附带当前条目附图；只读原始快照的本机附件、限制格式/长度/解码/像素和最终请求体大小。无图仍使用字符串，无效附图明确失败。原有评审提示、结果解析、优先级与并发修改检查保留，无数据库迁移。
- 供应商批量测试范围选项横排，摘要去勾叉、名称/结果分行；Expander横向Stretch且内容换行，ScrollViewer到内容区右缘、文字与卡片保留右侧间隔。调度和结果保存不改。生产构造器提取为 `ModelTestPresentation`，独立忽略目录验收窗口链接同一文件。
- 原生 Codex/直接 Responses 响应只以完整完成事件/JSON状态认定成功；完成后取消或上游尾部断流保留成功与已捕获usage。完成前断开、失败/不完整事件、缺终结、HTTP错误、超时仍按失败/取消处理。成功写入响应流不是客户端收件确认；已发HTTP200时协议失败用账本502记录，不修改已经发出的HTTP状态。未改历史请求记录。
- 官方资料与边界见 `docs/research/review-images-responses-accounting-2026-10-01.md`。两位子代理负责附图/UI实现，主代理完成账本及整体验收，另经只读审阅修正媒体类型大小写及事件type冲突。
- 初轮全量712/712、正式WinUI Release 0错误/3条既有警告，隔离UI窗口构建0错误。Computer Use应用启动授权超时，没有本轮桌面截图，不宣称布局已在实际窗口验收。没有启动用户网关、读取真实账号令牌/附图或发起真实推理，也未自动安装/重启。最终测试与包交付尾注随后追加。
- 最终回归 **713/713**，记录于忽略目录 `tmp/review-images-accounting-test-results/review-images-accounting-0.35.0-final.trx`；新用例检查真实端点路径最终账本而不只独立tracker。测试临时SQLite池可能锁住清理文件，夹具清理不覆盖协议断言，未碰用户DB。正式生产ScrollViewer显式 `HorizontalContentAlignment=Stretch`（核实WinUI默认Left），该最后UI修正包含于重编译的最终安装包。
- 最终自包含发布/版本/XBF与PRI门禁通过。安装器 `artifacts\LLMGateway-Setup-0.35.0.exe`，FileVersion `0.35.0.0`，81,150,228字节，SHA-256 `ECFEA05587F02B8097C53A5F7829749CB7627F741DCFCC7A3C709A154530B9F8`；只编译、未运行或安装。首轮安装包未包含最后一行ScrollViewer Stretch设置，已在同名本轮包上重新构建，最终仅以上述哈希为准。
- 实现提交 `f9bd34c59c61fc3225f01224578913d25eeceb7d` 已同步私有 GitHub 分支 `codex/sidebar-provider-card-polish`，精确远端指针核验一致。仅命令级使用OpenSSL TLS后端，保留证书验证、未改全局配置。远端核验后预览，仅将 `LLMGateway-Setup-0.34.3.exe` 移入Windows回收站，可恢复；保留0.34.4/0.35.0，用户数据与临时验收文件未上传，Git历史不清理。此尾注作为独立文档提交同步。

## 历史交付状态（v0.34.4 源码主线）

- 用户样例正文是 Markdown，外层是 JSON 风格的存储包装；样例中账本/Responses 修复要求仅为被展示内容，没有执行。只修改 `InspirationPage` 的只读评审正文与新增 App Markdown 解析/渲染器，未改服务层、评审生成/存储、用户优先级、评审按钮锁定规则、凭据和模型配置，无数据库迁移。
- 使用 Markdig 1.4.0 AST 映射原生 `RichTextBlock` 的 `Paragraph`/`Run`/`Hyperlink`，支持 Markdown 基本排版及既有三段中文标题，自动换行、选中复制和“复制评审原文”。原文保留，未评审/失败保持纯文本及原有灰化。HTML/脚本不执行，图片只显示 alt、不下载；仅无 userinfo 的显式绝对 HTTP(S) 地址可点击，其他地址显示文本。超过64K字符或嵌套深度上限回退完整纯文本，不截断；不是完整 GFM 表格或 HTML 渲染器。
- 自动化：解析器定向10/10，主代理全量 **680/680**（本机回环监听权限），最终结果位于忽略目录 `tmp/markdown-test-results/markdown-0.34.4-final.trx`。最终审阅限定只启用删除线扩展，普通 `++`/`==`/上下标符号保持原文，并再次全量通过。WinUI Release 0错误、3条既有CS9113/WMC1506警告。BSD-2-Clause 版权/许可列入 App 发布内容。
- 桌面：忽略目录 `tmp/markdown-ui-smoke` 建立独立 WinUI 窗口，链接生产 parser/renderer，无数据库和 Kestrel。以用户提供的长正文确认宽/窄窗口段落换行、加粗/代码/列表、深/浅色显示及右键复制原文完全一致。测试窗口主题资源取值错误曾造成浅色黑字黑底，修正测试窗口为与生产同类 ThemeResource 后复验正常，生产页面背景未改变。未操作用户的生产侧边栏，没有自动安装/重启，已安装版完整页面点击仍需用户更新后验收。
- 官方研究、支持范围及安全边界见 `docs/research/inspiration-review-markdown-2026-09-30.md`。安装器与精确远端同步信息追加于本版本交付尾注。
- 桌面边界：宽/窄窗口及深浅色样例排版、菜单和原文复制一致性已有实际截图/控件状态证据，长文本部分滚动已观察到；最后一次工具返回了与所选验收窗口不一致的截图，停止进一步界面输入，因此不宣称最后一屏完整滚动、跨段选中复制或生产侧栏页面已验收。隔离测试窗口可能仍保留，用户生产窗口/数据库未被操作。
- 发布：最终 WinUI 自包含发布及版本/资源门禁通过，新增 `Markdig.dll` 和 `ThirdPartyNotices/Markdig-LICENSE.txt` 均已核实包含。安装器 `artifacts\LLMGateway-Setup-0.34.4.exe`，FileVersion `0.34.4.0`，81,131,879字节，SHA-256 `B329B72AF1FE76638232695599FE9EB41B1DDFDF8A977873788B695CE25620EA`；只编译、未运行或安装。
- 交付尾注：实现提交 `ef56bfa9643b25e9c5b39ef2c508e16edfd4ea96` 已同步私有 GitHub 分支 `codex/sidebar-provider-card-polish`，精确远端指针一致。首轮 Windows schannel TLS 握手失败，仅本次命令使用 OpenSSL TLS 后端（保持证书校验、未改全局 Git/代理设置）后成功。远端核验后先预览，仅将 `LLMGateway-Setup-0.34.2.exe` 移入 Windows 回收站，可恢复；保留0.34.3/0.34.4。用户数据库、凭据、忽略的 UI 测试窗口和安装包未上传，源码历史保留。

## 历史交付状态（v0.34.3 源码主线）

- Responses 的视觉测试输出上限从 32 调整为固定 512，普通 Chat 仍为 32；共用实际协议判定，既有商汤强制 Responses 与自定义模型 override 保持一致。空答案且 finish_reason=length 明确预算耗尽，维持 Inconclusive。没有改测试并发、供应商协议或自动重试策略。
- 基础 Text/Streaming/Tool/Vision 遇 429 使用白名单 TPM/RPM 诊断，非 JSON/error:null/数字 code/根数组均不回显任意上游正文；保持 Inconclusive，既有 UI 不会将其采纳为 Unsupported。凭据、模型能力与用户配置不改，无数据库迁移。
- 使用已保存的内置商汤 Key 做有限请求，仅内存解密、固定官方 HTTPS 主机、不保存完整正文。相同 flash-lite 图与提示，上限32时 output=32/reasoning=32且无答案，512时 completed/output=96/reasoning=88且正常回答；修复后实际 ModelTestService Vision Passed。之前 Text/Tool 成功证据保留，不重复整批。
- DeepSeek 的8 Token Responses 不满足最小16限制，不能与 Chat 成功作对照结论；同预算16/256的两种协议随后均429。停止连续探测、间隔数分钟后单独真实 Text 复验仍 EndpointRPMExceeded。DeepSeek 可用性仍被供应商侧限额阻挡，不把诊断改进当成上游调用已修复。研究记录：`docs/research/sensenova-vision-budget-rate-limits-2026-09-30.md`。
- 当前运行版 GET / 核实为0.34.2，未替换用户实例；0.34.3不自动安装或重启。无 UI 布局变更，未做新版桌面点击验收。
- 验证：子代理先完成商汤路由定向17/17，主代理补充Chat截断与Vision 429边界后最终全量 **670/670**（本机回环权限）；测试构建有3条既有CodexCompactionTests nullable警告。WinUI Release/自包含发布0错误、3条既有CS9113/WMC1506警告，版本与发布资源门禁通过。
- 安装器 `artifacts\LLMGateway-Setup-0.34.3.exe`：FileVersion `0.34.3.0`，80,593,320字节，SHA-256 `F270EAFA6D6019A27ABE9AFDC0BB5BA9E34CF71AE2F801D04D6E891F75C1FF4F`；只编译，不运行/安装。远端核验与安装包保留结果另记于交付尾注。
- 交付尾注：实现提交 `e38b22f8bc93cc8e4415953f3c0e96723c96c1bc` 已同步私有 GitHub 分支 `codex/sidebar-provider-card-polish` 并核验精确远端指针。预览后仅将旧 `LLMGateway-Setup-0.34.1.exe` 移入 Windows 回收站，可恢复；保留0.34.2/0.34.3，源码历史和用户数据库未动。该交付只完成视觉测试与安全诊断修复，不宣称解决 DeepSeek 上游 RPM 限流。

## 历史交付状态（v0.34.2 源码主线）

- 真实内置商汤 `/v1/responses` 成功响应包含 `error:null`，旧转换器误走 error envelope 透传，模型测试读取 choices 时抛 KeyNotFoundException。共享转换器现只在 error 非 null 时判错，正常下游 Chat 也使用同一修复。镜像 JSON 转换和 Chat→Responses SSE 同步判空，真实错误不被吞掉。
- 用已保存内置 Key 做有界真实请求，Key 仅在内存解密、只发往固定商汤 HTTPS 主机；不修改凭据和用户数据库，不保留完整响应正文。修复后实际 `ModelTestService` 的 flash-lite Text/ToolCalling Passed，Vision HTTP 成功但无可判断文本，Inconclusive；DeepSeek 请求仍 HTTP 429/code `RateLimitExceeded.EndpointTPMExceeded`（TPM/RPM 限流），不是本地异常或 401。
- 新增协议、模型测试和本机假上游路由回归；既有目录取消用例改为进入假 handler 后取消，避免 50 ms 墙钟假设导致请求未发出。生产目录服务、模型测试调度、能力声明和供应商配置不改，无数据库迁移。
- 普通下游处理链真实 flash-lite 非流式 HTTP 200，正确返回 Chat choices 和文本；同轮真实 SSE 请求受 HTTP 429 限流，流式成功只完成本机假上游回归，未宣称真实流式验收通过。
- 当前真实运行实例 `GET /` 为 0.34.1（2026-09-30 本轮核验）；0.34.2 包仅构建，不自动安装/重启用户实例。全量测试与安装包摘要如下；研究记录见 `docs/research/sensenova-call-error-null-2026-09-30.md`。
- 验证：协议/商汤路由定向 51/51，最终全量测试 **658/658**（本机回环权限）。首次全量的既有 50 ms 目录取消用例失败，改为信号协调后复跑通过；没有改目录生产服务。WinUI Release/自包含发布 0 错误、3 条既有警告（CS9113/WMC1506），版本与发布资源门禁通过。
- 安装器 `artifacts\LLMGateway-Setup-0.34.2.exe`：FileVersion `0.34.2.0`，80,564,427 字节，SHA-256 `6D89AE5DBA8A62D52EF9808DD0D8830CD81060EB1E996E6A5A3A95BA1EA4E024`；仅编译，未运行或安装。无 UI 变更，未进行新版桌面点击验收；推送与安装包保留结果另记于本版本尾注。
- 交付尾注：实现提交 `0bacccdde71078d60f7d888710c8d94424019fa1` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish`，`ls-remote` 精确指针核验通过。随后预览并仅将旧 `LLMGateway-Setup-0.34.0.exe` 移入 Windows 回收站，可恢复；本地保留 0.34.1 / 0.34.2 安装包，Git 源码历史及用户数据库不动。

## 历史交付状态（v0.34.1 源码主线）

- OpenAI 目录获取恢复无独立 SIWC grant 时的已登录 Codex OAuth 路径；已经授权 SIWC 的账号仍使用独立目录 token，不改变推理授权。目录版本 0.159.2 与推理版本 0.156.1 分开维护，并在实际 `CodexOAuthRuntimeConfiguration` 分离快照，避免内置启用 profile 覆盖目录版本。高级自定义 profile 仍有效。
- 用户授权已保存凭据的真实目录请求：相同 OpenAI token，0.156.1 返回 9 个模型（没有 6.1）；0.159.2 返回 10 个模型（包含 `gpt-6.1-sol`）。修复后用 GatewayHost 的真实依赖注册和持久化配置验收统一目录服务，同样返回 10 个并包含 6.1。没有真实推理或新增 SIWC 授权。
- 商汤内置 Responses / 自定义卡片实际保存 Key 不同：内置原 Key 返回 401/code16，成功自定义 Key 返回 200/9 个模型。用户单独确认后，以并发条件仅更新内置卡片 `ProtectedApiKey`，不动其余列；从 DB 重新加载后通过现有内置客户端真实验收成功，9 个模型。旧退休卡片的数据未动。运行中的 0.34.0 UI 仍可能有旧快照，需完全退出重开或更新新包，避免旧表单重新保存覆盖已修正 Key。
- 定向测试 31/31，全量测试 648/648（本机 OAuth 回环监听权限）；无数据库 schema migration。真实调用记录及官方来源见 `docs/research/model-catalog-live-2026-09-30.md`。
- WinUI Release/自包含发布与版本门禁通过，0 错误，3 条既有警告（CS9113/WMC1506）。安装包 `artifacts\LLMGateway-Setup-0.34.1.exe`：FileVersion `0.34.1.0`，80,577,391 字节，SHA-256 `DD32912626B8303E7B0B3EB7B863F02537736BFC59E13B7B24A4EB68288A0729`；仅编译，未运行或安装。
- 桌面控制被用户 Esc 停止后未再操作窗口。当前安装运行版仍是 0.34.0；新版桌面模型导入和 SIWC 浏览器授权未验收。实现提交 `cafdb0c697d5382f33d654c953d8ada560f24599` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验精确指针；旧安装包清理结果另记于本版本交付尾注，源码及 Git 历史不删除。
- 交付尾注：远端核验成功后，预览并将 `LLMGateway-Setup-0.33.4.exe` 移入 Windows 回收站，可恢复；本地仅保留 0.34.0 / 0.34.1 安装包。数据库凭据、本机运行数据与临时探针均未上传。

## 历史交付状态（v0.34.0 源码主线）

- GPT OAuth 模型发现现使用独立 SIWC 浏览器授权，凭据单独 DPAPI 加密、subject 必须与当前 GPT OAuth 账号一致；目录凭据只发往 OpenAI `GET /v1/models`，旧 Codex OAuth 凭据与 Responses 推理路径不变。首次使用/令牌无效时，更新到本版后在 GPT OAuth 详情点“授权模型列表”，用当前 GPT OAuth 同一账号完成浏览器授权；本轮未调用真实 OpenAI 服务，也未用用户令牌验收。
- 商汤内置目录官方回退请求加入官方示例的 JSON Content-Type；双接口仍 401/403 时，仅显示经过白名单筛选和密钥脱敏的上游 `code`/`message`。此前首请求与通用供应商请求的 URL、Bearer 头和 HttpClient 已核对一致，故该版本只能改善官方回退兼容与诊断，**商汤账户的 401 是否消失仍待用户用新版重试**；若仍失败，请提供新错误完整文案（不要包含密钥）。
- OAuth 安全校验还覆盖回调错误先验 state、多受众 ID token 检查 azp。无数据库 schema 迁移。全量测试 **639/639**（本机 OAuth 回环监听已获准）；WinUI Release 构建 0 错误、3 条警告（既有 `CS9113`/`WMC1506`）。安装器 `artifacts\LLMGateway-Setup-0.34.0.exe`：FileVersion `0.34.0.0`、80,524,236 字节（76.8 MiB）、SHA-256 `F1B20750745BE161836E959F5B13B836E0D9E8A1F607AC735499758E89E0EA23`；仅编译，未运行或安装。实现提交 `e8b4bb47cfef554ef253460a96130e2e183476a2` 已推送并核验 GitHub 私有分支指针；核验后将 0.33.3 安装包移入回收站，本地仅保留 0.33.4 和 0.34.0 安装包，Git 源码历史完整保留。未安装或启动本版。

## 历史交付状态（v0.33.4 源码主线）

- GPT OAuth 模型目录先请求 SIWC `GET https://api.openai.com/v1/models`；若旧 Codex OAuth 凭据返回 401/403，则回退 v0.33.2 使用的 Codex 模型目录请求，成功路径仍保留原目录解析。登录范围、Responses 推理端点与推理请求均不变；没有使用真实 OAuth 令牌验收。
- 非 OAuth 供应商在“添加模型”前会先保存当前详情表单，因此使用当前显示的 Base URL/API Key，而非可能过期的快照；API Key 保存时裁掉首尾空白，与通用供应商创建保持一致。
- 商汤主目录与管理目录仍都曾返回 401。源码对比确认内置首请求与通用抓取请求使用相同 URL、Bearer 头和 HttpClient；新增的目录解析只在 2xx 后运行。未使用真实账号调用，因此商汤仍需在新版中实测，不能宣称已验收。
- Codex OAuth/商汤目录定向测试 24/24；全量测试 619/619（允许本机 OAuth 回环监听）。WinUI Release 构建 0 错误、3 条既有警告（`CS9113`、`WMC1506`）。安装器 `artifacts\LLMGateway-Setup-0.33.4.exe`：FileVersion `0.33.4.0`、76.7 MiB、SHA-256 `77D1D5952DE0A2276BA4083B32F0BADAFD01AA5007512482B3CA94C63C2E76E8`；仅编译、未运行或安装。实现提交 `2b156cf2d453c826756ac59054707c7657fc33e5` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验远端指针；上传后将 0.33.2 安装器移入回收站，目前只保留 0.33.3/0.33.4 安装器，Git 源码历史不变。无数据库 schema 迁移；源码发布不等于已安装，运行实例仍需以实际 `GET /` 核验。

## 历史交付状态（v0.33.2 源码主线）

- 商汤内置 Responses 供应商通过官方 `GET /v1/models` 获取模型。用户确认成功的自定义商汤卡片与内置卡片使用相同 Base URL 和 API Key；对比发现内置目录请求额外指定了 `Accept: application/json`，通用成功路径没有，本版移除该额外请求头。定向回归 2/2，全量测试 612/612（需本机回环监听权限）。真实 API 尚未用新版重试验收。
- “余额”卡片移入限额参考展开区，必须打开限额参考才能看到，再由卡片开关控制详情；OpenAI OAuth 的“获取余额”“推算额度”移至详情页底部，与“保存”“账号管理”同行，并按该顺序显示；更新时间改为“更新时间: …”。
- 无数据库 schema 迁移。WinUI Release 构建 0 错误、3 条既有警告（`CS9113`、`WMC1506`）。安装器 `artifacts\LLMGateway-Setup-0.33.2.exe`：FileVersion `0.33.2.0`、80,422,074 字节、SHA-256 `1B9BE11DD6256493D2D49FF62C95CB006BD144BD6AA53A4C891697DD696F473E`，仅编译未安装。实现提交 `b6c60071aa7b4d9573888e9e410e40b1818d86b9` 已推送并核验 GitHub 分支指针；按保留规则将 0.33.0 安装包移入回收站，本地只保留 0.33.1/0.33.2 安装包，Git 源码历史保留。版本更新后请重试商汤模型获取；只有新版真实请求成功才能关闭运行时验收项。

## 历史交付状态（v0.33.1 源码主线）

- v0.33.1 为商汤内置 Responses 供应商专用 `GET /v1/models` 获取模型，按官方文档用 Bearer Key 并读取 `data[].id`；401/403 提示已改为商汤专属诊断。官方接口在本机账户上尚未真实调用。
- “余额”卡片移入限额参考展开区，必须打开限额参考才能看到，再由卡片开关控制详情；OpenAI OAuth 的“获取余额”“推算额度”移至详情页底部，与“保存”“账号管理”同行，并按该顺序显示；更新时间改为“更新时间: …”。
- 无数据库 schema 迁移。WinUI Release/自包含安装包及版本门禁通过，存在 2 类既有警告（`CS9113`、`WMC1506`）；本轮未运行测试。安装器 `artifacts\LLMGateway-Setup-0.33.1.exe`：FileVersion `0.33.1.0`、80,427,287 字节、SHA-256 `9A54F2EE6BDAC6E54C6D8FC05FE7762CFDD2C7D46263EF0E9BCFEF92CC0AB976`，仅构建未安装。实现提交 `96c7717d77624a3b6c266770c906f6ab9b311545` 已推送并经 GitHub 分支指针核验；0.32.2 安装包已移入回收站，本地仅保留 0.33.0/0.33.1，Git 源码历史保留。商汤账户接口与桌面布局未做运行时验收；需在应用更新后用有效商汤 Key 实测 `/models`，401 会按专属诊断提示检查密钥/Base URL。

## 历史交付状态（v0.33.0 源码主线）

- 商汤新内置卡片改用官方 Responses endpoint；旧两张内置卡片退出供应商列表和运行时路由，既有数据库记录、模型和历史数据保留。非 OAuth 的 Chat→Responses 协议转换方向已纠正，商汤无状态 Responses 会话通过网关已有有界历史回放适配。官方接口依据：`docs/research/sensenova-responses-2026-09-30.md`。
- Antigravity OAuth 旧 10 秒超时导致的 504 改为至少 300 秒（显式无限时不变）；覆盖普通请求、竞争池和模型测试。此项只修复过早取消，不能保证远端一定在 300 秒内完成。
- Codex 第三方目录对中文模型 ID 使用 ASCII slug、保留原显示名，旧配置刷新时映射并支持恢复；第三方目录显式声明 `effective_context_window_percent` 与编辑页上下文窗口。仍需更新程序、刷新模型目录并重启 Codex，新旧进行中的会话实际显示/重连行为尚未桌面验收。
- 余额卡片移入限额参考顶部，可单独开关并手填自定义 HTTPS 接口。仅手动点击时使用 Bearer 密钥；无自动请求。URL 与返回字段有限验证，不保证任意供应商余额接口都兼容。
- 无数据库 schema 迁移。模拟上游已验证商汤 Chat→Responses、Responses 历史重放、流式转换及旧卡片退出路由；全量测试 610/610（含本机 OAuth 回环监听）。WinUI 自包含发布、安装器及版本门禁通过，3 条既有警告。安装器 `artifacts\LLMGateway-Setup-0.33.0.exe`：FileVersion `0.33.0.0`、80,413,650 字节、SHA-256 `74407878117E4036157B963E61073DEDD293224CA9A48652A0ABC42095C9536C`；仅编译，未安装。真实商汤和 Antigravity 账户、本机 Codex UI、余额接口未调用验收；构建后本机 `GET /` 仍是 0.32.2，非本轮新版。
- 实现提交 `6a69e8190555c95929e11610d7ddede9a8d25ea8` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验远端指针。上传后把 0.32.1 安装包移入回收站，可从回收站恢复；本地只保留 0.32.2 和 0.33.0 两个安装包，Git 源码历史不清理。

## 历史交付状态（v0.32.2 源码主线）

- v0.32.2 排查 OpenCode Zen `deepseek-v4.1-flash` 基础测试 HTTP 401：上游端点与协议匹配官方文档；本机保存的 Zen 凭据为含 17 个空白字符的 18 段文本，无法作为单个 Bearer API Key。Zen/Go 保存时现拒绝此类值，模型测试对旧异常值提前提示；连接测试保留失败状态，基础测试对 401/403 说明密钥被拒。无数据库迁移；脱敏记录见 `docs/research/opencode-zen-401-2026-09-29.md`。
- 定向凭据回归 2/2，全量测试 574/574（本机回环监听权限）；WinUI 自包含发布与版本门禁通过，3 条既有警告。安装器 `artifacts\LLMGateway-Setup-0.32.2.exe`：FileVersion `0.32.2.0`、80,388,820 字节、SHA-256 `11D74EF98B29DDAFCE8C90DD6D248ED374A44D8C8F8FAD609DD1025561CB7A5E`，只编译未安装。真实 Zen 调用待用户在应用中换入专用 API Key 后验证；构建时当前运行实例 `GET /` 为 0.32.1，尚未运行本轮修复版本。

## 历史交付状态（v0.32.1 源码主线）

- v0.32.1 修正 Antigravity 非 Gemini 请求的协议差异：推理默认改用 CPA 的 daily 主机，删除请求体顶层 `stream`，Claude 使用 SSE 路径并将非流式结果聚合，工具模式改为 `VALIDATED`。测试失败时展示规范化上游错误状态，不泄露错误正文。无数据库迁移；调研记录见 `docs/research/antigravity-claude-cpa-2026-09-29.md`。
- Antigravity 定向测试 24/24、全量测试 572/572；WinUI 自包含发布与版本门禁通过，3 条既有构建警告。安装器 `artifacts\LLMGateway-Setup-0.32.1.exe`：FileVersion `0.32.1.0`、80,361,836 字节、SHA-256 `5E7D4EC4B132EAEDD8BCE31B0A08D8FD0C10DA5503729E50CFCE83F019C25823`，只编译未安装。当前运行实例 `GET /` 仍为 0.32.0；真实 Google 账号端到端尚未验收，Gemini 地区限制不在本次修复范围。

## 历史交付状态（v0.32.0 源码主线）

- v0.32.0 新增 Antigravity OAuth 内置供应商：浏览器 PKCE 登录、Google token 刷新、Cloud Code Assist 项目/模型发现，Chat/Responses 请求与流式/工具/图片转换，并复用 GPT OAuth 前端交互。不可删除；首次登录前提示项目初始化与内部接口风险。无数据库迁移；实现参考与验证边界见 `docs/research/antigravity-oauth-cpa-2026-09-29.md`。
- 自动化测试 568/568（包含本机 OAuth 回环监听）；WinUI 自包含发布与版本门禁通过，3 条既有构建警告。安装器 `artifacts\LLMGateway-Setup-0.32.0.exe`：FileVersion `0.32.0.0`、80,357,974 字节、SHA-256 `0BAC896CE87FCD03BD5A7465495F482F991CF7F82456FE4E203CBFE43EF088D8`，只编译未安装。尚未使用真实 Google 账号授权或发起上游推理，也未启动新版本做桌面 UI 验收。此功能依赖未找到稳定公开合同的 Cloud Code Assist 内部端点，应视为实验性适配。
- 实现提交 `7ec0dd235be72b8cab553cc3a7c1e2da7c450510` 已推送至 GitHub 私有分支并核验远端指针；核验后将 0.31.0 安装包移入回收站，本地只保留 0.31.1 和 0.32.0 安装包，Git 源码历史保留。

## 历史交付状态（v0.31.1 源码主线）

- v0.31.1 修复已连接 Codex 后模型上下文目录滞后：编辑模型保存后等待 Gateway 热重载完成，再自动同步静态 Codex 模型目录；运行中的 Codex 仍需重启才能读入新目录。热重载/目录同步失败时保留现有 Codex 目录，集成页可手动刷新。首页删除播放/停止按钮上方的“网关服务”文字。无数据库迁移。
- 全量测试 549/549；WinUI Release 构建 0 错误、3 条既有警告。安装器 `artifacts\LLMGateway-Setup-0.31.1.exe`：FileVersion `0.31.1.0`、80,225,536 字节、SHA-256 `4884FA3A72DF8CF42EDDF369E379DA4B3B753722E364C357A9CD94C4493A8936`，仅编译未安装。未启动应用或做桌面运行时验收。
- 实现提交 `45cc3f62be48a926e3ad5e688758f62c93a659f0` 已推送并核验 `origin/codex/sidebar-provider-card-polish`；随后将 0.30.0 安装包移入回收站，本地仅保留 0.31.0 与 0.31.1 安装包，Git 源码历史保留。

## 历史交付状态（v0.31.0 源码主线）

- v0.31.0 更新首页网关服务按钮与最近 24 小时统计；模型编辑页移除 none/minimal 思考挡位，改为五挡每行三列；新增上下文档位与 256k 默认值，通过 SQLite 迁移保存，并同步声明到 Codex 目录。此项只声明客户端上下文窗口，不限制上游请求。迁移 ID：`202609290019_ProviderModelContextWindow`。
- Codex 目录/合并器、SQLite 迁移与上下文档位定向测试 27/27；全量测试 549/549；WinUI Release 构建 0 错误、3 条警告，自包含发布目录与版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.31.0.exe`：FileVersion `0.31.0.0`、80,242,814 字节、SHA-256 `803851C8A9D42F93C91ADD65021874919ED60135E15EB39FFEDDDBEB5CEA98AB`，仅编译未安装。未做桌面 UI/运行时验收。
- 实现提交 `a4aeb8f61266ff0075a28fba9e17f693f3a56c39` 已推送并核验 `origin/codex/sidebar-provider-card-polish`；核验后将 0.29.0 安装包移入回收站，本地仅保留 0.30.0 与 0.31.0 安装包，Git 源码历史保留。

## 历史交付状态（v0.30.0 源码主线）

- v0.30.0 增加供应商详情官方余额卡片，与网关本地用量估算分开；适配 DeepSeek、Kimi/Moonshot、硅基流动、OpenRouter、MiniMax；未确认官方余额 API 的供应商显示不支持，GPT OAuth 保留既有账号额度读取。请求只发固定 HTTPS 官方 host、不跟随重定向；管理端点仅限回环；不保存余额、无数据库迁移。
- 余额定向测试 19/19；全量测试在本机 OAuth 回环监听权限下 543/543；WinUI Release 构建 0 错误、3 条警告，发布包版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.30.0.exe`：FileVersion `0.30.0.0`、80,262,248 字节、SHA-256 `2700E76D384EC6691DB7D578522CD054CF82F65FC5E965B25736D93969421EFB`，仅编译未安装。源码提交 `d79d24b324bdbe93ca7adc32c25e513b64b8c6ba` 和交付记录提交 `103cbe74dc2359f5965d46d61507358c22f7d08d` 已推送并核验；0.28.6 安装包移入回收站，仅保留 0.29.0 与 0.30.0，Git 源码历史保留。
- 官方端点与鉴权差异见 `docs/provider-balance-research-20260929.md`。OpenRouter 查询需 Management Key，MiniMax 余额查询需 `sk-api-` Secret API Key。

## 历史交付状态（v0.29.0 源码主线）

- v0.29.0 修复非 OAuth Responses→Chat 工具兼容：转发 Codex 命名空间函数及自由格式工具，返回时恢复命名空间/原名；修复流式工具名缺失及并行工具调用索引、历史回放。Codex 目录工具支持声明按模型编辑页默认与显式开关生成。无数据库迁移。
- 协议/模拟上游/目录定向测试 46/46，全量测试 524/524（本机回环权限）；WinUI Release 构建及版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.29.0.exe`：FileVersion `0.29.0.0`、80,187,255 字节、SHA-256 `9CC953EB738EA03C8E09C9E7416FFEB9AF59AF83744297AD72683E2E45086906`，只编译未安装。
- 尚未替换运行实例或通过真实 Codex/外部第三方模型验收。部署后需刷新 Codex 模型目录并重启 Codex；验证一次文本工具调用及其结果回传。当前安装实例可能仍是旧版本，以 `GET /` 实测为准。

## 历史交付状态（v0.28.6 源码主线）

- v0.28.6 让 Codex 的 reasoning 档位及文本/图片输入模态与模型编辑页一致：未配置挡位时使用编辑页 Low/High/Max 默认值，明确关闭时不声明；图片声明遵循视觉能力开关，且覆盖同 slug GPT 原生目录中的旧声明。无数据库迁移。
- Codex 模型目录/合并定向测试 12/12；WinUI Release 构建 0 错误、3 条既有警告；发布目录校验与版本门禁通过。安装器 `artifacts\LLMGateway-Setup-0.28.6.exe`：FileVersion `0.28.6.0`、80,236,980 字节、SHA-256 `2D487CF0CD1C39422400475F755CF77FDCD04B69FC2902D6E0E67B6D10DBC19F`，只编译未安装。
- 实现提交 `383f938f54720254f397b77078b361dfc1db4e3d` 已推送至 GitHub 私有分支并核验；核验后将 0.28.4 安装包移入回收站，本地仅保留 0.28.5 与 0.28.6 安装包，Git 源码历史保留。
- 当前运行实例未停止或覆盖；未做桌面 UI、真实 Codex 刷新目录或实际图片请求验收。应用更新后需在 Gateway 的 Codex 集成处点击“刷新模型目录”，再重启 Codex 载入新目录。

## 历史交付状态（v0.28.5 源码主线）

- v0.28.5 调整首页标题与复制 Base URL/端口设置入口，隐藏运行状态与 URL 明文行；统计改为最近 24 小时，并以九宫格展示成本、成功率、请求、缓存/输入/输出 Token、TTFT、平均输出速度和命中率。最近请求限制在卡片内滚动，首页不再显示流式状态；请求日志页保持原样。无数据库迁移。
- Release 构建 0 错误、3 条既有警告；版本门禁及自包含发布目录校验通过。安装器 `artifacts\LLMGateway-Setup-0.28.5.exe`：FileVersion `0.28.5.0`、约 76.5 MiB、SHA-256 `BE4F511DC280E50727175C9DAFB75B683C1E032D14D86E542A4B168AFAC3E329`，仅编译、未安装；按约定未运行测试套件。
- 当前运行实例未停止或覆盖，故未做桌面 UI/多分辨率验收。实现提交 `b1a6e92bc29485ec61bc67c20c1d3d7e8f031f13` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并核验远端包含该提交；核验后将 0.28.3 安装包移入回收站，目前本地仅保留 0.28.4 与 0.28.5 安装包，Git 源码历史保留。

## 历史交付状态（v0.28.4）

- v0.28.4 优化“编辑模型”页面：隐藏公开/上游模型 ID 与启用开关，移除能力声明的未知选项，核心能力和推理强度改为开关，其他能力折叠；明确默认能力与推理强度。性能统计卡片移至页面末尾，展示最近 7 天数据、秒制 TTFT 和内联样本数。无数据库迁移。
- Release 构建 0 错误、3 条既有警告；自包含发布目录校验通过。安装器 `artifacts\LLMGateway-Setup-0.28.4.exe`：FileVersion `0.28.4.0`、80,211,733 字节、SHA-256 `B984E03AD271A3DEB2CA7AF98EAFEE79B9805232F38244B2336D05521C414E46`，仅编译、未安装。本轮未运行测试套件；桌面运行时验收待用户是否允许短暂停止当前实例。
- 实现提交 `4e122ca68d5137ed2a3549384d81a67aae42c8af` 已推送并核验 `origin/codex/sidebar-provider-card-polish` 指针一致；随后将 0.28.2 安装包移入回收站，目前只保留 0.28.3 与 0.28.4，Git 源码历史保留。

## 历史交付状态（v0.28.3）

- v0.28.2 的 OAuth 异步时序修补未消除实机闪退。v0.28.3 通过已安装版复现、源码诊断构建逐项隐藏控件，定位到供应商编辑卡底部 `WrapGrid` 按钮行在 GPT OAuth 详情首次布局时触发 WinUI `E_UNEXPECTED`；改用横向 `StackPanel`，原事件与 OAuth 按钮互斥逻辑不变。临时诊断逻辑已清除，无数据库迁移。
- 自包含源码构建的桌面 UI 已验证进入、返回、再次进入 GPT OAuth 详情均不闪退；性能统计、5 小时/周额度、账号管理和模型列表正常显示。全量测试 516/516；受限环境唯一失败项为 OAuth 回环监听权限，授权后通过。
- 安装器 `artifacts\LLMGateway-Setup-0.28.3.exe`：FileVersion `0.28.3.0`、80,195,432 字节、SHA-256 `A6D19411C65B22610012ECA1B7B1FF06B9B0291DE2DF564B5C99BEB1862A205D`；项目发布目录门禁通过。已覆盖安装到原目录 `D:\LLM Gateway\LLMGateway`，已安装版实际点击 GPT OAuth 卡片成功进入详情并更新 OAuth 额度；`GET /` 报告版本 0.28.3。
- 当前开发分支：`codex/sidebar-provider-card-polish`；版本统一由 `Directory.Build.props` 维护。实现提交 `ddb54b1a25c9b9f63da21e769b3aca515b427622` 已推送并核对远端指针；之后将 0.28.1 安装包移入回收站，本地仅保留 0.28.2 与 0.28.3，Git 源码历史保留。

## 历史交付状态（v0.28.2）

- v0.28.2 修复 GPT OAuth 供应商详情页点击后的崩溃风险：详情页先显示，再异步读取 OAuth 账号状态并切换“登录/账号管理”；状态读取失败只写诊断日志并隐藏两项操作，不再在卡片点击期间弹模态窗口。供应商卡片 async 事件异常也会写入诊断日志，不向 WinUI 事件泵逸出。无数据库迁移。
- v0.28.2 Release 全量构建 0 错误、6 条既有警告；受限权限下测试 515/516（OAuth loopback listener 无本机监听权限），提升权限后全量测试 516/516。
- v0.28.2 管理安装器 `artifacts\LLMGateway-Setup-0.28.2.exe`：FileVersion `0.28.2.0`、80,183,119 字节（76.5 MiB）、SHA-256 `56B149ECB9534B4DD00827C3750CB4B7D9AE551BA7878F31D8A58DF1D10B3D62`；发布目录门禁通过，仅编译与校验，未运行或安装。未在桌面运行时点击验收，也未触碰现存实例/用户数据。
- 当前开发分支：`codex/sidebar-provider-card-polish`；产品版本由 `Directory.Build.props` 统一维护为 `0.28.2`。
- 修复提交 `4e5599f4aef5ad13889ef6a2bde725082a08f17d` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish`，并核验远端指针一致。推送后将 `0.28.0` 安装器移入回收站；本地仅保留最近两个安装器 `0.28.1`、`0.28.2`，Git 源码历史保留。

## 历史交付状态（v0.28.0）

- v0.28.0 增加 Codex OAuth Responses 视觉测试；OAuth 供应商卡片加入真实连接测试且内置供应商不可删除；额度区增加 Credits 余额获取操作并收紧文案布局；灵感编辑页在评审中锁定重新评审按钮；Codex 原生及新路由模型目录的思考档位均以 Gateway 显式标记为准。无数据库迁移。定向测试 26/26、全量测试 512/512；Release 强制重编译 0 错误、3 条既有警告。
- 当前开发分支：`codex/sidebar-provider-card-polish`；产品版本由 `Directory.Build.props` 统一维护为 `0.28.0`。
- v0.28.0 管理安装器 `artifacts\LLMGateway-Setup-0.28.0.exe`：FileVersion `0.28.0.0`、76.5 MiB、SHA-256 `DC982363B1695D238A4D278BF237378F74F5D8B615158242EAF9099ACAF7C6E1`；只编译与校验，未运行或安装。桌面 UI / 真实 OAuth / 实际模型调用未验收；未触碰真实 Codex 用户配置。
- 实现提交 `c373ebd5ff5cbf1cbc7153cc2578f3ee87cb3fe0` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.27.0 安装器已移入回收站；本地仅保留最近两版 0.27.1 与 0.28.0，Git 源码历史保留。

- v0.27.1 修复第三方模型工具回合里多出的空 assistant message 项：适配器原先把"delta 里存在 content 字段"当成有文本，而 DeepSeek、硅基流动等上游首个 chunk 就是 `content: null`，导致 function_call 之前先下发 `content: []` 的 message 项。第一方平台同一回合只有 function_call。现改为只在真的收到文本时注册 message 项（`EnsureMessageAdded`），纯工具回合的 output 只有 function_call。用 CLI 原始请求体回放验证：修复前 `message(content=0) , function_call`，修复后仅 `function_call`。全量测试 498/498。上游对照排除了"上游过慢"假设（DeepSeek 官方 TTFT 0.7s、硅基流动 2.0s，均在 3s 内返回工具调用块）。
- v0.27.1 管理安装器 `artifacts\LLMGateway-Setup-0.27.1.exe`：FileVersion `0.27.1.0`、76.5 MiB、SHA-256 `B1AC81D184BD6B96CD2BEE19B904B0E33C49AE3EC64CF115A61FB70A80E5E603`；只编译与校验，未运行或安装。
- v0.27.0 让第三方模型具备压缩能力：Codex 对每个路由模型都发压缩回合并要求恰好一个 `{"type":"compaction"}` 输出项；网关自行充当摘要器（去掉工具、追加 codex-rs 原文压缩提示词、非流式收集），把摘要包进自有透明信封 `lgw1:`（非加密，前缀区别于 OpenCodex 的 `ocx1:`），后续回合解码并以用户消息注入；无法解码的 OpenAI 原生密文退化为说明句。同时按 Codex 契约补齐 usage 三字段（缺失补 0），并让重放缓存跳过 `compaction_trigger`/`additional_tools`。全量测试 496/496。
- v0.26.2 修复"压缩过的旧会话切第三方模型失败"（`compaction` 项、code-mode 成对跳过、孤立 function_call 明确报错）。v0.26.1 修复 `stream_options` 被 422 拒绝与 WebSocket 探测回 405 导致的重连阶梯（改 426）。v0.26.0 改为 `openai_base_url` 方案保留 ChatGPT 登录，新增客户端令牌鉴权、`供应商/模型名称` 显示、思考档位、zstd/gzip 请求体支持。

- v0.27.0 让第三方模型具备压缩能力：Codex 按 provider 名字判定"支持远程压缩"，对每个路由模型都发压缩回合（`compaction_trigger` + `request_kind: "compaction"`）并要求恰好一个 `{"type":"compaction"}` 输出项。网关现自行充当摘要器（去掉工具、追加 codex-rs 原文压缩提示词、非流式收集），把摘要包进自有透明信封 `lgw1:`（非加密，前缀刻意区别于 OpenCodex 的 `ocx1:`），合成唯一压缩项；后续回合解码信封并以用户消息注入摘要，无法解码的 OpenAI 原生密文退化为说明句。同时按 Codex 契约补齐 usage 三字段（缺失补 0），并让重放缓存跳过 `compaction_trigger`/`additional_tools` 这类请求级标记。全量测试 496/496；真实链路（Codex CLI 触发压缩 → 恰好 1 个 `lgw1:` 项 → 下一轮恢复成功）与上游抓包（摘要以用户消息形式送达路由模型、信封不外泄）均已验证。生效只需替换网关程序并重启 Codex。
- v0.27.0 管理安装器 `artifacts\LLMGateway-Setup-0.27.0.exe`：FileVersion `0.27.0.0`、76.5 MiB；原件 SHA-256 `FE06CB34BEB48593A9500618E2CC788FE750270DDAD04AD2B53CB2B15378CA6C`，为补回本地保留位已从版本提交 `66ab924` 重建，**当前文件** SHA-256 为 `50FE7972FF1A5568B5CDB8C7211E969D997FAD42A3A7F0EC067F40561FD583D1`；只编译与校验，未运行或安装。
- v0.26.2 修复"压缩过的旧会话切第三方模型失败"：Codex 压缩会话后会在请求里带 `compaction` 输入项（OpenAI 加密摘要），网关原先整轮 422。跳过它不丢可见内容；`reasoning`/`item_reference`/`web_search_call` 及 code-mode 的 `custom_tool_call(+output)`、`local_shell_call` 按同一原则跳过（后者成对跳过）。保留的 `function_call` 若在本请求内没有对应结果则明确报错。全量测试 482/482。
- v0.26.1 修复两处 Codex 桌面端实际阻塞：①请求体里的 `stream_options` 被适配器整次 422 拒绝，现按同义映射 `include_usage` 到上游 Chat Completions 的 `stream_options`；②`GET /v1/responses` 的 WebSocket 升级探测原本由 Kestrel 回 405，导致 Codex 跑完约 5 次重连阶梯才回退 HTTPS，现改为 426 + `Sec-WebSocket-Version: 13`，实测首次即干净回退。全量测试 479/479。
- v0.26.0 把 Codex 集成从自定义 `llm_gateway` provider 改为 **`openai_base_url` 方案**（参考 OpenCodex），以保留 Codex 的 ChatGPT 登录与账户菜单：根配置只管理 `model_provider = "openai"`、`model_catalog_json`、`openai_base_url` 三项。新增网关侧 ChatGPT 客户端令牌鉴权（app_settings `Codex.AcceptClientToken`，默认关，连接时自动开启；令牌只在本机校验、不转发上游）；`display_name` 改为完整公开 ID 以显示"供应商/模型名称"；思考强度档位补齐；支持 zstd/gzip 压缩请求体（纯托管 `ZstdSharp.Port`）。
- 已知限制：Codex 先试 `ws://`（网关 426）再回退 HTTPS，会话内可见一次探测；第三方模型下 `namespace`（子代理族）与 `web_search` 工具声明会被过滤；切到第三方后 OpenAI 加密推理与原生密文摘要不可读（网关自有 `lgw1:` 摘要可读）。

- v0.26.2 修复"压缩过的旧会话切第三方模型失败"：Codex 压缩会话后会在请求里带 `compaction` 输入项（OpenAI 加密摘要），网关原先整轮 422。实测确认该标记之后 Codex 仍发送完整可见消息历史，因此跳过它不丢可见内容；`reasoning`/`item_reference`/`web_search_call` 及 code-mode 的 `custom_tool_call(+output)`、`local_shell_call` 按同一原则跳过（后者成对跳过）。保留的 `function_call` 若在本请求内没有对应结果则明确报错，避免上游返回含糊 400。全量测试 482/482；用用户真实的 Codex Desktop 压缩会话在隔离环境恢复第三方模型验证通过；生效只需替换网关程序并重启 Codex，不必再次点击“连接 Codex”。
- v0.26.2 管理安装器 `artifacts\LLMGateway-Setup-0.26.2.exe`：FileVersion `0.26.2.0`、76.4 MiB、SHA-256 `B08EA20EEE799C379249EE49E01C61E0D62D2A95BAA774CD99FB54DB0D13D920`；只编译与校验，未运行或安装。
- v0.26.1 修复两处 Codex 桌面端实际阻塞：①请求体里的 `stream_options` 被适配器整次 422 拒绝（`codex exec` 不发该字段，故此前未暴露），现按同义映射 `include_usage` 到上游 Chat Completions 的 `stream_options`；②`GET /v1/responses` 的 WebSocket 升级探测原本由 Kestrel 回 405，导致 Codex 跑完约 5 次重连阶梯才回退 HTTPS，现改为 426 + `Sec-WebSocket-Version: 13`，实测首次即干净回退（升级尝试 5 次以上 → 1 次）。全量测试 479/479。生效只需替换网关程序并重启 Codex，不必再次点击“连接 Codex”。
- v0.26.0 把 Codex 集成从自定义 `llm_gateway` provider 改为 **`openai_base_url` 方案**（参考 OpenCodex），以保留 Codex 的 ChatGPT 登录与账户菜单：根配置只管理 `model_provider = "openai"`、`model_catalog_json`、`openai_base_url` 三项，模型选择仍由 Gateway 目录 ID 决定上游，同一会话内可切换 GPT 与第三方模型。实测 Codex 0.156.1 无法覆盖内置 `openai` provider（`reserved built-in provider IDs`），因此 `Apply` 会移除旧 revision 写入的 `[model_providers.llm_gateway]` 区块。
- v0.26.0 新增网关侧 **ChatGPT 客户端令牌鉴权**：`openai_base_url` 模式下 Codex 用 ChatGPT access token + `chatgpt-account-id` 头替代 Local API Key；网关仅接受可解析且账号声明与请求头一致的 JWT，由 app_settings `Codex.AcceptClientToken`（默认关，连接 Codex 时自动开启）控制。GPT 路由仍以网关 `oauth_accounts` 为准，令牌账号匹配时优先。令牌只在本机校验，不转发上游。
- v0.26.0 修复另外三项真实缺陷：①模型选择器现在显示 `供应商/模型名称`（`display_name` = 完整公开 ID，GPT 原生行保留原名）；②思考强度选择器恢复——网关对支持推理的模型一律发布 `supported_reasoning_levels` 与 `default_reasoning_level`，合并器把档位补给 bundled 中同名的空行；③支持 Codex 的 `Content-Encoding: zstd` 请求体（约 80 KB，此前报 `Invalid UTF-8 request body`），`RequestBodyReader` 同时支持 zstd/gzip 并在解压后重新校验大小，未知编码返回 415；zstd 使用纯托管 `ZstdSharp.Port 0.8.7`。
- v0.26.0 生效方式：安装后在 Gateway 设置页再次点击“连接 Codex 并同步模型”，然后重启 Codex。

- v0.26.1 修复两处 Codex 桌面端实际阻塞：①请求体里的 `stream_options` 被适配器整次 422 拒绝（`codex exec` 不发该字段，故此前未暴露），现按同义映射 `include_usage` 到上游 Chat Completions 的 `stream_options`；②`GET /v1/responses` 的 WebSocket 升级探测原本由 Kestrel 回 405，导致 Codex 跑完约 5 次重连阶梯才回退 HTTPS，现改为 426 + `Sec-WebSocket-Version: 13`，实测首次即干净回退（升级尝试 5 次以上 → 1 次）。全量测试 479/479。生效只需替换网关程序并重启 Codex，不必再次点击“连接 Codex”。
- v0.26.1 管理安装器 `artifacts\LLMGateway-Setup-0.26.1.exe`：FileVersion `0.26.1.0`、76.5 MiB、SHA-256 `668AC6B0959D2708DF889D31F094D35A72FD96BB6D6540B53ECF1EFB2A620777`；只编译与校验，未运行或安装。
- v0.26.0 把 Codex 集成从自定义 `llm_gateway` provider 改为 **`openai_base_url` 方案**（参考 OpenCodex），以保留 Codex 的 ChatGPT 登录与账户菜单：根配置只管理 `model_provider = "openai"`、`model_catalog_json`、`openai_base_url` 三项，模型选择仍由 Gateway 目录 ID 决定上游，同一会话内可切换 GPT 与第三方模型。实测 Codex 0.156.1 无法覆盖内置 `openai` provider（`reserved built-in provider IDs`），因此 `Apply` 会移除旧 revision 写入的 `[model_providers.llm_gateway]` 区块。
- v0.26.0 新增网关侧 **ChatGPT 客户端令牌鉴权**：`openai_base_url` 模式下 Codex 用 ChatGPT access token + `chatgpt-account-id` 头替代 Local API Key；网关仅接受可解析且账号声明与请求头一致的 JWT，由 app_settings `Codex.AcceptClientToken`（默认关，连接 Codex 时自动开启）控制。GPT 路由仍以网关 `oauth_accounts` 为准，令牌账号匹配时优先。令牌只在本机校验，不转发上游。
- v0.26.0 修复另外三项真实缺陷：①模型选择器现在显示 `供应商/模型名称`（`display_name` = 完整公开 ID，GPT 原生行保留原名）；②思考强度选择器恢复——网关对支持推理的模型一律发布 `supported_reasoning_levels` 与 `default_reasoning_level`，合并器把档位补给 bundled 中同名的空行；③支持 Codex 的 `Content-Encoding: zstd` 请求体（约 80 KB，此前报 `Invalid UTF-8 request body`），`RequestBodyReader` 同时支持 zstd/gzip 并在解压后重新校验大小，未知编码返回 415；zstd 使用纯托管 `ZstdSharp.Port 0.8.7`。
- v0.26.0 验证：全量 Release 测试 475/475。真实端到端（进程内网关 + 独立数据目录，**未触碰 8317 现有实例与真实 `~/.codex`**）确认 `codex login status` 仍为 `Logged in using ChatGPT`，抓包为 1756 字符 ChatGPT JWT + `Content-Encoding: zstd`；`gpt-6-luna` 与会话内切换 `DeepSeek/DeepSeek-V4.1-Flash` 均 200，网关记账上游为 `gpt-6-luna` / `deepseek-flash`。
- v0.26.0 生效方式：安装后在 Gateway 设置页再次点击“连接 Codex 并同步模型”，然后重启 Codex。

- v0.26.0 把 Codex 集成从自定义 `llm_gateway` provider 改为 **`openai_base_url` 方案**（参考 OpenCodex），以保留 Codex 的 ChatGPT 登录与账户菜单：根配置只管理 `model_provider = "openai"`、`model_catalog_json`、`openai_base_url` 三项，模型选择仍由 Gateway 目录 ID 决定上游，同一会话内可切换 GPT 与第三方模型。实测 Codex 0.156.1 无法覆盖内置 `openai` provider（`reserved built-in provider IDs`），因此 `Apply` 会移除旧 revision 写入的 `[model_providers.llm_gateway]` 区块。
- v0.26.0 新增网关侧 **ChatGPT 客户端令牌鉴权**：`openai_base_url` 模式下 Codex 用 ChatGPT access token + `chatgpt-account-id` 头替代 Local API Key；网关仅接受可解析且账号声明与请求头一致的 JWT，由 app_settings `Codex.AcceptClientToken`（默认关，连接 Codex 时自动开启）控制。GPT 路由仍以网关 `oauth_accounts` 为准，令牌账号匹配时优先。令牌只在本机校验，不转发上游。
- v0.26.0 修复另外三项真实缺陷：①模型选择器现在显示 `供应商/模型名称`（`display_name` = 完整公开 ID，GPT 原生行保留原名）；②思考强度选择器恢复——网关对支持推理的模型一律发布 `supported_reasoning_levels` 与 `default_reasoning_level`，合并器把档位补给 bundled 中同名的空行；③支持 Codex 的 `Content-Encoding: zstd` 请求体（约 80 KB，此前报 `Invalid UTF-8 request body`），`RequestBodyReader` 同时支持 zstd/gzip 并在解压后重新校验大小，未知编码返回 415；zstd 使用纯托管 `ZstdSharp.Port 0.8.7`。
- v0.26.0 验证：全量 Release 测试 475/475。真实端到端（进程内网关 + 独立数据目录，**未触碰 8317 现有实例与真实 `~/.codex`**）确认 `codex login status` 仍为 `Logged in using ChatGPT`，抓包为 1756 字符 ChatGPT JWT + `Content-Encoding: zstd`；`gpt-6-luna` 与会话内切换 `DeepSeek/DeepSeek-V4.1-Flash` 均 200，网关记账上游为 `gpt-6-luna` / `deepseek-flash`。已知限制：Codex 先试 `ws://`（网关 405）再回退 HTTPS，会话内可见数条 WebSocket 回退告警。
- v0.26.0 生效方式：安装后在 Gateway 设置页再次点击“连接 Codex 并同步模型”，然后重启 Codex。
- v0.26.0 管理安装器 `artifacts\LLMGateway-Setup-0.26.0.exe`：FileVersion `0.26.0.0`、76.5 MiB、SHA-256 `04372BE534BF5CE36CFBE6B8539C91086294D6FD305245DCB6A68D5399828B82`；只编译与校验，未运行或安装。

- v0.25.2 修复 Codex 接入第三方模型（同一 Codex provider / 同一会话内切换 GPT OAuth 与第三方上游）的三处阻塞缺陷：①凭据脚本 `get-api-key.ps1` 在 Windows PowerShell 5.1 下未加载 `System.Security`，`ProtectedData` 类型无法解析，DPAPI 解密必然失败并输出 `LLM Gateway credential retrieval failed.`（用户报错 `provider auth command 'powershell.exe' exited with status exit code: 1`）；②`auth` 区块缺少 `refresh_interval_ms`/`timeout_ms`，凭据命令按请求重复执行；③`/v1/responses` 的 Responses→Chat 适配把 Codex 的 `namespace`（multi_agent_v1）与 `web_search` 托管工具声明整次 422 拒绝。另修复跨上游续接时 Responses `developer` 角色被第三方上游 400 拒绝的问题（映射为 `system`）。
- v0.25.2 的 `include` 处理：仅当取值全部属于上游不可表示的 `reasoning.encrypted_content` / `message.output_text.logprobs` / `message.input_image.image_url` 时丢弃，其他取值仍显式报错；`prompt_cache_key` 透传，`client_metadata` 丢弃。配置编辑器继续接受 0.25.1 及更早的 provider 管理区块哈希（白名单），恢复旧配置不会被拒。
- v0.25.2 验证：适配器与配置编辑器定向测试覆盖新增行为；隔离副本全量 Release 测试 451/451；Release 编译 0 错误、3 条既有警告。真实端到端用独立数据目录的进程内网关（端口 8398/8399，**未触碰 8317 现有实例与真实 `%USERPROFILE%\.codex`**）配合 Codex CLI 0.156.1：抓取的真实 Codex 请求体 200、工具调用与工具结果回传 200、同会话 `previous_response_id` 跨上游切换 200，Codex CLI 实测 `gpt-6-luna` 与会话内切换 `DeepSeek/DeepSeek-V4.1-Flash` 均 200（网关记账上游分别为 `gpt-6-luna`、`deepseek-flash`）。未做桌面 UI 截图验收。
- v0.25.2 生效方式：需在 Gateway 设置页再次点击“连接 Codex 并同步模型”以重写凭据脚本与 provider 管理区块，随后重启 Codex。
- v0.25.2 管理安装器 `artifacts\LLMGateway-Setup-0.25.2.exe`：FileVersion `0.25.2.0`、76 MiB、SHA-256 `849EF30BB14D5087F9393FA3F7CF98002B0BBFBA0B50971D106E2F126D83DF11`；只编译与校验，未运行或安装。本机无 PowerShell 7，构建改用工作区 `tmp/ps7/` 下的便携版 7.4.6。

- v0.25.1 修正 Codex Gateway 自定义 provider 认证格式：`auth.command` 使用单独的可执行文件字符串，参数写入 `auth.args`，不再与命令式认证并列写入 `requires_openai_auth`。兼容识别 0.25.0 的旧管理区块；在用户显式重新连接时替换为新格式，恢复操作仍可校验并清除旧格式。配置编辑器定向测试 14/14、全量 Release 测试 445/445；Release 强制重编译 0 错误、3 条既有警告。无数据库迁移。未读取或修改真实 Codex 用户配置；0.25.0 配置需在 Gateway 设置页显式重新连接后重启 Codex。
- v0.25.1 管理安装器 `artifacts\LLMGateway-Setup-0.25.1.exe`：FileVersion `0.25.1.0`、76 MiB、SHA-256 `EFFAC86F6E63394AF16791E40F97CB966D62072489ECBDCCDA3C8ADAC96EF90E`；只编译，不运行或安装。
- 修复提交 `6cd3db6227f467502af4fed902e7db24785adf28` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.25.0 安装器已移入回收站；本地仅保留最近两版 0.24.4 与 0.25.1，Git 源码历史保留。
- v0.25.0 为 Codex 加入 Gateway Responses provider 集成：同一个 Codex provider 下以 Gateway model ID 选择上游，官方 GPT 经 Gateway Codex OAuth，第三方走配置的 Gateway 供应商。设置页支持用户显式连接、刷新目录、恢复此前 root 配置；Local API Key 以 DPAPI sidecar 存储并由 auth.command 按需解密。Codex 自身 bundled catalog 与 `/v1/models/codex` 合并成快照，需重新启动 Codex 加载变更。无数据库迁移。
- `/v1/models/codex` 经 Local API Key 鉴权，只列出已启用直连模型；GPT OAuth 尽量沿用可解析且无冲突的原生模型 slug。Codex user config 编辑器以校验标记保护托管区块、保留原配置备份/编码/换行，并检测外部修改。Restore 恢复原 `model_provider`/`model_catalog_json`，保留加密 sidecar 和备份。**真实 `%USERPROFILE%\.codex`/`CODEX_HOME` 未被读取或修改**；只有在设置页显式执行连接后才会写配置。
- Responses 上游切换通过进程内、按 Local API Key 哈希隔离的有界缓存重放可移植语义历史；保留文本/图片、工具调用和结果，丢弃不可移植的加密 reasoning。未知、过期、淘汰、超量历史显式返回 409，禁止静默只发送增量。缓存 2 小时/512 条/32 MiB 总量/8 MiB 单轮/64 轮链；无数据库迁移。
- Codex 目录合并、配置往返、Responses 重放和既有 Responses endpoint 定向测试 27/27；受限环境全量 443/444（唯一失败为 OAuth 回环 listener 权限），允许本机监听后 444/444。Release 强制重编译 0 错误、3 条既有警告。未启动 UI、未触碰真实用户 Codex 配置、未调用真实供应商；Codex Desktop 选择器展示与运行中的同会话跨供应商切换仍待用户显式连接后验收。
- v0.25.0 管理安装器 `artifacts\LLMGateway-Setup-0.25.0.exe`：FileVersion `0.25.0.0`、76 MiB、SHA-256 `C33276A4F633D03522A0F22B65CAFE5A97A2259391E76D1BF29002EC806FB562`；仅编译，不运行或安装。
- 实现提交 `fb84199f24488fa035ae8350a031753ba3c31f15` 已推送至 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.24.3 安装器已移入回收站；本地仅保留最近两个安装包 0.24.4 与 0.25.0，Git 源码历史保留。

- v0.24.4 将 OpenCode Zen/Go、商汤日日新新版/旧版与 GPT OAuth 作为固定内置卡片显示在供应商列表；未配置项以占位卡呈现，打开卡片后才创建本机默认记录。移除“添加内置供应商”“GPT OAuth”和列表“刷新”按钮；详情页“返回”移至列表页头原刷新按钮位置。GPT OAuth 与其他内置卡片一样不可删除；API Key 未配置前隐藏启用/测试操作并阻止模型测试。无数据库迁移。
- v0.24.4 Release 强制重编译 0 错误、3 条既有警告；项目版本门禁通过。全量测试受限沙箱 417/418（OAuth 回环监听权限），允许本机回环监听后 418/418。未启动桌面 UI 或触碰现有本机实例/用户数据，因此没有真实窗口截图验收。
- v0.24.4 管理安装器 `artifacts\LLMGateway-Setup-0.24.4.exe`：FileVersion `0.24.4.0`、75.9 MiB、SHA-256 `A2960D4743352BE4710382F28716AC88ED9F8F4A45C3B0756B26F7EFDB53B7EE`；只编译，不运行或安装。实现提交 `6d18836887c9cbefb882291bc03dde3c163aea85` 已推送到 GitHub 私有分支 `codex/sidebar-provider-card-polish` 并通过远端指针核验。0.24.2 安装器已移入回收站，目前只保留最近两版 0.24.3 与 0.24.4；Git 源码历史保留，不改写。

- v0.24.3 移除供应商卡片重复的“移除”按钮；点击灵感编辑页中的附图即可复制图片；模型测试对话框的测试套件选项横向排列，结果摘要精简为具备屏幕阅读器播报能力的状态提示，详细结果项横向 Stretch。仅修改 UI 代码，未触及测试调度或服务层，无数据库迁移。
- v0.24.3 Release 强制重编译 0 错误、3 条既有警告；受限环境 417/418（OAuth 回环监听权限），本机监听权限下 418/418；版本门禁通过。未完成 IDE 预览及桌面多分辨率运行时验收：本机未发现 Visual Studio/Designer，已有其他路径的安装实例运行并使用固定用户数据目录；未启动第二实例或触碰用户数据。
- v0.24.3 管理安装器：`artifacts\LLMGateway-Setup-0.24.3.exe`，FileVersion `0.24.3.0`、75.9 MiB、SHA-256 `77C1C1B26B8198750CC3D5D6F0354A10E8C9B564AB547E18B778871C53BE3545`；只编译，不运行或安装。功能分支已推送到 GitHub 私有仓库并核验远端指针；0.24.1 已移入回收站，本地仅保留最近两版 0.24.2 与 0.24.3 安装器。

- v0.24.2 灵感列表底栏“合并”靠右并与归档入口相邻；侧边栏标签仅显示“灵感”，标题动态显示“侧边栏-项目名”（未绑定时“侧边栏-未绑定”）。供应商卡片去掉 URL、并发/超时和启用状态行并加粗名称；OAuth 卡片移除登录/账号管理按钮，卡片点击仍可进入详情页执行这些操作。供应商卡片的“删除”与“移除”按钮仍是同一删除操作；无数据库迁移。
- v0.24.2 Release 强制重编译 0 错误、3 条既有警告；受限环境 417/418（OAuth 回环监听权限），本机监听权限下 418/418。未启动桌面 UI 做截图验收，未修改用户数据。
- v0.24.2 管理安装器：`artifacts\LLMGateway-Setup-0.24.2.exe`，FileVersion `0.24.2.0`、75.9 MiB、SHA-256 `7C99C9B8726B23597B542B3B5AAA6ED7A985E628F2311B890FB8683DA238320B`；只编译，不运行或安装。功能分支已推送到 GitHub 私有仓库；远端指针核验后，0.24.0 安装器已移入回收站，当前只保留最近两个版本 0.24.1 与 0.24.2。

- v0.24.1 项目菜单改由右侧导航按钮悬停触发；一级页按钮显示三横线并负责菜单开关，二级页显示返回箭头并返回一级页。主窗口入口移到项目菜单第一项，项目标题不再承担菜单触发；删除编辑页额外的左侧返回键。新增 ISidebarPageNavigation 和 IProjectScopeAwarePage，统一后续侧栏页的返回与项目作用域接口。无数据库迁移。
- v0.24.1 Release 强制重编译 0 错误、3 条既有警告；全量测试受限环境 417/418（OAuth 回环监听权限），允许本机监听后 418/418。未启动桌面 UI，未修改用户数据。
- v0.24.1 管理安装器：`artifacts\LLMGateway-Setup-0.24.1.exe`，FileVersion `0.24.1.0`、75.9 MiB、SHA-256 `3F3EA8E659A56FE4B83D758ED7218D34414F2FE17523C4DCC8ACE0BF4B729302`；仅编译，不运行或安装。

- v0.24.0 新增近 30 天模型及供应商 API 性能统计：输出 Token 速度、平均 TTFT、未取消上游尝试的 2xx 成功率；供应商统计跨其模型汇总。按输出 Token 总量/（总耗时−TTFT）样本时长计算加权速度，并显示样本数；模型测试中心 `test-` 请求排除。在编辑模型对话框和供应商详情编辑卡中显示。复用现有 usage ledger 字段，无数据库迁移。
- v0.24.0 性能聚合与 SQLite 时间窗口定向测试 13/13；Release 强制重编译 0 错误、3 条既有警告；全量测试受限环境 417/418（OAuth 回环监听权限），本机监听权限下 418/418。未启动桌面 UI，未修改用户数据或对真实供应商发请求。
- v0.24.0 管理安装器：`artifacts\LLMGateway-Setup-0.24.0.exe`，FileVersion `0.24.0.0`、75.9 MiB、SHA-256 `BFF916D8F90E0E9CCFEA65003928B771DD3D96B8676A5B075C1E53BDE97C6FEC`；仅编译，不运行或安装。

- v0.23.1 将内置供应商适配器从通用供应商类型选择中移出，供应商列表新增专属添加入口；内置供应商可以修改/启停，不显示删除按钮，两个删除处理器均有内置类型保护。GPT OAuth 卡片移除账号/授权/启停说明；供应商卡片启用开关并入按钮行右端，标题字号放大。无数据库迁移。
- v0.23.1 Release 应用/XAML 编译和版本门禁通过，0 错误、3 条既有警告；未运行全量测试、未启动 UI 或触碰用户数据库。
- v0.23.1 管理安装器：`artifacts\LLMGateway-Setup-0.23.1.exe`，FileVersion `0.23.1.0`、75.9 MiB、SHA-256 `AF8CC39FCCD5D27398454E71BE1CACC345D415ED4A4ADB9E50CF86931FFB3BD8`；仅编译，不运行或安装。

- v0.23.0 新增 OpenCode Zen/Go 内置供应商和专属头适配；Chat Completions、Responses、模型测试、Race、MCP 图片识别均传递 OpenCode 头，并允许按模型选择 Chat 或 Responses 上游协议。新增商汤日日新当前 6.8 通用 API 与旧版 Fusion API 预设；只有旧版 Fusion 启用专用字段、图片、响应和 SSE 转换，当前 6.8 仍使用标准 OpenAI-compatible 协议。无数据库迁移。
- v0.23.0 研究记录见 `docs/provider-opencode-sensenova-research-20260925.md`。Release 强制重编译 0 错误、3 条既有警告；全量测试 405/405 通过。未做桌面 UI 或真实供应商请求验收。
- v0.23.0 管理安装器：`artifacts\LLMGateway-Setup-0.23.0.exe`，FileVersion `0.23.0.0`、76 MiB、SHA-256 `CA2B1A4EACD064D712B7897F9A6DB1CCFD465E93DD61E77BBFBE4EBF270E678C`；仅编译，不运行或安装。

## 历史版本交接（以下仍按时间倒序）

- v0.22.2 删除模型卡片 1.5x 与启用开关之间的弹性空白列，让启用开关在窄窗口下有更多可见空间。无数据库迁移。
- v0.22.2 Release 强制重编译 0 错误、3 条既有警告；受限环境全量测试 389/390（OAuth 回环监听权限失败），允许本机回环监听后 390/390 通过。未启动桌面 UI 验收，无数据库迁移。
- v0.22.2 管理安装器：`artifacts\LLMGateway-Setup-0.22.2.exe`，FileVersion `0.22.2.0`、75.9 MiB、SHA-256 `65816F3C7589237BD0E4D93C13C22ACDF82764909BB6F7205E843B6E9ADFC7D5`；只编译，不运行或安装。

- v0.22.1 移除 OAuth 供应商独立的“获取模型”按钮，保留“添加模型”内的模型发现流程；移除模型卡片编辑按钮，点击卡片操作区以外的位置进入编辑，按钮与开关仍保留独立操作；隐藏 Fast 和启用开关的开/关文字。无数据库迁移。
- v0.22.1 Release 强制重编译 0 错误、3 条既有警告；受限环境运行全量测试 389/390，唯一失败为 OAuth 回环监听权限，提升本机监听权限后 390/390 通过。未启动桌面 UI 截图验收，无数据库迁移。
- v0.22.1 管理安装器：`artifacts\LLMGateway-Setup-0.22.1.exe`，FileVersion `0.22.1.0`、75.9 MiB、SHA-256 `26C7BCAFF7C0783DB99787C4BCE5F81D88B232A3C9A00F74F5DC93324ECB08A0`；只编译，不运行或安装。

- v0.22.0 精简供应商详情和模型卡片；供应商编辑卡按内容高度布局，模型区域增加卡片背景。测试最大并发、超时移至“测试所有模型”设置窗口；确认后保存到原有供应商配置，新建供应商及空配置默认超时 10 秒，可清空为不限时。并发同时影响该供应商竞争池调用，超时用于该供应商上游请求。
- v0.22.0 基础测试为文本、工具和图片，其余测试留在详细测试；模型卡只显示名称、综合成本和基础测试结论。新增复制下游调用 ID，沿用 GatewayCatalog 的实际隐式 ID 和冲突后缀规则；Fast 开关并入按钮行，模型启用开关靠右。无数据库迁移。
- v0.22.0 Release 强制重编译 0 错误、3 条警告；新增摘要定向测试 9/9，全量测试 390/390。未启动桌面 UI 截图验收或真实剪贴板接收端验证。
- v0.22.0 管理安装器：`artifacts\LLMGateway-Setup-0.22.0.exe`，FileVersion `0.22.0.0`、75.9 MiB、SHA-256 `40880AFDC51241111957FD6221939D481018E4BC8D7303C16975E3EF5B1A593B`；只编译，不运行或安装。

- v0.21.0 将单条灵感评审收敛为项目可行性、实施注意点和提示词优化，不再向模型提供其他灵感或优先级；项目 README/docs 上下文继续按项目评审规则提供并标记为不可信参考。
- v0.21.0 新增灵感多选合并页：来源卡片列在上方，合并提示词在下方；调用当前灵感评审模型。所选附图以多模态图片部件和来源编号一起传入，合计限制 20 MiB；不发送优先级或既有评审状态。无数据库迁移。
- v0.21.0 灵感提示词定向测试 9/9；全量测试受限环境 380/381（仅 OAuth 回环监听权限失败），允许本机测试监听后 381/381 通过；解决方案 Release 强制重编译 0 错误、3 条既有警告。未启动桌面 UI 或向真实视觉模型发送请求。
- v0.21.0 管理安装器：`artifacts\LLMGateway-Setup-0.21.0.exe`，FileVersion `0.21.0.0`、75.9 MiB、SHA-256 `B4DEAD86BC5A87273FA36614D4EB280FA604E7AC5652014DFB538A1F8F0BA516`；只编译，不运行或安装。

- v0.20.6 为编辑输入框增加保存状态底条：未改动/保存成功为绿，存在未保存文字修改为黄；新建输入框底条为绿。未保存确认对话框删除说明文案并调整按钮顺序。项目菜单卡片铺满列表宽度，与顶部两按钮边缘对齐；删除区域内嵌卡片右侧并由竖线隔开，宽约两个汉字，双击确认状态显示“确认”。无数据库迁移。Release 强制重编译 0 错误、3 条既有警告；全量测试 372/372；未启动桌面 UI 做实际截图验收。
- v0.20.6 管理安装器：`artifacts\LLMGateway-Setup-0.20.6.exe`，FileVersion `0.20.6.0`、75.9 MiB、SHA-256 `722F8BE8374914F737DB554236FB48BD2B47DBB47A6B9C1659A9417ECB1CE38C`；只编译，未运行或安装。
- v0.20.5 将项目菜单底色改为不透明系统底色；活动/归档列表的滚动条向右延至窗口内容区边缘，并为卡片预留 12 DIP 空隙。移除输入区下方 InfoBar 卡片和创建图片的“已暂存”提示，仍保留图片预览。卡片复制不再回读剪贴板格式或显示成功/失败提示；按点击执行最佳努力复制，并将活动卡片标记为在审。移除卡片主体、优先级按钮和附图悬停提示；未保存修改对话框改为可换行纵向操作按钮。无数据库迁移。Release 强制重编译 0 错误、3 条既有警告；全量测试 372/372；未启动桌面 UI/真实剪贴板验收。
- v0.20.5 管理安装器：`artifacts\LLMGateway-Setup-0.20.5.exe`，FileVersion `0.20.5.0`、75.9 MiB、SHA-256 `D10C5FAE0F07029FDFA9BF37809A7D6D6BBA6C67B1D2035BFC136CDDDA1AEF28`；只编译，未运行或安装。

- v0.20.4 将侧栏标签行由 56 缩至 44 DIP，返回/打开主窗口按钮由 40 缩至 32 DIP，项目标签文字和间距收紧，主窗口入口改用房子图标。项目菜单及操作按钮统一使用侧栏卡片主题资源；菜单自动填充标签右侧可用宽度，随窗口调整大小而伸缩。无数据库迁移。Release 强制重编译 0 错误、3 条既有警告；完整测试 372/372；未启动桌面 UI 做截图/窄宽实时验收。
- v0.20.4 管理安装器：`artifacts\LLMGateway-Setup-0.20.4.exe`，FileVersion `0.20.4.0`、75.9 MiB、SHA-256 `551ED055C5CDD08640B07676761E9A4A3E749D57D1A40E7842C71E6D25EAF84C`；只编译，未运行或安装。

- v0.20.3 将项目选择菜单改成与侧栏同一视觉树内的悬浮面板，防止鼠标停留在触发标签上时被原生 Flyout 离开事件误关闭；标签栏按钮统一垂直居中，主窗口按钮固定最右。超过 7 天的归档在页面加载时及软件运行期间每小时清理一次，跨工作区删除，级联删除评审/附件行并在数据库提交后尽力删除图片文件；未满 7 天的归档及活动灵感保留。无数据库迁移。Release 强制重编译 0 错误、3 条既有警告；仓储定向测试 9/9，全量测试 372/372；未启动桌面 UI 做指针/布局实时验收。
- v0.20.3 管理安装器：`artifacts\LLMGateway-Setup-0.20.3.exe`，FileVersion `0.20.3.0`、75.9 MiB、SHA-256 `66E5F55977DBED692338D9617AF6374CA4DC90F7F408DDAE6A199A6920AD1558`；只编译，未运行或安装。

- v0.20.2 细化项目选择菜单的未绑定文案、悬停自动关闭和自适应宽度；侧栏标题为“侧边栏”，主窗口导航和托盘项命名为“外置侧边栏”。灵感编辑页将图标式返回/打开主窗口按钮置于标签行，移除说明行和保存按钮但保留 Ctrl+S；评审区简化，空附件不显示占位文案，卡片不再显示评审正文/状态，状态边框不变。无数据库迁移。Release 强制重编译 0 错误、3 条既有警告；未运行测试或启动桌面 UI 验收。
- v0.20.2 管理安装器：`artifacts\LLMGateway-Setup-0.20.2.exe`，FileVersion `0.20.2.0`、75.9 MiB、SHA-256 `DE56EE71A3DD42344EC5211D15B32AECE7A783FB7F324219E972F78128AAD5EF`；只编译，未运行或安装。

- v0.20.1 将项目菜单按钮“未绑定 · 查看灵感”改为显示未绑定活动灵感列表；原有归档页面入口与删除项目后归档行为不变。Release 强制重编译 0 错误、3 条既有警告；未运行测试，未启动桌面窗口验收。
- 已对本机 SQLite 用户数据执行一次原子绑定迁移：原 `local` 下活动和归档灵感均转入登记路径 `E:\07Code\LLM gateway` 的项目工作区；仅改 `WorkspaceId`，不改变正文、评审、优先级、附件、归档状态及时间戳。迁移后 `local` 工作区为空；无 schema migration。
- v0.20.1 管理安装器：`artifacts\LLMGateway-Setup-0.20.1.exe`，FileVersion `0.20.1.0`、75.9 MiB、SHA-256 `36693EDE5FBC81CC6E36AFE11FD021355CBB06E21ECCCD5EFB3116F99DE1ECA6`；只编译，未运行或安装。

- v0.20.0 新增灵感项目登记和隔离：悬停/点击“灵感”标签可打开项目菜单，选文件夹登记项目，记忆当前项目；活动/归档/编辑/附件/评审按 WorkspaceId 限定。删除项目双击确认后，以 SQLite 事务把项目内全部灵感转入 `local` 并归档，保留内容、图片、评审及已归档时间，清理待自动评审 ID。旧 `local` 数据保持未绑定，无数据搬迁。
- 项目评审先读取选中项目根目录 README 全文（不截断），再从 `docs` 中筛选最多 4 个 Markdown/文本片段、最多 8,000 字符；参考同项目最多 6 条灵感，资料作为不可信上下文。若完整 README 超出上游模型上下文容量，评审请求可能失败，不会静默删节 README。MCP 支持列出项目、按项目 ID 创建灵感，未指定仍写入未绑定。
- migration：`202609250018_InspirationProjects`。Release 强制重编译通过，0 错误、3 条既有警告；静态版本门禁通过；本轮未新增/运行测试，未启动桌面 UI 做交互验收。
- v0.20.0 管理安装器：`artifacts\LLMGateway-Setup-0.20.0.exe`，FileVersion `0.20.0.0`、75.9 MiB、SHA-256 `D6A2B24480EAD42C008BB4317F39C65ECCD0B2CF7C2ACBC74C61F7D99FF83E88`；只编译，未运行或安装。

- v0.19.3 让灵感评审模型输出的 P0–P3 优先级直接写回条目，`null` 保留当前值；评审文本/优先级在一次 SQLite 事务内完成，并校验评审开始时的更新时间，避免覆盖评审期间的用户修改。缩小卡片元素及底部三个控件，提升窄窗口可用性。无数据库迁移；Release 强制重编译 0 错误、3 条既有警告，灵感解析/仓储定向测试 26/26、正常本机权限下全量测试 371/371 通过。受限运行时 OAuth `HttpListener` 测试有 1 项环境失败；未启动桌面做窄宽截图验收。
- v0.19.3 安装器：`artifacts\LLMGateway-Setup-0.19.3.exe`，FileVersion `0.19.3.0`、75.8 MiB、SHA-256 `02584F6721AFF01C27F34EDADC11763DADC8AA85572A1B66BF8959E7215B3B1C`；仅编译，不运行或安装。
- v0.19.2 修复此前 8 项失败：5 个复合成本理论用例数据类型，1 个缓存成本断言算术，1 个额度窗口夹具的锚点/校准时间混用，以及 1 个无基线“调用启动”恢复路径未查询武装后的首次上游尝试。新增无调用、武装前调用、缺少武装时间三种边界回归；无数据库迁移。Release 强制重编译 0 错误、3 条既有警告；全量测试 364/364 通过。
- v0.19.2 安装器：`artifacts\LLMGateway-Setup-0.19.2.exe`，FileVersion `0.19.2.0`、75.8 MiB、SHA-256 `DC64C720178840F0209C2A22F9A7ED5C9A71AB33A3A9642D8B3E5C96CC8BC0B7`；仅编译，不运行或安装。
- v0.19.1：继续压缩灵感卡片四个操作按钮；移除点击缩略图复制后的 `StandardDataFormats.Bitmap` 反查校验，以剪贴板提交/刷新未抛错为成功标准，消除“已经复制成功却提示失败”的误报。无数据库迁移。定向测试 14/14；Release 强制重编译 0 错误、3 条既有警告。提权全量测试 361 项 = 353 通过、8 失败：5 个 `CompositeModelCostTests` 用例的 `[InlineData]` 整数不能绑定 `double?`；1 个 `CostCalculatorTests` 期望值算术错误（正确按输入价/缓存价相加为 0.19，断言 0.10）；1 个配额窗口测试把 06:00 起点与 04:00 断言写矛盾；1 个 `ProviderQuotaCycleActivationTests` 揭示无基线分支直接返回等待、未查询武装后的首笔调用。未改动这 8 项测试或配额逻辑。受限运行时 OAuth `HttpListener` 回环用例启动失败，单项提权重跑和提权全量测试均通过，归为受限环境问题。
- v0.19.1 安装器：`artifacts\LLMGateway-Setup-0.19.1.exe`，FileVersion `0.19.1.0`、75.8 MiB、SHA-256 `C81D911BBEF5A7487D144FA038CF74CE6B6D22A44546720FF392069F89A5CAD5`；只编译，不运行或安装。未做桌面 UI/真实剪贴板接收端验收。
- v0.19.0：缩小灵感卡片元素以降低高度并提高列表密度，仍只显示标题（最多两行），评审结果最多三行；归档头部改为两行布局，避免窄窗口说明区挤压标题；新建/编辑输入框默认两行并随内容自动增高，达到上限后内部滚动；活动与归档列表按在审标记、P0→P3 优先级（未设置最后）、创建时间新到旧排序；点击卡片附图复制位图到剪贴板。无数据库迁移。定向测试 14/14；Release 强制重编译 0 错误、3 条既有警告；全量测试 361 项中 352 通过、9 项既有成本/额度及 OAuth 回环环境失败。未做桌面 UI/实际剪贴板接收端验收。
- v0.19.0 安装器：`artifacts\LLMGateway-Setup-0.19.0.exe`，FileVersion `0.19.0.0`、75.8 MiB、SHA-256 `8E8E32C5F36A8E83BDDEF843550758FFA745E1A5D523E3D1D18E06DCFE56AA09`；只编译，不运行或安装。

- v0.18.0：灵感保存/复制提示、图文复制格式、卡片标题和边框颜色、两行输入提示、自动评审队列与 To Do 登录说明更新。详见下方历史交接记录。

- v0.18.0：灵感成功保存/复制不再弹绿色提示浮窗；复制包包含纯文本、CF_HTML 与带内嵌 PNG 的 RTF；卡片正文摘录移除、标题最多两行，边框按未评审/失败黄、已评审绿、在审蓝显示；新建输入框为两行并在提示首个分号后换行，侧栏最小宽度降至 320 DIU。自动评审只会处理新建时登记并持久化的条目，不再从列表按时间扫描历史未评审记录；编辑现有条目会清除旧评审并等待手动重新评审。To Do 登录说明改为操作步骤并解释当前默认入口尚未配置。无数据库迁移；定向测试 11/11，全量测试 358 项中 349 通过、9 项既有成本/额度及 OAuth 回环环境失败。Release 强制重编译 0 错误、3 条既有警告；未做 GUI/真实粘贴目标验收。
- v0.18.0 安装器：`artifacts\LLMGateway-Setup-0.18.0.exe`，FileVersion `0.18.0.0`、75.8 MiB、SHA-256 `6F3355F456BC99514BC0E21E5A3DF851E84927347E411A86F38ABEB518A23FE0`；只编译，不运行或安装。

- v0.17.0：To Do 登录支持项目方公开 Entra Client ID 的构建期配置（`MicrosoftToDoClientId` MSBuild property 或安装器 `-MicrosoftToDoClientId` 参数），并将自建应用入口收纳至设置页高级区；OAuth 成功后以 SQLite 事务更新当前 Client ID/受保护刷新令牌/清单选择，失败保留旧账号，刷新始终使用已存 Client ID。当前没有项目方 Client ID，默认一键入口暂不可用；自定义应用方式仍可用。无数据库迁移；To Do 服务定向回归 5/5；Release 强制重编译 0 错误、3 条既有警告；全量测试 356 项中 347 通过、9 项既有成本/额度与 OAuth 回环环境失败。未进行桌面 UI/真实 Microsoft OAuth/Graph 验收。安装器 `artifacts\LLMGateway-Setup-0.17.0.exe`，FileVersion `0.17.0.0`、75.8 MiB、SHA-256 `D551925F7706B7F450C5F3358AC3AE7F3CA7D4C006F65E4FC05105B9FC06C914`；仅编译、未执行/安装。

以下是当前代码和验证快照；本文后面的 v0.10.2 及更早版本段落均为历史排障记录。源码已构建不等于已发布，已发布不等于已部署；实际运行版本必须以隔离/线上实例的 `GET /` 响应为准。

- v0.16.9：灵感复制仅发布纯文本与含文字/全部图片的标准 HTML 富文本，移除独立位图/文件列表以避免目标应用择一粘贴时丢文字；编辑页输入框按实际换行及自动折行自适应高度，评审展示随内容增长，移除“灵感内容（第一行 = 标题）”重复标签。无数据库变更；灵感内容/SQLite 定向测试 14/14；Release 强制重编译 0 错误、3 条既有警告；全量测试 351 项中 342 通过、9 项既有成本/配额及 OAuth 回环环境失败。未进行桌面 UI/目标应用剪贴板验收。安装器 `artifacts\LLMGateway-Setup-0.16.9.exe`，FileVersion `0.16.9.0`、75.8 MiB、SHA-256 `13E89E2C7806AD9F85ECEAF9A796EBD689471C95D374282EBEE8604931F9721D`；仅编译、未执行/安装。
- v0.16.8：灵感卡片复制同时提供纯文本、标准 CF_HTML、全部图片文件及首张位图，并在剪贴板发布后验证格式；无法读取的附件会反馈，不再静默跳过。无数据库变更；灵感内容/附件定向测试 13/13 通过，Release 强制重编译 0 错误、3 条既有警告；全量测试 350 项中 341 通过、9 项既有成本/配额与 OAuth 回环环境失败。未做桌面实时剪贴板验收。安装器 `artifacts\LLMGateway-Setup-0.16.8.exe`，FileVersion `0.16.8.0`、75.8 MiB、SHA-256 `1CD5FF309C0C31305AD512F2C85583A2B434D66C6D30CF8FC70427915D514D2D`；仅编译、未执行/安装。
- v0.16.7：提高灵感卡片与新建待保存图片预览的解码宽度至 384 像素；卡片操作按钮独立放在文本与图片预览下方并横跨卡片宽度，避免缩略图覆盖按钮。无数据库变更；灵感内容/附件定向测试 13/13 通过，Release 强制重编译 0 错误、3 条既有警告；全量测试 350 项中 341 通过、9 项既有成本/配额与 OAuth 回环环境失败。未进行桌面 UI 截图验收。安装器 `artifacts\LLMGateway-Setup-0.16.7.exe`，FileVersion `0.16.7.0`、75.8 MiB、SHA-256 `2E6C11A97ED7FD64C297BD69B7F902928C3221044EB81DCB19EFF238C427D0F2`；仅编译、未执行/安装。
- v0.16.6：灵感创建页将自动评审/保存行替换为待保存图片缩略图区（支持移除待保存图片）；自动评审留在底栏，保存使用 `Ctrl+S`。灵感卡片在右侧展示首张附件缩略图，多附件显示张数，列表与归档卡片均覆盖；缩略图限尺寸解码。灵感内容/附件定向回归 13/13；Release 强制重编译 0 错误、3 条既有警告；全量测试 350 项中 341 通过、9 项既有成本/配额与 OAuth 回环环境失败。无数据库变更；未做桌面 UI 截图验收。安装器 `artifacts\LLMGateway-Setup-0.16.6.exe`，FileVersion `0.16.6.0`、75.8 MiB、SHA-256 `588E1FAEA3394A5F7E7CFA292C11001B471A76F1A05C6CD5F74C8065B96419A0`；仅编译、未执行/安装。
- v0.16.5：剪贴板图片不再按来源 MIME 类型做白名单判断，改由 Windows `BitmapDecoder` 自动解码并编码为 PNG；兼容 Windows 截图和常见 BMP/DIB 剪贴板格式，同时保留现有 8 MiB 单图、20 MiB 条目总量、每条最多 4 张限制，并增加原始流/像素边界。灵感内容/附件定向测试 13/13；Release 强制重编译 0 错误、3 条既有警告；全量测试 350 项中 341 通过、9 项仍为既有成本/配额与 OAuth 回环环境失败。无数据库变更；未做桌面实时剪贴板验收。安装器 `artifacts\LLMGateway-Setup-0.16.5.exe`，FileVersion `0.16.5.0`、75.8 MiB、SHA-256 `2360DD49EAFE07756DEA51FEC4C9879F34A9D5D87E6D5889A2ECF3EF6782312C`；仅编译、未执行/安装。
- v0.16.4：灵感创建/编辑框在剪贴板含图片时支持 Ctrl+V 添加附件，普通文本 Ctrl+V 不受影响；创建页暂存图片并与新条目一并保存，遵循最多 4 张/单张 8 MiB/总量 20 MiB 限制；编辑页移除“添加图片”按钮。编辑返回判定改为比较规范化的标题/正文并使用进入编辑时固定的原文快照，避免换行格式误报；`InspirationContentTests` 增加对应回归，定向内容/附件测试 13/13 通过。Release 强制重编译 0 错误、3 条既有警告；全量测试 350 项，341 通过、9 项既有成本/配额/沙箱回环失败。无数据库变更；未做桌面 UI/真实 OAuth 验收。安装器 `artifacts\LLMGateway-Setup-0.16.4.exe`，FileVersion `0.16.4.0`、75.8 MiB、SHA-256 `7C9CD79855264BB65E3C1184E732DD5140B2C8D5BD36F3185511CE97C23D3B0D`；只编译、未执行/安装。
- v0.16.3：OAuth 供应商额度卡片不再展示窗口分钟数与额度来源说明，只保留下次重置倒计时；无内容时收起空行。API Key 供应商的限额窗口和校准说明不变，无数据库变更。Release 强制重编译 0 错误、3 条既有警告；全量测试 347 项，338 通过、9 项既有成本/配额/沙箱回环失败。未启动桌面 UI 或真实 OAuth 请求。安装器 `artifacts\LLMGateway-Setup-0.16.3.exe`，FileVersion `0.16.3.0`、75.8 MiB、SHA-256 `67697D9935B5D75B76EB0B592A0698F05E720297BECFA8753C2D711DA9A0E2A5`；只编译、未执行/安装。
- v0.16.2：修复 Codex OAuth “1.5x”请求失败：集中转换器将 Fast tier 参数由上游拒绝的 `fast` 改为官方 API 文档定义的兼容别名 `priority`；Chat→Responses、原生 Responses 与模型测试共用此路径，关闭开关时保持请求不变，API Key 供应商不受影响。定向测试 12/12；全量测试 347 项，338 通过、9 项既有成本/配额/沙箱回环失败。Release 强制重编译 0 错误、3 条既有警告。无数据库变更；未发送真实 OAuth 账号请求。安装器 `artifacts\LLMGateway-Setup-0.16.2.exe`，FileVersion `0.16.2.0`、75.77 MiB、SHA-256 `23A1E11290400A2D0D12B703BDEC1274CCDC3CF3DD10AE2381A7ACCEB858A8DF`；只编译、未执行/安装。

- v0.16.1：To Do 设置迁移到主窗口“设置”，灵感窗口通过共享服务单向导出；灵感编辑使用独立视图（内容、图片、保存、评审结果和重新评审），归档使用独立列表并可恢复；底栏固定自动评审/置顶/查看归档，P1/P2/P3 使用黄/蓝/灰色。移除 20 秒全量轮询，卡片列表常驻 `ObservableCollection` 并按 ID 增量同步以避免跳动。无数据库 migration；不实施自动 7 天删除。安装器 `artifacts\LLMGateway-Setup-0.16.1.exe`，FileVersion `0.16.1.0`、75.76 MiB、SHA-256 `4C8279BE3A7981D2BA352483E0ACE22E4BC5A26069C0E6DC10E5FBBFC2215683`；桌面 UI 和真实 Microsoft OAuth/Graph 未验收。

- v0.16.0：重排灵感侧栏为三行内容框、自动评审/保存行、主要滚动列表、底部自动评审/置顶/归档行；内容首行解析为标题，其余为正文，支持 Ctrl+S。上下两个自动评审开关同步同一设置；评审模型移到主窗口“模型选择器”。卡片底部仅显示彩色优先级、复制、在审、归档；复制提供纯文本、含全部附件的 HTML 与首图位图，并将活动条目标为在审；右键保留手工评审/图片管理/To Do 导出。To Do 设置当时放在标签栏。灵感窗口保持可调整大小、DPI 感知最小尺寸、默认不置顶以适配 Windows 分屏；沿用既有 SQLite schema 与 `Inspiration.ReviewModel` 键，无新增 migration。安装包 `artifacts\LLMGateway-Setup-0.16.0.exe`，FileVersion `0.16.0.0`、75.8 MiB、SHA-256 `FA984FABD3B3A34F41222B15284596160DC5C72CADC894CB39F8C7ACEEBD9457`；桌面 UI/真实 OAuth 与 Graph 未验收。

- v0.15.0：新增可置顶/可记忆窗口状态的外置“灵感”侧栏（当前仅一枚“灵感”Tab）；使用 SQLite 独立保存灵感、评审结果与图片附件，支持归档、恢复、P0–P3、剪贴板图片；MCP `create_inspiration` 只创建并写入同一 `local` 工作区。手工 AI 评审通过所选本地网关模型运行；自动评审默认关闭，明确开启后才对新建/修改条目自动调用；评审建议与原内容分开，当前条目及最多 40 条摘要发送到所选模型，图片不会发送。系统限制并发与附件尺寸，缺少模型/Key 时保留队列并抑制立即重试。可选 Microsoft To Do 使用用户自有 Entra 公共客户端 PKCE 登录，通过 Graph 一次性单向导出任务；刷新令牌以当前 Windows 用户 DPAPI 加密，无 Client Secret、无双向同步。迁移 `202609230017_Inspirations` 新建条目、评审、附件表。Release 强制全量重编译 0 错误、3 条既有警告；定向测试 30/30；全量测试 342 项，333 通过、9 项既有成本/配额/沙箱回环失败。未启动桌面应用截图验收，未运行真实账号 OAuth/Graph 导出；未构建或执行安装器/管理器。

- v0.14.0：OAuth 模型详情卡片新增“1.5x”Fast tier 开关，按模型持久化，默认关闭；启用后 Chat→Responses、原生 Responses 和 OAuth 模型测试请求使用 `service_tier=fast`，未启用时保留请求方原 tier。数据库迁移新增 `provider_models.UseFastMode`（默认 false）。Release 强制全量重编译 0 错误、3 条既有警告；定向回归 18/18；全量 312 项 = 303 通过、9 项已知配额/成本与回环环境失败。安装包 `artifacts/LLMGateway-Setup-0.14.0.exe`（75.6 MiB，FileVersion `0.14.0.0`，SHA-256 `E5F7BDCF5AFE44092B18362F07674B75049138288BE10E4136B1648ECE380AB7`），self-contained/版本/XBF/PRI/.NET Runtime 门禁通过。安装器未运行；已有用户实例运行，未启动开发版或真实 OAuth 请求。

- v0.13.0：内置 Codex 客户端标识更新到 `0.156.1`，模型目录 query/header 和 Responses request profile 使用一致版本；不再静态兜底模型，保留“上游账号目录返回什么有效 ID 就展示什么”的行为。新增 version-bound、win-x64、self-contained Inno Setup 安装器，用户级安装/卸载注册，同 AppId 可覆盖升级，构建只产出 setup EXE。Release 全量强制重编译 0 错误、3 条既有警告；OAuth 客户端定向测试 15/15 通过；完整测试 308 项中 299 通过、9 项既有成本/配额与沙箱回环失败。payload 685 文件/286.5 MiB，安装器 `artifacts/LLMGateway-Setup-0.13.0.exe` 75.5 MiB，FileVersion `0.13.0.0`，SHA-256 `B221449A836009A96B8C53CAEFBB8B646B9ADE2C197DA6F0C1CF352731318F3D`。NuGet 用户配置受沙箱拒绝，打包复用了已有 win-x64 还原资产；未执行安装器、未安装程序、未用真实 OAuth 账号验收。

- v0.12.12（历史）：按用户要求移除 OAuth 模型目录对 `visibility=hide` 与 `supported_in_api=false` 的过滤；目录中可解析出 ID 的模型均进入网关列表。移除 GPT-6 Sol/Luna 静态补录，避免把账号目录未提供的模型伪装成该 OAuth 账号可用。Release 编译 0 错误、3 条既有警告；自包含包门禁通过（685 文件、3 XBF、5 PRI、运行时文件齐全、FileVersion `0.12.12.0`）。当时未运行测试，未用真实 OAuth 账号复验目录/调用。

- v0.12.11（被 v0.12.12 修订）：曾在 OAuth 目录缺少模型 ID 时补入 GPT-6 Sol/Luna，并过滤上游隐藏/不可用条目；之后收到 ChatGPT OAuth 的 GPT-6 Luna 不支持错误，已按用户要求移除该静态兜底和过滤。`ReasoningEffort.Max`、版本动态读取的发布脚本/门禁及 `0.12.11.0` 发布记录保留为历史。

- 已完成：搜索请求每分钟限制、搜索配额旁路持久化与并发防丢更新、Race 空结果兜底、DSH `max_uses` 调度提示与搜索错误脱敏。
- 已完成：DeepSeek Direct/Race reasoning replay（流式赢家发布前完整初始化）、MCP 识图有界读取与诊断日志脱敏、Responses usage 旁路失败可观测性。
- 已完成：App/Server 版本集中管理、manifest 版本同步、固定 SDK、受限于 `artifacts` 子目录的可复现 win-x64 发布脚本与产物门禁；EF Core SQLite 升至 10.0.12，解析 SQLitePCLRaw 2.1.12。
- 已完成 OAuth 供应商模型测试：详情页单模型/批量测试通过 loopback + Local API Key 调用 `/admin/oauth/codex/test`，Server 使用 OAuth 凭据调用 Responses；基础套件覆盖文本、流式、Reasoning、Tool Calling，高级无等价探针时明确返回未判定。
- 已修复 OAuth Responses 测试请求体：Codex 后端要求结构化 `input` 消息、`input_text` 内容块和 `store:false`；测试失败摘要现在保留安全的上游错误码/消息。
- 已修复 OAuth Responses 模型探针的实时请求形状：基础探针统一使用 `stream:true`，移除 Codex 当前拒绝的 `max_output_tokens`；定向回归覆盖四项基础测试。
- 已修复 OAuth 下游 Responses 转发：`CodexResponsesExecutor` 在首次请求和 401 重试前移除 Codex 不接受的根级 `max_output_tokens`，API Key 供应商路径不受影响。
- v0.10.9 定向回归新增 OAuth 上游请求捕获测试，确认归一化后的 JSON 不包含 `max_output_tokens`。
- v0.10.10 删除首页 Responses 独立开关；`/v1/responses` 跟随网关进程生命周期，旧 `ResponsesProtocol` 设置值保留但忽略，并新增端点回归测试。
- v0.12.0 在 v0.11.0 基础上新增双向协议适配：Responses 请求可转为 Chat Completions 调用，Chat JSON/SSE 响应可转回 Responses；供应商协议可持久化配置，模型可覆盖供应商默认值。Race 适配仍未实现。
- v0.12.1 修复 Chat→Responses 适配器误拒 `store` 参数：显式值透传，缺省保持 `store:false`，新增回归测试。
- v0.12.2 修复 OAuth 多轮 Chat→Responses 适配：历史 `assistant` 文本使用 `output_text`，拒答使用 `refusal`，避免第二轮请求因 `input_text` 位置错误返回 400。
- v0.12.2 验证：OAuth 适配器定向测试 **10/10 通过**；全量测试 **287 项，278 通过、9 项既有基线/环境失败**（ProviderQuota 2、Cost 1、CompositeModelCost 5、OAuthFlow HttpListener 1）。
- v0.12.3 修复 Responses→Chat 工具调用转换：非流式请求拒绝空 `name`/`call_id`，流式请求等待完整工具元数据后再输出 Chat `tool_calls`，并合并 `function_call_arguments.done` 与 `output_item.done` 的参数信息，避免下游收到空工具名/空 ID。
- v0.12.3 验证：OAuth 协议转换定向测试 **18/18 通过**；全量测试 **294 项，285 通过、9 项既有基线/环境失败**，失败清单与 v0.12.2 基线一致。
- v0.12.4 新增 OpenAI OAuth 账号实时额度读取：沿用 OAuth 账号凭据与 `ChatGPT-Account-Id` 调用账号额度接口，兼容 `primary`/`secondary`、重置时间、Credits、计划与额度桶字段；供应商详情页在“限额参考”中独立展示实时账号窗口，不参与路由、鉴权、启停或下游请求拦截。管理端点为受 Local API Key 保护的 `/admin/oauth/codex/usage`，失败只显示脱敏错误状态。
- v0.12.5 将 OAuth 账号实时额度直接接入既有“限额参考”控件：复用 5 小时/周 `QuotaRing`、颜色状态、已用/剩余文本、重置时间和刷新区域；隐藏 OAuth 不适用的 CNY 配置、调用启动、校准和月度卡片，API Key 供应商原有行为不变。
- v0.12.6 新增 OAuth 额度快照与套餐周期推算：成功额度刷新写入不含凭据的 90 天历史；管理端点 `/admin/oauth/codex/quota-estimate` 使用当前配置的模型价格重新计算网关 Token 成本，并与同一账号/重置周期的 `used_percent` 增量反推 5 小时/周套餐额度。详情页“推算套餐额度”只显示结果，不自动写入 CNY 限额配置。
- v0.12.7 打开 OAuth 供应商详情时先恢复最近一次成功保存的额度快照，再发起实时刷新；实时刷新失败保留已显示额度并提示状态，API Key 供应商流程不变。
- v0.12.8 统一供应商详情额度刷新入口：从其他导航页返回、托盘隐藏窗口重新显示、供应商列表进入详情都会重新获取；OAuth 仍缓存优先，重置信息按剩余间隔自适应显示天/小时/分。
- v0.12.9 OAuth 重置倒计时按剩余时间向下显示到分钟（`2小时30分`），左侧 NavigationView 展开宽度调整为 190 DIU。
- v0.12.10 左侧 NavigationView 展开宽度进一步调整为 170 DIU。
- v0.12.5 验证：全量测试 **300 项，292 通过、8 项既有基线失败**；Release 全量编译、版本门禁与自包含发布通过。实际 OpenAI 账号额度线上读取和桌面视觉验收仍需在用户明确授权后进行。
- v0.12.6 验证：新增推算相关定向测试 **24/24 通过**；全量测试 **307 项，299 通过、8 项既有基线失败**。
- v0.12.7 验证：OAuth 额度端点、套餐推算和快照相关定向测试 **18/18 通过**；Release 强制重编译 0 个错误；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**（配额/成本基线 8 项、OAuth `HttpListener` 回环监听 1 项）。
- v0.12.8 验证：Release 强制重编译 0 个错误；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**（成本/配额基线 8 项、OAuth `HttpListener` 回环监听 1 项）；OAuth 额度端点、套餐推算和快照相关定向测试 **18/18 通过**。实际桌面窗口恢复与 OpenAI 额度线上读取仍需在用户环境中确认。
- v0.12.9 验证：Release 强制重编译 0 个错误、3 个既有警告；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**；自包含发布包门禁通过（3 XBF、5 PRI、运行时文件、文件版本 0.12.9.0）。
- v0.12.10 验证：Release 强制重编译 0 个错误、3 个既有警告；全量测试 **307 项，298 通过、9 项既有基线/本机环境失败**；版本门禁通过。
- v0.12.4 验证：额度客户端/管理端点定向测试 **26/26 通过**；全量测试 **300 项，291 通过、9 项既有基线/环境失败**。自包含发布与实际 OpenAI 账号额度线上读取仍需在用户环境中验证。
- v0.12.0 定向回归：双向协议转换、双向 SSE、API Key 适配器与供应商迁移共 **19/19 通过**；全量测试 **283 项，274 通过、9 项既有基线/环境失败**（ProviderQuota 2、Cost 1、CompositeModelCost 5、OAuthFlow HttpListener 1）。
- v0.11.0 验证：协议转换 4/4、SSE 状态机 2/2、OAuth Chat 适配器 2/2 通过；完整测试 **277 项，269 通过、8 项既有基线/环境失败**。
- v0.10.8 验证：`CodexOAuth*` 定向测试 **37/37 通过**；完整测试 **267 项，258 通过、9 项既有基线/环境失败**，失败清单与修复前基线一致。
- v0.12.10 将生成自包含发布包 `artifacts/LLMGateway-App-0.12.10`（发布后以本轮门禁实测文件数、`.xbf`/`.pri` 和运行时文件为准）；正式运行应从该目录启动 `LLMGateway.exe`，不能直接启动 `bin/Release` 下的 framework-dependent 开发输出。
- 已完成 OAuth Provider 第四阶段：内置 OpenAI/Codex 官方浏览器授权参数（Authorization/Token/Responses 地址、client_id、scope、PKCE 附加参数），不再要求用户手填 OAuth 信息；浏览器回调已对齐 Codex 注册 URI `http://localhost:1455/auth/callback`，1455 占用时回退 1457；ID token 可直接解析账号身份，Responses 请求带 `ChatGPT-Account-Id`（若 token 提供）；供应商页新增「GPT OAuth」入口，没有 OAuth 供应商时自动创建本机账号供应商，卡片提供「获取模型」并通过受保护的管理端点读取 Codex 模型目录。OAuth 卡片沿用供应商页主题但不复用 API Key 表单，只管理本机账号状态、登录/重新登录、获取模型、启用/停用和移除。内置参数默认优先并忽略旧手填覆盖，只有高级对话框主动关闭内置模式才启用自定义值；未读取浏览器 Cookie 或 Codex `auth.json`。
- 审查修复定向回归：搜索配额、DSH 转换、DeepSeek replay、Race、MediaInput、MCP 识图共 **50/50 通过**。
- v0.12.0 全量构建：**0 个错误、3 个既有 WinUI/未读参数警告**；`Validate-Project.ps1` 与发布目录门禁均通过。
- 当前仍明确未实现：Responses 协议下 Race 完整执行器、MCP 视频/音频识别、真实 OpenAI 账号登录/刷新/Responses 上游额度验收，以及未授权的 DSH 直连核心包修改。内置 OAuth 参数来源已按 OpenAI Codex 官方公开实现核对，但不得把离线测试写成已完成真实 OpenAI 登录。


- **v0.10.2 DeepSeek 思考模式 reasoning_content 回传兼容（2026-09-14）**：用户报「DSH 调 DeepSeek-V4.1-Flash，不论直连还是走网关都报 `The reasoning_content in the thinking mode must be passed back to the API`」。
  - **官方规则**（`api-docs.deepseek.com/guides/thinking_mode`）：请求带 `tools` 时，工具循环里的每条 `assistant`（含 `tool_calls`）必须把上一轮 `reasoning_content` 原样回传，否则 400；请求末尾是 `user` 消息时不强制。
  - **实测二分（直连 `api.deepseek.com`，逐形状验证）**：`{assistant, content:"", tool_calls:[...]}` 且**末尾是 `tool` 消息** → 400；补 `reasoning_content:""` → 200；`reasoning_content:null`、空 `reasoning_details:[]`、assistant 完全没有 `content` 字段 → 400。关键分水岭：**DeepSeek 自己签发的 tool_call id 缺失该字段会 200（服务端有兜底缓存），外来 tool_call id（其它厂商签发，例如切换模型后残留的工具调用）必然 400**——这正是 DSH 会话「先用 GPT-5.6-Luna 出工具调用、再切到 deepseek-official 继续」踩中的组合（`session-f80593df` turn 391 step 2，重试 5 次全 400，用户最后切回网关模型）。
  - **网关侧修复**：新增 `src/LLMGateway.Server/DeepSeekThinkingReplay.cs`（`DeepSeekThinkingReplay` + `DeepSeekReasoningCache` + `DeepSeekReasoningReader`）。直连路径（`ChatCompletionProxy`）与竞投路径（`RaceExecutionService.PrepareCandidates`）在 `ReplaceModelId` 之后判断上游主机（默认 `api.deepseek.com` 及子域；`app_settings: Upstream.ThinkingReplayHosts` 可追加镜像/自建主机），命中则给「带 `tool_calls` 但 `reasoning_content` 非字符串」的 assistant 消息补齐：流式/非流式响应里捕获的推理文本按 `tool_call id` 缓存（2h TTL / 4096 条上限 / 按 provider 隔离），命中用真实推理，否则空串；顺带删除会被同样拒绝的空 `reasoning_details`。`DeepSeekReasoningCache` 在 `GatewayHost` 注册为单例，两条路径共用。
  - **验证**：新增 `tests/LLMGateway.Tests/DeepSeekThinkingReplayTests.cs`（14 项，含真 Kestrel 端到端「第 1 轮缓存 → 第 2 轮客户端丢字段 → 转发体被补成真实推理」）；全套 226 项 = 213 通过 + 13 既有环境失败（与 `HEAD` 基线逐条一致）；隔离实例 8399 打真实 DeepSeek 上游 A/B：旧构建「外来 tool_call id 缺字段」「`reasoning_content:null`」均 **400**（复现用户报错），新构建同样请求 **200**。
  - **DSH 直连路径（不经网关）仍需 DSH 侧改动**，三种可选，**都不在本仓库范围内，需用户确认后再动**：
    1. **改 DSH 核心包 1 行（推荐，保住思考能力）**：运行时 `@deepseek-ai/dsh-llm-deepseek/lib/index.js` 的 `serializeAssistant`，把 `...reasoning.length > 0 ? { reasoning_content: reasoning } : {}` 改成恒定带字段（无推理时给空串）。属核心补丁，按惯例要落 `dsh-patches` 重放脚本 + `core-patches-guide.md` 记录。
    2. **纯配置（不动核心）**：在 `~/.dsh/settings.yaml` 的 `llm-pi-ai.providers` 下新增一个指向 `https://api.deepseek.com/v1` 的供应商（`api: openai-completions` + `apiKeyEnv: DEEPSEEK_API_KEY` + `compat: { requiresReasoningContentOnAssistantMessages: true }`，models 加 `deepseek-flash`）——pi-ai 的 `openai-completions.js` 在 `model.reasoning` 且该字段缺失时会自动补 `reasoning_content: ""`。代价：模型选择器里要改用这个新供应商条目。
    3. **最省事但有代价**：把该模型思考强度选 `off`（适配器发 `thinking:{type:"disabled"}`），不再产生 reasoning，自然不触发校验。
    - 另建议给 `llm-pi-ai.providers.llm-gateway` 也加 `compat.requiresReasoningContentOnAssistantMessages: true` 作双保险（网关侧 0.10.2 已兜住）。

：`/v1/chat/completions` 直连路径此前用 `CapabilityMatchResult.Evaluate(model.Capabilities, requirements)`（`allowUnknown=false`）做能力门，把 `Unknown`（没测过/没配）与 `Unsupported` 同等拒绝。实测症状：DSH 会话里只要历史消息带过图片（用户粘贴的截图，或 computer-use 等工具返回的截图 tool 结果），而目标模型 `Vision` 为 `Unknown`，网关就**在联系上游之前**返回 `422 provider_model_capability_mismatch`；DSH 的重试策略（`mode: always`）把一次失败放大成 5~8 次，表现为「通过网关使用 DeepSeek 官方源时请求成功率下降」，用户最后只能手动切模型。**取证**：`logical_requests` 里 `DeepSeek/DeepSeek-V4.1-Flash` 出现成簇的 `Rejected 422`（09-10 15:04、09-12 15:43 各 5 次，间隔几秒=重试）；DSH 会话 `session-4c23d292` turn 87 与 `session-f80593df` turn 371 记录 `422: {...provider_model_capability_mismatch}` + `llm/retry`；用 DPAPI（仅内存解密供应商密钥、不打印不落盘）直连 `api.deepseek.com` 发 `image_url` 得到 **HTTP 200 且模型正确描述图像** → 上游支持图片，是网关误拒。**修复**：直连路径改 `allowUnknownCapabilities: true`（只拒绝显式 `Unsupported`，`Unknown` 放行交由上游裁决，与竞投池 `AllowUnknownCapabilities` 语义及「未知不伪造」原则一致）；422 错误信息点名具体能力；MCP `describe_image` 的 Vision 门同口径修正。**验证**：新增 `ChatCompletionCapabilityGateTests`（临时数据目录 + 本地假上游 + 真 Kestrel，端到端打 `/v1/chat/completions`）3 项，`ImageRecognitionToolsTests` 增 1 改 1；全套 212 项中 199 通过、13 失败且与 `HEAD` 基线失败清单**逐条一致**（Codex/Cost/Quota/OAuth 等环境相关旧失败）；隔离实例（8399 + 独立数据目录 + 独立 DB 快照，未触碰运行中的 8317）打真实 DeepSeek 上游：图片请求修复前 422 → 修复后 **200**，`response_format json_schema` 由网关 422 变为上游真实 400 `This response_format type is unavailable now`。**未部署**：运行中的 8317 仍为 0.10.0，交付包已 staged 于 `artifacts/LLMGateway-App-0.10.1`（685 文件 / 3 xbf / 5 pri / 无 `LLMGateway.Server.exe`），需用户退出托盘后同步默认 bin。


- **v0.9.3 修复「关闭窗口后不留托盘」回归**（用户反馈：新版本点窗口关闭按钮后软件直接退出，不再驻留托盘）：
  - **根因**：托盘驻留依赖 `TrayIcon` 对主窗口 HWND 的 `SetWindowSubclass` 拦截 `WM_CLOSE`（返回 1 阻止默认关闭并 `SW_HIDE`）。WinUI 3 标题栏关闭按钮在部分运行时路径下不产生该 HWND 消息，而是直接触发 `AppWindow.Closing` → `Window.Closed`；`App.OnWindowClosed` 因此把「用户只是想关窗口」误判为真实退出（`_isExiting=true`）→ 托盘 Dispose、网关随进程终止。
  - **修复**：`App.OnLaunched` 在创建窗口后挂 `_window.AppWindow.Closing += OnAppWindowClosing`；处理器在 `!_isExiting && CloseToTrayEnabled` 时 `args.Cancel = true` 并调用 `HideToTray()`（SW_HIDE 到托盘）。这是 WinUI 3 官方推荐的「拦截关闭」事件层，位于 HWND 消息之上，不依赖消息循环路径。原 `WM_CLOSE` 子类拦截保留作兜底（两条链路都指向同一 `HideToTray()`，幂等）。`OnWindowClosed` 语义不变：仅显式退出（托盘菜单「退出」）或用户关闭「关闭窗口后最小化到系统托盘」设置时才做退出清理——该设置关闭后点 X 仍是真退出。
  - **验证**：隔离副本 `.isolated-tray-build-093-20260831-2005` 中 `--no-incremental` 全量编译 0 错误（3 既有警告：CS9113×2、WMC1506）；自包含发布 `artifacts\LLMGateway-App-AllInOne-0.9.3-retry\` 校验通过（511 文件、xbf×3、pri×5、无 Server.exe、runtimeconfig 为 includedFrameworks 自包含布局、exe FileVersion 0.9.3.0）。经用户授权「先备份再镜像」部署到实际启动 bin（部署时首次因网关仍在运行被文件锁中止 exit 11，未产生混合状态——robocopy /MIR 失败即中止；用户托盘退出后重新镜像成功）。
  - **回滚**：旧 v0.9.2 bin 完整备份于 `artifacts\bin-backup-v0.9.2-20260901-005514\`（712→511 文件级回滚：把备份内容全量拷回即可）。
  - **版本**：App 与 Server 同步 0.9.3。
- **v0.9.2 使用统计/请求日志性能优化**（用户反馈：长时间使用后首页/使用统计/请求日志加载变慢卡顿）：
  - **单次读取汇总+分组**：`SqliteUsageLedger.GetUsageSnapshotAsync(groupBy, from)` 一次读取同时产出 `UsageSummary` 与 `UsageGroup` 列表；旧实现 `GetSummaryAsync` 与 `GetGroupsAsync` 各自 `ReadRecordsAsync` 全量扫描同一窗口两遍。聚合语义（`SumOrUnknown`、CNY 折算、缓存节省）完全复用 `UsageAggregator`，未改动。
  - **竞争统计按窗口过滤**：`LoadRaceStatsAsync` 改用新增重载 `GetRecentAsync(maximum, from)`（SQL 内 `StartedAtUtc >= from` 过滤后再 `Take`），不再每次进页拉全部历史 10_000 条；上限仍为 10_000，语义与旧版一致。**无竞争池时直接跳过读取**（旧实现即使没有池也全量拉 10_000 条）。
  - **页面加载版本号守卫**：`_usageLoadVersion` / `_logsLoadVersion` 让快速切页、组合框切换、状态变化触发的过期加载在 await 后直接丢弃，不再叠加多次全量读取与 UI 重建。
  - **IN 子句分批**：`ReadRecordsAsync` 的 `requestIds.Contains(...)` 改 `Chunk(900)` 分批取回，规避 SQLite 变量数上限（SQLITE_MAX_VARIABLE_NUMBER），数据量增长后不炸。
  - **新迁移 `20260831_008_UsageLedgerPerformance`**：`logical_requests` 增加复合索引 `IX_logical_requests_StartedAtUtc_PublicModelId`（`GatewayDbContext` 模型同步 `HasIndex(new { StartedAtUtc, PublicModelId })`），加速「窗口 + 竞争池 ID」过滤；启动时 `MigrateAsync` 自动应用。
  - **版本**：App 与 Server 同步 0.9.2。
- **v0.9.1 防止重复启动（单实例保护）**：
  - **实现**：新增 `src/LLMGateway.App/SingleInstanceGuard.cs`（命名互斥体 `Local\LLMGateway.SingleInstance.Mutex` + 命名自动重置事件 `Local\LLMGateway.SingleInstance.Activate`）。`App.OnLaunched` 在任何窗口/网关创建之前创建 guard；第二实例发现互斥体被占 → `SignalFirstInstance()` 唤醒第一实例（复用托盘 `ShowMainWindow()` 的 SW_RESTORE + SetForegroundWindow + 二次 Activate 恢复链路）→ `Exit()` + `Environment.Exit(0)` 立即退出；事件不可用时兜底 Win32 MessageBox「LLM Gateway 已在运行。」。
  - **健壮性**：上个实例异常退出残留的废弃互斥体（`AbandonedMutexException`）由等待方自动获得所有权自愈；激活请求先于窗口创建的竞态用 `_pendingActivate` 标记、窗口就绪后补弹；`Dispose()` 先置 `_disposed` 再 Set 事件，保证监听线程不会被「结束监听」误触发激活回调；退出路径（托盘退出 + 真实关窗）均释放句柄。
  - **范围说明**：互斥体用 `Local\` 前缀（仅当前登录会话），不同 Windows 用户各持独立数据库与端口空间、互不阻塞；Server 独立调试进程不在保护范围内（其重复启动会自然因端口占用失败）。
  - **顺手修复（经用户确认）**：`src/LLMGateway.Providers/Search/MetasoSearchAdapter.cs` 两处预置 CS1503 编译错误（`out DateTimeOffset?` 传给 `TryParse` 的 `out DateTimeOffset`；`new DateTimeOffset(DateOnly, TimeSpan)` 两参构造不存在）→ 改为 `out var parsedDate` 成功赋值 + `dOnly.ToDateTime(System.TimeOnly.MinValue)`，语义不变。此前被增量编译的 obj 缓存掩盖（见 AGENTS.md 陷阱 22）。
  - **验证**：全量 `--no-incremental` Rebuild 0 错误（仅既有警告 NU1903×8/CS9113×2/WMC1506）；测试 108/108 全绿（对隔离构建的 `LLMGateway.Tests.dll` 直跑 VSTest，未触碰运行中网关）；隔离发布 `artifacts\LLMGateway-App-AllInOne-0.9.1\` 已校验（App/MainPage/MainWindow.xbf + LLMGateway.pri 齐全、LLMGateway.exe FileVersion 0.9.1.0、无 LLMGateway.Server.exe 残留）。运行中的旧进程未受影响，待用户退出后同步 bin 生效。

- **v0.9.0 搜索工具中转与多源聚合调度**：
  - **上游接入**：适配器层支持接入 Tavily Search API、阿里云百炼 WebSearch API、秘塔 AI 搜索 API、Serper (Google Search)、Brave Search API、SearXNG 自建引擎、通用自定义 HTTP API 以及外部 MCP 搜索服务（Streamable HTTP/SSE）。
  - **下游统一暴露**：提供统一的 `POST /v1/search` 与 `GET /v1/search` HTTP 端点（受 Local API Key 保护），并在 `/mcp` 端点注册统一的 `web_search` MCP 工具，供各类 AI 客户端（Claude Code / DeepSeek Harness / OpenCode / Cursor 等）调用。
  - **五大额度调度策略**：优先级降级（Priority Failover）、配额轮换（Quota Rollover）、权重随机分配（Weighted Random）、免费/低成本优先（Cost First）、并发竞速加速（Race Speed）。
  - **额度与熔断机制**：支持设置每日调用上限、每月调用上限、单次调用预估费用与连续失败智能熔断冷却。
  - **WinUI 3 界面**：新增「搜索中转」页面，包含全局服务开关、调度策略下拉选择、已配置搜索源卡片（增删改查、开关、连通性测试）、MCP 配置 JSON 一键复制，以及即时搜索调试面板。
  - **测试覆盖**：新增 10 个测试用例，全套测试从 98 个增加至 108 个全部绿灯通过（`dotnet test` 108/108 PASS）。

- **v0.8.22 托盘单击兼容性修复**：`NOTIFYICONDATAW` 的 `szInfoTitle` 修正为原生 `WCHAR[64]`，注册后设置 `NOTIFYICON_VERSION_4`（失败回退 v3），同时兼容 `NIN_SELECT`、传统鼠标通知和 v4 低字通知编码并对重复通知去重；托盘回调经 WinUI `DispatcherQueue` 调度，窗口恢复依次执行 `SW_SHOW`、`SW_RESTORE`、`BringWindowToTop`、`SetForegroundWindow` 和二次 `Activate`。v4 回调按官方定义解析为 `LOWORD(lParam)=通知码`、`HIWORD(lParam)=图标 ID`。
- **运行约束**：本轮开发、诊断和编译未终止运行中的 `LLMGateway.exe`（PID 15700）；`http://127.0.0.1:8317/` 持续返回 `0.8.20`，说明现有旧进程未被替换。源码/项目版本已更新为 `0.8.22`，需在允许短暂停机的窗口重新发布后，用户才能实际点击验证新托盘修复。
- **验证结论**：在工作区内新建的 `.isolated-tray-build` 隔离副本中，使用本地 NuGet 缓存、`-m:1` 单节点和 `-r win-x64` 完成 Server 与 App 编译；App 编译 0 错误、3 条输出警告（`CS9113` 重复出现、`WMC1506`），没有覆盖默认输出；隔离目录已清理。测试程序集此前编译成功，但 `dotnet vstest` 被沙箱禁止测试宿主调用 `OpenProcess`（Win32Exception 5）中止，未能在本轮复跑测试。默认运行进程未受影响。

- **v0.8.19 分组列表/竞争统计布局修复 + 首页空白修复**：① 使用统计分组行与竞争统计行由 ListView 改 **ItemsControl + 四列全 `*` 等宽**（间距 8px）——列边界跨行一致、随窗口缩放；修复「按日期聚合列间距不均」（根因：`Auto` 成本列随内容变化 + 每行独立 Grid 使 `*` 列宽各行不同）与「半屏时竞争统计卡片高度异常」（根因：嵌套在外层 ScrollViewer 中的 ListView 测量拉伸，ItemsControl 无虚拟化容器不拉伸）；② **首次启动首页空白**根因 = `RestoreNavOrderAsync` 菜单重排 `items.Clear()` 触发 SelectionChanged(SelectedItem=null) → 全部区块 Collapsed——修复：`ApplySectionVisibility` 抽取 + null 兜底显示首页 + 构造函数与 Page_Loaded 双重刷新；③ 删除 `LoadUsageAsync` 遗留的**重复嵌套 foreach**（每个分组行被添加 N 次，上轮修复残留）；④ 竞争统计成本 1 位小数。
- **v0.8.18 使用统计分组列表精度与布局**：按日期/供应商/模型聚合行的「输入/输出」Token 与「成本」改 1 位小数（`FormatTokens(..., 1)` / `FormatCost(..., 1)`）；分组行四列间距 12→8、键列 140→120，请求与成功/输入输出/成本列 `*` 星号按窗口自适应。
- **v0.8.17 请求日志失败卡片变红 + 新增「关于」页面**：① 请求日志页卡片背景改为绑定 `RequestLogEntry.CardBackground`（失败/4xx/5xx 整卡 15% 语义红底，与首页一致）；② 新增「关于」页面（导航项 Icon=`Help`，版本号动态读取 InformationalVersion）。**排障**：`Icon="Info"` 不在 Symbol 枚举 → 启动即崩 XamlParseException（陷阱 4 变体）；「关于」页空白根因 = insert_after_line 行号漂移导致 AboutSection 嵌进 SettingsSection 内部（父容器 Collapsed），已移出（陷阱 21）。

- **v0.8.12 导航拖拽 + 展示精修**：① **侧边导航拖动排序真正可用**——CanDrag 手势被 NavigationView 内部容器吞掉（v0.8.9~0.8.11 三版实测拖不动），改为 PointerPressed/PointerMoved 检测 8px 阈值后 `StartDragAsync` 编程式启动（AGENTS.md 陷阱 19）；② 失败请求日志卡片淡红底 + 文案「失败」；③ 日志/统计用量标签中文（缓存/输入/输出）、时间 1 位小数。

- **v0.8.11 请求日志成本展示**：失败请求（上游 4xx/5xx，无 usage）标注「失败，无用量」，与「已标价但缺数据 → 成本未知」区分；日志行成本改 2 位小数。

- App 与 Server 已同步到 v0.8.15；App 内嵌 Kestrel 是唯一用户入口，Server 项目仍可独立运行用于 API 调试。
- **v0.8.6 关键修复**：① **Vision 图片测试 HTTP 400**——测试图原为 BMP（DeepSeek 等视觉 API 不接受）→ 手写 PNG 编码器（IHDR/IDAT zlib/IEND + CRC32）改 `data:image/png`；② **识图模型选择可靠性**——`mcp-debug.log` 记录实际解析模型（public/upstream/configured），UI 回填发现配置失效（供应商/模型被删或 DisplayName 变化）自动清除回退自动并提示；③ **思考强度多选下拉**（DropDownButton + MenuFlyout 内嵌 ToggleMenuFlyoutItem，none~xhigh）；④ **TokenSpeed 复用 TTFT 测量**（同一次流式请求的 TTFT + token 速率，顺序测试请求 6→3 轮，成本优化而非减轮数）。详见 CHANGELOG 0.8.6。
- **v0.8.5 关键修复**：① **刷新模型页最后供应商被停用（彻底根因）**——容器回收时 x:Bind 批量更新不保证按声明顺序，旧 Tag + 新 IsOn 写库致错；4 个开关改 `DispatcherQueue.TryEnqueue` 延迟 + `ReferenceEquals` 校验（AGENTS.md 陷阱 17 升级）；② **测试记账解析真实 usage**（统计 Token/成本可见）；③ 测试运行中禁用「运行测试」按钮；④ 测试结果合并「不确定+失败 → 未通过」；⑤ TTFT 单位 s；⑥ 统计/日志页删刷新按钮、进页自动刷新；⑦ 竞争统计只统计 Race 请求；⑧ Key 选择器只显示名称。详见 CHANGELOG 0.8.5。
- **v0.8.4 关键修复**：① **统计为 0 的根因**——模型测试中心直连上游不经过网关 ledger → `ModelTestService` 注入 `IUsageLedger`；② 识图卡片开关去 `Header` 同行垂直居中；③ 点卡片先选 Local API Key 再生成配置；④ MCP 诊断日志 `%TEMP%\mcp-debug.log`。**MCP 识图实测结论**：Tokeny 调 describe_image 卡在火山方舟 Seed-2.1-Turbo >100s，非代码缺陷，建议换更快的 Vision 模型。详见 CHANGELOG 0.8.4。
- **v0.8.2 关键修复**：① **ContentDialog 内只读 TextBox 渲染 bug**（截图实锤：只显示首字符）——MCP 配置/Key 显示/Key 生成弹窗全部改 TextBlock（`IsTextSelectionEnabled` 保持可复制）；② 识图卡片改为**点击卡片本身**查看 MCP 配置（删除「查看 MCP 配置」按钮），开关水平靠右、垂直居中；③ MCP 服务名改 `Image-Recognition`（Dictionary 构造，匿名类型不支持连字符 key）；④ Key 生成弹窗新增「Key 名称」输入（确认时改动落库）；⑤ Key 卡片停用改右侧 ToggleSwitch（Tag 绑卡片、幂等保护、失败回拨，同开关模式）。详见 CHANGELOG 0.8.2。
- **v0.8.1 关键修复（竞态根因）**：① 详情页返回「添加供应商」按钮消失——`ProviderDetailBack_Click` 未恢复按钮，已补；② **开关概率性错写状态**——ListView 容器回收/重建时 x:Bind 按声明顺序更新，原声明 `IsOn` 在前 `Tag` 在后，IsOn 变化同步触发 `Toggled` 时 Tag 还是旧数据源 → 用「旧 Tag + 新 IsOn」写库致错误停用/启用。修复：`Tag` 移到 `IsOn` 前 + 开关处理器幂等保护（`Source.Enabled == IsOn` 跳过写库）。铁律见 AGENTS.md 陷阱 17，供应商/模型/竞争池/API Key 四个开关均已按此模式。③ 识图卡片新增「MCP Server」开关（`Mcp.Enabled`，默认开，关 → /mcp 403）+「查看 MCP 配置」弹窗（mcpServers JSON 一键复制）；④ 价格编辑器删 Cache Write 字段、货币改 RMB/USD 下拉默认 RMB；⑤ 竞争池卡片删「编辑」、启停改右侧 ToggleSwitch、停用变红。详见 CHANGELOG 0.8.1。
- **v0.8.0 新功能（MCP 识图 + 模型选择器页）**：网关内嵌 MCP Server（Streamable HTTP，`/mcp`，`ModelContextProtocol.AspNetCore` 2.2.0），暴露 `describe_image` 工具（data URL / http(s) URL / 本地绝对路径输入，内置提示词 = 根目录「辅助视觉模型提示词.md」全文内嵌，返回结构化 JSON，能力校验 + usage 记账，RequestId 前缀 `mcp-`）；UI 导航「竞争池」更名「模型选择器」并新增「识图模型」卡片（app_settings `Mcp.VisionModel`，空 = 自动第一个已启用 Vision 模型，选择即热重载）；`Capability.Audio` 枚举预留；`GatewayHost.CreateHost` 增加可选 `dataDirectories` 参数（测试隔离，不触碰真实 DB）。MCP 客户端连接：`http://127.0.0.1:8317/mcp` + Bearer Local API Key。详见 CHANGELOG 0.8.0 与 AGENTS.md 陷阱 16。
- **v0.7.4 关键修复**：测试中心/批量测试期间不再嵌套弹 ContentDialog（能力冲突时保留现有值，`SaveTestResultsAsync(..., askOnConflict: false)`），修复 "Only a single ContentDialog can be open at any time." 崩溃；Reasoning 测试对 429/401/403 给出准确提示（限流/鉴权）而非误报为参数问题。详见 CHANGELOG 0.7.4 与 AGENTS.md 陷阱 15。
- **v0.7.3 关键修复**：① 恢复停用卡片变红——`ProviderCard`/`ProviderModelCard` 实现 INPC + `ApplyEnabled`，开关处理器直接更新卡片视觉（不重建集合，保持 v0.7.2 防闪退）；② 修复内存快照过期——开关处理器同步 `_snapshot`（with 表达式）与已启用计数，避免已停用模型仍被测试、竞争池/统计读到旧状态；③ 详情页隐藏「添加供应商」；④ 托盘菜单精简为 3 项（打开/启动·停止动态项/退出）并 `SetPreferredAppMode(AllowDark)` 适配深色。详见 CHANGELOG 0.7.3 与 AGENTS.md 陷阱 13/14。
- **v0.7.2 关键修复**：供应商/模型启用开关的 `Toggled` 处理器不再全量重建集合（曾致 WinUI 原生 AV 闪退 + 状态丢失），改为单行 upsert + 热重载信号；失败时摘 Tag 回拨开关防重入。详见 CHANGELOG 0.7.2 与 AGENTS.md 陷阱 12。
- 当前测试为 96/96，Release 全量构建 0 错误（NU1903 SQLitePCLRaw 既有警告除外）。
- 天然供应商模型 ID 在 `供应商名称/模型名称` 冲突时追加稳定的 `[供应商 ID/模型 ID]` 后缀；显式公开 ID 优先占用同名空间，旧模型 ID 仍兼容查找。
- Chat Completions 直连、Race 和 Responses 透传均限制上游响应体为 20 MiB；超限使用 `upstream_response_too_large`，Race 失败候选不会阻止其他候选获胜。
- Race 赢家已接入详细请求日志开关；该开关默认关闭，日志正文仍最多保存 1 MiB。
- Codex OAuth/Responses 上游请求遵循系统/环境默认代理并启用自动解压；模型目录会补发 JSON Accept、请求 ID，并在缺少持久化账号 ID时从 OAuth identity/JWT 回退恢复。开机自启动只有注册表写入成功后才保存 UI 开关，失败会恢复开关并提示用户。

最近验证命令：

```powershell
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore
dotnet test tests\LLMGateway.Tests -c Release -p:EnableMsixTooling=false --no-restore
```

## 当前状态

项目已完成可编译、可测试的本地 Windows LLM Gateway 基础版，以及第二阶段的第一个可用切片：

- Provider / ProviderModel / ExposedModel 显式固定路由。
- OpenAI Compatible `GET /v1/models` 与 `POST /v1/chat/completions`，包含非流式和 SSE。
- Race Model：候选并发，首个有效输出获胜，取消输家，赢者不切换。
- SQLite 配置持久化、DPAPI CurrentUser 加密 Provider API Key；Local API Key 保留哈希，并以 DPAPI 密文保存可恢复副本。
- WinUI 3 管理界面：供应商页头部有「添加供应商」（v0.7.1 恢复，v0.7.3 起进入详情页时隐藏）与「刷新」；竞争池成员卡片支持拖动排序；生成的 Local API Key 可在重启后显示/复制。
- 直连请求的内存统计：请求、Token、缓存 Token、TTFT、耗时；不记录 Prompt / Response 正文。

**P0 统计闭环已完成（2026-08-10）**：逻辑请求 + 上游 attempt 持久化到 SQLite（`logical_requests` / `upstream_attempts`，migration `202608100002_UsageLedgerSchema`），请求结束保存四维价格快照与 `CalculatedCost`（无价格必须为 `null`），Race 每个成功/失败/取消候选都写 attempt 且只有赢家 `IsWinner=true`，新增按日 / Provider / ProviderModel / ExposedModel 聚合查询与 `/v1/usage` API，App 底部有"使用统计"区块（总请求 / 成功 / Attempt / Input/Output Token / 估算成本 + 最近 7 天按日分组）。

**P1 配置管理已完成第一切片（2026-08-10）**：App 支持编辑 / 启停 / 删除（Provider、ProviderModel、ExposedModel，删除带影响范围确认与级联清理引用）、ProviderModel 三态能力编辑器（未知/支持/不支持，7 项能力）与价格编辑器（每百万 Token 四维 + 货币）、创建供应商时的能力初始模板、公开模型列表（Direct 绑定 / Race 成员维护：加入、排序、启停、允许未知能力、最大并行数）、保存后自动通知运行中的 Server 重载（`GatewayReloadWatcher` 轮询 `%LOCALAPPDATA%\LLMGateway\reload.requested` 信号文件，无需重启）。

**All-in-One 单 exe（2026-08-10）**：Kestrel 网关已内嵌进 App 进程（`LLMGateway.Server/GatewayHost.cs` 抽出 host 构建逻辑，Server 独立程序与 App 共用；App 启动时 `StartGatewayAsync`，关闭时停止），交付物为 `artifacts/LLMGateway-App-AllInOne/LLMGateway.App.exe`（self-contained，含 ASP.NET Core 与 WindowsAppSDK 运行时；WindowsAppSDK 官方不支持 single-file，故为 exe + 依赖目录，入口只有一个）。App 顶部 InfoBar 显示网关就绪/失败状态，失败日志写入 `%TEMP%\LLMGateway-app.log`。

**第一版（按《设计指标.md》Draft 0.1 重构，2026-08-10）**：
- 端口改为 **8317**（`GatewayHost.DefaultListenUrl` + appsettings）。
- 导航重构为 8 页：首页 / 供应商 / 模型 / 映射模型 / 使用统计 / 请求日志 / API Key / 设置（删除了原独立"竞争池"页，Auto Fast 竞争池并入"映射模型"编辑器）。
- 数据层（migration `202608100004_FirstVersionSpec`）：Provider 加 `TestConcurrency`（默认 4）/`TimeoutSeconds`；ProviderModel 加 `PublicModelId`/`TestResultsJson`/`ReasoningEffortsJson`/`ReasoningHandlingJson`；删除 Race 成员 `Weight`/`UpstreamModelId`/`TimeoutMilliseconds` 与池 `MaxParallelAttempts`（文档未提及；SQLite 不能 DROP COLUMN，用重建表实现）。
- 领域：`Capability.Video`、`ReasoningEffort`（none~xhigh）、`ReasoningHandlingPolicy`（透传/缺省补充/强制覆盖）、`TestStatus`、`ModelTestResult`/`TestCapabilityKeys`。
- **模型测试中心**（`Server/Testing/ModelTestService.cs` + `TestConcurrencyGate` 按 Provider 限制并发）：纯文本 / 流式 / Reasoning 协议 / Tool Calling（虚拟 `lookup_test_value`）/ Vision（程序生成 BMP 测试图 + 宽容 Judge）/ Video（第一版无素材 → Inconclusive）/ Context Limit（1M→8K 从大到小，错误分类）/ Prompt Cache（两次相同前缀）/ TTFT / Token Speed（3 轮取中位数）。结果写回 ProviderModel.TestResultsJson；能力字段 Unknown 自动补全，与用户配置冲突时弹窗选择（`SaveTestResultsAsync`）。
- 供应商"测试连接"（GET /models，失败不影响模型状态）、"测试所有模型"（批量，基础套件 4 项）。
- 统计扩展：`UsageSummary.CacheSavings`（缓存节省金额）；首页今日统计（请求/Token/成本/Cache 命中率/缓存节省/成功率/平均 TTFT）；Auto Fast 竞争统计（参与/获胜/胜率/平均 TTFT/成本）。
- **系统托盘**（`App/TrayIcon.cs`，Win32 Shell_NotifyIcon + 窗口子类化）：关闭主窗口最小化到托盘；托盘菜单 打开 / 状态 / 启动 / 停止 / 退出。注意：`DefSubclassProc` 在 **comctl32.dll**（误导入 user32.dll 会 EntryPointNotFoundException 崩溃）。
- 验证：全量 build 0 警告 0 错误；30/30 测试；AllInOne 实机冒烟：进程稳定、`http://127.0.0.1:8317/healthz` → 200、`/v1/models` → 401。

**UI 体验更新（2026-08-10）**：① 应用图标已替换为自绘 LLM 网关拓扑图标（PIL 程序化生成，`Assets/AppIcon.ico` 含 16-256 多尺寸 + 全套 PNG 资源，csproj 增加 `<ApplicationIcon>`）；② 左侧菜单可切换「概览 / 供应商 / 竞争池 / 公开模型 / 使用统计」五个区块；③ 供应商页改为「列表 + 详情」：模型不直接展示在列表（修复两列挤压错位），点「详情」进入该供应商的模型页；④ 供应商与每个模型都有「测试」按钮（供应商：GET /models；模型：最小 chat 请求），显示耗时或具体错误；⑤ 新增**竞争模型池**（migration 3：`race_pools` / `race_pool_members` 表 + `exposed_models.RacePoolId` 列）：把供应商模型放进池即可参与竞争，公开模型选择「Direct（绑模型）」或「竞争（选池）」，Race 成员编辑不再内嵌在公开模型对话框；删除供应商/模型时自动清理池成员引用。已验证：全量 build 0 警告 0 错误、30/30 测试（新增竞争池持久化测试）、AllInOne 启动后内嵌网关 healthz 200、migration 3 建表生效。

**交互重构（2026-08-10，用户实测反馈驱动）**：
- **供应商模型天然公开（修复「Agent 提示供应商无效」）**：`GatewayCatalog.GetEnabledModels()` / `FindEnabledByPublicModelId()` 现在返回显式映射（竞争池）+ **所有已启用供应商模型**（公开 ID = `PublicModelId`，未设置时用上游模型 ID；合成 `ExposedModel.Direct`，上游 ID 透传）。此前 `/v1/models` 只返回显式映射，用户未建映射时返回空列表导致 Agent 报"供应商无效"。已用用户真实配置实机验证：3 个模型全部出现在 `/v1/models`。
- **导航 8 页 → 7 页**：删除独立「模型」页与「映射模型」页；新增「竞争池」页（独立管理 Auto Fast 竞争池：公开 ID + 从已开启的供应商模型多选成员 + 排序/启停/允许未知能力）；`AddExposedModelButton_Click` 等映射模型系列方法改为 `AddRacePoolButton_Click` / `RacePoolEdit_Click` / `RacePoolToggle_Click` / `RacePoolDelete_Click` / `ShowRacePoolEditorAsync`（删除池时级联 `DeleteRacePoolAsync` + `DeleteExposedModelAsync`）。
- **供应商详情页**：供应商列表卡片可点击进入详情（`ProviderList_ItemClick` / `ShowProviderDetailAsync`）；详情页左侧 = 编辑表单（名称/BaseURL/**API Key 默认密文显示、PasswordBox 内置眼睛可看明文**（`PasswordRevealMode="Peek"`，解密当前 Key 填入，与当前值相同则不重新加密）/启用/并发/超时/保存/删除），右侧 = 该供应商模型列表（添加模型=从供应商拉取、测试所有模型、拖动排序）。删除原 `ProviderEdit_Click` 对话框与 `SyncProviderModelsButton_Click`/`ModelFilterCombo_SelectionChanged`。
- **首页网关服务开关**：`GatewaySwitch`（ToggleSwitch，`GatewaySwitch_Toggled` 调 `StartGatewayAsync`/`StopGatewayAsync`；`UpdateGatewayStatus` 同步开关状态并防递归 `_updatingGatewaySwitch`）。
- **测试进度**：供应商测试连接 / 模型测试 / 批量测试按钮在测试期间禁用并显示「测试中…」；模型测试中心改为**逐项测试并实时更新进度行**（`ShowModelTestCenterAsync` 逐个 key 调 `RunAsync`）。
- **抽屉错位修复**：`NavigationView` 固定 `PaneDisplayMode="Left"`（避免窗口宽度变化自动折叠/展开导致内容区布局跳动）。
- 验证：全量 build 0 警告 0 错误、30/30 测试、重新发布 `artifacts/LLMGateway-App-AllInOne/`（exe 20:40）、API 冒烟（新代码 Server：`/v1/models` 带 key 返回 3 个模型、无 key 401；冒烟临时 Key 已清理，真实 DB 未污染）。

**版本号体系（2026-08-10）**：从 **0.1.0** 开始，之后每次更新递增（0.2.0 → 0.3.0 …）。`LLMGateway.App.csproj` 与 `LLMGateway.Server.csproj` 的 `<Version>/<AssemblyVersion>/<FileVersion>/<InformationalVersion>` 同步维护；`GatewayMetadataEndpoints` 的 `GET /` 从程序集读取版本（不再硬编码 "0.1.0-dev"）。

**启动崩溃修复（2026-08-10，用户实测"软件启动不了"驱动，根因链完整记录）**：
1. **缺 unpackaged 引导**：csproj 无 `<WindowsPackageType>None</WindowsPackageType>` → 生成的 `Program.Main` 无 WindowsAppRuntime Bootstrap 初始化 → `Application.Start` 激活 `Microsoft.UI.Xaml.Application` 失败 `0x80040154 REGDB_E_CLASSNOTREG`。修复：加 `<WindowsPackageType>None</WindowsPackageType>`。
2. **Trim 破坏反射**：`PublishTrimmed=True`（Release 默认）裁剪掉 WinRT 投影/EF Core 反射所需类型 → `ListView.ItemsSource` 绑定时 WinRT NRE（`GetAbiToProjectionVftblPtr`）→ `0xc000027b`。修复：`<PublishTrimmed>false</PublishTrimmed>`（自包含体积 ~300MB 换可靠性）。
3. **运行时库被覆盖**：self-contained publish 时部分 .NET/ASP.NET Core DLL 被错误版本覆盖——`System.Runtime.InteropServices.dll` 仅 40KB（缺 CsWinRT `ComInterfaceEntry` → TypeLoadException）、`Microsoft.AspNetCore.Http.Abstractions.dll` 254KB（缺 `UseExtensions` → TypeLoadException）。修复：csproj 新增 `FixRuntimeLibrariesAfterPublish` Target（publish 后用 `$(TargetDir)` 正确版本覆盖 `System*.dll` / `Microsoft.AspNetCore*.dll` / `Microsoft.Extensions*.dll` / `WinRT.Runtime.dll` / `Microsoft.Windows.SDK.NET.dll` / SQLite 库）。
4. **网关并发启动 BUG**：`App.OnLaunched`（`_ = StartGatewayAsync()`）与 `MainPage.Page_Loaded`（`await StartGatewayAsync()`）并发执行 → 创建两个 host，一个绑定 8317 成功、一个绑定失败并把 `GatewayRunning` 覆盖为 false，且 UI 显示"未启动"。修复：`SemaphoreSlim _gatewayLock` 防并发；host 创建/启动/停止挪到 `Task.Run`（避免 STA 线程 DispatcherQueueSynchronizationContext 卡死）；`GatewayHost.CreateHost` 增加请求级异常写 `%TEMP%\LLMGateway-app.log`。
5. 网关日志接入 Windows 事件日志（`AddEventLog`，无权限静默降级）。
- 验证：**新版发布实机启动成功**——窗口正常（MainWindowTitle=LLM Gateway）、`/healthz` 200、`GET /` 返回 `version: 0.1.0`、带临时 Key `GET /v1/models` 返回 3 个模型（真实配置）、无 Key 401、热重载信号文件生效；临时 Key 已清理、真实 DB 未污染。全量 build 0 警告 0 错误、30/30 测试。

**0.2.0（2026-08-10，功能推进轮）**：
- **Context Attention 测试**（设计指标 §35 完成标准 13）：`ModelTestService.TestContextAttentionAsync`——发送长上下文 prompt 后让模型在 5 个位置检索特定内容，逐位置计分（满分 100）；App 测试中心新增入口（`TestCapabilityKeys.ContextAttention`）。
- **详细请求记录**（设计指标 §49 高级设置）：设置页新增「详细请求记录」开关（`app_settings` 表存 `detailed_request_logging`）；`ChatCompletionProxy` 注入 `GatewayRuntimeConfiguration`，开关开启时每个 chat 请求的请求/响应正文以 JSON Lines 追加到 `%LOCALAPPDATA%\LLMGateway\request-bodies.log`（含时间戳/公开模型 ID/请求体/响应体，截断超长正文），开关关闭或文件写入失败时静默降级；`DetailedBodyLogger`（`Server/Logging/DetailedBodyLogger.cs`）用 `IDataDirectoryProvider.DirectoryPath` 定位日志文件。
- **数据库 migration `202608100005_AppSettings`**：新增 `app_settings`（Key / Value / UpdatedAtUtc）；`SqliteGatewayConfigurationRepository` 增加 `GetSettingAsync` / `SetSettingAsync`（UPSERT，`OnModelCreating` 配置复合主键 Key）。
- `GatewayHost` 事件日志加平台检查（`OperatingSystem.IsWindows()`）消除 CA1416 警告。
- 验证：全量 build 0 警告 0 错误、31/31 测试（新增 app_settings 持久化测试）、实机冒烟——migration 5 建表生效（`app_settings` 存在）、真实 chat 请求转发上游成功且开启开关后正文落盘 `request-bodies.log`、热重载开关即时生效；冒烟临时 Key/开关/日志已清理，真实 DB 未污染。版本 bump 至 **0.2.0**，发布 `artifacts/LLMGateway-App-AllInOne/`。

**0.3.0（2026-08-10，用户实测反馈轮）**：
- **请求日志页空白根因**：`MainPage.xaml` 的 `LogList` 只有 `SelectionMode/MinHeight`，**从未绑定 `ItemsSource`**——数据库里 87 条记录也一条都显示不出来；`UsageGroupList`（按日期/供应商/模型聚合）与 `RaceStatsList`（Auto Fast 竞争统计）同样缺绑定。已全部补上 `{x:Bind Logs}` / `{x:Bind UsageGroups}` / `{x:Bind RaceStats}`。
- **"下游看不到 auto-fast-model"排查结论**：Server 端竞争池链路端到端实测**无 bug**——往真实库插入 `race_pools` + `race_pool_members` + `exposed_models(Kind=Race, RacePoolId)` 后写 `reload.requested`，`GET /v1/models` 正确返回 `auto-fast-model`；用户库 `race_pools` 为空（旧数据可能被 migration 4 重建表清空，或从未创建成功）。新增空状态引导：竞争池页无池时显示「如何让下游看到竞争模型」操作说明（`RacePoolEmptyHint`，`ReloadAsync` 中按 `RacePools.Count` 控制可见性）；请求日志页无记录时显示 `LogsEmptyHint`。
- 验证：全量 build 0 警告 0 错误、31/31 测试、`GET /` 返回 `{"version":"0.3.0"}`、`/healthz` 200、无 Key 401、竞争池端到端冒烟（插入→reload→`/v1/models` 出现 `auto-fast-model`→清理冒烟数据，真实 DB 未污染）。版本 bump 至 **0.3.0**，发布 `artifacts/LLMGateway-App-AllInOne/`。

**0.4.0（2026-08-11，UI 交互轮，10 项用户需求）**：
- **下游模型名格式 = 「供应商名称/模型名称」**：`GatewayCatalog.GetEnabledModels`/`FindEnabledByPublicModelId` 天然暴露 ID 改为 `{Provider.Name}/{DisplayName}`；`CreateDirectFromProviderModel(model, providerName)` 统一生成；旧 ID（PublicModelId/上游 ID）仍兼容匹配（客户端升级不中断）。实测 `/v1/models` 返回 `OpenCode Go/deepseek-v4-flash` 等。
- **API Key 页不显示 Key**：`ApiKeyList` 未绑定 ItemsSource（与 LogList 同类）→ `{x:Bind LocalApiKeys}`。
- **统计"无法统计缓存命中/IO token"**：数据链路正常（真实库 85 winner、缓存命中率 ~97%），根因是统计默认「今日」而当日无请求 → `UsageRangeCombo.SelectedIndex` 默认 2（最近 7 天）。
- **价格预设**：`Core/ModelPricePresets.cs` 内置 30+ 主流模型官方价格（DeepSeek V4：flash 1/0.02/2 元、pro 3/0.025/6 元；通义 qwen3.7-max 12/1.2/36；GLM-5.2 8/2/28；豆包 2.1-pro 6/1.2/30；Kimi K2.6 USD 0.95/0.16/4 等），`TryGet` 支持精确/斜杠后段/最长前缀匹配；添加模型导入时自动填充 `PricingJson`（`SerializePricing(preset)`）；来源见 `docs/model-pricing-2026.md`（文心/混元/MiniMax 估算标注）。子代理两次被取消，价格为主 Agent 直接抓取（DeepSeek 官方页 + tavily）。
- **设置页两个开关**：`CloseToTraySwitch`（存 app_settings "CloseToTray"，同步 `App.CloseToTrayEnabled` 静态属性，`HideToTray` 返回 false 放行真正关闭）+ `AutoStartSwitch`（`App.SetAutoStart` 写 HKCU Run 键 "LLMGateway"）。
- **添加竞争模型对话框简化**：`ShowRacePoolEditorAsync` 重写——公开 ID（默认 auto-fast-model）+ 已启用模型 ListView 多选（顺序即优先级），去掉显示名/启用/允许未知能力/成员增删改；保存时 `AllowUnknownCapabilities=false`、`Enabled=true`。
- **删除添加模型窗口灰色供应商下拉**：`AddProviderModelsFromProviderAsync` 移除 `providerCombo`（已锁定当前供应商）。
- **Key 明文按钮**：`DetailKeyBox` 改 `PasswordRevealMode=Hidden` + 显式「显示/隐藏」按钮（`DetailKeyToggleButton_Click` 切换 `PasswordRevealMode.Visible/Hidden`）；超时 Header 改「超时（s，留空为无）」。
- **停用卡片变红 + 右侧开关**：`ProviderCard`/`ProviderModelCard` 加 `CardBackground`（停用深红 `#5C1A1A`）与 `StateBrush`（红/绿）；XAML 卡片 Grid 布局右侧 `ToggleSwitch IsOn="{x:Bind Source.Enabled}" Tag="{x:Bind Source}" Toggled="ProviderToggleSwitch_Toggled"/ProviderModelToggleSwitch_Toggled`（异步保存 + AfterSaveAsync；x:Bind 默认 OneTime 避免 WMC1506 警告）。
- 验证：全量 build 0 警告 0 错误、31/31 测试、`GET /` 返回 `{"version":"0.4.0"}`、`/v1/models` 新格式冒烟（临时 Key 后清理）。发布 `artifacts/LLMGateway-App-AllInOne/`。

**0.5.0（2026-08-11，协议与修复轮，5 项用户需求）**：
- **OpenAI Responses 协议（0.5.0 历史记录）**：`Server/ResponsesEndpoint.cs` 新增 `POST /v1/responses`——认证 + 模型路由（Direct/天然暴露；Race → 501）+ `ReplaceModelId` 换成上游 ID + 透传上游 `/responses`（兼容 `/v1/responses`，流式/JSON 逐字节透传，不做用量统计）；当时首页有 `ResponsesProtocolSwitch`（app_settings "ResponsesProtocol"，默认关，热重载生效）。当前 v0.12.0 已移除该独立开关，并由供应商协议配置选择直连或双向适配。**排障**：静态 HttpClient 与 IHttpClientFactory 在沙箱后台进程均报 `SocketException 11001 (undefined:80)`——根因是环境注入代理（栈中 `EstablishProxyTunnelAsync`），`ResponsesProxy` 命名客户端 `UseProxy=false + AllowAutoRedirect=false` 直连解决；实测真实上游（opencode.ai DeepSeek）返回完整 response 对象。App 用户桌面无代理问题但直连更合理。
- **Text 测试结果未知修复**：根因 `max_tokens=16` + DeepSeek V4/GLM-5 默认思考模式——推理 token 耗尽配额致 `content` 空 → Inconclusive；改 256 + `reasoning_content` 计为有效输出（`ExtractDeltaReasoning` 流式同理）。
- **缓存统计根因**：`UsageAggregator.SumOrUnknown` 原实现"任一 null → 整体 null"——取消的候选 attempt token null 拖垮全部统计；改"跳过 null 求已知部分"。实测 summary：input 31046681 / cachedRead 30317824 / cacheHitRate 0.9765。测试同步更新（`Summary_sums_known_token_totals_and_includes_losing_race_attempts`）。
- **竞争池卡片**：成员模型列表改为主标题（DetailText），公开 ID + 成员数作副标题，避免误读为映射模型。
- **API Key 改名**：`ApiKeyRename_Click`（改名对话框，UpsertLocalApiKeyAsync with Name，Key/哈希不变）。
- 验证：全量 build 0 警告 0 错误、31/31 测试、`/v1/responses` 链路（401 → 开启后真实上游 response 对象 → 关闭 404）、usage summary 回归。发布 `artifacts/LLMGateway-App-AllInOne/`（0.5.0.0）。

**0.6.0（2026-08-11，API Key 显示/复制轮）**：Key 管理页卡片新增「显示」「复制」按钮，生成对话框加「一键复制」。实现：`_rawKeysById`（Dictionary）会话内存缓存新生成 Key 明文——进程内可显示/复制，**数据库仍只存哈希**（安全设计不变，重启失效需重新生成）；删除 Key 时 `_rawKeysById.Remove`。无缓存时提示重新生成。Title 插值 `$"Local API Key：{key.Name}"`。验证：build 0 警告 0 错误、31/31 测试、发布 0.6.0.0。

**排障记录（重要）**：WinUI 3 `NavigationViewItem Icon="Star"/"FavoriteStar"` 字符串在运行时抛 `XamlParseException: Failed to create IconElement`（这两个名字不在 `Microsoft.UI.Xaml.Controls.Symbol` 枚举，编译期不检查字符串 Icon）；必须用显式 `<SymbolIcon Symbol="Favorite"/>` 等枚举内存在的值，否则 App 启动即崩（0xc000027b）。App 已注册 `UnhandledException`/`AppDomain.UnhandledException` 写入 `%TEMP%\LLMGateway-app.log` 便于定位。

这还不是完整 v0.1。Race 成员权重/超时/自定义上游 ID 编辑、能力"测试结论"来源区分（P2）、真实上游联调仍未完成。WinUI App 无法在无桌面会话的沙箱中运行（环境限制）；内嵌网关逻辑由 App 实机验证（healthz 200）。

## 不可违反的产品约束

1. **Explicit over Automatic**
   - Direct ExposedModel 永远只绑定一个 ProviderModel。
   - 禁止自动路由、Round Robin、最低延迟/最低成本路由、普通模型自动 Failover、随机切换上游。
   - 用户可明确修改映射；一条已开始的请求不能中途换模型。

2. **Transparent First**
   - OpenAI Compatible 请求只解析必要字段，默认保留原始 JSON。
   - 目前仅显式替换 `model`；不得无意义重建 `messages`、`tools`、`reasoning`、缓存参数、metadata 等。
   - Prompt Cache 稳定性优先于“智能自动化”。

3. **Gateway, not Agent**
   - 不做 Skill 管理、MCP 管理、Agent Memory、Agent Session、Prompt/Workflow 管理。
   - 本项目只负责 Provider、模型映射、凭据、协议、统计、能力、诊断。

4. **安全与隐私**
   - Provider API Key 只能 DPAPI CurrentUser 加密后保存；禁止 SQLite/appsettings/日志明文。
   - Local API Key 只能保存 SHA-256 哈希，明文仅创建时展示一次。
   - 默认不持久化 Prompt、Response、原始请求体或响应体；审计日志只允许元数据白名单。
   - 未知 Token / Cost 必须为 `null`，不能伪造为 `0`。

5. **Race Model**
   - 赢者是第一个产生可向下游转发的有效输出者，不是第一个 HTTP 200 或第一个 SSE 事件。
   - 赢者锁定后取消输家，之后不得切换。
   - 取消不能保证上游不计费；未来统计必须允许输家有 Usage / Cost。

## 工程结构

```text
LLMGateway.slnx
src/
  LLMGateway.App/              WinUI 3 桌面界面
  LLMGateway.Core/             领域模型、能力、固定路由、Race 选择
  LLMGateway.Infrastructure/   DPAPI、审计、SQLite EF Core 配置仓储
  LLMGateway.Providers/        OpenAI Compatible 上游客户端、SSE 解析
  LLMGateway.Server/           Kestrel API、转发、Race、内存统计
tests/LLMGateway.Tests/        xUnit 测试
```

- `Core`、`Infrastructure`、`Providers`、`Server`：`net10.0`
- `App`：WinUI 3，`net10.0-windows10.0.26100.0`
- SQLite：`Microsoft.EntityFrameworkCore.Sqlite` `10.0.12`（解析 `SQLitePCLRaw.lib.e_sqlite3` `2.1.12`）
- 当前目录**没有初始化 Git**；不要依赖提交历史、`git diff` 或回滚恢复文件。

## 已实现模块

### Core

- `src/LLMGateway.Core/Provider.cs`
  - `Provider`、`ProviderModel`、注册表与 `IProviderCredentialResolver`。
- `src/LLMGateway.Core/ExposedModels.cs`
  - Direct / Race 的领域模型、固定映射与 Race 成员。
- `src/LLMGateway.Core/Routing.cs`
  - `FixedModelRouter`；Race 不会被静默降级为 Direct。
- `src/LLMGateway.Core/RaceSelection.cs`
  - 按已配置成员和能力筛选 Race 候选，不自动增加候选。
- `src/LLMGateway.Core/Capabilities.cs`
  - 三态能力：`Unknown / Supported / Unsupported`，不是 bool。
- `src/LLMGateway.Core/MeaningfulOutput.cs`
  - Race / TTFT 共用的有效输出判定。

### Infrastructure 与配置数据库

- `src/LLMGateway.Infrastructure/ProviderSecretProtection.cs`
  - `WindowsDpapiSecretProtector` 使用 `crypt32` 的 DPAPI CurrentUser；密文前缀 `dpapi:v1:`。
- `src/LLMGateway.Infrastructure/LocalApiKeys.cs`
  - `sk-local-` 随机 Key、SHA-256 小写 hex、固定时间比较。
- `src/LLMGateway.Infrastructure/Persistence/GatewayDbContext.cs`
  - 表：`providers`、`provider_models`、`exposed_models`、`local_api_keys`。
- `src/LLMGateway.Infrastructure/Persistence/Migrations/202608100001_InitialGatewaySchema.cs`
  - 当前唯一手写 migration；初始化使用 `Database.MigrateAsync()`，不要改回 `EnsureCreated()`。
- `src/LLMGateway.Infrastructure/Persistence/SqliteGatewayConfigurationRepository.cs`
  - 配置读写、排序、删除、`LastUsedAtUtc`；拒绝未加密的 Provider Key。
- `src/LLMGateway.Infrastructure/Persistence/GatewayConfigurationJson.cs`
  - Capability 和 Race Config 的稳定 JSON 编解码，枚举按名称保存。

默认数据库路径：

```text
%LOCALAPPDATA%\LLMGateway\gateway.db
```

`GatewayRuntimeConfiguration` 会在数据库完全为空时一次性导入旧 `development.json`。只复制已有 DPAPI 密文和 Local Key 哈希；不会解密或写入明文 Key。

### Server

- `src/LLMGateway.Server/Program.cs`
  - 默认监听 `http://127.0.0.1:8181`。
  - 注册 SQLite 仓储、运行时配置、路由、HttpClient Provider、Race、审计与内存 Usage Ledger。
- `src/LLMGateway.Server/GatewayRuntimeConfiguration.cs`
  - 启动时迁移并加载 SQLite 到 `GatewayCatalog`。
  - Provider Key 仅在 `GetProviderApiKey` 上游调用时 DPAPI 解密。
  - Local Key 验证成功后更新 `LastUsedAtUtc`。
  - 有 `ReloadAsync`，但当前没有 App→Server 实时通知；配置保存后需要重启 Server。
- `src/LLMGateway.Server/GatewayAuthenticator.cs`
  - `/v1` 端点使用 Bearer Local API Key。
- `src/LLMGateway.Server/ChatCompletionProxy.cs`
  - Direct 请求固定转发、只替换上游 `model`。
  - 检测 tools、json schema、图片/视频输入所需能力。
  - 直连流式会解析 SSE 来采集 usage 与 TTFT；事件 JSON 保持不变，但输出行格式并非 byte-for-byte 透传。
- `src/LLMGateway.Server/RaceExecutionService.cs`
  - 并发候选、首个有效输出获胜、取消输家；每个候选写 attempt（成功/失败/取消），只有赢家 `IsWinner=true`。
- `src/LLMGateway.Core/Usage/UsageLedger.cs`
  - `IUsageLedger`（异步）、`InMemoryUsageLedger`、OpenAI usage parser、`UsageAggregator`、`CostCalculator`、`UsagePriceSnapshot`。
- `src/LLMGateway.Infrastructure/Persistence/SqliteUsageLedger.cs`
  - SQLite 账本实现（migration 由配置仓储 `InitializeAsync` 负责）；幂等重记同 RequestId；未知 Token / Cost 保持 `NULL`。
- `src/LLMGateway.Server/UsageEndpoints.cs`
  - `/v1/usage/summary` 与 `/v1/usage/groups`（认证与 `/v1` 一致：Bearer Local API Key）。

当前 API：

```text
GET  /healthz
GET  /v1/models
POST /v1/chat/completions
GET  /v1/usage/summary?from=&providerId=&providerModelId=
GET  /v1/usage/groups?groupBy=day|provider|providerModel|exposedModel&from=&providerId=&providerModelId=
```

所有 `/v1*` 端点需要：

```text
Authorization: Bearer sk-local-...
```

### 桌面界面

- `src/LLMGateway.App/MainPage.xaml`
- `src/LLMGateway.App/MainPage.xaml.cs`

目前可：

1. 添加一个 Provider、其一个 ProviderModel 和一个 Direct ExposedModel。
2. 立即 DPAPI 加密 Provider API Key 后写入数据库。
3. 生成 Local API Key；弹窗只显示一次完整 Key。
4. Provider 卡片拖动排序。
5. ProviderModel 卡片拖动排序；每个 Provider 的模型排序独立保存。

目前不能编辑、删除、禁用对象，不能创建/编辑 Race Model。导航项只是最小 UI 外壳；"使用统计"区块（P0）已实现并直接读本机 SQLite。

App 当前直接写 SQLite，Server 是单独进程。保存后 UI 会提示重启 Server；不要声称已经实现同进程托管或热重载。

最后一次验证：2026-08-10（P0 统计闭环 + P1 配置管理第一切片完成后）。

```powershell
cd 'E:\07Code\LLM gateway'
dotnet build LLMGateway.slnx --no-restore -p:EnableMsixTooling=false
dotnet test .\tests\LLMGateway.Tests\LLMGateway.Tests.csproj --no-build --no-restore
```

```text
Build: 0 warnings, 0 errors（含 App C#/XAML 编译；MSIX 打包任务在当前沙箱环境不可用，见下）
Tests: 29 passed, 0 failed（原 15 + 新增 14）
```

现有测试覆盖：

- Direct 固定映射与 Race 不可降级为 Direct。
- Race 能力过滤、首个有效输出获胜、取消输家、赢家 `IsWinner=true` / 输家 `WasCancelled=true` / 全失败 `FinalStatus=Failed`。
- SSE parser 与有效输出判定。
- Local Key 生成、哈希和验证。
- OpenAI request model 替换与上游客户端。
- SQLite migration、配置排序、DPAPI 密文前缀、Key last-used。
- OpenAI usage 的缓存/reasoning 解析和 Ledger 未知值语义。
- `CostCalculator`：全价格计算、无价格 null、价格与 token 不匹配 null、Currency/CostSource 传播、6 位小数舍入。
- `SqliteUsageLedger`：跨实例持久化、未知值保持 null、同 RequestId 幂等、四维分组、from 过滤、migration 2 下旧表可读写、`GetRecent` 排序与参数校验。

Server 冒烟（本机 8181 实测，沙箱环境）：

- Server 启动后 migration 2 生效：`logical_requests` / `upstream_attempts` 表与列齐全，`provider_models.PricingJson` 存在。
- `GET /healthz` → 200；`GET /v1/usage/summary`、`GET /v1/usage/groups` 无 token → 401 `local_api_key_required`。
- 带 Local Key 调用：summary → 200，空库返回 `requestCount:0` 且 token/cost 为 `null`（不伪造 0）；groups → `{"groups":[]}`。
- 非法 `groupBy` → 400 `invalid_group_by`；非法 `from` → 400 `invalid_from`。
- **P1 重载机制**：写入 `%LOCALAPPDATA%\LLMGateway\reload.requested` 后约 1.5s 内 Server 日志出现 `Reloaded gateway configuration after a local reload request.` 且信号文件被消费删除。

未验证 / 环境限制：

- 未用真实第三方 Provider 凭据做端到端联调；不要把 fake upstream 测试说成真实上游已验证。
- 当前沙箱环境的 `WinAppSdkGenerateAppxPackageRecipe`（MSIX 打包）因 MrmSupportLibrary 定位失败而不可用；App 的 C# 与 XAML 编译本身 0 警告 0 错误。在正常桌面环境应使用不带 `-p:EnableMsixTooling=false` 的构建命令。
- 未做「POST 一次成功请求 → summary 可见记录」的完整冒烟（需要配置真实/受控上游 + DPAPI Key，建议在正常桌面环境按「本地启动」流程验证）。
- P1 的 App 对话框（编辑/删除确认/能力与价格编辑/Race 成员维护）未在真实桌面会话中点击验证，仅编译验证；建议在正常桌面环境跑一遍 App 界面流程。

打开两个 PowerShell 窗口：

```powershell
cd 'E:\07Code\LLM gateway'
dotnet run --project '.\src\LLMGateway.Server' --launch-profile http
```

```powershell
cd 'E:\07Code\LLM gateway'
dotnet run --project '.\src\LLMGateway.App'
```

首次流程：
### P0：完成统计闭环 ✅（已完成，2026-08-10）

已完成清单（详见 `HANDOFF-P0-STATS.md`）：

1. `GatewayDbContext` 新增 `logical_requests` / `upstream_attempts` 与第二个 migration（`202608100002_UsageLedgerSchema`）。
2. `IUsageLedger` 异步化；新增 `SqliteUsageLedger`（App 与 Server 共享同一 `gateway.db`）。
3. 请求结束保存四维价格快照与 `CalculatedCost`；无价格必须为 `null`。
4. `RaceExecutionService` 每个成功/失败/取消候选写 attempt，只有最终赢家 `IsWinner=true`。
5. `/v1/usage` 聚合 API（按日 / Provider / ProviderModel / ExposedModel）+ App「使用统计」区块。

统计行字段（全部已纳入 schema）：

```text
RequestId / StartedAt / PublicModelId / Streaming / FinalStatus
ProviderId / ProviderModelId / UpstreamModelId / Winner / Cancelled
InputTokens / CachedReadTokens / CacheWriteTokens / OutputTokens / ReasoningTokens
TTFT / Duration / StatusCode
Input/Cached/CacheWrite/Output 价格快照
CalculatedCost / Currency / CostSource
```

### P1：完善配置管理

状态：第一切片已完成（2026-08-10），剩余项见下。

已完成：

1. ✅ App 增加 Provider、ProviderModel、ExposedModel 的编辑、启停、删除（删除带影响范围确认；删除 Provider/ProviderModel 时级联清理引用它的公开模型）。
2. ✅ Race Model 编辑（新增/编辑对话框）：显式维护成员（加入、上移/下移、移除、启停）、`AllowUnknownCapabilities`、`MaxParallelAttempts`；Direct 仍只允许绑定一个 ProviderModel。
3. ✅ 三态能力编辑器（未知/支持/不支持，覆盖文本/流式/视觉/工具/结构化输出/推理/嵌入）。
4. ✅ 本机重载机制：App 保存后写 `reload.requested` 信号文件，`GatewayReloadWatcher`（IHostedService）轮询并 `ReloadAsync`，无需重启；信号文件在用户数据目录内，不跨进程传明文密钥。
5. ✅ 创建供应商时的能力初始模板（仅文本 / 文本+流式 / 全能力 / 全部未知），不再无提示使用 `CapabilityProfile.Empty`。

剩余：

- Race 成员的权重 / 超时 / 自定义上游模型 ID 编辑（当前编辑器保持默认值）。
- 能力「测试结论」来源（P2 计划）：测试结果需与用户手动配置区分，不能静默覆盖。
- App↔Server 同进程托管（或保留当前信号文件重载方案）。

### P2：测试与诊断

1. ProviderModel 能力测试：Text、Streaming、Reasoning、Tools、Vision、TTFT；测试结果不能静默覆盖用户手动配置。
2. Provider 批量测试、并发控制、真实 Provider 联调。
3. 覆盖普通、stream、tools、vision、取消、上游错误、长 prompt cache 参数。
4. 每次扩展数据库都增加 migration 与 migration 测试；不要回退到 `EnsureCreated`。

## 常见坑

- Windows Sandbox 下可能无法访问 `%LOCALAPPDATA%`；运行实际 App/Server 时应使用正常用户上下文。
- 新增 NuGet 包后要完整 restore，否则测试可能报 `Microsoft.EntityFrameworkCore` 运行时找不到。
- SQLite 测试删除临时目录前应调用 `SqliteConnection.ClearAllPools()`；现有测试已这样处理。
- 不要记录异常中可能包含的上游 body 或 Authorization header。
- 不要为每请求新建 `HttpClient`；使用现有 `IHttpClientFactory` 注册的 `IUpstreamClient`。
- 直连流统计会规范化 SSE 行格式。若改用 raw byte tee 来追求完全透传，仍必须保留安全的 usage / TTFT 方案，且不能无上限缓存响应正文。

## 给下一个 Agent 的工作要求

1. 先读本文及 `GatewayRuntimeConfiguration`、`ChatCompletionProxy`、`RaceExecutionService`。
2. 保留无关既有改动；项目没有 Git 历史。
3. 每个功能切片运行相关单测，完成时运行全量 build + test。
4. 不得为了“先跑通”而存明文 Key、把未知价格写成 0，或添加自动路由。
5. 每次交付说明：修改文件、已验证行为、仍未验证部分。

## v0.9.6 ~ v0.9.19 供应商限额参考与响应式详情（2026-09-04~05，追加）

- ✅ v0.9.6~0.9.9：供应商详情响应式两列（断点 720/480，SizeChanged 重算 + 测量后重应用）；首页自动刷新（60s DispatcherTimer + 版本号守卫）；「今日估算成本」复合卡（输入/输出/缓存明细）；**拖拽窗口缩放崩溃修复**（布局重算触发的 x:Bind 级联在容器回收期抛原生异常——恢复为仅宽度跨断点时重算）。
- ✅ v0.9.10：**供应商「限额参考」首版**——5h/周/月三圆环（`QuotaRing` Path 几何自绘：<50% 绿、50-80% 黄、≥80% 红、未知灰；用未取整百分比判色）；校准 = 设定统计起点 + 初始已用额度（非偏移量，重复校准整体替换）；统一估算成本 CNY 口径（1 USD = 6.8，未知不伪造 0，`SumOrUnknown`）；`providers.QuotaReferenceJson` 列（迁移 `202609040011`）；**硬边界：网关运行时零引用该配置，不影响路由/鉴权/启停/下游调用**（Server 项目 grep 0 命中，有断言守护）。
- ✅ v0.9.11：删除滚动窗口模式（只留固定周期，旧 JSON `mode` 字段自动忽略）；**全改动自动保存**（600ms 去抖 + 加载抑制 + 离开页/删除前冲刷，定向 `UpdateProviderQuotaReferenceAsync` 单列写、不触发网关热重载）；圆环构造即灰态（修「刚启用不可见」）；基准时间行 Grid 布局（修「分」被顶出）。
- ✅ v0.9.12：校准起点兼任周期锚点（删除卡片基准时间选择器，`ProviderQuotaPlan.CycleAnchorUtc` 移除，旧配置 `cycleAnchorUtc` 读取时映射为 `Baseline(anchor, 0)` 无损迁移）；校准弹窗支持**金额/百分比双模式**（百分比 = 额度 × %，无额度时拒绝）；DatePicker 数字等宽列。**本版本发布后点校准即崩（见 v0.9.13），网关短暂停机。**
- ✅ v0.9.13：**修复 v0.9.12 校准弹窗崩溃**——根因：C# 里给 `DatePicker.YearFormat` 等赋了带 XAML `{}` 转义前缀的模板，`DateTimeFormatter` 抛 E_INVALIDARG（陷阱 23）。用 `net10.0-windows` 控制台直测 WinRT 模板合法性定位；正确写法 `"{month.integer(2)}"`（输出 09，等宽达成）。
- ✅ v0.9.14：**「调用启动」懒启动（5h/周，月限额不支持）**——周期重置后不立即计时，等本供应商下一笔上游尝试（含失败/落选/测试/MCP，口径=已产生计费风险的全部 attempt）再启动新周期；起点 = 首笔调用真实 `StartedAtUtc`（非 UI 检测时间）；`ProviderQuotaCycleActivation`（Core 纯状态机：启用武装 `ArmedAtUtc` 防旧请求误启动、关闭时等待态以当前时刻重启固定周期、`RecoverAsync` 注入查询多轮追赶 ≤64 轮）；等待态绿环 0% +「等待首次调用」；恢复经 `GetFirstAttemptAtOrAfterAsync`（SQL MIN，`upstream_attempts.ProviderId` 有索引）读账本**反推**，不接入请求执行链；旧配置无 `callActivation` 字段 = 默认关闭。
- ✅ v0.9.15：**项目审查修复**——① 限额刷新/自动保存的**跨供应商串写竞态**：恢复落库移到版本守卫之后，`PersistQuotaReferenceJsonAsync`/`SaveQuotaReferenceAsync` 回写 `_currentProvider` 与清待保存标记前校验 `_currentProvider?.Id == provider.Id`（写库 await 期间用户切换详情页不再覆盖新供应商编辑状态）；② 自动保存失败退避 600ms→5s（防持续故障热循环，下次编辑恢复 600ms）；③ 文档同步（AGENTS.md 测试/迁移计数、当前状态、陷阱 23/24/25；设计指标.md 补限额参考节）。
- 验证方式：沙箱 testhost 受 OpenProcess 限制 → 等价断言控制台 `build/quota-verify/verifyconsole`（45/45）+ 隔离副本 `--no-incremental` 编译 + git archive 发布包门禁（511 文件/3 xbf/5 pri/自包含/无 Server.exe）+ robocopy 镜像部署 + 详情页无障碍树实测（真实数据：5h 周期由 12:48 首调自动启动）。
- 已知边界/可推进：调用启动的追赶循环在「UI 关闭数周 + 5h 周期」下最多 64 次 MIN 查询/刷新（收敛后归零）；限额刷新依赖详情页每分钟定时器，网关进程重启后等待态在下一次打开详情页时收敛；月限额刻意不支持调用启动（自然月语义）。
- ✅ v0.9.16：校准输入改为**目前已使用额度**。保留“额度刷新日期/时间”作为周期重置锚点；金额/百分比输入表示校准当下供应商读数，新增 `Baseline.CalibratedAtUtc` 保存读数时间，刷新时仅累加该时刻之后的新调用成本，不反算也不重复累计锚点到校准时刻的历史记录；旧 JSON 无该字段时回退到周期起点，保持兼容。
- ✅ v0.9.19：限额圆环改为显示**剩余量**：弧段、中心百分比和颜色统一按剩余比例计算；等待调用状态显示 100% 剩余满环，仍保留卡片文字中的已用/剩余明细。
- 语义示例：额度刷新时间设为 09:00，用户在 12:00 校准并输入目前已用 ¥300；当前显示从 ¥300 开始，只加 12:00 之后的新调用，下一次 09:00 刷新后校准读数失效并重新按新周期统计。
- ✅ v0.10.0：使用统计页新增「搜索请求」独立区块（请求数、成功率、平均耗时、结果数；按日期/搜索供应商分组）；`/v1/search`、`/v1/search/messages`、MCP `web_search` 统一写入 `search_requests` 元数据账本。按隐私约定不保存 query 正文；失败和空结果也计入；搜索统计写入故障为旁路故障，不影响搜索请求本身。



## v0.60.0 Codex 连接设置与上下文声明（2026-10-25）

- 新增共享原生 `Controls/CodexConnectionPanel.xaml`，主页面通过 `MainPage.CodexConnectionControls.cs` 接回既有连接、标题、子代理、额度保护处理器；订阅在完整 XAML 初始化后执行。连接状态与操作置顶，配置分区，低频说明折叠；窄窗口的操作和子代理字段自动改为单列。
- “统一上下文长度”默认关闭、默认档位 400k，选项引用 `ModelContextWindowTiers.Options` 的 128k–1024k 子集。`CodexContextWindowSettings` 两键一次读取、事务保存、runtime 锁内替换不可变快照。只在 Codex 目录生成时按 `min(实际长度, 上限)` 统一 context/max/90% compact，直连、OAuth、竞争池一致，原始模型元数据不变。
- `MainPage.CodexContextWindow.cs` 沿用既有热重载与自动目录同步。首读完成前禁止编辑；保存与手动同步/恢复互斥；revision 丢弃晚到的旧读取。写失败恢复原值；写成功后同步失败保留设置并提示重试。关闭开关保留已选档位。
- 回归与交付证据记录在 `CHANGELOG.md` 0.60.0；`eng/Validate-CodexConnectionUi.ps1` 使用共享真实控件及链接的真实保存方法，依赖端口由测试宿主替身提供。它不加载生产 MainPage、不读取实际用户数据库或 Codex 配置，不作为完整安装版/Codex端到端验收证据。
- 开工基线为 `codex/sidebar-files@25cad13`，工作区已有 0.59.2/0.59.3 与子代理等未提交/已暂存改动。本轮保留原索引及既有改动，不把其混入本任务提交。任务自身增量将独立留存为 `artifacts/codex-connection-0.60.0.patch`；提交/推送需先由原任务完成提交或明确授权整合这些重叠改动。未安装或覆盖现场版本，未调用真实上游。
- 最终验证：1854/1854 全量、46/46 定向、60 项 WinUI；全解决方案 Release 0 错误，独立截图复核 ship。
- x64 / ARM64 自包含安装器均仅构建、未安装或运行，通过版本、运行时、XBF/PRI、资源与原生 PE 架构门禁：`artifacts/LLMGateway-Setup-0.60.0-x64.exe`（82572180 字节，SHA-256 `302D99814E2C9D5FA28AD10E0D78E7BEF823AAD5CDA25414694614D902E19614`）；`artifacts/LLMGateway-Setup-0.60.0-arm64.exe`（77724858 字节，SHA-256 `47329BC4CFBB050ED51586A2CD1DB8941E9D163E1F007CBA79B4DC8A2A110327`）；FileVersion 均为 0.60.0.0。
