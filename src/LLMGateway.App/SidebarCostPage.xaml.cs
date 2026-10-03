using LLMGateway.Core;
using LLMGateway.Core.Usage;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace LLMGateway.App;

public sealed partial class SidebarCostPage : Page, ISidebarPageNavigation
{
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    private readonly DispatcherTimer _quotaTimer = new() { Interval = TimeSpan.FromSeconds(60) };
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<string, SidebarCostQuotaCard> _quotaCards = new(StringComparer.Ordinal);
    private ISidebarCostDataSource? _source;
    private Func<DateTimeOffset> _now = static () => DateTimeOffset.UtcNow;
    private CancellationTokenSource? _lifetime;
    private SidebarCostSnapshot? _lastSnapshot;
    private bool _activationRequested;
    private bool _active;
    private bool _disposed;
    private long _generation;
    private long _statsBusyGeneration = -1;
    private long _quotaBusyGeneration = -1;
    private long _antigravityQuotaBusyGeneration = -1;
    private CancellationTokenSource? _antigravityQuotaRefresh;
    private Func<Task<string?>>? _pickAntigravityCliPathAsync;

    public SidebarCostPage()
    {
        InitializeComponent();
        Loaded += (_, _) => SynchronizeActivation();
        Unloaded += (_, _) => StopPolling();
        SizeChanged += (_, _) => UpdateMetricFontSize();
        _statsTimer.Tick += (_, _) => RequestStatsRefresh();
        _quotaTimer.Tick += (_, _) => { RequestQuotaRefresh(); RequestAntigravityQuotaRefresh(); };
        _clockTimer.Tick += (_, _) => UpdateClock();
        AntigravityUsageCard.EnabledChanged += OnAntigravityEnabledChangedAsync;
        AntigravityUsageCard.CliPathRequested += OnAntigravityCliPathRequestedAsync;
        ToolTipService.SetToolTip(CostCard, SidebarCostPresentation.PartialCostExplanation);
    }

    public SidebarPageLevel PageLevel => SidebarPageLevel.Primary;
    // This destination has no secondary view; the shared sidebar contract is retained.
    public event Action<SidebarPageLevel>? PageLevelChanged { add { } remove { } }
    public Task NavigateToPrimaryPageAsync() => Task.CompletedTask;

    internal void Initialize(
        ISidebarCostDataSource source,
        Func<Task<string?>>? pickAntigravityCliPathAsync = null,
        Func<DateTimeOffset>? now = null)
    {
        if (_source is not null) throw new InvalidOperationException("Cost page already initialized.");
        _source = source;
        _pickAntigravityCliPathAsync = pickAntigravityCliPathAsync;
        if (now is not null) _now = now;
        SynchronizeActivation();
    }

    /// <summary>The owning window supplies visibility including tray hiding/minimization.</summary>
    internal void SetActive(bool active)
    {
        _activationRequested = active;
        SynchronizeActivation();
    }

    internal void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        _activationRequested = false;
        StopPolling();
        if (_source is IDisposable disposable) disposable.Dispose();
    }

    private void SynchronizeActivation()
    {
        var shouldPoll = !_disposed && _activationRequested && IsLoaded && Visibility == Visibility.Visible && _source is not null;
        if (!shouldPoll) { StopPolling(); return; }
        if (_active) return;
        _active = true;
        _generation++;
        _lifetime = new CancellationTokenSource();
        UpdateClock();
        _statsTimer.Start();
        _quotaTimer.Start();
        _clockTimer.Start();
        RequestStatsRefresh();
        RequestQuotaRefresh();
        RequestAntigravityQuotaRefresh();
    }

    private void StopPolling()
    {
        _statsTimer.Stop();
        _quotaTimer.Stop();
        _clockTimer.Stop();
        if (!_active && _lifetime is null) return;
        _active = false;
        _generation++;
        var lifetime = _lifetime;
        _lifetime = null;
        _antigravityQuotaRefresh?.Cancel();
        lifetime?.Cancel();
        lifetime?.Dispose();
    }

    private bool IsCurrent(long generation, CancellationToken token)
        => _active && !_disposed && _generation == generation && !token.IsCancellationRequested;

    private void RequestStatsRefresh()
    {
        if (!_active || _source is null || _lifetime is null || _statsBusyGeneration == _generation) return;
        _ = RefreshStatsAsync(_generation, _lifetime.Token);
    }

    private async Task RefreshStatsAsync(long generation, CancellationToken token)
    {
        _statsBusyGeneration = generation;
        try
        {
            var snapshot = await _source!.ReadStatsAsync(_now(), token);
            if (!IsCurrent(generation, token)) return;
            ApplySnapshot(snapshot);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            if (!IsCurrent(generation, token)) return;
            StatsStatusText.Text = _lastSnapshot is null ? "统计暂不可用" : "统计暂未刷新，保留上次数据";
            StatsStatusText.Visibility = Visibility.Visible;
        }
        finally
        {
            if (_statsBusyGeneration == generation) _statsBusyGeneration = -1;
        }
    }

    private void ApplySnapshot(SidebarCostSnapshot snapshot)
    {
        var metrics = SidebarCostPresentation.Format(snapshot);
        var values = new[] { TotalValue, CostValue, CacheValue, HitValue, InputValue, OutputValue, SpeedValue, SuccessValue };
        for (var i = 0; i < values.Length; i++)
        {
            values[i].Text = metrics[i].Value;
            ToolTipService.SetToolTip(values[i], metrics[i].Tooltip);
        }
        _lastSnapshot = snapshot;
        StatsStatusText.Text = string.Empty;
        StatsStatusText.Visibility = Visibility.Collapsed;
    }

    private void RequestQuotaRefresh()
    {
        if (!_active || _source is null || _lifetime is null || _quotaBusyGeneration == _generation) return;
        _ = RefreshQuotasAsync(_generation, _lifetime.Token);
    }

    private async Task RefreshQuotasAsync(long generation, CancellationToken token)
    {
        _quotaBusyGeneration = generation;
        try
        {
            var providers = await _source!.ReadQuotaProvidersAsync(token);
            if (!IsCurrent(generation, token)) return;
            var wanted = providers.Select(static provider => provider.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var key in _quotaCards.Keys.Where(key => !wanted.Contains(key)).ToArray()) _quotaCards.Remove(key);
            QuotaProvidersPanel.Children.Clear();
            foreach (var provider in providers)
            {
                if (!_quotaCards.TryGetValue(provider.Key, out var card))
                {
                    card = new SidebarCostQuotaCard();
                    _quotaCards.Add(provider.Key, card);
                }
                card.SetProvider(provider);
                QuotaProvidersPanel.Children.Add(card);
            }
            QuotaStatusText.Text = string.Empty;
            foreach (var provider in providers)
            {
                if (!IsCurrent(generation, token)) return;
                var card = _quotaCards[provider.Key];
                if (!card.HasSnapshot)
                {
                    try
                    {
                        var saved = await _source.ReadSavedQuotaAsync(provider, token);
                        if (!IsCurrent(generation, token)) return;
                        if (saved is not null) card.ApplySnapshot(saved, _now());
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                    catch { /* Cache is optional; a fresh read can still succeed. */ }
                }
                if (!IsCurrent(generation, token)) return;
                try
                {
                    var quota = await _source.RefreshQuotaAsync(provider, token);
                    if (!IsCurrent(generation, token)) return;
                    card.ApplySnapshot(quota, _now());
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch
                {
                    if (!IsCurrent(generation, token)) return;
                    card.ShowRefreshFailure(_now());
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            if (!IsCurrent(generation, token)) return;
            QuotaStatusText.Text = "额度暂未刷新，保留上次记录";
            foreach (var card in _quotaCards.Values) card.ShowRefreshFailure(_now());
        }
        finally
        {
            if (_quotaBusyGeneration == generation) _quotaBusyGeneration = -1;
        }
    }

    private void RequestAntigravityQuotaRefresh()
    {
        if (!_active || _source is null || _lifetime is null || _antigravityQuotaBusyGeneration == _generation) return;
        _ = RefreshAntigravityQuotaAsync(_generation, _lifetime.Token);
    }

    private async Task RefreshAntigravityQuotaAsync(long generation, CancellationToken lifetimeToken)
    {
        _antigravityQuotaBusyGeneration = generation;
        using var refresh = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        _antigravityQuotaRefresh = refresh;
        var enabled = false;
        try
        {
            var settings = await _source!.ReadAntigravityQuotaSettingsAsync(refresh.Token);
            if (!IsCurrent(generation, lifetimeToken)) return;
            enabled = settings.Enabled;
            AntigravityUsageCard.ApplySettings(settings);
            if (!enabled)
            {
                AntigravityUsageCard.SetDisabled();
                return;
            }

            AntigravityUsageCard.SetLoading();
            var snapshot = await _source.RefreshAntigravityQuotaAsync(refresh.Token);
            if (!IsCurrent(generation, lifetimeToken)) return;
            AntigravityUsageCard.ApplySnapshot(snapshot, _now());
        }
        catch (OperationCanceledException) when (refresh.IsCancellationRequested || lifetimeToken.IsCancellationRequested)
        {
            // Hiding, minimization, or a new generation cancels the CLI process cleanly.
        }
        catch
        {
            if (!IsCurrent(generation, lifetimeToken) || !enabled) return;
            AntigravityUsageCard.ShowRefreshFailure(_now());
        }
        finally
        {
            if (ReferenceEquals(_antigravityQuotaRefresh, refresh)) _antigravityQuotaRefresh = null;
            if (_antigravityQuotaBusyGeneration == generation) _antigravityQuotaBusyGeneration = -1;
        }
    }

    private async Task OnAntigravityEnabledChangedAsync(bool enabled)
    {
        if (_source is null) return;
        try
        {
            CancelAntigravityQuotaRefresh();
            await _source.SetAntigravityQuotaEnabledAsync(enabled, _lifetime?.Token ?? CancellationToken.None);
            var settings = await _source.ReadAntigravityQuotaSettingsAsync(_lifetime?.Token ?? CancellationToken.None);
            AntigravityUsageCard.ApplySettings(settings);
            if (enabled) RequestAntigravityQuotaRefresh();
            else AntigravityUsageCard.SetDisabled();
        }
        catch (OperationCanceledException) { }
        catch
        {
            AntigravityUsageCard.ShowRefreshFailure(_now());
        }
    }

    private async Task OnAntigravityCliPathRequestedAsync()
    {
        if (_source is null || _pickAntigravityCliPathAsync is null) return;
        try
        {
            var path = await _pickAntigravityCliPathAsync();
            if (string.IsNullOrWhiteSpace(path)) return;
            CancelAntigravityQuotaRefresh();
            await _source.SetAntigravityCliPathAsync(path, _lifetime?.Token ?? CancellationToken.None);
            var settings = await _source.ReadAntigravityQuotaSettingsAsync(_lifetime?.Token ?? CancellationToken.None);
            AntigravityUsageCard.ApplySettings(settings);
            if (settings.Enabled) RequestAntigravityQuotaRefresh();
        }
        catch (OperationCanceledException) { }
        catch
        {
            AntigravityUsageCard.ShowRefreshFailure(_now());
        }
    }

    private void CancelAntigravityQuotaRefresh()
    {
        _antigravityQuotaRefresh?.Cancel();
        _antigravityQuotaRefresh = null;
        _antigravityQuotaBusyGeneration = -1;
    }

    private void UpdateClock()
    {
        if (!_active) return;
        var now = _now();
        foreach (var card in _quotaCards.Values) card.UpdateCountdowns(now);
        AntigravityUsageCard.UpdateCountdowns(now);
        var presentation = SidebarCostPresentation.FormatPricing(DeepSeekPricingClock.GetStatus(now), now);
        PricingStateText.Inlines.Clear();
        if (presentation.IsPeak is { } isPeak)
        {
            var marker = isPeak ? "峰" : "谷";
            PricingStateText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "当前梁文" });
            PricingStateText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
            {
                Text = marker,
                FontSize = 20,
                Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources[
                    isPeak ? "SystemFillColorCriticalBrush" : "SystemFillColorSuccessBrush"]
            });
            PricingStateText.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "时段" });
        }
        else
        {
            PricingStateText.Text = presentation.State;
        }
        PricingCountdownText.Text = presentation.Countdown;
    }

    private void UpdateMetricFontSize()
    {
        var fontSize = ActualWidth < 380 ? 21d : 26d;
        foreach (var value in new[] { TotalValue, CostValue, CacheValue, HitValue, InputValue, OutputValue, SpeedValue, SuccessValue })
            value.FontSize = fontSize;
    }
}
