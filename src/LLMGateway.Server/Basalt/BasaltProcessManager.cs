using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Server.Basalt;

public sealed record BasaltManagedModel(string Alias, int? Context);

/// <summary>Only processes started by this gateway session can become a managed upstream.</summary>
public sealed class BasaltProcessManager(
    IDataDirectoryProvider directories,
    IStoredGatewayConfigurationRepository repository,
    IReversibleSecretProtector protector) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly ConcurrentDictionary<string, Instance> _instances = new(StringComparer.OrdinalIgnoreCase);
    private readonly HttpClient _local = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false })
    {
        Timeout = Timeout.InfiniteTimeSpan,
        MaxResponseContentBufferSize = 1024 * 1024
    };
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private bool _disposed;

    public bool CanDispatch(string id, string endpoint)
        => _instances.TryGetValue(id, out var instance) && instance.Accepting && instance.IsAlive &&
            BasaltManagedConfiguration.MatchesEndpoint(endpoint, instance.Port);

    public IReadOnlyList<BasaltManagedModel> GetRunningModels(string id, string endpoint)
        => _instances.TryGetValue(id, out var instance) && instance.Accepting && instance.IsAlive &&
            BasaltManagedConfiguration.MatchesEndpoint(endpoint, instance.Port) ? instance.Models : [];

    public Task<BasaltManagedConfiguration?> ReadConfigurationAsync(string id, CancellationToken token = default)
        => ReadConfigurationAsync(directories, id, token);

    public static Task<BasaltManagedConfiguration?> ReadConfigurationAsync(
        IDataDirectoryProvider directories, string id, CancellationToken token = default)
        => ReadSavedConfigurationAsync(ConfigurationPath(directories, id), token);

    public static async Task<BasaltManagedConfiguration?> ReadSetupDraftAsync(
        IDataDirectoryProvider directories, string id, CancellationToken token = default)
    {
        var saved = await ReadSavedConfigurationAsync(ConfigurationPath(directories, id, "profiles.json"), token)
            .ConfigureAwait(false);
        return saved ?? await ReadSavedConfigurationAsync(ConfigurationPath(directories, id, "setup-draft.json"), token)
            .ConfigureAwait(false);
    }


    public static async Task SaveSetupDraftAsync(IDataDirectoryProvider directories, string id,
        BasaltManagedConfiguration draft, CancellationToken token = default)
    {
        var file = ConfigurationPath(directories, id, "profiles.json");
        if (draft.ExecutablePath.Length > 0 && (!Path.IsPathFullyQualified(draft.ExecutablePath) ||
            !string.Equals(Path.GetFileName(draft.ExecutablePath), "basalt.exe", StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("Select the installed basalt.exe.");
        draft.ValidateSavedProfiles();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(draft, Json);
        if (bytes.Length > 600_000) throw new ArgumentException("Basalt configuration exceeds the size limit.");

        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temp, bytes, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(temp, file, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    private static async Task<BasaltManagedConfiguration?> ReadSavedConfigurationAsync(string file, CancellationToken token)
    {
        if (!File.Exists(file)) return null;
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 4096, useAsync: true);
        if (stream.Length > 600_000) throw new InvalidDataException("Basalt configuration exceeds the size limit.");
        return await JsonSerializer.DeserializeAsync<BasaltManagedConfiguration>(stream, cancellationToken: token).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<BasaltManagedModel>> ApplyAsync(string id, BasaltManagedConfiguration configuration, CancellationToken token = default)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var stored = (await repository.LoadAsync(token).ConfigureAwait(false)).Providers.SingleOrDefault(p => p.Id == id);
            if (stored is not { Kind: ProviderKind.Basalt, Enabled: true, CredentialStrategy: ProviderCredentialStrategy.LegacySingle } ||
                !BasaltProvider.TryGetPort(stored.BaseUrl, out var port))
                throw new InvalidOperationException("Save and enable the managed Basalt provider first.");
            var key = protector.Unprotect(stored.ProtectedApiKey);
            if (!key.StartsWith("basalt-managed-", StringComparison.Ordinal))
                throw new InvalidOperationException("The local Basalt credential is missing.");

            var payload = configuration.CreateLaunchConfiguration(port);
            var previous = await ReadConfigurationAsync(id, token).ConfigureAwait(false);
            if (_instances.TryGetValue(id, out var current))
            {
                if (current.Configuration == configuration && current.Accepting && current.IsAlive)
                    return current.Models;
                await StopCoreAsync(id, current, token).ConfigureAwait(false);
            }

            Instance? candidate = null;
            try
            {
                candidate = await LaunchAsync(id, port, key, configuration, payload.ToJsonString(Json), token).ConfigureAwait(false);
                var file = ConfigurationPath(directories, id);
                var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(configuration, Json), token).ConfigureAwait(false);
                    File.Move(temp, file, overwrite: true);
                }
                finally { File.Delete(temp); }
                candidate.Accepting = true;
                _instances[id] = candidate;
                return candidate.Models;
            }
            catch
            {
                if (candidate is not null) Destroy(candidate);
                if (current is not null && previous is not null)
                {
                    try
                    {
                        var restored = await LaunchAsync(id, port, key, previous, previous.CreateLaunchConfiguration(port).ToJsonString(Json), CancellationToken.None).ConfigureAwait(false);
                        restored.Accepting = true;
                        _instances[id] = restored;
                    }
                    catch (Exception) { throw new InvalidOperationException("Basalt start failed and the previous instance could not be started."); }
                    throw new InvalidOperationException("Basalt rejected the new settings; the previous instance was restored.");
                }
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    public async Task StopAsync(string id, CancellationToken token = default)
    {
        await _lifecycle.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (_instances.TryGetValue(id, out var instance))
                await StopCoreAsync(id, instance, token).ConfigureAwait(false);
        }
        finally { _lifecycle.Release(); }
    }

    private async Task StopCoreAsync(string id, Instance instance, CancellationToken token)
    {
        instance.Accepting = false;
        try
        {
            if (!instance.Process.HasExited)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(25));
                // Two idle observations also give admitted HTTP sends a chance to reach the engine.
                int idle = 0;
                while (idle < 2)
                {
                    var slots = await GetAsync(instance.Port, "slots", instance.Key, deadline.Token).ConfigureAwait(false);
                    var status = await GetAsync(instance.Port, "v1/status", instance.Key, deadline.Token).ConfigureAwait(false);
                    var noWork = status.TryGetProperty("activity", out var activity) &&
                        activity.TryGetProperty("in_flight", out var inFlight) && inFlight.TryGetInt32(out var count) && count == 0 &&
                        status.TryGetProperty("swap", out var swap) && swap.ValueKind == JsonValueKind.Null;
                    idle = noWork && slots.ValueKind == JsonValueKind.Array && slots.EnumerateArray().All(x =>
                        x.TryGetProperty("is_processing", out var busy) && busy.ValueKind == JsonValueKind.False) ? idle + 1 : 0;
                    if (idle < 2) await Task.Delay(500, deadline.Token).ConfigureAwait(false);
                }
            }
            _instances.TryRemove(id, out _);
            Destroy(instance);
        }
        catch
        {
            instance.Accepting = true;
            throw new InvalidOperationException("Basalt is busy or unreachable. No running managed process was stopped.");
        }
    }

    private async Task<Instance> LaunchAsync(string id, int port, string key, BasaltManagedConfiguration configuration,
        string payload, CancellationToken token)
    {
        // Check before spawning, and authenticate discovery after launch. Never adopt an existing listener.
        using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(IPAddress.Loopback, port));
        }

        var folder = Path.GetDirectoryName(ConfigurationPath(directories, id))!;
        Directory.CreateDirectory(folder);
        var generation = Guid.NewGuid().ToString("N");
        var launchFile = Path.Combine(folder, generation + ".json");
        var secretFile = Path.Combine(Path.GetTempPath(), "LLMGateway-Basalt-" + generation + ".key");
        Instance? instance = null;
        try
        {
            await File.WriteAllTextAsync(launchFile, payload, token).ConfigureAwait(false);
            await File.WriteAllTextAsync(secretFile, key, token).ConfigureAwait(false);

            var executable = Path.GetFullPath(configuration.ExecutablePath);
            var executableFolder = Path.GetDirectoryName(executable)!;
            var root = Path.GetFileName(executableFolder).Equals("bin", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(executableFolder)! : executableFolder;
            var info = new ProcessStartInfo(executable)
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var arg in new[] { "serve", "--config", launchFile, "--api-key-file", secretFile }) info.ArgumentList.Add(arg);
            var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start Basalt.");
            instance = new Instance(process, port, key, configuration);
            // Drain without retaining upstream logs, which can contain physical paths and request data.
            process.OutputDataReceived += static (_, _) => { };
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            while (true)
            {
                deadline.Token.ThrowIfCancellationRequested();
                if (process.HasExited)
                    throw new InvalidOperationException("Basalt exited before becoming ready. Check the executable, model files and available memory.");
                try
                {
                    var health = await GetAsync(port, "health", key, deadline.Token).ConfigureAwait(false);
                    if (health.TryGetProperty("service", out var service) && service.GetString() == "basalt" &&
                        health.TryGetProperty("api_key", out var hasKey) && hasKey.ValueKind == JsonValueKind.True)
                    {
                        var catalog = await GetAsync(port, "v1/models", key, deadline.Token).ConfigureAwait(false);
                        var entries = catalog.GetProperty("data").EnumerateArray().ToArray();
                        var expected = System.Text.Json.Nodes.JsonNode.Parse(payload)!["models"]!.AsArray()
                            .Select(n => n!["alias"]!.GetValue<string>()).ToArray();
                        if (entries.Any(e => Status(e) == "failed"))
                            throw new InvalidOperationException("Basalt could not validate one of the configured models.");
                        if (entries.Length == expected.Length && entries.All(e => Status(e) is "loaded" or "unloaded") &&
                            expected.All(alias => entries.Any(e => e.GetProperty("id").GetString() == alias)))
                        {
                            instance.Models = entries.Select(e => new BasaltManagedModel(e.GetProperty("id").GetString()!,
                                e.TryGetProperty("meta", out var meta) && meta.TryGetProperty("n_ctx", out var ctx) && ctx.TryGetInt32(out var context)
                                    ? context : null)).ToArray();
                            using var request = MakeRequest(HttpMethod.Post, port, "v1/chat/completions", key);
                            request.Content = JsonContent.Create(new { model = expected[0], messages = new[] { new { role = "user", content = "Say hello in one word." } }, max_tokens = 12, reasoning_effort = "none" });
                            using var response = await _local.SendAsync(request, deadline.Token).ConfigureAwait(false);
                            if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Basalt started but its short inference check failed.");
                            var result = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token).ConfigureAwait(false);
                            if (!result.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                                throw new InvalidOperationException("Basalt did not return a valid inference result.");
                            return instance;
                        }
                    }
                }
                catch (HttpRequestException exception) when (exception.StatusCode is null or HttpStatusCode.ServiceUnavailable) { }
                await Task.Delay(500, deadline.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            if (instance is not null) Destroy(instance);
            throw;
        }
        finally
        {
            DeleteTransient(secretFile);
            DeleteTransient(launchFile);
        }
    }

    private static void DeleteTransient(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string? Status(JsonElement entry)
        => entry.TryGetProperty("status", out var status) && status.TryGetProperty("value", out var value) ? value.GetString() : null;

    private static HttpRequestMessage MakeRequest(HttpMethod method, int port, string path, string key) =>
        new(method, $"http://127.0.0.1:{port}/{path}") { Headers = { Authorization = new AuthenticationHeaderValue("Bearer", key) } };

    private async Task<JsonElement> GetAsync(int port, string path, string key, CancellationToken token)
    {
        using var request = MakeRequest(HttpMethod.Get, port, path, key);
        using var response = await _local.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(token).ConfigureAwait(false);
    }

    private static string ConfigurationPath(IDataDirectoryProvider directories, string id, string filename = "settings.json")
    {
        if (!id.StartsWith("provider-", StringComparison.Ordinal) || !Guid.TryParseExact(id.AsSpan("provider-".Length), "N", out _))
            throw new ArgumentException("Invalid managed Basalt provider ID.");
        return directories.GetFilePath(Path.Combine("basalt-managed", id, filename));
    }

    private static void Destroy(Instance instance)
    {
        try
        {
            if (!instance.Process.HasExited)
            {
                instance.Process.Kill(entireProcessTree: true);
                instance.Process.WaitForExit(4_000);
            }
        }
        catch (InvalidOperationException) { }
        finally { instance.Process.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var pair in _instances.ToArray())
                if (_instances.TryRemove(pair.Key, out var instance))
                    Destroy(instance);
            _local.Dispose();
        }
        finally { _lifecycle.Release(); }
    }

    private sealed class Instance(Process process, int port, string key, BasaltManagedConfiguration configuration)
    {
        public Process Process { get; } = process;
        public int Port { get; } = port;
        public string Key { get; } = key;
        public BasaltManagedConfiguration Configuration { get; } = configuration;
        public volatile bool Accepting;
        public bool IsAlive
        {
            get
            {
                try { return !Process.HasExited; }
                catch (InvalidOperationException) { return false; }
            }
        }
        public IReadOnlyList<BasaltManagedModel> Models { get; set; } = [];
    }
}
