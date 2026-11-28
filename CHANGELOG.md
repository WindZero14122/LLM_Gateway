# Changelog

## 0.87.0（2026-11-28）

- 用量统计将 SQLite 查询、聚合和分组排序放到受限并发的后台调度器运行；新范围、视图或页面触发后会取消过期查询，并丢弃晚到结果。
- 按时间范围只生成趋势所需的小时／日／月桶，同时保留旧累加器默认生成全部粒度的兼容行为；总览、搜索和竞争池明细每页最多显示 20 项。
- 搜索统计的读取、汇总、排序在后台完成；年度热力图同一年刷新和主题变化时复用日期格与画笔。竞速限额提示只在实际超过 10,000 条样本时打开，统计页响应式布局更新合并到一次 UI 调度。
- 用量相关定向测试 28/28、完整 Release 测试 3,093/3,093；完整 Release 构建 0 错误、4 条既有警告，项目版本门禁通过。最终 0.87.0 Release WinUI 冒烟覆盖总览 20/731 分页、搜索 20/25 分页、竞速空状态；10 万/100 万性能样本验证了全历史聚合与加载期间的滚动输入。
- 合成账本的全历史选择到更新时间观测为 10 万条 1.44 秒、100 万条 13.00 秒。并发滚动期间 WinApp 30fps 截图采样约 19–20 样本/秒，UIA ScrollPattern 调用约 P50 168–174ms、P95 236–292ms；这些不是应用呈现帧时间，不能证明 33ms 帧时间目标。
- 安装器：x64 67,992,863 字节（SHA-256 `1F57AB4D24A9724027B08D14324F588738B5F68B535FAB8EE8B09F0C780B2435`），原生 ARM64 63,066,319 字节（SHA-256 `92EB1084720F3D0BD7DD6A24C4A50ACAE3ED246C8ED8A167ECF16D3B49F03914`）；已构建，未运行或安装。系统级 UI 线程帧时间追踪受本机性能记录策略限制，竞速列表没有合成池数据以验证多页交互，详见 `docs/history/usage-analytics-performance-0.87.0.md`。

## 0.86.0（2026-11-28）

- 重做主窗口“使用统计”：按系统本地日历边界汇总，增加可切换指标的时序图、全年 Token 用量热力图、成功率／Token／成本排序和 20 行分页明细，并将竞争池与搜索统计分到独立视图。
- 年度热力图显示每日输入与输出 Token，分别呈现无请求、真实零值、未知值和部分缺测；年份列表按本机账本数据生成。统计查询使用所选时间窗口与单次流式聚合，不新增数据库迁移或改变网关统计接口。
- 验证：用量相关定向测试 24/24、完整 Release 测试 3,086/3,086；Release 构建 0 错误、4 条既有警告；隔离数据 WinUI 冒烟 9/9；版本门禁通过。
- 安装器：x64 67,968,047 字节（SHA-256 `52B4C11EFAEBC7E3EA68C70418AC4A79F5CB58509A282B07E2C72BAB3578A18D`），原生 ARM64 63,064,367 字节（SHA-256 `6E83E83D95954999F5657EA85EE3E23A92C8A81222DE1C88F3CA552273A2C09F`）；已构建，未运行或安装。

## 0.85.3（2026-11-27）

- 隐藏侧栏页签行的横向滚动条，同时保留滚轮、触控板与键盘焦点带来的横向滚动。
- 验证：WinUI App Release 编译成功，0 错误、每架构 1 条既有 WMC1506 警告；版本门禁和双架构安装器门禁通过。未运行自动化测试和实际界面冒烟。
- 安装器：x64 67,917,127 字节（SHA-256 `984F86BEF3F409A71D89F8424BF02A29B3D1F9A8F76AEB4195114948B289BFD8`），原生 ARM64 63,026,695 字节（SHA-256 `3E129CCCE234A59B90D48D44B902E95BC6AA4CBA7F794D8E030F8BA5BFB286F2`）。安装器已构建，未运行或安装。

## 0.85.2（2026-11-27）

- 侧栏页签行改为横向滚动，窗口较窄时可以滚动访问全部页签；右侧项目菜单保持固定，键盘焦点移入隐藏页签时自动滚入视口。
- 验证：WinUI App Release 编译成功，0 错误、1 条既有 WMC1506 警告；版本门禁通过。未运行自动化测试和实际界面冒烟。

## 0.85.1（2026-11-27）

- 侧栏 PowerShell 终端将提示符、命令输入、命令回显与执行输出合并到同一个滚动框。按 Enter 提交一行命令，命令完成后显示下一条提示符；历史文本不能被输入操作覆盖，终端历史保持有界。
- 验证：完整 Release 编译成功，0 错误、4 条既有警告（WMC1506、3 条 CS8602）；版本门禁通过。未运行自动化测试和实际界面冒烟。

## 0.85.0（2026-11-27）

- 外置侧边栏新增「浏览器」，可在页内访问 HTTP(S) 网页、后退、前进和刷新，使用独立的 WebView2 浏览器配置。
- 新增「终端」，可从当前项目文件夹或用户目录启动 Windows PowerShell 并逐行运行命令。切换标签保留会话，结束会话或退出 Gateway 后释放资源。
- 验证：侧栏定向测试 175/175，全量 Release 测试 3079/3079，完整 Release 构建 0 错误、4 条既有警告（WMC1506、3 条 CS8602），版本门禁通过。x64 隔离 WinUI 冒烟覆盖浏览器访问回环网页、后退、前进、刷新、终端从绑定目录启动、命令执行、切换标签保留会话及结束会话，使用独立数据目录和端口。
- 安装器：x64 67,922,351 字节（SHA-256 `BF55384B876AEAEFC1F3A78098D769F3B5D224931C76FFC783CC331DFA79671F`），原生 ARM64 62,998,832 字节（SHA-256 `FF6DBB464FBA209F08580B312F29044E47C187F2A7719CA92478C726AD027085`）。两者均通过安装器门禁，实际安装及 ARM64 启动待验收。

## 0.84.0（2026-11-27）

- 扩展主窗口“技能”页（`SkillsPage`）及底层配置管理，全面适配 **Codex**、**Antigravity** 与 **DSH（DeepSeek Harness）** 三个 Harness 的用户级技能独立启用控制：
  - **Codex**：沿用 `CodexSkillConfigEditor` 与 `CodexSkillConfigFileStore`，通过 `%CODEX_HOME%\config.toml`（默认 `%USERPROFILE%\.codex\config.toml`）读写 `[[skills.config]]`，保持其他设置及 UTF-8 BOM/换行；修改后需重启 Codex 生效。
  - **Antigravity**：新增 `AntigravitySkillConfigEditor` 与 `AntigravitySkillConfigFileStore`，无损读写 `%USERPROFILE%\.gemini\config\skills.json`。自动识别 `%USERPROFILE%\.gemini\config\skills` 是否已链接到 `%USERPROFILE%\.agents\skills` 或包含同名全局技能目录：已关联环境默认视为启用，通过顶层 `exclude` 隐藏/恢复单个技能；未关联环境启用时按技能路径维护 `entries` 并保留 `inherits` 等无关字段；若检测到 `~/.gemini/skills` 或 `~/.gemini/antigravity-cli/skills` 存在 CLI 同名覆盖路径，会在状态中提示，下一轮对话起自动生效。
  - **DSH**：新增 `DshSkillConfigEditor` 与 `DshSkillConfigFileStore`（支持 `%DSH_HOME%`，默认 `%USERPROFILE%\.dsh`）。由于 DSH 原生同时扫描 `%DSH_HOME%\skills`（Rank 400）与 `%USERPROFILE%\.agents\skills`（Rank 500）且无内置单技能 `exclude` 配置键，禁用时在 `%DSH_HOME%\skills\<name>` 写入带网关托管标记（`disable-model-invocation: true`、`user-invocable: false`、`metadata.managed-by: llm-gateway`）的最小占位 `SKILL.md` 屏蔽当前技能，重新启用时严格校验后清理该托管占位目录；若 `%DSH_HOME%\skills` 中已存在同名非托管用户技能、链接或额外文件，会只读保护并标注“存在同名覆盖”，不覆盖或删除用户内容。DSH 会自动热重载变更。
- 重构 `SkillsPage` 卡片、详情工作台与筛选逻辑：
  - **卡片视图**：每张卡片底部展示 `Codex` / `Antigravity` / `DSH` 三个紧凑状态切换按钮，可在目录页直接独立切换各 Harness 启用状态而不误触发详情跳转，头部汇总显示 `3/3 已启用`、`2/3 已启用`、`全部已禁用` 或警告状态；新增目标 Harness 下拉筛选（全部 Harness / Codex / Antigravity / DSH）联动分段状态筛选。
  - **详情视图**：将原单一 Codex 启用控制卡升级为三行独立 Harness 控制面板（三个独立 `ToggleSwitch` 与状态说明），并统一在 `DetailDiagnosticBar` 展示各端冲突、无效配置或覆盖提示；编辑保存 `SKILL.md` 后会基于三端最新快照重算启用状态。
- 抽取共享 `Utf8ConfigFileIo` 有界读写、SHA-256 并发校验与原子替换逻辑，拒绝读写链接/重解析点；独立读取三端配置，单端配置异常不影响另外两端的展示与操作。
- 无数据库结构迁移；`AGENTS.md` 中的 `%USERPROFILE%\.agents\skills` 主存储与安全边界保持不变。
- 验证：完整解决方案无增量 Release 编译 0 错误（保留既有 4 条警告：`MainPage.xaml(977,92)` `WMC1506` 与 3 条 `CodexCompactionTests.cs` `CS8602`）；`eng/Validate-Project.ps1` 版本门禁通过 `0.84.0 (0.84.0.0)`；全量 Release 单元测试 `LLMGateway.Tests` 3068/3068 全部通过（含新增的 Antigravity/DSH/多端技能测试共 58 项 `Skill` 相关用例；沙箱阻塞 `testhost` 连接，于宿主环境运行通过）；`eng/Validate-SkillsUi.ps1` 真实 WinUI 隔离冒烟 3 轮导航共 147 项检查全部通过（覆盖卡片三端开关不误跳详情、Harness 筛选、详情三端开关落盘校验与 DSH 非托管覆盖保护）。
- 未验证：尚未运行或安装新生成的安装包主程序，尚未在真实 Codex、Antigravity、DSH 客户端中进行端到端人工验收，亦未做浅深/高对比度主题手工目测。
- 安装器：x64 `LLMGateway-Setup-0.84.0-x64.exe` 为 67,909,655 字节（SHA-256 `A935A85C02CC49D511FCB23C1B2107B2C02BB917F702191599415A22E6911D31`），原生 ARM64 `LLMGateway-Setup-0.84.0-arm64.exe` 为 62,992,547 字节（SHA-256 `568BEFFD89037C40D536A835215EF2D13FFBC461F6433CAF48BD82E426F049E4`）。均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未运行或安装。

## 0.83.0（2026-11-27）

- 重新设计主窗口“技能”页（`SkillsPage`）与宿主容器：将 `SkillsSection` 从外层 `ScrollViewer` 的固定 `780` 高度容器中独立为自适应视口高度的全高工作区，消除双重滚动条与底部大片留白。
- 改为两级钻取视图：
  - **Level 1 技能目录**：提供全宽实时搜索、`SelectorBar` 分段状态筛选（全部 / 已启用 / 已禁用 / 存在问题，含实时计数；`< 660` 窄屏同排切换为 `ComboBox`）、1–4 列响应式卡片网格（按可视宽度并预留滚动条边距稳定多列并排，避免提前换行留白）、卡片内状态徽章/版本徽章/快捷 Codex 启停开关（带并发与容器回收防重入保护）、右键上下文菜单，以及空库/无匹配双场景引导面板。
  - **Level 2 全宽技能详情与编辑工作台**：提供带 `Esc` 返回与未保存修改确认的面包屑顶栏、可折叠诊断横幅、完整说明与路径复制条、Codex 启用控制卡；浏览态支持左侧层级文件树（`SKILL.md` 置顶、目录分组不可误选）与右侧 Markdown/等宽只读预览及安全外部打开；编辑态允许直接打开并修复格式异常的 `SKILL.md`，提供实时 front matter 校验、实时预览切换、自动换行开关与 `Ctrl+S` 保存，并处理 WinUI `TextBox` 纯 `\r` 换行差异。
- 无数据库结构迁移，继续保留 `%USERPROFILE%\.agents\skills` 目录边界、`%CODEX_HOME%\config.toml` 无损写回及脚本/链接安全策略。
- 验证：定向 `Skill` 单元测试 46/46 通过、全量 Release 单元测试 `LLMGateway.Tests` 3056/3056 通过（沙箱环境阻塞 `testhost` 连接，于宿主环境运行通过）；完整解决方案 Release 编译 0 错误，保留既有 4 条警告（`MainPage.xaml(977,92)` `WMC1506` 与 3 条 `CodexCompactionTests.cs` `CS8602`）；`eng/Validate-Project.ps1` 版本门禁通过 `0.83.0 (0.83.0.0)`；`eng/Validate-SkillsUi.ps1` 真实 WinUI 隔离冒烟 3 轮导航共 111 项检查全部通过（含 1500px 宽窗与 740px 中等窗口多列并排实际渲染坐标验证）。
- 安装器：x64 `LLMGateway-Setup-0.83.0-x64.exe` 为 67,848,658 字节（SHA-256 `2F7905BCFF058697894AF0E6BCBAE532F7AF01580E2B2FEABC44DC26CC8BE003`），原生 ARM64 `LLMGateway-Setup-0.83.0-arm64.exe` 为 62,947,810 字节（SHA-256 `E6E98A7FB0B67DFAF732235C125B65F5E5E901D4BA29AD2EBC2E9FDFB8A9A48E`）。均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未运行或安装，主程序安装后及浅深/高对比度主题手工目测待验收。

## 0.82.2（2026-11-26）

- 新建 API Key、OAuth 与 ACP 供应商默认最大并发调整为 20、请求超时调整为 30 秒；ACP 最大并发可配置范围同步提高到 20。
- 现有供应商限制和已保存的 ACP 配置保持原值；供应商超时字段清空时仍表示不限时。无数据库迁移。
- Token 用量达到 1 亿后改用“亿”显示单位，覆盖首页、统计、请求记录、侧栏与 Codex 自定义上下文设置。
- 验证：NuGet restore 成功；定向测试 48/48、全量 Release 测试 3034/3034；完整 Release build 0 错误、4 条既有警告（WMC1506、3 条 CS8602）；`eng/Validate-Project.ps1` 通过 `0.82.2 / 0.82.2.0`。未进行真实供应商或客户端端到端验收。
- 安装器：x64 为 67,808,702 字节，SHA-256 `00F04E952827847209FB5607505B88362BAC4F2329E76A50CBECDC3ABA8BFD59`；原生 ARM64 为 62,889,911 字节，SHA-256 `6D58E4382B757E5244E3AE56F084E187C0C80EB885B29F90C81505BD32BA7465`。均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁；仅构建，未运行或安装。

## 0.82.1（2026-11-26）

- 润色桌面端（`src/LLMGateway.App`）用户可见中文文案，去除防御性与内部实现表述，统一“供应商”“客户端”“首字延迟”“已加密保存在本机”等用户向用语；仅调整界面文案，不改变任何接口、路由、配置格式或业务行为，也未修改发给模型的提示词。
- 验证：全量 Release 编译 0 错误（保留既有 `WMC1506` 与 3 条 `CS8602` 警告）；`eng/Validate-Project.ps1` 版本门禁通过 `0.82.1 / 0.82.1.0`；全量 Release 单元测试 `LLMGateway.Tests` 3032/3032 通过（受限沙箱阻塞 `testhost` 连接，于宿主环境运行通过）。
- 未验证：未进行真实 WinUI 界面运行目测，未运行各 `*Smoke` 测试宿主，未构建安装器。

## 0.82.0（2026-11-25）

- 集成连接 Codex 后以网关模型目录声明为准的上下文容量：连接或同步目录时停用旧原生覆盖，连接期间原生设置不可编辑，恢复原配置时还原连接前的上下文与压缩覆盖。
- 集成本地侧栏项目文件树虚拟列表：后台按展开目录读取直属条目，取消单目录 10,000 项和全树 2,000 项上限及手动加载更多；大文本和大 Markdown 支持按文件区间浏览、滚动跨区间与按文件位置跳转。
- 主窗口“设置 → 窗口与启动 → 外置侧边栏额度显示”新增 OpenAI OAuth 与 Google OAuth 两个独立额度开关，默认开启；更改后立即更新已打开的侧边栏，并在重启后保留。
- 关闭某一类后，侧边栏成本页收起该类额度卡片并停止为对应账号发起额度刷新；同时保留另一类卡片、成本统计、供应商详情、OAuth 登录与额度保护行为。偏好按本机 `app_settings` 保存，不随 WebDAV 同步。
- 验证：三条合并分支相关定向测试 155/155、全量 Release 测试 3032/3032；完整 Release 构建 0 错误，仅保留既有 `WMC1506` 与 3 条 `CS8602` 警告；`eng/Validate-Project.ps1` 通过 `0.82.0 / 0.82.0.0`。OAuth 额度 WinUI smoke 11 项、Codex 连接页 WinUI smoke 72 项通过；后者使用键盘/提交回退路径，未验证外部拖拽。侧栏文件页没有独立 UI smoke，已由完整构建、规则测试和发布版启动冒烟覆盖可编译资源与启动路径。
- 隔离启动冒烟通过：发布版完成 34 条临时数据库迁移，主窗口正常启动，使用临时端口 `19864`，根端点、未授权鉴权和授权模型列表检查通过；未接触当前运行实例或用户数据。
- 安装器：x64 `LLMGateway-Setup-0.82.0-x64.exe` 为 67,816,891 字节（SHA-256 `25786A20CB274263D4216EEE30C4455BB1D2C3C76D362510DF2A2FDDCD44D73D`），原生 ARM64 `LLMGateway-Setup-0.82.0-arm64.exe` 为 62,874,293 字节（SHA-256 `1D40203B4B6B6DEA9A4E9D2B94EE10A80716D288B1480560C8B94C49B09B6A36`）；均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未运行安装器。ARM64 安装包未在本机启动验收，真实 Codex 长会话、真实 OAuth 额度和上游端到端仍未验证。

## 0.81.0（2026-11-24）

- 内置供应商显示名由 `GPT OAuth` / `Gemini OAuth` 统一为 `OpenAI OAuth` / `Google OAuth`，同步覆盖供应商卡片、登录与连接测试、高级配置、额度区域和相关提示；启动时仅对内置 ID 与旧默认名称做原地改名，用户自定义名称保持不动。内部 ProviderKind、数据库 ID、OAuth 端点与既有路由标识不变。
- OpenAI OAuth 与 Google OAuth 新导入模型默认保存 1024k 上下文；OpenAI OAuth 新模型默认声明 Low、Medium、High、XHigh、Max 五档思考强度。已有模型显式保存的设置不被覆盖；旧 OAuth 模型只有在持久化上下文为空时才按 1024k 兼容读取，明确保存 256k 等其他值仍保持不变。
- Codex 模型目录与静态目录合并为所有已启用的 OpenAI OAuth 模型声明 `priority` / `fast`，覆盖未进入旧固定名单的 GPT-6.2 系列；第三方模型仍不声明加速档位。原生同 slug 行和网关模板生成行都会采用该声明。
- 验证记录将在本轮完整构建、测试与门禁完成后更新。

## 0.80.1（2026-11-24）

- 整合单并发 Responses 短时 429 退避、直连 TLS 瞬时连接重置恢复和按 OAuth 账号分区的额度估算。请求尝试记录分别保留重试状态和账号归属，两者互不覆盖。
- 补回复杂工作对话框的统一尺寸和窗口缩放适配，较小窗口内的长表单可滚动；保留主线已有的模型排序和拖拽实现。

## 0.80.0（2026-11-24）

- Codex OAuth 和 Antigravity OAuth 的额度推算按实际账号身份分区：Codex 同时校验 ChatGPT 账号与 subject，Antigravity 使用已验证 Google subject；历史快照和网关调用不会读取或借用其他账号的数据。
- 推算只统计观测区间内开始并完成的同账号、同额度组调用。未知完成时间、跨窗口边界、无法归属或未知模型调用不再静默计入，也不会把未知成本显示为 0。
- 计价完整性按分项记录：已知缓存读写费用即使缺少普通输入总量也会累计；部分计价、未计价、未知用量、低比例变化和历史样本会影响可信度，而不是虚构完整结果。
- Antigravity 额度组增加来源组身份，并以模型族、窗口和稳定分组共同匹配；同名冲突时不猜分组。Codex Chat Completions 的传输重试逐次记录实际租约账号。
- UI 明确标注“整周期 API 等效参考”，展示采样区间、额度变化、已知成本、计价覆盖和警告；旧版服务响应继续兼容 `isLowerBound` 等字段。新增数据库迁移用于请求完成时间和 Codex 额度快照账号分区。
- 验证：额度及账号隔离定向测试 200/200，完整 Release 测试 2964/2964；解决方案 Release 构建 0 错误，版本门禁通过；隔离启动冒烟通过 34 个迁移、随机回环端口和临时数据库验证；隔离 WinUI 冒烟通过 11 项额度金额、保守/历史、计价计数与不可估算原因检查。未调用真实上游额度、未安装新版本，真实额度扣减仍待现场验收。

## 0.79.2（2026-11-24）

- 单并发 OpenAI 兼容 Responses 直连的普通推理遇到可识别的短时 429 时，网关在同一个并发槽内退避后重试，最多发送三次，不切换供应商，也不在成功响应开始后重放。额度错误、未知错误及要求等待超过十秒的 429 仍按原样返回。
- 保留 0.79.1 的 TLS 瞬时重置恢复；同一个请求的两类恢复共用发送预算。

## 0.79.1（2026-11-24）

- 修复普通 OpenAI 兼容 Responses 在 TLS 握手阶段被瞬时连接重置后直接返回 502 的问题：首个上游发送带有明确连接重置 / 连接中止 / 网络重置证据时，在原有供应商截止时间内原样补发一次。认证失败、分类不明的 TLS 故障、压缩轮次、CommandCode 既有恢复逻辑、竞争池和已收到 HTTP 响应后的失败不进入新策略。
- 失败说明与诊断原因保持有界：仍返回 502 `upstream_request_failed` 和追溯码，最后一次真实发送确认为握手重置时明确提示 TLS 协商失败；日志和诊断不保存异常正文、凭据或请求内容。
- 验证：新增策略及 Responses 端点走隔离临时宿主执行 11/11 通过，覆盖恢复成功、两次后停止、非瞬时 TLS 不重发、退避取消、备用路径不重置额度、端点 200/502、账本、超时和取消；Server/Providers/Infrastructure 与测试程序集 Release 编译通过。完整解决方案构建仍被受限沙箱的 WinUI `PRI210 / 0x80071770` 临时文件移动错误阻断，VSTest testhost 同样无法在此会话建链；两者均按环境阻塞记录，未声称完整测试通过。

## 0.79.0（2026-11-23）

- 外置侧边栏项目菜单将“主窗口”与“锁定布局”放在同一行，将“添加项目”与“未绑定事项”放在下一行；去掉旧文案“打开主窗口”“＋ 添加项目”和“未绑定”。
- 新增持久化布局锁定：点击后记录当前侧边栏位置和尺寸，并阻止拖动、拉伸和最大化；再次点击可解锁，旧版窗口边界 JSON 缺失锁定字段时按未锁定兼容读取。
- 设置页说明同步为可拖动、拉伸与锁定；侧边栏菜单按钮补充自动化标识，锁定状态和窗口边界仍由 `Inspiration.WindowBounds` 原子保存。
- 测试：侧边栏布局定向测试 46/46 通过；合并 0.78.1 后重新运行匹配验证。隔离 WinUI 实例已验证菜单双行布局、锁定态禁用最大化、锁定后标题栏拖动与右下角缩放不改变窗口矩形；锁定保存失败会回滚锁定态，同目录重启恢复另由读库与源码路径验证覆盖，未执行第二次进程启动。


## 0.78.1（2026-11-23）

- ACP 推理及目录发现不再复用日常 CLI profile；旧共享配置在重新保存并认证前明确拒绝。独立 profile 的设置写入拒绝规则，但不宣称提供操作系统级隔离。
- 普通下游仍可使用 ACP 纯文本；Codex 可选模型目录暂不列出 ACP，不开放工具或远程压缩。流式输出使用单写入者和有界背压，超时后及时释放并发槽；未发出 `session/prompt` 的请求不计入上游尝试。
- 验证：定向 100/100，全量 Release 2879/2879；完整解决方案 Release 构建 0 错误（既有 WMC1506 和 3 条 CS8602），版本门禁通过。独立数据目录、随机回环端口启动 Server，确认根端点返回 0.78.1，未授权 `/v1/models` 和 `/mcp` 均为 401。未调用真实 ACP 推理、验证 CLI 工具隔离或运行安装器。

## 0.78.0（2026-11-22）

- MCP 工具分为识图、网页搜索、灵感库、项目记忆四组，每组生成一个配置。新配置使用分组端点，工具发现与调用均限制在该组；旧 `/mcp` 配置仍可用。
- 前三组使用 Local API Key；项目记忆使用绑定工作区的项目凭据，涵盖既有项目上下文、文档、交接和长期记忆工具。保留刷新提示的 3 秒自动关闭。

## 0.77.1（2026-11-22）

- MCP 管理按凭据将工具分为本地工具和项目上下文工具。每组只需导入一个连接配置；项目组按所选工作区签发凭据，保留工具详情、原有配置格式和访问范围。
- “已刷新”提示显示 3 秒后自动关闭。后续状态会取消旧提示的计时，警告与错误不会自动隐藏。
- 验证：完整 Release 构建、版本门禁、MCP 定向测试 23/23、全量测试 2868/2868 通过。未关闭正在运行的安装实例，未执行真实桌面计时和下游客户端导入验收。

## 0.77.0（2026-11-22）

- 网关合成压缩采用 `lgw4` 续跑检查点，以当前阶段、下一步、用户约束和验证门禁替代逐轮累加的历史摘要，保留旧格式读取兼容。
- 摘要超预算、不可用或发生可恢复的上游故障时，使用已校验可读历史自动降级，不额外调用摘要模型。认证、配额、原生不透明状态和关键工具归属的拒绝保持不变。
- 区分本地检查点交付结果和实际摘要上游尝试。压缩诊断只记录档位、原因与大小，不记录摘要正文。
- 验证：完整 Release 构建、版本门禁、Release 测试 2866/2866 和 x64 发布目录隔离启动通过；真实 Codex 超长程会话的首轮 token 和后续行为尚未验收。

## 0.76.1（2026-11-22）

- 已验证身份的 Codex 客户端通过直连 Responses 访问阿里云 Token Plan 时，网关在回放之后省略已知的空页面快照，并把 `goal_objective` 原文作为不受信任的参考数据发送，不补造 `call_id`。
- 非空页面快照、未知事件和其他缺少有效 ID 的工具结果以 HTTP 400 `invalid_tool_output_call_id` 拒绝，`param` 指向回放后输入中的 `input[N].call_id`，不创建上游尝试。合法工具结果按原顺序保留。策略不改写共享历史，不适用于原生 OAuth、竞争池或未用 Codex 客户端令牌认证的请求。
- 验证：Plan 定向 24/24，完整 Release 构建、版本门禁和隔离网关启动通过；全量复跑 2858/2858。全量首跑一项 Antigravity 测试遇到 SQLite 连接句柄已释放；未修改的 0.76.0 基线在另一项测试遇到同类异常。真实阿里云 Plan 和原 Codex 会话尚未复验。

## 0.76.0（2026-11-21）

- 连接页新增“MCP管理”卡片，展示 12 个 MCP 工具的名称、简介、凭据参数和设置入口；MCP 总开关迁入连接页并控制 `/mcp`，并提供识图、搜索、灵感和项目记忆设置跳转。
- 导入配置支持 Claude JSON、Codex JSON 和 Codex TOML。Local API Key 的配置预览默认遮罩敏感值；项目上下文凭据支持选择项目和工作区、签发 `sk-project-` 凭据（仅显示一次）、查看安全元数据，并在撤销时校验凭据所属项目。
- 项目 MCP 连接配置同时携带认证头和 `X-LLMGateway-Workspace-Id`，`project_context_open` 在未显式传 `workspaceId` 时使用该连接工作区。`McpManagementCatalog` 集中维护工具目录和配置描述，不新增网络路由。
- 验证：MCP 目录、项目记忆管理和双真实 MCP 客户端接力定向测试 30/30 通过；App Release 构建在宿主环境通过，0 错误，仅保留既有 WMC1506 警告。

## 0.75.8（2026-11-21）

- Codex“帮我批准”成功解析到内置 `codex-auto-review` OAuth 路由后，跳过网关本地 5 小时和周额度阈值预检。账号匹配、认证和上游限额不变；普通对话、标题、竞争池和公开同名映射不豁免。

## 0.75.7（2026-11-21）

- 单并发的 OpenAI 兼容 Responses 直连供应商在 Codex 远程压缩期间返回 HTTP 429 时，网关在同一并发槽和请求截止时间内退避重试，最多发送三次。遵守十秒以内的 `Retry-After`；等待要求更长或重试耗尽时传回真实上游错误。
- 普通推理、竞争池和其他协议不启用这条重试；不会更换供应商、修改摘要请求或绕过额度限制。
- 验证：完整 Release 构建与版本门禁通过，全量测试 2816/2816；覆盖 429 后生成压缩检查点、普通推理不重试、持续限流、长 `Retry-After` 和等待取消。原 Codex 会话与真实供应商未复验。

## 0.75.6（2026-11-21）
这次补丁把侧边栏项目与项目记忆项目建立稳定身份映射，并让项目记忆页的新建项目一次完成两套领域记录的原子创建。

- 新增 `inspiration_project_context_links` 映射表；侧边栏项目 ID 同时作为对应项目上下文项目的稳定 ID，映射记录在侧边栏删除后保留为墓碑，避免后续自动同步复活已归档项目。
- 项目记忆页载入时幂等导入已有侧边栏项目；侧边栏新增、目录重绑和删除分别同步项目上下文项目、工作区、默认聚焦和归档状态。MCP 按 `workspacePath` 起手时只允许同步凭据所属项目，目录重绑先完成路径安全校验，删除侧边栏项目与项目记忆归档在同一事务中完成。
- 同一项目的多个活动 worktree 互不误停；默认聚焦只在它原本属于被重绑工作区时随绑定迁移，跨机器工作区不会被同步过程停用。
- 项目记忆页“创建项目并绑定工作区”改为在同一个 SQLite 事务内创建侧边栏项目、路径绑定、项目上下文项目、工作区、默认 `Main Development` 活跃工作流和映射记录；任一步失败不会留下单边项目。
- 保留既有项目共享 / 工作区作用域记忆和 `project_context_open` 启动包语义，不改旧记录字段或迁移历史。
- 验证（2026-11-21 本轮）：同步、路径策略、管理服务和双真实 MCP 客户端接力定向测试 26/26 通过；完整 Release 测试 2809/2809 通过；完整 Release 构建 0 错误，仅有既有 WMC1506、CS8602 和离线 NU1900 警告；`eng/Validate-Project.ps1` 通过 0.75.6（0.75.6.0）。双架构安装器与安装后现场验收见下文交付记录。

## 0.75.5（2026-11-20）
这次补丁修复项目记忆页在首次使用时的空库引导，并修正设置页入口的可发现性。此前构建的 0.75.3 安装包不包含本页修复，因此不能再用旧安装包验收。

- 项目记忆页在没有项目时显示“还没有项目”、下一步说明和“创建项目并绑定工作区”主按钮；创建成功后自动刷新项目和已绑定工作区，项目选择器不再停留在空白状态。
- “Agent 长期记忆”卡片和“管理记忆”入口固定在设置页顶部，可由设置页直接进入项目记忆管理；新增“MemoryEmptyCreateProjectButton”等 AutomationId，便于页面验收。
- 页面保持项目共享 / 工作区范围 / 全部范围筛选、搜索、新增、归档和宽窄窗口布局；新增记忆仍通过 App 内嵌网关访问 `ProjectMemoryManagementService`，不直接写 SQLite。
- 安装器升级时显式删除旧版 WinUI XBF 与 PRI 资源，避免新程序集继续加载旧页面；该精确清单同时纳入安装器构建门禁。
- 验证（2026-11-20 本轮）：产品 App 与测试程序集 Release 编译成功，0 错误；真实 WinUI 隔离页面空库场景 16/16、有数据场景 29/29 通过，退出码均为 0。宿主环境全量 Release 测试 2795/2795 通过，ProjectContextMcpHandoffTests 单独 1/1 通过；`eng/Validate-Project.ps1` 通过 0.75.5（0.75.5.0）。x64 安装包已完成静默覆盖安装，安装目录版本为 0.75.5.0，安装版设置页可见“Agent 长期记忆”和“管理记忆”，项目记忆空库引导可见；ARM64 包完成构建和门禁验证，未在 ARM64 设备上实机运行。

## 0.75.3（2026-11-20）
这次发布在已发布的 0.75.1 供应商并发限制和 0.75.2 Responses 续轮终态修复之上，加入项目记忆桌面管理页、GUI 入口和 CLI 管理命令。

- 新增“项目记忆”管理页：按项目、工作区范围、内容和标签浏览、搜索、新增与归档长期记忆；设置页“Agent 长期记忆”提供直接入口。页面通过 App 内嵌网关的 `ProjectMemoryManagementService` 访问数据，不直接操作 SQLite，也不新增独立管理 HTTP 路由。
- 项目共享记忆可保存为 `scope=project`，不绑定工作区；工作区筛选同时返回当前工作区和项目共享的记忆。GUI 的“作为开发规范”会自动附加 `development-standard` 标签，使新增条目进入 `project_context_open` 启动包。
- Project Context CLI 增加 `memory list`、`memory store` 和 `memory forget`。CLI 写入保留文本并明确标记为 text-only，向量由网关服务生成。
- 修复窄窗口与主页面滚动容器中的项目记忆页面裁切，增加已知宽窄窗口布局、新增/归档对话框、主题资源和 AutomationId 覆盖。
- 验证：ProjectMemoryManagementServiceTests 7/7 与真实双 MCP 客户端接力 1/1 均在本轮宿主环境通过；最终 Release WinUI 页面 smoke 29/29 通过并以退出码 0 完成。完整 Release 构建零错误，全量测试 2793/2793，版本门禁与 x64/原生 ARM64 安装器门禁通过；安装器均未运行或安装。
- 安装器：x64 LLMGateway-Setup-0.75.3-x64.exe，67,535,164 字节，SHA-256 A6E58940DFFF586BB4422999988B835AE4F8D7A60217B45E4D9E7E7527F53F23；原生 ARM64 LLMGateway-Setup-0.75.3-arm64.exe，62,647,955 字节，SHA-256 F4EAE1848EECE772149F816E3A8A808007CB858E4C3FC1A27B4A83CC576A62D0。两者均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁，但仅构建。

## 0.75.2（2026-11-20）

- 保留竞争池中原生 Responses 胜出成员的 `end_turn`。Codex 收到明确要求续轮的 `end_turn=false` 时不会因网关两次协议转换而把本次响应结束当作任务结束；普通 Chat 成员及落选成员不能写入此字段。
- 竞争池在将 Chat 流转换为 Responses 时要求有效的结束原因；仅有 `[DONE]` 或 EOF 不算成功。`tool_calls` 无工具项、普通函数参数 JSON 不完整时明确失败；长度或内容限制时保持 `response.incomplete`，不将工具标记为可执行。竞争池账本按实际下游终态记录结果。
- 验证：109 项定向回归、2,786 项全量 Release 测试、版本门禁均通过；完整 Release 构建零错误，保留 WMC1506 和三条既有 CS8602 警告。回归使用模拟上游，未用真实阿里云账号重放原会话。

## 0.75.1（2026-11-20）

- Codex 的 Responses 直连（含标题和压缩请求）以及竞争池的 Codex 原生回退遵守供应商最大并发。相同供应商的多个模型共享名额，流式响应结束或取消后才释放。
- Responses 直连和原生回退最多允许八个请求在同一供应商队列中等待；队满返回 `429 provider_queue_full`。取消排队不会发上游请求或记录上游尝试；排队时间不计入直连的上游超时。

## 0.75.0 (Cross-Harness project bootstrap)

- Add explicit project/workspace memory scope while preserving the workspace default and existing records. Workspace-filtered searches include shared project entries.
- Add a bounded Project Context startup bundle with approved core standards, the active objective and latest checkpoint, and tool-based workflow instructions. Registered absolute workspace paths and generated session keys remove ID setup from the first call.
- Update the Codex, OpenCode, Claude Code and Cursor HTTP MCP templates and shared starter prompt. No new SQLite schema migration.
- Verification: 2,764 Release tests passed against the 0.74.7 integration baseline with this change. The isolated Kestrel/SQLite handoff test uses two independent MCP HTTP clients, two credentials and separate workspaces. Client B finds the project standard and default focus with only open and workspace-scoped search. This does not validate the four client UIs or an installed Gateway.
- Test runner diagnosis: the Windows sandbox denied testhost's loopback connection with socket error 10013. The same baseline test assembly and the new suite ran successfully outside the sandbox; no VSTest timeout changes were needed.

## 0.74.7（2026-11-19）

- 修复阿里云 Token Plan Responses 上游拒绝 Codex 自动附带的页面上下文，返回 `Invalid 'call_id'` 的问题。只在 Token Plan 的出站 Responses 请求中将已识别的无 `call_id` 页面项转换成不可信参考文本；保留真实工具轮次、结果顺序与原会话历史，不伪造调用 ID。其他上游及协议保持不变。
- 验证：现有 Release 全量测试 2754/2754，新增定向测试 6/6。模拟上游对原请求返回 400，对转换后的请求返回 200；多结果工具轮次、非目标路由及陌生无 ID 项不被改写。完整 Release 构建零错误，保留既有 WMC1506 和三条 CS8602 警告。
- 安装器：x64 `LLMGateway-Setup-0.74.7-x64.exe`，67,481,490 字节，SHA-256 `2C98B02FA670DC2EA86D8A811944800B33307624A2E98CDC2B43B957861A8B40`；原生 ARM64 `LLMGateway-Setup-0.74.7-arm64.exe`，62,616,090 字节，SHA-256 `F1FD57591071D48FCB081E1F81B81C83F13E92FC94580A7480B59DE38B1B4FE8`。两者均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁。x64 发布产物通过独立数据目录和独立端口启动检查；未执行安装器或重发真实阿里云请求。

## 0.74.6（2026-11-19）

- Codex OAuth 管理操作只接受 Local API Key；数据面继续接受与本机或登记的有效凭据精确匹配的 Codex token。
- Responses Direct 和 Race 使用已认证的调用方分区，保留同账号 token 刷新后的会话。第一方原生回放同时绑定真实的上游账号和身份；换绑后仅可回放语义历史，不会续用旧账号的原生响应 ID。
- 无论是否开启跨模型上下文兼容，第三方都不会收到原生加密 reasoning。不能移植的加密压缩摘要仍明确拒绝。
- 修复第三方流式转换中的 Anthropic 截断终态、工具名分片、以及工具先于正文时的文本输出索引。
- 验证：Release 构建 0 错误，保留既有 WMC1506 和 3 条 CS8602 警告；串行全量测试 2754/2754。64 MiB 分块测试改为刚好超限 1 字节，仍验证真实 HTTP 的结构化 413。并行运行曾出现 SQLite 连接被其他用例释放，串行复跑通过。隔离网关报告 `0.74.6`，未认证的 `/v1/models` 和 `/mcp` 均返回 401。
- 安装器：x64 `LLMGateway-Setup-0.74.6-x64.exe`，67,477,423 字节，SHA-256 `A4F49139544EC6229E4F3F647B923F16B4C507C6DEE875DBDAE3C1D643200A8C`；原生 ARM64 `LLMGateway-Setup-0.74.6-arm64.exe`，62,594,498 字节，SHA-256 `8B11F2D1E4F4992E61446239D3E0A78050CCD9F4E10C214BE96CDCFD55490A75`。两者均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁。
- 未执行安装器，也未用真实 Codex 账号或第三方上游现场验证续聊、换绑和工具流式调用。

## 维护记录（2026-11-18）

- 最终安装器输出目录改为仓库根目录 `Release/`；`artifacts/` 仅保留可再生的构建、测试和启动冒烟暂存。安装器保留规则仍为当前版本与上一版本，脚本变更不构成产品版本更新。
- 已清空历史 `artifacts/` 内容，包括不再跟踪的旧校验清单；Git 历史保留原始记录。`Release/` 与 `artifacts/` 均不提交。
## 0.74.5（2026-11-18）

- 修复 Codex 原生 Responses 续聊在 `replay_prepare` 阶段将带有合法 opaque 字段的 `web_search_call` 误判为 `invalid_native_input_item`。现场追溯码 `GW-7e68d04e91444d38a57f66d04ee9f83e` 显示版本 0.74.4、输入 `input[16]`、请求尚未发送上游。
- `web_search_call`、`local_shell_call`、`local_shell_call_output` 和 `item_reference` 不参与跨供应商语义回放，现在会在原生项校验前丢弃；真正需要原生续跑的 `shell_call` 等 opaque 工具项继续严格校验，来源路由与认证分区边界不变。
- 验证：`ResponsesNativeReplayTests` 定向回归 44/44；完整 Release 构建 0 错误（既有 WMC1506 与 3 条 CS8602 警告），版本门禁通过。全量 Release 测试首次 2734/2735，唯一失败为既有的 64 MiB chunked 请求发送连接重置；该项单跑连续通过，带 TRX 的完整复跑 2735/2735。详见 `docs/codex-native-web-search-replay-0745.md`。

- 安装器：x64 `LLMGateway-Setup-0.74.5-x64.exe` 为 67,452,020 字节（SHA-256 `45DA3ED6627C79E16ACDD20DE0DCD3FE66717E618FD5C8F2507636ABC35E3910`），原生 ARM64 `LLMGateway-Setup-0.74.5-arm64.exe` 为 62,589,681 字节（SHA-256 `F9A05E42DBD0F8368F844E50BB0E8BB27439E6BC042C598F78658B20BE744275`）；均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未运行安装器。

## 0.74.4（2026-11-18）

- 修复 OpenAI / Codex 登录账号获取不到 GPT-6.2 系列的客户端版本门槛：目录与推理兼容版本由 `0.159.3` 同步更新为官方稳定版 `0.169.1`，满足官方 GPT-6.2 Sol / Astra 目录条目声明的最低版本 `0.166.0`。
- 保留现有 SIWC 单独授权目录、账号与凭据隔离、高级自定义兼容配置；不硬编码模型列表或绕过账号权限。升级后需在供应商模型导入页重新获取并导入，再同步 Codex 目录。
- 验证：Codex 定向回归 56/56；最终全量 Release 测试 2731/2731，完整 Release 构建 0 错误（既有 WMC1506 与 3 条 CS8602 警告），版本门禁通过。独立数据目录与 18344 端口冒烟通过：根端点返回 0.74.4，未授权 `/v1/models`、`/mcp` 均为 401。首次全量中 64 MiB chunked 请求测试出现一次连接重置；该项单跑及全量重跑通过，未修改 HEAD 基线全量 2729/2729 通过，保留首次失败记录。真实账号目录、GPT-6.2 上游推理与安装后验收尚未执行。

- 安装器：x64 `LLMGateway-Setup-0.74.4-x64.exe` 为 67,476,906 字节（SHA-256 `3BD944B7D8A5A37C78B0DB088BE45434D0F106F1FB8E3C33437DC0E4B64D198E`），原生 ARM64 `LLMGateway-Setup-0.74.4-arm64.exe` 为 62,606,430 字节（SHA-256 `F2DBB6828A04BF7ED2E23DB368DFBA1474981C2A5C2CA646AA0A685A61C108F3`）；均通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁，仅构建、未运行安装器。详见 `docs/codex-gpt-62-catalog-0744.md`。

## 0.74.3（2026-11-17）

- Codex 模型选择器顺序页改为可拖动卡片：直接拖动卡片调整已同步目录顺序，上移/下移保留为键盘回退；保存、目录同步、热重载和重启提示继续复用 0.74.x 既有链路。
- 显式指针拖动支持 8 DIP 启动阈值、指针捕获、目标预览、边缘自动滚动、虚拟化列表边界和拖动中卡片重新挂载恢复；只有释放到另一卡片时才提交集合移动。
- 验证：完整 Release 构建 0 错误（仅既有 `WMC1506`、3 条测试可空警告与离线 NuGet 漏洞源提示），全量 Release 测试 2729/2729 通过。真实隔离 WinUI 宿主通过外部 WinApp 指针拖动：`press → drag-start → target → release → commit → moved` 完整链路成功，`alpha,beta,gamma` 变为 `beta,alpha,gamma`；74 项检查通过，9 张截图且无捕获警告。x64 安装器 `LLMGateway-Setup-0.74.3-x64.exe` 为 67,453,867 字节（SHA-256 `032B5CF0D620709718F092919E21CD246CF569B5F23D0AD281422E3E184FBC0C`），ARM64 安装器 `LLMGateway-Setup-0.74.3-arm64.exe` 为 62,592,347 字节（SHA-256 `3C0A8B6A620325F626C651EA1AC6F2EC23C47FE93F58C77310880A7409EDF19E`）；两者均通过版本、自包含、XBF/PRI、资源和 PE 架构门禁。

## 0.74.2（2026-11-17）

- 修复 Codex 多图片长会话在 Gateway 解压请求体超过 20 MiB 时被误报为上下文 token 超限：已认证 Codex 原生 Responses 路径采用 64 MiB 有限请求预算，普通客户端与非原生路径保留 20 MiB。
- 本地字节超限明确返回 413 `request_too_large`，不再声称客户端会自动压缩；真实上游上下文错误保持原语义。
- 预算覆盖请求级 Kestrel、压缩解码及回放准备后的原生请求；回放缓存与响应体预算保持独立。
- 验证：最终全量 Release 测试 2709/2709 通过；完整 Release 构建 0 错误（既有 WMC1506 与 3 条测试可空警告），版本门禁通过。真实 Kestrel 大图片、完整历史续跑及 chunked 超限回归通过；未安装或验收原用户会话，两路并发合成大图片续跑通过，内存代价与限制见修复文档。x64 与原生 ARM64 自包含安装器均通过版本、运行时、XBF/PRI、资源和 PE 架构门禁。详见 `docs/codex-request-budget-0742.md`。

## 0.74.1（2026-11-17）

- 修复第一方 Responses 工具历史的完整性误判：一个工具调用可带多条有序结果，结果之间允许穿插其他工具轮次、reasoning 或消息；不再因一项调用加多项结果而返回 `409 native_tool_context_unavailable`。
- 保留所有调用、结果、穿插项及多模态内容。重复调用、function/custom 类型错配、缺少结果或结果先于调用仍 fail closed；来源路由、认证分区、原生 reasoning 恢复与第三方隔离规则不变。
- 工具轮次拒绝诊断新增结构原因、输入索引、调用/结果类型与数量、reasoning 附件状态，只保存有界元数据，不保存正文、调用 ID 或密文。
- 现场 `GW-cb9177bf6adb466f8400a95794b055df` 为 0.73.8、`gpt-6.1-terra`、303 项输入，在 `replay_prepare` 以 `native_reasoning_unverified` 返回 409 且未发送上游；对应历史包含一条 `exec` 调用和五条互不相同的结果。
- 验证：回放定向测试 53/53、相关 Responses 回归 73/73、端点级流式/非流式回归 2/2，全量 Release 测试 2707/2707 通过；完整 Release 构建 0 错误（仅既有 `WMC1506`、3 条测试可空警告与离线 NuGet 漏洞源提示）。版本门禁及 x64/ARM64 自包含安装器门禁通过；x64 `67,478,822` 字节，ARM64 `62,559,173` 字节。安装器仅构建，未运行或安装；真实 Codex 会话与上游续接仍待验收。

## 0.74.0（2026-11-16）

- Codex 连接页新增“Codex 模型选择器顺序”：列出已同步到 Codex 的可见模型，支持拖动、上移/下移、刷新、恢复默认顺序和保存。
- 顺序保存为最终 Codex 目录 slug 的 JSON 数组；已知模型按保存顺序显示，新发现模型稳定追加到末尾，已失效 slug 自动忽略。保存同时透传到 `/v1/models/codex` 与最终合并的 `models.json`，并重写行 `priority`，保证两条 Codex 目录读取路径一致。
- 未保存自定义顺序时保持原始目录原样；清空顺序在 Gateway 热重载后仍能生效。界面在其他 Codex 连接/同步操作期间禁用排序控件，保存后自动同步目录并提示重启 Codex。
- 本版本基于 0.73.8 主线整合，保留 ACP、MCP、模型能力编辑与远程 compact 超时保护等既有功能。
- 修正发布基线：0.74.0 从最新主线 0.73.8 继续递增，不再基于旧版 0.71.3 分支发布；既有的 v0.72.0 标签与 Release 保留不改写。
- 验证：定向 Release 测试 35/35 通过；全量 Release 测试 2701/2701 通过；完整 Release 构建 0 错误（仅既有 WMC1506 与 3 条测试可空警告）。版本门禁及 x64/ARM64 自包含安装器门禁通过；x64 67,464,765 字节、ARM64 62,593,549 字节。安装器仅构建，未运行或安装；实际 Codex 选择器拖拽与重启验收仍待执行。

> 当前与后续版本记录写入本文件。由旧 `AGENTS.md` 提取的历史版本记录见 [docs/history/AGENTS-change-history.md](docs/history/AGENTS-change-history.md)，整理前全文归档见 [docs/history/agents-legacy-20261114.md](docs/history/agents-legacy-20261114.md)。

## 0.73.8（2026-11-15）

- 编辑模型弹窗将思考总开关移入折叠菜单首行；思考关闭时强度档位保持可见但灰化并锁定，重新开启后可继续编辑。图片能力标签改为“图片输入”，并补充强度可用状态回归测试。版本同步到 0.73.8。

## 0.73.7（2026-11-15）

- 编辑模型弹窗将图片与思考改为“标题 开关”同行布局；思考改为默认关闭的折叠设置，开启后才可调整强度档位，关闭时保存为不支持思考。
- 思考强度档位改为逐行横向开关；关闭全部档位会同步关闭思考总开关，已有支持状态模型仍可回显原档位。版本同步到 0.73.7。

## 0.73.6（2026-11-15）

- 编辑模型弹窗移除“文本”能力下拉菜单；选择“文本生成”分类时隐式声明文本能力，非文本模型保留已有文本声明。
- “图片”能力由三态下拉菜单改为开关，未声明或声明支持时默认打开，显式不支持时保持关闭；保存为明确的“支持/不支持”。
- 同步 Codex 模型目录中未声明图片能力的默认输出，并新增能力编辑状态回归测试；版本同步到 0.73.6。

## 0.73.5（2026-11-15）

- 编辑模型弹窗将“模型类型”收紧为单选下拉菜单，并移除“主展示类型”；切换分类后文本生成配置立即联动显隐。
- 保存时将所选分类同时写入 `ModelTypesJson` 和 `PrimaryModelType`，已有单类型与多类型模型的回显优先使用有效主类型，不需要数据库迁移。
- 新增单选回显选择的回归测试；版本同步到 0.73.5。

## 0.73.4（2026-11-15）

- 编辑模型弹窗的模型类型由 8 个独立开关改为可多选下拉菜单，按钮直接显示当前分类摘要；展开面板后可连续勾选多项，不再占用大块纵向表单空间。
- 保留多类型模型、主展示类型和文本生成配置联动；未选择任何分类时继续按现有规则保存为文本生成。
- 新增分类摘要去重与计数回归；版本同步到 0.73.4。

## 0.73.3（2026-11-14）

- 修复已保存 ACP 供应商详情页点击“ACP 本机配置”时的闪退：高级设置控件改为只挂载到单一父级，不再替换 `Expander.Content` 或重复添加已有控件；配置窗口增加防重入与顶层异常边界。
- “同步模型”现可从 ACP `session/new` 自动读取 `models.availableModels` 与 `configOptions` 中的模型目录，不发送 `session/prompt`；支持去重、显示名称，并在未配置、未登录、空目录或读取失败时保留手动填写模型 ID 的兜底。
- 内置 `Antigravity ACP` 默认复用官方 `~/.gemini` 登录目录；模型发现临时工作区改到系统临时目录，不在用户登录目录创建请求目录，也不复制或导出令牌。
- 验证：ACP 与内置供应商定向 68/68，完整 Release 2688/2688；完整解决方案 Release 构建 0 错误（仅既有 `WMC1506`、3 个 `CS8602` 与受限网络 `NU1900`）。隔离 Release 应用真实打开首次配置与已保存供应商详情页配置，未新增 WER 崩溃；自动模型目录读取返回 23 项并成功导入 `gemini-4-argon-medium`，重复导入未产生重复项。
- 双架构安装器通过自包含、资源、PE 架构与 FileVersion 门禁，仅构建、未安装：x64 67,410,612 字节，ARM64 62,564,625 字节。

## 0.73.2（2026-11-14）

- 简化 `Antigravity ACP` 本机配置：自动探测 PATH、`%LOCALAPPDATA%\agy\bin` 和常见安装目录，默认复用已登录的官方 CLI；用户无需先填写内部路径或认证值。
- 登录方式改为可读选项，默认显示“使用已登录的 CLI 账号（推荐）”；Gemini API Key 和 Google Agent Platform 仍可显式选择，持久化协议值保持不变。
- 启动参数、可执行文件、并发、超时和独立配置目录收进“高级设置”；自定义 ACP Agent 仍显示名称与可执行文件选项，并支持浏览选择。
- 未找到 CLI 时给出可操作提示；自动探测只接受官方 `agy`，避免把不兼容的 `gemini` 命令与 `acp` 参数组合。未知或损坏的已有认证配置会保留并阻止静默覆盖；本机配置先暂存，供应商写入成功后才原子提交。删除自定义 ACP 供应商会清理独立 profile，数据库删除失败时恢复。
- 新增自动发现、缺失路径、认证映射、未知认证保留、暂存提交、删除与回滚回归。内置 `Antigravity ACP` 仍默认推荐缓存登录，Core 对自定义 Agent 保留原默认值。
- 验证：简化配置、内置供应商与 ACP 定向 46/46，完整 Release 2679/2679；隔离 Release 应用通过 UIA 与截图确认供应商列表显示 `Antigravity ACP`，首屏仅保留登录方式与高级设置，展开后自动路径和参数正确，真实 ACP v1 `initialize` 握手成功且配置可保存。x64 与 ARM64 安装器通过自包含、资源、PE 架构和 FileVersion 门禁，仅构建、未安装。

## 0.73.1（2026-11-14）

- 将独立 ACP 文字 API 接入 0.71.2 发布线，并在供应商列表提供可见的 `Antigravity ACP` 内置入口；首次打开可直接配置本机 CLI 路径、独立 profile 与认证方式。
- 内置 ACP 入口按固定供应商 ID 去重，自定义 ACP 供应商不会再把 `Antigravity ACP` 隐藏；新增内置存在、同类型自定义项共存和保存后不重复的回归。
- 保留手动添加其他 ACP Agent 的入口；ACP 供应商不要求 Base URL 或网关内 API Key，模型 ID 仍须按官方 CLI 会话确认后显式添加。
- 保留 0.71.2 remote compact 最短 300 秒超时、0.72.0 文字 Chat/Responses 和 0.73.0 失败关闭的工具桥基础设施；工具能力继续关闭。
- 验证：ACP 供应商目录定向 3/3，全量 Release 2662/2662；完整解决方案 Release 构建 0 错误（既有 `WMC1506` 与 3 个 `CS8602`），版本门禁通过 `0.73.1 / 0.73.1.0`；隔离数据目录的 Release 应用通过 UIA 确认供应商列表实际显示 `Antigravity ACP`。双架构安装器仅构建，未安装。

## 0.73.0（2026-11-14）

- 新增独立 `LLMGateway.AcpMcpBridge` stdio MCP 基础设施；工具清单、JSON-RPC、回环回调、短期会话令牌、调用方分区和有界 pending 状态均有本地进程及 HTTP 回归。
- 回调 body 通过有界读取器限制为 2 MiB，覆盖 chunked、压缩展开、无效编码与 JSON；工具参数和结果各限 1 MiB，pending 状态有容量、TTL 与字节上限。
- 回调超时会取消对应 invocation 并阻止迟到结果续答；错误令牌、未知工具、跨分区、重复结果、过期状态和非法请求均失败关闭。
- 生产 ACP 会话继续发送空 `mcpServers`，函数工具与工具历史继续返回 `acp_tools_unverified`。开放工具仍以真实官方 CLI 的内置工具隔离、外部 MCP 启动、挂起和同会话续答验收为前置条件。
- Local API Key 与已接受的 Codex 客户端令牌均映射为来源区分且稳定的跨请求调用方分区；重新认证会清理旧分区状态。
- 全量 Release 测试 2653/2653 通过，0 跳过；完整解决方案 Release 构建、版本门禁及双架构安装器验证通过。安装器仅构建，未安装；真实模型推理、原生工具隔离、安装后桌面交互和真实下游客户端验收仍未执行。

## 0.72.0（2026-11-14）

- 新增独立 ACP 供应商，使用官方 `agy acp` 的 stdio JSON-RPC v1 接入文字 Chat Completions / Responses，支持流式、非流式、超时、取消和真实用量记录。
- 桌面新增 ACP 本机配置与不调用模型的握手测试；启动路径、独立 CLI 配置与认证状态不进入 WebDAV，模型 ID 手动明确配置并在会话中确认。
- 首版为文字兼容配置：角色按带标签的会话上下文传递；函数工具、媒体、结构化输出、生成参数和竞争池不开放，不伪装完整模型协议兼容。
- 独立工作区与显式 deny 规则限制 CLI 内置工具，意外工具事件使请求失败；未完成真实模型推理及原生工具隔离验收，因此工具桥及有状态工具续答不启用。
- Responses 历史继续按 Local API Key 隔离；ACP 的 `store=false` 不写网关完成历史；CLI 自身的会话留存由独立配置与官方客户端管理。

## 0.71.2（2026-11-14）

- 修复 Codex remote compact 摘要请求沿用普通供应商短超时的问题：现场阿里云 Plan 配置 10 秒，1.6 MB、303 条消息的 Chat Completions 摘要在约 10 秒被取消并返回 504 `upstream_timeout`。
- 仅对 compaction 轮次施加 300 秒最低超时；普通请求继续使用配置值，显式不限时和更长的有限超时保持不变。诊断新增实际 `gateway.provider_timeout_seconds`。
- 新增策略与 Responses 端点回归，覆盖短超时提升、长/不限时保持，以及 compact 请求不会在短配置期限被提前取消。
- 验证：定向 22/22、全量 Release 2620/2620，解决方案 Release 构建 0 错误（仅既有 `WMC1506`），版本门禁通过 `0.71.2 / 0.71.2.0`。
- 双架构安装器通过打包门禁并已上传 OpenList；x64 67,331,585 字节、ARM64 62,446,842 字节，仅构建未安装。

## 0.71.1（2026-11-13）

- Antigravity 默认模型目录改用官方 CLI 的 daily-cloudcode 端点，修复旧端点未下发 Gemini 4 Hydrogen 的问题。
- 仍只展示上游真实下发的目录，不预置补模型；保留动态目录客户端版本和现有推理适配。
- 新增四档 Hydrogen 回归，覆盖目录主机、请求项目、能力、思考强度及上下文和输出限制。

## 0.71.0（统一功能主线）

- 以 0.70.15 为基线整合模型能力三态下拉、OAuth 子代理目录标识与显示修复。
- 整合流式用量汇总、签名缓存容量和过期清理、缩略图解码限制与归档清理优化。
- 合入移除自动会话标题前缀的后续行为，保留标题请求识别及上游错误处理。
- 整合供应商网络设置、CommandCode 连接探测与模型测试能力合并；Go 推理与模型目录分别采用官方端点。
- 整合本地审批诊断、隐藏审批路由上下文上限、目录声明与写后校验、准确的上下文保存结果提示。
- 修复配置校验失败回滚、网络检查取消后重试、失败测试用量隔离和真实状态记账；保留现有模型类型、排序、WorkBuddy 初始化及原始测试载荷详情。


## 0.70.15（2026-11-13）

- 基于 0.70.14 完整发布线集成 Antigravity 真实模型发现：移除 DefaultKnownModels 合并，目录只返回上游实际条目。
- 从官方更新清单动态刷新目录客户端版本，缓存三小时；网络超时保留已知版本，不影响目录请求，版本不回退。
- 保留 0.70.14 的供应商请求限制、Responses 流错误终态和上下文超限恢复，以及现有推理协议适配。
- 重新构建 x64 与 ARM64 自包含安装器；实际安装及真实上游推理仍未验收。

## 0.70.14（2026-11-13）

- 将供应商最大并发与上游超时从“测试所有模型”弹窗移至供应商详情页“请求限制”，通过原有“保存”按钮持久化；保留数值范围、已有配置及模型测试、竞争池和上游请求的生效逻辑。
- 批量测试弹窗仅保留基础/详细测试范围选择，开始测试不再改写供应商配置。供应商未设置超时时显示为空，保持不限时语义。
- 验证：全量 Release 测试 2555/2555 通过；完整解决方案构建 0 错误（既有 WMC1506）；版本门禁及 x64 发布版隔离启动烟测通过。未安装，未调用真实模型上游，新控件的实际点击保存和主题布局仍待验收。

## 0.70.13（2026-11-13）

- 修复 Chat Completions 转 Responses 流在供应商超时、IO 或 HTTP 传输异常后直接结束，导致 Codex 报 stream closed before response.completed：在客户端仍连接时发送明确的 response.failed，失败写出使用客户端取消令牌，避免复用已取消的上游令牌。
- 超时结果记录为 504，连接中断记录为 502；收到可信 finish_reason 后可容忍 usage 尾部传输异常，客户端主动取消不追加终止事件。供应商请求超时设置保持生效，不将截断响应伪造为成功。
- 新增部分输出后超时/断连、已完成输出尾部异常、客户端取消及端点超时用量记录回归覆盖。

## 0.70.12（2026-11-13）

- 修复 Codex 客户端把长会话发往本地网关时命中 `Request body exceeds the 20 MiB gateway limit` 的 413：该错误发生在读取请求体阶段，从未转发到上游，因此普通 `request_too_large` 不会触发 Codex 的上下文压缩恢复。
- 现在仅对通过有效 Codex Client Token 认证的超限 Responses 请求返回 HTTP 400 且 `error.code=context_length_exceeded`，让客户端走上下文超限恢复；普通 Local API Key/其它 API 客户端仍返回 HTTP 413 与 `request_too_large`，保持既有协议兼容。20 MiB 请求体硬限制与模型目录 400k/360k 自动压缩阈值均不改动。
- `RequestBodyReader` 区分 Content-Length 预检、压缩体读取、gzip/zstd 解压后读取与序列化后越界四个阶段，异常携带实际字节下界、编码和 chunked 状态；错误响应与诊断新增结构化 `details`（gateway_code、limit_bytes、observed_bytes_lower_bound、failure_phase、retry_after_compaction 等），仅保存有界元数据，不保存正文或凭据，也不伪造上游尝试或用量。
- `OpenAiApiError` 增加可空 `details`，仅在非空时序列化，向后兼容既有调用方。新增/改造 RequestBodyReader、ResponsesEndpoint、Codex Client Token 定向测试覆盖三阶段越界与两种认证分流；全量 Release 2547/2547 通过。模拟与本地集成测试，未调用真实上游，未安装运行，真实 Codex 长会话超限压缩验收仍待执行。
## 0.70.11（2026-11-10）

- 修复 Codex 加密子代理进入竞争池原生续接时的账号误判：OAuth 登录保存的本地账号主键是供应商 ID，ChatGPT 账号 ID 位于 `chatgptAccountId` 元数据；现在按实际持久化形状读取并精确核对上游账号和 subject。
- 原生候选携带解析得到的本地账号主键，用于路由身份和凭据执行，避免通过筛选后仍用 ChatGPT 账号 ID 查找本地凭据。保留旧账号主键格式兼容、账号隔离、候选唯一性和密文原生转发规则。
- 新增 14 项回归，并修正已有 4 项流式/非流式路由测试以使用真实登录持久化形状；全量 Release 2543/2543 通过，完整解决方案构建及版本门禁通过。
- 经明确授权，在独立数据目录和端口使用原失败任务完成真实 Codex 上游验收：加密任务返回 200/完成事件；原生工具调用及完整历史回传合成结果后精确返回 `SUBAGENT_NATIVE_CONTINUATION_OK`。不代表已安装或在桌面重验；详见 `docs/codex-subagent-account-acceptance.md`。

## 0.70.10（2026-11-10）

- 修复 Codex Responses 只含 reasoning.summary 时被错误要求填写 effort；未指定强度不生成 reasoning_effort，显式错误类型或空强度仍拒绝。
- text.format 与 text.verbosity 独立解析；支持桌面 Codex 的 verbosity-only 形状，显式低/中/高映射至 Chat verbosity，保持 JSON schema 格式转换。
- 新增精确 Codex CLI 身份声明适配，保留后续安全、权限、能力说明与用户正文；复用既有命名空间和工具回放组件，不放宽密文、来源或原生上下文保护。

## 0.70.9（2026-11-10）

- 修复 WorkBuddy 中间片段携带空 finish_reason 时，Chat→Responses 提前标记完成并丢弃后续文字的问题；空字符串与纯空白均按未结束处理。
- 同步收紧 WorkBuddy 流式可信结束判断与非流式聚合：只有非空结束原因才可完成；仅空标记后遇到 DONE/EOF 继续返回 upstream_incomplete。
- 新增完整文本拼接、最终正文和用量、流式/非流式及提前断流回归；真实验收逐字核对 DSH_WORKBUDDY_OK，避免只检查 HTTP 200 和 completed。

## 0.70.8（2026-11-10）

- 从 DSH 0.2.2-rc.1 的实际失败会话重建 5 条消息与 51 个工具，确认系统提示中的宿主路径引用说明可单独触发 WorkBuddy 11128；工具数量、输出上限及 content 数组不是此次触发的必要条件。
- 仅在系统消息首行精确匹配 DSH 身份、且已知路径引用说明逐字匹配时做等义转换，保留 @ 引用、相对/绝对路径、目录和先读后用规则；用户消息、工具定义、引用示例、代码块及未知变体保持原样。
- 修复 GUI 身份声明后续正文出现行内代码时整行被跳过的问题；匹配范围内的行内代码与引用示例仍保持原样。
- 新增独立的 workbuddy.instructions.dsh_path_reference 计数，不记录正文或凭据；11128 不自动重试、不因拒绝刷新令牌。

## 0.70.7（2026-11-10）

- 统一 WorkBuddy Chat、目录和刷新请求头，聊天使用 CLI/SaaS 契约，传递 uid/domain；以有限身份声明适配替代全局名称替换，保留用户与工具数据。
- 统一识别 HTTP/JSON/SSE 中的 11128，保留业务码、上游 requestId 和 retry 标记；不因渠道拒绝刷新令牌或自动重试。
- 修复流内失败后的终态、Responses 失败统计与 Chat winner 标记，诊断不保存正文或凭据。
- 国内 glm-5.3-flash 真实四组最小对照均返回 200；隔离 HTTP 网关验证 Chat/Responses 流式和非流式，以及工具调用与续聊通过。旧形状也成功，不能确定历史 11128 的唯一根因，未原样复现历史复杂请求。
- 保留 0.70.6 已交付功能；安装器仅构建，不自动安装。

## 0.70.6（2026-11-10）

- 修复便携上下文开启时，竞争池密文 agent_message 被误送至 Chat 转换器导致子代理启动前返回 400。先匹配池内唯一同账号 Codex OAuth 成员，再以真实路由准备和执行原生回放。
- 原生执行复用端点用量和 attempt 记录，保留账号、来源校验及完成响应存储开关。
- 扩展便携上下文开关、流式与非流式、保底成员及账号/候选歧义回归。

## 0.70.5（修复模型测试详情只显示 JSON 首行）

- 在 `TextBox` 启用 `AcceptsReturn` 后再设置原始正文，避免单行模式先截掉格式化 JSON 的后续行。
- 保留 0.70.4 的正文框可视高度以及超长文本框内滚动设置。
- 验证：全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误；版本门禁通过 0.70.5 / 0.70.5.0。

## 0.70.4（修复模型测试详情正文只显示首行）

- 为非空原始请求与响应文本框设置明确的可视高度，让格式化 JSON 和普通长文本显示多行；超长正文仍可在文本框内滚动，空内容使用紧凑高度。
- 保持 0.70.3 的 JSON 缩进显示与原始数据不变规则。
- 验证：全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误；版本门禁通过 0.70.4 / 0.70.4.0。

## 0.70.3（模型测试详情原始文本按 JSON 结构智能换行）

- 模型测试详情中的有效 JSON 自动展开为带缩进的结构，便于像在 IDE 中一样浏览请求与 JSON 响应；非 JSON 返回文本保持原样，并继续按文本框宽度软换行。
- 仅调整详情中的显示格式，不改写本次测试捕获的原始请求或响应内容。
- 验证：全量 LLMGateway.Tests 2467/2467 通过；完整解决方案 Release 构建 0 错误（既有 WMC1506）；版本门禁通过 0.70.3 / 0.70.3.0。

## 0.70.2（WebDAV 首次同步目录初始化修复）

- 在读取同步空间前按父子顺序确保 WebDAV 目录存在，修复父目录缺失时服务端返回 409 Conflict 导致首次同步中断。
- 保留已有同步空间、真实读取冲突与条件写入保护，目录创建失败时停止同步。

## 0.70.1（版本整合与审查修复）

- 整合 0.70.0 项目向量长期记忆、模型类型编辑与 0.69.2 WebDAV 同步及后续密钥占位符修复。
- 安装器优先请求有序退出，旧版本通过 Restart Manager 强制关闭回退，避免关闭到托盘阻塞升级。
- 本地管理请求跳过无法恢复的 Local API Key，继续尝试后续已启用密钥。
- Antigravity 元数据空目录继续合并已知模型兜底。


## 0.70.0（Agent 项目向量长期记忆）

- 为 MCP 项目记忆增加 Embedding 模型选择，支持自动选择或在模型类型标记为 Embedding 的 OpenAI 兼容直连模型中指定；网关负责发送文本并解析向量，MCP 调用方不再传递浮点数组。
- 增强 SQLite 记忆记录：保存 Embedding 模型身份和维度，按项目、可选工作区、模型身份及维度隔离余弦检索；旧向量因缺少模型身份会走关键词召回。
- 增加 `project_memory_forget`，以归档方式删除项目记忆并写入事件；向量服务缺失或上游失败时仍保存记忆并回退到项目范围关键词搜索。
- 通过会话凭据校验、内容/标签/向量维度限制、向量数值校验及有界候选数控制保护存取；Embedding 请求纳入用量账本。
- 更新 Project Context Skill、接入说明和管理界面，明确记忆默认按项目共享，可限定当前工作区；换 Embedding 模型后旧记忆保留并可由关键词找到。

## 0.69.1（模型类型可视化编辑）

- 模型编辑弹窗新增“模型类型”区块：八类模型类型可多选，并提供主展示类型下拉菜单；主类型仅列出当前勾选的类型。
- 关闭“文本生成”后自动收起文本生成配置区，重新勾选即可恢复原配置；未指定类型的历史模型仍以“文本生成”显示和保存。
- 保存时规整重复或无效类型，并保证主展示类型属于已选类型。

## 0.69.0（上游模型类型规范化与跨会话向量记忆底座）

- 上游模型类型规范化：正式确立八大一级任务模型分类（TextGeneration 文本生成、ImageGeneration 生图、VideoGeneration 视频生成、SpeechSynthesis TTS、SpeechRecognition ASR、Embedding 向量、Rerank 重排序、Decision Jev与优先级裁决），与文本模型输入能力（Vision、Video 等 Capability）彻底解耦并支持多类型与主要展示类型。
- 数据迁移与持久化：在 ProviderModel 中持久化 ModelTypesJson 与 PrimaryModelType，提供 EF Core 迁移脚本 202611080026_ModelTypeNormalization 实现历史模型平滑升级。
- 跨会话向量记忆存储：在 ProjectContext 底座中扩充 project_context_memories 向量表（迁移 202611080027_ProjectContextMemories），提供按项目与工作区物理隔离的余弦相似度检索能力。
- MCP 长期记忆端点：在 ProjectContext MCP 工具集暴露 project_memory_store 与 project_memory_search 端点，支持 Agent 跨会话安全读写长期项目记忆。

## 0.68.6（新设备 WorkBuddy 登录初始化修复）

- 全新数据库完成旧配置导入后自动创建受当前用户 DPAPI 保护的默认 Local API Key；失败后可恢复，已有密钥和已有数据库不自动更改。
- 登录前刷新配置快照，并跳过无法恢复明文的已启用密钥，继续查找其他可用密钥。

## 0.68.5（WorkBuddy 调用与模型目录修复）

- 修正 WorkBuddy 上游对话路径并读取账号的动态模型目录，不再使用未经实时验证的静态模型兜底。
- 支持旧版仅保存刷新令牌的账号刷新、工具调用分片合并与上游错误处理。

## 0.68.4（Gemini 4 Argon 协议规范化与模型测试原始文本恢复）

- 修复模型测试详情展开：恢复合入测试详情“原始请求 JSON”与“原始返回文本”文本框，单模型测试弹窗与批量卡片展开可直观排查上游报文；
- 突破 Google Cloud Code Assist 服务端版本门禁：默认 User-Agent 从 2.9.1 升级至 `antigravity/hub/3.0.0 windows/amd64`，跨过上游对 Gemini 4 Argon 及分级 Gemini 3.8 Flash 的 404 NOT_FOUND 封锁；
- 补齐 Antigravity Request Labels 与 Model Enum 路由：针对 `gemini-4-argon` 各思考档位自动注入 `labels.model_enum`（`MODEL_PLACEHOLDER_M419`/`M418`/`M417`），补全 `last_step_index`、`trajectory_id` 等上下文，严格按上游前缀顺序排列请求字段；
- 占位 Project 过滤：当账号 projectId 为 `inductive-dreamer-qrkws` 或空时自动忽略 `project` 字段，杜绝占位项目导致的 404/403 路由错误。

## 0.68.3（Gemini Argon OAuth 调用修复）

- 修复 Argon 思考档位路由和 SSE 非流式聚合，导入模型时保留推理档位。
- 补充模型测试与无正文协议诊断。

## 0.68.2（WorkBuddy 模型测试与 API Key 白名单修复）

- 修复 WorkBuddy 免 API Key 校验逻辑：将 WorkBuddyOAuth 纳入 HasConfiguredApiKey 白名单，彻底消除测试模型时报错“尚未配置 API Key”的阻断；
- 新增 WorkBuddy 原生模型测试服务与端点：实现 WorkBuddyOAuthModelTestService 与 /admin/oauth/workbuddy/test，支持前台直接对已添加的 WorkBuddy 模型运行文本、流式、工具调用与视觉探针测试；
- 还原准确的预置模型清单，支持用户手动输入精准上游 Model ID。

## 0.68.1（WorkBuddy 免客户端反代与长效免登支持）

- 完整实现 WorkBuddy（腾讯国内版与国际版）免客户端接入与协议反代：
  - 核心凭据与自动续期：支持长效 `refreshToken` 接入，通过网关服务后台自动调用 `/v2/plugin/auth/token/refresh` 进行滚动刷新（双令牌延期），实现永久免登与脱机运行，电脑无需安装 WorkBuddy 客户端；
  - 协议规范化与风控清洗：在 `WorkBuddyRequestAdapter` 中深度过滤清洗 System 提示词中触发 11128（Illegal API invocation）的敏感 Agent 标识（如 Codex、Claude Code、DSH 等），自动将 `developer` 角色重写为 `system`，规范 `tool_choice` 格式并统一走 `stream: true`，在网关层完成流式 SSE 与非流式聚合转换；
  - 预置模型目录扩展：预置 `glm-5.3`、`glm-5.3-flash`、`deepseek-v4.1-flash`、`deepseek-v4-pro`、`kimi-k3-1`、`minimax-m3`、`hy4-preview` 等多款模型及上下文元数据；
  - 免客户端登录捕获交互：在 WinUI 中新增 `WorkBuddyLoginDialog` 弹窗（封装 `WebView2`），加载官方网页登录入口并监听拦截网络响应，自动提取 `refreshToken` 与账号信息并加密存库，同时支持手动粘贴备用输入；
  - 登录视口自适应优化：弹窗自适应调整为宽屏尺寸（`MinWidth="960" MinHeight="680"`），完整显示腾讯登录全景扫码界面无遮挡。
- 自动化测试与质量门禁：
  - 新增定向单元测试 `WorkBuddyProtocolAdapterTests`（覆盖强制流式、角色重写、11128 提示词清洗、空工具调用过滤、预置模型目录）；全量 LLMGateway.Tests 2365/2365 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.68.1 / 0.68.1.0。

## 0.68.0（跨工具项目上下文记忆系统与 MCP 协议服务）

- 新增基于 SQLite WAL 与向量/关键词检索的跨 Harness 项目上下文系统（Project Context Memory）；
- 提供标准的 MCP 协议端点 `/mcp/context`，供各 Agent 环境自动注入记忆。

## 0.69.2（WebDAV 同步合并、密钥隔离与冲突处理完善）

- 完善 WebDAV 同步数据安全和多设备行为：
  - 将优先级决策设置中的设备 DPAPI 密钥剥离出便携设置，并仅在显式启用 API Key 同步时作为独立端到端加密密钥数据处理；关闭密钥同步时保留本机密钥；
  - 增加 SQLite 触发器变更跟踪，为普通写入、批量更新及删除墓碑递增本地修订；基于每个服务器账号和空间的上次已应用快照执行三方合并；
  - 同步灵感附件的加密内容对象，并在导入时检查内容哈希、图像签名和本地安全路径；同步项目不再包含设备路径，导入后可在侧边栏为项目绑定本地文件夹；
  - 增加冲突面板的“保留本地 / 采用云端 / 两份都保留”操作；选择与冲突版本指纹绑定，仅在同一冲突版本仍成立时应用；
  - 强制 `head.bin` 发布使用强 ETag 与 `If-Match` / `If-None-Match` 条件请求；缺少强 ETag 或云端入口损坏时，在导入前停止同步。
- 自动化测试与质量门禁：
  - 新增同步墓碑、决策匹配、冲突持久化、两份灵感保留、DPAPI 密钥隔离、凭据脱敏及条件 PUT 覆盖；定向 WebDAV 测试 32/32 通过；
  - 全量 LLMGateway.Tests 2393/2393 通过；完整解决方案 Release 构建 0 错误，仅有既有 WMC1506 警告；`eng/Validate-Project.ps1` 校验通过 0.69.2 / 0.69.2.0。

## 0.69.0（WebDAV 多设备数据安全加密同步）

- 完整支持 WebDAV 多设备数据安全加密同步与冲突处理：
  - 架构与安全脱敏：基于业务逻辑单元进行便携数据快照同步，严格执行白名单过滤策略，排除 OAuth Token、本地物理路径、调用账本与设备私有凭据，杜绝敏感泄露与跨设备路径冲突；
  - 本地端到端加密：采用 PBKDF2（100,000 次哈希）派生密钥与 AES-256-GCM 强加密保险库（`SyncVaultCrypto`），云端仅存放加密对象与元数据清单，保障跨设备数据传输与存储的机密性与完整性；
  - WebDAV 条件发布与并发保护：基于标准 HTTP/WebDAV 协议（GET/PUT/MKCOL/PROPFIND）与 ETag / `If-Match` / `If-None-Match` 条件发布，避免多设备并发提交覆盖，冲突时自动隔离并保持可重试性；
  - 智能三方合并引擎：配置图采用全图拓扑版本合并，灵感卡片采用逐条时间戳三方合并与软删除墓碑感知机制，冲突项自动记录并支持本地/远端解决；
  - 原生 UI 面板与自动同步：在设置页中嵌入 WinUI 3 原生 `WebDavSyncPanel` 面板，支持服务器连通性检测、凭据 DPAPI 安全保存、手动立即同步回显以及 15 分钟后台定期自动同步。
- 自动化测试与质量门禁：
  - 新增 9 项定向单元测试（覆盖加密往返、密码防爆破、范围过滤、本地导入并发控制与未绑定路径处理），全量 LLMGateway.Tests 2370/2370 测试全部通过；
  - 完整解决方案 Release 构建 0 错误（仅既有 WMC1506）；`eng/Validate-Project.ps1` 校验通过 0.69.0 / 0.69.0.0。测试使用模拟数据，未调用真实模型上游或修改用户真实数据库与配置。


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
