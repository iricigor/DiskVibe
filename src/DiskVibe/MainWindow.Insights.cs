using System.IO;
using System.Net.Http;
using DiskVibe.Core;

namespace DiskVibe;

public partial class MainWindow
{
    private sealed record Insight(AnalysisPayload Payload, string Text, IReadOnlyList<string> Questions, string Status);
    private readonly Dictionary<(AnalysisKind Kind, FolderEntry? Folder), Insight> _insights = [];
    private CancellationTokenSource? _insightCancellation;
    private bool _insightsEnabled;
    internal Task InsightsTask { get; private set; } = Task.CompletedTask;
    public bool CanCancelAnalysis => IsAnalyzing || _insightCancellation is not null;

    private (AnalysisKind Kind, FolderEntry? Folder) InsightKey =>
        (SelectedAnalysisType.Kind, SelectedAnalysisType.NeedsFolder ? FocusFolder : null);

    private void ResetInsights()
    {
        _insightCancellation?.Cancel();
        _insights.Clear();
        _insightsEnabled = false;
        _conversation = "";
        _conversationPayload = null;
        _conversationIsComparison = false;
        FollowUps.Clear();
        Notify(nameof(CanAskQuestion));
        AnalysisText = Introduction;
        AnalysisCaption = "";
        AnalysisStatus = "No summary sent yet.";
    }

    private void ShowSelectedInsight()
    {
        if (_snapshot is null) return;
        _conversation = "";
        _conversationPayload = null;
        _conversationIsComparison = false;
        FollowUps.Clear();
        AnalysisCaption = SelectedAnalysisType.Name;
        if (_insights.TryGetValue(InsightKey, out var insight))
        {
            ShowInsight(insight);
            return;
        }
        (AnalysisText, AnalysisStatus) = SelectedAnalysisType.NeedsFolder && FocusFolder is null
            ? ("Open a folder below the scan root in the space map or folder table first.", "No folder is open.")
            : AutoSummarize && _insightsEnabled
                ? ("", "Copilot is preparing this answer...")
                : ("Nothing has been sent for this question yet. Use **Review & summarize** to preview the message and get an answer.",
                    "No summary sent yet.");
        Notify(nameof(CanAskQuestion));
        StartInsights();
    }

    private void ShowInsight(Insight insight)
    {
        _conversation = insight.Text;
        _conversationPayload = insight.Payload;
        _conversationIsComparison = false;
        AnalysisText = insight.Text;
        AnalysisCaption = insight.Payload.RestoreProfiles(insight.Payload.Title);
        AnalysisStatus = insight.Status;
        FollowUps.Clear();
        foreach (var question in insight.Questions) FollowUps.Add(question);
        Notify(nameof(CanAskQuestion));
    }

    private void StartInsights()
    {
        if (!AutoSummarize || !_insightsEnabled || _snapshot is not { } snapshot || IsScanning
            || IsAnalyzing || _insightCancellation is not null || _lifetime.IsCancellationRequested) return;
        InsightsTask = FetchInsightsAsync(snapshot);
    }

    private async Task FetchInsightsAsync(ScanSnapshot snapshot)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _insightCancellation = cts;
        Notify(nameof(CanCancelAnalysis));
        Notify(nameof(ScanHint));
        try
        {
            while (AutoSummarize && ReferenceEquals(_snapshot, snapshot))
            {
                var key = InsightKey;
                if (_insights.ContainsKey(key) || (key.Kind == AnalysisKind.SelectedFolder && key.Folder is null))
                {
                    var next = AnalysisTypes.FirstOrDefault(t => !t.NeedsFolder && !_insights.ContainsKey((t.Kind, null)));
                    if (next is null) break;
                    key = (next.Kind, null);
                }
                using var request = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                request.CancelAfter(TimeSpan.FromMinutes(3));
                var payload = await Task.Run(() => AnalysisPayloadBuilder.Build(snapshot, key.Kind,
                    maskProfiles: true, folder: key.Folder), request.Token);
                cts.Token.ThrowIfCancellationRequested();
                if (!AutoSummarize || !ReferenceEquals(_snapshot, snapshot)) return;
                Insight insight;
                try
                {
                    var (body, questions) = CopilotResponse.SplitFollowUps(
                        payload.RestoreProfiles(await _analyze(payload, new Progress<string>(), request.Token)));
                    request.Token.ThrowIfCancellationRequested();
                    insight = new(payload, body, questions, $"AI-generated; verify before cleaning. {payload.RestoreProfiles(payload.Basis)}");
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw; }
                catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException
                    or HttpRequestException or TimeoutException or System.ComponentModel.Win32Exception
                    or Microsoft.Copilot.RemoteRpcException or UnauthorizedAccessException
                    or System.Text.Json.JsonException or AggregateException)
                {
                    insight = new(payload, $"## Answer unavailable\n\n{ex.Message}\n\nUse **Review & summarize** to preview a fresh message and retry.",
                        [], CopilotUnavailable);
                }
                cts.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(_snapshot, snapshot)) return;
                _insights[key] = insight;
                // Background completions never switch the selected answer or its follow-up context.
                if (InsightKey == key && !_conversationIsComparison) ShowInsight(insight);
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        finally
        {
            _insightCancellation = null;
            Notify(nameof(CanCancelAnalysis));
            Notify(nameof(ScanHint));
        }
    }
}
