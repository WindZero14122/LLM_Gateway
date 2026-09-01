using System.Net;
using System.Text;
using LLMGateway.Core;
using LLMGateway.Providers.OAuth;

namespace LLMGateway.Server.OAuth;

/// <summary>Temporary loopback-only callback listener for one OAuth transaction.</summary>
public sealed class LoopbackOAuthCallbackListener : IOAuthCallbackListener
{
    private readonly HttpListener _listener;
    private readonly string _transactionId;
    private int _disposed;

    private LoopbackOAuthCallbackListener(HttpListener listener, Uri redirectUri, string transactionId)
    {
        _listener = listener;
        RedirectUri = redirectUri;
        _transactionId = transactionId;
    }

    public Uri RedirectUri { get; }

    public static LoopbackOAuthCallbackListener Start(string transactionId, int port = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(transactionId);
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port));
        }

        // HttpListener cannot bind port 0 portably. Use a temporary TCP listener
        // to reserve a dynamic port, then release it before HttpListener starts.
        var selectedPort = port == 0 ? ReservePort() : port;
        var prefix = $"http://127.0.0.1:{selectedPort}/oauth/callback/";
        var listener = new HttpListener();
        listener.Prefixes.Add(prefix);
        listener.Start();
        return new LoopbackOAuthCallbackListener(listener, new Uri(prefix), transactionId);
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
        HttpListenerContext context;
        try
        {
            context = await _listener.GetContextAsync().WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The OAuth callback timed out.");
        }

        var query = context.Request.QueryString;
        var callback = new OAuthCallback(
            _transactionId,
            query["code"],
            query["state"],
            query["error"],
            query["error_description"]);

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

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _listener.Close();
        }

        return ValueTask.CompletedTask;
    }

    private static int ReservePort()
    {
        using var tcp = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }
}
