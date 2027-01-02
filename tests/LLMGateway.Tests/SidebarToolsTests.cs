using System.Text;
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
    public async Task Project_shells_keep_state_and_report_new_success_and_failure_independently()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var first = SidebarPowerShellSession.Start(Path.GetTempPath());
        using var second = SidebarPowerShellSession.Start(Path.GetTempPath());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        async Task<(bool Succeeded, string Text)> Run(SidebarPowerShellSession shell, string command)
        {
            await shell.SendAsync(command);
            var text = new System.Text.StringBuilder();
            while (true)
            {
                var output = shell.TakeOutput();
                text.Append(output.Text);
                if (output.CommandCompleted) return (output.CommandSucceeded, text.ToString());
                await Task.Delay(25, timeout.Token);
            }
        }

        var running = Run(first, "Start-Sleep -Milliseconds 250; $isolatedValue = 'project-a'; Write-Warning 'warn-a'");
        var other = await Run(second, "'project-b'; $isolatedValue");
        Assert.True(other.Succeeded);
        Assert.DoesNotContain("project-a", other.Text);
        var completed = await running;
        Assert.True(completed.Succeeded);
        Assert.Contains("warn-a", completed.Text);
        Assert.False((await Run(first, "throw 'first-failed'")).Succeeded);
        Assert.False((await Run(first, "Write-Error 'nonterminating' ")).Succeeded);
        Assert.False((await Run(first, "cmd.exe /d /c exit 7")).Succeeded);
        var retry = await Run(first, "$isolatedValue");
        Assert.True(retry.Succeeded);
        Assert.Contains("project-a", retry.Text);
    }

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

    [Fact]
    public async Task Terminal_reads_bomless_utf8_files_and_split_native_utf8_output()
    {
        if (!OperatingSystem.IsWindows()) return;

        const string chinese = "\u4e2d\u6587";
        var directory = Directory.CreateTempSubdirectory("llmgw-shell-encoding-");
        try
        {
            var utf8 = Path.Combine(directory.FullName, "source.txt");
            var utf16 = Path.Combine(directory.FullName, "explicit.txt");
            await File.WriteAllTextAsync(utf8, chinese, new UTF8Encoding(false));
            await File.WriteAllTextAsync(utf16, chinese, new UnicodeEncoding(false, false));

            using var session = SidebarPowerShellSession.Start(directory.FullName);
            const string utf8Producer = """
                $out = [Console]::OpenStandardOutput()
                foreach ($byte in [byte[]](0xe4,0xb8,0xad,0xe6,0x96,0x87,13,10)) {
                    $out.WriteByte($byte)
                    $out.Flush()
                    Start-Sleep -Milliseconds 15
                }
                """;
            var utf8Command = Convert.ToBase64String(Encoding.Unicode.GetBytes(utf8Producer));
            await session.SendAsync("'file:' + (Get-Content -LiteralPath 'source.txt')");
            await session.SendAsync("'explicit:' + (Get-Content -LiteralPath 'explicit.txt' -Encoding Unicode)");
            await session.SendAsync($"'native-utf8:' + (& (Join-Path $PSHOME 'powershell.exe') -NoLogo -NoProfile -NonInteractive -EncodedCommand {utf8Command})");
            await session.SendAsync($"[Console]::WriteLine('utf8:{chinese}'); [Console]::Error.WriteLine('stderr:{chinese}'); [Console]::WriteLine('end-of-fixture')");
            await session.SendAsync("exit");

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await session.Completion.WaitAsync(timeout.Token);
            var output = session.TakeOutput();
            Assert.Contains("file:" + chinese, output.Text, StringComparison.Ordinal);
            Assert.Contains("explicit:" + chinese, output.Text, StringComparison.Ordinal);
            Assert.Contains("native-utf8:" + chinese, output.Text, StringComparison.Ordinal);
            Assert.Contains("\r\nutf8:" + chinese, output.Text, StringComparison.Ordinal);
            Assert.Contains("stderr:"+ chinese, output.Text, StringComparison.Ordinal);
            Assert.Contains("end-of-fixture", output.Text, StringComparison.Ordinal);
            Assert.DoesNotContain('\u001e', output.Text);
            Assert.True(output.CommandCompleted);
        }
        finally
        {
            File.Delete(Path.Combine(directory.FullName, "source.txt"));
            File.Delete(Path.Combine(directory.FullName, "explicit.txt"));
            directory.Delete();
        }
    }

    [Fact]
    public async Task Terminal_executes_multiline_script_with_comments_and_backtick_continuations()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var session = SidebarPowerShellSession.Start(Path.GetTempPath());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        const string script = "# 1. First step comment\r\n" +
                              "$items = @(\r\n" +
                              "    'alpha', `\r\n" +
                              "    'beta'\r\n" +
                              ")\r\n" +
                              "# 2. Second step comment\r\n" +
                              "[Console]::WriteLine('ML:' + ($items -join '+'))";

        await session.SendAsync(script);
        var collected = new StringBuilder();
        var succeeded = false;
        while (true)
        {
            var output = session.TakeOutput();
            collected.Append(output.Text);
            if (output.CommandCompleted)
            {
                succeeded = output.CommandSucceeded;
                break;
            }
            await Task.Delay(25, timeout.Token);
        }

        Assert.True(succeeded);
        Assert.Contains("ML:alpha+beta", collected.ToString(), StringComparison.Ordinal);
    }
}
