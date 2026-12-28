using System.IO;
using System.Net.Http;
using DiskVibe.Core;

namespace DiskVibe;

public partial class MainWindow
{
    private sealed record Insight(AnalysisPayload Payload, string Text, IReadOnlyList<string> Questions, string Status);
    private readonly Dictionary<(AnalysisKind Kind, FolderEntry? Folder), Insight> _insights = [];
    private readonly Dictionary<string, Insight> _comparisonInsights = [];
    private string? _conversationComparisonKey;
    private bool _analysisIsComparison;
    private int _answerRequest;
    private CancellationTokenSource? _insightCancellation;
    private bool _insightsEnabled;
    private FolderEntry? _explainedFolder;
    private string _answerScope = "";
    internal Task InsightsTask { get; private set; } = Task.CompletedTask;
    public bool CanCancelAnalysis => IsAnalyzing || _insightCancellation is not null;

    private (AnalysisKind Kind, FolderEntry? Folder) InsightKey =>
        (SelectedAnalysisType.Kind, SelectedAnalysisType.NeedsFolder ? FocusFolder : null);

    /// <summary>True when choosing a question sends its data at once: Auto-summary is on and has already shared this scan.</summary>
    private bool SharesWithoutReview => AutoSummarize && _insightsEnabled;

    private string ScopeOf(AnalysisPayload payload) => payload.IsStandaloneQuestion ? "General disk advice; no scan data shared"
        : payload is { Kind: AnalysisKind.SelectedFolder, Subject: { } path }
        ? FolderScope(payload.RestoreProfiles(path)) : DriveScope;
    private string DriveScope => _snapshot is { } scan ? $"About the whole drive: {scan.Volume.DisplayName}" : "";
    private static string ChangesScope(ScanComparison comparison) =>
        $"About the changes since {comparison.Baseline.CapturedAt.LocalDateTime:g}: {comparison.Current.Volume.DisplayName}";
    // The name comes first, because long paths are cut off at the end.
    private static string FolderScope(string path) => $"About the folder {Path.GetFileName(path)}: {path}";

    private void SelectAnalysis(AnalysisType type)
    {
        _answerRequest++;
        _analysisType = type;
        NotifyAnalysisType();
        ShowSelectedInsight();
    }

    private void NotifyAnalysisType()
    {
        foreach (var name in new[] { nameof(SelectedAnalysisType), nameof(AnalysisTypeDescription), nameof(AutoSummaryDescription),
            nameof(CanReview), nameof(ReviewHint), nameof(CanAskQuestion) }) Notify(name);
    }

    private void SelectFolderQuestion(FolderEntry folder)
    {
        _explainedFolder = folder;
        SelectAnalysis(AnalysisType.Get(AnalysisKind.SelectedFolder));
    }

    /// <summary>
    /// Shows the answer about a folder, or requests it when sharing needs no review.
    /// Returns false, without changing anything, when the message must be reviewed first.
    /// </summary>
    internal bool ShowFolderAnswer(FolderEntry folder)
    {
        var key = (AnalysisKind.SelectedFolder, (FolderEntry?)folder);
        if (!_insights.TryGetValue(key, out var insight) || insight.Status == CopilotUnavailable)
        {
            if (!SharesWithoutReview) return false;
            _insights.Remove(key);
        }
        SelectFolderQuestion(folder);
        return true;
    }

    private void ResetInsights()
    {
        _insightCancellation?.Cancel();
        _insights.Clear();
        _comparisonInsights.Clear();
        _conversationComparisonKey = null;
        _insightsEnabled = false;
        _explainedFolder = null;
        // The new scan starts with an answer about the whole drive, so its question must be the selected one.
        if (_analysisType.NeedsFolder)
        {
            _analysisType = AnalysisType.Get(AnalysisKind.LargestFolders);
            NotifyAnalysisType();
        }
        _conversation = "";
        _conversationPayload = null;
        _conversationIsComparison = false;
        FollowUps.Clear();
        Notify(nameof(CanAskQuestion));
        AnalysisText = Introduction;
        AnalysisCaption = "";
        AnswerScope = "";
        AnalysisStatus = "No summary sent yet.";
    }

    private void ShowSelectedInsight()
    {
        if (_snapshot is null) return;
        _conversation = "";
        _conversationPayload = null;
        _conversationIsComparison = false;
        _conversationComparisonKey = null;
        FollowUps.Clear();
        AnalysisCaption = SelectedAnalysisType.Name;
        AnswerScope = !SelectedAnalysisType.NeedsFolder ? DriveScope : FocusFolder is { } folder ? FolderScope(folder.Path) : "";
        if (_insights.TryGetValue(InsightKey, out var insight))
        {
            ShowInsight(insight);
            return;
        }
        (AnalysisText, AnalysisStatus) = SelectedAnalysisType.NeedsFolder && FocusFolder is null
            ? ("Select a folder in the table or open one in the map, then choose **Explain this folder** below the map.", "No folder is selected.")
            : SharesWithoutReview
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
        _conversationComparisonKey = null;
        AnalysisText = insight.Text;
        AnalysisCaption = insight.Payload.Type?.Name ?? "";
        AnswerScope = ScopeOf(insight.Payload);
        AnalysisStatus = insight.Status;
        FollowUps.Clear();
        foreach (var question in insight.Questions) FollowUps.Add(question);
        Notify(nameof(CanAskQuestion));
    }

    private void StartInsights()
    {
        if (!SharesWithoutReview || _snapshot is not { } snapshot || IsScanning
            || _conversationIsComparison || _conversationPayload is { IsStandaloneQuestion: true }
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
                if (InsightKey == key && !_conversationIsComparison && _conversationPayload is not { IsStandaloneQuestion: true }) ShowInsight(insight);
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
