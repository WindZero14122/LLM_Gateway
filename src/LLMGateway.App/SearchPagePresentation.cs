using System.Text.Json;
using LLMGateway.Core.Search;

namespace LLMGateway.App;

/// <summary>Search-page copy only. Keep response details available without auto-opening links.</summary>
internal static class SearchPagePresentation
{
    internal static string DescribeResponse(int statusCode, string body)
    {
        if (statusCode is < 200 or >= 300)
        {
            return statusCode switch
            {
                401 => "请在 Key 页确认有可用的本地 API Key。",
                403 => "请确认已开启搜索中转。",
                429 => "调用次数已达上限，请稍后重试或检查搜索源额度。",
                502 => "搜索源请求失败，请在搜索源页测试连接。",
                504 => "搜索源响应超时，请稍后重试。",
                503 => "暂无可用搜索源。请在搜索源页检查启用状态和额度。",
                _ => "可展开原始响应查看详情。"
            };
        }

        try
        {
            if (JsonSerializer.Deserialize<SearchResponse>(body)?.Results is { } results)
            {
                if (results.Count == 0) return "没有找到结果，试试其他关键词。";
                return string.Join(Environment.NewLine + Environment.NewLine, results.Take(5).Select((item, index) =>
                    $"{index + 1}. {item?.Title}{Environment.NewLine}{item?.Snippet}{Environment.NewLine}{item?.Url}".TrimEnd()));
            }
        }
        catch (JsonException)
        {
            // The raw response remains available even when an older gateway returns a different shape.
        }

        return "已收到响应，展开下方内容查看详情。";
    }
}
