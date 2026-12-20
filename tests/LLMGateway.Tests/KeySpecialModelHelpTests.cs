using System.Text.Json;
using System.Xml.Linq;
using LLMGateway.App;
using Microsoft.EntityFrameworkCore;

namespace LLMGateway.Tests;

public sealed class KeySpecialModelHelpTests
{
    [Fact]
    public void Copy_uses_current_base_and_placeholder_only_with_valid_native_json()
    {
        const string url = "http://127.0.0.1:18014/v1";
        var text = KeySpecialModelHelp.NativeMediaRequests(url + "/");
        Assert.StartsWith("Base URL: " + url, text);
        Assert.Contains("Authorization: Bearer <LOCAL_API_KEY>", text);
        Assert.Contains("POST /media/transcriptions", text);
        Assert.Contains("POST /media/speech", text);
        Assert.Contains("POST /media/images", text);
        Assert.Contains("POST /media/videos\n", text.Replace("\r\n", "\n"));
        Assert.Contains("POST /media/videos/status", text);
        var rows = text.Split('\n').Where(line => line.StartsWith('{')).ToArray();
        Assert.Equal(5, rows.Length);
        foreach (var row in rows.Take(4))
        {
            using var json = JsonDocument.Parse(row);
            Assert.Equal("<PROVIDER_ID>", json.RootElement.GetProperty("provider_id").GetString());
            Assert.True(json.RootElement.GetProperty("allow_cloud_processing").GetBoolean());
        }
        using var poll = JsonDocument.Parse(rows[4]);
        Assert.Equal("<JOB_ID_FROM_SUBMIT>", poll.RootElement.GetProperty("job_id").GetString());
    }

    [Fact]
    public void Text_examples_keep_protocol_shapes_separate_and_use_gateway_model_id()
    {
        var text = KeySpecialModelHelp.TextRequests("http://127.0.0.1:18014/v1");
        foreach (var route in new[] { "/chat/completions", "/responses", "/messages", "/messages/count_tokens", "/systemone" })
            Assert.Contains("POST " + route + "\n", text.Replace("\r\n", "\n"));
        var rows = text.Split('\n').Where(line => line.StartsWith('{')).ToArray();
        Assert.Equal(5, rows.Length);
        foreach (var row in rows)
        {
            using var json = JsonDocument.Parse(row);
            Assert.Equal("<MODEL_ID>", json.RootElement.GetProperty("model").GetString());
        }
        Assert.Contains("x-api-key: <LOCAL_API_KEY>", text);
    }

    [Fact]
    public void Native_dashscope_examples_preserve_origin_paths_request_shapes_and_consent()
    {
        var text = KeySpecialModelHelp.BailianWireRequests("http://127.0.0.1:31887/v1");
        Assert.StartsWith("网关服务地址（不含 /v1）：http://127.0.0.1:31887\n", text);
        Assert.Contains("Authorization: Bearer <LOCAL_API_KEY>", text);
        Assert.Contains("X-LLMGateway-Allow-Cloud-Processing: true", text);
        Assert.Contains("X-DashScope-Async: enable", text);
        Assert.Contains("「特殊模型权限」", text);
        Assert.Contains("「已保存的调用 ID」", text);
        Assert.Contains("网关显式暴露的模型 ID", text);
        Assert.Contains("百炼原生模型 ID", text);
        Assert.DoesNotContain("复制ID", text);
        foreach (var route in new[] { "/v1/embeddings", "/compatible-mode/v1/embeddings", "/compatible-api/v1/reranks",
            "/api/v1/services/aigc/multimodal-generation/generation", "/api/v1/services/audio/tts/SpeechSynthesizer",
            "/api/v1/services/aigc/video-generation/video-synthesis" })
            Assert.Contains("POST " + route + "\n", text.Replace("\r\n", "\n"));
        Assert.Contains("GET /api/v1/tasks/<TASK_ID_FROM_SUBMIT>", text);
        Assert.DoesNotContain("POST /v1/audio", text);
        Assert.DoesNotContain("POST /v1/images", text);
        var rows = text.Split('\n').Where(line => line.StartsWith('{')).ToArray();
        Assert.Equal(7, rows.Length);
        foreach (var row in rows)
        {
            using var json = JsonDocument.Parse(row);
            Assert.False(string.IsNullOrWhiteSpace(json.RootElement.GetProperty("model").GetString()));
        }
        using var asr = JsonDocument.Parse(rows[3]);
        Assert.Equal("data:audio/wav;base64,<WAV_BASE64>", asr.RootElement.GetProperty("input")
            .GetProperty("messages")[0].GetProperty("content")[0].GetProperty("input_audio").GetProperty("data").GetString());
    }

    [Fact]
    public async Task Hosted_fixture_seeds_a_usable_loopback_grant_without_a_real_provider()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "eng", "Smoke-BailianKeyFixture.sql")))
            root = root.Parent;
        Assert.NotNull(root);
        var data = new LLMGateway.Infrastructure.LocalAppDataDirectoryProvider("BailianFixture",
            Path.Combine(Path.GetTempPath(), "BailianSmokeFixtureContract", Guid.NewGuid().ToString("N")));
        await using var app = LLMGateway.Server.GatewayHost.CreateHost("http://127.0.0.1:0", data);
        var repo = (LLMGateway.Infrastructure.Persistence.SqliteGatewayConfigurationRepository)
            app.Services.GetService(typeof(LLMGateway.Infrastructure.Persistence.SqliteGatewayConfigurationRepository))!;
        var protector = (LLMGateway.Infrastructure.IReversibleSecretProtector)
            app.Services.GetService(typeof(LLMGateway.Infrastructure.IReversibleSecretProtector))!;
        await repo.InitializeAsync();
        var seed = await File.ReadAllTextAsync(Path.Combine(root.FullName, "eng", "Smoke-BailianKeyFixture.sql"));
        seed = seed.Replace("__FIXTURE_ENVELOPE__", protector.Protect("b75-ci-provider-fixture-only"), StringComparison.Ordinal)
            .Replace("__FIXTURE_HASH__", LLMGateway.Core.LocalApiKey.ComputeSecretHash("b75-ci-local-key-fixture-only"), StringComparison.Ordinal);
        await using (var db = new LLMGateway.Infrastructure.Persistence.GatewayDbContext(repo.DatabaseOptions))
        {
            await using var connection = db.Database.GetDbConnection();
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = seed;
            await command.ExecuteNonQueryAsync();
        }

        var runtime = (LLMGateway.Server.GatewayRuntimeConfiguration)
            app.Services.GetService(typeof(LLMGateway.Server.GatewayRuntimeConfiguration))!;
        await runtime.ReloadAsync();
        var candidate = Assert.Single(LLMGateway.Server.SpecialApiGrantCatalog.List(runtime, "b75-ui-key"));
        Assert.Equal(new LLMGateway.Core.SpecialApiModelGrant("b75-ui-key", "b75-public-vector",
            "b75-ui-provider", "b75-ui-model", LLMGateway.Core.SpecialApiModelGrants.Embeddings), candidate.Grant);
        Assert.Single((await repo.LoadAsync()).ProviderModels);
    }

    [Fact]
    public void Key_help_defaults_collapsed_and_exposes_copy_action()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "LLMGateway.App", "MainPage.xaml")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        var xml = XDocument.Load(Path.Combine(dir.FullName, "src", "LLMGateway.App", "MainPage.xaml"));
        XNamespace w = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var keys = Assert.Single(xml.Descendants(w + "StackPanel"), e => (string?)e.Attribute(x + "Name") == "KeysSection");
        var row = Assert.Single(keys.Elements(w + "Grid"), e => (string?)e.Attribute(x + "Name") == "KeyTabsRow");
        Assert.Equal("*,Auto", (string?)row.Attribute("ColumnDefinitions"));
        var tabs = Assert.Single(row.Elements(w + "SelectorBar"));
        var create = Assert.Single(row.Elements(w + "Button"));
        Assert.Equal("1", (string?)create.Attribute("Grid.Column"));
        Assert.Equal("Right", (string?)create.Attribute("HorizontalAlignment"));
        Assert.Equal("GenerateLocalApiKeyButton_Click", (string?)create.Attribute("Click"));
        Assert.Equal("GenerateLocalApiKeyButton", (string?)create.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal("KeyTabs_Loaded", (string?)tabs.Attribute("Loaded"));
        Assert.Equal("KeyTabs_SelectionChanged", (string?)tabs.Attribute("SelectionChanged"));
        Assert.Equal(new[] { "manage", "access" }, tabs.Elements(w + "SelectorBarItem").Select(e => (string?)e.Attribute("Tag")).ToArray());
        Assert.Equal(new[] { "Key 管理", "接入说明" }, tabs.Elements(w + "SelectorBarItem").Select(e => (string?)e.Attribute("Text")).ToArray());
        var management = Assert.Single(keys.Elements(w + "StackPanel"), e => (string?)e.Attribute(x + "Name") == "KeyManagementPanel");
        var access = Assert.Single(keys.Elements(w + "StackPanel"), e => (string?)e.Attribute(x + "Name") == "KeyAccessPanel");
        Assert.Null(management.Attribute("Visibility"));
        Assert.Equal("Collapsed", (string?)access.Attribute("Visibility"));
        Assert.Null(management.Attribute(x + "Load"));
        Assert.Null(access.Attribute(x + "Load"));
        Assert.Equal("{x:Bind LocalApiKeys}", (string?)Assert.Single(management.Elements(w + "ListView")).Attribute("ItemsSource"));
        Assert.DoesNotContain(management.Elements(w + "Button"), e => (string?)e.Attribute("Click") == "GenerateLocalApiKeyButton_Click");
        Assert.DoesNotContain(access.Descendants(w + "Button"), e => (string?)e.Attribute("Click") == "GenerateLocalApiKeyButton_Click");
        Assert.Contains(management.Descendants(w + "Button"), e => (string?)e.Attribute("Click") == "EditSpecialApiGrants_Click");
        Assert.DoesNotContain(management.Descendants(w + "TextBlock"), e => (string?)e.Attribute(x + "Name") == "KeyApiEndpointText");
        var endpoint = Assert.Single(access.Descendants(w + "TextBlock"), e => (string?)e.Attribute(x + "Name") == "KeyApiEndpointText");
        Assert.Equal("True", (string?)endpoint.Attribute("IsTextSelectionEnabled"));
        Assert.Single(keys.Descendants(), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "KeyApiEndpointText");
        var help = Assert.Single(access.Elements(w + "Expander"), e => (string?)e.Attribute("AutomationProperties.AutomationId") == "KeySpecialModelHelp");
        Assert.Equal("False", (string?)help.Attribute("IsExpanded"));
        Assert.Contains(help.Descendants(w + "TextBlock"), e => ((string?)e.Attribute("Text"))?.Contains("「Key 管理」生成", StringComparison.Ordinal) == true);
        var handler = File.ReadAllText(Path.Combine(dir.FullName, "src", "LLMGateway.App", "MainPage.KeyTabs.cs"));
        Assert.Contains("tabs.SelectedItem ??= tabs.Items[0]", handler, StringComparison.Ordinal);
        Assert.Contains("var managementVisibility = showAccess ? Visibility.Collapsed : Visibility.Visible", handler, StringComparison.Ordinal);
        Assert.Contains("GenerateLocalApiKeyButton.Visibility = managementVisibility", handler, StringComparison.Ordinal);
        Assert.Contains("KeyManagementPanel.Visibility = managementVisibility", handler, StringComparison.Ordinal);
        Assert.Contains("KeyAccessPanel.Visibility = showAccess ? Visibility.Visible : Visibility.Collapsed", handler, StringComparison.Ordinal);
        Assert.Contains(help.Descendants(w + "Button"), e => (string?)e.Attribute("Click") == "CopyKeySpecialMediaExamples_Click");
        Assert.Contains(help.Descendants(w + "Button"), e => (string?)e.Attribute("Click") == "CopyKeyTextExamples_Click");
        Assert.Contains(help.Descendants(w + "Button"), e => (string?)e.Attribute("Click") == "CopyKeyBailianExamples_Click");
        Assert.Contains(keys.Descendants(w + "Button"), e => (string?)e.Attribute("Click") == "EditSpecialApiGrants_Click");
        var accessPanel = File.ReadAllText(Path.Combine(dir.FullName, "src", "LLMGateway.App", "MainPage.SpecialApiGrants.cs"));
        Assert.Contains("existing.OrderBy(grant => grant.PublicModelId", accessPanel);
        Assert.Contains("IsTextSelectionEnabled = true", accessPanel);
        Assert.Contains("KeySpecialGrantedModelIds", accessPanel);
    }
}
