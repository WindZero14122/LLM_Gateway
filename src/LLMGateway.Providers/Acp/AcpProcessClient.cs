using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace LLMGateway.Providers.Acp;

public sealed class AcpProtocolException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>One bounded JSON-RPC connection. No user credentials or stderr text enter exceptions.</summary>
public sealed class AcpProcessClient : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly SemaphoreSlim _write = new(1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Task _reader;
    private readonly Task _stderr;
    private long _id;
    public Func<JsonElement, Task>? Update { get; set; }
    public AcpProcessClient(ProcessStartInfo start)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardInput = start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.StandardOutputEncoding = start.StandardInputEncoding = new UTF8Encoding(false);
        _process = Process.Start(start) ?? throw new AcpProtocolException("acp_start_failed", "The ACP process could not start.");
        _reader = ReadAsync();
        _stderr = DrainStderrAsync();
    }
    public async Task<JsonElement> RequestAsync(string method, object parameters, CancellationToken cancellationToken, Action? onSent = null)
    {
        var id = Interlocked.Increment(ref _id);
        var completion = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters }, cancellationToken);
            onSent?.Invoke();
            return await completion.Task.WaitAsync(cancellationToken);
        }
        finally { _pending.TryRemove(id, out _); }
    }
    public Task NotifyAsync(string method, object parameters, CancellationToken token)
        => SendAsync(new { jsonrpc = "2.0", method, @params = parameters }, token);
    private async Task SendAsync(object message, CancellationToken token)
    {
        await _write.WaitAsync(token);
        try
        {
            await _process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
            await _process.StandardInput.FlushAsync(token);
        }
        finally { _write.Release(); }
    }
    private async Task ReadAsync()
    {
        Exception failure = new AcpProtocolException("acp_connection_closed", "The ACP process closed before completing the request.");
        try
        {
            while (await ReadLineAsync(_process.StandardOutput, _lifetime.Token) is { } line)
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (root.GetProperty("jsonrpc").GetString() != "2.0") throw new JsonException();
                if (root.TryGetProperty("method", out var method))
                {
                    if (root.TryGetProperty("id", out var serverId))
                    {
                        // ACP v1 permission callbacks are denied; no filesystem/terminal capability is advertised.
                        if (method.GetString() == "session/request_permission")
                            await SendAsync(new { jsonrpc = "2.0", id = serverId.Clone(), result = new { outcome = new { outcome = "cancelled" } } }, _lifetime.Token);
                        else
                            await SendAsync(new { jsonrpc = "2.0", id = serverId.Clone(), error = new { code = -32601, message = "Client operation unavailable." } }, _lifetime.Token);
                    }
                    else if (method.GetString() == "session/update" && Update is { } update)
                        await update(root.GetProperty("params").Clone());
                    continue;
                }
                if (!root.TryGetProperty("id", out var responseId) || !responseId.TryGetInt64(out var id) || !_pending.TryGetValue(id, out var pending)) continue;
                if (root.TryGetProperty("error", out var error))
                {
                    var authentication = error.TryGetProperty("code", out var code) && code.TryGetInt32(out var value) && value == -32000;
                    pending.TrySetException(new AcpProtocolException(authentication ? "acp_authentication_required" : "acp_request_failed",
                        authentication ? "Authenticate the isolated ACP profile with the official CLI first." : "The ACP agent rejected the request."));
                }
                else pending.TrySetResult(root.GetProperty("result").Clone());
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (AcpProtocolException exception) { failure = exception; }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        { failure = new AcpProtocolException("acp_invalid_message", "The ACP agent sent an invalid protocol message."); }
        catch (Exception) { }
        finally { foreach (var pending in _pending.Values) pending.TrySetException(failure); }
    }
    private async Task DrainStderrAsync()
    {
        var buffer = new char[2048];
        try { while (await _process.StandardError.ReadAsync(buffer.AsMemory(), _lifetime.Token) > 0) { } }
        catch (Exception) when (_lifetime.IsCancellationRequested) { }
    }
    private static async Task<string?> ReadLineAsync(StreamReader reader, CancellationToken token)
    {
        var line = new StringBuilder();
        var buffer = new char[1];
        while (await reader.ReadAsync(buffer.AsMemory(), token) != 0)
        {
            if (buffer[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length >= 1024 * 1024) throw new JsonException();
            line.Append(buffer[0]);
        }
        if (line.Length != 0) throw new JsonException();
        return null;
    }
    public async ValueTask DisposeAsync()
    {
        try
        {
            _lifetime.Cancel();
            try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
            { /* The process may have exited or the OS may reject part of the tree kill. */ }
            try { await Task.WhenAll(_reader, _stderr).WaitAsync(TimeSpan.FromSeconds(3)); } catch (Exception) { }
        }
        finally
        {
            _process.Dispose();
            _lifetime.Dispose();
        }
    }
}
