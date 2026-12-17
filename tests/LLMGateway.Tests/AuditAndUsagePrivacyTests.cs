using System.Text.Json;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class AuditAndUsagePrivacyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.LogPrivacy." + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("sk-synthetic-audit-value")]
    [InlineData("Authorization: Bearer synthetic-oauth; Cookie: synthetic-cookie")]
    [InlineData("{\"prompt\":\"synthetic-prompt\",\"arguments\":\"synthetic-tool-parameters\"}")]
    [InlineData("f481aacf97834a7894313a73a49354b4")]
    public void Audit_persists_only_structured_safe_metadata(string sensitive)
    {
        var sink = new JsonFileAuditSink(Path.Combine(_root, "audit.ndjson"));
        sink.Record(new AuditEvent(DateTimeOffset.UnixEpoch, sensitive, sensitive, sensitive, 502, 7, sensitive));
        sink.Record(new AuditEvent(DateTimeOffset.UnixEpoch, "chat.completions.failed", sensitive, sensitive, 502, 8, "upstream_http_error"));
        var lines = File.ReadAllLines(sink.FilePath);
        Assert.Equal(2, lines.Length);
        foreach (var line in lines) Assert.DoesNotContain(sensitive, line, StringComparison.Ordinal);
        using var unknown = JsonDocument.Parse(lines[0]);
        using var known = JsonDocument.Parse(lines[1]);
        Assert.Equal("audit.event", unknown.RootElement.GetProperty("operation").GetString());
        Assert.Equal("unclassified_error", unknown.RootElement.GetProperty("errorCode").GetString());
        Assert.False(unknown.RootElement.TryGetProperty("providerId", out _));
        Assert.Equal(SafeLogFields.RequestId(sensitive), unknown.RootElement.GetProperty("requestId").GetString());
        Assert.Equal(unknown.RootElement.GetProperty("requestId").GetString(), known.RootElement.GetProperty("requestId").GetString());
        Assert.Equal("upstream_http_error", known.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(502, known.RootElement.GetProperty("statusCode").GetInt32());
        Assert.Equal(8, known.RootElement.GetProperty("durationMilliseconds").GetInt64());
    }

    [Fact]
    public async Task Ledger_does_not_store_arbitrary_error_codes_and_preserves_metrics()
    {
        const string sensitive = "opaque_synthetic_secret";
        var directories = new LocalAppDataDirectoryProvider("GatewayData", _root);
        await new SqliteGatewayConfigurationRepository(directories).InitializeAsync();
        var sqlite = new SqliteUsageLedger(directories);
        var memory = new InMemoryUsageLedger();
        var now = DateTimeOffset.UtcNow;
        var attempt = new UsageAttempt("provider", "model", "upstream", 502, false, false,
            new UsageTokens(101, 81, null, 20, null, 121), 10, 22, FailureReason: sensitive);
        var record = new UsageRecord("record-for-privacy-test", now, "model-group", true, 502, 50,
            [attempt, attempt with { FailureReason = "ResponseEnded" }]);
        foreach (IUsageLedger ledger in new IUsageLedger[] { sqlite, memory })
        {
            await ledger.RecordAsync(record);
            var saved = Assert.Single(await ledger.GetRecentAsync());
            Assert.Equal("model-group", saved.PublicModelId);
            Assert.Equal(50L, saved.DurationMilliseconds);
            Assert.All(saved.Attempts, item => Assert.Equal(81L, item.Tokens.CachedReadTokens));
            Assert.Equal(new[] { "ResponseEnded", "unclassified_error" },
                saved.Attempts.Select(item => item.FailureReason).OrderBy(value => value, StringComparer.Ordinal));
        }

        // Test the actual on-disk column as well as the projection on read.
        await using var connection = new SqliteConnection($"Data Source={directories.GetFilePath("gateway.db")};Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT FailureReason FROM upstream_attempts ORDER BY FailureReason COLLATE BINARY";
        await using var rows = await command.ExecuteReaderAsync();
        Assert.True(await rows.ReadAsync());
        Assert.Equal("ResponseEnded", rows.GetString(0));
        Assert.True(await rows.ReadAsync());
        Assert.Equal("unclassified_error", rows.GetString(0));
        Assert.False(await rows.ReadAsync());
    }

    public void Dispose()
    {
        var databasePath = new LocalAppDataDirectoryProvider("GatewayData", _root).GetFilePath("gateway.db");
        ClearPool($"Data Source={databasePath}");
        ClearPool(new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString());
        ClearPool(new SqliteConnectionStringBuilder { DataSource = databasePath, DefaultTimeout = 2 }.ToString());
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    private static void ClearPool(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        SqliteConnection.ClearPool(connection);
    }
}
