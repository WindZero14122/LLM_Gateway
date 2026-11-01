using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class AutoStartManagerTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "LLMGateway.exe" }, false)]
    [InlineData(new[] { "LLMGateway.exe", "foo", "bar" }, false)]
    [InlineData(new[] { "LLMGateway.exe", "--silent" }, true)]
    [InlineData(new[] { "LLMGateway.exe", "-silent" }, true)]
    [InlineData(new[] { "LLMGateway.exe", "/silent" }, true)]
    [InlineData(new[] { "LLMGateway.exe", "--SILENT" }, true)]
    [InlineData(new[] { "LLMGateway.exe", "--other", "--silent" }, true)]
    public void IsSilentLaunch_recognizes_silent_flag(string[]? args, bool expected)
    {
        Assert.Equal(expected, AutoStartManager.IsSilentLaunch(args));
    }

    [Theory]
    [InlineData(@"C:ToolsLLMGateway.exe", false, @"""C:ToolsLLMGateway.exe""")]
    [InlineData(@"C:ToolsLLMGateway.exe", true, @"""C:ToolsLLMGateway.exe"" --silent")]
    [InlineData(@"""C:ToolsLLMGateway.exe""", false, @"""C:ToolsLLMGateway.exe""")]
    [InlineData(@"""C:ToolsLLMGateway.exe""", true, @"""C:ToolsLLMGateway.exe"" --silent")]
    public void FormatRunKeyValue_formats_with_or_without_silent(string exePath, bool silent, string expected)
    {
        Assert.Equal(expected, AutoStartManager.FormatRunKeyValue(exePath, silent));
    }
}
