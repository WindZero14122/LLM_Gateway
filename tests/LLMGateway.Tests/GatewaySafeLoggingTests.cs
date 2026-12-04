using System.Net;
using System.Text;
using System.Text.Json;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure;
using LLMGateway.Server;
using LLMGateway.Server.Logging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LLMGateway.Tests;

public sealed class GatewaySafeLoggingTests
{
    private const string Secret = "synthetic-secret-6efebe";
    private const string ToolSecret = "synthetic-tool-args-0562";
    private const string PrivateCategory = "ThirdParty." + Secret;

    [Fact]
    public void Log_provider_does_not_evaluate_exception_formatter_scopes_or_arbitrary_state()
    {
        using var fixture = new TestLogs();
        using (var store = new GatewaySafeLogStore(fixture.Directories))
        using (var provider = new GatewaySafeLoggerProvider(store))
        {
            var logger = provider.CreateLogger(PrivateCategory);
            using var scope = logger.BeginScope(new HostileState());
            logger.Log(LogLevel.Warning, new EventId(41, Secret), new HostileState(),
                new HostileException(), static (_, _) => throw new InvalidOperationException("Must not evaluate formatter."));
        }

        var record = Assert.Single(fixture.ReadRecords());
        Assert.Equal("third_party", record.GetProperty("component").GetString());
        Assert.Equal("component_warning", record.GetProperty("event").GetString());
        Assert.Equal(41, record.GetProperty("componentEventId").GetInt32());
        Assert.Equal(nameof(HostileException), record.GetProperty("exceptionType").GetString());
        Assert.DoesNotContain(Secret, record.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Host_default_log_never_persists_secrets_on_http_and_component_failures()
    {
        using var fixture = new TestLogs();
        string? requestId = null;
        await using (var app = GatewayHost.CreateHost("http://127.0.0.1:0", fixture.Directories))
        {
            Assert.IsType<GatewaySafeLoggerProvider>(Assert.Single(app.Services.GetServices<ILoggerProvider>()));
            app.MapPost("/v1/synthetic/{marker}", async (HttpContext context) =>
            {
                requestId = context.TraceIdentifier;
                using var reader = new StreamReader(context.Request.Body);
                var body = await reader.ReadToEndAsync(context.RequestAborted);
                var logger = context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(PrivateCategory);
                var upstream = new InvalidOperationException(body, new Exception(Secret));
                upstream.Data["Authorization"] = context.Request.Headers.Authorization.ToString();
                using var scope = logger.BeginScope("{Cookie}", context.Request.Headers.Cookie.ToString());
                logger.LogError(upstream, "Upstream error {Body} {Query}", body, context.Request.QueryString);
                throw new SyntheticRequestException(
                    $"OAuth Token {Secret}, {context.Request.Path}, {context.Request.QueryString}, {body}", upstream);
            });
            await app.StartAsync();
            var address = Assert.Single(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses);
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(address) };
            using var message = new HttpRequestMessage(HttpMethod.Post, $"/v1/synthetic/{Secret}?api_key={Secret}")
            {
                Content = new StringContent("{\"tool_parameters\":\"" + ToolSecret + "\"}", Encoding.UTF8, "application/json")
            };
            message.Headers.TryAddWithoutValidation("Authorization", "Bearer " + Secret);
            message.Headers.TryAddWithoutValidation("Cookie", "session=" + Secret);
            message.Headers.TryAddWithoutValidation("X-Request-Id", Secret);
            using var response = await client.SendAsync(message);
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            await app.StopAsync();
        }

        Assert.NotNull(requestId);
        var records = fixture.ReadRecords();
        Assert.Contains(records, record =>
            record.GetProperty("event").GetString() == "request_exception" &&
            record.GetProperty("statusCode").GetInt32() == 500 &&
            record.GetProperty("requestId").GetString() == SafeLogFields.RequestId(requestId) &&
            record.GetProperty("exceptionType").GetString() == nameof(SyntheticRequestException) &&
            record.GetProperty("elapsedMs").GetInt64() >= 0);
        Assert.Contains(records, record =>
            record.TryGetProperty("component", out var value) && value.GetString() == "third_party" &&
            record.TryGetProperty("requestId", out var loggedRequestId) && loggedRequestId.GetString() == SafeLogFields.RequestId(requestId));
        foreach (var record in records)
        {
            var json = record.GetRawText();
            Assert.DoesNotContain(Secret, json, StringComparison.Ordinal);
            Assert.DoesNotContain(ToolSecret, json, StringComparison.Ordinal);
            Assert.DoesNotContain("Upstream error", json, StringComparison.Ordinal);
            Assert.DoesNotContain("Authorization", json, StringComparison.Ordinal);
            Assert.DoesNotContain("/v1/synthetic/", json, StringComparison.Ordinal);
        }
        Assert.False(File.Exists(fixture.Directories.GetFilePath("LLMGateway-app.log")));
    }

    [Fact]
    public void Emergency_projection_requires_a_fixed_event_and_never_formats_exception()
    {
        using var doc = JsonDocument.Parse(GatewayLogPrivacy.FormatException(GatewayLogEvent.BackendStartupFailure,
            new HostileException()));
        Assert.Equal("backend_startup_failure", doc.RootElement.GetProperty("event").GetString());
        Assert.Equal(nameof(HostileException), doc.RootElement.GetProperty("exceptionType").GetString());
        Assert.DoesNotContain(Secret, doc.RootElement.GetRawText(), StringComparison.Ordinal);
    }

    private sealed class HostileState
    {
        public override string ToString() => throw new InvalidOperationException(Secret);
    }

    private sealed class HostileException : Exception
    {
        public override string Message => throw new InvalidOperationException(Secret);
        public override string ToString() => throw new InvalidOperationException(Secret);
    }

    private sealed class SyntheticRequestException(string message, Exception inner) : Exception(message, inner);

    private sealed class TestLogs : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "LLMGateway.SafeLogging", Guid.NewGuid().ToString("N"));
        internal IDataDirectoryProvider Directories => new LocalAppDataDirectoryProvider("LLMGateway", _root);

        internal JsonElement[] ReadRecords()
        {
            var lines = File.ReadAllLines(Directories.GetFilePath(GatewaySafeLogStore.FileName));
            return lines.Select(line =>
            {
                using var document = JsonDocument.Parse(line);
                return document.RootElement.Clone();
            }).ToArray();
        }

        public void Dispose()
        {
            if (!Directory.Exists(_root)) return;
            // Host startup opens an SQLite pool even though this fixture has no data.
            var databasePath = Path.GetFullPath(Directories.GetFilePath("gateway.db"));
            ClearPool($"Data Source={databasePath}");
            ClearPool(new SqliteConnectionStringBuilder
            {
                DataSource = databasePath,
                Mode = SqliteOpenMode.ReadWrite,
                DefaultTimeout = 2
            }.ToString());
            Directory.Delete(_root, recursive: true);
        }

        private static void ClearPool(string connectionString)
        {
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            SqliteConnection.ClearPool(connection);
        }
    }
}
