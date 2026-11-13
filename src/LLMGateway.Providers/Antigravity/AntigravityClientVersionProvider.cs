using System.Globalization;
using System.Text.Json;

namespace LLMGateway.Providers.Antigravity;

/// <summary>
/// Resolves the Antigravity client version that the gateway advertises to Cloud Code Assist.
///
/// Upstream gates its model catalog on this fingerprint: an outdated version makes Google hide
/// newer model series completely, which is why a hardcoded constant silently rots whenever a new
/// series ships. The value is refreshed from the official Antigravity auto-updater manifest, the
/// same source the upstream CLI polls, and cached in memory. The bundled fallback is only a client
/// floor; it is never a model list, so discovery still reports exactly what upstream grants.
/// </summary>
public sealed class AntigravityClientVersionProvider(HttpClient httpClient)
{
    /// <summary>Lowest fingerprint advertised upstream; raised when a newer catalog requires it.</summary>
    public static string FallbackVersion => AntigravityFingerprints.DefaultClientVersion;

    private static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(3);

    // Windows first: the gateway runs on Windows, and the manifest set has no plain latest.yml.
    private static readonly string[] ManifestNames =
    [
        "latest-x64-win.yml",
        "latest-arm64-win.yml",
        "latest-x64-mac.yml",
        "latest-arm64-mac.yml"
    ];

    private readonly HttpClient _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private volatile string _currentVersion = FallbackVersion;
    private DateTime _nextRefreshUtc;

    /// <summary>The version currently advertised, refreshed lazily by <see cref="RefreshAsync"/>.</summary>
    public string CurrentVersion => _currentVersion;

    /// <summary>
    /// Best-effort refresh from the official manifest. Failures keep the last known version so a
    /// network or DNS problem can never take model discovery down.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!await _refreshGate.WaitAsync(0, cancellationToken).ConfigureAwait(false)) return;
        if (DateTime.UtcNow < _nextRefreshUtc)
        {
            _refreshGate.Release();
            return;
        }

        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(5));
            var fetched = await FetchLatestVersionAsync(budget.Token).ConfigureAwait(false);
            if (fetched is not null && Compare(fetched, _currentVersion) > 0) _currentVersion = fetched;
            _nextRefreshUtc = DateTime.UtcNow.Add(fetched is null ? TimeSpan.FromMinutes(1) : RefreshInterval);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            // HttpClient timeout must not prevent catalog discovery.
            _nextRefreshUtc = DateTime.UtcNow.AddMinutes(1);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException or FormatException or IOException)
        {
            // Keep serving the last known version.
            _nextRefreshUtc = DateTime.UtcNow.AddMinutes(1);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<string?> FetchLatestVersionAsync(CancellationToken cancellationToken)
    {
        foreach (var manifestName in ManifestNames)
        {
            var url = $"{AntigravityFingerprints.ManifestEndpointBase}/{manifestName}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) continue;

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (TryReadManifestVersion(body, out var version))
            {
                return PreferHighest(version);
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the single <c>version:</c> line from the auto-updater manifest. A plain line scan keeps
    /// the dependency surface empty for a format this stable, and only the first match is trusted.
    /// </summary>
    internal static bool TryReadManifestVersion(string manifest, out string version)
    {
        version = string.Empty;
        foreach (var rawLine in manifest.Split('\n'))
        {
            var line = rawLine.Trim();
            if (!line.StartsWith("version:", StringComparison.OrdinalIgnoreCase)) continue;

            var candidate = line["version:".Length..].Trim().Trim('"', '\'');
            if (IsVersion(candidate))
            {
                version = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>Never downgrade below the bundled floor, which is verified against the live catalog.</summary>
    private static string PreferHighest(string candidate)
        => Compare(candidate, FallbackVersion) >= 0 ? candidate : FallbackVersion;

    internal static bool IsVersion(string candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        var segments = candidate.Split('.');
        if (segments.Length is < 2 or > 4) return false;
        foreach (var segment in segments)
        {
            if (segment.Length == 0 || segment.Length > 9) return false;
            foreach (var character in segment)
            {
                if (!char.IsAsciiDigit(character)) return false;
            }
        }

        return true;
    }

    /// <summary>Left-to-right numeric compare, treating a missing segment as zero.</summary>
    internal static int Compare(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var length = Math.Max(leftParts.Length, rightParts.Length);
        for (var index = 0; index < length; index++)
        {
            var leftValue = index < leftParts.Length ? int.Parse(leftParts[index], CultureInfo.InvariantCulture) : 0;
            var rightValue = index < rightParts.Length ? int.Parse(rightParts[index], CultureInfo.InvariantCulture) : 0;
            if (leftValue != rightValue) return leftValue.CompareTo(rightValue);
        }

        return 0;
    }
}
