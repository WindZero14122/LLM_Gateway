using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class CodexPortableContextRuntimeTests
{
    [Fact]
    public async Task Portable_context_setting_defaults_off_and_changes_on_runtime_reload()
    {
        var root = Path.Combine(Path.GetTempPath(), "llmgateway-portable-context-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        var services = app.Services;
        var repository = services.GetRequiredService<SqliteGatewayConfigurationRepository>();
        var runtime = services.GetRequiredService<GatewayRuntimeConfiguration>();

        try
        {
            await repository.InitializeAsync();
            await runtime.ReloadAsync();
            Assert.False(runtime.PortableContextEnabled);
            Assert.False(runtime.SessionTitlePrefixEnabled);

            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "true");
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, "true");
            await runtime.ReloadAsync();
            Assert.True(runtime.PortableContextEnabled);
            Assert.True(runtime.SessionTitlePrefixEnabled);

            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.PortableContextSettingKey, "True");
            await repository.SetAppSettingAsync(GatewayRuntimeConfiguration.SessionTitlePrefixSettingKey, "True");
            await runtime.ReloadAsync();
            Assert.False(runtime.PortableContextEnabled);
            Assert.False(runtime.SessionTitlePrefixEnabled);
        }
        finally
        {
            await app.DisposeAsync();
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { }
        }
    }
}
