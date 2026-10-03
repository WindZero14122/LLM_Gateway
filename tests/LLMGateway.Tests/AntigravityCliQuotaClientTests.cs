using System.Reflection;
using System.Runtime.ExceptionServices;
using LLMGateway.Core.Antigravity;
using LLMGateway.Core.Quota;
using LLMGateway.Providers.Antigravity;

namespace LLMGateway.Tests;

public sealed class AntigravityCliQuotaClientTests
{
    private static readonly DateTimeOffset FetchedAt = new(2026, 10, 4, 3, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ParseReport_reads_snake_case_and_camel_case_groups_and_buckets()
    {
        const string json = """
            {
              "status": "SUCCESS",
              "command": {
                "name": "usage",
                "data": {
                  "plan_type": "pro",
                  "description": "Usage overview",
                  "groups": [
                    {
                      "id": "gemini",
                      "display_name": "Gemini",
                      "buckets": [
                        {
                          "bucket_id": "five-hour",
                          "display_name": "5 hour",
                          "remaining_fraction": 0.375,
                          "reset_time": "2026-10-04T08:00:00Z",
                          "disabled": true,
                          "window": "5h"
                        },
                        {
                          "bucketId": "weekly",
                          "displayName": "Weekly",
                          "remaining": { "case": "remainingFraction", "value": 0.8 },
                          "resetTime": "2026-10-11T00:00:00+00:00",
                          "disabled": false,
                          "window": "weekly"
                        }
                      ]
                    },
                    {
                      "id": "claude",
                      "displayName": "Claude",
                      "buckets": [
                        {
                          "id": "monthly",
                          "name": "Monthly",
                          "remaining": { "case": "other", "value": 0.4 },
                          "resetTime": "not-a-date",
                          "disabled": true,
                          "window": "monthly"
                        }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var snapshot = ParseReport(json);

        Assert.Equal(FetchedAt, snapshot.FetchedAtUtc);
        Assert.Equal(AntigravityQuotaSource.OfficialCli, snapshot.Source);
        Assert.Equal(AntigravityQuotaIdentityStatus.Unverified, snapshot.IdentityStatus);
        Assert.Equal("pro", snapshot.PlanType);
        Assert.Equal("Usage overview", snapshot.Description);
        Assert.Equal(2, snapshot.Groups.Count);

        var gemini = snapshot.Groups[0];
        Assert.Equal("gemini", gemini.Id);
        Assert.Equal("Gemini", gemini.DisplayName);
        Assert.Equal(2, gemini.Buckets.Count);
        Assert.Equal("five-hour", gemini.Buckets[0].BucketId);
        Assert.Equal("5 hour", gemini.Buckets[0].DisplayName);
        Assert.Equal(0.375m, gemini.Buckets[0].RemainingFraction);
        Assert.Equal(new DateTimeOffset(2026, 10, 4, 8, 0, 0, TimeSpan.Zero), gemini.Buckets[0].ResetsAtUtc);
        Assert.True(gemini.Buckets[0].Disabled);
        Assert.Equal("5h", gemini.Buckets[0].Window);
        Assert.Equal("weekly", gemini.Buckets[1].BucketId);
        Assert.Equal(0.8m, gemini.Buckets[1].RemainingFraction);
        Assert.False(gemini.Buckets[1].Disabled);
        Assert.Equal("weekly", gemini.Buckets[1].Window);

        var claudeBucket = Assert.Single(snapshot.Groups[1].Buckets);
        Assert.Equal("claude", snapshot.Groups[1].Id);
        Assert.Equal("Claude", snapshot.Groups[1].DisplayName);
        Assert.Null(claudeBucket.RemainingFraction);
        Assert.Null(claudeBucket.ResetsAtUtc);
        Assert.True(claudeBucket.Disabled);
        Assert.Equal("monthly", claudeBucket.Window);
    }

    [Fact]
    public void ParseReport_preserves_missing_fraction_as_unknown()
    {
        var bucket = Assert.Single(Assert.Single(ParseReport(ReportWithBucket(string.Empty)).Groups).Buckets);

        Assert.Null(bucket.RemainingFraction);
        Assert.Null(bucket.GetRemainingPercent());
        Assert.Null(bucket.GetUsedPercent());
        Assert.Null(bucket.GetRemainingSweepFraction());
        Assert.Equal(QuotaRingState.Unknown, bucket.GetRemainingRingState());
    }

    [Fact]
    public void ParseReport_treats_fraction_above_one_as_unknown()
    {
        var bucket = Assert.Single(Assert.Single(ParseReport(ReportWithBucket("\"remainingFraction\": 1.01")).Groups).Buckets);

        Assert.Null(bucket.RemainingFraction);
        Assert.Null(bucket.GetRemainingPercent());
        Assert.Equal(QuotaRingState.Unknown, bucket.GetRemainingRingState());
    }

    [Theory]
    [InlineData("""{"status":"ERROR","command":{"name":"usage","data":{"groups":[{"buckets":[{"id":"weekly"}]}]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"models","data":{"groups":[{"buckets":[{"id":"weekly"}]}]}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{}}}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}""")]
    [InlineData("not-json")]
    public void ParseReport_rejects_invalid_reports_with_stable_code(string json)
    {
        var exception = Assert.Throws<AntigravityCliQuotaException>(() => ParseReport(json));

        Assert.Equal("antigravity_cli_response_invalid", exception.Code);
    }

    [Fact]
    public async Task ReadAsync_rejects_versions_older_than_1_1_11_before_usage_command()
    {
        var runner = new FakeRunner(new AntigravityCliProcessResult(0, "1.1.10"));

        var exception = await Assert.ThrowsAsync<AntigravityCliQuotaException>(async () =>
            await WithFakeExecutableAsync(path => new AntigravityCliQuotaClient(runner).ReadAsync(path)));

        Assert.Equal("antigravity_cli_version_unsupported", exception.Code);
        Assert.Single(runner.Calls);
        Assert.Equal(new[] { "--version" }, runner.Calls[0].Arguments);
    }

    [Theory]
    [InlineData("1.1.11")]
    [InlineData("1.1.12")]
    [InlineData("1.2.0")]
    public async Task ReadAsync_runs_version_and_usage_with_exact_arguments(string version)
    {
        var runner = new FakeRunner(
            new AntigravityCliProcessResult(0, version),
            new AntigravityCliProcessResult(0, ReportWithBucket("\"remainingFraction\": 0.25")));

        var snapshot = await WithFakeExecutableAsync(path =>
            new AntigravityCliQuotaClient(runner, () => FetchedAt).ReadAsync(path));

        Assert.Equal(FetchedAt, snapshot.FetchedAtUtc);
        Assert.Equal(2, runner.Calls.Count);
        Assert.Equal(new[] { "--version" }, runner.Calls[0].Arguments);
        Assert.Equal(new[] { "-p", "/usage", "--output-format", "json", "--print-timeout", "90s" }, runner.Calls[1].Arguments);
        Assert.Equal(AntigravityCliQuotaClient.UsageTimeout, runner.Calls[1].Timeout);
        Assert.Equal(AntigravityCliQuotaClient.MaximumUsageOutputBytes, runner.Calls[1].MaximumOutputBytes);
    }

    [Fact]
    public async Task ReadAsync_maps_nonzero_usage_exit_code()
    {
        var runner = new FakeRunner(
            new AntigravityCliProcessResult(0, "1.1.11"),
            new AntigravityCliProcessResult(7, "failure"));

        var exception = await Assert.ThrowsAsync<AntigravityCliQuotaException>(async () =>
            await WithFakeExecutableAsync(path => new AntigravityCliQuotaClient(runner).ReadAsync(path)));

        Assert.Equal("antigravity_cli_failed", exception.Code);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Theory]
    [InlineData("timeout", "antigravity_cli_timeout")]
    [InlineData("large", "antigravity_cli_output_too_large")]
    public async Task ReadAsync_maps_timeout_and_output_limit(string scenario, string expectedCode)
    {
        var runner = new FakeRunner(
            new AntigravityCliProcessResult(0, "1.1.11"),
            scenario == "timeout"
                ? new TimeoutException("timeout")
                : new InvalidDataException("too large"));

        var exception = await Assert.ThrowsAsync<AntigravityCliQuotaException>(async () =>
            await WithFakeExecutableAsync(path => new AntigravityCliQuotaClient(runner).ReadAsync(path)));

        Assert.Equal(expectedCode, exception.Code);
        Assert.Equal(2, runner.Calls.Count);
    }

    [Fact]
    public void Bucket_percentages_and_ring_values_distinguish_unknown_zero_and_full()
    {
        var unknown = new AntigravityQuotaBucket("unknown", "Unknown", null, null, null, false, null);
        var empty = new AntigravityQuotaBucket("empty", "Empty", 0m, null, null, false, null);
        var full = new AntigravityQuotaBucket("full", "Full", 1m, null, null, false, null);
        var partial = new AntigravityQuotaBucket("partial", "Partial", 0.376m, null, null, false, null);

        Assert.Null(unknown.GetRemainingPercent());
        Assert.Null(unknown.GetUsedPercent());
        Assert.Null(unknown.GetRemainingSweepFraction());
        Assert.Equal(QuotaRingState.Unknown, unknown.GetRemainingRingState());

        Assert.Equal(0m, empty.GetRemainingPercent());
        Assert.Equal(100m, empty.GetUsedPercent());
        Assert.Equal(0d, empty.GetRemainingSweepFraction());
        Assert.Equal(QuotaRingState.Red, empty.GetRemainingRingState());

        Assert.Equal(100m, full.GetRemainingPercent());
        Assert.Equal(0m, full.GetUsedPercent());
        Assert.Equal(1d, full.GetRemainingSweepFraction());
        Assert.Equal(QuotaRingState.Green, full.GetRemainingRingState());

        Assert.Equal(37.6m, partial.GetRemainingPercent());
        Assert.Equal(62.4m, partial.GetUsedPercent());
        Assert.Equal(0.376d, partial.GetRemainingSweepFraction());
        Assert.Equal(QuotaRingState.Yellow, partial.GetRemainingRingState());
    }

    [Fact]
    public void Resolve_rejects_a_configured_executable_that_is_not_agy_exe()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agy-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "cmd.exe");
        File.WriteAllText(path, string.Empty);
        try
        {
            var exception = Assert.Throws<AntigravityCliQuotaException>(() => AntigravityCliLocator.Resolve(path));

            Assert.Equal("antigravity_cli_not_found", exception.Code);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }
    private static AntigravityQuotaSnapshot ParseReport(string json)
    {
        var method = typeof(AntigravityCliQuotaClient).GetMethod("ParseReport", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("ParseReport was not found.");
        try
        {
            return (AntigravityQuotaSnapshot)(method.Invoke(null, new object[] { json, FetchedAt })
                ?? throw new InvalidOperationException("ParseReport returned null."));
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }

    private static string ReportWithBucket(string bucketProperties)
        => "{\"status\":\"SUCCESS\",\"command\":{\"name\":\"usage\",\"data\":{\"groups\":[{\"id\":\"test\",\"buckets\":[{\"id\":\"window\""
            + (bucketProperties.Length == 0 ? string.Empty : "," + bucketProperties)
            + "}]}]}}}";

    private static async Task<T> WithFakeExecutableAsync<T>(Func<string, Task<T>> action)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"agy-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "agy.exe");
        await File.WriteAllTextAsync(path, string.Empty);
        try
        {
            return await action(path);
        }
        finally
        {
            File.Delete(path);
            Directory.Delete(directory);
        }
    }

    private sealed class FakeRunner(params object[] outcomes) : IAntigravityCliProcessRunner
    {
        private readonly Queue<object> _outcomes = new(outcomes);
        public List<RunnerCall> Calls { get; } = [];

        public Task<AntigravityCliProcessResult> RunAsync(
            string executablePath,
            IReadOnlyList<string> arguments,
            TimeSpan timeout,
            int maximumOutputBytes,
            CancellationToken cancellationToken)
        {
            Calls.Add(new RunnerCall(executablePath, arguments.ToArray(), timeout, maximumOutputBytes));
            var outcome = _outcomes.Dequeue();
            return outcome switch
            {
                AntigravityCliProcessResult result => Task.FromResult(result),
                Exception exception => Task.FromException<AntigravityCliProcessResult>(exception),
                _ => throw new InvalidOperationException("Unsupported fake process outcome.")
            };
        }
    }

    private sealed record RunnerCall(
        string ExecutablePath,
        IReadOnlyList<string> Arguments,
        TimeSpan Timeout,
        int MaximumOutputBytes);
}
