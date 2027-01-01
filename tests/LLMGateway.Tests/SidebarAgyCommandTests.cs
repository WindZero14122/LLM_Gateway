using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class SidebarAgyCommandTests
{
    [Theory]
    [InlineData("agy", "")]
    [InlineData("  AGY.EXE\t--help  ", "--help")]
    [InlineData("agy --prompt \"hello world\"", "--prompt \"hello world\"")]
    public void Standalone_agy_launches_directly(string command, string expected)
    {
        Assert.True(SidebarAgyCommand.TryGetArguments(command, out var arguments));
        Assert.Equal(expected, arguments);
    }

    [Theory]
    [InlineData("agy2")]
    [InlineData(".\\agy.exe")]
    [InlineData("& agy")]
    [InlineData("agy | Out-String")]
    [InlineData("agy > output.txt")]
    [InlineData("agy; Write-Output done")]
    [InlineData("agy --prompt $env:MESSAGE")]
    [InlineData("agy --prompt 'literal'")]
    [InlineData("agy --prompt \"unterminated")]
    public void Shell_syntax_stays_in_powershell(string command)
        => Assert.False(SidebarAgyCommand.TryGetArguments(command, out _));
}
