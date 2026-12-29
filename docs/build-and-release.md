# LLM Gateway 构建、版本与发布

本文记录 LLM Gateway 的工具链、构建与测试命令、版本来源、安装器规则、产物保留和 GitHub Release 流程。它是发布操作的唯一操作手册。

项目架构与行为边界见 `docs/project-architecture.md`；通用开发、测试和 Git 规范见根目录 `AGENTS.md`；用户能力说明见 `README.md`。

## 工具链

- 需要 .NET SDK `10.0.302`，版本与 roll-forward 由根目录 `global.json` 固定。
- Windows 构建使用 PowerShell；安装包使用仓库内的 Inno Setup 脚本和简体中文语言文件。
- 所有命令默认在仓库根目录执行。

## 构建与测试

GitHub Actions 的 Windows 检查在 PR 和开发分支推送时运行 Release 构建、测试和版本门禁，不运行安装器、不发布资产。是否将其设置为合并必需检查由仓库管理员在分支规则中配置。

常用完整验证（Windows x64；双架构安装器使用下文的专用构建脚本）：

```powershell
$env:MSBUILDDISABLENODEREUSE = '1'
$env:DOTNET_CLI_USE_MSBUILD_SERVER = '0'
dotnet restore LLMGateway.slnx -r win-x64 -p:Configuration=Release -p:EnableMsixTooling=false
dotnet build LLMGateway.slnx -c Release -p:EnableMsixTooling=false --no-restore --no-incremental -m:1 -nodeReuse:false
dotnet test tests/LLMGateway.Tests -c Release --no-build --no-restore -m:1
pwsh -File eng/Validate-Project.ps1
```

验证要求：

- 先运行最接近改动的定向测试，再按风险扩大至全量 Release 测试。协议、路由、回放、账本、迁移、认证和共享 UI 变化通常需要全量。
- 项目记忆页面的 WinUI 回归运行 `pwsh -NoProfile -File eng/Validate-ProjectMemoryUi.ps1`。该脚本构建隔离 WinUI 宿主，以独立 fixture 数据库覆盖空库和已有记忆状态，并在 `artifacts/` 保存报告与截图；UI 规则断言不替代实际主窗口宿主 smoke。
- 受限沙箱可能无法完成 MSBuild 节点通信、PRI 临时文件移动、回环监听或 VSTest testhost 连接。此时在允许的宿主环境重跑同一命令，并明确区分环境阻塞与源码回归。
- 全量测试失败必须与当前 `HEAD` 基线逐项比对失败清单；不能只看通过总数。既有警告要列出并说明来源，新警告/新错误不得混作既有问题。
- 新增/修改协议行为至少覆盖请求实际发送内容、错误码与 status、usage/attempt、回放或 cache 参数、成功/失败终态，以及不应泄漏的凭据/正文。UI 规则测试不能替代真实 WinUI smoke，smoke 也不能替代安装版和真实客户端验收。
- 应用内更新安装门禁使用 `pwsh -File eng/Smoke-InAppUpdateInstaller.ps1`，仅运行自定义 AppId 的临时安装器夹具，验证等待指定进程、占用拒绝及可重试；不会覆盖已安装应用。
- 启动冒烟使用隔离数据目录和独立端口：`GET /` 返回当前源码版本，未授权 `/v1/models` 与 `/mcp` 返回 401，授权 `/v1/models` 可用；不得用开发探针直接访问正在运行的 8317/3080，除非用户明确进行现场验收。
- 发布计划应区分“单元/集成测试通过”“Release build 成功”“版本门禁通过”“双架构安装器通过”“安装器实际运行/安装”“真实 Codex 或上游端到端通过”。最终必须诚实列出哪些层已证明、哪些未验证。

## 构建脚本与实现陷阱

- 不要删除 App publish 的 WinUI XAML/PRI 复制目标，`PublishTrimmed` 必须保持 `false`，self-contained 运行时库修正目标必须保留。这些目标避免未打包 WinUI 的 `0xc000027b` 启动崩溃和错误 .NET 运行时覆盖。
- 安装包附带原版 MiSans 可变字体 `Assets/Fonts/MiSansVF.ttf`（字体族 `MiSans VF`）和 `ThirdPartyNotices/MiSans-LICENSE.pdf`。字体来自[小米官方合集](https://hyperos.mi.com/font-download/MiSans_Global_ALL.zip)中的 `MiSans.zip` → `MiSans/MiSans VF.ttf`，未修改、未注册为 Windows 系统字体。两项内容均须通过安装器资源门禁。
- 正式发布不使用 `bin/Release` 下的 framework-dependent apphost，也不把 loose publish 目录当交付物。`eng/Build-Installer.ps1` 负责 self-contained staging、版本、XBF/PRI、运行时、资源和 PE 架构门禁；`eng/Publish-App.ps1` 只是兼容入口。
- `eng/Build-Installer.ps1` 默认构建共享运行库的离线 Fluent 单 EXE，不自动运行或安装。输出仍为 `Release/LLMGateway-Setup-<version>-<arch>.exe`；`-Output` 只接受仓库 `Release/` 下的 `.exe`。仅排障可显式用 `-LegacyInno`，默认生成带 `-LegacyInno` 后缀的文件，不用于发布。`artifacts/installer-staging` 是可再生临时区，不能在仍有构建/测试或证据需要时清空。
- 发布路径、staging 路径和 Recycle/清理目标必须拒绝重解析点并验证位于预期根目录。脚本在 `finally` 重新解析精确 stage 路径后只删本次唯一目录。
- 不要移除现有无代理配置。后台/沙箱环境的继承代理可能改写本地或官方上游请求；只对明确需要用户代理或代理兼容的 client 使用 `UseProxy=true`，修改网络策略时说明覆盖范围。
- HTTP 客户端使用有界响应、明确 Timeout/截止时间和取消令牌；重试只在幂等或有明确安全证据的阶段。收到响应头或已向客户端交付后，不重放整个请求。

## 版本

- 版本源是根目录 `Directory.Build.props` 中的 `ProductVersion` 和 `ProductVersionFourPart`。
- App manifest 和发布元数据必须与版本源同步，`eng/Validate-Project.ps1` 必须通过。
- App 生产依赖使用 Windows App SDK 组件包，当前由版本门禁固定为 `Microsoft.WindowsAppSDK.WinUI 2.3.0`、`Foundation 2.3.5`、`InteractiveExperiences 2.1.3`、`Runtime 2.3.1`；不得改回完整 metapackage 或直接引入未使用的组件包，调整前先核对 `eng/Validate-Project.ps1`。
- 小修复递增补丁版本；跨模块功能、协议或架构变更递增次版本。
- 纯文档、开发规则维护和构建脚本调整不构成产品版本更新；除非仓库已有明确版本规则要求。
- 源码版本更新不等于已发布、已安装或已验收。安装实例和线上运行实例分别记录。

## 安装器

- 所有安装包适配简体中文，固定复用仓库内 `installer/ChineseSimplified.isl` 及 MIT 许可证/来源文件；更新语言文件时同步保留 `ChineseSimplified.LICENSE.txt` 和 `ChineseSimplified.SOURCE.md` 的 attribution。
- 安装器保持稳定 AppId，使后续版本可原地更新现有安装；默认按当前用户安装到用户可选的目录，注册 Windows 卸载项。不要为了测试或“更干净”任意更换 AppId。
- 双击默认打开 WinUI 3，安装时直接显示 Inno 回传的文件部署进度，成功以 Inno 退出码为准。Fluent 完成页默认勾选「启动 LLM Gateway」，点击「完成」才会从实际安装目录启动。带参数的调用转发给 Inno 并返回相同退出码，旧客户端的 `/SILENT`、`/DIR`、`/UPDATEPID`、`/UPDATESTART` 不变。静默安装不启动 Gateway；旧版 Inno 排障界面仍保留原启动复选框及 `nowait postinstall skipifsilent`。
- 单 EXE 使用系统 `tar.exe` 离线解包，前端与应用路径分开，仅对同路径且 SHA-256 相同的文件做硬链接去重。运行需要 Windows 11 系统组件和支持硬链接的临时盘（通常为 NTFS）。版本、资源、原生架构及产物 SHA-256 仍须核验，不设置体积门槛。

## 产物与清理

- 正式交付使用原生 self-contained x64 与 ARM64 安装器，命名 `Release/LLMGateway-Setup-<version>-<arch>.exe`。ARM64 必须是原生 ARM64 二进制，不能以 x64 模拟结果替代。
- 两个架构都必须通过版本、自包含运行时、XBF/PRI、资源和 PE 架构门禁。
- `Release/`、`artifacts/`、`bin/`、`obj/`、`publish/`、`.worktrees/`、`work-temp/`、`.dsh-collab/`、隔离目录和用户运行数据不提交。`Release/` 本地产物不是 Git 历史的一部分。
- 可再生的安装器与发布压缩包最多保留当前版本和上一版本，且必须按完整版本/架构组理解，不是按任意单文件计数。当前版本已验证、提交、推送并确认新产物存在后才清理更早版本；优先使用 `eng/Prune-Installers.ps1` 预览，再在确认对应远端 commit 后用 `-Apply`。
- 候选安装器、验证证据、TRX、测试数据库、未完成 worktree 和仍有真实未提交修改的目录不属于过期产物。清理前验证精确绝对路径、大小、版本、归属和 Git 状态；不确定时保留并报告。
- 本地删除不应跨 shell 组合路径枚举与删除。使用 PowerShell 原生 `Remove-Item` / `Move-Item` 或脚本已有安全实现；递归移动/删除前验证解析后的目标仍在预期根内。

## GitHub Release

- 产品发布必须在 GitHub 仓库 `WindZero14122/LLM_Gateway` 创建或更新对应版本的公开 Release；旧地址 `WindZero14122/llm-gateway` 会重定向到同一仓库。
- 上传 x64 与 arm64 全部安装器和更新说明，并核对 tag target、资产文件名、大小、SHA-256 和页面可访问性。
- Release 说明包含主要变更、兼容性、验证层级和已知限制。
- 不再上传安装器到 OpenList。GitHub Release 失败时保留本地产物，报告草稿/标签/已上传资产的实际状态和阻塞原因，不把“已创建标签”或“曾上传部分资产”当作发布完成。
- 不把构建成功、安装器生成、标签创建或部分资产上传等同于安装后验收。真实安装、启动和客户端端到端结果必须单独说明。

## 交付检查

- 工作区和暂存区只包含当前任务文件，没有密钥、用户数据、生成产物或无关格式改动。
- 本地 HEAD、upstream 和远端 SHA 一致。
- 定向/全量测试、Release build、版本门禁、安装器门禁和适用的启动冒烟结果均已记录。
- 发布未完成或验证失败时保留本地产物，报告实际状态，不以半成品结束。

## PR installed-app startup gate

For a PR to main that changes application sources, installer or packaging inputs,
or the installer-candidate workflow, wait for **Windows EXE Installer Candidate /
x64 (clean)** to pass on that PR before merging. This job installs the real EXE
on a disposable GitHub Windows runner, checks the running app's own loopback
health endpoint and synthetic install-local database, then tests graceful exit
through the installer. The JSON summary starts at the native app launch/exit
smoke and retains only phase, commit, architecture, readiness and observed exit
code; it does not export application or user data. Earlier build/setup failures
retain their normal failing Actions status and logs, without a startup summary.

A missing check is acceptable only when the PR has no matching changes. For a
relevant PR from a trusted branch in this same repository, a maintainer may
explicitly dispatch the installer-candidate workflow after reviewing the
workflow at the exact candidate head and rechecking that the branch points to
it. Require the resulting native checks to pass at that same commit before
merging. Never copy or rehost an untrusted contribution into a trusted branch
for dispatch. If a fork's ordinary restricted PR check is missing, hold the
merge until that restricted check runs and passes.

PR tests never publish anything or replace the three-job main/release installer
verification or, where applicable, the exact-tree strict Frosted blur acceptance.
