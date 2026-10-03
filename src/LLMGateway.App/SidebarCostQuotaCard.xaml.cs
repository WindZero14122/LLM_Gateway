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
        ApplyWindow(null, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText, DateTimeOffset.UtcNow);
        ApplyWindow(null, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText, DateTimeOffset.UtcNow);
        ActualThemeChanged += (_, _) =>
        {
            // QuotaRing resolves its brushes when updated, so redraw on a theme switch.
            if (_snapshot is { } snapshot)
            {
                ApplyWindow(snapshot.Primary, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText, DateTimeOffset.UtcNow);
                ApplyWindow(snapshot.Secondary, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText, DateTimeOffset.UtcNow);
            }
            else
            {
                ApplyWindow(null, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText, DateTimeOffset.UtcNow);
                ApplyWindow(null, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText, DateTimeOffset.UtcNow);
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

    internal void ApplySnapshot(CodexOAuthUsageSnapshot snapshot, DateTimeOffset now)
    {
        _snapshot = snapshot;
        ApplyWindow(snapshot.Primary, PrimaryRing, PrimaryUsedText, PrimaryRemainingText, PrimaryResetText, now);
        ApplyWindow(snapshot.Secondary, SecondaryRing, SecondaryUsedText, SecondaryRemainingText, SecondaryResetText, now);
        var creditsText = snapshot.Credits is { } credits
            ? ProviderQuotaText.Credits(credits.Unlimited, credits.HasCredits, credits.Balance)
            : null;
        AccountInfoText.Text = ProviderQuotaText.AccountInfo(snapshot.PlanType, null, creditsText);
        AccountInfoText.Visibility = string.IsNullOrWhiteSpace(AccountInfoText.Text)
            ? Visibility.Collapsed : Visibility.Visible;
        UpdatedText.Text = "更新时间 " + snapshot.FetchedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    }

    internal void UpdateCountdowns(DateTimeOffset now)
    {
        if (_snapshot is not { } snapshot) return;
        PrimaryResetText.Text = FormatReset(snapshot.Primary?.ResetsAtUtc, now);
        SecondaryResetText.Text = FormatReset(snapshot.Secondary?.ResetsAtUtc, now);
    }

    internal void ShowRefreshFailure(DateTimeOffset attemptedAt)
    {
        var recent = _snapshot is { } snapshot
            ? "；保留 " + snapshot.FetchedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture) + " 的额度"
            : string.Empty;
        UpdatedText.Text = "本次刷新 " + attemptedAt.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) + " 未完成" + recent;
    }

    private static void ApplyWindow(CodexOAuthUsageWindow? window, QuotaRing ring,
        TextBlock usedText, TextBlock remainingText, TextBlock resetText, DateTimeOffset now)
    {
        var used = window?.UsedPercent;
        var remaining = window?.RemainingPercent;
        ring.Update(ProviderQuotaUsageCalculator.GetRemainingSweepFraction(used, 100m),
            ProviderQuotaUsageCalculator.GetRemainingRingState(used, 100m),
            remaining is { } value ? ProviderQuotaText.Percent(value) : "—");
        usedText.Text = "已用 " + (used is { } usedValue ? ProviderQuotaText.Percent(usedValue) : "—");
        remainingText.Text = "剩余 " + (remaining is { } remainingValue ? ProviderQuotaText.Percent(remainingValue) : "—");
        resetText.Text = FormatReset(window?.ResetsAtUtc, now);
    }

    private static string FormatReset(DateTimeOffset? resetAt, DateTimeOffset now)
        => resetAt is { } reset ? ProviderQuotaText.ResetCountdown(reset, now) : "重置时间 —";
}
