using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers.Codex;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Server.OAuth;

/// <summary>Temporary loopback-only callback listener for one OAuth transaction.</summary>
public sealed class LoopbackOAuthCallbackListener : IOAuthCallbackListener
{
    private readonly HttpListener _listener;
    private readonly string _transactionId;
    private readonly string _callbackPath;
    private int _disposed;

    private LoopbackOAuthCallbackListener(HttpListener listener, Uri redirectUri, string transactionId, string callbackPath)
    {
        _listener = listener;
        RedirectUri = redirectUri;
        _transactionId = transactionId;
        _callbackPath = callbackPath;
    }

    public Uri RedirectUri { get; }

    public static LoopbackOAuthCallbackListener Start(
        string transactionId,
        int port = 0,
        string? callbackPath = null,
        string callbackHost = "localhost")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }
        callbackPath = string.IsNullOrWhiteSpace(callbackPath)
            ? CodexOAuthDefaults.BrowserCallbackPath
            : callbackPath.Trim();
        if (!callbackPath.StartsWith('/') || callbackPath.Contains('?') || callbackPath.Contains('#'))
        {
            throw new ArgumentException("The OAuth callback path must be an absolute local path.", nameof(callbackPath));
        }
        if (callbackHost is not ("localhost" or "127.0.0.1"))
        {
            throw new ArgumentException("The OAuth callback host must be loopback.", nameof(callbackHost));
        }

        // OpenAI's Codex client only accepts its registered localhost callback
        // ports and path. 1457 is the official fallback when 1455 is busy.
        var candidatePorts = port == 0
            ? new[] { CodexOAuthDefaults.BrowserCallbackPort, CodexOAuthDefaults.BrowserCallbackFallbackPort }
            : new[] { port };
        Exception? lastException = null;
        foreach (var selectedPort in candidatePorts)
        {
            var listener = new HttpListener();
            try
            {
                // Bind only loopback names. The canonical redirect remains
                // localhost so it matches the registered OAuth URI exactly.
                listener.Prefixes.Add($"http://localhost:{selectedPort}/");
                listener.Prefixes.Add($"http://127.0.0.1:{selectedPort}/");
                listener.Start();
                return new LoopbackOAuthCallbackListener(
                    listener,
                    new Uri($"http://{callbackHost}:{selectedPort}{callbackPath}", UriKind.Absolute),
                    transactionId,
                    callbackPath);
            }
            catch (HttpListenerException exception)
            {
                lastException = exception;
                listener.Close();
            }
            catch (InvalidOperationException exception)
            {
                lastException = exception;
                listener.Close();
            }
        }

        throw new InvalidOperationException(
            port == 0
                ? "Unable to start the local OAuth callback listener on its default loopback ports."
                : $"Unable to start the local OAuth callback listener on port {port}.",
            lastException);
    }

    public async Task<OAuthCallback> WaitAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        if (timeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        using var timeoutCts = new CancellationTokenSource(timeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);
        while (true)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new TimeoutException("The OAuth callback timed out.");
            }

            if (!string.Equals(context.Request.Url?.AbsolutePath, _callbackPath, StringComparison.Ordinal))
            {
                context.Response.StatusCode = 404;
                context.Response.Close();
                continue;
            }

            var query = context.Request.QueryString;
            var callback = new OAuthCallback(
                _transactionId,
                query["code"],
                query["state"],
                query["error"],
                query["error_description"],
                query["client_id"],
                query["scope"]);

            var succeeded = string.IsNullOrWhiteSpace(callback.Error) && !string.IsNullOrWhiteSpace(callback.Code);
            var body = succeeded
                ? "<html><body>登录成功。你可以关闭此窗口并返回 LLM Gateway。</body></html>"
                : "<html><body>登录未完成。请返回 LLM Gateway 查看错误。</body></html>";
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = succeeded ? 200 : 400;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            context.Response.Close();
            return callback;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _listener.Close();
        }

        return ValueTask.CompletedTask;
    }

}
