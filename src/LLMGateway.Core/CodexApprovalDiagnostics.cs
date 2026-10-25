namespace LLMGateway.Core;

/// <summary>Describes local evidence without claiming an account rollout or completed review.</summary>
public static class CodexApprovalDiagnostics
{
    public static string Describe(CodexApprovalConfigurationDiagnostic configuration, bool connected,
        string? routeStatus = null, bool? hiddenModelPresent = null)
    {
        var lines = new List<string>();
        if (!configuration.InspectionSucceeded)
            lines.Add("无法安全读取本地审批配置，请检查配置冲突。");
        else if (configuration.GuardianExplicitlyDisabled)
            lines.Add("本地配置显式关闭自动审批，请在 Codex 中检查权限设置。");
        else if (configuration.ApprovalPolicy == "never")
            lines.Add("本地审批策略为 never，不会发起可交互的提权审批。");
        else if (configuration.AutomaticReviewSelected)
            lines.Add("本地配置已选择自动审批；当前会话是否采用该设置仍由 Codex 决定。");
        else
            lines.Add("请在 Codex 权限菜单中选择“帮我审批”；网关不会更改您的审批或沙箱设置。");

        if (configuration.HasProfileOverrides)
            lines.Add("检测到 profile 审批设置，请核对当前使用的配置。");
        if (!connected)
            lines.Add("连接网关并同步目录后，可检查审批模型的准备状态。");
        else
        {
            lines.Add(routeStatus switch
            {
                "Available" when hiddenModelPresent == true => "上次同步时审批路由可用，隐藏审批模型已准备；重启 Codex 读取新目录。",
                "Available" => "上次同步时审批路由可用，但本机 Codex 目录缺少原生审批模型；请核对 Codex 版本。",
                "Ambiguous" => "上次同步检测到多个 Codex OAuth 账号，无法唯一确定审批路由；请保留一个用于此次连接的可用路由后同步。",
                "ClientIdentityMismatch" => "审批账号与 Codex 登录身份不匹配，请核对登录账号后同步。",
                "AccountUnavailable" => "审批所需的 Codex OAuth 账号或凭据不可用，请重新登录后同步。",
                "NotAvailable" => "没有启用的 Codex OAuth 审批路由，请配置第一方账号后同步。",
                _ => "尚未检查审批路由，请同步模型目录。"
            });
        }
        lines.Add("账号功能和组织权限以 Codex 为准；实际审批尚未验证，需完成一次真实提权申请确认。");
        return string.Join(Environment.NewLine, lines);
    }
}
