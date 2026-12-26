using LLMGateway.Core.Sync;
using System.Buffers;
using System.Net;
using System.Net.Http.Headers;
using LLMGateway.Infrastructure.Persistence;

namespace LLMGateway.Infrastructure.Sync;

internal enum WebDavObjectKind
{
    Vault,
    Head,
    Commit,
    Attachment,
    Preferences,
    ProjectMemories
}

public sealed record WebDavFileResponse(
    bool Success,
    HttpStatusCode StatusCode,
    byte[]? Content,
    string? ETag,
    string? ErrorMessage);

public sealed class WebDavSyncTransport : IDisposable
{
    internal const int MaximumVaultBytes = 16 * 1024;
    internal const int MaximumHeadBytes = 1024;
    internal const int MaximumCommitObjectBytes = 64 * 1024 * 1024;
    internal const int MaximumCommitPlaintextBytes = MaximumCommitObjectBytes - SyncVaultCrypto.EncryptedPayloadOverheadBytes;
    private const int MaximumInitialBufferBytes = 64 * 1024;
    private const int ReadBufferBytes = 16 * 1024;

    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;
    public string ServerIdentity { get; }
    private readonly string _actualUsername;
    // Actual constructor inputs; this does NOT attest that the server authenticated this account.
    internal bool MatchesKeyLayoutCandidate(string selectedAddress,string exactConfiguredAccount)
    {
        try {return _baseUrl==CanonicalUrl(selectedAddress) && _actualUsername==exactConfiguredAccount;}
        catch(ArgumentException){return false;}
    }
    internal string MemorySpaceKey(string vault) => MakeMemorySpaceKey(_baseUrl,_actualUsername,vault);
    private static string MakeMemorySpaceKey(string url,string user,string vault)
    {
        var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]{ "project-memories-space/v1",CanonicalUrl(url),user,SyncScopePolicy.ValidateSpaceId(vault) });
        return "webdav:"+Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
    }
    public static string? GetSelectedMemorySpaceKey(string url,string user,string vault)
    {try{return MakeMemorySpaceKey(url,user,vault);}catch(ArgumentException){return null;}}

    public WebDavSyncTransport(string baseUrl, string username, string password)
        : this(baseUrl, username, password, null)
    {
    }

    internal WebDavSyncTransport(
        string baseUrl,
        string username,
        string password,
        HttpMessageHandler? messageHandler,
        TimeSpan? requestTimeout = null)
    {
        _baseUrl = CanonicalUrl(baseUrl);
        _actualUsername=username;
        ServerIdentity = _baseUrl + "\n" + username.Trim();

        var handler = messageHandler ?? new HttpClientHandler
        {
            AllowAutoRedirect = false,
            Credentials = new NetworkCredential(username, password)
        };

        var timeout = requestTimeout ?? TimeSpan.FromSeconds(30);
        if (timeout <= TimeSpan.Zero || timeout == Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(requestTimeout));

        _httpClient = new HttpClient(handler)
        {
            Timeout = timeout
        };
    }


    private static string CanonicalUrl(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new ArgumentException("WebDAV URL must be absolute and must not embed credentials, a query, or a fragment.", nameof(baseUrl));
        }
        return uri.AbsoluteUri.TrimEnd('/');
    }

    public static string? GetSelectedLocalSpaceKey(string url, string username, string space)
    {
        try { return SqliteSyncRepository.GetLocalSpaceKey(CanonicalUrl(url) + "\n" + username.Trim(), space); }
        catch (ArgumentException) { return null; }
    }
    public async Task<(bool Success, string? ErrorMessage)> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            using var req = new HttpRequestMessage(new HttpMethod("PROPFIND"), _baseUrl);
            req.Headers.Add("Depth", "0");
            using var resp = await _httpClient.SendAsync(req, cancellationToken).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode || (int)resp.StatusCode == 207)
            {
                return (true, null);
            }
            if (resp.StatusCode == HttpStatusCode.Unauthorized)
            {
                return (false, "401 Unauthorized：用户名或应用密码错误");
            }
            using var optReq = new HttpRequestMessage(HttpMethod.Options, _baseUrl);
            using var optResp = await _httpClient.SendAsync(optReq, cancellationToken).ConfigureAwait(false);
            if (optResp.IsSuccessStatusCode)
            {
                return (true, null);
            }
            return (false, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    public Task<WebDavFileResponse> GetFileAsync(string relativePath, CancellationToken cancellationToken = default)
        => GetFileAsync(relativePath, WebDavObjectKind.Commit, cancellationToken);

    internal async Task<WebDavFileResponse> GetFileAsync(
        string relativePath,
        WebDavObjectKind objectKind,
        CancellationToken cancellationToken = default)
    {
        var maximumBytes = GetMaximumBytes(objectKind);
        var url = $"{_baseUrl}/{relativePath.TrimStart('/')}";
        using var requestTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        requestTimeout.CancelAfter(_httpClient.Timeout);
        try
        {
            using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, requestTimeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new WebDavFileResponse(false, response.StatusCode, null, null, response.ReasonPhrase);
            }

            var etag = ReadETag(response.Headers);
            if (response.Content.Headers.ContentLength is { } contentLength && contentLength > maximumBytes)
            {
                return TooLarge(maximumBytes, etag);
            }

            var bytes = await ReadContentWithinLimitAsync(response.Content, maximumBytes, requestTimeout.Token).ConfigureAwait(false);
            if (bytes is null)
            {
                return TooLarge(maximumBytes, etag);
            }

            return new WebDavFileResponse(true, response.StatusCode, bytes, etag, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new WebDavFileResponse(false, HttpStatusCode.RequestTimeout, null, null,
                $"WebDAV GET 超过 {_httpClient.Timeout.TotalSeconds:0.###} 秒限制。");
        }
        catch (Exception ex)
        {
            return new WebDavFileResponse(false, HttpStatusCode.InternalServerError, null, null, ex.Message);
        }
    }

    public async Task<WebDavFileResponse> PutFileAsync(
        string relativePath,
        byte[] content,
        string? ifMatchETag = null,
        bool ifNoneMatch = false,
        CancellationToken cancellationToken = default)
    {
        var hasIfMatch = !string.IsNullOrWhiteSpace(ifMatchETag);
        if (ifNoneMatch == hasIfMatch || (hasIfMatch && !IsStrongETag(ifMatchETag)))
        {
            return new WebDavFileResponse(false, HttpStatusCode.PreconditionFailed, null, null,
                "A conditional PUT with If-None-Match: * or a strong If-Match ETag is required.");
        }

        var url = $"{_baseUrl}/{relativePath.TrimStart('/')}";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, url);
            request.Content = new ByteArrayContent(content);

            if (ifNoneMatch)
            {
                request.Headers.TryAddWithoutValidation("If-None-Match", "*");
            }
            else if (!string.IsNullOrWhiteSpace(ifMatchETag))
            {
                request.Headers.TryAddWithoutValidation("If-Match", ifMatchETag);
            }

            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            var etag = ReadETag(response.Headers);

            return new WebDavFileResponse(response.IsSuccessStatusCode, response.StatusCode, null, etag, response.ReasonPhrase);
        }
        catch (Exception ex)
        {
            return new WebDavFileResponse(false, HttpStatusCode.InternalServerError, null, null, ex.Message);
        }
    }

    public async Task<bool> CreateDirectoryAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var url = $"{_baseUrl}/{relativePath.TrimStart('/')}";
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), url);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.MethodNotAllowed; // 405 means collection exists
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        _httpClient.Dispose();
    }

    private const int MaximumETagLength = 256;

    internal static string? ReadETag(HttpResponseHeaders headers)
    {
        if (headers.ETag is { } parsed)
        {
            return parsed.ToString();
        }

        if (!headers.TryGetValues("ETag", out var rawValues))
        {
            return null;
        }

        string? single = null;
        foreach (var value in rawValues)
        {
            if (single is not null)
            {
                return null;
            }
            single = value.Trim(' ', '\t');
        }

        return string.IsNullOrEmpty(single) ? null : single;
    }

    internal static bool IsStrongETag(string? etag)
    {
        if (string.IsNullOrEmpty(etag) || etag.Length > MaximumETagLength)
        {
            return false;
        }

        if (etag == "*" || etag.StartsWith("W/", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (etag[0] == '"')
        {
            return EntityTagHeaderValue.TryParse(etag, out var parsed)
                && !parsed.IsWeak
                && parsed.Tag != "*"
                && string.Equals(parsed.Tag, etag, StringComparison.Ordinal);
        }

        // Preserve unquoted strong validators (e.g. Nutstore/Jianguoyun) verbatim for If-Match
        // while still rejecting weak tags, wildcards, multi-value lists, and control characters.
        foreach (var ch in etag)
        {
            if (ch is < '!' or > '~' or '"' or ',' or '\\')
            {
                return false;
            }
        }

        return true;
    }

    internal static int GetMaximumBytes(WebDavObjectKind objectKind)
        => objectKind switch
        {
            WebDavObjectKind.Vault or WebDavObjectKind.Preferences => MaximumVaultBytes,
            WebDavObjectKind.Head => MaximumHeadBytes,
            WebDavObjectKind.ProjectMemories => ProjectMemoryWire.MaxBytes + SyncVaultCrypto.EncryptedPayloadOverheadBytes,
            WebDavObjectKind.Commit => MaximumCommitObjectBytes,
            WebDavObjectKind.Attachment => checked((int)SqliteInspirationRepository.MaximumAttachmentBytes + SyncVaultCrypto.EncryptedPayloadOverheadBytes),
            _ => throw new ArgumentOutOfRangeException(nameof(objectKind))
        };

    private static WebDavFileResponse TooLarge(int maximumBytes, string? etag)
        => new(false, HttpStatusCode.RequestEntityTooLarge, null, etag,
            $"WebDAV 响应超过对象类型允许的 {maximumBytes} 字节上限。");

    private static async Task<byte[]?> ReadContentWithinLimitAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        var initialCapacity = content.Headers.ContentLength is { } contentLength
            ? (int)Math.Min(contentLength, MaximumInitialBufferBytes)
            : 0;
        using var output = new MemoryStream(initialCapacity);
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferBytes);
        try
        {
            await using var source = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            while (true)
            {
                var remainingBytes = maximumBytes - (int)output.Length;
                var bytesToRead = Math.Min(buffer.Length, remainingBytes + 1);
                var bytesRead = await source.ReadAsync(buffer.AsMemory(0, bytesToRead), cancellationToken).ConfigureAwait(false);
                if (bytesRead == 0) return output.ToArray();
                if (bytesRead > remainingBytes) return null;
                output.Write(buffer, 0, bytesRead);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
