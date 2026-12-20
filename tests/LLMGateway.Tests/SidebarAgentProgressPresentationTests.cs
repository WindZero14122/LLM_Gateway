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

    [Fact]
    public void Task_tab_is_in_the_strip_and_uses_a_full_height_inline_scroll_page()
    {
        var root = FindRoot();
        var app = Path.Combine(root, "src", "LLMGateway.App");
        var xaml = XDocument.Load(Path.Combine(app, "InspirationWindow.xaml"));
        XNamespace names = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string id) => Assert.Single(xaml.Descendants(), x => (string?)x.Attribute(names + "Name") == id);
        var button = Named("AgentProgressTabButton");
        Assert.Equal("ToggleButton", button.Name.LocalName);
        Assert.Equal(Named("TabStripPanel"), button.Parent);
        Assert.DoesNotContain(button.Descendants(), x => x.Name.LocalName.Contains("Flyout", StringComparison.Ordinal));
        Assert.Contains(Named("AgentProgressBadge"), button.Descendants());

        var scroll = Named("AgentProgressScroll");
        Assert.Equal(Named("PageSlideHost"), scroll.Parent);
        Assert.Equal("Collapsed", (string?)scroll.Attribute("Visibility"));
        Assert.Equal("Stretch", (string?)scroll.Attribute("HorizontalContentAlignment"));
        Assert.Equal("Disabled", (string?)scroll.Attribute("HorizontalScrollMode"));
        Assert.Equal("Auto", (string?)scroll.Attribute("VerticalScrollBarVisibility"));
        Assert.Null(scroll.Attribute("MaxHeight"));
        Assert.Equal("SidebarAgentProgressPanel", (string?)scroll.Attribute("AutomationProperties.AutomationId"));
        var content = Named("AgentProgressPanel");
        Assert.Equal("StackPanel", content.Name.LocalName);
        Assert.Same(scroll, content.Parent);
        Assert.Equal("12,12,12,20", (string?)content.Attribute("Margin"));
        Assert.Null(content.Attribute("Background"));
        Assert.Null(content.Attribute("BorderBrush"));
        Assert.Null(content.Attribute("Padding"));

        var appXaml = XDocument.Load(Path.Combine(app, "App.xaml"));
        var w = appXaml.Root!.Name.Namespace;
        var taskStyle = Assert.Single(appXaml.Descendants(w + "Style"),
            node => (string?)node.Attribute(names + "Key") == "SidebarAgentProgressTaskCardStyle");
        var setters = taskStyle.Elements(w + "Setter").ToDictionary(node => (string)node.Attribute("Property")!,
            node => (string)node.Attribute("Value")!);
        Assert.Equal("{ThemeResource ControlFillColorSecondaryBrush}", setters["Background"]);
        Assert.Equal("{ThemeResource CardStrokeColorDefaultBrush}", setters["BorderBrush"]);
        Assert.Equal("1", setters["BorderThickness"]);
        Assert.Equal("9,7", setters["Padding"]);

        var host = File.ReadAllText(Path.Combine(app, "InspirationWindow.xaml.cs"));
        Assert.Contains("UpdateAgentProgressHost(isVisible && !isMinimized && !isOffscreen)", host);
        Assert.Contains("UpdateAgentProgressPage(tab == SidebarTab.Tasks)", host);
        Assert.Contains("CloseAgentProgress();", host);

        var refresh = File.ReadAllText(Path.Combine(app, "InspirationWindow.AgentProgress.cs"));
        Assert.Contains("_agentProgressHostVisible && !_hiddenSidebarTabs.Contains(SidebarTab.Tasks)", refresh);
        Assert.Contains("Style = (Style)Application.Current.Resources[\"SidebarAgentProgressTaskCardStyle\"]", refresh);
        Assert.Contains("Margin = new Thickness(row.Depth * 12, 0, 0, 0),", refresh);
        Assert.DoesNotContain("Spacing = 4, Margin", refresh);
        Assert.Contains("card.Loaded += AgentProgressCard_Loaded", refresh);
        Assert.Contains("card.ActualThemeChanged += AgentProgressCard_ActualThemeChanged", refresh);
        Assert.Contains("card.Unloaded += AgentProgressCard_Unloaded", refresh);
        Assert.Contains("AgentProgressTaskList.Children.OfType<Border>()", refresh);
        Assert.Contains("MaterialSurface.Apply(card, state, floating: false, liquidGlassOnly: true)", refresh);
        Assert.Contains("ApplyAgentProgressCardMaterials(state);", host);
        Assert.DoesNotContain("MaterialSurface.Apply(AgentProgressPanel", refresh);
        Assert.DoesNotContain("MaterialSurface.Apply(AgentProgressPanel", host);
        var updateBadgeAt = refresh.IndexOf("AgentProgressBadge.Text = view.Count", StringComparison.Ordinal);
        var selectionGateAt = refresh.IndexOf("if (_selectedTab != SidebarTab.Tasks", StringComparison.Ordinal);
        Assert.True(updateBadgeAt >= 0 && selectionGateAt > updateBadgeAt,
            "The badge must update before page rendering is gated by selection.");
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
