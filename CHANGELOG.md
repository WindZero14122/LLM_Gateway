# Changelog

## 0.67.35（编辑模型能力状态改为下拉菜单）

- 将编辑模型页面中的文本、图片、流式、工具调用、视频输入和结构化输出能力控件由开关改为下拉菜单，可分别选择“未知”“支持”或“不支持”。
- 保存时保留所选能力状态；思考强度和上下文长度的现有编辑方式不变。

## 0.67.34（Antigravity 模型目录改为真实获取，移除预置兜底）

- 用真实上游调用定位根因，纠正 0.67.31 的预置方案：Cloud Code Assist 的 `fetchAvailableModels` 按请求头里的 Antigravity 客户端版本下发目录。版本低于 2.20.0 时上游只返回 23 个模型且完全不含 Gemini 4；版本达到 2.20.0 及以上（实测 2.20.0、2.31.2、3.0.0 一致）返回 26 个模型，其中包含 `gemini-4-argon-low`、`gemini-4-argon-medium`、`gemini-4-argon-high`。`hub` 与 `cli` 客户端形态不影响结果，决定性因素只有版本号。
- `AntigravityClientVersionProvider` 从 Antigravity 官方自动更新清单 `latest-x64-win.yml` 等来源动态读取当前版本号（与上游 CLI 相同的轮询源，3 小时缓存），模型目录请求据此声明最新客户端标识。清单不可达时回退到内置下限版本，网络故障不会让发现失败，也不会把版本降到下限以下。
- 撤销 0.67.32 中按猜测写入的 Argon 请求改写：上游把每个思考强度发布成独立可请求标识，与已在使用的 `gemini-3.8-flash-*`、`claude-opus-5-5-*` 完全同构，请求适配器因此无需任何特例分支，保持既有通用转换路径。
- 彻底移除 `DefaultKnownModels` 合并逻辑，网关不再凭空生成模型。实测确认预置项本身就是错误来源：真实目录从不下发裸 `gemini-4-argon`，网关诊断记录里以该标识发起的请求全部以上游 HTTP 错误结束；同理 `gemini-4-carbon` 至今不在上游目录中，相关 `ModelCatalogPresets` 描述条目一并删除。
- 模型能力改为逐项解析上游目录自身字段：`supportsThinking` 决定 Reasoning、`supportsImages` 决定 Vision、`supportsVideo` 决定 Video，思考档位取该条目 ID 自带的后缀（同一族的 low/medium/high 是三个独立可请求模型，因此每个条目只声明自己那一档）；`maxTokens`、`maxOutputTokens`、`apiProvider` 存入元数据供后续使用。目录为空即返回空列表。
- 模型发现与推理使用彼此独立的客户端标识，刷新目录版本不会改变已验证可用的推理通道行为。
- 修复安装或升级时正在运行的程序被“关闭到托盘”逻辑拦截（该修复代码已在 `f87f0f3` 落地，此前缺少发布说明）：安装器请求应用有序退出，等待网关停止并释放单实例锁后再替换文件。
- 自动化测试与质量门禁：
  - 新增定向单元测试，覆盖“只返回上游条目、不再合并预置”“能力完全来自上游元数据”“目录请求携带动态版本且推理标识不受影响”“清单不可达时保留上次已知版本”。
  - 直接对真实上游验证修复后的完整发现代码路径，账号真实返回 3 个 Gemini 4 Argon 分档模型，能力与档位解析结果与目录元数据逐项一致；真实验证仅调用只读目录接口，未发起模型推理。
  - 全量 LLMGateway.Tests 2364/2364 测试全部通过；完整解决方案 Release 构建 0 错误（仅既有 WMC1506）。
- 已知边界：该账号的上游推理接口目前对 `generateContent` 与 `streamGenerateContent` 返回 403（以 ToS 停用为由，且对照组 `gemini-2.5-flash` 同样 403，因此不是本次改动引入），故 Argon 的真实推理成功响应尚未验收；只读目录接口始终返回 200。

## 0.67.31（Antigravity OAuth 支持获取与选择 Gemini 4 模型）

- 解决 Antigravity（Gemini OAuth）上游未下发 Gemini 4 导致目录缺失模型的问题：
  - 在 `AntigravityOAuthClient` 中预置官方验证的已知模型集合 `DefaultKnownModels`（包含 `gemini-4-argon`（Gemini 4 首发正式前沿大模型）、`gemini-4-carbon`、`gemini-2.5-pro` 与 `gemini-2.5-flash`）；
  - 在 `ParseModels` 动态目录解析后执行不区分大小写的去重合并：当 Google Cloud Code Assist 上游服务端未主动列出新一代模型时自动补全兜底，上游下发时优先保留上游官方最新元数据；
  - 在 `ModelCatalogPresets` 中完善 `gemini-4-argon` 与 `gemini-4-carbon` 的架构元数据与参数信息预置。
- 自动化测试与质量门禁：
  - 新增定向单元测试覆盖 Gemini 4 预置补全及上游自定义元数据优先策略，全量 LLMGateway.Tests 2361/2361 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.67.31 / 0.67.31.0。测试使用模拟数据，未调用真实模型上游或修改用户配置与数据库。

## 0.67.30（灵感附图双击复制手势修复与卡片详情点击解耦）

- 彻底解耦灵感卡片点击与附图手势交互边界：
  - 在 `InspirationPage.xaml.cs` 的 `InspirationCard_Tapped` 中增加 `IsInsideAttachmentPreview` 防御拦截，当点击源位于附图预览区域或附图控制器作用树内时立即退出，彻底杜绝点击图片误触发卡片单击进入灵感详情（`BeginEditAsync`）；
  - 在 `InspirationCardPresentation` 中新增 `IsAttachmentPreviewTarget` 统一判定策略，集中收敛附图容器元素名、Tag 与控制器关联规则；
  - 在 `InspirationPage.xaml` 中为附图缩略图容器 `AttachmentPreviewGrid` 补充显式 `Background="Transparent"` 与 `IsDoubleTapEnabled="True"`，消除 Hit Testing 穿透与圆角区域漏击风险；
- 修复附图手势控制器生命周期与持久可用性：
  - 在 `AttachmentImageInteraction.cs` 的 `AttachmentGestureController` 中解耦 `OnUnloaded` 与 `Dispose`：父容器 Visibility 折叠隐藏或列表滚动离屏时仅执行 `ClearPending()` 取消悬挂定时器与未完成点击，不再解绑事件或置位销毁，使卡片切回前台后手势持续就绪；
  - 引入 `ConditionalWeakTable` 弱引用映射集中管理元素控制器绑定，提供 `IsAttached` 识别并安全处理复用替换；
  - 优化 `AttachmentPreview_Loaded` 绑定时序，移除对 `Attachments` 数据即时就绪的脆弱门禁，确保视觉元素挂载时始终初始化手势控制器，并在手势发生时动态解析实时附件目标。

## 0.67.29（网关连接后子代理模型保存与回退修复）

- 网关子代理模型保存与离线配置彻底解耦：
  - 修复 `MainPage.CodexSubagents.cs` 中 `ReadCodexSubagentSelection` 在网关连接状态下错误读取原生离线控件 `CodexNativeSubagentModelComboBox` 的“跟随主代理模型”状态导致 `followsModel` 始终为 `true`、进而抹除用户所选网关模型并清空保存项的严重缺陷；
  - 明确状态职责边界：仅在未连接网关时由原生控件推导离线子代理策略；网关已连接时严格依据“子代理配置模式”（`IsFollowModelMode` / `IsFollowReasoningMode`）与“网关连接Codex后子代理”下拉项读取，原生控件仅作为断开网关时的回退锚点；
  - 优化模型变更交互：当用户在下拉菜单中重新选择可用网关模型时，自动从列表中剔除“不可用：xxx”瞬态条目，避免脏数据残留；
- 完整支持直连供应商模型担任子代理与重启恢复：
  - 在 `CodexSubagentConfigurationCoordinator.cs` 的 `ReconcileManagedDiskState` 与 `SelectionMatchesManagedSlug` 中使用全量候选目录 `CodexSubagentModelCatalog.Build(snapshot)` 取代仅检查 `snapshot.ExposedModels`，使直连供应商模型（如 Gemini OAuth 等 ProviderModels）在读取 `config.toml` 对齐时能正确被识别为 `Gateway` 来源并保留；
  - 完善 `CandidateMatchesPreference`，在 `TargetExposedModelId` 为空但 `TargetProviderModelId` 明确时精准匹配直连供应商候选，消除重启或同步后被误判降级为 Native 并显示“不可用：gpt-6-luna”的死循环。

## 0.67.28（侧边栏文件页运行 exe 彻底移除成功提示条）

- 侧边栏文件页静默运行体验优化：
  - 在 `SidebarFilesPage.xaml.cs` 中移除运行可执行程序成功时弹出的顶部绿色状态栏提示（`已启动程序：{Name}`）；
  - 启动 exe 采用与 Windows 资源管理器一致的原生静默体验，正常启动不弹任何提示条，仅在启动发生异常或被拦截时弹出告警。

## 0.67.27（侧边栏文件页单击 exe 消除顶部状态栏气泡提示）

- 侧边栏文件页单击体验优化：
  - 在 `SidebarFilesPage.xaml.cs` 中移除单击 `.exe` 条目时弹出的顶部提示条文案（`可执行程序：{Name}（双击直接运行）`）；
  - 单击 `.exe` 条目仅保留节点选中状态并避免进入预览视图，保持界面安静无干扰，仅在双击/回车实际启动成功或失败时反馈运行状态。

## 0.67.26（侧边栏文件页支持直接双击运行 exe 可执行程序）

- 侧边栏文件页支持直接双击运行 exe：
  - 交互解耦与单击视觉反馈：在 `SidebarFilesPage.xaml.cs` 的 `FileTree_ItemInvoked` 中对 `.exe` 文件做特殊处理，单击时不将其切换折叠进预览页，而是保留树形视图、选中对应节点并在状态栏提示“可执行程序：{Name}（双击直接运行）”；
  - 双击与回车运行绑定：在 `FileTree` 以及条目数据模板 `Grid` 上分别绑定 `DoubleTapped` 路由事件处理器（`FileItem_DoubleTapped` 与 `FileTree_DoubleTapped`），并在 `KeyDown` 中支持键盘 Enter 键触发，双击或回车时调用 `RunExecutableEntryAsync` 启动程序；
  - 原生安全调用封装：在 `ProjectFileShellService` 中实现 `RunExecutableAsync`，通过 `ProjectFileAccessPolicy.IsExecutableFile` 策略校验扩展名必须为 `.exe`，利用 `ProcessStartInfo`（配置 `UseShellExecute = true` 并自动将工作目录设为程序所在目录）拉起独立进程，妥善捕获并处理 UAC 提权取消（错误代码 1223）与进程启动异常；
  - 右键菜单与预览联动：在 `ProjectFileContextMenu` 中为 `.exe` 文件将默认的“打开”动态升级为可用的“运行”操作；在预览界面（`PreviewOpenButton`）同步适配“运行程序”支持；文件信息弹窗显示运行支持状态。

## 0.67.25（优先级决策模型支持选择普通 LLM 与设置面板条件联动体验重构）

- 优先级决策设置面板交互与条件联动重构：
  - 引擎配置条件显隐与视觉降噪：在 MainPage.xaml 中引入基于当前所选引擎的条件显隐联动逻辑（InspirationPriorityInternalPanel、InspirationPriorityOpenAiPanel、InspirationPriorityTypeSafePanel 及 InspirationPriorityNativePolicyPanel），隐藏无关引擎的输入表单与说明；
  - 移除瞬态开关交互缺陷：彻底移除反直觉的“清除 API Key”开关（ToggleSwitch），替换为直观的密钥保存状态指示徽标文本（● 已配置加密密钥 / 未配置）与紧凑的“清除密钥”操作按钮（Button），明确动作意图与持久化回显；
  - 原生策略专属性归位：将“自动应用原生决策结果”与“置信度阈值”收敛至原生 API 专属子面板，仅在选择 OpenAI Decisions 或 TypeSafe 时显现，消除在普通网关模型下的概念混淆；
  - 页面排版约束：收敛引擎配置卡片与输入控件宽度（MaxWidth="680" / MinWidth="220"），消除宽屏通栏拉伸失焦问题。
- 优先级决策模型与评审模型解耦：
  - 核心配置扩展：在 InspirationPriorityDecisionSettings 中新增 InternalModelId 可空配置项，并在反序列化与规整化（Normalize()）中保持向后兼容（留空自动回退为跟随评审模型）；
  - 设置界面适配：在“优先级决策模型”卡片中新增“网关决策模型”下拉选择菜单（InspirationPriorityInternalModelCombo），预置“跟随上方评审模型（默认）”并动态枚举网关已启用的全部可用内部模型，支持独立指定普通 LLM 担任决策模型；
  - 提示词工程约束：在 InspirationReviewPromptBuilder.BuildPriority 中强化角色系统提示，将普通语言模型改造成高确定性决策器，引导输出包含 priority（P0~P3）与可选 
eason（简要裁决理由）的标准 JSON 结构，并明确禁止 Markdown 代码围栏与冗余对话；
  - 鲁棒解析与附图降级防护：在 InspirationReviewAnswerParser 中实现 ParsePriorityLlm，自适应代码块剥离、标准 JSON 字段提取、混合文本内嵌 JSON 块匹配及文本兜底识别；在 InspirationPage.xaml.cs 中实现调度逻辑，并在选定的普通决策模型不支持视觉且遇 400 报错时自动进行纯文本降级重试。
## 0.67.24（侧边栏成本页卡片标题置于数值上方）

- 侧边栏成本视图指标卡片布局调整：
  - 将 `SidebarCostPage.xaml` 中 `MetricsGrid` 的 8 项统计卡片（总量、成本、缓存、命中率、输入、输出、速度、成功率）中的标题标签（`CostLabelStyle`）调整到数值（`CostValueStyle`）上方，与主窗口统计卡片及常见数据看板视觉层级保持一致；
  - 保留卡片内 5px 垂直间距、卡片悬停 ToolTip 及数值自适应字号逻辑，界面层次更清晰直观。

## 0.67.23（原生上下文下拉选项文案精简、思考强度标准排序与子代理选择保存修复）

- 精简原生上下文容量下拉菜单文案：
  - 移除 `CodexNativeContextComboBox` 选项中的 `(xxx tokens)` 括号及其内容，统一呈现为简洁分档短标签（`256k`, `272k`, `300k`, `400k`, `512k`, `1024k`），与网关统一上下文下拉菜单保持风格统一；
  - 默认首项由“未设置（使用 Codex 默认）”精简为“未设置”，未列出历史数值的自定义选项同步精简为无括号格式。
- 思考强度下拉菜单标准层级序排序：
  - 在 `UpdateNativeSubagentReasoningEffortOptions` 与 `UpdateSubagentReasoningEffortOptions` 中引入标准思考分档层级序（`GetReasoningEffortTierOrder`），消除底层字母序（ASCII/Ordinal）导致的无序排列；
  - 原生与网关子代理思考强度下拉框均严格按照 `Low -> Medium -> High -> Xhigh -> Max` 确定性升序排列，并保留“跟随主代理”与“模型默认”置顶。
- 彻底解耦与修复子代理模型与思考强度保存机制：
  - 根除两套状态互锁混淆缺陷：分离原生离线子代理配置与网关接管子代理配置的跟随判断与数据读取，原生离线设置完全基于原生控件本身的选择确定，不再受网关子代理模式（`IsFollowModelMode` / `IsFollowReasoningMode`）的篡改；
  - 移除原生与网关两套思考强度下拉框在 `SelectionChanged` 中强行修改对方的交叉污染赋值；
  - 补齐页面加载时（`PopulateSubagentModelComboBox`）调用 `UpdateNativeSubagentReasoningEffortOptions` 进行原生思考强度的回显初始化；
  - 修复 `ToSelection` 中 Native 模型缺少 `NativeReasoningEffort` 传递的问题，并在 `CodexSubagentConfigEditor` 中为包含具体原生思考强度的设置补齐 `EffortSlot` 插入与还原支持。

## 0.67.22（完整工具历史跨路由恢复与来源冲突保护）

- 接入 cbabadd 的完整 function/custom 工具轮次便携重放修复；异路由完整调用与结果保留，关联 reasoning 不进入目标路由或便携快照。
- 工具来源按成功响应 output、认证分区和路由进行快照分类；来源冲突在原生快速路径之前拒绝，异路由工具进入完整轮次校验。保持密文代理消息、原生 blocker、同路由 reasoning 和缓存生命周期边界。
- 新增固定拒绝原因、来源类别及便携工具计数诊断，不保存参数、输出或密文。覆盖109项合成现场结构、来源冲突及流式/非流式模拟端点。

## 0.67.21（Codex 标题路由、额度回退和观察日志）

- 支持精确 gpt-6-luna 隐藏标题路由，保留显式映射与账号来源校验。
- 已确认标题在本地额度保护拦截时，可按受支持的 title/description schema 返回 G:新会话；未知必填字段和不支持约束保留原错误。
- 标题输出跳过普通 replay 缓存；标题结果与疑似标题请求写入容量受限的 title-observations.ndjson，不记录正文或凭据。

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
- OAuthQuotaReferenceView 新增 ShowGroupDescription 属性并在 Apply 中支持按宿主容器独立配置分组说明显隐，默认开启，侧边栏额度卡片（SidebarCostQuotaCard）显式设置为禁用。

## 0.67.15（明文代理消息跨路由重放修复）

- 明文 agent_message 不再登记或匹配原生来源身份，避免相同消息 ID 跨第一方模型时误报 native_item_source_mismatch；继续验证消息格式。
- 保留密文代理消息、原生工具、reasoning 和认证分区的现有来源保护；无需配置或数据库迁移。
- 新增 93 项历史中 input[23] 明文消息的请求/响应来源及 previous_response_id 回归覆盖。
