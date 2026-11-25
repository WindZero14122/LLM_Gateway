using LLMGateway.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class SidebarCostQuotaCard : UserControl
{
    private SidebarQuotaSnapshot? _snapshot;
    private OAuthQuotaReferencePresentation? _presentation;
    private SidebarQuotaProvider? _provider;
    internal bool HasSnapshot => _snapshot is not null;

    public SidebarCostQuotaCard()
    {
        InitializeComponent();
        QuotaReference.ShowGroupDescription = false;
    }

    internal void SetProvider(SidebarQuotaProvider provider)
    {
        if (_provider?.Key != provider.Key)
        {
            _snapshot = null;
            _presentation = null;
        }
        _provider = provider;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(
            this,
            "额度卡片 " + provider.Name);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(
            this,
            "SidebarQuotaCard-" + provider.Kind);
        if (!HasSnapshot)
            QuotaReference.Apply(OAuthQuotaReferencePresentation.Empty(provider.Name, "尚未获取额度"), DateTimeOffset.UtcNow, showGroupDescription: false);
    }

    internal void ApplySnapshot(SidebarQuotaSnapshot snapshot, DateTimeOffset now)
    {
        _snapshot = snapshot;
        _presentation = snapshot switch
        {
            { Codex: { } codex } => OAuthQuotaReferencePresentation.FromCodex(_provider?.Name ?? "OpenAI", codex),
            { Antigravity: { } antigravity } => OAuthQuotaReferencePresentation.FromAntigravity(_provider?.Name ?? "Google OAuth", antigravity),
            _ => OAuthQuotaReferencePresentation.Empty(_provider?.Name ?? "额度", "尚未获取额度")
        };
        QuotaReference.Apply(_presentation, now, showGroupDescription: false);
    }

    internal void UpdateCountdowns(DateTimeOffset now)
        => QuotaReference.UpdateCountdowns(now);

    internal void ShowRefreshFailure(DateTimeOffset attemptedAt)
    {
        var title = _provider?.Name ?? "OpenAI";
        var status = "本次刷新 " + attemptedAt.ToLocalTime().ToString("HH:mm:ss") + " 未完成";
        _presentation = _presentation is { } presentation
            ? presentation with { Status = status }
            : OAuthQuotaReferencePresentation.Empty(title, status);
        QuotaReference.Apply(_presentation, attemptedAt, showGroupDescription: false);
    }
}
