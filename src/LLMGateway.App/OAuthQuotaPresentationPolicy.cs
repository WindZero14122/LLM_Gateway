using LLMGateway.Core.OAuth;

namespace LLMGateway.App;

internal readonly record struct QuotaRgbColor(byte R, byte G, byte B);

internal static class QuotaRingColorScale
{
    private static readonly (double Fraction, QuotaRgbColor Color)[] LightStops =
    [
        (0.00d, new QuotaRgbColor(0xC4, 0x2B, 0x1C)),
        (0.25d, new QuotaRgbColor(0xC2, 0x4A, 0x0E)),
        (0.50d, new QuotaRgbColor(0xA4, 0x63, 0x00)),
        (0.75d, new QuotaRgbColor(0x4A, 0x7D, 0x0A)),
        (1.00d, new QuotaRgbColor(0x10, 0x7C, 0x10))
    ];

    private static readonly (double Fraction, QuotaRgbColor Color)[] DarkStops =
    [
        (0.00d, new QuotaRgbColor(0xF4, 0x72, 0x69)),
        (0.25d, new QuotaRgbColor(0xF5, 0x8B, 0x3D)),
        (0.50d, new QuotaRgbColor(0xF5, 0xB8, 0x2E)),
        (0.75d, new QuotaRgbColor(0xA6, 0xC8, 0x4C)),
        (1.00d, new QuotaRgbColor(0x6C, 0xCB, 0x5F))
    ];

    internal static QuotaRgbColor SampleRemainingColor(double remainingFraction, bool isDarkTheme)
    {
        var clamped = double.IsNaN(remainingFraction) || double.IsInfinity(remainingFraction)
            ? 0d
            : Math.Clamp(remainingFraction, 0d, 1d);
        var stops = isDarkTheme ? DarkStops : LightStops;

        for (var i = 0; i < stops.Length - 1; i++)
        {
            var (startFraction, startColor) = stops[i];
            var (endFraction, endColor) = stops[i + 1];
            if (clamped <= endFraction)
            {
                var span = endFraction - startFraction;
                var t = span <= 0d ? 1d : Math.Clamp((clamped - startFraction) / span, 0d, 1d);
                return Lerp(startColor, endColor, t);
            }
        }

        return stops[^1].Color;
    }

    internal static double RelativeLuminance(QuotaRgbColor color)
    {
        static double Linearize(byte channel)
        {
            var c = channel / 255d;
            return c <= 0.03928d ? c / 12.92d : Math.Pow((c + 0.055d) / 1.055d, 2.4d);
        }

        return 0.2126d * Linearize(color.R)
             + 0.7152d * Linearize(color.G)
             + 0.0722d * Linearize(color.B);
    }

    internal static double ContrastRatio(QuotaRgbColor a, QuotaRgbColor b)
    {
        var lumA = RelativeLuminance(a);
        var lumB = RelativeLuminance(b);
        var lighter = Math.Max(lumA, lumB);
        var darker = Math.Min(lumA, lumB);
        return (lighter + 0.05d) / (darker + 0.05d);
    }

    private static QuotaRgbColor Lerp(QuotaRgbColor a, QuotaRgbColor b, double t)
    {
        var r = (byte)Math.Clamp((int)Math.Round(a.R + (b.R - a.R) * t), 0, 255);
        var g = (byte)Math.Clamp((int)Math.Round(a.G + (b.G - a.G) * t), 0, 255);
        var bl = (byte)Math.Clamp((int)Math.Round(a.B + (b.B - a.B) * t), 0, 255);
        return new QuotaRgbColor(r, g, bl);
    }
}

internal sealed class OAuthQuotaRolloverTracker
{
    internal const double MinimumChargeDelta = 0.01d;

    private sealed record WindowObservation(
        double RemainingFraction,
        DateTimeOffset ResetsAtUtc,
        DateTimeOffset? FetchedAtUtc);

    private readonly Dictionary<string, WindowObservation> _lastKnown = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastAnimatedTargetReset = new(StringComparer.Ordinal);

    internal bool TryConsumeConfirmedRollover(
        string windowKey,
        double? remainingFraction,
        DateTimeOffset? resetsAtUtc,
        DateTimeOffset? fetchedAtUtc,
        bool isCached,
        out double animationFromFraction)
    {
        animationFromFraction = 0d;

        if (string.IsNullOrWhiteSpace(windowKey) ||
            remainingFraction is not { } rawRemaining ||
            double.IsNaN(rawRemaining) ||
            double.IsInfinity(rawRemaining) ||
            resetsAtUtc is not { } nextReset)
        {
            return false;
        }

        var nextRemaining = Math.Clamp(rawRemaining, 0d, 1d);

        if (!_lastKnown.TryGetValue(windowKey, out var previous))
        {
            _lastKnown[windowKey] = new WindowObservation(nextRemaining, nextReset, fetchedAtUtc);
            return false;
        }

        if (previous.FetchedAtUtc is { } prevFetched &&
            fetchedAtUtc is { } nextFetched &&
            nextFetched <= prevFetched)
        {
            return false;
        }

        _lastKnown[windowKey] = new WindowObservation(
            nextRemaining,
            nextReset,
            fetchedAtUtc ?? previous.FetchedAtUtc);

        if (isCached)
        {
            return false;
        }

        var resetAdvanced = (nextReset - previous.ResetsAtUtc).TotalSeconds > OAuthQuotaReferenceCalculator.MaxResetDriftSeconds;
        var allowanceIncreased = nextRemaining - previous.RemainingFraction >= MinimumChargeDelta;
        var alreadyAnimatedTarget = _lastAnimatedTargetReset.TryGetValue(windowKey, out var animatedReset) &&
                                    Math.Abs((nextReset - animatedReset).TotalSeconds) <= OAuthQuotaReferenceCalculator.MaxResetDriftSeconds;

        if (!resetAdvanced || !allowanceIncreased || alreadyAnimatedTarget)
        {
            return false;
        }

        _lastAnimatedTargetReset[windowKey] = nextReset;
        animationFromFraction = previous.RemainingFraction;
        return true;
    }

    internal void Reset()
    {
        _lastKnown.Clear();
        _lastAnimatedTargetReset.Clear();
    }
}

internal enum OAuthQuotaWarning
{
    None,
    RefreshFailed,
    AccountUnavailable,
    EstimateFailed
}

internal sealed class OAuthQuotaEstimateActivity
{
    internal const string PendingText = "正在推算套餐额度…";
    private int _version;
    private bool _pending;

    internal int Begin()
    {
        _pending = true;
        return ++_version;
    }

    internal bool IsCurrent(int version) => version == _version;

    internal void Finish(int version)
    {
        if (IsCurrent(version)) _pending = false;
    }

    internal bool Invalidate()
    {
        var wasPending = _pending;
        _pending = false;
        _version++;
        return wasPending;
    }
}

// An estimate can fail before the endpoint looks up an account. Revalidate even on transport errors.
// null means the UI request was superseded or canceled and must not change the current display.
internal static class OAuthQuotaEstimateGuard
{
    internal static async Task<(T? Estimate, OAuthQuotaWarning Warning)?> RunAsync<T>(
        string? requestedIdentity,
        Func<bool> isCurrent,
        Func<Task<string>> resolveIdentity,
        Func<Task<(T? Estimate, string? ErrorCode)>> fetch,
        CancellationToken token) where T : class
    {
        bool Current() => !token.IsCancellationRequested && isCurrent();

        async Task<bool> MatchesAsync()
        {
            try { return requestedIdentity is not null && await resolveIdentity() == requestedIdentity; }
            catch { return false; }
        }

        if (!Current()) return null;
        var matches = await MatchesAsync();
        if (!Current()) return null;
        if (!matches) return (null, OAuthQuotaWarning.AccountUnavailable);

        T? estimate = null;
        string? code = null;
        try { (estimate, code) = await fetch(); }
        catch (Exception error) when (OAuthQuotaFreshnessState.IsAccountUnavailable(error))
        {
            code = "oauth_account_missing";
        }
        catch { /* A timeout or transport failure still requires the identity check below. */ }
        if (!Current()) return null;
        matches = await MatchesAsync();
        if (!Current()) return null;
        if (!matches || code is "oauth_account_missing" or "oauth_account_identity_missing" or "oauth_account_changed")
            return (null, OAuthQuotaWarning.AccountUnavailable);
        return (estimate, estimate is null ? OAuthQuotaWarning.EstimateFailed : OAuthQuotaWarning.None);
    }
}

internal sealed class OAuthQuotaFreshnessState
{
    internal static readonly TimeSpan OldCachedThreshold = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan AbsenceThreshold = TimeSpan.FromMinutes(2);

    private DateTimeOffset? _lastLeftAtUtc;
    private bool _isVisible;
    private bool _enteredAfterAbsence;
    private bool _hasCurrentRefreshInSession;
    private DateTimeOffset? _displayedFetchedAtUtc;
    private bool _displayedIsCached;
    private OAuthQuotaWarning _warning;

    internal static bool IsAccountUnavailable(Exception error)
        => error is InvalidOperationException { Message: "oauth_account_changed" or "oauth_account_identity_missing"
            or "oauth_account_missing" or "antigravity_account_changed" or "antigravity_account_identity_missing" };

    internal void RecordWarning(OAuthQuotaWarning warning)
    {
        // Historical estimates cannot supersede a failed live refresh.
        if (warning == OAuthQuotaWarning.EstimateFailed && _warning != OAuthQuotaWarning.None)
            return;

        _warning = warning;
    }

    internal void RecordEstimateSuccess()
    {
        if (_warning == OAuthQuotaWarning.EstimateFailed)
            _warning = OAuthQuotaWarning.None;
    }

    internal void Reset()
    {
        _lastLeftAtUtc = null;
        _isVisible = false;
        _enteredAfterAbsence = false;
        _hasCurrentRefreshInSession = false;
        ClearSnapshot();
    }

    internal void OnEntered(DateTimeOffset nowUtc)
    {
        if (_isVisible)
        {
            return;
        }

        _isVisible = true;
        _enteredAfterAbsence = _lastLeftAtUtc is null || (nowUtc - _lastLeftAtUtc.Value) >= AbsenceThreshold;
        _hasCurrentRefreshInSession = false;
        if (_displayedFetchedAtUtc is not null)
        {
            _displayedIsCached = true;
        }
    }

    internal void OnLeft(DateTimeOffset nowUtc)
    {
        if (!_isVisible)
        {
            return;
        }

        _isVisible = false;
        _lastLeftAtUtc = nowUtc;
        _enteredAfterAbsence = false;
        _hasCurrentRefreshInSession = false;
    }

    internal void RecordCachedSnapshot(DateTimeOffset? fetchedAtUtc)
    {
        _displayedFetchedAtUtc = fetchedAtUtc;
        _displayedIsCached = true;
    }

    internal void RecordLiveSnapshot(DateTimeOffset? fetchedAtUtc)
    {
        if (fetchedAtUtc is null || _displayedFetchedAtUtc >= fetchedAtUtc)
            return;

        _warning = OAuthQuotaWarning.None;
        _displayedFetchedAtUtc = fetchedAtUtc;
        _displayedIsCached = false;
        _hasCurrentRefreshInSession = true;
    }

    internal void ClearSnapshot()
    {
        _warning = OAuthQuotaWarning.None;
        _displayedFetchedAtUtc = null;
        _displayedIsCached = false;
    }

    internal bool ShouldShowOldCachedTimestamp(DateTimeOffset nowUtc, out DateTimeOffset cachedFetchedAtUtc)
    {
        if (_enteredAfterAbsence &&
            !_hasCurrentRefreshInSession &&
            _displayedIsCached &&
            _displayedFetchedAtUtc is { } fetchedAt &&
            (nowUtc - fetchedAt) >= OldCachedThreshold)
        {
            cachedFetchedAtUtc = fetchedAt;
            return true;
        }

        cachedFetchedAtUtc = default;
        return false;
    }

    internal string FormatHeaderSuffix(DateTimeOffset nowUtc)
        => _warning switch
        {
            OAuthQuotaWarning.AccountUnavailable => "（账号不可用）",
            OAuthQuotaWarning.EstimateFailed => "（推算失败）",
            OAuthQuotaWarning.RefreshFailed => _displayedFetchedAtUtc is null
                ? "（刷新失败）" : "（刷新失败，显示上次额度）",
            OAuthQuotaWarning.None => ShouldShowOldCachedTimestamp(nowUtc, out var fetchedAt)
                ? ProviderQuotaText.CachedTimestamp(fetchedAt, nowUtc)
                : string.Empty,
            _ => "（额度异常）"
        };

    internal string? FormatHeaderTooltip()
        => _displayedFetchedAtUtc is { } fetchedAt
            ? ProviderQuotaText.UpdatedAt(fetchedAt)
            : null;
}
