using System.Text.Json;
using System.Xml.Linq;
using LLMGateway.App;
using LLMGateway.Core.Search;

namespace LLMGateway.Tests;

public sealed class SearchPagePresentationTests
{
    [Fact]
    public void PreviewUsesContractFieldsAndCapsDisplayedResults()
    {
        var results = Enumerable.Range(1, 6).Select(i => new SearchResultItem(
            $"标题{i}", $"https://example.invalid/{i}", $"摘要{i}", RawContent: "raw-only")).ToArray();
        var json = JsonSerializer.Serialize(new SearchResponse("演示", results));

        var preview = SearchPagePresentation.DescribeResponse(200, json);

        Assert.Contains("1. 标题1", preview);
        Assert.Contains("摘要5", preview);
        Assert.Contains("https://example.invalid/5", preview);
        Assert.DoesNotContain("标题6", preview);
        Assert.DoesNotContain("raw-only", preview);
    }

    [Theory]
    [InlineData(200, """{"results":[]}""", "没有找到结果")]
    [InlineData(200, """{"unknown":true}""", "展开")]
    [InlineData(200, "{", "展开")]
    [InlineData(401, "diagnostic-only", "API Key")]
    [InlineData(403, "diagnostic-only", "中转")]
    [InlineData(429, "diagnostic-only", "额度")]
    [InlineData(502, "diagnostic-only", "连接")]
    [InlineData(503, "diagnostic-only", "搜索源")]
    [InlineData(504, "diagnostic-only", "超时")]
    [InlineData(500, "diagnostic-only", "原始响应")]
    public void PreviewHandlesNoResultsUnexpectedResponsesAndFailures(int code, string body, string hint)
    {
        var preview = SearchPagePresentation.DescribeResponse(code, body);
        Assert.Contains(hint, preview);
        Assert.DoesNotContain("diagnostic-only", preview);
    }

    [Fact]
    public void SearchKeepsLazyLoadingAndAllRoutingStrategiesWithSeparateAccessibleTasks()
    {
        var page = XDocument.Load(Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App", "MainPage.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var section = page.Descendants().Single(n => n.Attribute(x + "Name")?.Value == "SearchSection");
        XElement Find(string id) => section.Descendants().Single(n => n.Attribute("AutomationProperties.AutomationId")?.Value == id);
        Assert.Contains("SearchSectionState.IsLoaded", section.Attribute(x + "Load")!.Value);
        Assert.Equal("sources", Find("SearchSourcesTab").Attribute("Tag")?.Value);
        Assert.Equal("access", Find("SearchAccessTab").Attribute("Tag")?.Value);
        Assert.Equal(Enum.GetNames<SearchRoutingStrategy>(),
            Find("SearchStrategyComboBox").Elements().Select(item => item.Attribute("Tag")!.Value));
        Assert.Equal("AddSearchProviderButton_Click", Find("AddSearchProviderButton").Attribute("Click")?.Value);
        Assert.Equal("ViewSearchMcpConfigButton_Click", Find("SearchMcpConfigButton").Attribute("Click")?.Value);
        Assert.Equal("SearchTestQueryBox_KeyDown", Find("SearchTestQueryBox").Attribute("KeyDown")?.Value);
        Assert.DoesNotContain(section.Descendants(), el => el.Name.LocalName == "ScrollViewer");
        var cards = section.Descendants().Where(el => el.Name.LocalName == "Border"
            && el.Attribute("Background")?.Value == "{ThemeResource CardBackgroundFillColorDefaultBrush}").ToList();
        Assert.True(cards.Count >= 5);
        Assert.All(cards, c =>
        {
            Assert.Equal("MaterialCard_Loaded", c.Attribute("Loaded")?.Value);
            Assert.Equal("MaterialCard_Unloaded", c.Attribute("Unloaded")?.Value);
        });
    }

    private static string FindRepositoryRoot()
    {
        for (var current = AppContext.BaseDirectory; current is not null; current = Directory.GetParent(current)?.FullName)
        {
            if (File.Exists(Path.Combine(current, "LLMGateway.slnx"))) return current;
        }

        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
