namespace LLMGateway.Core.Search;

/// <summary>
/// 经过调度决策评估后的搜索候选源。
/// </summary>
public sealed record SearchCandidate(
    SearchProviderConfig Config,
    SearchQuotaUsage Usage,
    bool IsExceeded,
    bool IsCircuitBroken);

/// <summary>
/// 纯领域搜索路由与候选源决策器。
/// </summary>
public static class SearchRouter
{
    private static readonly Random Rnd = Random.Shared;

    /// <summary>
    /// 根据设定的调度策略、配额状态和健康熔断状态，对可用的搜索上游进行排序和筛选。
    /// 返回按执行优先级排序的可用候选列表（超额或熔断的源将被排至末尾或过滤）。
    /// </summary>
    public static IReadOnlyList<SearchCandidate> SelectCandidates(
        IReadOnlyList<SearchProviderConfig> providers,
        IReadOnlyDictionary<string, SearchQuotaUsage> usages,
        SearchRoutingStrategy strategy,
        DateOnly today,
        DateTimeOffset now)
    {
        var enabled = providers.Where(p => p.Enabled).ToList();
        if (enabled.Count == 0)
        {
            return Array.Empty<SearchCandidate>();
        }

        var candidatePool = enabled.Select(config =>
        {
            var usage = usages.TryGetValue(config.Id, out var u)
                ? u
                : new SearchQuotaUsage(config.Id, 0, 0, 0, today);

            var exceeded = usage.IsQuotaExceeded(config.Quota, today);
            var broken = usage.IsCircuitBroken(now);
            return new SearchCandidate(config, usage, exceeded, broken);
        }).ToList();

        // 区分健康可用节点与降级不可用节点
        var available = candidatePool.Where(c => !c.IsExceeded && !c.IsCircuitBroken).ToList();
        var unavailable = candidatePool.Where(c => c.IsExceeded || c.IsCircuitBroken).ToList();

        List<SearchCandidate> sortedAvailable;

        switch (strategy)
        {
            case SearchRoutingStrategy.PriorityFailover:
            case SearchRoutingStrategy.QuotaRollover:
                // 优先级降级 & 配额轮换：按 Priority 升序（数字越小越优先），相同按 Name
                sortedAvailable = available
                    .OrderBy(c => c.Config.Priority)
                    .ThenBy(c => c.Config.Name)
                    .ToList();
                break;

            case SearchRoutingStrategy.CostFirst:
                // 免费优先/成本优化：CostPerSearch 为 null 或 0 视为免费排最前，其次按 CostPerSearch 升序
                sortedAvailable = available
                    .OrderBy(c => c.Config.CostPerSearch ?? 0m)
                    .ThenBy(c => c.Config.Priority)
                    .ToList();
                break;

            case SearchRoutingStrategy.WeightedRandom:
                // 权重比例随机：按权重加权乱序洗牌
                sortedAvailable = WeightedShuffle(available);
                break;

            case SearchRoutingStrategy.RaceSpeed:
                // 竞速模式：全部健康节点同时作为竞速候选
                sortedAvailable = available
                    .OrderBy(c => c.Config.Priority)
                    .ToList();
                break;

            default:
                sortedAvailable = available;
                break;
        }

        // 可用节点在前，降级节点在后作为备选（防止全量超额时彻底无可用路径）
        var result = new List<SearchCandidate>(sortedAvailable.Count + unavailable.Count);
        result.AddRange(sortedAvailable);
        result.AddRange(unavailable);
        return result;
    }

    private static List<SearchCandidate> WeightedShuffle(List<SearchCandidate> candidates)
    {
        if (candidates.Count <= 1)
        {
            return new List<SearchCandidate>(candidates);
        }

        var pool = new List<SearchCandidate>(candidates);
        var result = new List<SearchCandidate>(candidates.Count);

        while (pool.Count > 0)
        {
            var totalWeight = pool.Sum(c => Math.Max(1, c.Config.Weight));
            var roll = Rnd.Next(totalWeight);
            var cumulative = 0;
            var selectedIndex = 0;

            for (var i = 0; i < pool.Count; i++)
            {
                cumulative += Math.Max(1, pool[i].Config.Weight);
                if (roll < cumulative)
                {
                    selectedIndex = i;
                    break;
                }
            }

            result.Add(pool[selectedIndex]);
            pool.RemoveAt(selectedIndex);
        }

        return result;
    }
}
