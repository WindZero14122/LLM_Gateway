using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Core.Usage;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Providers;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

internal static class Program
{
    private const string BenchmarkLocalApiKey = "sk-benchmark-local-only";
    private const string ProviderId = "benchmark-provider";
    private const string PublicModelId = "Benchmark/Fixture";
    private const string UpstreamModelId = "upstream-benchmark-fixture";
    private const int UpstreamFirstByteDelayMs = 20;
    private const int StreamPayloadBytes = 256 * 1024;
    private const int StreamChunkBytes = 4 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0)
        {
            return args[0] switch
            {
                "--gateway-worker" => await RunGatewayWorkerAsync(args).ConfigureAwait(false),
                "--upstream-worker" => await RunUpstreamWorkerAsync(args).ConfigureAwait(false),
                _ => await RunParentAsync(args).ConfigureAwait(false)
            };
        }

        return await RunParentAsync(args).ConfigureAwait(false);
    }

    private static async Task<int> RunParentAsync(string[] args)
    {
        var options = ParseArguments(args);
        var tempBase = Path.Combine(Path.GetTempPath(), "LLMGateway.PerformanceBenchmarks");
        var runRoot = Path.Combine(tempBase, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runRoot);

        WorkerProcess? upstream = null;
        WorkerProcess? gateway = null;
        using var gatewayClient = new HttpClient(new SocketsHttpHandler { MaxConnectionsPerServer = 128, UseProxy = false })
        {
            Timeout = TimeSpan.FromMinutes(3)
        };
        try
        {
            var upstreamPort = ReserveLoopbackPort();
            var gatewayPort = ReserveLoopbackPort();
            var assemblyPath = Assembly.GetExecutingAssembly().Location;
            upstream = await WorkerProcess.StartAsync(assemblyPath, "--upstream-worker", upstreamPort.ToString(),
                workingDirectory: FindRepositoryRoot()).ConfigureAwait(false);
            await upstream.WaitReadyAsync().ConfigureAwait(false);
            gateway = await WorkerProcess.StartAsync(assemblyPath, "--gateway-worker", Path.Combine(runRoot, "gateway"),
                gatewayPort.ToString(), upstreamPort.ToString(), workingDirectory: FindRepositoryRoot()).ConfigureAwait(false);
            await gateway.WaitReadyAsync().ConfigureAwait(false);

            var gatewayBase = new Uri($"http://127.0.0.1:{gatewayPort}/");
            gatewayClient.BaseAddress = gatewayBase;
            using var readiness = await gatewayClient.GetAsync("__bench/ready").ConfigureAwait(false);
            readiness.EnsureSuccessStatusCode();
            var warmup = await SendOneAsync(gatewayClient, CreateRequestBody(64 * 1024, streaming: false), streaming: false).ConfigureAwait(false);
            var streamWarmup = await SendOneAsync(gatewayClient, CreateRequestBody(64 * 1024, streaming: true), streaming: true).ConfigureAwait(false);
            if (!warmup.Success || !streamWarmup.Success)
                throw new InvalidOperationException("Synthetic upstream warm-up did not produce valid protocol responses.");

            var results = new List<ScenarioResult>();
            results.Add(await RunIdleScenarioAsync(gatewayClient, "idle_before_load", TimeSpan.FromSeconds(2)).ConfigureAwait(false));
            var scenarios = new (string Name, int BodyBytes, int Requests, int Concurrency, bool Streaming)[]
            {
                ("chat_64k_serial", 64 * 1024, 24, 1, false),
                ("chat_64k_concurrent16", 64 * 1024, 48, 16, false),
                ("chat_1m_concurrent8", 1024 * 1024, 24, 8, false),
                ("chat_4m_concurrent8", 4 * 1024 * 1024, 16, 8, false),
                ("stream_256k_concurrent8", 64 * 1024, 24, 8, true),
                ("stream_256k_concurrent16", 64 * 1024, 24, 16, true)
            };

            foreach (var scenario in scenarios)
            {
                results.Add(await RunHttpScenarioAsync(gatewayClient, scenario.Name, scenario.BodyBytes,
                    scenario.Requests, scenario.Concurrency, scenario.Streaming).ConfigureAwait(false));
            }
            results.Add(await RunIdleScenarioAsync(gatewayClient, "idle_after_load", TimeSpan.FromSeconds(2)).ConfigureAwait(false));

            results.Add(await RunCatalogScenarioAsync(gatewayClient).ConfigureAwait(false));
            results.Add(await RunQueueScenarioAsync(gatewayClient).ConfigureAwait(false));
            foreach (var concurrency in new[] { 1, 4, 16 })
                results.Add(await RunSqliteScenarioAsync(gatewayClient, concurrency, 48).ConfigureAwait(false));
            results.Add(await RunReplayCacheScenarioAsync(gatewayClient, entries: 480, payloadBytes: 96 * 1024).ConfigureAwait(false));

            var upstreamMetricsBeforeStop = await GetUpstreamConnectionsAsync(upstreamPort).ConfigureAwait(false);
            gatewayClient.Dispose();
            await gateway.StopAsync().ConfigureAwait(false);
            var release = await WaitForConnectionsToDrainAsync(upstreamPort, timeout: TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var report = new BenchmarkReport(
                DateTimeOffset.UtcNow,
                GetCommit(),
                GetProductSourceFingerprint(),
                GetProductSourceDirty(),
                typeof(GatewayHost).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "unknown",
                new EnvironmentStamp(Environment.OSVersion.ToString(), RuntimeInformation.FrameworkDescription,
                    RuntimeInformation.ProcessArchitecture.ToString(), Environment.ProcessorCount),
                new BenchmarkSettings(UpstreamFirstByteDelayMs, StreamPayloadBytes,
                    scenarios.Select(static item => new HttpScenarioSetting(item.Name, item.BodyBytes, item.Requests, item.Concurrency, item.Streaming)).ToArray(),
                    "isolated Kestrel, direct loopback, no TLS, no proxy"),
                results,
                new ConnectionLifecycleResult(upstreamMetricsBeforeStop.ActiveConnections,
                    release.ActiveConnections, release.ElapsedMilliseconds));

            var json = JsonSerializer.Serialize(report, JsonOptions);
            if (options.OutputPath is not null)
            {
                var outputPath = Path.GetFullPath(options.OutputPath);
                Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
                await File.WriteAllTextAsync(outputPath, json, new UTF8Encoding(false)).ConfigureAwait(false);
            }
            Console.WriteLine(json);
            if (options.ComparePath is not null)
            {
                var previous = JsonSerializer.Deserialize<BenchmarkReport>(
                    await File.ReadAllTextAsync(options.ComparePath).ConfigureAwait(false), JsonOptions)
                    ?? throw new InvalidDataException("The comparison report is empty or invalid.");
                PrintComparison(previous, report);
            }

            return 0;
        }
        finally
        {
            if (gateway is not null) await gateway.DisposeAsync().ConfigureAwait(false);
            if (upstream is not null) await upstream.DisposeAsync().ConfigureAwait(false);
            DeleteRunDirectory(tempBase, runRoot);
        }
    }

    private static async Task<int> RunGatewayWorkerAsync(string[] args)
    {
        if (args.Length != 4) throw new ArgumentException("Gateway worker requires a data directory, gateway port and upstream port.");
        var dataRoot = Path.GetFullPath(args[1]);
        var gatewayPort = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
        var upstreamPort = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
        var directories = new LocalAppDataDirectoryProvider("LLMGateway.PerformanceBenchmarks", dataRoot);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync().ConfigureAwait(false);
        var protector = new WindowsDpapiSecretProtector();
        var protectedKey = protector.Protect("benchmark-upstream-key-only");
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("benchmark-local", "Isolated benchmark",
            LocalApiKey.ComputeSecretHash(BenchmarkLocalApiKey), true, DateTime.UtcNow, null)).ConfigureAwait(false);
        var provider = new StoredProvider(ProviderId, "Benchmark", $"http://127.0.0.1:{upstreamPort}/v1",
            protectedKey, true, 0, TestConcurrency: 4, TimeoutSeconds: 30,
            Protocol: UpstreamProtocol.ChatCompletions);
        await repository.UpsertProviderAsync(provider).ConfigureAwait(false);
        await repository.UpsertProviderModelAsync(new StoredProviderModel("benchmark-model", ProviderId,
            UpstreamModelId, "Fixture", "{}", true, 0)).ConfigureAwait(false);
        var loaded = await repository.LoadAsync().ConfigureAwait(false);
        var storedProvider = loaded.Providers.Single(item => item.Id == ProviderId);
        var credential = new StoredProviderCredential("benchmark-credential", ProviderId, "Isolated benchmark",
            protectedKey, provider.BaseUrl, UpstreamProtocol.ChatCompletions, true, 0);
        await repository.SaveProviderCredentialsAsync(ProviderId, storedProvider.CredentialRevision,
            ProviderCredentialStrategy.PrimaryBackup, [credential], credential.Id,
            legacyKeyIsUnconfigured: false).ConfigureAwait(false);

        var app = GatewayHost.CreateHost($"http://127.0.0.1:{gatewayPort}", directories);
        var state = new GatewayWorkerState(directories,
            app.Services.GetRequiredService<IUsageLedger>(),
            app.Services.GetRequiredService<GatewayCatalog>(),
            app.Services.GetRequiredService<ResponsesReplayStores>().DirectLegacy);
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.MapGet("/__bench/ready", () => Results.Ok(new { ready = true }));
        app.MapGet("/__bench/metrics", () => Results.Json(state.ReadMetrics(), JsonOptions));
        app.MapPost("/__bench/metrics/reset", () => Results.Json(state.ResetPeaks(), JsonOptions));
        app.MapGet("/__bench/catalog", (int? iterations) =>
        {
            var before = state.ReadMetrics();
            var result = RunCatalogLookup(state.Catalog, iterations ?? 2_000);
            var after = state.ReadMetrics();
            var delta = ProcessDelta.Between(before, after, TimeSpan.FromMilliseconds(result.ElapsedMilliseconds), result.Operations);
            return Results.Json(result with { ProcessDelta = delta }, JsonOptions);
        });
        app.MapGet("/__bench/gate", async (int? operations, int? capacity, int? maxQueued, int? holdMs)
            => Results.Json(await MeasureAdmissionGateAsync(operations ?? 32, capacity ?? 4,
                maxQueued ?? 8, holdMs ?? 40).ConfigureAwait(false), JsonOptions));
        app.MapGet("/__bench/sqlite", async (int? operations, int? concurrency) =>
        {
            var before = state.ReadMetrics();
            var result = await MeasureSqliteAsync(state.UsageLedger, operations ?? 48,
                concurrency ?? 4).ConfigureAwait(false);
            var after = state.ReadMetrics();
            var delta = ProcessDelta.Between(before, after, TimeSpan.FromMilliseconds(result.ElapsedMilliseconds), result.Operations);
            return Results.Json(result with { ProcessDelta = delta }, JsonOptions);
        });
        app.MapGet("/__bench/cache", (int? entries, int? payloadBytes)
            => Results.Json(FillReplayCache(state.ReplayStore, entries ?? 480,
                payloadBytes ?? 96 * 1024), JsonOptions));
        app.MapPost("/__bench/shutdown", async context =>
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            await context.Response.CompleteAsync().ConfigureAwait(false);
            shutdown.TrySetResult();
        });
        await app.StartAsync().ConfigureAwait(false);
        Console.WriteLine("READY");
        Console.Out.Flush();
        try { await shutdown.Task.ConfigureAwait(false); }
        finally
        {
            state.Dispose();
            await app.StopAsync().ConfigureAwait(false);
            await app.DisposeAsync().ConfigureAwait(false);
        }
        return 0;
    }

    private static async Task<int> RunUpstreamWorkerAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Upstream worker requires a loopback port.");
        var port = int.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));
        var app = builder.Build();
        var connections = new ConnectionTracker();
        var shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/v1/chat/completions")) connections.Register(context);
            await next(context).ConfigureAwait(false);
        });
        app.MapGet("/__bench/connections", () => Results.Json(connections.Snapshot(), JsonOptions));
        app.MapGet("/v1/bench/connections", () => Results.Json(connections.Snapshot(), JsonOptions));
        app.MapPost("/__bench/shutdown", async context =>
        {
            context.Response.StatusCode = StatusCodes.Status202Accepted;
            await context.Response.CompleteAsync().ConfigureAwait(false);
            shutdown.TrySetResult();
        });
        app.MapPost("/v1/chat/completions", HandleSyntheticCompletionAsync);
        await app.StartAsync().ConfigureAwait(false);
        Console.WriteLine("READY");
        Console.Out.Flush();
        try { await shutdown.Task.ConfigureAwait(false); }
        finally { await app.StopAsync().ConfigureAwait(false); await app.DisposeAsync().ConfigureAwait(false); }
        return 0;
    }

    private static async Task HandleSyntheticCompletionAsync(HttpContext context)
    {
        await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted).ConfigureAwait(false);
        await Task.Delay(UpstreamFirstByteDelayMs, context.RequestAborted).ConfigureAwait(false);
        if (!string.Equals(context.Request.Headers.Authorization.ToString(), "Bearer benchmark-upstream-key-only", StringComparison.Ordinal))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync("{}", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        if (context.Request.Headers.Accept.Any(value => value?.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase) == true))
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            var chunk = new string('x', StreamChunkBytes);
            var remaining = StreamPayloadBytes;
            while (remaining > 0)
            {
                var count = Math.Min(remaining, chunk.Length);
                var payload = JsonSerializer.Serialize(new
                {
                    id = "chatcmpl-benchmark",
                    @object = "chat.completion.chunk",
                    choices = new[] { new { index = 0, delta = new { content = chunk[..count] }, finish_reason = (string?)null } }
                });
                await context.Response.WriteAsync("data: " + payload + "\n\n", context.RequestAborted).ConfigureAwait(false);
                await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
                remaining -= count;
            }
            await context.Response.WriteAsync("data: {\"id\":\"chatcmpl-benchmark\",\"object\":\"chat.completion.chunk\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n", context.RequestAborted).ConfigureAwait(false);
            await context.Response.WriteAsync("data: [DONE]\n\n", context.RequestAborted).ConfigureAwait(false);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);
            return;
        }

        context.Response.ContentType = "application/json";
        await context.Response.WriteAsJsonAsync(new
        {
            id = "chatcmpl-benchmark",
            @object = "chat.completion",
            created = 1_800_000_000,
            model = UpstreamModelId,
            choices = new[] { new { index = 0, message = new { role = "assistant", content = "synthetic response" }, finish_reason = "stop" } },
            usage = new { prompt_tokens = 8, completion_tokens = 4, total_tokens = 12 }
        }, JsonOptions, context.RequestAborted).ConfigureAwait(false);
    }

    private static async Task<ScenarioResult> RunHttpScenarioAsync(HttpClient client, string name, int contentBytes,
        int requestCount, int concurrency, bool streaming)
    {
        using var reset = await client.PostAsync("__bench/metrics/reset", content: null).ConfigureAwait(false);
        reset.EnsureSuccessStatusCode();
        var before = await client.GetFromJsonAsync<ProcessMetrics>("__bench/metrics", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Gateway metrics were empty.");
        var body = CreateRequestBody(contentBytes, streaming);
        var responses = new ConcurrentBag<RequestResult>();
        using var throttle = new SemaphoreSlim(concurrency, concurrency);
        var wall = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, requestCount).Select(async _ =>
        {
            await throttle.WaitAsync().ConfigureAwait(false);
            try { responses.Add(await SendOneAsync(client, body, streaming).ConfigureAwait(false)); }
            finally { throttle.Release(); }
        })).ConfigureAwait(false);
        wall.Stop();
        var after = await client.GetFromJsonAsync<ProcessMetrics>("__bench/metrics", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Gateway metrics were empty.");
        return CreateResult(name, responses, requestCount, concurrency, body.Length, wall.Elapsed, before, after);
    }

    private static async Task<ScenarioResult> RunIdleScenarioAsync(HttpClient client, string name, TimeSpan duration)
    {
        using var reset = await client.PostAsync("__bench/metrics/reset", content: null).ConfigureAwait(false);
        reset.EnsureSuccessStatusCode();
        var before = await client.GetFromJsonAsync<ProcessMetrics>("__bench/metrics", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Gateway metrics were empty.");
        var wall = Stopwatch.StartNew();
        await Task.Delay(duration).ConfigureAwait(false);
        wall.Stop();
        var after = await client.GetFromJsonAsync<ProcessMetrics>("__bench/metrics", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Gateway metrics were empty.");
        return new(name, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null, null, null, null,
            wall.Elapsed.TotalMilliseconds, ProcessDelta.Between(before, after, wall.Elapsed));
    }

    private static byte[] CreateRequestBody(int targetBytes, bool streaming)
    {
        const string prefix = "{\"model\":\"" + PublicModelId + "\",\"stream\":";
        const string middle = ",\"messages\":[{\"role\":\"user\",\"content\":\"";
        const string suffix = "\"}]}";
        var streamValue = streaming ? "true" : "false";
        var fixedBytes = Encoding.UTF8.GetByteCount(prefix) + Encoding.UTF8.GetByteCount(streamValue) +
                         Encoding.UTF8.GetByteCount(middle) + Encoding.UTF8.GetByteCount(suffix);
        var fillerBytes = Math.Max(0, targetBytes - fixedBytes);
        var body = prefix + streamValue + middle + new string('a', fillerBytes) + suffix;
        return Encoding.UTF8.GetBytes(body);
    }

    private static async Task<RequestResult> SendOneAsync(HttpClient client, byte[] body, bool streaming)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/chat/completions")
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new("application/json");
        request.Headers.Authorization = new("Bearer", BenchmarkLocalApiKey);
        var clock = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var buffer = new byte[32 * 1024];
            using var smallBody = streaming ? null : new MemoryStream();
            var tail = new StringBuilder(256);
            var first = await stream.ReadAsync(buffer).ConfigureAwait(false);
            var ttft = clock.Elapsed.TotalMilliseconds;
            long responseBytes = Math.Max(0, first);
            while (first > 0)
            {
                if (streaming)
                {
                    tail.Append(Encoding.UTF8.GetString(buffer, 0, first));
                    if (tail.Length > 256) tail.Remove(0, tail.Length - 256);
                }
                else
                {
                    smallBody!.Write(buffer, 0, first);
                }
                first = await stream.ReadAsync(buffer).ConfigureAwait(false);
                responseBytes += Math.Max(0, first);
            }
            clock.Stop();
            var protocolValid = streaming
                ? tail.ToString().Contains("data: [DONE]", StringComparison.Ordinal)
                : IsValidSyntheticCompletion(smallBody!.GetBuffer().AsMemory(0, checked((int)smallBody.Length)));
            return new(response.IsSuccessStatusCode && protocolValid, (int)response.StatusCode, clock.Elapsed.TotalMilliseconds,
                ttft, responseBytes, body.Length);
        }
        catch (Exception)
        {
            clock.Stop();
            return new(false, 0, clock.Elapsed.TotalMilliseconds, null, 0, body.Length);
        }
    }

    private static bool IsValidSyntheticCompletion(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            return root.TryGetProperty("choices", out var choices) && choices.ValueKind == JsonValueKind.Array &&
                   choices.GetArrayLength() == 1 && root.TryGetProperty("usage", out var usage) &&
                   usage.TryGetProperty("total_tokens", out var total) && total.GetInt32() == 12;
        }
        catch (JsonException) { return false; }
    }

    private static ScenarioResult CreateResult(string name, IEnumerable<RequestResult> source, int operations,
        int concurrency, int requestBytes, TimeSpan wall, ProcessMetrics before, ProcessMetrics after)
    {
        var rows = source.OrderBy(static row => row.LatencyMilliseconds).ToArray();
        var successful = rows.Where(static row => row.Success).ToArray();
        var elapsedMs = Math.Max(0.001, wall.TotalMilliseconds);
        var responseBytes = rows.Sum(static row => row.ResponseBytes);
        var totalBytes = rows.Sum(static row => row.RequestBytes + row.ResponseBytes);
        var ttfts = successful.Where(static row => row.TimeToFirstByteMilliseconds is not null)
            .Select(static row => row.TimeToFirstByteMilliseconds!.Value).ToArray();
        var added = ttfts.Select(value => Math.Max(0, value - UpstreamFirstByteDelayMs)).Order().ToArray();
        return new(name, operations, successful.Length, rows.Length - successful.Length, concurrency, requestBytes,
            Percentile(rows.Select(static row => row.LatencyMilliseconds), 0.50),
            Percentile(rows.Select(static row => row.LatencyMilliseconds), 0.95),
            Percentile(rows.Select(static row => row.LatencyMilliseconds), 0.99),
            Percentile(ttfts, 0.50), Percentile(ttfts, 0.95),
            Percentile(added, 0.50), Percentile(added, 0.95),
            totalBytes / (1024d * 1024d) / (elapsedMs / 1000d),
            responseBytes / (1024d * 1024d) / (elapsedMs / 1000d),
            elapsedMs, ProcessDelta.Between(before, after, wall, operations))
        {
            Http429Responses = rows.Count(static row => row.StatusCode == StatusCodes.Status429TooManyRequests)
        };
    }

    private static async Task<ScenarioResult> RunCatalogScenarioAsync(HttpClient client)
    {
        using (var reset = await client.PostAsync("__bench/metrics/reset", content: null).ConfigureAwait(false))
            reset.EnsureSuccessStatusCode();
        var metric = await client.GetFromJsonAsync<WorkloadMetric>("__bench/catalog?iterations=2000", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Catalog benchmark was empty.");
        return new(metric.Name, metric.Operations, metric.Successes, metric.Failures, 1, 0,
            metric.P50Milliseconds, metric.P95Milliseconds, metric.P99Milliseconds,
            null, null, null, null, null, null,
            metric.ElapsedMilliseconds, metric.ProcessDelta)
        {
            OperationsPerSecond = metric.Operations / Math.Max(0.001, metric.ElapsedMilliseconds / 1000)
        };
    }

    private static async Task<ScenarioResult> RunQueueScenarioAsync(HttpClient client)
    {
        var metric = await client.GetFromJsonAsync<WorkloadMetric>("__bench/gate?operations=32&capacity=4&maxQueued=8&holdMs=40", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Queue benchmark was empty.");
        return new(metric.Name, metric.Operations, metric.Successes, metric.Failures, 32, 0,
            metric.P50Milliseconds, metric.P95Milliseconds, metric.P99Milliseconds,
            null, null, null, null, null, null, metric.ElapsedMilliseconds, metric.ProcessDelta,
            metric.P50WaitMilliseconds, metric.P95WaitMilliseconds, metric.P99WaitMilliseconds);
    }

    private static async Task<ScenarioResult> RunSqliteScenarioAsync(HttpClient client, int concurrency, int operations)
    {
        using (var reset = await client.PostAsync("__bench/metrics/reset", content: null).ConfigureAwait(false))
            reset.EnsureSuccessStatusCode();
        var metric = await client.GetFromJsonAsync<WorkloadMetric>($"__bench/sqlite?operations={operations}&concurrency={concurrency}", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("SQLite benchmark was empty.");
        return new(metric.Name, metric.Operations, metric.Successes, metric.Failures, concurrency, 0,
            metric.P50Milliseconds, metric.P95Milliseconds, metric.P99Milliseconds,
            null, null, null, null, null, null,
            metric.ElapsedMilliseconds, metric.ProcessDelta)
        {
            OperationsPerSecond = metric.Operations / Math.Max(0.001, metric.ElapsedMilliseconds / 1000)
        };
    }

    private static async Task<ScenarioResult> RunReplayCacheScenarioAsync(HttpClient client, int entries, int payloadBytes)
    {
        using var reset = await client.PostAsync("__bench/metrics/reset", content: null).ConfigureAwait(false);
        reset.EnsureSuccessStatusCode();
        var before = await client.GetFromJsonAsync<ProcessMetrics>("__bench/metrics", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Gateway metrics were empty.");
        var wall = Stopwatch.StartNew();
        var metric = await client.GetFromJsonAsync<CacheMetric>($"__bench/cache?entries={entries}&payloadBytes={payloadBytes}", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Cache benchmark was empty.");
        wall.Stop();
        var after = await client.GetFromJsonAsync<ProcessMetrics>("__bench/metrics", JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Gateway metrics were empty.");
        return new(metric.Name, entries, metric.Accepted, entries - metric.Accepted, 1, payloadBytes,
            metric.P50Milliseconds, metric.P95Milliseconds, metric.P99Milliseconds,
            null, null, null, null, null, null,
            metric.ElapsedMilliseconds, ProcessDelta.Between(before, after, wall.Elapsed, entries),
            CacheRetainedEntries: metric.RetainedEntries, CacheRetainedBytes: metric.RetainedBytes,
            CacheEntryLimit: metric.EntryLimit, CacheByteLimit: metric.ByteLimit)
        {
            OperationsPerSecond = metric.Accepted / Math.Max(0.001, metric.ElapsedMilliseconds / 1000)
        };
    }

    private static WorkloadMetric RunCatalogLookup(GatewayCatalog catalog, int iterations)
    {
        var provider = new Provider("catalog-bench-provider", "Catalog", "http://127.0.0.1/", true, protocol: UpstreamProtocol.ChatCompletions);
        var models = Enumerable.Range(0, 1_000).Select(index => new ProviderModel($"catalog-model-{index:D4}",
            provider.Id, $"upstream-{index:D4}", displayName: $"Model {index:D4}")).ToArray();
        catalog.ReplaceAll([provider], models, []);
        var expected = "Catalog/Model 0999";
        var elapsed = new double[iterations];
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);
        var before = ProcessMetrics.Capture();
        var wall = Stopwatch.StartNew();
        var hits = 0;
        for (var index = 0; index < iterations; index++)
        {
            var one = Stopwatch.StartNew();
            if (catalog.FindEnabledByPublicModelId(expected) is not null) hits++;
            one.Stop();
            elapsed[index] = one.Elapsed.TotalMilliseconds;
        }
        wall.Stop();
        var after = ProcessMetrics.Capture();
        var delta = ProcessDelta.Between(before, after, wall.Elapsed) with
        {
            AllocatedBytes = GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore
        };
        return new("model_catalog_lookup_1000", iterations, hits, iterations - hits, wall.Elapsed.TotalMilliseconds,
            Percentile(elapsed, 0.50), Percentile(elapsed, 0.95), Percentile(elapsed, 0.99), ProcessDelta: delta);
    }

    private static async Task<WorkloadMetric> MeasureAdmissionGateAsync(int operations, int capacity, int maxQueued, int holdMs)
    {
        var gate = new LLMGateway.Server.Testing.TestConcurrencyGate();
        var waits = new ConcurrentBag<double>();
        var outcomes = new ConcurrentBag<bool>();
        var elapsed = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, operations).Select(async _ =>
        {
            var queued = Stopwatch.StartNew();
            var acquisition = gate.TryAcquireAsync("benchmark-provider", capacity, maxQueued, CancellationToken.None);
            if (acquisition is null)
            {
                queued.Stop();
                waits.Add(queued.Elapsed.TotalMilliseconds);
                outcomes.Add(false);
                return;
            }
            using (await acquisition.ConfigureAwait(false))
            {
                queued.Stop();
                waits.Add(queued.Elapsed.TotalMilliseconds);
                outcomes.Add(true);
                await Task.Delay(holdMs).ConfigureAwait(false);
            }
        })).ConfigureAwait(false);
        elapsed.Stop();
        var values = waits.Order().ToArray();
        var noProcessDelta = new ProcessDelta(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        return new($"provider_queue_c{capacity}", operations, outcomes.Count(static success => success),
            outcomes.Count(static success => !success), elapsed.Elapsed.TotalMilliseconds,
            Percentile(values, 0.50), Percentile(values, 0.95), Percentile(values, 0.99),
            noProcessDelta, Percentile(values, 0.50), Percentile(values, 0.95), Percentile(values, 0.99))
        {
            OperationsPerSecond = operations / Math.Max(0.001, elapsed.Elapsed.TotalMilliseconds / 1000)
        };
    }

    private static async Task<WorkloadMetric> MeasureSqliteAsync(IUsageLedger ledger, int operations, int concurrency)
    {
        using var throttle = new SemaphoreSlim(concurrency, concurrency);
        var durations = new ConcurrentBag<double>();
        var errors = 0;
        var before = ProcessMetrics.Capture();
        var wall = Stopwatch.StartNew();
        await Task.WhenAll(Enumerable.Range(0, operations).Select(async index =>
        {
            await throttle.WaitAsync().ConfigureAwait(false);
            try
            {
                var record = new UsageRecord($"benchmark-{concurrency}-{Guid.NewGuid():N}", DateTimeOffset.UtcNow,
                    "Benchmark/Fixture", false, 200, 2,
                    [new UsageAttempt(ProviderId, "benchmark-model", UpstreamModelId, 200, true, false,
                        new UsageTokens(8, null, null, 4, null, 12), 1, 2)]);
                var clock = Stopwatch.StartNew();
                await ledger.RecordAsync(record).ConfigureAwait(false);
                clock.Stop();
                durations.Add(clock.Elapsed.TotalMilliseconds);
            }
            catch (Exception)
            {
                Interlocked.Increment(ref errors);
            }
            finally { throttle.Release(); }
        })).ConfigureAwait(false);
        wall.Stop();
        var values = durations.Order().ToArray();
        var after = ProcessMetrics.Capture();
        var process = ProcessDelta.Between(before, after, wall.Elapsed, operations);
        return new($"sqlite_usage_write_c{concurrency}", operations, values.Length, errors,
            wall.Elapsed.TotalMilliseconds, Percentile(values, 0.50), Percentile(values, 0.95),
            Percentile(values, 0.99), ProcessDelta: process);
    }

    private static CacheMetric FillReplayCache(ResponsesConversationReplayStore store, int entries, int payloadBytes)
    {
        var durations = new double[entries];
        var content = new string('r', payloadBytes);
        var accepted = 0;
        var wall = Stopwatch.StartNew();
        for (var index = 0; index < entries; index++)
        {
            var id = index.ToString("D5", System.Globalization.CultureInfo.InvariantCulture);
            var request = "{\"model\":\"bench-cache\",\"input\":\"request-" + id + "\"}";
            var response = "{\"id\":\"resp-bench-" + id + "\",\"object\":\"response\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"id\":\"msg-" + id + "\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":\"" + content + "\"}]}]}";
            var clock = Stopwatch.StartNew();
            if (store.TryStoreCompleted(request, response, false, "benchmark-cache-route", conversationPartition: "benchmark-cache")) accepted++;
            clock.Stop();
            durations[index] = clock.Elapsed.TotalMilliseconds;
        }
        wall.Stop();
        var gate = typeof(ResponsesConversationReplayStore).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store)!;
        lock (gate)
        {
            var entriesField = typeof(ResponsesConversationReplayStore).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var bytesField = typeof(ResponsesConversationReplayStore).GetField("_currentBytes", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var count = ((System.Collections.IDictionary)entriesField.GetValue(store)!).Count;
            var currentBytes = (long)bytesField.GetValue(store)!;
            return new("responses_replay_cache_fill", entries, accepted, count, currentBytes,
                512, 32L * 1024 * 1024, wall.Elapsed.TotalMilliseconds,
                Percentile(durations, 0.50), Percentile(durations, 0.95), Percentile(durations, 0.99));
        }
    }

    private static double Percentile(IEnumerable<double> source, double percentile)
    {
        var values = source.Order().ToArray();
        if (values.Length == 0) return 0;
        var index = Math.Clamp((int)Math.Ceiling(percentile * values.Length) - 1, 0, values.Length - 1);
        return Math.Round(values[index], 6, MidpointRounding.AwayFromZero);
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<ConnectionSnapshot> GetUpstreamConnectionsAsync(int port)
    {
        using var handler = new SocketsHttpHandler { UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{port}/__bench/connections");
        request.Headers.ConnectionClose = true;
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<ConnectionSnapshot>(JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidDataException("Upstream connection snapshot was empty.");
    }

    private static async Task<(int ActiveConnections, double ElapsedMilliseconds)> WaitForConnectionsToDrainAsync(int port, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        var active = -1;
        while (clock.Elapsed < timeout)
        {
            try
            {
                active = (await GetUpstreamConnectionsAsync(port).ConfigureAwait(false)).ActiveConnections;
                if (active == 0) return (0, clock.Elapsed.TotalMilliseconds);
            }
            catch (HttpRequestException) { return (active, clock.Elapsed.TotalMilliseconds); }
            await Task.Delay(50).ConfigureAwait(false);
        }
        return (active, clock.Elapsed.TotalMilliseconds);
    }

    private static void PrintComparison(BenchmarkReport before, BenchmarkReport after)
    {
        Console.WriteLine("\nPerformance comparison: large request allocation, latency and throughput are process-isolated; catalog P95 is displayed in microseconds.");
        Console.WriteLine("| Scenario | P95 before -> after | Added TTFT P95 before -> after | Bandwidth MiB/s before -> after | Allocated MiB/op before -> after | Ops/s before -> after | 429 before -> after |");
        Console.WriteLine("|---|---:|---:|---:|---:|---:|---:|---:|");
        var oldByName = before.Scenarios.ToDictionary(static item => item.Name, StringComparer.Ordinal);
        foreach (var current in after.Scenarios)
        {
            if (!oldByName.TryGetValue(current.Name, out var previous)) continue;
            var unit = current.Name == "model_catalog_lookup_1000" ? "us" : "ms";
            var conversion = unit == "us" ? 1000 : 1;
            var p95 = $"{previous.P95LatencyMilliseconds * conversion:F3} -> {current.P95LatencyMilliseconds * conversion:F3} {unit}";
            var ttft = previous.P95GatewayAddedTtftMilliseconds is { } beforeTtft && current.P95GatewayAddedTtftMilliseconds is { } afterTtft
                ? $"{beforeTtft:F3} -> {afterTtft:F3} ms"
                : "-";
            var bandwidth = previous.TotalThroughputMiBPerSecond is { } beforeBandwidth && current.TotalThroughputMiBPerSecond is { } afterBandwidth
                ? $"{beforeBandwidth:F2} -> {afterBandwidth:F2}"
                : "-";
            var allocations = $"{previous.ProcessDelta.AllocatedBytesPerOperation / 1_048_576d:F2} -> {current.ProcessDelta.AllocatedBytesPerOperation / 1_048_576d:F2}";
            var operations = previous.OperationsPerSecond is { } beforeOps && current.OperationsPerSecond is { } afterOps
                ? $"{beforeOps:F0} -> {afterOps:F0}"
                : "-";
            Console.WriteLine($"| {current.Name} | {p95} | {ttft} | {bandwidth} | {allocations} | {operations} | {previous.Http429Responses} -> {current.Http429Responses} |");
        }
        Console.WriteLine($"Replay cache retained bytes: {before.Scenarios.SingleOrDefault(static item => item.Name == "responses_replay_cache_fill")?.CacheRetainedBytes ?? 0} -> {after.Scenarios.SingleOrDefault(static item => item.Name == "responses_replay_cache_fill")?.CacheRetainedBytes ?? 0}");
        Console.WriteLine($"Upstream keep-alive connections after gateway stop: {before.ConnectionLifecycle.ActiveConnectionsAfterGatewayStop} -> {after.ConnectionLifecycle.ActiveConnectionsAfterGatewayStop}");
    }

    private static double PercentChange(double before, double after)
        => before == 0 ? 0 : (after - before) / before;

    private static string GetCommit()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "rev-parse HEAD")
            {
                WorkingDirectory = FindRepositoryRoot(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            return process is null ? "unknown" : process.StandardOutput.ReadToEnd().Trim();
        }
        catch (Exception) { return "unknown"; }
    }

    private static string GetProductSourceFingerprint()
    {
        var root = FindRepositoryRoot();
        var files = new[]
        {
            "src/LLMGateway.Core/CodexSessionAffinity.cs",
            "src/LLMGateway.Providers/OpenAiCompatibleUpstreamClient.cs",
            "src/LLMGateway.Providers/OpenAiRequestJson.cs",
            "src/LLMGateway.Providers/UpstreamContracts.cs",
            "src/LLMGateway.Server/ChatCompletionProxy.cs",
            "src/LLMGateway.Server/DeepSeekThinkingReplay.cs",
            "src/LLMGateway.Server/Diagnostics/DiagnosticSession.cs",
            "src/LLMGateway.Server/GatewayCatalog.cs",
            "src/LLMGateway.Server/ProviderUpstreamRequestFactory.cs",
            "src/LLMGateway.Server/RequestBodyReader.cs"
        };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var relativePath in files)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(relativePath + "\n"));
            hash.AppendData(File.ReadAllBytes(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar))));
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static bool GetProductSourceDirty()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("git", "status --porcelain -- src/LLMGateway.Core src/LLMGateway.Providers src/LLMGateway.Server")
            {
                WorkingDirectory = FindRepositoryRoot(),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            });
            return process is null || process.StandardOutput.ReadToEnd().Length > 0;
        }
        catch (Exception) { return true; }
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "LLMGateway.slnx"))) current = current.Parent;
        if (current is not null) return current.FullName;
        var working = new DirectoryInfo(Environment.CurrentDirectory);
        while (working is not null && !File.Exists(Path.Combine(working.FullName, "LLMGateway.slnx"))) working = working.Parent;
        return working?.FullName ?? Environment.CurrentDirectory;
    }

    private static (string? OutputPath, string? ComparePath) ParseArguments(string[] args)
    {
        string? output = null;
        string? compare = null;
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index] == "--output" && index + 1 < args.Length) output = args[++index];
            else if (args[index] == "--compare" && index + 1 < args.Length) compare = args[++index];
            else if (args[index] == "--help")
            {
                Console.WriteLine("Usage: --output <json-path> [--compare <previous-json-path>]");
                return (null, null);
            }
            else throw new ArgumentException($"Unknown benchmark argument: {args[index]}");
        }
        return (output, compare);
    }

    private static void DeleteRunDirectory(string tempBase, string runRoot)
    {
        var basePath = Path.GetFullPath(tempBase).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var root = Path.GetFullPath(runRoot);
        if (!root.StartsWith(basePath, StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(Path.GetFileName(root), "N", out _))
            throw new InvalidOperationException("Refusing to remove a directory outside this run's benchmark temp root.");
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class GatewayWorkerState : IDisposable
    {
        private readonly Timer _timer;
        private readonly Process _process = Process.GetCurrentProcess();
        private long _sampledPeakWorkingSet;
        private long _sampledPeakPrivateBytes;

        public GatewayCatalog Catalog { get; }
        public IUsageLedger UsageLedger { get; }
        public ResponsesConversationReplayStore ReplayStore { get; }

        public GatewayWorkerState(IDataDirectoryProvider directories, IUsageLedger ledger,
            GatewayCatalog catalog, ResponsesConversationReplayStore replayStore)
        {
            UsageLedger = ledger;
            Catalog = catalog;
            ReplayStore = replayStore;
            var provider = new Provider("catalog-bench-provider", "Catalog", "http://127.0.0.1/", true, protocol: UpstreamProtocol.ChatCompletions);
            var models = Enumerable.Range(0, 1_000).Select(index => new ProviderModel($"catalog-model-{index:D4}",
                provider.Id, $"upstream-{index:D4}", displayName: $"Model {index:D4}")).ToArray();
            Catalog.ReplaceAll([provider], models, []);
            SamplePeaks();
            _timer = new Timer(static state => ((GatewayWorkerState)state!).SamplePeaks(), this,
                dueTime: TimeSpan.Zero, period: TimeSpan.FromMilliseconds(50));
        }

        public ProcessMetrics ReadMetrics() => ProcessMetrics.Capture(_process, _sampledPeakWorkingSet, _sampledPeakPrivateBytes);

        public ProcessMetrics ResetPeaks()
        {
            var metrics = ProcessMetrics.Capture(_process);
            Interlocked.Exchange(ref _sampledPeakWorkingSet, metrics.WorkingSetBytes);
            Interlocked.Exchange(ref _sampledPeakPrivateBytes, metrics.PrivateBytes);
            return ReadMetrics();
        }

        private void SamplePeaks()
        {
            try
            {
                _process.Refresh();
                Max(ref _sampledPeakWorkingSet, _process.WorkingSet64);
                Max(ref _sampledPeakPrivateBytes, _process.PrivateMemorySize64);
            }
            catch (InvalidOperationException) { }
        }

        private static void Max(ref long location, long value)
        {
            var current = Interlocked.Read(ref location);
            while (value > current)
            {
                var original = Interlocked.CompareExchange(ref location, value, current);
                if (original == current) return;
                current = original;
            }
        }

        public void Dispose() => _timer.Dispose();
    }

    private sealed class ConnectionTracker
    {
        private readonly ConcurrentDictionary<string, byte> _active = new(StringComparer.Ordinal);
        private int _peak;

        public void Register(HttpContext context)
        {
            var id = context.Connection.Id;
            if (!_active.TryAdd(id, 0)) return;
            var connectionClosed = context.Features.Get<IConnectionLifetimeFeature>()?.ConnectionClosed
                ?? context.RequestAborted;
            connectionClosed.Register(static state =>
            {
                var tuple = ((ConnectionTracker Tracker, string Id))state!;
                tuple.Tracker._active.TryRemove(tuple.Id, out _);
            }, (this, id));
            var count = _active.Count;
            var peak = Volatile.Read(ref _peak);
            while (count > peak)
            {
                var previous = Interlocked.CompareExchange(ref _peak, count, peak);
                if (previous == peak) break;
                peak = previous;
            }
        }

        public ConnectionSnapshot Snapshot() => new(_active.Count, Volatile.Read(ref _peak));
    }

    private sealed class WorkerProcess : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Task<string?> _readyLine;
        private readonly StringBuilder _errors = new();

        private WorkerProcess(Process process)
        {
            _process = process;
            _readyLine = process.StandardOutput.ReadLineAsync();
            _ = Task.Run(async () =>
            {
                while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    lock (_errors) _errors.AppendLine(line);
                }
            });
        }

        public static Task<WorkerProcess> StartAsync(string assemblyPath, string mode, string argument,
            string? secondArgument = null, string? thirdArgument = null, string? workingDirectory = null)
        {
            var info = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = workingDirectory ?? Environment.CurrentDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            info.ArgumentList.Add(assemblyPath);
            info.ArgumentList.Add(mode);
            info.ArgumentList.Add(argument);
            if (secondArgument is not null) info.ArgumentList.Add(secondArgument);
            if (thirdArgument is not null) info.ArgumentList.Add(thirdArgument);
            var process = Process.Start(info) ?? throw new InvalidOperationException("Unable to start isolated benchmark worker.");
            return Task.FromResult(new WorkerProcess(process));
        }

        public async Task WaitReadyAsync()
        {
            var ready = await _readyLine.WaitAsync(TimeSpan.FromSeconds(45)).ConfigureAwait(false);
            if (ready == "READY") return;
            var exit = _process.HasExited ? _process.ExitCode : -1;
            string error;
            lock (_errors) error = _errors.ToString();
            throw new InvalidOperationException($"Benchmark worker failed to start (exit {exit}): {error}");
        }

        public async Task StopAsync()
        {
            if (_process.HasExited) return;
            try
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                var port = ParsePortFromCommandLine(_process.StartInfo.ArgumentList);
                using var response = await client.PostAsync($"http://127.0.0.1:{port}/__bench/shutdown", null).ConfigureAwait(false);
                _ = response;
            }
            catch (Exception) { }
            await _process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }

        private static int ParsePortFromCommandLine(IList<string> arguments)
        {
            // Worker command is: assembly, mode, data/port, gateway-port, upstream-port.
            var mode = arguments[1];
            return mode == "--gateway-worker"
                ? int.Parse(arguments[3], System.Globalization.CultureInfo.InvariantCulture)
                : int.Parse(arguments[2], System.Globalization.CultureInfo.InvariantCulture);
        }

        public async ValueTask DisposeAsync()
        {
            try { await StopAsync().ConfigureAwait(false); }
            catch (TimeoutException) { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            _process.Dispose();
        }
    }

    private sealed record RequestResult(bool Success, int StatusCode, double LatencyMilliseconds,
        double? TimeToFirstByteMilliseconds, long ResponseBytes, long RequestBytes);

    private sealed record ProcessMetrics(double CpuMilliseconds, long PrivateBytes, long WorkingSetBytes,
        long PeakWorkingSetBytes, long PeakPrivateBytes, long AllocatedBytes, long HeapBytes,
        double GcPauseMilliseconds, int Gen0, int Gen1, int Gen2)
    {
        public static ProcessMetrics Capture(Process? process = null, long sampledWorkingSet = 0, long sampledPrivateBytes = 0)
        {
            process ??= Process.GetCurrentProcess();
            process.Refresh();
            return new(process.TotalProcessorTime.TotalMilliseconds, process.PrivateMemorySize64,
                process.WorkingSet64, sampledWorkingSet > 0 ? sampledWorkingSet : process.PeakWorkingSet64,
                sampledPrivateBytes > 0 ? sampledPrivateBytes : process.PrivateMemorySize64, GC.GetTotalAllocatedBytes(precise: true),
                GC.GetGCMemoryInfo().HeapSizeBytes, GC.GetTotalPauseDuration().TotalMilliseconds,
                GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2));
        }
    }

    private sealed record ProcessDelta(double CpuCorePercent, double CpuMachinePercent, long PrivateBytesDelta,
        long WorkingSetBytesDelta, long PeakWorkingSetBytesDelta, long PeakPrivateBytesDelta,
        long AllocatedBytes, double AllocatedBytesPerOperation, long HeapBytesDelta,
        double GcPauseMilliseconds, int Gen0Collections, int Gen1Collections, int Gen2Collections,
        long PrivateBytesBefore = 0, long PrivateBytesAfter = 0,
        long WorkingSetBytesBefore = 0, long WorkingSetBytesAfter = 0)
    {
        public static ProcessDelta Between(ProcessMetrics before, ProcessMetrics after, TimeSpan elapsed, int operations = 1)
        {
            var milliseconds = Math.Max(0.001, elapsed.TotalMilliseconds);
            var cpu = Math.Max(0, after.CpuMilliseconds - before.CpuMilliseconds);
            var allocated = Math.Max(0, after.AllocatedBytes - before.AllocatedBytes);
            return new(cpu / milliseconds * 100, cpu / milliseconds / Environment.ProcessorCount * 100,
                after.PrivateBytes - before.PrivateBytes, after.WorkingSetBytes - before.WorkingSetBytes,
                Math.Max(0, after.PeakWorkingSetBytes - before.WorkingSetBytes),
                Math.Max(0, after.PeakPrivateBytes - before.PrivateBytes), allocated,
                (double)allocated / Math.Max(1, operations), after.HeapBytes - before.HeapBytes,
                Math.Max(0, after.GcPauseMilliseconds - before.GcPauseMilliseconds),
                Math.Max(0, after.Gen0 - before.Gen0), Math.Max(0, after.Gen1 - before.Gen1),
                Math.Max(0, after.Gen2 - before.Gen2), before.PrivateBytes, after.PrivateBytes,
                before.WorkingSetBytes, after.WorkingSetBytes);
        }
    }

    private sealed record WorkloadMetric(string Name, int Operations, int Successes, int Failures,
        double ElapsedMilliseconds, double P50Milliseconds, double P95Milliseconds, double P99Milliseconds,
        ProcessDelta ProcessDelta, double P50WaitMilliseconds = 0, double P95WaitMilliseconds = 0,
        double P99WaitMilliseconds = 0, double? OperationsPerSecond = null);

    private sealed record CacheMetric(string Name, int Operations, int Accepted, int RetainedEntries,
        long RetainedBytes, int EntryLimit, long ByteLimit, double ElapsedMilliseconds,
        double P50Milliseconds, double P95Milliseconds, double P99Milliseconds);

    private sealed record ScenarioResult(string Name, int Operations, int SuccessfulOperations, int FailedOperations,
        int Concurrency, int RequestBodyBytes, double P50LatencyMilliseconds, double P95LatencyMilliseconds,
        double P99LatencyMilliseconds, double? P50TtftMilliseconds, double? P95TtftMilliseconds,
        double? P50GatewayAddedTtftMilliseconds, double? P95GatewayAddedTtftMilliseconds,
        double? TotalThroughputMiBPerSecond, double? ResponseThroughputMiBPerSecond,
        double ElapsedMilliseconds, ProcessDelta ProcessDelta,
        double P50QueueWaitMilliseconds = 0, double P95QueueWaitMilliseconds = 0,
        double P99QueueWaitMilliseconds = 0, int CacheRetainedEntries = 0,
        long CacheRetainedBytes = 0, int CacheEntryLimit = 0, long CacheByteLimit = 0)
    {
        public int Http429Responses { get; init; }
        public double? OperationsPerSecond { get; init; }
    }

    private sealed record EnvironmentStamp(string Os, string Dotnet, string Architecture, int ProcessorCount);
    private sealed record HttpScenarioSetting(string Name, int BodyBytes, int Requests, int Concurrency, bool Streaming);
    private sealed record BenchmarkSettings(int UpstreamFirstByteDelayMilliseconds, int StreamResponsePayloadBytes,
        IReadOnlyList<HttpScenarioSetting> HttpScenarios,
        string Transport);
    private sealed record ConnectionSnapshot(int ActiveConnections, int PeakConnections);
    private sealed record ConnectionLifecycleResult(int ActiveConnectionsBeforeGatewayStop,
        int ActiveConnectionsAfterGatewayStop, double ReleaseElapsedMilliseconds);
    private sealed record BenchmarkReport(DateTimeOffset CapturedAtUtc, string Commit,
        string ProductSourceFingerprint, bool ProductSourceDirty, string ProductVersion,
        EnvironmentStamp Environment, BenchmarkSettings Settings, IReadOnlyList<ScenarioResult> Scenarios,
        ConnectionLifecycleResult ConnectionLifecycle);

}
