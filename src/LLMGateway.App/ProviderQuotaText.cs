using System.Globalization;

namespace LLMGateway.App;

internal static class ProviderQuotaText
{
    internal static string UpdatedAt(DateTimeOffset fetchedAt)
        => $"（更新时间：{fetchedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.CurrentCulture)}）";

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
