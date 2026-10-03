using System.Net;
using LLMGateway.Core.Antigravity;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers.Antigravity;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;

namespace LLMGateway.Tests;

public sealed class AntigravityQuotaServiceTests
{
    private const string SuccessfulUsageReport = """
        {
          "status": "SUCCESS",
          "command": {
            "name": "usage",
            "data": {
              "planType": "pro",
              "groups": [
                {
                  "id": "gemini",
                  "displayName": "Gemini",
                  "buckets": [
                    {
                      "id": "five-hour",
                      "displayName": "5 hours",
                      "remainingFraction": 0.625,
                      "resetTime": "2026-10-04T12:00:00Z",
                      "window": "5h"
                    },
                    {
                      "id": "weekly",
                      "displayName": "Weekly",
                      "remainingFraction": 0.4,
                      "window": "weekly"
                    }
                  ]
                },
                {
                  "id": "claude",
                  "displayName": "Claude",
                  "buckets": [
                    {
                      "id": "weekly",
                      "displayName": "Weekly",
                      "remainingFraction": 0.8,
                      "window": "weekly"
                    }
                  ]
                }
              ]
            }
          }
        }
        """;

    [Fact]
    public async Task ReadAsync_throws_disabled_code_by_default()
    {
        using var fixture = await TestFixture.CreateAsync();
        var runner = new FakeRunner();
        var service = fixture.CreateService(runner);

        var exception = await Assert.ThrowsAsync<AntigravityCliQuotaException>(() => service.ReadAsync());

        Assert.Equal("antigravity_cli_disabled", exception.Code);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task ReadAsync_returns_dynamic_snapshot_from_configured_cli()
    {
        using var fixture = await TestFixture.CreateAsync();
        var executablePath = fixture.CreateExecutable();
        await fixture.EnableAsync(executablePath);
        var runner = new FakeRunner(
            new AntigravityCliProcessResult(0, "1.1.11"),
            new AntigravityCliProcessResult(0, SuccessfulUsageReport));
        var service = fixture.CreateService(runner);

        var snapshot = await service.ReadAsync();

        Assert.Equal(AntigravityQuotaSource.OfficialCli, snapshot.Source);
        Assert.Equal(AntigravityQuotaIdentityStatus.Unverified, snapshot.IdentityStatus);
        Assert.Null(snapshot.AccountDisplayName);
        Assert.Equal("pro", snapshot.PlanType);
        Assert.Equal(2, snapshot.Groups.Count);
        Assert.Equal("gemini", snapshot.Groups[0].Id);
        Assert.Equal("Gemini", snapshot.Groups[0].DisplayName);
        Assert.Equal(new[] { "five-hour", "weekly" }, snapshot.Groups[0].Buckets.Select(bucket => bucket.BucketId));
        Assert.Equal(0.625m, snapshot.Groups[0].Buckets[0].RemainingFraction);
        Assert.Equal("claude", snapshot.Groups[1].Id);
        Assert.Equal("weekly", Assert.Single(snapshot.Groups[1].Buckets).Window);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(new[] { "--version" }, runner.Calls[0].Arguments);
        Assert.Equal(AntigravityCliQuotaClient.UsageArguments, runner.Calls[1].Arguments);
        Assert.All(runner.Calls, call => Assert.Equal(Path.GetFullPath(executablePath), call.ExecutablePath));
    }

    [Fact]
    public async Task ReadAsync_succeeds_without_provider_or_oauth_account_configuration()
    {
        using var fixture = await TestFixture.CreateAsync();
        var executablePath = fixture.CreateExecutable();
        await fixture.EnableAsync(executablePath);
        var configuration = await fixture.Repository.LoadAsync();
        Assert.Empty(configuration.Providers);
        var runner = new FakeRunner(
            new AntigravityCliProcessResult(0, "1.1.11"),
            new AntigravityCliProcessResult(0, SuccessfulUsageReport));

        var snapshot = await fixture.CreateService(runner).ReadAsync();

        Assert.Null(snapshot.AccountDisplayName);
        Assert.Equal(AntigravityQuotaIdentityStatus.Unverified, snapshot.IdentityStatus);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public async Task Native_usage_endpoint_requires_local_api_key_and_old_cli_route_is_retired()
    {
        var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
        var app = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
        HttpClient? client = null;
        try
        {
            await app.StartAsync();
            client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

            using var response = await client.GetAsync("/admin/oauth/antigravity/usage");
            using var retiredResponse = await client.GetAsync("/admin/oauth/antigravity/quota");

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.Equal(HttpStatusCode.Gone, retiredResponse.StatusCode);
        }
        finally
        {
            client?.Dispose();
            await app.StopAsync();
            await app.DisposeAsync();
            DeleteTemporaryStore(directories, root);
        }
    }

    private sealed class TestFixture : IDisposable
    {
        private readonly string _root;

        private TestFixture(string root, LocalAppDataDirectoryProvider directories, SqliteGatewayConfigurationRepository repository)
        {
            _root = root;
            Directories = directories;
            Repository = repository;
        }

        public LocalAppDataDirectoryProvider Directories { get; }
        public SqliteGatewayConfigurationRepository Repository { get; }

        public static async Task<TestFixture> CreateAsync()
        {
            var root = Path.Combine(Path.GetTempPath(), "LLMGateway.Tests", Guid.NewGuid().ToString("N"));
            var directories = new LocalAppDataDirectoryProvider("GatewayData", root);
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync();
            return new TestFixture(root, directories, repository);
        }

        public string CreateExecutable()
        {
            var path = Path.Combine(_root, "agy.exe");
            File.WriteAllBytes(path, []);
            return path;
        }

        public async Task EnableAsync(string executablePath)
        {
            await Repository.SetAppSettingAsync(AntigravityQuotaSettingKeys.Enabled, "true");
            await Repository.SetAppSettingAsync(AntigravityQuotaSettingKeys.CliPath, executablePath);
        }

        public AntigravityQuotaService CreateService(IAntigravityCliProcessRunner runner)
            => new(Repository, new AntigravityCliQuotaClient(runner));

        public void Dispose()
            => DeleteTemporaryStore(Directories, _root);
    }

    private sealed class FakeRunner(params AntigravityCliProcessResult[] results) : IAntigravityCliProcessRunner
    {
        private readonly Queue<AntigravityCliProcessResult> _results = new(results);

        public List<RunnerCall> Calls { get; } = [];

        public Task<AntigravityCliProcessResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            int maximumOutputBytes,
            CancellationToken cancellationToken)
        {
            Calls.Add(new RunnerCall(executablePath, arguments.ToArray()));
            return Task.FromResult(_results.Dequeue());
        }
    }

    private sealed record RunnerCall(string ExecutablePath, IReadOnlyList<string> Arguments);

    private static void DeleteTemporaryStore(LocalAppDataDirectoryProvider directories, string root)
    {
        using (var connection = new SqliteConnection($"Data Source={directories.GetFilePath("gateway.db")}"))
        {
            SqliteConnection.ClearPool(connection);
        }

        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (DirectoryNotFoundException)
        {
        }
    }
}
