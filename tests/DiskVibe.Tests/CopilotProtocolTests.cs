using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DiskVibe.Tests;

/// <summary>Drives CopilotAnalysis against a scripted stand-in for the Copilot CLI's headless stdio protocol.</summary>
public sealed class CopilotProtocolTests
{
    [Fact]
    public async Task ReadOnlySessionStreamsTheAnswerAndRefusesEverythingTheCliAsksFor()
    {
        var progress = new List<string>();
        await using var cli = new FakeCli();
        cli.Handle = async (method, parameters, reply) =>
        {
            switch (method)
            {
                case "session.send":
                    await reply(new JsonObject { ["messageId"] = "m1" });
                    await cli.SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "cli-1", ["method"] = "userInput.request", ["params"] = new JsonObject() });
                    await cli.EventAsync(cli.SessionId!, "permission.requested", new JsonObject
                    {
                        ["requestId"] = "p1", ["permissionRequest"] = new JsonObject { ["kind"] = "shell", ["fullCommandText"] = "del C:\\" }
                    });
                    break;
                case "session.permissions.handlePendingPermissionRequest":
                    await reply(new JsonObject { ["success"] = true });
                    await cli.EventAsync("another-session", "assistant.message_delta", new JsonObject { ["deltaContent"] = "ignored" });
                    await cli.EventAsync(cli.SessionId!, "assistant.message_delta", new JsonObject { ["deltaContent"] = "Hel" });
                    await cli.EventAsync(cli.SessionId!, "assistant.message_delta", new JsonObject { ["deltaContent"] = "lo" });
                    await cli.EventAsync(cli.SessionId!, "assistant.message", new JsonObject { ["content"] = "Hello" });
                    await cli.EventAsync(cli.SessionId!, "session.idle", new JsonObject());
                    break;
                default:
                    await reply(cli.DefaultResult(method));
                    break;
            }
        };

        string result = await cli.AnalyzeAsync("Summarize", new SyncProgress(progress.Add));

        Assert.Equal("Hello", result);
        Assert.Equal(["Hel", "Hello", "Hello"], progress);
        Assert.Equal(["connect", "auth.getStatus", "session.create", "session.options.update", "session.tools.initializeAndValidate",
            "session.tools.getCurrentMetadata", "session.send", "session.permissions.handlePendingPermissionRequest", "session.detach"], cli.Methods);
        var create = cli.Params["session.create"];
        Assert.Empty(create["tools"]!["availableTools"]!.AsArray());
        Assert.Empty(create["tools"]!["definitions"]!.AsArray());
        Assert.False(create["enableConfigDiscovery"]!.GetValue<bool>());
        Assert.Empty(create["mcp"]!["servers"]!.AsObject());
        Assert.False(create["extensions"]!["enabled"]!.GetValue<bool>());
        Assert.False(create["skills"]!["enabled"]!.GetValue<bool>());
        Assert.True(create["permissions"]!["request"]!.GetValue<bool>());
        Assert.Equal("replace", create["systemMessage"]!["mode"]!.GetValue<string>());
        Assert.True(cli.Params["session.options.update"]["instructions"]!["skipCustomInstructions"]!.GetValue<bool>());
        Assert.Equal("Summarize", cli.Params["session.send"]["prompt"]!.GetValue<string>());
        var decision = cli.Params["session.permissions.handlePendingPermissionRequest"];
        Assert.Equal("p1", decision["requestId"]!.GetValue<string>());
        Assert.Equal("reject", decision["result"]!["kind"]!.GetValue<string>());
        // The CLI's own request was refused rather than left waiting.
        Assert.Equal(-32601, cli.Responses["cli-1"]["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task NothingIsSentWhenTheCliStillOffersTools()
    {
        await using var cli = new FakeCli();
        cli.Handle = (method, _, reply) => reply(method == "session.tools.getCurrentMetadata"
            ? new JsonObject { ["tools"] = new JsonArray(new JsonObject { ["name"] = "powershell" }) }
            : cli.DefaultResult(method));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => cli.AnalyzeAsync("Summarize", new SyncProgress(_ => { })));

        Assert.Contains("offers tools", error.Message);
        Assert.DoesNotContain("session.send", cli.Methods);
        Assert.Contains("session.detach", cli.Methods);
    }

    [Fact]
    public async Task AnIncompatibleCliIsRejectedBeforeASessionExists()
    {
        await using var cli = new FakeCli();
        cli.Handle = (method, _, reply) => reply(method == "connect" ? new JsonObject { ["protocolVersion"] = 5 } : cli.DefaultResult(method));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => cli.AnalyzeAsync("Summarize", new SyncProgress(_ => { })));

        Assert.Contains("not compatible", error.Message);
        Assert.Equal(["connect"], cli.Methods);
    }

    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }

    private sealed class FakeCli : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _toClient = new(PipeDirection.Out);
        private readonly AnonymousPipeServerStream _fromClient = new(PipeDirection.In);
        private readonly CopilotConnection _connection;
        private readonly Task _server;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public Func<string, JsonObject, Func<JsonObject, Task>, Task> Handle { get; set; } = (_, _, _) => Task.CompletedTask;
        public List<string> Methods { get; } = [];
        public Dictionary<string, JsonObject> Params { get; } = [];
        public Dictionary<string, JsonObject> Responses { get; } = [];
        public string? SessionId { get; private set; }

        public FakeCli()
        {
            _connection = new CopilotConnection(
                new AnonymousPipeClientStream(PipeDirection.In, _toClient.ClientSafePipeHandle),
                new AnonymousPipeClientStream(PipeDirection.Out, _fromClient.ClientSafePipeHandle));
            _server = Task.Run(ServeAsync);
        }

        public Task<string> AnalyzeAsync(string prompt, IProgress<string> progress) =>
            CopilotAnalysis.RunAsync(_connection, Path.GetTempPath(), prompt, progress, new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token);

        public JsonObject DefaultResult(string method) => method switch
        {
            "connect" => new JsonObject { ["ok"] = true, ["protocolVersion"] = 4 },
            "auth.getStatus" => new JsonObject { ["isAuthenticated"] = true },
            "session.create" => new JsonObject { ["sessionId"] = SessionId },
            "session.tools.getCurrentMetadata" => new JsonObject { ["tools"] = new JsonArray() },
            _ => new JsonObject { ["success"] = true }
        };

        public Task EventAsync(string sessionId, string type, JsonObject data) => SendAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "session.event",
            ["params"] = new JsonObject { ["sessionId"] = sessionId, ["event"] = new JsonObject { ["type"] = type, ["data"] = data } }
        });

        public async Task SendAsync(JsonObject message)
        {
            byte[] body = Encoding.UTF8.GetBytes(message.ToJsonString());
            await _writeLock.WaitAsync();
            try
            {
                await _toClient.WriteAsync(Encoding.ASCII.GetBytes($"Content-Length: {body.Length}\r\n\r\n"));
                await _toClient.WriteAsync(body);
                await _toClient.FlushAsync();
            }
            finally { _writeLock.Release(); }
        }

        private async Task ServeAsync()
        {
            try
            {
                while (await ReadAsync() is { } message)
                {
                    if (message["method"]?.GetValue<string>() is not { } method)
                    {
                        Responses[message["id"]!.ToString()] = message;
                        continue;
                    }
                    var parameters = message["params"] as JsonObject ?? [];
                    lock (Methods) Methods.Add(method);
                    Params[method] = parameters;
                    if (method == "session.create") SessionId = parameters["sessionId"]!.GetValue<string>();
                    var id = message["id"]!.DeepClone();
                    await Handle(method, parameters, result => SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result }));
                }
            }
            finally { _toClient.Dispose(); }
        }

        private async Task<JsonObject?> ReadAsync()
        {
            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await _fromClient.ReadAsync(one) == 0) return null;
                header.Append((char)one[0]);
            }
            int length = int.Parse(header.ToString().Split(':')[1].Trim());
            var body = new byte[length];
            await _fromClient.ReadExactlyAsync(body);
            return JsonNode.Parse(body)!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            await _connection.DisposeAsync();
            await _server.WaitAsync(TimeSpan.FromSeconds(10));
            _fromClient.Dispose();
            _writeLock.Dispose();
        }
    }
}
