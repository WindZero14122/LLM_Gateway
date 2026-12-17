using System.Xml.Linq;
using LLMGateway.App;

namespace LLMGateway.Tests;

public sealed class LocalApiKeyEnvironmentTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void SavesOnlyTheRequestedUserVariableAndIsIdempotent()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var writes = 0;
        string? Read(string name) => values.GetValueOrDefault(name);
        void Write(string name, string value) { values.Add(name, value); writes++; }

        Assert.Equal(LocalApiKeyEnvironmentResult.Saved,
            LocalApiKeyEnvironment.Save(" llm_gateway_api_key ", "sk-local-test-one", Read, Write));
        Assert.Equal("sk-local-test-one", values["LLM_GATEWAY_API_KEY"]);
        Assert.Equal(LocalApiKeyEnvironmentResult.AlreadySaved,
            LocalApiKeyEnvironment.Save("LLM_GATEWAY_API_KEY", "sk-local-test-one", Read, Write));
        Assert.Equal(LocalApiKeyEnvironmentResult.NameOccupied,
            LocalApiKeyEnvironment.Save("LLM_GATEWAY_API_KEY", "sk-local-test-two", Read, Write));
        Assert.Equal(1, writes);
    }

    [Theory]
    [InlineData("PATH", "sk-local-test", (int)LocalApiKeyEnvironmentResult.InvalidVariableName)]
    [InlineData("X=Y_API_KEY", "sk-local-test", (int)LocalApiKeyEnvironmentResult.InvalidVariableName)]
    [InlineData("OPENAI_API_KEY", "sk-project-test", (int)LocalApiKeyEnvironmentResult.InvalidKey)]
    [InlineData("OPENAI_API_KEY", "sk-local-one two", (int)LocalApiKeyEnvironmentResult.InvalidKey)]
    public void InvalidInputsNeverReachTheEnvironment(string name, string key, int expected)
    {
        Assert.Equal((LocalApiKeyEnvironmentResult)expected, LocalApiKeyEnvironment.Save(name, key,
            _ => throw new InvalidOperationException("unexpected read"),
            (_, _) => throw new InvalidOperationException("unexpected write")));
    }

    [Fact]
    public void AWriteWithoutReadbackDoesNotReportSuccess()
    {
        Assert.Equal(LocalApiKeyEnvironmentResult.WriteNotVerified, LocalApiKeyEnvironment.Save(
            LocalApiKeyEnvironment.DefaultName, "sk-local-key", _ => null, (_, _) => { }));
    }

    [Fact]
    public void Api_key_card_places_environment_button_between_copy_and_rename_with_responsive_grid()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var document = XDocument.Load(Path.Combine(appDir, "MainPage.xaml"));
        var apiKeyList = document.Descendants()
            .Single(element => (string?)element.Attribute(XamlNamespace + "Name") == "ApiKeyList");
        var template = Assert.Single(apiKeyList.Descendants(document.Root!.Name.Namespace + "DataTemplate"));

        var cardGrid = template.Descendants(document.Root.Name.Namespace + "Grid")
            .Single(element => (string?)element.Attribute(XamlNamespace + "Name") == "ApiKeyCardGrid");
        Assert.Equal("ApiKeyCard_SizeChanged", (string?)cardGrid.Attribute("SizeChanged"));

        var buttonsGrid = template.Descendants(document.Root.Name.Namespace + "Grid")
            .Single(element => (string?)element.Attribute(XamlNamespace + "Name") == "ApiKeyActionButtonsGrid");
        var buttons = buttonsGrid.Elements(document.Root.Name.Namespace + "Button").ToArray();
        Assert.Equal(
            ["显示", "复制", "保存到环境变量", "改名", "删除"],
            buttons.Select(button => (string?)button.Attribute("Content") ?? string.Empty).ToArray());

        var envButton = buttons[2];
        Assert.Equal("{x:Bind Source}", (string?)envButton.Attribute("Tag"));
        Assert.Equal("ApiKeyEnvironment_Click", (string?)envButton.Attribute("Click"));
        Assert.Equal("ApiKeyEnvironmentButton", (string?)envButton.Attribute("AutomationProperties.AutomationId"));
    }

    [Fact]
    public void Generate_dialog_focuses_and_selects_sample_name_once_without_environment_panel()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var mainCode = File.ReadAllText(Path.Combine(appDir, "MainPage.xaml.cs"));

        var generateMethod = ExtractMethod(mainCode, "private void GenerateLocalApiKeyButton_Click(");
        Assert.DoesNotContain("CreateLocalKeyEnvironmentPanel", generateMethod, StringComparison.Ordinal);
        Assert.Contains("dialog.Opened += onOpened;", generateMethod, StringComparison.Ordinal);
        Assert.Contains("dialog.Opened -= onOpened;", generateMethod, StringComparison.Ordinal);
        Assert.Contains("dialog.DispatcherQueue.TryEnqueue", generateMethod, StringComparison.Ordinal);
        Assert.Contains("nameBox.Focus(FocusState.Programmatic);", generateMethod, StringComparison.Ordinal);
        Assert.Contains("nameBox.SelectAll();", generateMethod, StringComparison.Ordinal);

        var showMethod = ExtractMethod(mainCode, "private void ApiKeyShow_Click(");
        Assert.DoesNotContain("CreateLocalKeyEnvironmentPanel", showMethod, StringComparison.Ordinal);

        var renameMethod = ExtractMethod(mainCode, "private void ApiKeyRename_Click(");
        Assert.DoesNotContain("SelectAll", renameMethod, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateLocalKeyEnvironment", renameMethod, StringComparison.Ordinal);
    }

    [Fact]
    public void Card_environment_dialog_preserves_explicit_user_only_no_overwrite_save_without_revealing_key()
    {
        var appDir = Path.Combine(FindRepositoryRoot(), "src", "LLMGateway.App");
        var envCode = File.ReadAllText(Path.Combine(appDir, "MainPage.KeyEnvironment.cs"));

        Assert.Contains("private void ApiKeyEnvironment_Click(", envCode, StringComparison.Ordinal);
        Assert.Contains("TryGetRawLocalApiKey(key, out var rawKey)", envCode, StringComparison.Ordinal);
        Assert.Contains("GatewayDialog.ShowAsync(dialog)", envCode, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetAutomationId(dialog, \"LocalApiKeyEnvironmentDialog\")", envCode, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetAutomationId(nameBox, \"LocalApiKeyEnvironmentVariableName\")", envCode, StringComparison.Ordinal);
        Assert.Contains("AutomationProperties.SetAutomationId(save, \"SaveLocalApiKeyToEnvironmentButton\")", envCode, StringComparison.Ordinal);
        Assert.Contains("EnvironmentVariableTarget.User", envCode, StringComparison.Ordinal);
        Assert.DoesNotContain("EnvironmentVariableTarget.Machine", envCode, StringComparison.Ordinal);
        Assert.Contains("Windows 会以明文保存到当前用户的环境变量；同一账号下的应用可能读到它。不会写入系统变量，也不会覆盖已有的其他 Key。", envCode, StringComparison.Ordinal);
        Assert.Contains("同名变量已有其他值。请换个名称；原值没有覆盖。", envCode, StringComparison.Ordinal);
        Assert.DoesNotContain("Title = rawKey", envCode, StringComparison.Ordinal);
        Assert.DoesNotContain("Text = rawKey", envCode, StringComparison.Ordinal);
    }

    private static string ExtractMethod(string source, string signature)
    {
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start >= 0, $"Method signature not found: {signature}");
        var next = source.IndexOf("\n    private ", start + signature.Length, StringComparison.Ordinal);
        return next > start ? source[start..next] : source[start..];
    }

    private static string FindRepositoryRoot()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx"))) return directory.FullName;
        }

        throw new DirectoryNotFoundException("Could not find the repository root.");
    }
}
