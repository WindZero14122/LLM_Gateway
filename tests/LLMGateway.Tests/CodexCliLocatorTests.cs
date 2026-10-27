using LLMGateway.Core;

namespace LLMGateway.Tests;

public sealed class CodexCliLocatorTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Find_prefers_registered_desktop_over_path_but_keeps_explicit_override(bool explicitOverride)
    {
        var result = CodexCliLocator.Find(
            key => key switch
            {
                "CODEX_CLI_PATH" when explicitOverride => @"C:\explicit\codex.exe",
                "PATH" => @"C:\stale",
                _ => null
            }, _ => true, _ => [], () => @"C:\registered\app\resources\codex.exe");
        Assert.Equal(explicitOverride ? @"C:\explicit\codex.exe" : @"C:\registered\app\resources\codex.exe", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("C:\\missing\\codex.exe")]
    public void Find_keeps_path_fallback_when_registered_desktop_is_unavailable(string? registered)
    {
        Assert.Equal(@"C:\stale\codex.exe", CodexCliLocator.Find(
            key => key == "PATH" ? @"C:\stale" : null,
            path => path == @"C:\stale\codex.exe", _ => [], () => registered));
    }

    [Fact]
    public void Find_prefers_the_desktop_published_cli_over_stale_path_entries()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["CODEX_CLI_PATH"] = @"C:\active\codex.exe",
            ["PATH"] = @"C:\stale;C:\other"
        };
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\active\codex.exe",
            @"C:\stale\codex.exe"
        };

        var result = CodexCliLocator.Find(
            key => environment.GetValueOrDefault(key),
            existing.Contains,
            _ => Array.Empty<string>());

        Assert.Equal(@"C:\active\codex.exe", result);
    }

    [Fact]
    public void Find_falls_back_to_path_and_then_standard_install_without_duplicates()
    {
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["LOCALAPPDATA"] = @"C:\Users\Test\AppData\Local",
            ["PATH"] = @"C:\stale;C:\stale"
        };
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\stale\codex.exe"
        };

        var result = CodexCliLocator.Find(
            key => environment.GetValueOrDefault(key),
            existing.Contains,
            root => new[] { Path.Combine(root, "hashed") });

        Assert.Equal(@"C:\stale\codex.exe", result);
    }

    [Fact]
    public void Find_prefers_the_most_recent_hashed_desktop_cli_when_path_has_no_install()
    {
        var localAppData = @"C:\Users\Test\AppData\Local";
        var binRoot = Path.Combine(localAppData, "OpenAI", "Codex", "bin");
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["LOCALAPPDATA"] = localAppData,
            ["PATH"] = string.Empty
        };
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(binRoot, "newer", "codex.exe")
        };

        var result = CodexCliLocator.Find(
            key => environment.GetValueOrDefault(key),
            existing.Contains,
            _ => new[] { Path.Combine(binRoot, "older"), Path.Combine(binRoot, "newer") });

        Assert.Equal(Path.Combine(binRoot, "newer", "codex.exe"), result);
    }
}
