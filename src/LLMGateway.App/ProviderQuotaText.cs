using System.Globalization;

namespace LLMGateway.App;

internal static class ProviderQuotaText
{
    internal static string Percent(decimal percent)
        => percent.ToString("N1", CultureInfo.CurrentCulture) + "%";

    internal static string Credits(bool? unlimited, bool? hasCredits, string? balance)
    {
        if (unlimited == true) return "Credits 无限";
        if (!string.IsNullOrWhiteSpace(balance)) return "Credits 余额 " + balance.Trim();
        return hasCredits == false ? "无可用 Credits" : "Credits 余额未知";
    }

    internal static string AccountInfo(
        string? planType,
        string? limitId,
        string? creditsText,
        string fallback = "")
    {
        var metadata = new List<string>();
        if (!string.IsNullOrWhiteSpace(planType)) metadata.Add("方案 " + planType.Trim());
        if (!string.IsNullOrWhiteSpace(limitId)) metadata.Add("额度桶 " + limitId.Trim());
        if (!string.IsNullOrWhiteSpace(creditsText)) metadata.Add(creditsText);
        return metadata.Count > 0
            ? "账号信息：" + string.Join(" · ", metadata)
            : fallback;
    }

    internal static string RelativeTime(DateTimeOffset timestamp, DateTimeOffset now)
    {
        var elapsed = now - timestamp;
        if (elapsed < TimeSpan.FromSeconds(30)) return "刚刚";
        if (elapsed < TimeSpan.FromMinutes(1)) return Math.Max(1, (int)elapsed.TotalSeconds) + "秒前";
        if (elapsed < TimeSpan.FromHours(1)) return Math.Max(1, (int)elapsed.TotalMinutes) + "分钟前";
        if (elapsed < TimeSpan.FromDays(1)) return Math.Max(1, (int)elapsed.TotalHours) + "小时前";
        if (elapsed < TimeSpan.FromDays(30)) return Math.Max(1, (int)elapsed.TotalDays) + "天前";
        return timestamp.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.CurrentCulture);
    }

    internal static string UpdatedAtRelative(DateTimeOffset fetchedAt, DateTimeOffset now)
        => "（更新于 " + RelativeTime(fetchedAt, now) + "）";

    internal static string UpdatedAt(DateTimeOffset fetchedAt)
        => "（更新时间：" + fetchedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture) + "）";

    internal static string CachedTimestamp(DateTimeOffset fetchedAt, DateTimeOffset now)
    {
        var localFetched = fetchedAt.ToLocalTime();
        var localNow = now.ToLocalTime();
        var format = localFetched.Date == localNow.Date
            ? "HH:mm"
            : localFetched.Year == localNow.Year
                ? "MM-dd HH:mm"
                : "yyyy-MM-dd HH:mm";
        return "（缓存于 " + localFetched.ToString(format, CultureInfo.CurrentCulture) + "）";
    }

    internal static string ResetCountdown(DateTimeOffset resetAt, DateTimeOffset now)
    {
        var remaining = resetAt - now;
        var countdown = "即将重置";
        if (remaining > TimeSpan.Zero)
        {
            var totalMinutes = Math.Max(1L, (long)Math.Ceiling(remaining.TotalMinutes));
            var days = totalMinutes / (24L * 60L);
            var hours = totalMinutes % (24L * 60L) / 60L;
            var minutes = totalMinutes % 60L;
            countdown = days > 0 ? $"{days}天{hours}小时{minutes}分"
                : hours > 0 ? $"{hours}小时{minutes}分" : $"{minutes}分";
        }
        return $"下次重置:{countdown}（{resetAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)}）";
    }
}
