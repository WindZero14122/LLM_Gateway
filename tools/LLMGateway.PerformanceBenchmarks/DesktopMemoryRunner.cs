using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;
using LLMGateway.Server;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

internal static class DesktopMemoryRunner
{
    private const string LocalKey = "sk-desktop-memory-benchmark-only";
    private const string ProviderId = "desktop-memory-provider";
    private const string PublicModelId = "DesktopMemory/Fixture";
    private const string UpstreamModelId = "desktop-memory-upstream";

    public static async Task<int> RunAsync(string[] args)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Desktop memory sampling requires Windows.");
        var options = Parse(args);
        var repositoryRoot = FindRepositoryRoot();
        var artifactsRoot = Path.GetFullPath(Path.Combine(repositoryRoot, "artifacts", "memory"));
        if (!IsChildPath(artifactsRoot, options.OutputPath))
            throw new ArgumentException("Output path must be below artifacts/memory.");
        var publishPath = Path.GetFullPath(options.PublishPath);
        var publishRoot = Path.GetFullPath(Path.Combine(repositoryRoot, "artifacts"));
        if (!IsChildPath(publishRoot, publishPath))
            throw new ArgumentException("Published app must be below the repository artifacts directory.");
        for (var directory = new DirectoryInfo(publishPath); directory is not null; directory = directory.Parent)
        {
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new ArgumentException("Published app paths must not traverse reparse points.");
        }
        if (publishPath.Contains("installer-staging", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a reviewed baseline copy below artifacts/memory.");
        var executable = Path.Combine(publishPath, options.ServerOnly ? "LLMGateway.Server.exe" : "LLMGateway.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("LLMGateway.exe was not found in the publish directory.");
        if (File.GetAttributes(executable).HasFlag(FileAttributes.ReparsePoint))
            throw new ArgumentException("The isolated executable must be a regular file.");
        if (Directory.Exists(Path.Combine(publishPath, "data")))
            throw new InvalidOperationException("Publish directory contains app data and is not accepted as a clean isolated image.");

        var stamp = FileVersionInfo.GetVersionInfo(executable);
        if (stamp.ProductVersion?.Trim() is not { } productVersion || string.IsNullOrEmpty(productVersion))
            throw new InvalidDataException("Published app has no file version.");
        var version = productVersion.Split('+', 2)[0];

        var root = Path.Combine(artifactsRoot, "desktop-baseline-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var dataRoot = Path.Combine(root, "data");
        var dataPath = Path.Combine(dataRoot, LocalAppDataDirectoryProvider.DefaultApplicationName);
        var profile = Path.Combine(root, "profile");
        var localAppData = Path.Combine(profile, "AppData", "Local");
        var appData = Path.Combine(profile, "AppData", "Roaming");
        var temp = Path.Combine(root, "temp");
        var codexHome = Path.Combine(root, "codex-home");
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(localAppData);
        Directory.CreateDirectory(appData);
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(codexHome);

        using var upstream = await StartUpstreamAsync().ConfigureAwait(false);
        var gatewayPort = ReserveLoopbackPort();
        if (gatewayPort is 8317 or 3080 || gatewayPort == upstream.Port)
            throw new InvalidOperationException("Reserved an unexpected isolated gateway port.");
        Console.WriteLine($"Isolated mock upstream port: {upstream.Port}. Isolated Gateway port: {gatewayPort}.");
        await SeedAsync(dataRoot, gatewayPort, upstream.Port).ConfigureAwait(false);
        var databasePath = Path.Combine(dataPath, "gateway.db");
        if (!File.Exists(databasePath))
            throw new FileNotFoundException("The isolated seed did not create the application database.", databasePath);
        var verificationDirectories = new LocalAppDataDirectoryProvider(
            LocalAppDataDirectoryProvider.DefaultApplicationName, dataRoot);
        var verificationRepository = new SqliteGatewayConfigurationRepository(verificationDirectories);
        var configuredPort = await verificationRepository.GetAppSettingAsync(GatewayHost.PortSettingKey).ConfigureAwait(false);
        if (GatewayHost.ParsePort(configuredPort) != gatewayPort)
            throw new InvalidDataException("The isolated database did not retain the selected gateway port.");

        var startInfo = CreateStartInfo(executable, publishPath, root, dataPath, localAppData, appData, temp, codexHome);
        startInfo.Environment["Gateway__ListenUrl"] = GatewayHost.BuildListenUrl(gatewayPort);
        if (options.ServerOnly) startInfo.Arguments = string.Empty;
        if (options.GcConserveMemory is { } gcLevel)
            startInfo.Environment["DOTNET_GCConserveMemory"] = gcLevel.ToString(System.Globalization.CultureInfo.InvariantCulture);
        else
            startInfo.Environment.Remove("DOTNET_GCConserveMemory");
        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start isolated desktop process.");
        try
        {
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{gatewayPort}/"),
                Timeout = TimeSpan.FromSeconds(10)
            };
            await WaitReadyAsync(client, process, gatewayPort, version).ConfigureAwait(false);
            var windows = options.ActivateFirst
                ? await RunWindowCyclesAsync(process, dataPath, options.WindowCycles).ConfigureAwait(false)
                : null;
            var idleSamples = new List<MemorySample>();
            await SampleAsync(process, idleSamples, TimeSpan.FromSeconds(options.IdleSeconds), TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            var modelId = await GetPublicModelIdAsync(client).ConfigureAwait(false);
            var warmup = await SendChatAsync(client, modelId, 64 * 1024, streaming: false, responses: false).ConfigureAwait(false);
            if (!warmup.Success) throw new InvalidOperationException($"Synthetic desktop chat warmup failed with status {warmup.StatusCode}.");
            var scenarios = new List<ScenarioSummary>();
            var successfulRequests = 1;
            var totalRequests = 1;
            foreach (var endpoint in new[] { false, true })
            foreach (var bodySize in new[] { 64 * 1024, 1024 * 1024 })
            foreach (var streaming in new[] { false, true })
            foreach (var concurrency in new[] { 1, 2 })
            {
                if (options.Focused && (!endpoint || bodySize != 1024 * 1024 || !streaming || concurrency != 2))
                    continue;
                var result = await RunScenarioAsync(client, process, modelId, bodySize, streaming, endpoint,
                    concurrency, options.RequestsPerScenario, options.VariedText).ConfigureAwait(false);
                scenarios.Add(result.Summary);
                successfulRequests += result.SuccessfulRequests;
                totalRequests += result.TotalRequests;
                Console.WriteLine($"Completed {result.Summary.Name}: {result.SuccessfulRequests}/{result.TotalRequests} requests.");
            }

            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var recovered = await SampleRecoveryAsync(process, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            var responseId = windows is null && options.WindowCycles > 0
                ? await ProbeAsync(client, modelId, null) : null;
            if (options.WindowCycles > 0 && windows is null)
                windows = await RunWindowCyclesAsync(process, dataPath, options.WindowCycles).ConfigureAwait(false);
            if (!OwnsLoopbackListener(gatewayPort, process.Id) || await GetPublicModelIdAsync(client) != modelId)
                throw new InvalidOperationException("The listener or model catalog changed during the test.");
            if (responseId is not null) await ProbeAsync(client, modelId, responseId);
            if (!options.ServerOnly)
            {
                using var exit = EventWaitHandle.OpenExisting(@"Local\LLMGateway.SingleInstance.InstallerExit." + IdentityHash(dataPath));
                if (!exit.Set()) throw new InvalidOperationException("Could not signal the isolated process.");
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
                if (process.ExitCode != 0) throw new InvalidOperationException($"Isolated shutdown failed ({process.ExitCode}).");
            }
            var report = new DesktopMemoryReport(DateTimeOffset.UtcNow, version, Environment.OSVersion.ToString(),
                RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture.ToString(), Process.GetCurrentProcess().Id,
                process.Id, gatewayPort, options.Round, options.IdleSeconds, options.RequestsPerScenario, options.GcConserveMemory,
                successfulRequests, totalRequests, Summarize("silent_after_ready", idleSamples.TakeLast(60).ToArray()), scenarios,
                recovered, windows, options.ServerOnly, options.VariedText, options.ActivateFirst, responseId is not null);
            Directory.CreateDirectory(Path.GetDirectoryName(options.OutputPath)!);
            await File.WriteAllTextAsync(options.OutputPath,
                JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
            Console.WriteLine(JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return successfulRequests == totalRequests ? 0 : 2;
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
            }
            finally
            {
                process.Dispose();
                SqliteConnection.ClearAllPools();
                if (Directory.Exists(root))
                {
                    try { Directory.Delete(root, recursive: true); }
                    catch (IOException) { Console.Error.WriteLine($"Retained isolated data directory for recovery: {root}"); }
                    catch (UnauthorizedAccessException) { Console.Error.WriteLine($"Retained isolated data directory for recovery: {root}"); }
                }
            }
        }
    }

    private static string IdentityHash(string dataPath)
    {
        var identity = Path.GetFullPath(dataPath).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..16];
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static async Task<WindowCycleReport> RunWindowCyclesAsync(Process process, string dataPath, int cycles)
    {
        using var activate = EventWaitHandle.OpenExisting(@"Local\LLMGateway.SingleInstance.Activate." + IdentityHash(dataPath));
        if (Viewport(process) != IntPtr.Zero)
            throw new InvalidOperationException("The isolated instance has a visible window before the activation test.");

        var shown = new List<MemorySample>();
        var hidden = new List<MemorySample>();
        double initialActivationMs = 0;
        for (var index = 0; index < cycles; index++)
        {
            var timer = Stopwatch.StartNew();
            if (!activate.Set()) throw new InvalidOperationException("Could not activate the isolated instance.");
            var handle = await WaitViewportAsync(process, visible: true).ConfigureAwait(false);
            if (index == 0) initialActivationMs = timer.Elapsed.TotalMilliseconds;
            await SampleAsync(process, shown, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            _ = GetWindowThreadProcessId(handle, out var owner);
            if (owner != process.Id || !PostMessage(handle, 0x0010, IntPtr.Zero, IntPtr.Zero))
                throw new InvalidOperationException("Could not close the verified isolated window to its tray.");
            await WaitViewportAsync(process, visible: false).ConfigureAwait(false);
            hidden.Add(ReadSample(process));
        }
        return new(cycles, Summarize("main_window_visible", shown), Summarize("after_hide", hidden), initialActivationMs);
    }

    private static IntPtr Viewport(Process process)
    {
        process.Refresh();
        if (process.HasExited) throw new InvalidOperationException("The isolated app exited during window cycling.");
        return process.MainWindowHandle;
    }

    private static async Task<IntPtr> WaitViewportAsync(Process process, bool visible)
    {
        var timeout = Stopwatch.StartNew();
        while (timeout.Elapsed < TimeSpan.FromSeconds(10))
        {
            var handle = Viewport(process);
            if ((handle != IntPtr.Zero) == visible) return handle;
            await Task.Delay(50).ConfigureAwait(false);
        }
        throw new TimeoutException($"The isolated app did not reach window visibility {visible}.");
    }

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

    private static async Task SeedAsync(string dataPath, int gatewayPort, int upstreamPort)
    {
        var directories = new LocalAppDataDirectoryProvider(LocalAppDataDirectoryProvider.DefaultApplicationName, dataPath);
        var repository = new SqliteGatewayConfigurationRepository(directories);
        await repository.InitializeAsync().ConfigureAwait(false);
        var protector = new WindowsDpapiSecretProtector();
        var protectedKey = protector.Protect("desktop-memory-provider-only");
        await repository.UpsertLocalApiKeyAsync(new StoredLocalApiKey("desktop-memory-key", "Isolated baseline",
            LocalApiKey.ComputeSecretHash(LocalKey), true, DateTime.UtcNow, null)).ConfigureAwait(false);
        var provider = new StoredProvider(ProviderId, "Desktop memory fixture",
            $"http://127.0.0.1:{upstreamPort}/v1", protectedKey, true, 0, TestConcurrency: 4,
            TimeoutSeconds: 30, Protocol: UpstreamProtocol.ChatCompletions);
        await repository.UpsertProviderAsync(provider).ConfigureAwait(false);
        await repository.UpsertProviderModelAsync(new StoredProviderModel("desktop-memory-model", ProviderId,
            UpstreamModelId, "Fixture", "{}", true, 0)).ConfigureAwait(false);
        var loaded = await repository.LoadAsync().ConfigureAwait(false);
        var storedProvider = loaded.Providers.Single(item => item.Id == ProviderId);
        var credential = new StoredProviderCredential("desktop-memory-credential", ProviderId,
            "Isolated baseline", protectedKey, provider.BaseUrl, UpstreamProtocol.ChatCompletions, true, 0);
        await repository.SaveProviderCredentialsAsync(ProviderId, storedProvider.CredentialRevision,
            ProviderCredentialStrategy.PrimaryBackup, [credential], credential.Id, legacyKeyIsUnconfigured: false)
            .ConfigureAwait(false);
        await repository.SetAppSettingAsync(GatewayHost.PortSettingKey, gatewayPort.ToString(
            System.Globalization.CultureInfo.InvariantCulture)).ConfigureAwait(false);
    }

    private const string ProbeStart = "isolated-history-start";
    private const string ProbeNext = "isolated-history-next";

    private static async Task<string> ProbeAsync(HttpClient client, string model, string? previous)
    {
        var payload = previous is null
            ? JsonSerializer.Serialize(new { model, input = ProbeStart })
            : JsonSerializer.Serialize(new { model, input = ProbeNext, previous_response_id = previous });
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/responses")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new("Bearer", LocalKey);
        using var response = await client.SendAsync(request);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
        if (document.RootElement.GetProperty("status").GetString() != "completed" ||
            document.RootElement.GetProperty("id").GetString() is not { Length: > 0 } id ||
            (previous is not null && !id.StartsWith("resp-verified-", StringComparison.Ordinal)))
            throw new InvalidDataException("Invalid continuation across window activation.");
        return id;
    }

    private static async Task<UpstreamHost> StartUpstreamAsync()
    {
        var port = ReserveLoopbackPort();
        var app = WebApplication.CreateSlimBuilder();
        app.WebHost.UseUrls($"http://127.0.0.1:{port}");
        var upstream = app.Build();
        upstream.MapPost("/v1/chat/completions", async context =>
        {
            using var request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            await Task.Delay(20, context.RequestAborted).ConfigureAwait(false);
            if (request.RootElement.TryGetProperty("stream", out var stream) && stream.ValueKind == JsonValueKind.True)
            {
                context.Response.ContentType = "text/event-stream";
                for (var index = 0; index < 64; index++)
                {
                    var chunk = "{\"id\":\"fixture\",\"object\":\"chat.completion.chunk\",\"model\":\"desktop-memory-upstream\",\"choices\":[{\"index\":0,\"delta\":{\"content\":\"" + new string('a', 4096) + "\"},\"finish_reason\":null}]}";
                    await context.Response.WriteAsync("data: " + chunk + "\n\n", context.RequestAborted).ConfigureAwait(false);
                }
                await context.Response.WriteAsync("data: {\"id\":\"fixture\",\"object\":\"chat.completion.chunk\",\"model\":\"desktop-memory-upstream\",\"choices\":[{\"index\":0,\"delta\":{},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n", context.RequestAborted).ConfigureAwait(false);
                return;
            }
            context.Response.ContentType = "application/json";
            var messages = request.RootElement.GetProperty("messages");
            var verified = messages.GetArrayLength() == 3 &&
                messages[0].GetProperty("content").GetRawText().Contains(ProbeStart, StringComparison.Ordinal) &&
                messages[1].GetProperty("role").GetString() == "assistant" &&
                messages[1].GetProperty("content").GetRawText().Contains(new string('a', 16 * 1024), StringComparison.Ordinal) &&
                messages[2].GetProperty("content").GetRawText().Contains(ProbeNext, StringComparison.Ordinal);
            var id = (verified ? "resp-verified-" : "resp-") + Guid.NewGuid().ToString("N");
            await context.Response.WriteAsync(
                "{\"id\":\"" + id + "\",\"object\":\"chat.completion\",\"choices\":[{\"index\":0,\"message\":{\"role\":\"assistant\",\"content\":\"" + new string('a', 16 * 1024) + "\"},\"finish_reason\":\"stop\"}],\"usage\":{\"prompt_tokens\":8,\"completion_tokens\":4,\"total_tokens\":12}}",
                context.RequestAborted).ConfigureAwait(false);
        });
        await upstream.StartAsync().ConfigureAwait(false);
        return new UpstreamHost(upstream, port);
    }

    private static ProcessStartInfo CreateStartInfo(string executable, string directory, string root,
        string dataPath, string localAppData, string appData, string temp, string codexHome)
    {
        var info = new ProcessStartInfo(executable, "--silent")
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        info.Environment[LocalAppDataDirectoryProvider.DataDirectoryEnvironmentVariable] = dataPath;
        info.Environment["USERPROFILE"] = Path.Combine(root, "profile");
        info.Environment["LOCALAPPDATA"] = localAppData;
        info.Environment["APPDATA"] = appData;
        info.Environment["TEMP"] = temp;
        info.Environment["TMP"] = temp;
        info.Environment["CODEX_HOME"] = codexHome;
        info.Environment["NUGET_SCRATCH"] = temp;
        return info;
    }

    private static async Task WaitReadyAsync(HttpClient client, Process process, int port, string expectedVersion)
    {
        var until = DateTime.UtcNow.AddSeconds(90);
        string? lastProbeError = null;
        string? lastResponse = null;
        while (DateTime.UtcNow < until)
        {
            process.Refresh();
            if (process.HasExited) throw new InvalidOperationException($"Isolated app PID {process.Id} exited ({process.ExitCode}).");
            if (!OwnsLoopbackListener(port, process.Id))
            {
                await Task.Delay(250).ConfigureAwait(false);
                continue;
            }
            try
            {
                using var response = await client.GetAsync("/").ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    await using var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                    using var document = await JsonDocument.ParseAsync(body).ConfigureAwait(false);
                    if (document.RootElement.TryGetProperty("version", out var version) &&
                        version.ValueKind == JsonValueKind.String &&
                        string.Equals(version.GetString()?.Split('+', 2)[0], expectedVersion, StringComparison.Ordinal))
                        return;
                    lastResponse = document.RootElement.ToString();
                    lastProbeError = "Unexpected version response.";
                }
                else lastProbeError = $"HTTP {(int)response.StatusCode}.";
            }
            catch (HttpRequestException exception) { lastProbeError = exception.GetType().Name; }
            catch (TaskCanceledException exception) { lastProbeError = exception.GetType().Name; }
            await Task.Delay(250).ConfigureAwait(false);
        }
        throw new TimeoutException($"Isolated desktop gateway did not report the expected version. Last probe: {lastProbeError ?? "none"}. Response: {lastResponse ?? "none"}");
    }

    private static bool OwnsLoopbackListener(int port, int processId)
    {
        const int afInet = 2;
        const int ownerPidListener = 3;
        uint bytes = 0;
        _ = GetExtendedTcpTable(IntPtr.Zero, ref bytes, false, afInet, ownerPidListener, 0);
        if (bytes is 0 or > 4 * 1024 * 1024)
            return false;
        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            if (GetExtendedTcpTable(buffer, ref bytes, false, afInet, ownerPidListener, 0) != 0)
                return false;
            var count = Marshal.ReadInt32(buffer);
            const int rowSize = 24;
            for (var index = 0; index < count && 4L + (index + 1L) * rowSize <= bytes; index++)
            {
                var row = 4 + index * rowSize;
                var address = Marshal.ReadInt32(buffer, row + 4);
                var networkPort = Marshal.ReadInt32(buffer, row + 8);
                var localPort = ((networkPort & 0xff) << 8) | ((networkPort >> 8) & 0xff);
                if (address == 0x0100007f && localPort == port)
                    return Marshal.ReadInt32(buffer, row + 20) == processId;
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size,
        [MarshalAs(UnmanagedType.Bool)] bool order, int addressFamily, int tableClass, uint reserved);

    private static async Task<string> GetPublicModelIdAsync(HttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/models");
        request.Headers.Authorization = new("Bearer", LocalKey);
        using var response = await client.SendAsync(request).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
        using var document = await JsonDocument.ParseAsync(stream).ConfigureAwait(false);
        if (!document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Isolated model catalog response has no data array.");
        foreach (var model in data.EnumerateArray())
            if (model.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(id.GetString()))
                return id.GetString()!;
        throw new InvalidDataException("The isolated fixture has no routable public model.");
    }

    private static async Task<ScenarioResult> RunScenarioAsync(HttpClient client, Process process, string modelId,
        int bytes, bool streaming, bool responses, int concurrency, int count, bool varied)
    {
        var samples = new List<MemorySample> { ReadSample(process) };
        var results = new ChatResult[count];
        var run = Parallel.ForEachAsync(Enumerable.Range(0, count),
            new ParallelOptions { MaxDegreeOfParallelism = concurrency }, async (index, _) =>
                results[index] = await SendChatAsync(client, modelId, bytes, streaming, responses, varied ? index : null).ConfigureAwait(false));
        while (!run.IsCompleted)
        {
            samples.Add(ReadSample(process));
            await Task.WhenAny(run, Task.Delay(20)).ConfigureAwait(false);
        }
        await run.ConfigureAwait(false);
        samples.Add(ReadSample(process));
        var name = $"{(responses ? "responses" : "chat")}_{bytes}_{(streaming ? "sse" : "json")}_c{concurrency}";
        return new(Summarize(name, samples) with
        {
            HttpStatusCounts = results.GroupBy(item => item.StatusCode).ToDictionary(group => group.Key, group => group.Count()),
            P95LatencyMilliseconds = Percentile95(results.Where(item => item.Success).Select(item => item.LatencyMilliseconds)),
            P95TtftMilliseconds = Percentile95(results.Where(item => item.Success && item.TtftMilliseconds.HasValue)
                .Select(item => item.TtftMilliseconds!.Value))
        }, results.Count(item => item.Success), count);
    }

    private static double? Percentile95(IEnumerable<double> values)
    {
        var ordered = values.Order().ToArray();
        return ordered.Length == 0 ? null : ordered[(int)Math.Ceiling(ordered.Length * 0.95) - 1];
    }

    private static async Task<ChatResult> SendChatAsync(HttpClient client, string modelId, int bytes, bool streaming, bool responses, int? seed = null)
    {
        var text = seed is null ? new string('a', bytes) : string.Create(bytes, seed.Value, static (span, value) =>
            new Random(value).GetItems("ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789_-".AsSpan(), span));
        var body = responses
            ? JsonSerializer.Serialize(new { model = modelId, input = text, stream = streaming })
            : JsonSerializer.Serialize(new { model = modelId, messages = new[] { new { role = "user", content = text } }, stream = streaming });
        using var request = new HttpRequestMessage(HttpMethod.Post, responses ? "/v1/responses" : "/v1/chat/completions")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Authorization = new("Bearer", LocalKey);
        var elapsed = Stopwatch.StartNew();
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            double? ttft = null;
            var completed = false;
            if (streaming)
            {
                await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
                using var reader = new StreamReader(stream);
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        var meaningful = responses ? "response.output_text.delta" : "\"content\":\"";
                        if (ttft is null && line.Contains(meaningful, StringComparison.Ordinal))
                            ttft = elapsed.Elapsed.TotalMilliseconds;
                        completed |= line.Contains(responses ? "response.completed" : "[DONE]", StringComparison.Ordinal);
                    }
                }
            }
            else
            {
                var result = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                completed = result.Contains(responses ? "\"status\":\"completed\"" : "\"finish_reason\":\"stop\"", StringComparison.Ordinal);
            }
            return new(response.IsSuccessStatusCode && completed, (int)response.StatusCode,
                elapsed.Elapsed.TotalMilliseconds, ttft);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException)
        {
            return new(false, 0, elapsed.Elapsed.TotalMilliseconds, null);
        }
    }

    private static async Task<ScenarioSummary> SampleRecoveryAsync(Process process, TimeSpan duration)
    {
        var samples = new List<MemorySample>();
        await SampleAsync(process, samples, duration, TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
        return Summarize("post_load_5s", samples);
    }

    private static async Task SampleAsync(Process process, List<MemorySample> output, TimeSpan duration, TimeSpan interval)
    {
        var until = Stopwatch.StartNew();
        while (until.Elapsed < duration)
        {
            output.Add(ReadSample(process));
            await Task.Delay(interval).ConfigureAwait(false);
        }
    }

    private static MemorySample ReadSample(Process process)
    {
        if (process.HasExited) throw new InvalidOperationException($"Isolated app PID {process.Id} exited during sampling.");
        var size = checked((uint)Marshal.SizeOf<ProcessMemoryCountersEx2>());
        var counters = new ProcessMemoryCountersEx2 { Size = size };
        if (!GetProcessMemoryInfo(process.Handle, ref counters, size))
            throw new InvalidOperationException($"PSAPI memory sampling failed for isolated PID {process.Id}.");
        return new(DateTimeOffset.UtcNow, checked((long)counters.PrivateWorkingSetSize), checked((long)counters.PrivateUsage),
            checked((long)counters.WorkingSetSize));
    }

    internal static long? ReadPrivateWorkingSet(Process process)
    {
        if (!OperatingSystem.IsWindows())
            return null;
        var size = checked((uint)Marshal.SizeOf<ProcessMemoryCountersEx2>());
        var counters = new ProcessMemoryCountersEx2 { Size = size };
        return GetProcessMemoryInfo(process.Handle, ref counters, size)
            ? checked((long)counters.PrivateWorkingSetSize)
            : null;
    }

    private static ScenarioSummary Summarize(string name, IReadOnlyList<MemorySample> samples)
    {
        var ordered = samples.Select(static sample => sample.PrivateWorkingSetBytes).Order().ToArray();
        var rank = Math.Max(0, (int)Math.Ceiling(ordered.Length * 0.95) - 1);
        return new(name, ordered.Length, ordered.Length == 0 ? null : ordered[rank],
            ordered.Length == 0 ? null : ordered[^1],
            samples.Count == 0 ? null : samples.Max(static sample => sample.PrivateUsageBytes),
            samples.Count == 0 ? null : samples.Max(static sample => sample.WorkingSetBytes));
    }

    private static RunnerOptions Parse(string[] args)
    {
        string? publish = null;
        string? output = null;
        var idleSeconds = 360;
        var requests = 20;
        var round = 1;
        var windowCycles = 0;
        var serverOnly = false;
        var varied = false;
        var activateFirst = false;
        var focused = false;
        int? gcConserveMemory = null;
        for (var index = 0; index < args.Length; index++)
        {
            switch (args[index])
            {
                case "--varied-text": varied = true; break;
                case "--responses-sse-pair": focused = true; break;
                case "--activate-first": activateFirst = true; break;
                case "--server-only": serverOnly = true; break;
                case "--publish" when index + 1 < args.Length: publish = args[++index]; break;
                case "--output" when index + 1 < args.Length: output = Path.GetFullPath(args[++index]); break;
                case "--idle-seconds" when index + 1 < args.Length: idleSeconds = int.Parse(args[++index]); break;
                case "--requests-per-scenario" when index + 1 < args.Length: requests = int.Parse(args[++index]); break;
                case "--round" when index + 1 < args.Length: round = int.Parse(args[++index]); break;
                case "--window-cycles" when index + 1 < args.Length: windowCycles = int.Parse(args[++index]); break;
                case "--gc-conserve" when index + 1 < args.Length: gcConserveMemory = int.Parse(args[++index]); break;
                default: throw new ArgumentException("Usage: --desktop-memory --publish <artifacts/memory/clean-copy> --output <artifacts/memory/report.json>");
            }
        }
        if (string.IsNullOrWhiteSpace(publish) || string.IsNullOrWhiteSpace(output))
            throw new ArgumentException("Usage: --desktop-memory --publish <artifacts/memory/clean-copy> --output <artifacts/memory/report.json>");
        if (serverOnly && windowCycles != 0) throw new ArgumentException("Server has no desktop window.");
        if (idleSeconds is < 1 or > 3600 || requests is < 1 or > 1000 ||
            round < 1 || windowCycles is < 0 or > 100 || gcConserveMemory is < 0 or > 9)
            throw new ArgumentOutOfRangeException(nameof(args), "Invalid desktop benchmark options.");
        if (activateFirst && windowCycles == 0) throw new ArgumentException("Specify a positive window cycle count.");
        return new(Path.GetFullPath(publish), output, idleSeconds, requests, round, windowCycles, gcConserveMemory, serverOnly, varied, activateFirst, focused);
    }

    private static int ReserveLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(Environment.CurrentDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LLMGateway.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("Run the benchmark from the repository root.");
    }

    private static bool IsChildPath(string parent, string candidate)
        => Path.GetFullPath(candidate).StartsWith(Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) +
            Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr process, ref ProcessMemoryCountersEx2 counters, uint size);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint Size;
        public uint PageFaultCount;
        public nuint PeakWorkingSetSize;
        public nuint WorkingSetSize;
        public nuint QuotaPeakPagedPoolUsage;
        public nuint QuotaPagedPoolUsage;
        public nuint QuotaPeakNonPagedPoolUsage;
        public nuint QuotaNonPagedPoolUsage;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
        public nuint PrivateWorkingSetSize;
        public ulong SharedCommitUsage;
    }

    private sealed record RunnerOptions(string PublishPath, string OutputPath, int IdleSeconds, int RequestsPerScenario,
        int Round, int WindowCycles, int? GcConserveMemory, bool ServerOnly, bool VariedText, bool ActivateFirst, bool Focused);
    private sealed record ScenarioResult(ScenarioSummary Summary, int SuccessfulRequests, int TotalRequests);
    private sealed record WindowCycleReport(int Cycles, ScenarioSummary Visible, ScenarioSummary Hidden, double InitialActivationMs);
    private sealed record ChatResult(bool Success, int StatusCode, double LatencyMilliseconds, double? TtftMilliseconds);
    private sealed record MemorySample(DateTimeOffset CapturedAtUtc, long PrivateWorkingSetBytes,
        long PrivateUsageBytes, long WorkingSetBytes);
    private sealed record ScenarioSummary(string Name, int Samples, long? PrivateWorkingSetP95Bytes,
        long? PrivateWorkingSetPeakBytes, long? PrivateBytesPeak, long? WorkingSetPeakBytes)
    {
        public IReadOnlyDictionary<int, int>? HttpStatusCounts { get; init; }
        public double? P95LatencyMilliseconds { get; init; }
        public double? P95TtftMilliseconds { get; init; }
    }
    private sealed record DesktopMemoryReport(DateTimeOffset CapturedAtUtc, string ProductVersion, string Os,
        string Runtime, string Architecture, int SamplerPid, int IsolatedAppPid, int GatewayPort,
        int Round, int IdleSeconds, int RequestsPerScenario, int? GcConserveMemory, int SuccessfulRequests, int TotalRequests,
        ScenarioSummary SilentAfterReady, IReadOnlyList<ScenarioSummary> Scenarios, ScenarioSummary PostLoadRecovery5s,
        WindowCycleReport? WindowCycles, bool ServerOnly, bool VariedText, bool ActivateFirst, bool VerifiedContinuation);

    private sealed class UpstreamHost(WebApplication app, int port) : IDisposable
    {
        public int Port { get; } = port;
        public void Dispose() => app.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
