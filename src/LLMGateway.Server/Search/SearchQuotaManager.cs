using System.Collections.Concurrent;
using LLMGateway.Core.Search;

namespace LLMGateway.Server.Search;

/// <summary>
/// 内存中的线程安全搜索配额、RPM 与熔断状态管理器。
/// </summary>
public sealed class SearchQuotaManager
{
    private readonly ConcurrentDictionary<string, SearchQuotaUsage> _usages = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _requestWindows = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _windowLock = new();

    public SearchQuotaUsage GetUsage(string providerId, DateOnly today)
    {
        return _usages.AddOrUpdate(
            providerId,
            id => new SearchQuotaUsage(id, 0, 0, 0, today),
            (id, existing) => EnsureReset(existing, today));
    }

    public IReadOnlyDictionary<string, SearchQuotaUsage> GetAllUsages(DateOnly today)
    {
        var dict = new Dictionary<string, SearchQuotaUsage>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in _usages.Keys)
        {
            // GetUsage performs the reset through ConcurrentDictionary.AddOrUpdate,
            // so a concurrent success/failure cannot be overwritten by a stale snapshot.
            dict[key] = GetUsage(key, today);
        }

        return dict;
    }

    /// <summary>初始化从持久化仓储加载的状态。</summary>
    public void LoadInitial(IEnumerable<SearchQuotaUsage> usages, DateOnly today)
    {
        foreach (var usage in usages)
        {
            _usages[usage.ProviderId] = EnsureReset(usage, today);
        }
    }

    /// <summary>
    /// 尝试预占一次搜索请求的 RPM 名额。预占发生在真正发起上游请求前，
    /// 因此失败请求和竞速中的并发请求也不会绕过每分钟限制。
    /// </summary>
    public bool TryAcquireRequest(string providerId, SearchQuotaConfig? config, DateTimeOffset now)
    {
        if (config?.RequestsPerMinute is not int limit)
        {
            return true;
        }

        if (limit <= 0)
        {
            return false;
        }

        lock (_windowLock)
        {
            var window = _requestWindows.GetOrAdd(providerId, static _ => new Queue<DateTimeOffset>());
            var cutoff = now - TimeSpan.FromMinutes(1);
            while (window.Count > 0 && window.Peek() <= cutoff)
            {
                window.Dequeue();
            }

            if (window.Count >= limit)
            {
                return false;
            }

            window.Enqueue(now);
            return true;
        }
    }

    /// <summary>成功调用后记录一次日/月/总配额使用。</summary>
    public SearchQuotaUsage RecordSuccess(string providerId, DateOnly today)
    {
        return _usages.AddOrUpdate(
            providerId,
            id => new SearchQuotaUsage(id, 1, 1, 1, today),
            (id, existing) =>
            {
                var refreshed = EnsureReset(existing, today);
                return refreshed with
                {
                    UsedToday = refreshed.UsedToday + 1,
                    UsedThisMonth = refreshed.UsedThisMonth + 1,
                    TotalUsed = refreshed.TotalUsed + 1,
                    ConsecutiveFailures = 0,
                    CircuitBreakerUntilUtc = null
                };
            });
    }

    /// <summary>失败调用后记录失败并判断是否需要熔断冷却。</summary>
    public SearchQuotaUsage RecordFailure(
        string providerId,
        DateOnly today,
        DateTimeOffset now,
        int maxConsecutiveFailures = 3,
        TimeSpan? coolDown = null)
    {
        var effectiveCooldown = coolDown ?? TimeSpan.FromSeconds(60);

        return _usages.AddOrUpdate(
            providerId,
            id => new SearchQuotaUsage(id, 0, 0, 0, today, ConsecutiveFailures: 1),
            (id, existing) =>
            {
                var refreshed = EnsureReset(existing, today);
                var newFailures = refreshed.ConsecutiveFailures + 1;
                DateTimeOffset? brokenUntil = refreshed.CircuitBreakerUntilUtc;

                if (newFailures >= maxConsecutiveFailures)
                {
                    brokenUntil = now.Add(effectiveCooldown);
                }

                return refreshed with
                {
                    ConsecutiveFailures = newFailures,
                    CircuitBreakerUntilUtc = brokenUntil
                };
            });
    }

    private static SearchQuotaUsage EnsureReset(SearchQuotaUsage usage, DateOnly today)
    {
        if (usage.LastResetDate == today)
        {
            return usage;
        }

        var isNewMonth = usage.LastResetDate.Year != today.Year || usage.LastResetDate.Month != today.Month;
        return usage with
        {
            UsedToday = 0,
            UsedThisMonth = isNewMonth ? 0 : usage.UsedThisMonth,
            LastResetDate = today
        };
    }
}
