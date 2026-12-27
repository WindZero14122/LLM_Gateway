using System.Diagnostics;
using System.ComponentModel;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LLMGateway.Core;
using LLMGateway.Infrastructure;

namespace LLMGateway.App;

/// <summary>Synchronizes the locally installed Codex catalog with models exposed by Gateway.</summary>
public sealed class CodexModelCatalogSyncService
{
    private const int MaximumCatalogBytes = 16 * 1024 * 1024;
    private const int MaximumGatewayResponseBytes = 8 * 1024 * 1024;
    private const int MaximumStandardErrorBytes = 64 * 1024;
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan GatewayTimeout = TimeSpan.FromSeconds(15);

    private readonly IDataDirectoryProvider _directories;
    private readonly HttpClient _httpClient;

    public CodexModelCatalogSyncService(IDataDirectoryProvider directories, HttpClient? httpClient = null)
    {
        _directories = directories ?? throw new ArgumentNullException(nameof(directories));
        // This client carries a Local API Key to loopback only. Never send it
        // through a configured desktop proxy or follow a redirect elsewhere.
        _httpClient = httpClient ?? new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false
        });
    }

    /// <summary>
    /// Reads the installed CLI's bundled catalog in an isolated CODEX_HOME,
    /// merges it with Gateway's authenticated model catalog, and atomically
    /// writes the generated catalog below the Gateway local-data directory.
    /// This method never reads or writes the user's normal Codex profile.
    /// </summary>
    public async Task<CodexModelCatalogSyncResult> SynchronizeAsync(
        int gatewayPort,
        string localApiKey,
        CancellationToken cancellationToken = default,
        string? modelSelectorOrder = null)
    {
        if (gatewayPort is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(gatewayPort));
        }

        if (string.IsNullOrWhiteSpace(localApiKey))
        {
            throw new ArgumentException("A local Gateway API key is required.", nameof(localApiKey));
        }

        var cliPath = CodexCliLocator.Find(
            Environment.GetEnvironmentVariable,
            File.Exists,
            registeredDesktopCliPath: CodexDesktopPackageLocator.FindCliPath)
            ?? throw new FileNotFoundException("The Codex CLI executable was not found in the desktop installation, PATH or its standard LocalAppData location.");
        var isolatedHome = _directories.GetFilePath(Path.Combine("CodexIntegration", "cli-home"));
        Directory.CreateDirectory(isolatedHome);

        var cliVersion = await ReadCliVersionAsync(cliPath, isolatedHome, cancellationToken).ConfigureAwait(false);
        var bundledCatalog = await ReadBundledCatalogAsync(cliPath, isolatedHome, cancellationToken).ConfigureAwait(false);
        var gatewayCatalog = await ReadGatewayCatalogAsync(gatewayPort, localApiKey, CodexClientVersion.ParseCliOutput(cliVersion), cancellationToken).ConfigureAwait(false);

        string mergedCatalog;
        try
        {
            mergedCatalog = CodexModelCatalogMergeBuilder.Build(bundledCatalog, gatewayCatalog);
        }
        catch (ArgumentException)
        {
            // Builder diagnostics may include model identifiers from a remote catalog.
            // Keep the public error generic and never forward upstream data.
            throw new InvalidOperationException("The Codex and Gateway model catalogs could not be merged safely.");
        }

        using var gatewayDocument = JsonDocument.Parse(gatewayCatalog);
        var orderedCatalog = IsStatisticsCatalog(gatewayDocument.RootElement)
            ? mergedCatalog
            : CodexModelSelectorOrder.Apply(mergedCatalog, modelSelectorOrder);
        var (modelCount, normalizedCatalog) = ValidateAndNormalizeCatalog(orderedCatalog);
        var declarations = ValidateContextDeclarations(gatewayCatalog, normalizedCatalog);
        var catalogPath = _directories.GetFilePath(Path.Combine("CodexIntegration", "models.json"));
        await WriteAtomicallyAsync(catalogPath, normalizedCatalog, cancellationToken).ConfigureAwait(false);
        var written = await File.ReadAllTextAsync(catalogPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(written, normalizedCatalog, StringComparison.Ordinal))
            throw new IOException("The synchronized Codex catalog could not be verified after writing.");
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(written)));
        var declarationsHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(declarations))));
        using var writtenDocument = JsonDocument.Parse(written);
        var approvalPresent = writtenDocument.RootElement.GetProperty("models").EnumerateArray().Any(static model =>
            model.TryGetProperty("slug", out var slug) && slug.ValueKind == JsonValueKind.String && slug.GetString() == CodexInternalModels.AutoReview &&
            model.TryGetProperty("visibility", out var visibility) && visibility.ValueKind == JsonValueKind.String && visibility.GetString() == "hide");
        return new CodexModelCatalogSyncResult(catalogPath, modelCount, cliVersion, hash, declarations, approvalPresent, declarationsHash);
    }

    /// <summary>Best-effort version probe; never reads the user's normal Codex profile.</summary>
    internal async Task<string?> TryReadInstalledVersionAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            var cliPath = CodexCliLocator.Find(Environment.GetEnvironmentVariable, File.Exists,
                registeredDesktopCliPath: CodexDesktopPackageLocator.FindCliPath);
            if (cliPath is null) return null;
            var isolatedHome = _directories.GetFilePath(Path.Combine("CodexIntegration", "cli-home"));
            Directory.CreateDirectory(isolatedHome);
            var version = await ReadCliVersionAsync(cliPath, isolatedHome, timeout.Token).ConfigureAwait(false);
            return CodexClientVersion.ParseCliOutput(version);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            Win32Exception or InvalidOperationException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads only the installed CLI's first-party bundled catalog in an isolated
    /// CODEX_HOME. It does not use the user's profile, credentials, Gateway or network.
    /// </summary>
    public async Task<CodexNativeModelCatalog> ReadFirstPartyCatalogAsync(CancellationToken cancellationToken = default)
    {
        var cliPath = CodexCliLocator.Find(
            Environment.GetEnvironmentVariable,
            File.Exists,
            registeredDesktopCliPath: CodexDesktopPackageLocator.FindCliPath)
            ?? throw new FileNotFoundException("The Codex CLI executable was not found in the desktop installation, PATH or its standard LocalAppData location.");
        var isolatedHome = _directories.GetFilePath(Path.Combine("CodexIntegration", "cli-home"));
        Directory.CreateDirectory(isolatedHome);
        var json = await ReadBundledCatalogAsync(cliPath, isolatedHome, cancellationToken).ConfigureAwait(false);
        return ParseFirstPartyCatalog(json);
    }

    internal static CodexNativeModelCatalog ParseFirstPartyCatalog(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
                throw new InvalidOperationException("The bundled Codex model catalog has an unsupported format.");
            var result = new SortedDictionary<string, CodexNativeModel>(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateArray())
            {
                if (model.ValueKind != JsonValueKind.Object ||
                    !model.TryGetProperty("slug", out var slugNode) || slugNode.ValueKind != JsonValueKind.String ||
                    slugNode.GetString() is not { Length: > 0 } slug)
                    throw new InvalidOperationException("The bundled Codex model catalog contains an invalid model slug.");
                if (!seen.Add(slug))
                    throw new InvalidOperationException("The bundled Codex model catalog contains a duplicate model slug.");
                var displayName = model.TryGetProperty("display_name", out var displayNode) &&
                                  displayNode.ValueKind == JsonValueKind.String &&
                                  displayNode.GetString() is { Length: > 0 } display
                    ? display
                    : slug;
                var efforts = new SortedSet<string>(StringComparer.Ordinal);
                if (model.TryGetProperty("supported_reasoning_levels", out var levels) && levels.ValueKind == JsonValueKind.Array)
                {
                    foreach (var level in levels.EnumerateArray())
                    {
                        if (level.ValueKind != JsonValueKind.Object ||
                            !level.TryGetProperty("effort", out var effortNode) ||
                            effortNode.ValueKind != JsonValueKind.String ||
                            effortNode.GetString() is not { Length: > 0 } effort)
                            throw new InvalidOperationException("The bundled Codex model catalog contains an invalid reasoning effort.");
                        if (!efforts.Add(effort))
                            throw new InvalidOperationException("The bundled Codex model catalog contains a duplicate reasoning effort.");
                    }
                }
                result.Add(slug, new CodexNativeModel(slug, displayName, efforts.ToArray()));
            }
            if (result.Count == 0)
                throw new InvalidOperationException("The bundled Codex model catalog contains no native models.");
            return new CodexNativeModelCatalog(result.Values.ToArray());
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The bundled Codex model catalog is not valid JSON.");
        }
    }

    internal static IReadOnlyList<CodexContextDeclaration> ValidateContextDeclarations(string gatewayJson, string mergedJson)
    {
        using var gateway = JsonDocument.Parse(gatewayJson);
        using var merged = JsonDocument.Parse(mergedJson);
        if (merged.RootElement.TryGetProperty(CodexInternalModels.UnifiedContextWindowCapProperty, out _))
            throw new InvalidOperationException("A merge-only context cap leaked into the final Codex catalog.");
        var finalModels = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var model in merged.RootElement.GetProperty("models").EnumerateArray())
        {
            if (model.TryGetProperty(CodexInternalModels.UnifiedContextWindowCapProperty, out _))
                throw new InvalidOperationException("A merge-only context cap leaked into the final Codex catalog.");
            if (!model.TryGetProperty("slug", out var modelSlug) || modelSlug.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(modelSlug.GetString()) ||
                !finalModels.TryAdd(modelSlug.GetString()!, model))
                throw new InvalidOperationException("The final Codex model catalog contains an invalid or duplicate slug.");
        }

        if (IsStatisticsCatalog(gateway.RootElement))
        {
            // Native declarations may differ or omit fields when no unified cap
            // is enabled. When the user enables the unified cap, verify no
            // emitted model exceeds it.
            var unifiedCap = gateway.RootElement.TryGetProperty(CodexInternalModels.UnifiedContextWindowCapProperty, out var capNode) &&
                             capNode.ValueKind == JsonValueKind.Number &&
                             capNode.TryGetInt32(out var parsedCap) && parsedCap > 0
                ? (int?)parsedCap
                : null;
            if (unifiedCap is { } cap)
            {
                foreach (var entry in finalModels.Values)
                {
                    var context = ReadNullableInt64(entry, "context_window");
                    var maximum = ReadNullableInt64(entry, "max_context_window");
                    var compact = ReadNullableInt64(entry, "auto_compact_token_limit");
                    if ((context is not null && (context <= 0 || context > cap)) ||
                        (maximum is not null && (maximum <= 0 || maximum > cap)) ||
                        (compact is not null && (compact <= 0 || (maximum is not null && compact > maximum))))
                    {
                        throw new InvalidOperationException("A Gateway context declaration does not match the final Codex catalog.");
                    }
                }
            }

            return finalModels.Where(static entry => !CodexInternalModels.IsAutoReviewModel(entry.Key))
                .Select(static entry => ReadContextDeclaration(entry.Key, entry.Value))
                .OrderBy(static declaration => declaration.Slug, StringComparer.Ordinal).ToArray();
        }

        var result = new List<CodexContextDeclaration>();
        foreach (var source in gateway.RootElement.GetProperty("models").EnumerateArray())
        {
            if (!source.TryGetProperty("slug", out var slugNode) || slugNode.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(slugNode.GetString()))
                throw new InvalidOperationException("A Gateway model has no valid Codex slug.");
            var slug = slugNode.GetString()!;
            if (CodexInternalModels.IsAutoReviewModel(slug)) continue;
            if (!finalModels.TryGetValue(slug, out var final))
                throw new InvalidOperationException("A Gateway model is missing from the final Codex catalog.");
            foreach (var field in new[] { "context_window", "max_context_window", "effective_context_window_percent", "auto_compact_token_limit" })
            {
                var declared = ReadNullableInt64(source, field);
                var emitted = ReadNullableInt64(final, field);
                if (declared is null || emitted is null || declared != emitted)
                    throw new InvalidOperationException("A Gateway context declaration does not match the final Codex catalog.");
            }
            var context = ReadNullableInt64(source, "context_window");
            var maximum = ReadNullableInt64(source, "max_context_window");
            var percent = ReadNullableInt64(source, "effective_context_window_percent");
            var compact = ReadNullableInt64(source, "auto_compact_token_limit");
            if (context is not > 0 || maximum is not > 0 || percent is not (> 0 and <= 100) || compact is not > 0 || compact > maximum)
                throw new InvalidOperationException("A Gateway context declaration is missing or outside supported bounds.");
            result.Add(ReadContextDeclaration(slug, final));
        }
        return result.OrderBy(static declaration => declaration.Slug, StringComparer.Ordinal).ToArray();
    }

    private static bool IsStatisticsCatalog(JsonElement gateway) =>
        gateway.TryGetProperty("connection_mode", out var mode) &&
        mode.ValueKind == JsonValueKind.String && mode.GetString() == "statistics";

    private static CodexContextDeclaration ReadContextDeclaration(string slug, JsonElement model) => new(slug,
        ReadNullableInt64(model, "context_window"),
        ReadNullableInt64(model, "max_context_window"),
        ReadNullableInt64(model, "effective_context_window_percent"),
        ReadNullableInt64(model, "auto_compact_token_limit"));

    private static long? ReadNullableInt64(JsonElement model, string field) =>
        model.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

    private static async Task<string> ReadCliVersionAsync(
        string cliPath,
        string isolatedHome,
        CancellationToken cancellationToken)
    {
        var output = await RunCodexCommandAsync(cliPath, isolatedHome, ["--version"], cancellationToken).ConfigureAwait(false);
        var version = output.StandardOutput.Trim();
        if (output.ExitCode != 0 || string.IsNullOrWhiteSpace(version) || version.Length > 200)
        {
            throw new InvalidOperationException("The installed Codex CLI version could not be determined.");
        }

        return version;
    }

    private static async Task<string> ReadBundledCatalogAsync(
        string cliPath,
        string isolatedHome,
        CancellationToken cancellationToken)
    {
        var output = await RunCodexCommandAsync(
            cliPath,
            isolatedHome,
            ["debug", "models", "--bundled"],
            cancellationToken,
            MaximumCatalogBytes).ConfigureAwait(false);

        if (output.ExitCode != 0)
        {
            throw new InvalidOperationException("The bundled Codex model catalog could not be read.");
        }

        try
        {
            using var document = JsonDocument.Parse(output.StandardOutput);
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("The bundled Codex model catalog has an unsupported format.");
            }
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The bundled Codex model catalog is not valid JSON.");
        }

        return output.StandardOutput;
    }

    private async Task<string> ReadGatewayCatalogAsync(
        int gatewayPort,
        string localApiKey,
        string? clientVersion,
        CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(GatewayTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{gatewayPort}/v1/models/codex");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localApiKey);
        if (clientVersion is not null) request.Headers.TryAddWithoutValidation("Version", clientVersion);

        HttpResponseMessage response;
        try
        {
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The Gateway model catalog request timed out.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("The Gateway model catalog could not be reached.");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                // Do not surface response bodies or headers: upstream diagnostics may contain sensitive data.
                throw new InvalidOperationException($"The Gateway model catalog request failed (HTTP {(int)response.StatusCode}).");
            }

            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                return await ReadBoundedTextAsync(stream, MaximumGatewayResponseBytes, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("Reading the Gateway model catalog timed out.");
            }
            catch (InvalidDataException)
            {
                throw new InvalidOperationException("The Gateway model catalog response exceeded the permitted size.");
            }
            catch (HttpRequestException)
            {
                throw new InvalidOperationException("The Gateway model catalog response could not be read.");
            }
        }
    }

    private static async Task<ProcessOutput> RunCodexCommandAsync(
        string cliPath,
        string isolatedHome,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        int maximumOutputBytes = MaximumStandardErrorBytes)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = cliPath,
                WorkingDirectory = isolatedHome,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            }
        };
        process.StartInfo.Environment["CODEX_HOME"] = isolatedHome;
        foreach (var argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        try
        {
            if (!process.Start())
            {
                throw new InvalidOperationException("The Codex CLI process could not be started.");
            }
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("The Codex CLI process could not be started.");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProcessTimeout);
        try
        {
            var stdoutTask = ReadBoundedTextAsync(process.StandardOutput.BaseStream, maximumOutputBytes, timeout.Token);
            var stderrTask = ReadBoundedTextAsync(process.StandardError.BaseStream, MaximumStandardErrorBytes, timeout.Token);
            var exitTask = process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(stdoutTask, stderrTask, exitTask).ConfigureAwait(false);

            // Stderr is deliberately captured only to drain the pipe; never return or log it.
            _ = stderrTask.Result;
            return new ProcessOutput(process.ExitCode, stdoutTask.Result);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            throw new TimeoutException("The Codex CLI command exceeded its time limit.");
        }
        catch (InvalidDataException)
        {
            TryKill(process);
            throw new InvalidOperationException("The Codex CLI output exceeded the permitted size.");
        }
        catch
        {
            TryKill(process);
            throw;
        }
    }

    private static async Task<string> ReadBoundedTextAsync(Stream stream, int maximumBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream(Math.Min(maximumBytes, 64 * 1024));
        var chunk = new byte[8192];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (buffer.Length + read > maximumBytes)
            {
                throw new InvalidDataException("Input exceeded its permitted size.");
            }

            buffer.Write(chunk, 0, read);
        }

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    private static (int Count, string Json) ValidateAndNormalizeCatalog(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (!document.RootElement.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("The merged Codex model catalog has an unsupported format.");
            }

            return (models.GetArrayLength(), JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("The merged Codex model catalog is not valid JSON.");
        }
    }

    private static async Task WriteAtomicallyAsync(string destinationPath, string contents, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(destinationPath)
            ?? throw new InvalidOperationException("The model catalog destination directory is unavailable.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(destinationPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(contents);
            await using (var stream = new FileStream(
                temporaryPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                16 * 1024,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, destinationPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process exited between the state check and termination.
        }
        catch (Win32Exception)
        {
            // Best effort only; never mask the original timeout or cancellation.
        }
    }

    private sealed record ProcessOutput(int ExitCode, string StandardOutput);
}

public sealed record CodexContextDeclaration(string Slug, long? ContextWindow, long? MaxContextWindow, long? EffectiveContextWindowPercent, long? AutoCompactTokenLimit);

public sealed record CodexModelCatalogSyncResult(
    string CatalogPath,
    int ModelCount,
    string CliVersion,
    string CatalogSha256 = "",
    IReadOnlyList<CodexContextDeclaration>? ContextDeclarations = null,
    bool ApprovalModelPresent = false,
    string ContextDeclarationsSha256 = "")
{
    public string ApprovalModelStatus => ApprovalModelPresent
        ? "已保留原生隐藏审批模型"
        : "当前安装的 Codex 未提供原生隐藏审批模型，已跳过";
}

public sealed record CodexNativeModel(string Slug, string DisplayName, IReadOnlyList<string> ReasoningEfforts);

public sealed record CodexNativeModelCatalog(IReadOnlyList<CodexNativeModel> Models)
{
    public string ToJson() => JsonSerializer.Serialize(new { models = Models.Select(model => new
    {
        slug = model.Slug,
        display_name = model.DisplayName,
        supported_reasoning_levels = model.ReasoningEfforts.Select(effort => new { effort })
    }) });
}
