using System.Text;
using System.Xml.Linq;
using LLMGateway.App.Controls;
using LLMGateway.Core.AgentProgress;

namespace LLMGateway.Tests;

public sealed class CodexDotsTaskReportingPromptTests
{
    [Fact]
    public async Task Prompt_examples_are_valid_messages_for_the_released_cli_codec()
    {
        var examples = CodexDotsTaskReportingPrompt.Text.Split('\n').Where(line => line.StartsWith('{')).ToArray();
        Assert.Equal(4, examples.Length);
        var reporter = Guid.NewGuid();
        var id = Guid.NewGuid();
        var child = Guid.NewGuid();
        var capability = Guid.NewGuid();
        var decoded = new List<AgentProgressEnvelope>();
        foreach (var example in examples)
        {
            var json = example.Replace("<reporter>", reporter.ToString(), StringComparison.Ordinal)
                .Replace("<id>", id.ToString(), StringComparison.Ordinal)
                .Replace("<child-id>", child.ToString(), StringComparison.Ordinal)
                .Replace("<child-capability>", capability.ToString(), StringComparison.Ordinal)
                .Replace("<model-id>", "gpt-6.2-astra", StringComparison.Ordinal)
                .Replace("<effort>", "High", StringComparison.Ordinal);
            await using var input = new MemoryStream(Encoding.UTF8.GetBytes(json));
#pragma warning disable CA1416 // The memory-stream decoder does not use the class's Windows-only named pipe.
            var envelope = await AgentProgressPipeProtocol.ReadCliInputAsync(input, CancellationToken.None);
#pragma warning restore CA1416
            decoded.Add(Assert.IsType<AgentProgressEnvelope>(envelope));
        }
        Assert.Equal(new[] { AgentProgressAction.Start, AgentProgressAction.Update, AgentProgressAction.Finish },
            decoded.Take(3).Select(e => e.Command!.Action).ToArray());
        Assert.All(decoded.Take(3), e => Assert.Equal(reporter, e.Reporter));
        var start = decoded[0].Command!;
        Assert.Equal("gpt-6.2-astra", start.RequestedModelId);
        Assert.Null(start.RequestedModel);
        Assert.Equal(AgentProgressEffort.High, start.RequestedEffort);
        var board = new AgentProgressBoard();
        board.SetEnabled(true);
        Assert.Equal(AgentProgressResult.Applied, board.Apply(reporter, start));
        Assert.Equal(start.RequestedModelId, Assert.Single(board.Snapshot().Items).RequestedModelId);
        Assert.Equal(child, decoded[3].ChildFinish!.Id);
        Assert.Equal(capability, decoded[3].ChildFinish!.Capability);
        Assert.Equal(Guid.Empty, decoded[3].Reporter);
    }

    [Fact]
    public void Codex_card_has_separate_intro_and_prompt_and_clipboard_uses_only_the_prompt()
    {
        var app = FindAppDirectory();
        var xaml = XDocument.Load(Path.Combine(app, "Controls", "CodexConnectionPanel.xaml"));
        var w = xaml.Root!.Name.Namespace;
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement Named(string name) => Assert.Single(xaml.Descendants(), e => (string?)e.Attribute(x + "Name") == name);
        var card = Named("CodexDotsTaskReportingCard");
        Assert.Equal(w + "Border", card.Name);
        Assert.Same(Named("CodexQuotaProtectionCard"), card.ElementsAfterSelf().First());
        Assert.Contains(Named("CodexSubagentControlsPanel").Ancestors().Single(e => card.Parent!.ElementsBeforeSelf().Contains(e)),
            card.Parent!.ElementsBeforeSelf());
        Assert.DoesNotContain(card.Ancestors(), e => e.Name == w + "Expander");
        Assert.Contains(card.Descendants(w + "TextBlock"), e => (string?)e.Attribute("Text") == "功能介绍");
        Assert.Contains(card.Descendants(w + "TextBlock"), e =>
            ((string?)e.Attribute("Text"))?.Contains("未登记的项显示为「未记录」", StringComparison.Ordinal) == true &&
            ((string?)e.Attribute("Text"))?.Contains("不会自动刷新目录、识别实际运行模型", StringComparison.Ordinal) == true);
        Assert.Contains(card.Descendants(w + "TextBlock"), e => (string?)e.Attribute("Text") == "发给 Dots 的提示词");
        var prompt = Named("CodexDotsTaskReportingPromptText");
        Assert.Contains(card, prompt.Ancestors());
        var expander = Assert.Single(prompt.Ancestors(w + "Expander"));
        Assert.Equal("False", (string?)expander.Attribute("IsExpanded"));
        Assert.Equal("Wrap", (string?)prompt.Attribute("TextWrapping"));
        Assert.Equal("True", (string?)prompt.Attribute("IsTextSelectionEnabled"));
        Assert.Single(card.Descendants(w + "Button"), e => (string?)e.Attribute("Content") == "复制提示词");
        var code = File.ReadAllText(Path.Combine(app, "Controls", "CodexConnectionPanel.xaml.cs"));
        Assert.Contains("CodexDotsTaskReportingPromptText.Text = CodexDotsTaskReportingPrompt.Text;", code, StringComparison.Ordinal);
        Assert.Contains("package.SetText(CodexDotsTaskReportingPrompt.Text);", code, StringComparison.Ordinal);
    }

    private static string FindAppDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var app = Path.Combine(dir.FullName, "src", "LLMGateway.App");
            if (Directory.Exists(app)) return app;
        }
        throw new DirectoryNotFoundException();
    }

}
