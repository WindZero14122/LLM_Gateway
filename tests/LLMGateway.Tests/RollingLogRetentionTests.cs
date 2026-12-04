using System.Globalization;
using LLMGateway.Infrastructure;
using LLMGateway.Server.Diagnostics;

namespace LLMGateway.Tests;

public sealed class RollingLogRetentionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "llmgateway-rolling-test-" + Guid.NewGuid());
    private readonly LocalAppDataDirectoryProvider _directories;

    public RollingLogRetentionTests() => _directories = new("LLMGateway", _root);

    [Fact]
    public async Task Size_rotation_keeps_one_bounded_previous_generation()
    {
        const string name = "audit.ndjson";
        var path = _directories.GetFilePath(name);
        await RollingFileLogger.AppendLineAsync(_directories, name, new string('a', 60), 80);
        await RollingFileLogger.AppendLineAsync(_directories, name, new string('b', 60), 80);
        await RollingFileLogger.AppendLineAsync(_directories, name, new string('c', 60), 80);
        Assert.InRange(new FileInfo(path).Length, 1, 80);
        Assert.InRange(new FileInfo(path + ".old").Length, 1, 80);
        Assert.StartsWith("c", await File.ReadAllTextAsync(path));
        Assert.StartsWith("b", await File.ReadAllTextAsync(path + ".old"));
    }

    [Fact]
    public async Task Continuous_appends_do_not_extend_a_generation_retention()
    {
        const string name = "LLMGateway-server.log";
        var path = _directories.GetFilePath(name);
        await RollingFileLogger.AppendLineAsync(_directories, name, "latest marker", 1024);
        var originalStart = DateTimeOffset.UtcNow.AddDays(-8);
        // Simulate an active file with a recent last write and an expired first record.
        await File.WriteAllTextAsync(path + ".period", originalStart.UtcTicks.ToString(CultureInfo.InvariantCulture));
        Assert.True(File.GetLastWriteTimeUtc(path) > DateTime.UtcNow.AddHours(-1));
        await RollingFileLogger.AppendLineAsync(_directories, name, "new generation", 1024);
        Assert.Equal("new generation", (await File.ReadAllTextAsync(path)).Trim());
        Assert.False(File.Exists(path + ".old"));
        Assert.True(File.Exists(path + ".period"));
    }

    [Fact]
    public async Task Startup_expires_owned_legacy_logs_while_detailed_logging_is_off()
    {
        var path = _directories.GetFilePath("request-bodies.log");
        await File.WriteAllTextAsync(path, "synthetic expired body");
        await File.WriteAllTextAsync(path + ".old", "synthetic expired body");
        var other = _directories.GetFilePath("unowned.log");
        await File.WriteAllTextAsync(other, "leave alone");
        foreach (var file in new[] { path, path + ".old", other })
            File.SetLastWriteTimeUtc(file, DateTime.UtcNow - RollingFileLogger.Retention - TimeSpan.FromHours(1));

        using var service = new RollingLogCleanupService(_directories);
        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".old"));
        Assert.True(File.Exists(other));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
