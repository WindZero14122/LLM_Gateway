using System.Text.Json;
using LLMGateway.Infrastructure;

namespace LLMGateway.Tests;

public sealed class DataDirectoryStorageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgw-storage-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Application_resolves_the_data_root_in_guarded_primary_startup_not_before_installer_signal()
    {
        for (DirectoryInfo? directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var sourceFile = Path.Combine(directory.FullName, "src", "LLMGateway.App", "App.xaml.cs");
            if (!File.Exists(sourceFile)) continue;

            var source = File.ReadAllText(sourceFile);
            var launch = source.IndexOf("protected override void OnLaunched", StringComparison.Ordinal);
            var startupSignal = source.IndexOf("SignalInstallerExitAndWait", StringComparison.Ordinal);
            var primary = source.IndexOf("if (!_singleInstance.IsFirstInstance)", StringComparison.Ordinal);
            var resolve = source.IndexOf("_dataDirectories = GatewayDataDirectories.Default", StringComparison.Ordinal);
            var error = source.IndexOf("ReportDataDirectoryStartupFailure(exception);", StringComparison.Ordinal);
            var createWindow = source.IndexOf("_window = new MainWindow();", StringComparison.Ordinal);
            Assert.True(launch >= 0 && launch < startupSignal && startupSignal < primary
                && primary < resolve && resolve < error && error < createWindow);
            Assert.DoesNotContain("GatewayDataDirectories.Default", source[..launch], StringComparison.Ordinal);
            return;
        }

        throw new DirectoryNotFoundException("Repository source is not available for the startup contract test.");
    }

    [Fact]
    public void New_install_uses_install_data_directory_when_legacy_root_is_missing_or_empty()
    {
        var install = Path.Combine(_root, "install");
        var localAppData = Path.Combine(_root, "local");
        Directory.CreateDirectory(Path.Combine(localAppData, LocalAppDataDirectoryProvider.DefaultApplicationName));

        var directories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            install,
            localAppData);

        Assert.Equal(Path.Combine(install, "data"), directories.DirectoryPath);
        Assert.True(Directory.Exists(directories.DirectoryPath));
    }

    [Fact]
    public void Populated_legacy_root_remains_authoritative_without_a_migration_marker()
    {
        var install = Path.Combine(_root, "install");
        var localAppData = Path.Combine(_root, "local");
        var legacy = Path.Combine(localAppData, LocalAppDataDirectoryProvider.DefaultApplicationName);
        Directory.CreateDirectory(Path.Combine(legacy, "CodexIntegration"));
        File.WriteAllText(Path.Combine(legacy, "gateway.db"), "legacy settings");

        var directories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            install,
            localAppData);

        Assert.Equal(legacy, directories.DirectoryPath);
        Assert.False(Directory.Exists(Path.Combine(install, "data")));
    }

    [Fact]
    public void Valid_migration_marker_selects_only_its_current_install_target()
    {
        var install = Path.Combine(_root, "install");
        var localAppData = Path.Combine(_root, "local");
        var legacy = Path.Combine(localAppData, LocalAppDataDirectoryProvider.DefaultApplicationName);
        var target = Path.Combine(install, "data");
        Directory.CreateDirectory(legacy);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(legacy, "gateway.db"), "preserved source");
        File.WriteAllText(Path.Combine(target, "gateway.db"), "migrated copy");
        File.WriteAllText(
            Path.Combine(legacy, LocalAppDataDirectoryProvider.MigrationMarkerFileName),
            JsonSerializer.Serialize(new { schemaVersion = 1, targetDirectory = target }));

        var directories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            install,
            localAppData);

        Assert.Equal(target, directories.DirectoryPath);
        Assert.True(File.Exists(Path.Combine(legacy, "gateway.db")));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"schemaVersion\":1,\"targetDirectory\":\"elsewhere\"}")]
    public void Invalid_or_incomplete_migration_marker_fails_closed(string marker)
    {
        var install = Path.Combine(_root, "install");
        var localAppData = Path.Combine(_root, "local");
        var legacy = Path.Combine(localAppData, LocalAppDataDirectoryProvider.DefaultApplicationName);
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "gateway.db"), "preserved source");
        File.WriteAllText(Path.Combine(legacy, LocalAppDataDirectoryProvider.MigrationMarkerFileName), marker);

        var exception = Assert.Throws<InvalidOperationException>(() => new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            install,
            localAppData));

        Assert.Contains("migration marker", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(legacy, "gateway.db")));
    }

    [Fact]
    public void Migration_marker_with_missing_target_fails_closed()
    {
        var install = Path.Combine(_root, "install");
        var localAppData = Path.Combine(_root, "local");
        var legacy = Path.Combine(localAppData, LocalAppDataDirectoryProvider.DefaultApplicationName);
        var target = Path.Combine(install, "data");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "gateway.db"), "preserved source");
        File.WriteAllText(
            Path.Combine(legacy, LocalAppDataDirectoryProvider.MigrationMarkerFileName),
            JsonSerializer.Serialize(new { schemaVersion = 1, targetDirectory = target }));

        Assert.Throws<InvalidOperationException>(() => new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            install,
            localAppData));
        Assert.True(File.Exists(Path.Combine(legacy, "gateway.db")));
    }

    [Fact]
    public void Two_populated_roots_without_a_marker_fail_closed_instead_of_selecting_a_stale_snapshot()
    {
        var install = Path.Combine(_root, "install");
        var localAppData = Path.Combine(_root, "local");
        var legacy = Path.Combine(localAppData, LocalAppDataDirectoryProvider.DefaultApplicationName);
        var target = Path.Combine(install, "data");
        Directory.CreateDirectory(legacy);
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(legacy, "gateway.db"), "preserved source");
        File.WriteAllText(Path.Combine(target, "gateway.db"), "possibly newer target");

        var exception = Assert.Throws<InvalidOperationException>(() => new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            install,
            localAppData));

        Assert.Contains(LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable, exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(legacy, "gateway.db")));
        Assert.True(File.Exists(Path.Combine(target, "gateway.db")));
    }

    [Fact]
    public void Explicit_data_directory_keeps_its_parent_plus_application_name_semantics()
    {
        var explicitRoot = Path.Combine(_root, "configured-root");
        var directories = new LocalAppDataDirectoryProvider(
            "CustomGateway",
            explicitRoot,
            Path.Combine(_root, "ignored-install"),
            Path.Combine(_root, "ignored-local"));

        Assert.Equal(Path.Combine(explicitRoot, "CustomGateway"), directories.DirectoryPath);
    }

    [Fact]
    public void Process_environment_override_is_an_exact_absolute_data_root()
    {
        var overrideRoot = Path.Combine(_root, "configured-data-root");
        var directories = new LocalAppDataDirectoryProvider(
            "CustomGateway",
            dataDirectory: null,
            Path.Combine(_root, "install"),
            Path.Combine(_root, "local"),
            name => name == LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable ? overrideRoot : null);

        Assert.Equal(overrideRoot, directories.DirectoryPath);
    }

    [Fact]
    public void Explicit_data_directory_takes_precedence_over_environment_override()
    {
        var explicitRoot = Path.Combine(_root, "explicit-root");
        var directories = new LocalAppDataDirectoryProvider(
            "CustomGateway",
            explicitRoot,
            Path.Combine(_root, "install"),
            Path.Combine(_root, "local"),
            _ => Path.Combine(_root, "environment-root"));

        Assert.Equal(Path.Combine(explicitRoot, "CustomGateway"), directories.DirectoryPath);
    }

    [Fact]
    public void Relative_process_environment_override_is_rejected()
    {
        var exception = Assert.Throws<ArgumentException>(() => new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            dataDirectory: null,
            Path.Combine(_root, "install"),
            Path.Combine(_root, "local"),
            name => name == LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable ? "relative-data" : null));

        Assert.Contains(LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rolling_log_keeps_current_and_one_old_file_within_the_limit()
    {
        var directories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            Path.Combine(_root, "explicit-root"));

        await RollingFileLogger.AppendLineAsync(directories, "test.log", new string('a', 100), 64);
        await RollingFileLogger.AppendLineAsync(directories, "test.log", new string('b', 100), 64);
        await RollingFileLogger.AppendLineAsync(directories, "test.log", new string('c', 100), 64);

        var path = directories.GetFilePath("test.log");
        Assert.True(File.Exists(path + ".old"));
        Assert.InRange(new FileInfo(path).Length, 0, 64);
        Assert.InRange(new FileInfo(path + ".old").Length, 0, 64);
        Assert.Contains("c", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
        Assert.Contains("b", await File.ReadAllTextAsync(path + ".old"), StringComparison.Ordinal);
    }

    [Fact]
    public void Rolling_log_handles_limits_smaller_than_the_truncation_suffix()
    {
        var directories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            Path.Combine(_root, "explicit-root"));

        RollingFileLogger.AppendLine(directories, "tiny.log", "larger than the limit", 1);

        Assert.InRange(new FileInfo(directories.GetFilePath("tiny.log")).Length, 0, 1);
    }

    [Fact]
    public void Audit_sink_keeps_its_allow_listed_json_line_format()
    {
        var directories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName,
            Path.Combine(_root, "explicit-root"));
        var sink = new JsonFileAuditSink(directories);
        sink.Record(new AuditEvent(DateTimeOffset.UnixEpoch, "chat.completions.failed", "provider-1", "request-1", 502, 7, "upstream_failed"));

        using var document = JsonDocument.Parse(File.ReadAllText(sink.FilePath));
        var root = document.RootElement;
        Assert.Equal("chat.completions.failed", root.GetProperty("operation").GetString());
        Assert.False(root.TryGetProperty("providerId", out _));
        Assert.Equal(LLMGateway.Core.Diagnostics.SafeLogFields.RequestId("request-1"), root.GetProperty("requestId").GetString());
        Assert.Equal("upstream_failed", root.GetProperty("errorCode").GetString());
        Assert.Equal(502, root.GetProperty("statusCode").GetInt32());
        Assert.False(root.TryGetProperty("prompt", out _));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Temporary test data cleanup is best effort.
        }
    }
}
