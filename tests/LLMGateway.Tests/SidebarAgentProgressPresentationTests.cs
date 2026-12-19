using LLMGateway.App;
using LLMGateway.Core.AgentProgress;
using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class SidebarAgentProgressPresentationTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Disabled_missing_and_empty_boards_are_distinct_and_do_not_show_markers()
    {
        var item = Item(Guid.NewGuid(), null);
        var disabled = SidebarAgentProgressPresentation.Project(new(false, 1, Now, [item]));
        var missing = SidebarAgentProgressPresentation.Project(null);
        var empty = SidebarAgentProgressPresentation.Project(new(true, 1, Now, []));
        Assert.Equal("\u672a\u5f00\u542f\u4efb\u52a1\u72b6\u6001\u63a5\u6536\u3002", disabled.Hint);
        Assert.Equal("\u4efb\u52a1\u72b6\u6001\u6e90\u4e0d\u53ef\u7528", missing.Hint);
        Assert.Equal("\u6682\u65e0\u8fdb\u884c\u4e2d\u7684\u4efb\u52a1", empty.Hint);
        Assert.All(new[] { disabled, missing, empty }, x =>
        {
            Assert.Empty(x.Rows);
            Assert.Empty(x.Count);
            Assert.Empty(x.LastUpdate);
        });
    }

    [Fact]
    public void Parent_precedes_child_and_completed_rows_disappear_with_next_snapshot()
    {
        var mainId = Guid.NewGuid();
        var parent = Item(mainId, null) with
        {
            Role = AgentProgressRole.Coordinator, Label = "\u4fa7\u8fb9\u680f\u4efb\u52a1",
            RequestedModel = AgentProgressModel.Gpt63Astra, RequestedEffort = AgentProgressEffort.High,
        };
        var child = Item(Guid.NewGuid(), mainId) with
        {
            Label = "\u7a84\u7a97\u53e3\u9a8c\u6536", Stage = AgentProgressStage.Checking, UpdatedAtUtc = Now.AddSeconds(30),
            RequestedModel = AgentProgressModel.Gpt62Sol, RequestedEffort = AgentProgressEffort.Medium,
        };
        var view = SidebarAgentProgressPresentation.Project(new(true, 1, Now, [child, parent]));
        Assert.Equal("2", view.Count);
        Assert.Equal("\u4fa7\u8fb9\u680f\u4efb\u52a1", view.Rows[0].Title);
        Assert.Equal(0, view.Rows[0].Depth);
        Assert.Equal("\u7a84\u7a97\u53e3\u9a8c\u6536", view.Rows[1].Title);
        Assert.Equal(1, view.Rows[1].Depth);
        Assert.Equal("\u9a8c\u8bc1\u4e2d", view.Rows[1].Status);
        Assert.Equal("GPT\u20116.2 Sol \u00b7 Medium\uff08\u6d3e\u5355\uff09", view.Rows[1].Request);
        Assert.StartsWith("\u6700\u540e\u66f4\u65b0 ", view.LastUpdate);
        var childFinished = SidebarAgentProgressPresentation.Project(new(true, 2, Now, [parent]));
        Assert.Equal("1", childFinished.Count);
        Assert.DoesNotContain(childFinished.Rows, x => x.Title == "\u7a84\u7a97\u53e3\u9a8c\u6536");
        Assert.Empty(SidebarAgentProgressPresentation.Project(new(true, 3, Now, [])).Count);
    }

    [Fact]
    public void Stale_rows_never_inflate_running_count_and_untrusted_labels_fall_back()
    {
        var item = Item(Guid.NewGuid(), Guid.NewGuid()) with
        {
            IsStale = true, Label = "Bad\nLabel", RequestedModel = AgentProgressModel.Inherited,
        };
        var view = SidebarAgentProgressPresentation.Project(new(true, 1, Now, [item]));
        Assert.Empty(view.Count);
        Assert.Contains("\u4e45\u672a\u66f4\u65b0", view.Hint);
        var row = Assert.Single(view.Rows);
        Assert.Equal("\u5f85\u66f4\u65b0", row.Status);
        Assert.Equal("\u7f51\u5173", row.Title);
        Assert.Equal("\u7ee7\u627f\u6a21\u578b \u00b7 \u5f3a\u5ea6\u672a\u8bb0\u5f55\uff08\u6d3e\u5355\uff09", row.Request);
    }

    [Theory]
    [InlineData(352, 320)]
    [InlineData(600, 420)]
    [InlineData(160, 128)]
    [InlineData(0, 300)]
    public void Panel_width_is_bounded_in_narrow_and_wide_sidebars(double width, double expected) =>
        Assert.Equal(expected, SidebarAgentProgressPresentation.PanelWidth(width));

    [Fact]
    public void Task_badge_is_outside_reorderable_tabs_and_has_theme_and_keyboard_flyout_structure()
    {
        var file = FindRoot();
        var xaml = XDocument.Load(Path.Combine(file, "src", "LLMGateway.App", "InspirationWindow.xaml"));
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string id) => Assert.Single(xaml.Descendants(), x => (string?)x.Attribute(names + "Name") == id);
        var button = Named("AgentProgressButton");
        Assert.Equal("Button", button.Name.LocalName);
        Assert.NotEqual(Named("TabStripPanel"), button.Parent);
        Assert.Contains(Named("AgentProgressFlyout"), button.Descendants());
        Assert.Contains("ThemeResource", (string)Named("AgentProgressPanel").Attribute("Background")!);
        Assert.Equal("Disabled", (string?)Named("AgentProgressScroll").Attribute("HorizontalScrollMode"));
        var host = File.ReadAllText(Path.Combine(file, "src", "LLMGateway.App", "InspirationWindow.xaml.cs"));
        Assert.Contains("UpdateAgentProgressHost(isVisible && !isMinimized && !isOffscreen)", host);
        Assert.Contains("CloseAgentProgress();", host);
    }

    private static AgentProgressItem Item(Guid id, Guid? parent) =>
        new(id, parent, AgentProgressCategory.Gateway, AgentProgressRole.Test, AgentProgressStage.Working,
            Now.AddMinutes(-1), Now, false, null, AgentProgressModel.Unknown, AgentProgressEffort.Unknown);

    private static string FindRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "LLMGateway.slnx")))
            current = current.Parent;
        return current?.FullName ?? throw new DirectoryNotFoundException();
    }
}
