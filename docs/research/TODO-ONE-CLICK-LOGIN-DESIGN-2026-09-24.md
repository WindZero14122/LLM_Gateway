# Microsoft To Do 一键网页登录设计方案

日期：2026-09-24
状态：基础设施与 UI 已实施；项目方 Client ID 尚未注册/配置，默认免填写登录与真实 OAuth 尚未验收。代码回归 5/5，Release 全量编译成功。
依据：[登录方式调研](TODO-OAUTH-LOGIN-RESEARCH-2026-09-24.md)及本仓库当前 To Do 代码。

## 目标与决策

在主窗口“设置 → Microsoft To Do”提供“连接 Microsoft To Do”主按钮。点击后由系统浏览器打开 Microsoft 登录页，授权完成自动回到软件，随后读取清单并选择单向导出目标。首次使用不要求用户自行注册 Entra 应用或粘贴 Client ID。

采用项目方持有的 Entra 公共客户端注册和现有 Authorization Code + PKCE + localhost 回调。自定义 Client ID 保留在折叠的“高级设置”中，供已有自建应用的用户继续使用。WAM 原生账户代理、设备代码登录分别作为后续可选增强和回调不可用时的备用方案，不阻塞本次交付。

本设计只改变 To Do 账号连接和设置界面。Graph `/me/todo/lists`、单向创建任务、灵感本地存储与其他供应商 OAuth 互不共用令牌。

## 项目方注册前置项

1. 在项目方可维护的 Microsoft Entra 租户注册公共客户端应用，受众选择“任何组织目录中的账户及个人 Microsoft 账户”。记录 Application (client) ID、应用名称、发布者/所有者及注册地址；只将 Client ID 纳入软件源码，不纳入任何 client secret。
2. 在“移动和桌面应用”平台注册与当前回调路径对应的 `http://localhost/oauth/callback/`。当前客户端在空闲端口建立 IPv4/IPv6 loopback 监听，授权和换令牌请求必须使用同一个实际 `http://localhost:<port>/oauth/callback/`；项目方要用真实账号验证该动态端口与注册项的匹配。
3. 初版保持现有委派 scopes `offline_access User.Read Tasks.ReadWrite`，避免一次交付同时变更旧自建客户端的 scope 行为；确认没有用户资料展示需求后，再单独评估移除 `User.Read`。权限仅用于登录用户自己的 Graph To Do 操作。
4. 在项目方控制的个人 Microsoft 账号与组织测试租户分别做授权验收。若面向外部组织租户公开分发，评估 Publisher Verification；组织的用户同意策略仍可要求管理员批准。
5. 只有实际 Client ID、回调注册和账号验收都完成，才向安装器交付“一键登录”默认体验。未配置项目方 Client ID 的开发构建应显示明确的配置状态，不应打开必然失败的授权页。

## 交互与状态

设置卡片默认展示连接状态、主按钮、导出目标清单以及“刷新清单”/“断开连接”；不展示 Client ID 输入框或 Entra 注册说明。高级设置可展开“使用自己的 Entra 应用”，填写自定义 Client ID 并发起登录；显示“当前连接：项目应用/自定义应用”，避免误以为更改输入框会立刻切换已有账号。

| 状态 | 页面行为 |
| --- | --- |
| 未连接 | 已配置项目 Client ID 时“连接 Microsoft To Do”可用；未配置时提示构建配置缺失并提供自定义应用入口；清单选择与刷新不可用 |
| 浏览器授权中 | 显示等待和取消，防止重复启动；现有连接与导出保持可用 |
| 授权成功、获取清单中 | 安全提交新凭据，清空旧清单选择，再读取新账号清单 |
| 已连接 | 显示连接方式与清单；仍保留“重新连接”和“断开连接” |
| 授权取消/超时/拒绝/管理员审批 | 给出可行动的错误提示；原账号与清单不变 |
| 授权成功但 Graph 读取失败 | 显示“账号已连接，清单尚未读取”；允许刷新，不报告为登录失败 |
| 本机回调无法监听 | 显示端口/回环错误与重试入口；设备代码登录作为后续备用项评估 |

用户流程：

```text
点击连接 → 打开系统浏览器 → 微软账号登录与同意 → localhost 回调
         → 校验 state/PKCE 并换令牌 → 保存受保护的凭据
         → 获取 To Do 清单 → 选择导出目标
```

不要把“获取清单失败”与“OAuth 登录失败”合成一个状态；当前 UI 在登录成功后立即刷新清单，异常时会混报。断开连接只清除本机令牌与清单选择，并明确说明不会自动撤销微软端授权。

## 凭据与升级兼容

现有设置键：`MicrosoftToDo.ClientId`、`MicrosoftToDo.ProtectedRefreshToken`、`MicrosoftToDo.ListId`。保留它们作为**当前已连接凭据**的 Client ID、DPAPI refresh token 和清单 ID。增加独立的可选键 `MicrosoftToDo.CustomClientId` 作为下一次登录的高级覆盖值；项目方默认 Client ID 由应用发行配置提供，不覆盖旧的 `MicrosoftToDo.ClientId`。

已有用户升级时，如果存在旧 refresh token 与旧 Client ID，继续以旧 Client ID 刷新；不要将旧令牌转给项目方 Client ID，也不要静默清除旧连接。高级设置可显示旧的自定义 Client ID；用户主动选择“用项目应用重新连接”后，才启动新授权。refresh token 与签发它的客户端绑定，因此切换客户端必须重新授权。

现有 `MicrosoftToDoAccountService.SignInAsync` 在浏览器授权之前写入 `ClientIdSetting`，且内存中可能保留旧 access token。实现时先将授权所得 token 和所选 Client ID 暂存内存；成功后在同一个受锁保护的提交过程里更新当前 Client ID、加密 refresh token、清单 ID，并清空旧 access token 缓存。建议为 app settings 增加事务性的批量更新方法，避免进程中断后出现“新 Client ID + 旧 refresh token”。授权失败或取消不修改持久数据。刷新与凭据替换使用同一互斥锁，并在更换账号时清除旧清单选择，避免把任务导出到上个账号的列表 ID。

自定义 Client ID 输入只影响**下一次**登录。未重新授权前不得以它刷新已有令牌。断开连接清除当前 Client ID、受保护令牌和清单 ID；高级自定义 Client ID 是否保留作为用户偏好由 UI 明确说明，默认可保留以便再次登录。

## 代码落点

| 模块 | 实施内容 |
| --- | --- |
| `src/LLMGateway.Infrastructure/ToDo/MicrosoftToDoOAuthClient.cs` | 保留 PKCE、state、动态 localhost 监听和系统浏览器；注册配置用当前回调路径验证。按需要将授权取消、拒绝、超时、端口占用转换为可区分的错误，不输出令牌或授权码 |
| `src/LLMGateway.Infrastructure/ToDo/MicrosoftToDoAccountService.cs` | 默认/自定义 Client ID 解析；登录成功后原子替换凭据；刷新始终读取凭据绑定的当前 Client ID；切换账号清理 access token 缓存及导出清单；成功连接与 Graph 获取失败分开返回 |
| `src/LLMGateway.App/MainPage.xaml` 与 `.xaml.cs` | 重排 To Do 设置卡片、折叠高级设置、连接状态、授权等待/取消、清单读取结果和错误文案；不再要求每个用户填写 Client ID |
| `tests/LLMGateway.Tests/` | 用可注入 OAuth/设置存储替身验证失败回滚、旧凭据升级、切换客户端后刷新使用正确 ID、切换账号清单清空、断开连接和状态展示 |
| 安装器/发行配置 | `MicrosoftToDoClientId` 可由 MSBuild 属性或安装器脚本参数注入项目方公开 Client ID；继续输出安装器而非散装应用。项目方 ID 未设置时默认入口禁用，需完成注册、构建注入与真实登录验收后才可宣称一键登录 |

预计不需要新增 EF 表迁移；新增 app setting 键与事务式更新须由仓储层实现和测试。实施时应避免在 UI 事件处理器内全量重建卡片集合。

## 交付顺序与验收门槛

1. 完成 Entra 应用注册及个人/组织测试账号授权试验，确认 Client ID、回调和 `Tasks.ReadWrite` 授权有效。
2. 修正账号服务的凭据原子提交和缓存切换，再改设置页；先覆盖旧账号升级、登录中断和多账号切换。
3. 做代码级测试及 Release 构建；用隔离数据目录和测试账号完成真实浏览器回调、重启后的刷新、Graph 列清单与单向导出，不访问用户正在运行的生产网关实例。
4. 验证两类账号、拒绝同意/组织管理员限制、回调超时、登出、重连、自定义 Client ID 路径；记录“测试通过/未验证”边界。
5. 通过验收后按项目规则将跨模块登录体验更新为下一次 minor 版本，并构建版本绑定安装器。安装器只输出到工作区，由用户手动安装；不会自动运行或覆盖现有安装。

本设计的外部依赖是项目方 Entra 应用注册与实际 Client ID；未取得它时可以完成内部重构和测试，但不能宣称默认一键登录已经可用。
