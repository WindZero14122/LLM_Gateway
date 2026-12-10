namespace LLMGateway.Tests;

public sealed class InspirationWindowLifecycleTests
{
    [Fact]
    public void Inspiration_page_detaches_app_events_and_stops_archive_work_on_unload()
    {
        var page = ReadAppSource("InspirationPage.xaml.cs");
        Assert.Contains("Unloaded += OnUnloaded;", page, StringComparison.Ordinal);
        Assert.Contains("OnUnloaded(object sender, RoutedEventArgs e) => StopObserving();", page, StringComparison.Ordinal);
        Assert.Contains("app.GatewayStatusChanged -= OnGatewayStatusChanged;", page, StringComparison.Ordinal);
        Assert.Contains("app.InspirationReviewModelChanged -= OnInspirationReviewModelChanged;", page, StringComparison.Ordinal);
        Assert.Contains("_archivePurgeTimer.Stop();", page, StringComparison.Ordinal);
        Assert.Contains("_archivePurgeTimer.Tick -= OnArchivePurgeTick;", page, StringComparison.Ordinal);
    }

    [Fact]
    public void Closing_sidebar_stops_pending_timers_and_shuts_down_inspiration_page()
    {
        var window = ReadAppSource("InspirationWindow.xaml.cs");
        var start = window.IndexOf("Closed += (_, _) =>", StringComparison.Ordinal);
        var end = window.IndexOf("PageContent.AlwaysOnTopChanged", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var closing = window[start..end];
        Assert.Contains("_projectPickerCloseTimer?.Stop();", closing, StringComparison.Ordinal);
        Assert.Contains("AppWindow.Changed -= OnAppWindowChanged;", closing, StringComparison.Ordinal);
        Assert.Contains("PageContent.Shutdown();", closing, StringComparison.Ordinal);
        Assert.Contains("BrowserPageContent.Shutdown();", closing, StringComparison.Ordinal);
        Assert.Contains("TerminalPageContent.Shutdown();", closing, StringComparison.Ordinal);
    }

    private static string ReadAppSource(string filename)
    {
        for (string? directory = AppContext.BaseDirectory; directory is not null; directory = Directory.GetParent(directory)?.FullName)
        {
            if (File.Exists(Path.Combine(directory, "LLMGateway.slnx")))
                return File.ReadAllText(Path.Combine(directory, "src", "LLMGateway.App", filename));
        }
        throw new DirectoryNotFoundException("Could not locate the LLM Gateway repository root.");
    }
}
