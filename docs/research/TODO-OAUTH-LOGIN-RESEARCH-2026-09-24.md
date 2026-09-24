# Microsoft To Do 登录方式调研

日期：2026-09-24
范围：Microsoft To Do / Microsoft Graph delegated OAuth；对照本项目现有 WinUI 3 登录实现。
结论性质：官方文档研究与静态代码检查；未创建 Entra 应用注册、未做真实账号同意或 WAM 桌面运行验收。

## 结论

可以把登录体验改成类似 OpenAI OAuth 的一键入口。项目目前已经实现了“点击登录 → 系统浏览器完成微软登录 → 本地回调自动接收授权码 → 保存 refresh token”的授权码 + PKCE 流程。当前最明显的摩擦不是 OAuth 流程，而是要求每个用户自行创建 Microsoft Entra 应用并填写自己的 Client ID。

后续应由项目维护者注册并维护一个面向个人 Microsoft 账号及组织账号的公共客户端应用，将 **Application (client) ID** 内置为公开配置。Client ID 是公共客户端标识，不是密钥；不能把 client secret 放进桌面应用。用户首次授权时仍须在微软页面同意 To Do 委派权限；组织租户策略可能要求管理员批准。

推荐保留现有系统浏览器 + PKCE + localhost 回调作为默认方案；把“自定义 Client ID”收进高级设置，仅供开发、自建应用或故障排查。WAM 原生账户代理可作为第二阶段评估的可选体验，不应替代当前方案作为第一步。

## 本项目现状

- `src/LLMGateway.Infrastructure/ToDo/MicrosoftToDoOAuthClient.cs` 使用授权码 + PKCE，启动系统默认浏览器，并通过本机 localhost 回调收取授权码后换取令牌。
- 请求的委派范围包括 `Tasks.ReadWrite`、`User.Read` 和 `offline_access`；refresh token 由 App 服务使用 DPAPI 保护后持久化。
- `src/LLMGateway.App/MicrosoftToDoAccountService.cs` 从设置中读取 Client ID；设置页登录操作在该值为空时直接阻止并要求用户填入自己的 Entra 公共客户端 Client ID。
- 因而，将一个经项目方配置的 Client ID 作为默认值即可显著减少用户步骤；OAuth 回调和令牌存储机制不需要推倒重做。建议另行确认 `User.Read` 是否仍被实际功能使用，若没有则考虑移除，保持最小权限。

## 可选登录方式比较

| 方式 | 用户步骤 / 体验 | 适用性与代价 | 建议 |
|---|---|---|---|
| 系统浏览器 + Authorization Code + PKCE | 点击后在微软网页登录，完成后自动回到应用 | 当前已经实现；支持标准浏览器登录/MFA，继续使用 Graph 委派权限；仍需应用方提供有效 Client ID 和正确注册回调 | **默认保留并简化配置** |
| Device Code | 应用显示短码，用户还要打开页面并输入短码 | 公共客户端可用；适合无浏览器回调、CLI 或输入受限设备，不比当前交互更省事 | 仅作回调失败的备用入口 |
| WAM（Windows Web Account Manager）/ MSAL Broker | 可调用 Windows 账户代理及账户选择器，在已有 Windows 登录上下文时体验更原生 | 需集成 MSAL.NET 与 Broker 包、窗口 HWND 父句柄和合适的应用注册；首次或新增权限仍要同意。当前项目是 WinUI 3 unpackaged，必须单独做兼容性 PoC | 第二阶段可选增强，不作为简化登录的前置条件 |
| 用户名/密码（ROPC） | 看似可在应用内直接填写密码 | 不安全且官方不推荐；不支持个人 Microsoft 账号，无法满足 MFA 等现代身份验证要求 | **不要实现** |
| 应用内嵌 WebView / 复用浏览器 Cookie | 表面上减少窗口切换 | 不应收集或复用微软密码/Cookie；容易破坏 MFA、单点登录和浏览器安全边界 | **不要实现** |

## 推荐的后续方案

### 第一阶段：消除每个用户填写 Client ID

1. 项目方在 Microsoft Entra 注册一个公共客户端应用，受众设为组织目录 + 个人 Microsoft 账号（`AzureADandPersonalMicrosoftAccount`）。
2. 配置 Mobile and desktop applications 平台及本项目实际使用的 localhost redirect URI；本地监听可继续选择空闲端口，但回调路径必须与注册及授权请求精确一致。根据当前代码路径注册 `/oauth/callback/`；微软对 localhost 回环 URI 的端口匹配有专门规则，路径仍需核对大小写和尾斜杠。
3. 仅申请所需的委派权限：`Tasks.ReadWrite` 与 `offline_access`；如果保留账号资料展示再申请 `User.Read`。不创建或嵌入 client secret。
4. 将项目方 Client ID 作为应用默认值，默认设置页只显示“连接 Microsoft To Do”按钮；把自定义 Client ID 移至折叠的高级选项，并允许覆盖默认值。
5. 登录成功后保留当前 refresh token 的 DPAPI 加密存储和到期刷新逻辑；退出登录时清除本地令牌。
6. 先用个人 Microsoft 账号和一个组织账号分别验证授权、回调、重启后的令牌刷新、任务列表读写和撤销登录；在完成这些验收前，不宣称所有组织租户都能无管理员介入。
7. 面向外部组织租户发布时，评估完成 Publisher Verification，提升应用可识别性及跨租户同意体验。它是发布信任/同意体验事项，不应表述为所有账户登录的绝对前置条件；租户管理员策略仍可要求管理员批准。

### 第二阶段：评估 WAM 原生登录

只有在一键浏览器默认方案交付后，才评估 MSAL + WAM：为现有 unpackaged WinUI 3 主窗口接入正确 HWND、确认公共客户端注册与 broker redirect 配置，并分别验证个人 Microsoft 账号、组织账号、MFA、无已登录 Windows 账户和非 Entra 加入设备。若 WAM 覆盖面或稳定性不佳，保留系统浏览器为回退方式。

## 官方资料

- [Microsoft Graph To Do API 概览](https://learn.microsoft.com/en-us/graph/api/resources/todo-overview?view=graph-rest-1.0)：To Do Graph API 资源及调用方式。
- [Microsoft Graph 权限参考](https://learn.microsoft.com/en-us/graph/permissions-reference)：`Tasks.ReadWrite` 委派权限语义、个人账号支持情况及管理员同意标志。
- [桌面应用的身份验证配置](https://learn.microsoft.com/en-us/entra/identity-platform/scenario-desktop-app-configuration)：桌面客户端注册与平台配置。
- [MSAL.NET 系统浏览器认证](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/using-web-browsers)：桌面公共客户端的系统浏览器、localhost 与 PKCE 流程。
- [重定向 URI 的最佳实践与限制](https://learn.microsoft.com/en-us/entra/identity-platform/reply-url)：localhost 回环 URI 的端口与路径匹配规则。
- [MSAL.NET WAM](https://learn.microsoft.com/en-us/entra/msal/dotnet/acquiring-tokens/desktop-mobile/wam)：WAM 账户代理、MSAL Broker 集成及账户选择器行为。
- [MSAL 身份验证流程](https://learn.microsoft.com/en-us/entra/identity-platform/msal-authentication-flows)：授权码、设备码和不建议使用的 ROPC 流程。
- [公共与机密客户端应用](https://learn.microsoft.com/en-us/entra/identity-platform/msal-client-applications)：公共客户端不能安全保管应用密钥，client ID 可作为应用标识公开分发。
- [支持的账户类型](https://learn.microsoft.com/en-us/entra/identity-platform/supported-accounts-validation)：组织账户与个人 Microsoft 账户的受众配置。
- [Publisher Verification 概览](https://learn.microsoft.com/en-us/entra/identity-platform/publisher-verification-overview) 及 [同意类型开发指南](https://learn.microsoft.com/en-us/entra/identity-platform/consent-types-developer)：多租户应用发布者验证与用户/管理员同意行为。

## 调研范围与未验证事项

- 检索与深读范围：Microsoft Learn 中 Graph To Do 权限、Entra 桌面公共客户端、localhost redirect、PKCE、WAM、设备码、ROPC、支持账户受众、Publisher Verification 与 consent 文档；并静态检查了本仓库 To Do OAuth 客户端、账号服务及设置页。
- 没有可用的 Bilibili 搜索工具，本次未覆盖视频资料；结论优先依据微软官方一手文档。
- 未访问项目方 Entra 租户，故尚不能提供实际 Client ID，也未验证注册、发布者验证、MSA/组织账号同意或租户管理员策略。
- 官方资料证明 WAM 是 MSAL.NET 的桌面集成路径，但本次没有在本项目的 unpackaged WinUI 3 发行形态上编译或运行 PoC。
