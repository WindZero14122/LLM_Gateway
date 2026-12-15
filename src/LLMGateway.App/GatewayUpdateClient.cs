using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace LLMGateway.App;

internal sealed class GatewayUpdateClient
{
    internal const string Latest = "https://api.github.com/repos/WindZero14122/LLM_Gateway/releases/latest";
    private const string Releases = "https://github.com/WindZero14122/LLM_Gateway/releases";
    private const int MetadataLimit = 1024 * 1024;
    private const int PackageLimit = 512 * 1024 * 1024;
    private readonly HttpClient _http;
    private readonly string _architecture;
    private readonly Version _current;
    private readonly string _folder;

    private static readonly HttpClient PublicGitHub = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseDefaultCredentials = false
    }) { Timeout = Timeout.InfiniteTimeSpan };

    internal GatewayUpdateClient() : this(PublicGitHub,
        typeof(GatewayUpdateClient).Assembly.GetName().Version!,
        RuntimeInformation.ProcessArchitecture,
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LLMGateway", "Updates"))
    {
    }

    internal GatewayUpdateClient(HttpClient http, Version current, Architecture architecture, string folder)
    {
        _http = http;
        _current = new Version(current.Major, current.Minor, current.Build);
        _architecture = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "arm64",
            _ => throw new PlatformNotSupportedException()
        };
        _folder = folder;
    }

    internal sealed record Release(Version Version, string AssetName, int Size, string Sha256);

    // Data-root mutexes intentionally permit multiple instances. This shared file lease instead
    // covers all copies launched from one installation, including custom data roots.
    internal static bool TryAcquireInstallLease(string installDirectory, out FileStream? lease)
    {
        lease = null;
        try
        {
            lease = new FileStream(Path.Combine(installDirectory, ".llmgateway-update.lock"),
                FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            return true;
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            return false; // An updater holds the exclusive lease.
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            // Keep read-only/portable installs runnable. The installer itself must acquire the
            // exclusive file lease and also refuses to replace loaded files.
            return true;
        }
    }

    internal static string? ResolveInstallDirectory(string? location, string? displayVersion, Version current, string? executable)
    {
        if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location) ||
            location.StartsWith(@"\\", StringComparison.Ordinal) || displayVersion != current.ToString(3))
            return null;

        var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(location));
        if (!string.Equals(Path.Combine(directory, "LLMGateway.exe"), executable, StringComparison.OrdinalIgnoreCase) ||
            Path.GetPathRoot(directory) == directory || !Directory.Exists(directory) ||
            File.GetAttributes(directory).HasFlag(FileAttributes.ReparsePoint))
            return null;
        return directory;
    }

    private string PackageUrl(Version version) =>
        $"{Releases}/download/v{version}/LLMGateway-Setup-{version}-{_architecture}.exe";

    internal async Task<Release?> CheckAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var response = await GetAsync(new Uri(Latest), false, deadline.Token).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength > MetadataLimit) throw new InvalidDataException();
        await response.Content.LoadIntoBufferAsync(MetadataLimit, deadline.Token).ConfigureAwait(false);
        var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { AllowDuplicateProperties = false });
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            return null;
        var tag = root.GetProperty("tag_name").GetString();
        if (tag is not ['v', ..] || !Version.TryParse(tag[1..], out var version) ||
            version.Revision != -1 || version.Build < 0 || tag != $"v{version}" ||
            root.GetProperty("html_url").GetString() != $"{Releases}/tag/{tag}")
            throw new InvalidDataException();
        if (version <= _current) return null;

        var url = PackageUrl(version);
        var name = url[(url.LastIndexOf('/') + 1)..];
        var asset = root.GetProperty("assets").EnumerateArray()
            .Single(a => a.GetProperty("name").GetString() == name);
        var digest = asset.GetProperty("digest").GetString();
        var size = asset.GetProperty("size").GetInt32();
        if (asset.GetProperty("state").GetString() != "uploaded" ||
            asset.GetProperty("browser_download_url").GetString() != url ||
            size is <= 0 or > PackageLimit ||
            digest is not { Length: 71 } || !digest.StartsWith("sha256:", StringComparison.Ordinal) ||
            !digest.Skip(7).All(char.IsAsciiHexDigit))
            throw new InvalidDataException();
        return new Release(version, name, size, digest[7..].ToLowerInvariant());
    }

    private async Task<HttpResponseMessage> GetAsync(Uri uri, bool package, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.UserAgent.ParseAdd($"LLMGateway/{_current}");
        request.Headers.Accept.ParseAdd(package ? "application/octet-stream" : "application/vnd.github+json");
        var result = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        if (result.StatusCode == HttpStatusCode.OK) return result;
        using (result)
        {
            // Only the canonical asset URL may redirect, once, to GitHub's signed asset CDN.
            if (package && uri.Host == "github.com" &&
                result.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.TemporaryRedirect &&
                result.Headers.Location is { IsAbsoluteUri: true } next &&
                next.Scheme == Uri.UriSchemeHttps && next.IsDefaultPort && next.UserInfo.Length == 0 &&
                next.Fragment.Length == 0 && next.Host == "release-assets.githubusercontent.com" &&
                next.AbsolutePath.StartsWith("/github-production-release-asset/1387560606/", StringComparison.Ordinal))
                return await GetAsync(next, true, token).ConfigureAwait(false);
            throw new HttpRequestException(null, null, result.StatusCode);
        }
    }

    internal async Task<VerifiedInstaller> DownloadAsync(Release release, IProgress<int> progress, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        var ct = deadline.Token;
        // Refresh the pinned metadata on explicit download; a replaced or withdrawn asset must not be installed.
        if (await CheckAsync(ct).ConfigureAwait(false) != release) throw new InvalidDataException();
        using var response = await GetAsync(new Uri(PackageUrl(release.Version)), true, ct).ConfigureAwait(false);
        if (response.Content.Headers.ContentLength is { } length && length != release.Size)
            throw new InvalidDataException();
        await using var input = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        if (!Path.IsPathFullyQualified(_folder) ||
            Directory.CreateDirectory(_folder).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException();

        // One managed cache slot. Never overwrite a link or an unrelated file in the downloads folder.
        var path = Path.Combine(_folder, "LLMGateway-VerifiedSetup.exe");
        if (File.Exists(path)) File.Delete(path);
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        try
        {
            await using (output)
            {
                var buffer = new byte[65536];
                var total = 0;
                var last = -1;
                int count;
                while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    total += count;
                    if (total > release.Size) throw new InvalidDataException();
                    await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                    var percent = (int)(100L * total / release.Size);
                    if (percent != last) progress.Report(last = percent);
                }
                if (total != release.Size) throw new InvalidDataException();
            }

            // Deny writes and replacement from the start of verification through CreateProcess.
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
            try
            {
                var hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
                if (file.Length != release.Size || !CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(release.Sha256)))
                    throw new InvalidDataException();
                ct.ThrowIfCancellationRequested();
                return new VerifiedInstaller(file, release);
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }
        catch
        {
            TryDelete(path);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal sealed class VerifiedInstaller(FileStream file, Release release) : IDisposable
    {
        private bool _launched;
        private bool _disposed;

        internal async Task<bool> IsStillCurrentAsync(GatewayUpdateClient client, CancellationToken token)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var latest = await client.CheckAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(_disposed, this);
            return latest == release;
        }

        internal ProcessStartInfo StartInfo(string installDirectory)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            using var current = Process.GetCurrentProcess();
            return new ProcessStartInfo(file.Name)
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(file.Name)!,
                ArgumentList =
                {
                    "/SILENT", "/NORESTART", "/NOCLOSEAPPLICATIONS", "/NORESTARTAPPLICATIONS",
                    "/DIR=" + installDirectory,
                    FormattableString.Invariant($"/UPDATEPID={current.Id}"),
                    FormattableString.Invariant($"/UPDATESTART={current.StartTime.ToFileTimeUtc()}")
                }
            };
        }

        internal void Launch(string installDirectory)
        {
            using var process = Process.Start(StartInfo(installDirectory)) ?? throw new InvalidOperationException();
            _launched = true;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            file.Dispose();
            if (!_launched) TryDelete(file.Name);
        }
    }
}
