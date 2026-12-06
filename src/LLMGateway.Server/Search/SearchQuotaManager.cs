using System.Collections.Concurrent;
using LLMGateway.Core.Search;

namespace LLMGateway.Server.Search;

/// <summary>
/// 内存中的线程安全搜索配额、RPM 与熔断状态管理器。
/// </summary>
public sealed class SearchQuotaManager
{
    private readonly ConcurrentDictionary<string, ProviderState> _providers = new(StringComparer.OrdinalIgnoreCase);

    public enum AdmissionFailure
    {
        None,
        RequestsPerMinute,
        QuotaExceeded,
        CircuitOpen,
        ReservationUnavailable
    }

    /// <summary>一次性上游调用预占。未启动时释放不消耗配额。</summary>
    public sealed class Reservation : IDisposable
    {
        private SearchQuotaManager? _manager;
        private readonly string _providerId;
        private readonly Guid _reservationId;

        internal Reservation(SearchQuotaManager manager, string providerId, Guid reservationId)
        {
            _manager = manager;
            _providerId = providerId;
            _reservationId = reservationId;
        }

        public bool MarkStarted(DateTimeOffset startedAt, out AdmissionFailure failure)
            => MarkStarted(startedAt, out failure, out _);

        public bool MarkStarted(DateTimeOffset startedAt, out AdmissionFailure failure, out DateOnly dispatchDate)
        {
            var manager = Volatile.Read(ref _manager);
            if (manager is null)
            {
                failure = AdmissionFailure.ReservationUnavailable;
                dispatchDate = default;
                return false;
            }

            return manager.MarkStarted(_providerId, _reservationId, startedAt, out failure, out dispatchDate);
        }

        public bool CompleteSuccess()
        {
            var manager = Volatile.Read(ref _manager);
            return manager is not null && manager.Settle(_providerId, _reservationId, Settlement.Success, default);
        }

        public bool CompleteFailure(DateTimeOffset now)
        {
            var manager = Volatile.Read(ref _manager);
            return manager is not null && manager.Settle(_providerId, _reservationId, Settlement.Failure, now);
        }

        public bool CompleteCancellation()
        {
            var manager = Volatile.Read(ref _manager);
            return manager is not null && manager.Settle(_providerId, _reservationId, Settlement.Cancellation, default);
        }

        public void Dispose()
        {
            var manager = Interlocked.Exchange(ref _manager, null);
            manager?.Release(_providerId, _reservationId);
        }
    }

    public SearchQuotaUsage GetUsage(string providerId, DateOnly today)
    {
        var state = GetProviderState(providerId, today);
        lock (state.Sync)
        {
            state.Usage = EnsureReset(state.Usage, today);
            return state.Usage;
        }
    }

    public IReadOnlyDictionary<string, SearchQuotaUsage> GetAllUsages(DateOnly today)
    {
        var usages = new Dictionary<string, SearchQuotaUsage>(StringComparer.OrdinalIgnoreCase);
        foreach (var providerId in _providers.Keys)
        {
            usages[providerId] = GetUsage(providerId, today);
        }

        return usages;
    }

    /// <summary>初始化从持久化仓储加载的状态。</summary>
    public void LoadInitial(IEnumerable<SearchQuotaUsage> usages, DateOnly today)
    {
        foreach (var usage in usages)
        {
            _providers.TryAdd(usage.ProviderId, new ProviderState(EnsureReset(usage, today)));
        }
    }

    /// <summary>
    /// 在单个供应商锁内同时检查 RPM、日/月/总配额及熔断状态，并预占可用额度。
    /// </summary>
    public bool TryReserveAttempt(
        string providerId,
        SearchQuotaConfig? config,
        DateOnly dispatchDate,
        DateTimeOffset now,
        out Reservation? reservation,
        out AdmissionFailure failure)
    {
        var state = GetProviderState(providerId, dispatchDate);
        lock (state.Sync)
        {
            state.Usage = EnsureReset(state.Usage, dispatchDate);
            PruneRequestWindow(state, now);

            if (IsQuotaExceeded(state, config, dispatchDate))
            {
                reservation = null;
                failure = AdmissionFailure.QuotaExceeded;
                return false;
            }

            var breakerUntil = state.Usage.CircuitBreakerUntilUtc;
            var isProbe = false;
            if (state.HalfOpenProbeId.HasValue)
            {
                reservation = null;
                failure = AdmissionFailure.CircuitOpen;
                return false;
            }

            if (breakerUntil is DateTimeOffset until)
            {
                if (until > now)
                {
                    reservation = null;
                    failure = AdmissionFailure.CircuitOpen;
                    return false;
                }

                isProbe = true;
            }

            if (config?.RequestsPerMinute is int requestsPerMinute &&
                (requestsPerMinute <= 0 || state.RequestWindow.Count >= requestsPerMinute))
            {
                reservation = null;
                failure = AdmissionFailure.RequestsPerMinute;
                return false;
            }

            var reservationId = Guid.NewGuid();
            var rpmSlot = config?.RequestsPerMinute is int
                ? new RequestSlot(now)
                : null;
            var pending = new PendingReservation(dispatchDate, rpmSlot, state.CircuitGeneration, config);
            state.Reservations.Add(reservationId, pending);
            if (rpmSlot is not null)
            {
                state.RequestWindow.Add(rpmSlot);
            }

            if (isProbe)
            {
                state.HalfOpenProbeId = reservationId;
            }

            reservation = new Reservation(this, providerId, reservationId);
            failure = AdmissionFailure.None;
            return true;
        }
    }

    /// <summary>成功调用后记录一次日/月/总配额使用。</summary>
    public SearchQuotaUsage RecordSuccess(string providerId, DateOnly today)
    {
        var state = GetProviderState(providerId, today);
        lock (state.Sync)
        {
            var previousBreakerUntil = state.Usage.CircuitBreakerUntilUtc;
            state.Usage = ApplySuccess(state.Usage, today);
            if (state.Usage.CircuitBreakerUntilUtc != previousBreakerUntil)
            {
                state.CircuitGeneration++;
                state.HalfOpenProbeId = null;
            }
            return state.Usage;
        }
    }

    /// <summary>已发起的失败调用消耗配额，并推进连续失败与熔断判断。</summary>
    public SearchQuotaUsage RecordFailure(
        string providerId,
        DateOnly today,
        DateTimeOffset now,
        int maxConsecutiveFailures = 3,
        TimeSpan? coolDown = null)
    {
        var state = GetProviderState(providerId, today);
        lock (state.Sync)
        {
            var previousBreakerUntil = state.Usage.CircuitBreakerUntilUtc;
            state.Usage = ApplyFailure(state.Usage, today, now, maxConsecutiveFailures, coolDown);
            if (state.Usage.CircuitBreakerUntilUtc != previousBreakerUntil)
            {
                state.CircuitGeneration++;
            }
            return state.Usage;
        }
    }

    /// <summary>已发起但被取消的上游调用仍消耗配额，不计作供应商失败。</summary>
    public SearchQuotaUsage RecordCancellation(string providerId, DateOnly today)
    {
        var state = GetProviderState(providerId, today);
        lock (state.Sync)
        {
            state.Usage = IncrementUsage(state.Usage, today);
            return state.Usage;
        }
    }

    private ProviderState GetProviderState(string providerId, DateOnly today)
        => _providers.GetOrAdd(providerId, id => new ProviderState(new SearchQuotaUsage(id, 0, 0, 0, today)));

    private static bool IsQuotaExceeded(
        ProviderState state,
        SearchQuotaConfig? config,
        DateOnly dispatchDate,
        Guid? excludedReservationId = null)
    {
        if (config is null)
        {
            return false;
        }

        long reservedToday = 0;
        long reservedThisMonth = 0;
        long reservedTotal = 0;
        foreach (var (reservationId, pending) in state.Reservations)
        {
            if (reservationId == excludedReservationId) continue;
            reservedTotal++;
            if (pending.DispatchDate == dispatchDate)
            {
                reservedToday++;
            }

            if (SameMonth(pending.DispatchDate, dispatchDate))
            {
                reservedThisMonth++;
            }
        }

        var usage = state.Usage;
        var usedToday = usage.LastResetDate == dispatchDate ? usage.UsedToday : 0L;
        var usedThisMonth = SameMonth(usage.LastResetDate, dispatchDate) ? usage.UsedThisMonth : 0L;

        return config.DailyLimit is int dailyLimit && usedToday + reservedToday >= dailyLimit ||
               config.MonthlyLimit is int monthlyLimit && usedThisMonth + reservedThisMonth >= monthlyLimit ||
               config.TotalLimit is long totalLimit && SaturatingAdd(usage.TotalUsed, reservedTotal) >= totalLimit;
    }

    private bool MarkStarted(
        string providerId,
        Guid reservationId,
        DateTimeOffset startedAt,
        out AdmissionFailure failure,
        out DateOnly dispatchDate)
    {
        dispatchDate = default;
        if (!_providers.TryGetValue(providerId, out var state))
        {
            failure = AdmissionFailure.ReservationUnavailable;
            return false;
        }

        lock (state.Sync)
        {
            if (!state.Reservations.TryGetValue(reservationId, out var pending) || pending.Started)
            {
                failure = AdmissionFailure.ReservationUnavailable;
                return false;
            }

            var actualDispatchDate = DateOnly.FromDateTime(startedAt.UtcDateTime);
            state.Usage = EnsureReset(state.Usage, actualDispatchDate);
            if (IsQuotaExceeded(state, pending.Config, actualDispatchDate, reservationId))
            {
                failure = AdmissionFailure.QuotaExceeded;
                return false;
            }

            var isProbe = state.HalfOpenProbeId == reservationId;
            if (state.HalfOpenProbeId.HasValue && !isProbe ||
                !isProbe && state.Usage.CircuitBreakerUntilUtc.HasValue && pending.CircuitGeneration != state.CircuitGeneration ||
                state.Usage.CircuitBreakerUntilUtc is DateTimeOffset until && until > startedAt)
            {
                failure = AdmissionFailure.CircuitOpen;
                return false;
            }

            pending.DispatchDate = actualDispatchDate;
            pending.Started = true;
            if (pending.RpmSlot is not null)
            {
                pending.RpmSlot.RequestedAt = startedAt;
                pending.RpmSlot.Started = true;
            }
            dispatchDate = actualDispatchDate;
            failure = AdmissionFailure.None;
            return true;
        }
    }

    private bool Settle(string providerId, Guid reservationId, Settlement settlement, DateTimeOffset failureAt)
    {
        if (!_providers.TryGetValue(providerId, out var state))
        {
            return false;
        }

        lock (state.Sync)
        {
            if (!state.Reservations.TryGetValue(reservationId, out var pending) || !pending.Started)
            {
                return false;
            }

            var isProbe = state.HalfOpenProbeId == reservationId;
            switch (settlement)
            {
                case Settlement.Success:
                    if (pending.CircuitGeneration != state.CircuitGeneration)
                    {
                        state.Usage = IncrementUsage(state.Usage, pending.DispatchDate);
                    }
                    else if (isProbe)
                    {
                        state.Usage = ClearCircuitAfterProbeSuccess(IncrementUsage(state.Usage, pending.DispatchDate));
                        state.CircuitGeneration++;
                    }
                    else if (!state.HalfOpenProbeId.HasValue && !state.Usage.CircuitBreakerUntilUtc.HasValue)
                    {
                        state.Usage = ApplySuccess(state.Usage, pending.DispatchDate);
                    }
                    else
                    {
                        state.Usage = IncrementUsage(state.Usage, pending.DispatchDate);
                    }
                    break;
                case Settlement.Cancellation:
                    state.Usage = IncrementUsage(state.Usage, pending.DispatchDate);
                    break;
                case Settlement.Failure:
                    if (pending.CircuitGeneration != state.CircuitGeneration)
                    {
                        state.Usage = IncrementUsage(state.Usage, pending.DispatchDate);
                        break;
                    }

                    var previousBreakerUntil = state.Usage.CircuitBreakerUntilUtc;
                    state.Usage = isProbe
                        ? ApplyProbeFailure(state.Usage, pending.DispatchDate, failureAt, TimeSpan.FromSeconds(60))
                        : ApplyFailure(state.Usage, pending.DispatchDate, failureAt, 3, TimeSpan.FromSeconds(60));
                    if (isProbe || state.Usage.CircuitBreakerUntilUtc != previousBreakerUntil)
                    {
                        state.CircuitGeneration++;
                    }
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(settlement));
            }
            state.Reservations.Remove(reservationId);
            if (state.HalfOpenProbeId == reservationId)
            {
                state.HalfOpenProbeId = null;
            }

            return true;
        }
    }

    private void Release(string providerId, Guid reservationId)
    {
        if (!_providers.TryGetValue(providerId, out var state))
        {
            return;
        }

        lock (state.Sync)
        {
            if (!state.Reservations.Remove(reservationId, out var pending))
            {
                return;
            }

            if (pending.Started)
            {
                state.Usage = IncrementUsage(state.Usage, pending.DispatchDate);
            }
            else if (pending.RpmSlot is not null)
            {
                state.RequestWindow.Remove(pending.RpmSlot);
            }

            if (state.HalfOpenProbeId == reservationId)
            {
                state.HalfOpenProbeId = null;
            }
        }
    }

    private static SearchQuotaUsage ApplySuccess(SearchQuotaUsage existing, DateOnly occurredOn)
    {
        var incremented = IncrementUsage(existing, occurredOn);
        if (occurredOn < existing.LastResetDate)
        {
            return incremented;
        }

        return incremented with
        {
            ConsecutiveFailures = 0,
            CircuitBreakerUntilUtc = null
        };
    }

    private static SearchQuotaUsage ClearCircuitAfterProbeSuccess(SearchQuotaUsage usage)
        => usage with
        {
            ConsecutiveFailures = 0,
            CircuitBreakerUntilUtc = null
        };

    private static SearchQuotaUsage ApplyProbeFailure(
        SearchQuotaUsage existing,
        DateOnly occurredOn,
        DateTimeOffset failureAt,
        TimeSpan coolDown)
    {
        var incremented = IncrementUsage(existing, occurredOn);
        return incremented with
        {
            ConsecutiveFailures = incremented.ConsecutiveFailures + 1,
            CircuitBreakerUntilUtc = failureAt.Add(coolDown)
        };
    }

    private static SearchQuotaUsage ApplyFailure(
        SearchQuotaUsage existing,
        DateOnly occurredOn,
        DateTimeOffset now,
        int maxConsecutiveFailures,
        TimeSpan? coolDown)
    {
        var incremented = IncrementUsage(existing, occurredOn);
        if (occurredOn < existing.LastResetDate)
        {
            return incremented;
        }

        var failures = incremented.ConsecutiveFailures + 1;
        var breakerUntil = incremented.CircuitBreakerUntilUtc;
        if (failures >= maxConsecutiveFailures)
        {
            breakerUntil = now.Add(coolDown ?? TimeSpan.FromSeconds(60));
        }

        return incremented with
        {
            ConsecutiveFailures = failures,
            CircuitBreakerUntilUtc = breakerUntil
        };
    }

    private static SearchQuotaUsage IncrementUsage(SearchQuotaUsage existing, DateOnly occurredOn)
    {
        var current = occurredOn > existing.LastResetDate
            ? EnsureReset(existing, occurredOn)
            : existing;
        var sameDay = occurredOn == current.LastResetDate;
        var sameMonth = SameMonth(occurredOn, current.LastResetDate);
        return current with
        {
            UsedToday = current.UsedToday + (sameDay ? 1 : 0),
            UsedThisMonth = current.UsedThisMonth + (sameMonth ? 1 : 0),
            TotalUsed = current.TotalUsed + 1
        };
    }

    private static SearchQuotaUsage EnsureReset(SearchQuotaUsage usage, DateOnly today)
    {
        if (today <= usage.LastResetDate)
        {
            return usage;
        }

        var isNewMonth = !SameMonth(usage.LastResetDate, today);
        return usage with
        {
            UsedToday = 0,
            UsedThisMonth = isNewMonth ? 0 : usage.UsedThisMonth,
            LastResetDate = today
        };
    }

    private static bool SameMonth(DateOnly left, DateOnly right)
        => left.Year == right.Year && left.Month == right.Month;

    private static long SaturatingAdd(long value, long addend)
        => value > long.MaxValue - addend ? long.MaxValue : value + addend;

    private static void PruneRequestWindow(ProviderState state, DateTimeOffset now)
    {
        var cutoff = now - TimeSpan.FromMinutes(1);
        state.RequestWindow.RemoveAll(slot => slot.Started && slot.RequestedAt <= cutoff);
    }

    private enum Settlement
    {
        Success,
        Failure,
        Cancellation
    }

    private sealed class ProviderState(SearchQuotaUsage usage)
    {
        public object Sync { get; } = new();
        public SearchQuotaUsage Usage { get; set; } = usage;
        public Dictionary<Guid, PendingReservation> Reservations { get; } = [];
        public List<RequestSlot> RequestWindow { get; } = [];
        public Guid? HalfOpenProbeId { get; set; }
        public long CircuitGeneration { get; set; }
    }

    private sealed class PendingReservation(
        DateOnly dispatchDate,
        RequestSlot? rpmSlot,
        long circuitGeneration,
        SearchQuotaConfig? config)
    {
        public DateOnly DispatchDate { get; set; } = dispatchDate;
        public RequestSlot? RpmSlot { get; } = rpmSlot;
        public long CircuitGeneration { get; } = circuitGeneration;
        public SearchQuotaConfig? Config { get; } = config;
        public bool Started { get; set; }
    }

    private sealed class RequestSlot(DateTimeOffset requestedAt)
    {
        public DateTimeOffset RequestedAt { get; set; } = requestedAt;
        public bool Started { get; set; }
    }
}
