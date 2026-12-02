using LLMGateway.App;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using System.Text.Json;

namespace LLMGateway.Tests;

public sealed class AcpSetupDefaultsTests
{
    [Fact]
    public void Preferred_executable_is_found_in_supplied_search_directory()
    {
        var directory = Directory.CreateTempSubdirectory("llmgateway-acp-setup-");
        try
        {
            var executable = Path.Combine(directory.FullName, AcpSetupDefaults.CandidateExecutableNames[0]);
            File.WriteAllText(executable, string.Empty);

            var found = AcpSetupDefaults.FindPreferredExecutable(searchDirectories: [directory.FullName]);

            Assert.Equal(Path.GetFullPath(executable), found);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Only_the_official_agy_executable_is_auto_detected()
    {
        var directory = Directory.CreateTempSubdirectory("llmgateway-acp-setup-");
        try
        {
            var unsupportedName = OperatingSystem.IsWindows() ? "gemini.exe" : "gemini";
            File.WriteAllText(Path.Combine(directory.FullName, unsupportedName), string.Empty);

            var found = AcpSetupDefaults.FindPreferredExecutable(savedPath: null, searchDirectories: [directory.FullName], includeMachineSearchLocations: false);

            Assert.Null(found);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void Missing_executable_returns_null_without_throwing()
    {
        Assert.Null(AcpSetupDefaults.FindPreferredExecutable(savedPath: null, searchDirectories: [], includeMachineSearchLocations: false));
    }

    [Fact]
    public void Authentication_values_map_to_friendly_choices_without_changing_protocol_value()
    {
        var cached = AcpSetupDefaults.ResolveAuthenticationChoice("cached");
        var apiKey = AcpSetupDefaults.ResolveAuthenticationChoice("gemini-api-key");
        var unknown = AcpSetupDefaults.ResolveAuthenticationChoice("unknown");

        Assert.Equal("cached", cached.Value);
        Assert.Equal("使用独立配置目录中的 CLI 登录", cached.DisplayName);
        Assert.Equal("gemini-api-key", apiKey.Value);
        Assert.Equal("Gemini API Key", apiKey.DisplayName);
        Assert.Equal("unknown", unknown.Value);
        Assert.DoesNotContain(unknown, AcpSetupDefaults.AuthenticationChoices);
    }

    [Fact]
    public void Default_options_preserve_core_authentication_and_a_valid_saved_executable()
    {
        var directory = Directory.CreateTempSubdirectory("llmgateway-acp-defaults-");
        try
        {
            var path = Path.Combine(directory.FullName, AcpSetupDefaults.CandidateExecutableNames[0]);
            File.WriteAllText(path, string.Empty);
            var options = AcpSetupDefaults.CreateDefaultOptions(savedPath: path);

            Assert.Equal("gemini-api-key", options.AuthenticationMethod);
            Assert.Equal(20, options.MaxConcurrency);
            Assert.Equal(30, options.RequestTimeoutSeconds);
            Assert.Equal(Path.GetFullPath(path), options.ExecutablePath);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void New_builtin_antigravity_options_use_cached_login_with_an_isolated_profile()
    {
        var options = AcpSetupDefaults.CreateDefaultAntigravityOptions();

        Assert.Equal("cached", options.AuthenticationMethod);
        Assert.True(options.UseIsolatedProfile);
    }

    [Fact]
    public void Builtin_and_custom_providers_default_to_isolated_profiles()
    {
        var builtIn = AcpSetupDefaults.CreateOptionsForProvider(BuiltInProviderCatalog.AntigravityAcpProviderId);
        var custom = AcpSetupDefaults.CreateOptionsForProvider("provider-acp-custom");

        Assert.True(builtIn.UseIsolatedProfile);
        Assert.True(custom.UseIsolatedProfile);
    }

    [Fact]
    public void Existing_builtin_options_preserve_authentication_method_and_migrate_shared_profile()
    {
        var saved = new AcpAgentOptions
        {
            ExecutablePath = "C:\\missing\\agy.exe",
            AuthenticationMethod = "gemini-api-key",
            UseIsolatedProfile = false
        };

        var options = AcpSetupDefaults.CreateOptionsForProvider(
            BuiltInProviderCatalog.AntigravityAcpProviderId,
            saved);

        Assert.Equal("gemini-api-key", options.AuthenticationMethod);
        Assert.True(options.UseIsolatedProfile);
    }

    [Fact]
    public void Existing_missing_config_does_not_rewrite_unknown_authentication()
    {
        var options = new AcpAgentOptions
        {
            ExecutablePath = AcpSetupDefaults.FindPreferredExecutable(savedPath: null, searchDirectories: [], includeMachineSearchLocations: false) ?? "C:\\missing\\agy.exe",
            AuthenticationMethod = "future-method"
        };

        var defaults = AcpSetupDefaults.CreateDefaultOptions(template: options);

        Assert.Equal("future-method", defaults.AuthenticationMethod);
    }

    [Fact]
    public void Staged_configuration_is_not_visible_until_commit_and_can_be_discarded()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            var options = new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" };

            var staged = store.Stage("provider-acp-test", options);

            Assert.False(store.Exists("provider-acp-test"));
            staged.Commit();
            Assert.True(store.Exists("provider-acp-test"));

            var replacement = store.Stage("provider-acp-test", options with { MaxConcurrency = 3 });
            replacement.Discard();
            Assert.Equal(20, store.Load("provider-acp-test").MaxConcurrency);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Deleting_provider_removes_its_local_acp_configuration()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            store.Save("provider-acp-test", new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" });

            var deletion = store.PrepareDelete("provider-acp-test");
            deletion.DiscardQuarantine();

            Assert.False(store.Exists("provider-acp-test"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Prepared_acp_deletion_can_be_restored_when_database_delete_fails()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            store.Save("provider-acp-test", new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" });

            var deletion = store.PrepareDelete("provider-acp-test");
            Assert.False(store.Exists("provider-acp-test"));
            deletion.Restore();

            Assert.True(store.Exists("provider-acp-test"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Save_rolls_back_new_local_configuration_when_database_fails()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            var options = new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" };

            await Assert.ThrowsAsync<InvalidOperationException>(() => AcpConfigurationTransaction.SaveAsync(
                store,
                "provider-acp-test",
                options,
                () => throw new InvalidOperationException("database failed")));

            Assert.False(store.Exists("provider-acp-test"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Save_restores_previous_local_configuration_when_database_fails()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            var original = new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" };
            store.Save("provider-acp-test", original);

            await Assert.ThrowsAsync<InvalidOperationException>(() => AcpConfigurationTransaction.SaveAsync(
                store,
                "provider-acp-test",
                original with { MaxConcurrency = 3 },
                () => throw new InvalidOperationException("database failed")));

            Assert.Equal(20, store.Load("provider-acp-test").MaxConcurrency);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Delete_restores_local_configuration_when_database_fails()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            store.Save("provider-acp-test", new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" });

            await Assert.ThrowsAsync<InvalidOperationException>(() => AcpConfigurationTransaction.DeleteAsync(
                store,
                "provider-acp-test",
                () => throw new InvalidOperationException("database failed")));

            Assert.True(store.Exists("provider-acp-test"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task Delete_keeps_database_success_after_local_configuration_is_quarantined()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            store.Save("provider-acp-test", new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" });
            var databaseDeleted = false;

            await AcpConfigurationTransaction.DeleteAsync(
                store,
                "provider-acp-test",
                () => { databaseDeleted = true; return Task.CompletedTask; });

            Assert.True(databaseDeleted);
            Assert.False(store.Exists("provider-acp-test"));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Prepare_delete_refuses_unowned_directory()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            Directory.CreateDirectory(store.GetDirectory("provider-acp-test"));
            File.WriteAllText(Path.Combine(store.GetDirectory("provider-acp-test"), "unexpected.txt"), "keep");

            Assert.Throws<AcpConfigurationStorageException>(() => store.PrepareDelete("provider-acp-test"));
            Assert.True(File.Exists(Path.Combine(store.GetDirectory("provider-acp-test"), "unexpected.txt")));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void Stage_refuses_corrupt_configuration_even_when_ownership_matches()
    {
        var root = Directory.CreateTempSubdirectory("llmgateway-acp-store-");
        try
        {
            var store = new AcpAgentConfigurationStore(new LocalAppDataDirectoryProvider("LLMGateway", root.FullName));
            var executable = Path.Combine(root.FullName, OperatingSystem.IsWindows() ? "agy.exe" : "agy");
            File.WriteAllText(executable, string.Empty);
            var options = new AcpAgentOptions { ExecutablePath = executable, AuthenticationMethod = "cached" };
            store.Save("provider-acp-test", options);
            File.WriteAllText(Path.Combine(store.GetDirectory("provider-acp-test"), "launch.json"), "{not-json");

            Assert.Throws<JsonException>(() => store.Stage("provider-acp-test", options));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
