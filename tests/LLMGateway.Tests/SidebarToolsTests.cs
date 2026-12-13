using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarToolsTests
{
    [Theory]
    [InlineData(" example.com/docs ", "https://example.com/docs")]
    [InlineData("localhost:8080", "https://localhost:8080/")]
    [InlineData("http://127.0.0.1:9090", "http://127.0.0.1:9090/")]
    public void Browser_normalizes_web_addresses(string input, string expected)
    {
        Assert.True(SidebarBrowserAddress.TryParse(input, out var address));
        Assert.Equal(expected, address!.AbsoluteUri);
    }

    [Theory]
    [InlineData("")]
    [InlineData("search phrase")]
    [InlineData("file:///C:/path")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:network")]
    [InlineData("https://name:password@example.com")]
    [InlineData("https://example.com\\path")]
    public void Browser_rejects_non_web_or_credential_bearing_inputs(string input)
        => Assert.False(SidebarBrowserAddress.TryParse(input, out _));
}

// The real PowerShell child process can contend with subsecond timing tests on small CI runners.
[CollectionDefinition("Windows terminal process", DisableParallelization = true)]
public sealed class WindowsTerminalProcessCollection
{
}

[Collection("Windows terminal process")]
public sealed class SidebarPowerShellProcessTests
{
    [Fact]
    public async Task Terminal_runs_commands_in_one_session_and_bounds_pending_output()
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("llmgw-shell-");
        try
        {
            using var session = SidebarPowerShellSession.Start(directory.FullName);
            await session.SendAsync("$state = [string][char]0x4e2d");
            await session.SendAsync("[Console]::WriteLine((Get-Location).Path)");
            await session.SendAsync("[Console]::WriteLine($state + '-ready')");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var transcript = string.Empty;
            while (!transcript.Contains("-ready", StringComparison.Ordinal) && !session.Completion.IsCompleted)
            {
                await Task.Delay(30, timeout.Token);
                transcript += session.TakeOutput().Text;
            }
            Assert.Contains(directory.FullName, transcript, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\u4e2d-ready", transcript, StringComparison.Ordinal);

            await session.SendAsync("[Console]::Write(('x' * 70000) + '-end')");
            await session.SendAsync("exit");
            await session.Completion.WaitAsync(timeout.Token);
            var (tail, omitted) = session.TakeOutput();
            Assert.True(omitted);
            Assert.Equal(SidebarPowerShellSession.TranscriptLimit, tail.Length);
            Assert.EndsWith("-end", tail);
        }
        finally
        {
            // Killing a timed-out shell releases its working directory asynchronously on Windows.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    directory.Delete();
                    break;
                }
                catch (IOException) when (attempt < 29)
                {
                    await Task.Delay(100);
                }
            }
        }
    }
}
