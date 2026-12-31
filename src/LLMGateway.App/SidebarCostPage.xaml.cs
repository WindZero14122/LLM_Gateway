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
    private readonly Dictionary<string, CancellationTokenSource> _quotaRefreshes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _quotaRefreshesCanceledByVisibility = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _quotaVisibilityLock = new(1, 1);
    private ISidebarCostDataSource? _source;
    private bool _ownsSource;
    private Func<DateTimeOffset> _now = static () => DateTimeOffset.UtcNow;
    private CancellationTokenSource? _lifetime;
    private SidebarCostSnapshot? _lastSnapshot;
    private IReadOnlyList<SidebarQuotaProvider> _quotaProviders = [];
    private SidebarQuotaVisibilitySettings _quotaVisibility = SidebarQuotaVisibilitySettings.AllVisible;
    private SidebarCodexConnectionQuickState _codexConnectionState = new(false, false, false);
    private bool _codexQuotaProtectionEnabled = true;
    private bool _codexQuotaProtectionSmartEnabled = true;
    private bool _codexQuotaProtectionBusy;
    private bool _activationRequested;
    private bool _active;
    private bool _disposed;
    private bool _quotaRefreshPending;
    private MainWindowBackgroundRenderState _appearanceState;
    private bool _hasAppearanceState;
    private SidebarQuotaVisibilitySettings _quotaRefreshVisibility = SidebarQuotaVisibilitySettings.AllVisible;
    private long _quotaRefreshPendingGeneration = -1;
    private long _generation;
    private long _statsBusyGeneration = -1;
    private long _quotaBusyGeneration = -1;

    public SidebarCostPage()
    {
        InitializeComponent();
        Loaded += (_, _) => SynchronizeActivation();
        Unloaded += (_, _) => StopPolling();
        SizeChanged += (_, _) => UpdateMetricFontSize();
        _statsTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {RequestStatsRefresh();
        }, "SidebarCostPage.StatsRefreshTimer");
        _quotaTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {RequestQuotaRefresh();
        }, "SidebarCostPage.QuotaRefreshTimer");
        _clockTimer.Tick += (_, _) => UiAsyncEventGuard.RunSafe(() => {UpdateClock();
        }, "SidebarCostPage.ClockTimer");
        ToolTipService.SetToolTip(CostCard, SidebarCostPresentation.PartialCostExplanation);
    }

    internal void ApplyAppearanceState(MainWindowBackgroundRenderState state)
    {
        _appearanceState = state;
        _hasAppearanceState = true;
        foreach (var card in new[] { TotalCard, CostCard, CacheCard, HitCard, InputCard, OutputCard, SpeedCard, SuccessCard, PricingCard })
            MaterialSurface.Apply(card, state, floating: false);
        foreach (var card in _quotaCards.Values)
            card.ApplyAppearanceState(state);
    }

    public SidebarPageLevel PageLevel => SidebarPageLevel.Primary;
    // This destination has no secondary view; the shared sidebar contract is retained.
    public event Action<SidebarPageLevel>? PageLevelChanged { add { } remove { } }
    public Task NavigateToPrimaryPageAsync() => Task.CompletedTask;

    internal void Initialize(
        ISidebarCostDataSource source,
        Func<DateTimeOffset>? now = null, bool ownsSource = true)
    {
        if (_source is not null) throw new InvalidOperationException("Cost page already initialized.");
        _source = source;
        _ownsSource = ownsSource;
        if (now is not null) _now = now;
        SynchronizeActivation();
    }

    internal async Task SetQuotaVisibilityAsync(SidebarQuotaVisibilitySettings visibility)
    {
        await _quotaVisibilityLock.WaitAsync();
        try
        {
            if (_disposed) return;
            var changed = _quotaVisibility != visibility;
            _quotaVisibility = visibility;
            if (changed) ApplyVisibleQuotaProviders();
            EnsureQuotaRefreshMatchesVisibility(changed);
        }
        finally
        {
            _quotaVisibilityLock.Release();
        }
    }

    /// <summary>The owning window supplies visibility including tray hiding/minimization.</summary>
    internal void SetActive(bool active)
    {
        var wasRequested = _activationRequested;
        _activationRequested = active;
        SynchronizeActivation();
        if (active && !wasRequested)
            _ = ((App)Application.Current).RefreshSidebarCodexQuickControlsAsync();
    }

    internal void SetCodexQuickControlState(
        SidebarCodexConnectionQuickState connectionState,
        bool quotaProtectionEnabled,
        bool quotaProtectionSmartEnabled)
    {
        _codexConnectionState = connectionState;
        _codexQuotaProtectionEnabled = quotaProtectionEnabled;
        _codexQuotaProtectionSmartEnabled = quotaProtectionSmartEnabled;
        foreach (var card in _quotaCards.Values)
        {
            card.SetCodexQuickControlState(connectionState, quotaProtectionEnabled, quotaProtectionSmartEnabled);
            card.SetCodexQuotaProtectionState(quotaProtectionEnabled, quotaProtectionSmartEnabled, _codexQuotaProtectionBusy);
        }
    }

    internal void SetCodexQuotaProtectionState(bool enabled, bool smartEnabled, bool busy)
    {
        _codexQuotaProtectionEnabled = enabled;
        _codexQuotaProtectionSmartEnabled = smartEnabled;
        _codexQuotaProtectionBusy = busy;
        foreach (var card in _quotaCards.Values)
            card.SetCodexQuotaProtectionState(enabled, smartEnabled, busy);
    }

    internal void SetCodexConnectionQuickState(SidebarCodexConnectionQuickState connectionState)
    {
        _codexConnectionState = connectionState;
        foreach (var card in _quotaCards.Values)
            card.SetCodexConnectionQuickState(connectionState);
    }

    internal void Shutdown()
    {
        if (_disposed) return;
        _disposed = true;
        _activationRequested = false;
        StopPolling();
        if (_ownsSource && _source is IDisposable disposable) disposable.Dispose();
    }

    private void SynchronizeActivation()
    {
        var shouldPoll = !_disposed && _activationRequested && IsLoaded && Visibility == Visibility.Visible && _source is not null;
        if (!shouldPoll) { StopPolling(); return; }
        if (_active) return;
        _active = true;
        _generation++;
        _lifetime = new CancellationTokenSource();
        var enteredAt = _now();
        foreach (var card in _quotaCards.Values) card.NotifyPageEntered(enteredAt);
        UpdateClock();
        _statsTimer.Start();
        _quotaTimer.Start();
        _clockTimer.Start();
        RequestStatsRefresh();
        RequestQuotaRefresh();
    }

    private void StopPolling()
    {
        _statsTimer.Stop();
        _quotaTimer.Stop();
        _clockTimer.Stop();
        if (!_active && _lifetime is null) return;
        _active = false;
        _generation++;
        var leftAt = _now();
        foreach (var card in _quotaCards.Values) card.NotifyPageLeft(leftAt);
        CancelQuotaRefresh();
        var lifetime = _lifetime;
        _lifetime = null;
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
            var source = _source!;
            var now = _now();
            var snapshot = await Task.Run(() => source.ReadStatsAsync(now, token), token);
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
        var lifetime = _lifetime;
        if (lifetime is null || !SidebarQuotaRefreshRules.ShouldRequestRefresh(
                _active,
                _source is not null,
                hasLifetime: true,
                _quotaProviders.Count > 0,
                HasVisibleQuotaProviders()))
            return;
        if (_quotaBusyGeneration == _generation)
        {
            _quotaRefreshPending = true;
            _quotaRefreshPendingGeneration = _generation;
            return;
        }
        var cycle = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        _quotaRefreshVisibility = _quotaVisibility;
        _quotaBusyGeneration = _generation;
        _ = RefreshQuotasAsync(_generation, lifetime.Token, cycle);
    }

    private async Task RefreshQuotasAsync(
        long generation,
        CancellationToken lifetimeToken,
        CancellationTokenSource cycle)
    {
        var token = cycle.Token;
        var lifetimeCanceled = lifetimeToken.IsCancellationRequested;
        var discovered = false;
        try
        {
            await Task.Yield();
            if (!IsCurrent(generation, token)) return;
            _quotaBusyGeneration = generation;
            var allProviders = await _source!.ReadQuotaProvidersAsync(token);
            if (!IsCurrent(generation, token)) return;
            _quotaProviders = allProviders;
            discovered = true;
            if (!HasVisibleQuotaProviders())
            {
                ApplyVisibleQuotaProviders();
                return;
            }
            var wanted = _quotaProviders.Select(static provider => provider.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var key in _quotaCards.Keys.Where(key => !wanted.Contains(key)).ToArray())
            {
                _quotaCards.Remove(key);
                CancelQuotaRefresh(key, canceledByVisibility: false);
            }
            // Restore every provider's last observation first and publish the cards only
            // afterwards, so each card paints with its previous values instead of showing
            // a placeholder while an earlier provider's live read is still in flight.
            foreach (var provider in _quotaProviders)
            {
                if (!_quotaCards.TryGetValue(provider.Key, out var card))
                {
                    card = new SidebarCostQuotaCard();
                    if (_hasAppearanceState)
                        card.ApplyAppearanceState(_appearanceState);
                    card.CodexConnectionRequested += connect =>
                        ((App)Application.Current).SetCodexConnectionAsync(connect, interactiveDialogs: false);
                    card.QuotaProtectionRequested += enabled =>
                        ((App)Application.Current).SetCodexQuotaProtectionAsync(enabled);
                    _quotaCards.Add(provider.Key, card);
                }
                card.SetProvider(provider);
                if (!card.HasSnapshot) card.NotifyPageEntered(_now());
                card.SetCodexQuickControlState(_codexConnectionState, _codexQuotaProtectionEnabled, _codexQuotaProtectionSmartEnabled);
                card.SetCodexQuotaProtectionState(_codexQuotaProtectionEnabled, _codexQuotaProtectionSmartEnabled, _codexQuotaProtectionBusy);
                if (card.HasSnapshot) continue;
                try
                {
                    var saved = await _source.ReadSavedQuotaAsync(provider, token);
                    if (!IsCurrent(generation, token)) return;
                    if (saved is not null) card.ApplySnapshot(saved, _now(), isCached: true);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
                catch { /* Cache is optional; a fresh read can still succeed. */ }
            }

            ApplyVisibleQuotaProviders();
            QuotaStatusText.Text = string.Empty;

            foreach (var provider in _quotaProviders.Where(provider => _quotaVisibility.IsVisible(provider.Kind)))
            {
                var isCurrent = IsCurrent(generation, token);
                var hasCard = _quotaCards.TryGetValue(provider.Key, out var card);
                if (!SidebarQuotaRefreshRules.ShouldRefreshProvider(
                        _quotaRefreshVisibility,
                        _quotaVisibility,
                        provider.Kind,
                        isCurrent,
                        hasCard))
                    continue;
                if (!TryBeginProviderRefresh(provider.Key, token, out var providerToken)) continue;
                var canceledByVisibility = false;
                try
                {
                    var quota = await _source.RefreshQuotaAsync(provider, providerToken);
                    if (!IsCurrent(generation, token)) return;
                    if (providerToken.IsCancellationRequested) continue;
                    if (_quotaCards.TryGetValue(provider.Key, out var currentCard))
                        currentCard.ApplySnapshot(quota, _now(), isCached: quota.IsCached);
                }
                catch (OperationCanceledException) when (providerToken.IsCancellationRequested)
                {
                    canceledByVisibility = _quotaRefreshesCanceledByVisibility.Remove(provider.Key);
                }
                catch (InvalidOperationException error) when (OAuthQuotaFreshnessState.IsAccountUnavailable(error))
                {
                    if (!IsCurrent(generation, providerToken)) continue;
                    _quotaCards.Remove(provider.Key);
                    ApplyVisibleQuotaProviders();
                }
                catch
                {
                    if (!SidebarQuotaRefreshRules.ShouldShowProviderFailure(
                            IsCurrent(generation, token),
                            providerToken.IsCancellationRequested,
                            lifetimeToken.IsCancellationRequested))
                        continue;
                    if (_quotaCards.TryGetValue(provider.Key, out var currentCard))
                        currentCard.ShowRefreshFailure(_now());
                }
                finally
                {
                    _quotaRefreshesCanceledByVisibility.Remove(provider.Key);
                    EndProviderRefresh(provider.Key);
                    if (SidebarQuotaRefreshRules.ShouldPendingAfterProviderCancel(
                            canceledByVisibility,
                            lifetimeCanceled))
                    {
                        _quotaRefreshPending = true;
                        _quotaRefreshPendingGeneration = generation;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!lifetimeCanceled && _active && !_disposed && generation == _generation)
            {
                _quotaRefreshPending = true;
                _quotaRefreshPendingGeneration = generation;
            }
        }
        catch
        {
            if (!IsCurrent(generation, token)) return;
            QuotaStatusText.Text = "额度暂未刷新，保留上次记录";
            foreach (var card in _quotaCards.Values) card.ShowRefreshFailure(_now());
        }
        finally
        {
            _quotaRefreshVisibility = SidebarQuotaVisibilitySettings.AllVisible;
            cycle.Dispose();
            if (_quotaBusyGeneration == generation) _quotaBusyGeneration = -1;
            if (IsCurrent(generation, token))
            {
                // Keep local account discovery at least once a minute, regardless of upstream cadence.
                _quotaTimer.Stop();
                _quotaTimer.Interval = discovered
                    ? VisibleQuotaProviders().Select(_source!.NextRefresh).Append(TimeSpan.FromMinutes(1)).Min()
                    : TimeSpan.FromMinutes(1);
                _quotaTimer.Start();
            }
            if (_quotaRefreshPending && _quotaRefreshPendingGeneration == generation && IsCurrent(generation, token))
            {
                _quotaRefreshPending = false;
                _quotaRefreshPendingGeneration = -1;
                RequestQuotaRefresh();
            }
        }
    }

    private IReadOnlyList<SidebarQuotaProvider> VisibleQuotaProviders()
        => SidebarQuotaVisibilitySettings.VisibleProviders(_quotaProviders, _quotaVisibility);

    private bool HasVisibleQuotaProviders()
        => _quotaProviders.Any(provider => _quotaVisibility.IsVisible(provider.Kind));

    private void EnsureQuotaRefreshMatchesVisibility(bool visibilityChanged)
    {
        var visibleKeys = VisibleQuotaProviders().Select(static provider => provider.Key).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _quotaRefreshes.Keys.Where(key => !visibleKeys.Contains(key)).ToArray())
            CancelQuotaRefresh(key, canceledByVisibility: true);
        if (visibleKeys.Count == 0)
        {
            QuotaStatusText.Text = string.Empty;
            return;
        }
        if (visibilityChanged) RequestQuotaRefresh();
    }

    private bool TryBeginProviderRefresh(
        string providerKey,
        CancellationToken lifetimeToken,
        out CancellationToken token)
    {
        token = default;
        if (_quotaRefreshes.ContainsKey(providerKey)) return false;
        _quotaRefreshesCanceledByVisibility.Remove(providerKey);
        var refresh = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        _quotaRefreshes.Add(providerKey, refresh);
        token = refresh.Token;
        return true;
    }

    private void EndProviderRefresh(string providerKey)
    {
        if (!_quotaRefreshes.Remove(providerKey, out var refresh)) return;
        refresh.Dispose();
    }

    private void CancelQuotaRefresh(string providerKey, bool canceledByVisibility)
    {
        if (!_quotaRefreshes.TryGetValue(providerKey, out var refresh)) return;
        if (canceledByVisibility) _quotaRefreshesCanceledByVisibility.Add(providerKey);
        refresh.Cancel();
    }

    private void ApplyVisibleQuotaProviders()
    {
        if (QuotaProvidersPanel is null) return;
        var visible = VisibleQuotaProviders();
        QuotaProvidersPanel.Children.Clear();
        foreach (var provider in visible)
        {
            if (!_quotaCards.TryGetValue(provider.Key, out var card)) continue;
            card.SetProvider(provider);
            QuotaProvidersPanel.Children.Add(card);
        }
    }

    private void CancelQuotaRefresh()
    {
        foreach (var key in _quotaRefreshes.Keys.ToArray()) CancelQuotaRefresh(key, canceledByVisibility: false);
        _quotaRefreshesCanceledByVisibility.Clear();
    }

    private void UpdateClock()
    {
        if (!_active) return;
        var now = _now();
        foreach (var card in _quotaCards.Values) card.UpdateCountdowns(now);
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
