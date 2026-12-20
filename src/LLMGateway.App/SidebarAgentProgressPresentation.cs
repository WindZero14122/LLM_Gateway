using LLMGateway.Core.AgentProgress;

namespace LLMGateway.App;

internal sealed record SidebarAgentProgressRow(string Title, string Role, string Request, string Status, string Timestamp, int Depth);

internal sealed record SidebarAgentProgressView(
    string Count, string Hint, string LastUpdate, IReadOnlyList<SidebarAgentProgressRow> Rows);

internal static class SidebarAgentProgressPresentation
{
    internal static SidebarAgentProgressView Project(AgentProgressSnapshot? snapshot,
        AgentProgressOAuthCatalogSnapshot? catalog = null)
    {
        if (snapshot is null)
            return new("", "\u4efb\u52a1\u72b6\u6001\u6e90\u4e0d\u53ef\u7528", "", []);
        if (!snapshot.Enabled)
            return new("", "\u672a\u5f00\u542f\u4efb\u52a1\u72b6\u6001\u63a5\u6536\u3002", "", []);

        var items = snapshot.Items
            .Where(item => Enum.IsDefined(item.Category) && Enum.IsDefined(item.Role) && Enum.IsDefined(item.Stage))
            .GroupBy(item => item.Id)
            .Where(group => group.Key != Guid.Empty && group.Count() == 1)
            .Select(group => group.Single())
            .ToArray();
        if (items.Length == 0)
            return new("", "\u6682\u65e0\u8fdb\u884c\u4e2d\u7684\u4efb\u52a1", "", []);

        var ids = items.Select(item => item.Id).ToHashSet();
        var groups = items
            .Where(item => item.ParentId.HasValue && item.ParentId != item.Id)
            .ToLookup(item => item.ParentId!.Value);
        var visited = new HashSet<Guid>();
        var output = new List<SidebarAgentProgressRow>(items.Length);
        var ordered = items.OrderByDescending(x => x.UpdatedAtUtc).ThenBy(x => x.StartedAtUtc).ThenBy(x => x.Id);
        foreach (var group in ordered.Where(item => item.ParentId is null || !ids.Contains(item.ParentId.Value)))
            Append(group, 0);
        foreach (var orphan in ordered)
            Append(orphan, 0);

        var live = items.Count(item => !item.IsStale);
        return new(
            live == 0 ? "" : live > 99 ? "99+" : live.ToString(System.Globalization.CultureInfo.InvariantCulture),
            live == 0 ? "\u4efb\u52a1\u72b6\u6001\u4e45\u672a\u66f4\u65b0\uff0c\u4e0d\u80fd\u786e\u8ba4\u4ecd\u5728\u8fd0\u884c\u3002" :
                live < items.Length ? "\u90e8\u5206\u4efb\u52a1\u72b6\u6001\u4e45\u672a\u66f4\u65b0\u3002" : "",
            "\u6700\u540e\u66f4\u65b0 " + LocalTime(items.Max(item => item.UpdatedAtUtc)),
            output);

        void Append(AgentProgressItem item, int depth)
        {
            if (!visited.Add(item.Id)) return;
            output.Add(new(
                SafeLabel(item.Label) ?? Category(item.Category),
                Category(item.Category) + " \u00b7 " + Role(item.Role),
                Requested(item.RequestedModel, item.RequestedEffort, item.RequestedModelId, catalog),
                item.IsStale ? "\u5f85\u66f4\u65b0" : Stage(item.Stage),
                LocalTime(item.UpdatedAtUtc),
                Math.Min(depth, 2)));
            foreach (var child in groups[item.Id].OrderBy(x => x.StartedAtUtc).ThenBy(x => x.Id))
                Append(child, depth + 1);
        }
    }

    private static string? SafeLabel(string? value)
    {
        var label = value?.Trim();
        return string.IsNullOrEmpty(label) || label.Length > 80 || label.Any(ch =>
            char.IsControl(ch) || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format)
            ? null : label;
    }

    private static string Requested(AgentProgressModel model, AgentProgressEffort effort, string? requestedId,
        AgentProgressOAuthCatalogSnapshot? catalog)
    {
        var modelLabel = model switch
        {
            AgentProgressModel.Gpt63Astra => "GPT\u20116.3 Astra",
            AgentProgressModel.Gpt62Sol => "GPT\u20116.2 Sol",
            AgentProgressModel.Inherited => "\u7ee7\u627f\u6a21\u578b",
            _ => "\u6a21\u578b\u672a\u8bb0\u5f55",
        };
        if (model == AgentProgressModel.Unknown && AgentProgressModelId.Normalize(requestedId) is { } id)
        {
            if (catalog?.Names.TryGetValue(id, out var name) == true)
                modelLabel = name ?? id;
            else if (catalog?.HasCatalog != true && AgentProgressModelId.CanShowUnverified(id))
                modelLabel = id + "\uff08\u6d3e\u5355 ID\uff0c\u672a\u6838\u5bf9\u76ee\u5f55\uff09";
        }
        var effortLabel = effort switch
        {
            AgentProgressEffort.Low => "Low",
            AgentProgressEffort.Medium => "Medium",
            AgentProgressEffort.High => "High",
            AgentProgressEffort.XHigh => "XHigh",
            AgentProgressEffort.Inherited => "\u7ee7\u627f\u5f3a\u5ea6",
            _ => "\u5f3a\u5ea6\u672a\u8bb0\u5f55",
        };
        return modelLabel + " \u00b7 " + effortLabel + "\uff08\u6d3e\u5355\uff09";
    }

    private static string LocalTime(DateTimeOffset utc) =>
        utc.ToLocalTime().ToString("MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);

    private static string Category(AgentProgressCategory value) => value switch
    {
        AgentProgressCategory.Gateway => "\u7f51\u5173",
        AgentProgressCategory.Drive => "\u7f51\u76d8",
        AgentProgressCategory.Enhance => "Enhance",
        _ => "\u5176\u4ed6"
    };

    private static string Role(AgentProgressRole value) => value switch
    {
        AgentProgressRole.Coordinator => "\u4e3b\u52a9\u624b",
        AgentProgressRole.Frontend => "\u524d\u7aef",
        AgentProgressRole.BackendAnalysis => "\u540e\u7aef\u5206\u6790",
        AgentProgressRole.BackendImplementation => "\u540e\u7aef\u5b9e\u65bd",
        AgentProgressRole.Reviewer => "\u72ec\u7acb\u590d\u5ba1",
        AgentProgressRole.Test => "\u6d4b\u8bd5",
        _ => ""
    };

    private static string Stage(AgentProgressStage value) => value switch
    {
        AgentProgressStage.Working => "\u8fdb\u884c\u4e2d",
        AgentProgressStage.Checking => "\u9a8c\u8bc1\u4e2d",
        AgentProgressStage.Blocked => "\u53d7\u963b",
        _ => ""
    };
}
