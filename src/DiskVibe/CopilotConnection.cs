using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiskVibe;

/// <summary>A JSON-RPC error returned by the Copilot CLI.</summary>
public sealed class CopilotRpcException(string method, int code, string message) : Exception($"Copilot CLI rejected {method}: {message}")
{
    public string Method { get; } = method;
    public int Code { get; } = code;
}

/// <summary>
/// Minimal JSON-RPC 2.0 client for the Copilot CLI's headless stdio protocol (LSP-style Content-Length frames).
/// The CLI's own requests to DiskVibe are always refused: DiskVibe offers it no tools, prompts or callbacks.
/// </summary>
internal sealed class CopilotConnection : IAsyncDisposable
{
    internal const int MethodNotFound = -32601;
    private const int MaxHeaderBytes = 8 * 1024;
    private const int MaxFrameBytes = 64 * 1024 * 1024;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly Process? _process;
    private readonly StringBuilder _stderr = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly Dictionary<long, (string Method, TaskCompletionSource<JsonElement> Response)> _pending = [];
    private readonly TaskCompletionSource<Exception> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _reader;
    private long _nextId;
    private int _disposed;

    /// <summary>Raised on the reader thread for each server notification; the element is only valid during the call.</summary>
    public event Action<string, JsonElement>? NotificationReceived;

    /// <summary>Completes with the reason once the CLI stops responding (exit, broken pipe or invalid data).</summary>
    public Task<Exception> Closed => _closed.Task;

    internal CopilotConnection(Stream input, Stream output, Process? process = null)
    {
        _input = new BufferedStream(input, 64 * 1024);
        _output = output;
        _process = process;
        _reader = Task.Run(ReadLoopAsync);
    }

    /// <summary>Starts the CLI as a headless stdio server, as Microsoft.Copilot.SDK did for DiskVibe.</summary>
    public static CopilotConnection Start(string cli, IReadOnlyDictionary<string, string> environment, string workingDirectory, string copilotHome)
    {
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = workingDirectory,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string argument in new[] { "--headless", "--no-auto-update", "--stdio" }) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var (key, value) in environment) start.Environment[key] = value;
        start.Environment.Remove("NODE_DEBUG");
        start.Environment["COPILOT_HOME"] = copilotHome;
        // No OS keychain access: the CLI uses the sign-in it already has.
        start.Environment["COPILOT_DISABLE_KEYTAR"] = "1";
        var process = Process.Start(start) ?? throw new InvalidOperationException("GitHub Copilot CLI could not be started. Nothing was sent.");
        var connection = new CopilotConnection(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, process);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (connection._stderr)
            {
                connection._stderr.AppendLine(e.Data);
                if (connection._stderr.Length > 4096) connection._stderr.Remove(0, connection._stderr.Length - 4096);
            }
        };
        process.BeginErrorReadLine();
        return connection;
    }

    public async Task<JsonElement> InvokeAsync(string method, JsonObject? parameters, CancellationToken ct)
    {
        long id = Interlocked.Increment(ref _nextId);
        var response = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_pending)
        {
            if (_closed.Task.IsCompleted) throw Disconnected(_closed.Task.Result);
            _pending[id] = (method, response);
        }
        try
        {
            var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
            if (parameters is not null) message["params"] = parameters;
            await WriteAsync(message, ct);
            var result = await response.Task.WaitAsync(ct);
            return result;
        }
        finally
        {
            lock (_pending) _pending.Remove(id);
        }
    }

    private async Task WriteAsync(JsonObject message, CancellationToken ct)
    {
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(message);
        byte[] header = Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n");
        await _writeLock.WaitAsync(ct);
        try
        {
            await _output.WriteAsync(header, ct);
            await _output.WriteAsync(body, ct);
            await _output.FlushAsync(ct);
        }
        finally { _writeLock.Release(); }
    }

    private async Task ReadLoopAsync()
    {
        Exception reason;
        try
        {
            while (await ReadFrameAsync() is { } frame)
            {
                using var document = JsonDocument.Parse(frame);
                await DispatchAsync(document.RootElement);
            }
            reason = new IOException("GitHub Copilot CLI closed the connection." + StderrSuffix());
        }
        catch (Exception ex)
        {
            // Any failure, including malformed data, ends the session rather than leaving requests waiting.
            reason = ex is IOException io ? new IOException(io.Message + StderrSuffix(), io) : new IOException("GitHub Copilot CLI connection failed: " + ex.Message, ex);
        }
        _closed.TrySetResult(reason);
        lock (_pending)
        {
            foreach (var pending in _pending.Values) pending.Response.TrySetException(Disconnected(reason));
        }
    }

    private async Task DispatchAsync(JsonElement message)
    {
        bool hasId = message.TryGetProperty("id", out var id) && id.ValueKind is JsonValueKind.Number or JsonValueKind.String;
        if (message.TryGetProperty("method", out var methodElement) && methodElement.GetString() is { } method)
        {
            if (!hasId)
            {
                var parameters = message.TryGetProperty("params", out var p) ? p : default;
                NotificationReceived?.Invoke(method, parameters);
                return;
            }
            // DiskVibe registers no client-side handlers, so every server request is refused.
            var refusal = new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()),
                ["error"] = new JsonObject { ["code"] = MethodNotFound, ["message"] = $"DiskVibe does not handle {method}." }
            };
            try { await WriteAsync(refusal, CancellationToken.None); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
            return;
        }
        if (!hasId || id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out long requestId)) return;
        (string Method, TaskCompletionSource<JsonElement> Response) pending;
        lock (_pending)
        {
            if (!_pending.TryGetValue(requestId, out pending)) return;
        }
        if (message.TryGetProperty("error", out var error))
        {
            int code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out int value) ? value : 0;
            string text = error.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";
            pending.Response.TrySetException(new CopilotRpcException(pending.Method, code, text));
        }
        else pending.Response.TrySetResult(message.TryGetProperty("result", out var result) ? result.Clone() : default);
    }

    private async Task<byte[]?> ReadFrameAsync()
    {
        var header = new List<byte>(64);
        var one = new byte[1];
        while (true)
        {
            int read = await _input.ReadAsync(one);
            if (read == 0)
            {
                if (header.Count == 0) return null;
                throw new IOException("GitHub Copilot CLI closed the connection mid-message.");
            }
            header.Add(one[0]);
            if (header.Count > MaxHeaderBytes) throw new InvalidDataException("JSON-RPC header is too long.");
            int n = header.Count;
            if (n >= 4 && header[n - 4] == '\r' && header[n - 3] == '\n' && header[n - 2] == '\r' && header[n - 1] == '\n') break;
        }
        int? length = null;
        foreach (string line in Encoding.ASCII.GetString([.. header]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            if (length is not null || !int.TryParse(line[(colon + 1)..].Trim(), out int value) || value < 0 || value > MaxFrameBytes)
                throw new InvalidDataException("JSON-RPC frame has a missing, duplicate, or invalid Content-Length header.");
            length = value;
        }
        if (length is not { } size) throw new InvalidDataException("JSON-RPC frame is missing the Content-Length header.");
        var body = new byte[size];
        await _input.ReadExactlyAsync(body);
        return body;
    }

    private string StderrSuffix()
    {
        string text;
        lock (_stderr) text = _stderr.ToString().Trim();
        string exit = _process is { HasExited: true } ? $" Exit code {_process.ExitCode}." : "";
        return exit + (text.Length > 0 ? " " + text : "");
    }

    private static IOException Disconnected(Exception reason) => new(reason.Message, reason);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_process is not null && !_closed.Task.IsCompleted)
        {
            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await InvokeAsync("runtime.shutdown", null, shutdown.Token); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or CopilotRpcException or ObjectDisposedException) { }
        }
        try { _output.Dispose(); } catch (IOException) { }
        if (_process is not null)
        {
            try
            {
                using var exit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _process.WaitForExitAsync(exit.Token);
            }
            catch (OperationCanceledException)
            {
                try { _process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
            _process.Dispose();
        }
        _input.Dispose();
        try { await _reader; } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        _writeLock.Dispose();
    }
}
