using System.Net;
using System.Net.Http.Headers;

namespace LLMGateway.Infrastructure.Sync;

public sealed record WebDavFileResponse(
    bool Success,
    HttpStatusCode StatusCode,
    byte[]? Content,
    string? ETag,
    string? ErrorMessage);

public sealed class WebDavSyncTransport : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _baseUrl;

    public WebDavSyncTransport(string baseUrl, string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);
        _baseUrl = baseUrl.TrimEnd('/');

        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            Credentials = new NetworkCredential(username, password)
        };

        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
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

    public async Task<WebDavFileResponse> GetFileAsync(string relativePath, CancellationToken cancellationToken = default)
    {
        var url = $"{_baseUrl}/{relativePath.TrimStart('/')}";
        try
        {
            using var response = await _httpClient.GetAsync(url, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new WebDavFileResponse(false, response.StatusCode, null, null, response.ReasonPhrase);
            }

            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            var etag = response.Headers.ETag?.Tag;
            return new WebDavFileResponse(true, response.StatusCode, bytes, etag, null);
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

            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var etag = response.Headers.ETag?.Tag;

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
            using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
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
}
