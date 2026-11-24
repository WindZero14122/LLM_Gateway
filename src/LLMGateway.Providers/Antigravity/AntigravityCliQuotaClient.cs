using System.Globalization;
using System.Text.Json;
using LLMGateway.Core.Antigravity;

namespace LLMGateway.Providers.Antigravity;

public sealed class AntigravityCliQuotaException : Exception
{
    public AntigravityCliQuotaException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>Locates only an explicit agy.exe path or agy.exe on PATH.</summary>
public static class AntigravityCliLocator
{
    public static string Resolve(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath))
        {
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(configuredPath.Trim());
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new AntigravityCliQuotaException("antigravity_cli_not_found", "The configured Antigravity CLI path is invalid.", exception);
            }

            if (!File.Exists(fullPath) || !string.Equals(Path.GetFileName(fullPath), "agy.exe", StringComparison.OrdinalIgnoreCase))
            {
                throw new AntigravityCliQuotaException("antigravity_cli_not_found", "The configured Antigravity CLI path must point to agy.exe.");
            }

            return fullPath;
        }

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
        {
            foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(directory.Trim('"'), "agy.exe");
                if (File.Exists(candidate)) return Path.GetFullPath(candidate);
            }
        }

        throw new AntigravityCliQuotaException("antigravity_cli_not_found", "agy.exe was not found in the configured path or PATH.");
    }
}

/// <summary>Reads the official CLI usage report and maps it to the display contract.</summary>
public sealed class AntigravityCliQuotaClient
{
    public static readonly string[] VersionArguments = ["--version"];
    public static readonly string[] UsageArguments = ["-p", "/usage", "--output-format", "json", "--print-timeout", "90s"];
    public static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(95);
    public const int MaximumUsageOutputBytes = 1024 * 1024;
    public const int MaximumVersionOutputBytes = 4096;
    private static readonly (int Major, int Minor, int Patch) MinimumVersion = (1, 1, 11);

    private readonly IAntigravityCliProcessRunner _runner;
    private readonly Func<DateTimeOffset> _now;

    public AntigravityCliQuotaClient(IAntigravityCliProcessRunner runner, Func<DateTimeOffset>? now = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _now = now ?? (static () => DateTimeOffset.UtcNow);
    }

    public async Task<AntigravityQuotaSnapshot> ReadAsync(string executablePath, CancellationToken cancellationToken = default)
    {
        var path = AntigravityCliLocator.Resolve(executablePath);
        var versionResult = await RunSafeAsync(path, VersionArguments, VersionTimeout, MaximumVersionOutputBytes, cancellationToken).ConfigureAwait(false);
        if (versionResult.ExitCode != 0)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_version_unavailable", "The Antigravity CLI version could not be read.");
        }

        if (!TryParseVersion(versionResult.StandardOutput, out var version))
        {
            throw new AntigravityCliQuotaException("antigravity_cli_version_invalid", "The Antigravity CLI version format is not supported.");
        }
        if (IsOlderThan(version, MinimumVersion))
        {
            throw new AntigravityCliQuotaException("antigravity_cli_version_unsupported", "Antigravity CLI 1.1.11 or later is required for structured usage reports.");
        }

        var usageResult = await RunSafeAsync(path, UsageArguments, UsageTimeout, MaximumUsageOutputBytes, cancellationToken).ConfigureAwait(false);
        if (usageResult.ExitCode != 0)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_failed", "The Antigravity CLI usage query failed.");
        }

        return ParseReport(usageResult.StandardOutput, _now());
    }

    internal static AntigravityQuotaSnapshot ParseReport(string json, DateTimeOffset fetchedAtUtc)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI usage report was empty.");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json);
        }
        catch (JsonException exception)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI usage report was not valid JSON.", exception);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !TryGet(root, "status", out var status) || status.ValueKind != JsonValueKind.String ||
                !string.Equals(status.GetString(), "SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI usage report did not succeed.");
            }

            if (!TryGet(root, "command", out var command) || command.ValueKind != JsonValueKind.Object ||
                !TryGet(command, "name", out var commandName) || commandName.ValueKind != JsonValueKind.String ||
                !string.Equals(commandName.GetString(), "usage", StringComparison.OrdinalIgnoreCase))
            {
                throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI report was not a usage report.");
            }

            if (!TryGet(command, "data", out var data) || data.ValueKind != JsonValueKind.Object)
            {
                throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI usage report had no data.");
            }

            var groups = ParseGroups(data);
            if (groups.Count == 0)
            {
                throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI usage report had no quota groups.");
            }

            var description = ReadString(data, "description");
            var planType = ReadString(data, "planType") ?? ReadString(data, "plan");
            return new AntigravityQuotaSnapshot(
                fetchedAtUtc,
                AntigravityQuotaSource.OfficialCli,
                AntigravityQuotaIdentityStatus.Unverified,
                null,
                planType,
                description,
                groups);
        }
    }

    private async Task<AntigravityCliProcessResult> RunSafeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        int maximumOutputBytes,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _runner.RunAsync(executablePath, arguments, timeout, maximumOutputBytes, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException exception)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_timeout", "The Antigravity CLI query timed out.", exception);
        }
        catch (TimeoutException exception)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_timeout", "The Antigravity CLI query timed out.", exception);
        }
        catch (InvalidDataException exception)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_output_too_large", "The Antigravity CLI output exceeded the permitted size.", exception);
        }
        catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_failed", "The Antigravity CLI could not be executed.", exception);
        }
    }

    private static IReadOnlyList<AntigravityQuotaGroup> ParseGroups(JsonElement data)
    {
        if (!TryGet(data, "groups", out var groupsElement) || groupsElement.ValueKind != JsonValueKind.Array)
        {
            throw new AntigravityCliQuotaException("antigravity_cli_response_invalid", "The Antigravity CLI report had no group array.");
        }

        var groups = new List<AntigravityQuotaGroup>();
        var groupIndex = 0;
        foreach (var groupElement in groupsElement.EnumerateArray())
        {
            if (groupElement.ValueKind != JsonValueKind.Object) continue;
            var sourceGroupId = ReadString(groupElement, "groupId") ?? ReadString(groupElement, "id");
            var groupId = sourceGroupId ?? $"group-{groupIndex}";
            var displayName = ReadString(groupElement, "displayName") ?? ReadString(groupElement, "name") ?? "额度";
            var buckets = new List<AntigravityQuotaBucket>();
            if (TryGet(groupElement, "buckets", out var bucketsElement) && bucketsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var bucketElement in bucketsElement.EnumerateArray())
                {
                    var bucket = ParseBucket(bucketElement);
                    if (bucket is not null) buckets.Add(bucket);
                }
            }

            if (buckets.Count > 0)
            {
                groups.Add(new AntigravityQuotaGroup(
                    groupId,
                    displayName,
                    ReadString(groupElement, "description"),
                    buckets,
                    SourceGroupId: sourceGroupId));
            }
            groupIndex++;
        }

        return groups;
    }

    private static AntigravityQuotaBucket? ParseBucket(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        var bucketId = ReadString(element, "bucketId") ?? ReadString(element, "id");
        if (string.IsNullOrWhiteSpace(bucketId)) return null;
        var displayName = ReadString(element, "displayName") ?? ReadString(element, "name") ?? bucketId;
        return new AntigravityQuotaBucket(
            bucketId.Trim(),
            displayName.Trim(),
            ReadFraction(element),
            ReadDate(element, "resetTime"),
            ReadString(element, "description"),
            ReadBoolean(element, "disabled"),
            ReadString(element, "window"));
    }

    private static decimal? ReadFraction(JsonElement element)
    {
        if (TryReadFraction(element, "remainingFraction", out var direct)) return direct;
        if (TryGet(element, "remaining", out var remaining) && remaining.ValueKind == JsonValueKind.Object)
        {
            if (TryReadFraction(remaining, "remainingFraction", out var nested)) return nested;
            if (TryGet(remaining, "case", out var oneOfCase) && oneOfCase.ValueKind == JsonValueKind.String &&
                string.Equals(oneOfCase.GetString(), "remainingFraction", StringComparison.OrdinalIgnoreCase) &&
                TryGet(remaining, "value", out var value) && TryReadFraction(value, out var oneOfValue))
            {
                return oneOfValue;
            }
        }

        return null;
    }

    private static bool TryReadFraction(JsonElement element, string propertyName, out decimal fraction)
        => TryReadFraction(TryGet(element, propertyName, out var value) ? value : default, out fraction);

    private static bool TryReadFraction(JsonElement element, out decimal fraction)
    {
        fraction = default;
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetDecimal(out var value) || value is < 0m or > 1m)
        {
            return false;
        }

        fraction = value;
        return true;
    }

    private static bool TryParseVersion(string output, out (int Major, int Minor, int Patch) version)
    {
        version = default;
        var value = output.Trim();
        var parts = value.Split('.', StringSplitOptions.TrimEntries);
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        version = (major, minor, patch);
        return true;
    }

    private static bool IsOlderThan((int Major, int Minor, int Patch) value, (int Major, int Minor, int Patch) minimum)
        => value.Major < minimum.Major ||
           (value.Major == minimum.Major && value.Minor < minimum.Minor) ||
           (value.Major == minimum.Major && value.Minor == minimum.Minor && value.Patch < minimum.Patch);

    private static string? ReadString(JsonElement element, string propertyName)
        => TryGet(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBoolean(JsonElement element, string propertyName)
        => TryGet(element, propertyName, out var value) && value.ValueKind == JsonValueKind.True;

    private static DateTimeOffset? ReadDate(JsonElement element, string propertyName)
    {
        var value = ReadString(element, propertyName);
        return DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date)
            ? date
            : null;
    }

    private static bool TryGet(JsonElement element, string propertyName, out JsonElement value)
    {
        value = default;
        if (element.ValueKind != JsonValueKind.Object) return false;
        if (element.TryGetProperty(propertyName, out value)) return true;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name.Replace("_", string.Empty, StringComparison.Ordinal), propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        return false;
    }
}
