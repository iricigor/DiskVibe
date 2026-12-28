using System.IO;
using System.Text;
using DiskVibe.Core;
using Microsoft.Copilot;
using Microsoft.Copilot.Rpc;

namespace DiskVibe;

public sealed class CopilotAnalysis
{
    // Both the explicit automatic-summary option and manual review pass an immutable bounded payload.
    public async Task<string> AnalyzeAsync(AnalysisPayload approvedPayload, IProgress<string> progress, CancellationToken ct)
    {
        await using var client = CreateClient(out var workingDirectory);
        await StartAndCheckAuthAsync(client, ct);
        await using var session = await client.CreateSessionAsync(CreateReadOnlyOptions(workingDirectory), ct);
        // The CLI updates independently of DiskVibe, so verify the lockdown held before anything is sent.
        await session.Rpc.Tools.InitializeAndValidateAsync(ct);
        if ((await session.Rpc.Tools.GetCurrentMetadataAsync(ct)).Tools is not { Count: 0 })
            throw new InvalidOperationException("This Copilot CLI version offers tools that DiskVibe cannot verify are switched off, so nothing was sent. Update DiskVibe, then retry.");
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var buffer = new StringBuilder();
        using var subscription = session.On<SessionEvent>(evt =>
        {
            if (ct.IsCancellationRequested) return;
            switch (evt)
            {
                case AssistantMessageDeltaEvent delta:
                    buffer.Append(delta.Data.DeltaContent);
                    if (buffer.Length > 120_000)
                    {
                        done.TrySetException(new InvalidOperationException("Copilot response exceeded the safety limit. Cancelled; no files were changed."));
                        return;
                    }
                    progress.Report(buffer.ToString());
                    break;
                case AssistantMessageEvent message:
                    if (message.Data.Content.Length > 120_000)
                    {
                        done.TrySetException(new InvalidOperationException("Copilot response exceeded the safety limit. No files were changed."));
                        return;
                    }
                    buffer.Clear();
                    buffer.Append(message.Data.Content);
                    progress.Report(buffer.ToString());
                    break;
                case SessionErrorEvent error:
                    done.TrySetException(new InvalidOperationException(error.Data.Message));
                    break;
                case SessionIdleEvent:
                    if (buffer.Length == 0) done.TrySetException(new InvalidOperationException("Copilot returned no guidance. Check your subscription and network, then retry."));
                    else done.TrySetResult(buffer.ToString());
                    break;
            }
        });
        bool completed = false;
        try
        {
            await session.SendAsync(new MessageOptions { Prompt = approvedPayload.Prompt }, ct);
            var result = await done.Task.WaitAsync(ct);
            completed = true;
            return result;
        }
        finally
        {
            if (!completed)
            {
                // Stop the actual inference turn, not just the UI's wait for it.
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                try { await session.AbortAsync(stopTimeout.Token); }
                catch (OperationCanceledException ex) when (stopTimeout.IsCancellationRequested)
                {
                    throw new TimeoutException("Copilot did not acknowledge cancellation. Its local runtime is being closed. Already-sent data cannot be recalled.", ex);
                }
            }
        }
    }

    internal static async Task CheckAsync(CancellationToken ct)
    {
        await using var client = CreateClient(out _);
        await StartAndCheckAuthAsync(client, ct);
    }

    private static CopilotClient CreateClient(out string workingDirectory)
    {
        string cli = CopilotCli.Find() ?? throw new InvalidOperationException(CopilotCli.NotFoundMessage);
        workingDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DiskVibe", "runtime");
        Directory.CreateDirectory(workingDirectory);
        // No runtime ships with DiskVibe: it starts the user's installed, signed-in Copilot CLI over stdio.
        return new CopilotClient(new CopilotClientOptions
        {
            Mode = CopilotClientMode.Empty,
            ClientInfo = new() { ApplicationName = "DiskVibe" },
            GitHub = new() { UseLoggedInUser = true },
            Runtime = RuntimeConnection.ForSpawnedStdio(cli, environment: BuildEnvironment(), workingDirectory: workingDirectory,
                baseDirectory: Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".copilot"))
        });
    }

    private static async Task StartAndCheckAuthAsync(CopilotClient client, CancellationToken ct)
    {
        try { await client.StartAsync(ct); }
        catch (Exception ex) when (ex is not OperationCanceledException && ex.Message.Contains("protocol version", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"The installed GitHub Copilot CLI is not compatible with this DiskVibe version ({ex.Message.TrimEnd('.')}). " +
                "Update the Copilot CLI or DiskVibe, then retry. Nothing was sent.", ex);
        }
        var auth = await client.GetAuthStatusAsync(ct);
        if (!auth.IsAuthenticated)
            throw new InvalidOperationException("GitHub Copilot CLI is installed, but it is not signed in. Nothing was sent.");
    }

#pragma warning disable MCPSDK001 // Explicit opt-outs of experimental features are safety boundaries.
    internal static CreateSessionOptions CreateReadOnlyOptions(string workingDirectory) => new()
    {
        ClientName = "DiskVibe",
        ConfigDirectory = workingDirectory,
        WorkingDirectory = workingDirectory,
        EnableConfigDiscovery = false,
        ExtensionPaths = [],
        ExtensionSources = new() { Plugins = false, Project = false, Session = false, User = false },
        Extensions = new() { Enabled = false },
        Tools = new()
        {
            AvailableTools = [],
            Definitions = [],
            ImageGeneration = new() { Enabled = false },
            ManageScheduleEnabled = false,
            ProgrammaticToolCalling = new() { Enabled = false },
            Search = new() { Enabled = false }
        },
        Permissions = new()
        {
            OnRequest = (_, _) => Task.FromResult(PermissionDecision.Reject("DiskVibe never permits filesystem, shell, or network tools."))
        },
        Instructions = new() { Directories = [], OnDemandDiscovery = false, OrganizationText = "", SkipCustomInstructions = true },
        Skills = new() { Enabled = false, Directories = [], IncludedBuiltinSkills = [] },
        Agents = new() { Definitions = [], Directories = [], IncludedBuiltInAgents = [] },
        Hooks = new() { Directories = [], EnableHostHooks = false, EnableRepositoryHooks = false },
        Plugins = new() { Directories = [] },
        Mcp = new() { Servers = new Dictionary<string, McpServerConfig>(), EnableApps = false },
        Git = new() { EnableHostGitOperations = false, CoauthorEnabled = false },
        GitHub = new() { TelemetryEnabled = false },
        State = new() { EnableCrossSessionStore = false, InfiniteSessions = new() { Enabled = false }, Memory = new() { Enabled = false } },
        Events = new() { Streaming = true },
        SystemMessage = new SystemMessageConfig
        {
            Mode = SystemMessageMode.Replace,
            Content = AnalysisPayloadBuilder.SystemInstructions
        }
    };
#pragma warning restore MCPSDK001

    private static Dictionary<string, string> BuildEnvironment()
    {
        var environment = Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value ?? "", StringComparer.OrdinalIgnoreCase);
        environment["COPILOT_TELEMETRY_DISABLED"] = "true";
        return environment;
    }
}
