using System.Collections.Concurrent;
using LLMGateway.Core.Search;

namespace LLMGateway.Server.Search;

/// <summary>
/// 内存中的线程安全搜索配额与熔断状态管理器。
/// </summary>
public sealed class SearchQuotaManager
{
    private readonly ConcurrentDictionary<string, SearchQuotaUsage> _usages = new(StringComparer.OrdinalIgnoreCase);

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
        foreach (var (k, v) in _usages)
        {
            dict[k] = EnsureReset(v, today);
        }
        return dict;
    }

    /// <summary>
    /// 初始化从持久化仓储加载的状态。
    /// </summary>
    public void LoadInitial(IEnumerable<SearchQuotaUsage> usages, DateOnly today)
    {
        foreach (var u in usages)
        {
            _usages[u.ProviderId] = EnsureReset(u, today);
        }
    }

    /// <summary>
    /// 成功调用后记录一次配额使用。
    /// </summary>
    public SearchQuotaUsage RecordSuccess(string providerId, DateOnly today)
    {
        return _usages.AddOrUpdate(
            providerId,
            id => new SearchQuotaUsage(id, 1, 1, 1, today, ConsecutiveFailures: 0, CircuitBreakerUntilUtc: null),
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

    /// <summary>
    /// 失败调用后记录失败并判断是否需要熔断冷却。
    /// </summary>
    public SearchQuotaUsage RecordFailure(string providerId, DateOnly today, DateTimeOffset now, int maxConsecutiveFailures = 3, TimeSpan? coolDown = null)
    {
        var effectiveCooldown = coolDown ?? TimeSpan.FromSeconds(60);

        return _usages.AddOrUpdate(
            providerId,
            id => new SearchQuotaUsage(id, 0, 0, 0, today, ConsecutiveFailures: 1, CircuitBreakerUntilUtc: null),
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
