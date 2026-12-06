using System.Xml.Linq;

namespace LLMGateway.Tests;

public sealed class WorkBuddyLoginDialogTests
{
    [Fact]
    public void Dialog_adapts_to_root_and_does_not_submit_an_empty_secret()
    {
        var (xaml, source) = ReadSources();
        var root = XDocument.Parse(xaml).Root!;
        Assert.Equal("False", (string?)root.Attribute("IsPrimaryButtonEnabled"));
        Assert.Contains(root.Descendants(), static control => control.Name.LocalName == "PasswordBox");
        Assert.DoesNotContain(root.Descendants(), static control => (string?)control.Attribute("MinWidth") == "880");
        Assert.Contains("root.Size.Width", source, StringComparison.Ordinal);
        Assert.Contains("root.Size.Height", source, StringComparison.Ordinal);
        Assert.Contains("args.Cancel = true;", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Dialog_closes_its_browser_and_unsubscribes_handlers()
    {
        var (_, source) = ReadSources();
        Assert.Contains("Closed += WorkBuddyLoginDialog_Closed;", source, StringComparison.Ordinal);
        Assert.Contains("_layoutRoot.Changed -= LayoutRoot_Changed;", source, StringComparison.Ordinal);
        Assert.Contains("WebResourceResponseReceived -= CoreWebView2_WebResourceResponseReceived;", source, StringComparison.Ordinal);
        Assert.Contains("NavigationCompleted -= LoginWebView_NavigationCompleted;", source, StringComparison.Ordinal);
        Assert.Contains("LoginWebView.Close();", source, StringComparison.Ordinal);
    }

    private static (string Xaml, string Source) ReadSources()
    {
        for (var path = AppContext.BaseDirectory; path is not null; path = Directory.GetParent(path)?.FullName)
        {
            if (!File.Exists(Path.Combine(path, "LLMGateway.slnx"))) continue;
            var control = Path.Combine(path, "src", "LLMGateway.App", "Controls", "WorkBuddyLoginDialog.xaml");
            return (File.ReadAllText(control), File.ReadAllText(control + ".cs"));
        }
        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
