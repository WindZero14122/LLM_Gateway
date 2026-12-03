using System.Diagnostics;
using System.Threading.Channels;
using LLMGateway.Core.Diagnostics;
using LLMGateway.Infrastructure;

namespace LLMGateway.Server.Logging;

/// <summary>Best-effort, bounded queue for default backend logs. Does not accept raw strings.</summary>
internal sealed class GatewaySafeLogStore : IDisposable
{
    internal const string FileName = "LLMGateway-server.log";
    private const long MaximumFileBytes = 8 * 1024 * 1024;
    private readonly Channel<GatewayLogEntry> _queue = Channel.CreateBounded<GatewayLogEntry>(
        new BoundedChannelOptions(256) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Task _drain;
    private int _disposed;

    public GatewaySafeLogStore(IDataDirectoryProvider directories) => _drain = Task.Run(() => DrainAsync(directories));

    internal void Write(GatewayLogEntry record) => _queue.Writer.TryWrite(record);

    private async Task DrainAsync(IDataDirectoryProvider directories)
    {
        try
        {
            await foreach (var record in _queue.Reader.ReadAllAsync(_shutdown.Token).ConfigureAwait(false))
            {
                try
                {
                    await RollingFileLogger.AppendLineAsync(directories, FileName,
                        GatewayLogPrivacy.Serialize(record), MaximumFileBytes, _shutdown.Token).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // Do not feed log writer failures back into the logging pipeline.
                }
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        if (!_drain.Wait(TimeSpan.FromSeconds(2))) _shutdown.Cancel();
        _ = _drain.ContinueWith(static (_, state) => ((CancellationTokenSource)state!).Dispose(), _shutdown,
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}

/// <summary>Never formats ILogger state, exception text, log scopes, or arbitrary categories.</summary>
internal sealed class GatewaySafeLoggerProvider(GatewaySafeLogStore store) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new GatewaySafeLogger(store, Component(categoryName));

    public void Dispose() { }

    private static string Component(string category) =>
        category.StartsWith("LLMGateway.", StringComparison.Ordinal) ? "gateway"
        : category.StartsWith("System.Net.Http.", StringComparison.Ordinal) ? "http_client"
        : category.StartsWith("Microsoft.AspNetCore.Server.Kestrel", StringComparison.Ordinal) ? "kestrel"
        : category.StartsWith("Microsoft.AspNetCore.", StringComparison.Ordinal) ? "aspnetcore"
        : category.StartsWith("Microsoft.Extensions.Hosting", StringComparison.Ordinal) ? "hosting"
        : "third_party";

    private sealed class GatewaySafeLogger(GatewaySafeLogStore store, string component) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel level) => level is >= LogLevel.Warning and <= LogLevel.Critical;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var isError = level >= LogLevel.Error;
            var kind = isError ? GatewayLogEvent.ComponentError : GatewayLogEvent.ComponentWarning;
            store.Write(new(DateTimeOffset.UtcNow, GatewayLogPrivacy.Name(kind), isError ? "error" : "warning",
                isError ? "component_error" : "component_warning", GatewayLogPrivacy.ExceptionType(exception),
                GatewayRequestLog.RequestId, Component: component, ComponentEventId: id.Id is > 0 and <= 65535 ? id.Id : null));
        }
    }
}

/// <summary>Attaches gateway request correlation, and records an allowlisted failure summary.</summary>
internal static class GatewayRequestLog
{
    private static readonly AsyncLocal<string?> CurrentRequestId = new();

    internal static string? RequestId => CurrentRequestId.Value;

    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next, GatewaySafeLogStore store)
    {
        var previous = CurrentRequestId.Value;
        var requestId = SafeLogFields.RequestId(context.TraceIdentifier);
        CurrentRequestId.Value = requestId;
        var started = Stopwatch.GetTimestamp();
        try
        {
            await next(context);
            if (context.Response.StatusCode is >= 400 and <= 599)
                Write(context.Response.StatusCode, exception: null);
        }
        catch (Exception exception)
        {
            var status = context.RequestAborted.IsCancellationRequested ? 499 :
                context.Response.HasStarted && context.Response.StatusCode is >= 400 and <= 599
                    ? context.Response.StatusCode : StatusCodes.Status500InternalServerError;
            Write(status, exception);
            throw;
        }
        finally
        {
            CurrentRequestId.Value = previous;
        }

        void Write(int status, Exception? exception)
        {
            var kind = exception is null ? GatewayLogEvent.RequestFailed : GatewayLogEvent.UnhandledRequest;
            store.Write(new(DateTimeOffset.UtcNow, GatewayLogPrivacy.Name(kind), status >= 500 ? "error" : "warning",
                FailureCode(status), GatewayLogPrivacy.ExceptionType(exception), requestId, status,
                (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }
    }

    private static string FailureCode(int status) => status switch
    {
        401 => "unauthorized",
        403 => "forbidden",
        404 => "not_found",
        408 => "request_timeout",
        429 => "rate_limited",
        499 => "request_cancelled",
        502 => "bad_gateway",
        503 => "service_unavailable",
        504 => "gateway_timeout",
        >= 500 => "internal_error",
        _ => "request_rejected"
    };
}
