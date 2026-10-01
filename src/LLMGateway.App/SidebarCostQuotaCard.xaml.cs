using System.Globalization;
using LLMGateway.Core;
using LLMGateway.Core.Quota;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class SidebarCostQuotaCard : UserControl
{
    private CodexOAuthUsageSnapshot? _snapshot;
    internal bool HasSnapshot => _snapshot is not null;

    public SidebarCostQuotaCard()
    {
        InitializeComponent();
        ApplyWindow(null, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText);
        ApplyWindow(null, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText);
        ActualThemeChanged += (_, _) =>
        {
            // QuotaRing resolves its brushes when updated, so redraw on a theme switch.
            if (_snapshot is { } snapshot)
            {
                ApplyWindow(snapshot.Primary, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText);
                ApplyWindow(snapshot.Secondary, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText);
            }
            else
            {
                ApplyWindow(null, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText);
                ApplyWindow(null, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText);
            }
        };
    }

    internal void SetProvider(SidebarQuotaProvider provider)
    {
        ProviderTitle.Text = provider.Name;
        SupportedBody.Visibility = provider.IsAntigravity ? Visibility.Collapsed : Visibility.Visible;
        UnsupportedText.Visibility = provider.IsAntigravity ? Visibility.Visible : Visibility.Collapsed;
        if (!provider.IsAntigravity && !HasSnapshot) UpdatedText.Text = "尚未获取额度";
    }

    internal void ApplySnapshot(CodexOAuthUsageSnapshot snapshot)
    {
        _snapshot = snapshot;
        ApplyWindow(snapshot.Primary, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText);
        ApplyWindow(snapshot.Secondary, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText);
        var info = new List<string>();
        if (!string.IsNullOrWhiteSpace(snapshot.PlanType)) info.Add("方案 " + snapshot.PlanType);
        if (!string.IsNullOrWhiteSpace(snapshot.LimitId)) info.Add("额度桶 " + snapshot.LimitId);
        MetadataText.Text = string.Join(" · ", info);
        MetadataText.Visibility = info.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        UpdatedText.Text = "更新时间 " + snapshot.FetchedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    }

    internal void ShowRefreshFailure(DateTimeOffset attemptedAt)
    {
        var recent = _snapshot is { } snapshot
            ? "；保留 " + snapshot.FetchedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture) + " 的额度"
            : string.Empty;
        UpdatedText.Text = "本次刷新 " + attemptedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) + " 未完成" + recent;
    }

    private static void ApplyWindow(CodexOAuthUsageWindow? window, QuotaRing ring,
        TextBlock usedText, TextBlock remainingText, TextBlock resetText)
    {
        var used = window?.UsedPercent;
        var remaining = window?.RemainingPercent;
        ring.Update(ProviderQuotaUsageCalculator.GetRemainingSweepFraction(used, 100m),
            ProviderQuotaUsageCalculator.GetRemainingRingState(used, 100m),
            remaining is { } value ? value.ToString("0.#", CultureInfo.CurrentCulture) + "%" : "—");
        usedText.Text = "已用 " + (used is { } usedValue ? usedValue.ToString("0.#", CultureInfo.CurrentCulture) + "%" : "—");
        remainingText.Text = "剩余 " + (remaining is { } remainingValue ? remainingValue.ToString("0.#", CultureInfo.CurrentCulture) + "%" : "—");
        resetText.Text = window?.ResetsAtUtc is { } reset
            ? "重置 " + reset.ToLocalTime().ToString("MM-dd HH:mm", CultureInfo.CurrentCulture) : "重置时间 —";
    }
}
