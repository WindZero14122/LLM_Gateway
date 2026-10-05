using LLMGateway.Core.Antigravity;

namespace LLMGateway.Core.OAuth;

/// <summary>
/// 纯函数与核心算法：处理 OAuth 额度观测的分段、容差匹配、候选区间选择与分级成本汇总。
/// </summary>
public static class OAuthQuotaReferenceCalculator
{
    /// <summary>
    /// 重置时间漂移的最大容忍秒数。
    /// 在 30 秒容差内，视为同一配额周期，避免上游服务端毫秒级或秒级漂移导致分段截断。
    /// </summary>
    public const int MaxResetDriftSeconds = 30;

    /// <summary>
    /// 判定两次观测是否属于同一配额周期（Epoch）。
    /// </summary>
    public static bool SameMeasurementEpoch(
        int? leftMinutes,
        DateTimeOffset? leftReset,
        int? rightMinutes,
        DateTimeOffset? rightReset)
    {
        if (leftMinutes != rightMinutes) return false;

        if (leftReset is { } lr && rightReset is { } rr)
        {
            return Math.Abs((lr - rr).TotalSeconds) <= MaxResetDriftSeconds;
        }

        return leftReset is null && rightReset is null;
    }

    /// <summary>
    /// 对按时间排序好的点位切分为连续周期段。
    /// 当重置时间变更或额度使用百分比发生非正常倒退（证明发生了周期重置）时切断。
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<T>> SplitIntoSegments<T>(
        IEnumerable<T> items,
        Func<T, (decimal UsedPercent, int? WindowMinutes, DateTimeOffset? ResetsAtUtc, DateTimeOffset FetchedAtUtc)> selector)
    {
        var result = new List<IReadOnlyList<T>>();
        var current = new List<T>();
        DateTimeOffset? segmentAnchorReset = null;
        decimal? previousUsed = null;
        DateTimeOffset? previousFetched = null;
        int? segmentWindowMinutes = null;

        foreach (var item in items)
        {
            var (used, minutes, reset, fetched) = selector(item);
            if (previousFetched is { } prevFetch && fetched <= prevFetch)
            {
                continue; // 忽略乱序或重复点
            }

            var needsSplit = false;
            if (current.Count > 0)
            {
                if (!SameMeasurementEpoch(segmentWindowMinutes, segmentAnchorReset, minutes, reset))
                {
                    needsSplit = true;
                }
                else if (used < previousUsed)
                {
                    // 比例回落说明发生重置
                    needsSplit = true;
                }
            }

            if (needsSplit)
            {
                if (current.Count > 0)
                {
                    result.Add(current.ToArray());
                    current.Clear();
                }
                segmentAnchorReset = reset;
                segmentWindowMinutes = minutes;
            }
            else if (current.Count == 0)
            {
                segmentAnchorReset = reset;
                segmentWindowMinutes = minutes;
            }

            current.Add(item);
            previousUsed = used;
            previousFetched = fetched;
        }

        if (current.Count > 0)
        {
            result.Add(current.ToArray());
        }

        return result;
    }
}
