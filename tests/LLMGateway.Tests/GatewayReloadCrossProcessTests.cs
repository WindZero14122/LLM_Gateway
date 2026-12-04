using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.Extensions.DependencyInjection;

namespace LLMGateway.Tests;

public sealed class GatewayReloadCrossProcessTests
{
    [Fact]
    public async Task Embedded_and_standalone_hosts_apply_burst_and_concurrent_commits_independently()
    {
        var root = Path.Combine(Path.GetTempPath(), "gateway-reload-process-" + Guid.NewGuid().ToString("N"));
        var directories = new LocalAppDataDirectoryProvider("LLMGateway", root);
        const string key = "sk-local-synthetic-reload-fixture";
        const string providerId = "reload-test-provider";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        Process? standalone = null;
        var startupOutput = new ConcurrentQueue<string>();
        try
        {
            var repository = new SqliteGatewayConfigurationRepository(directories);
            await repository.InitializeAsync(ct);
            await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey(
                "fixture", "Fixture", LocalApiKey.ComputeSecretHash(key), true, DateTime.UtcNow, null), ct);
            await repository.UpsertProviderAsync(new StoredProvider(
                providerId, "ReloadFixture", "", "", true, 0, Kind: ProviderKind.CodexOAuth), ct);
            StoredProviderModel Model(string id, string name) =>
                new(id, providerId, id, name, "{}", true, 0);
            await repository.UpsertProviderModelAsync(Model("burst", "Initial"), ct);
            var revisions = new GatewayConfigurationRevisionStore(directories);

            // Never allow a legacy file to be the completion signal.
            var legacySignal = directories.GetFilePath("reload.requested");
            await File.WriteAllTextAsync(legacySignal, "legacy-marker", ct);
            await using var embedded = GatewayHost.CreateHost("http://127.0.0.1:0", directories);
            await embedded.StartAsync(ct);
            using var embeddedClient = CreateClient(new Uri(embedded.Urls.Single()), key);

            var remoteUrl = new Uri($"http://127.0.0.1:{ReservePort()}");
            standalone = StartStandalone(remoteUrl, directories.DirectoryPath, startupOutput);
            using var standaloneClient = CreateClient(remoteUrl, key);
            await WaitForModelsAsync(embeddedClient, ["ReloadFixture/Initial"], "embedded initial", ct);
            await WaitForModelsAsync(standaloneClient, ["ReloadFixture/Initial"], "standalone initial", ct, standalone, startupOutput);

            for (var i = 1; i <= 24; i++)
                await repository.UpsertProviderModelAsync(Model("burst", "Burst" + i), ct);
            await Task.WhenAll(Enumerable.Range(1, 8).Select(i => Task.Run(async () =>
                await new SqliteGatewayConfigurationRepository(directories).UpsertProviderModelAsync(
                    Model("parallel-" + i, "Parallel" + i), ct), ct)));

            var target = await revisions.ReadSavedRevisionAsync(ct);
            var expected = new[] { "ReloadFixture/Burst24" }.Concat(
                Enumerable.Range(1, 8).Select(i => "ReloadFixture/Parallel" + i)).ToArray();
            await Task.WhenAll(
                WaitForModelsAsync(embeddedClient, expected, "embedded final", ct),
                WaitForModelsAsync(standaloneClient, expected, "standalone final", ct, standalone, startupOutput));

            var watcher = embedded.Services.GetRequiredService<GatewayReloadWatcher>();
            while (watcher.AppliedRevision < target)
                await Task.Delay(20, ct);
            Assert.Equal("legacy-marker", await File.ReadAllTextAsync(legacySignal, ct));
            await embedded.StopAsync(ct);
        }
        finally
        {
            if (standalone is not null)
            {
                try
                {
                    if (!standalone.HasExited)
                    {
                        standalone.Kill(entireProcessTree: true);
                        await standalone.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                finally { standalone.Dispose(); }
            }
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (IOException) { } // An isolated SQLite pool can retain a temporary file on Windows.
        }
    }

    private static int ReservePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static Process StartStandalone(Uri address, string dataRoot, ConcurrentQueue<string> startupOutput)
    {
        var assembly = typeof(GatewayHost).Assembly.Location;
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = Path.GetDirectoryName(assembly)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(assembly);
        start.Environment[LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable] = dataRoot;
        start.Environment["Gateway__ListenUrl"] = address.GetLeftPart(UriPartial.Authority);
        start.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        start.Environment["DOTNET_ENVIRONMENT"] = "Production";
        var process = Process.Start(start) ?? throw new InvalidOperationException("Standalone gateway did not start.");
        process.OutputDataReceived += (_, args) => Capture(args.Data);
        process.ErrorDataReceived += (_, args) => Capture(args.Data);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;

        void Capture(string? line)
        {
            if (line is not null && startupOutput.Count < 24)
                startupOutput.Enqueue(line[..Math.Min(line.Length, 240)]);
        }
    }

    private static HttpClient CreateClient(Uri address, string key)
    {
        var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = address };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return http;
    }

    private static async Task WaitForModelsAsync(HttpClient client, IReadOnlyList<string> expected, string stage, CancellationToken cancellationToken, Process? process = null,
        ConcurrentQueue<string>? startupOutput = null)
    {
        var observed = Array.Empty<string>();
        var lastResult = "no response";
        try
        {
            while (true)
            {
                if (process?.HasExited == true)
                    Assert.Fail($"Standalone exited ({process.ExitCode}) during {stage}: {string.Join(" | ", startupOutput ?? new())}");
                try
                {
                    using var response = await client.GetAsync("/v1/models", cancellationToken);
                    lastResult = $"HTTP {(int)response.StatusCode}";
                    if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                        Assert.Fail($"{stage}: {lastResult} at {client.BaseAddress}; {await response.Content.ReadAsStringAsync(cancellationToken)}");
                    if (response.IsSuccessStatusCode)
                    {
                        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                        observed = document.RootElement.GetProperty("data").EnumerateArray()
                            .Select(model => model.GetProperty("id").GetString()!).ToArray();
                        if (expected.All(id => observed.Contains(id, StringComparer.Ordinal)))
                            return;
                    }
                }
                catch (HttpRequestException exception) { lastResult = exception.Message; }
                await Task.Delay(100, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            Assert.Fail($"Timed out at {stage} on {client.BaseAddress}; last={lastResult}; model IDs observed: {string.Join(", ", observed)}; output: {string.Join(" | ", startupOutput ?? new())}");
        }
    }
}
