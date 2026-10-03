using System.Globalization;
using LLMGateway.Core.Antigravity;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace LLMGateway.App;

public sealed partial class SidebarAntigravityQuotaCard : UserControl
{
    private readonly List<QuotaRow> _rows = new();
    private AntigravityQuotaSnapshot? _snapshot;
    private DateTimeOffset _lastNow = DateTimeOffset.UtcNow;
    private bool _suppressToggle;

    internal event Func<bool, Task>? EnabledChanged;
    internal event Func<Task>? CliPathRequested;

    public SidebarAntigravityQuotaCard()
    {
        InitializeComponent();
        EnabledToggle.Toggled += async (_, _) =>
        {
            if (_suppressToggle || EnabledChanged is not { } handler) return;
            await handler(EnabledToggle.IsOn);
        };
        PickCliPathButton.Click += async (_, _) =>
        {
            if (CliPathRequested is { } handler) await handler();
        };
        ActualThemeChanged += (_, _) =>
        {
            if (_snapshot is { } snapshot) ApplySnapshot(snapshot, _lastNow);
        };
        SetDisabled();
    }

    internal void ApplySettings(SidebarAntigravityQuotaSettings settings)
    {
        _suppressToggle = true;
        try
        {
            EnabledToggle.IsOn = settings.Enabled;
            CliPathText.Text = string.IsNullOrWhiteSpace(settings.CliPath)
                ? "自动查找 PATH 中的 agy.exe"
                : settings.CliPath;
        }
        finally
        {
            _suppressToggle = false;
        }
    }

    internal void SetDisabled()
    {
        _snapshot = null;
        _rows.Clear();
        GroupsPanel.Children.Clear();
        StatusText.Text = "未启用。启用后将调用官方 CLI 的 /usage，不读取网关 OAuth 凭据。";
        UpdatedText.Text = string.Empty;
    }

    internal void SetLoading()
    {
        _snapshot = null;
        _rows.Clear();
        GroupsPanel.Children.Clear();
        StatusText.Text = "正在读取官方 CLI usage 报告…";
        UpdatedText.Text = string.Empty;
    }

    internal void ApplySnapshot(AntigravityQuotaSnapshot snapshot, DateTimeOffset now)
    {
        _snapshot = snapshot;
        _lastNow = now;
        _rows.Clear();
        GroupsPanel.Children.Clear();

        foreach (var group in snapshot.Groups)
        {
            var groupPanel = new StackPanel { Spacing = 8 };
            groupPanel.Children.Add(new TextBlock
            {
                Text = group.DisplayName,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            });
            if (!string.IsNullOrWhiteSpace(group.Description))
            {
                groupPanel.Children.Add(new TextBlock
                {
                    Text = group.Description,
                    FontSize = 12,
                    Foreground = SecondaryBrush(),
                    TextWrapping = TextWrapping.Wrap
                });
            }

            foreach (var bucket in group.Buckets)
            {
                groupPanel.Children.Add(CreateBucketRow(bucket, now));
            }
            GroupsPanel.Children.Add(groupPanel);
        }

        var identity = snapshot.IdentityStatus == AntigravityQuotaIdentityStatus.Unverified
            ? "CLI 当前账号：身份未核实，未与网关 OAuth 账号绑定。"
            : "CLI 当前账号：已核实。";
        IdentityText.Text = string.IsNullOrWhiteSpace(snapshot.PlanType)
            ? identity
            : identity + " 方案：" + snapshot.PlanType.Trim() + "。";
        StatusText.Text = snapshot.HasKnownQuota() ? string.Empty : "CLI 未返回可用的剩余比例；额度未知。";
        UpdatedText.Text = "更新时间 " + snapshot.FetchedAtUtc.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    }

    internal void UpdateCountdowns(DateTimeOffset now)
    {
        _lastNow = now;
        foreach (var row in _rows)
        {
            row.ResetText.Text = FormatReset(row.Bucket, now);
        }
    }

    internal void ShowRefreshFailure(DateTimeOffset attemptedAt)
    {
        _snapshot = null;
        _rows.Clear();
        GroupsPanel.Children.Clear();
        StatusText.Text = "本次 CLI 刷新失败，额度未知（身份未核实，不保留旧值）。";
        UpdatedText.Text = "尝试时间 " + attemptedAt.ToLocalTime().ToString("MM-dd HH:mm:ss", CultureInfo.CurrentCulture);
    }

    private FrameworkElement CreateBucketRow(AntigravityQuotaBucket bucket, DateTimeOffset now)
    {
        var grid = new Grid { ColumnSpacing = 12 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var ring = new QuotaRing { Width = 68, Height = 68 };
        var remaining = bucket.GetRemainingPercent();
        ring.Update(bucket.GetRemainingSweepFraction() ?? 0d, bucket.GetRemainingRingState(),
            remaining is { } remainingValue ? ProviderQuotaText.Percent(remainingValue) : "—");
        grid.Children.Add(ring);

        var detail = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
        detail.Children.Add(new TextBlock
        {
            Text = bucket.DisplayName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        });
        if (!string.IsNullOrWhiteSpace(bucket.Window) &&
            !string.Equals(bucket.Window, bucket.DisplayName, StringComparison.OrdinalIgnoreCase))
        {
            detail.Children.Add(new TextBlock
            {
                Text = bucket.Window,
                FontSize = 12,
                Foreground = SecondaryBrush(),
                TextWrapping = TextWrapping.Wrap
            });
        }
        detail.Children.Add(new TextBlock
        {
            Text = "已用 " + (bucket.GetUsedPercent() is { } used ? ProviderQuotaText.Percent(used) : "—"),
            TextWrapping = TextWrapping.Wrap
        });
        detail.Children.Add(new TextBlock
        {
            Text = "剩余 " + (remaining is { } remainingText ? ProviderQuotaText.Percent(remainingText) : "—"),
            TextWrapping = TextWrapping.Wrap
        });
        var resetText = new TextBlock
        {
            Text = FormatReset(bucket, now),
            FontSize = 12,
            Foreground = SecondaryBrush(),
            TextWrapping = TextWrapping.Wrap
        };
        detail.Children.Add(resetText);
        Grid.SetColumn(detail, 1);
        grid.Children.Add(detail);
        _rows.Add(new QuotaRow(bucket, resetText));
        return grid;
    }

    private static string FormatReset(AntigravityQuotaBucket bucket, DateTimeOffset now)
    {
        if (bucket.ResetsAtUtc is { } resetAt) return ProviderQuotaText.ResetCountdown(resetAt, now);
        return string.IsNullOrWhiteSpace(bucket.ResetDescription)
            ? "重置时间 —"
            : "重置时间 " + bucket.ResetDescription.Trim();
    }

    private static Brush SecondaryBrush()
        => Application.Current?.Resources.TryGetValue("TextFillColorSecondaryBrush", out var value) == true && value is Brush brush
            ? brush
            : new SolidColorBrush(Color.FromArgb(255, 0x70, 0x70, 0x70));

    private sealed record QuotaRow(AntigravityQuotaBucket Bucket, TextBlock ResetText);
}
