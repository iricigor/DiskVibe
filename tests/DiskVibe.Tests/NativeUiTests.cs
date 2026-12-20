using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Threading;
using DiskVibe.Core;
using Microsoft.Copilot.Rpc;

namespace DiskVibe.Tests;

public sealed class NativeUiTests
{
    [Fact]
    public async Task ConsentRequiresConfirmationPreservesExactPreviewAndNativeViewsRender()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DiskVibe-ui-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(directory, "Users", "private-name", "Cache"));
            for (int i = 0; i < 105; i++)
                Directory.CreateDirectory(Path.Combine(directory, "Users", "private-name", "Cache", $"folder-{i}"));
            await File.WriteAllBytesAsync(Path.Combine(directory, "Users", "private-name", "Cache", "data.bin"), new byte[128]);
            var snapshot = await new DiskScanner().ScanAsync(
                new(Path.GetPathRoot(directory)!, "UI test", "NTFS", 1_000_000, 500_000),
                directory, false, null, CancellationToken.None);
            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var app = new App();
                    app.InitializeComponent();
                    app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    const string summary = """
                        ## Main space consumers

                        **Build artifacts** occupy the most space. Review `C:\Users\<user-1>\Cache`.

                        - Check the owning application first.
                        - Nested folder totals are already included in their parents.

                        ## Verify before cleaning

                        Confirm that files are no longer needed.

                        ## Follow-up questions

                        - What is stored in `Cache`?
                        - How can I safely clean up build artifacts?
                        - Which folders should I review first?
                        """;
                    var sent = new List<AnalysisPayload>();
                    bool waitForCancellation = false;
                    var analysisEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var main = new MainWindow(async (payload, progress, ct) =>
                    {
                        sent.Add(payload);
                        progress.Report(summary);
                        analysisEntered.TrySetResult();
                        if (waitForCancellation) await Task.Delay(Timeout.Infinite, ct);
                        return summary;
                    }, refreshDrives: false);
                    main.Measure(new Size(1400, 960));
                    main.Arrange(new Rect(0, 0, 1400, 960));
                    Assert.False(main.CanAnalyze);
                    Assert.Empty(main.Rows);
                    Assert.Equal("#FF0E131B", main.Background.ToString());
                    string otherRoot = snapshot.Volume.Root.StartsWith("Q", StringComparison.OrdinalIgnoreCase) ? @"P:\" : @"Q:\";
                    var refs = new VolumeInfo(otherRoot, "ReFS", "ReFS", 1000, 145);
                    main.SelectedDrive = refs;
                    bool elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
                    main.FastMode = true;
                    Assert.False(main.FastMode);
                    Assert.Equal(elevated, main.CanChooseFastMode);
                    Assert.Contains("Standard", main.FastModeReadiness);
                    main.SelectedDrive = new(@"C:\", "Mapped network drive", "NTFS", 1000, 500) { IsLocal = false };
                    Assert.False(main.CanUseFastMode);
                    main.Drives.Add(snapshot.Volume);
                    main.Drives.Add(refs);
                    main.SelectedDrive = snapshot.Volume;
                    Assert.Equal(2, main.DriveView.Groups!.Count);
                    Assert.True(main.ShowDrives);
                    Assert.True(refs.IsLowSpace);
                    Assert.Equal("14% free", refs.FreePercentText);
                    Assert.False(snapshot.Volume.IsLowSpace);
                    // The administrator bar appears only when fast scanning is possible but not yet available.
                    Assert.Equal(!elevated, main.ShowAdminBanner);
                    VerifyDriveIcons(main);
                    VerifyScanAccessDialog(app);

                    var cancelled = new ConsentWindow(snapshot);
                    Assert.Null(cancelled.ApprovedPayload);
                    cancelled.ContentRendered += (_, _) => cancelled.DialogResult = false;
                    Assert.False(cancelled.ShowDialog());
                    Assert.Null(cancelled.ApprovedPayload);

                    var confirmed = new ConsentWindow(snapshot);
                    confirmed.ContentRendered += (_, _) =>
                    {
                        var mask = (CheckBox)confirmed.FindName("MaskProfiles");
                        var root = (CheckBox)confirmed.FindName("IncludeRoot");
                        var preview = (TextBox)confirmed.FindName("Preview");
                        Assert.DoesNotContain("private-name", preview.Text);
                        mask.IsChecked = false;
                        Assert.Contains("private-name", preview.Text);
                        mask.IsChecked = true;
                        root.IsChecked = true;
                        string approvedText = preview.Text;
                        var button = FindButton((DependencyObject)confirmed.Content, "Confirm & analyze");
                        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        Assert.Equal(approvedText, confirmed.ApprovedPayload!.Prompt);
                        Assert.DoesNotContain("private-name", confirmed.ApprovedPayload.Prompt);
                        Assert.True(confirmed.ApprovedPayload.Masked);
                    };
                    Assert.True(confirmed.ShowDialog());
                    Assert.NotNull(confirmed.ApprovedPayload);

                    // Other analysis types preview their own message; only Largest folders can include the scan root.
                    var users = snapshot.Folders.Single(f => f.Parent == snapshot.Root);
                    var focused = new ConsentWindow(snapshot, AnalysisKind.SelectedFolder, users);
                    focused.ContentRendered += (_, _) =>
                    {
                        Assert.Equal(Visibility.Collapsed, ((CheckBox)focused.FindName("IncludeRoot")).Visibility);
                        Assert.Contains("Selected folder", ((TextBlock)focused.FindName("AnalysisLabel")).Text);
                        var preview = ((TextBox)focused.FindName("Preview")).Text;
                        Assert.StartsWith(AnalysisPayloadBuilder.SelectedFolderInstructions, preview);
                        Assert.DoesNotContain("private-name", preview);
                        FindButton((DependencyObject)focused.Content, "Confirm & analyze").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    };
                    Assert.True(focused.ShowDialog());
                    Assert.Equal(AnalysisKind.SelectedFolder, focused.ApprovedPayload!.Kind);

                    main.PresentSnapshot(snapshot, snapshot.Folders.Where(f => f.Parent is not null)
                        .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray()));
                    Assert.Equal(128, Assert.Single(main.Rows).RecursiveBytes);
                    Assert.Equal(0, Assert.Single(main.Rows).DirectBytes);
                    var usersTile = Assert.Single(((SpaceMap)main.FindName("Map")).Tiles);
                    Assert.Equal("private-name", Assert.Single(usersTile.Children).Folder!.Name);
                    Assert.True(main.CanViewResults);
                    main.SelectedDrive = refs;
                    Assert.True(main.HasSnapshot);
                    Assert.False(main.CanViewResults);
                    main.SelectedDrive = snapshot.Volume;
                    // Opening an already scanned drive shows its results instead of rescanning.
                    main.OpenDrive(snapshot.Volume);
                    Assert.False(main.ShowDrives);
                    Assert.Equal(snapshot.Volume.DisplayName, main.ResultsTitle);
                    main.Navigate(Assert.Single(main.Rows).Folder);
                    Assert.True(main.CanGoUp);
                    Assert.Equal("private-name", Assert.Single(main.Rows).Name);
                    main.Search = "no matching folder";
                    Assert.Empty(main.Rows);
                    main.Search = "";
                    Assert.Single(main.Rows);
                    main.Navigate(snapshot.Root);
                    main.UpdateLayout();
                    var windowImage = new RenderTargetBitmap(1400, 960, 96, 96, PixelFormats.Pbgra32);
                    windowImage.Render(main);

                    VerifyReadableInertMarkdown();
                    RunWithDispatcher(async () =>
                    {
                        var completed = snapshot with { ErrorCount = 1 };
                        main.PresentSnapshot(completed, snapshot.Folders.Where(f => f.Parent is not null)
                            .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray()));
                        Assert.Contains("incomplete", main.ScanNotice);
                        main.AutoSummarize = false;
                        await main.SummarizeCompletedScanAsync(completed, true);
                        Assert.Empty(sent);
                        main.AutoSummarize = true;
                        await main.SummarizeCompletedScanAsync(completed, false);
                        await main.SummarizeCompletedScanAsync(snapshot, true);
                        Assert.Empty(sent);

                        await main.SummarizeCompletedScanAsync(completed, true);
                        var payload = Assert.Single(sent);
                        Assert.Equal(100, payload.FolderCount);
                        Assert.True(payload.Masked);
                        Assert.DoesNotContain("private-name", payload.Prompt);
                        using var json = JsonDocument.Parse(payload.SnapshotJson);
                        Assert.False(json.RootElement.GetProperty("rootIncluded").GetBoolean());
                        var (body, suggestions) = CopilotResponse.SplitFollowUps(summary);
                        Assert.Equal(body, main.AnalysisText);
                        Assert.Equal(suggestions, main.FollowUps);
                        Assert.Equal(3, main.FollowUps.Count);
                        Assert.True(main.ShowFollowUps);
                        Assert.Contains("incomplete", main.ScanNotice);
                        Assert.False(main.IsAnalyzing);
                        Assert.Contains("top 100", main.AnalysisStatus);
                        Assert.Equal("Largest folders", main.AnalysisCaption);
                        var view = (MarkdownView)main.FindName("SummaryView");
                        Assert.DoesNotContain("##", new TextRange(view.Document.ContentStart, view.Document.ContentEnd).Text);
                        Assert.DoesNotContain("Follow-up questions", new TextRange(view.Document.ContentStart, view.Document.ContentEnd).Text);
                        Assert.Contains(view.Document.Blocks.OfType<Paragraph>(), p => p.FontSize == 15.5);
                        VerifyThemeSwitch(main, completed, view);
                        Assert.Equal("#FF111822", ((Border)main.FindName("AiResponseCard")).Background.ToString());
                        Assert.Contains(VisualDescendants(main).OfType<TextBlock>(), text => text.Text == "\u2726  AI response");
                        Assert.Contains(VisualDescendants(main).OfType<TextBlock>(), text => text.Text == "Continue with a follow-up");
                        VerifyInsightsLayout(main);

                        // A follow-up resends exactly the snapshot already shared, plus the question and earlier answer.
                        string question = main.FollowUps[1];
                        await main.AskFollowUpAsync(question);
                        Assert.Equal(2, sent.Count);
                        Assert.Equal(sent[0].SnapshotJson, sent[1].SnapshotJson);
                        Assert.Contains(question, sent[1].Prompt);
                        Assert.Contains("EARLIER ANSWER", sent[1].Prompt);
                        Assert.StartsWith(body, main.AnalysisText);
                        Assert.Contains($"**You asked:** {question}", main.AnalysisText);
                        Assert.Equal(3, main.FollowUps.Count);

                        await main.SummarizeCompletedScanAsync(completed, true);
                        Assert.Equal(2, sent.Count);
                        var optedOut = completed with { CapturedAt = completed.CapturedAt.AddSeconds(2) };
                        main.PresentSnapshot(optedOut, snapshot.Folders.Where(f => f.Parent is not null)
                            .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray()));
                        var preparing = main.SummarizeCompletedScanAsync(optedOut, true);
                        // The analysis slot is claimed before the payload is built, so a manual review cannot run concurrently.
                        Assert.True(main.IsAnalyzing);
                        Assert.False(main.CanAnalyze);
                        main.AutoSummarize = false;
                        await preparing;
                        Assert.Equal(2, sent.Count);
                        Assert.False(main.IsAnalyzing);
                        Assert.Contains("Nothing was sent", main.AnalysisStatus);
                        main.AutoSummarize = true;
                        waitForCancellation = true;
                        analysisEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var next = completed with { CapturedAt = completed.CapturedAt.AddSeconds(1) };
                        main.PresentSnapshot(next, snapshot.Folders.Where(f => f.Parent is not null)
                            .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray()));
                        var running = main.SummarizeCompletedScanAsync(next, true);
                        await analysisEntered.Task;
                        Assert.True(main.IsAnalyzing);
                        FindButton(main, "Cancel").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await running;
                        Assert.Equal(3, sent.Count);
                        Assert.False(main.IsAnalyzing);
                        Assert.Contains("incomplete", main.AnalysisStatus);

                        // Automatic summaries follow the selected whole-scan analysis type, which is shown with the result.
                        waitForCancellation = false;
                        Dictionary<FolderEntry, FolderEntry[]> Children() => snapshot.Folders.Where(f => f.Parent is not null)
                            .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray());
                        var picker = (ListBox)main.FindName("AnalysisTypePicker");
                        Assert.Equal(AnalysisType.Available, picker.Items.Cast<AnalysisType>());
                        Assert.Equal(AnalysisKind.LargestFolders, ((AnalysisType)picker.SelectedItem).Kind);
                        Assert.Contains("file types", main.UnavailableAnalysisTypes);
                        main.SelectedAnalysisType = AnalysisType.Get(AnalysisKind.FileTypes);
                        Assert.Equal(AnalysisKind.LargestFolders, main.SelectedAnalysisType.Kind);
                        picker.SelectedItem = AnalysisType.Get(AnalysisKind.CleanupOpportunities);
                        Assert.Equal(AnalysisKind.CleanupOpportunities, main.SelectedAnalysisType.Kind);
                        Assert.Contains("well-known", main.AutoSummaryDescription);
                        var switched = completed with { CapturedAt = completed.CapturedAt.AddSeconds(3) };
                        main.PresentSnapshot(switched, Children());
                        var switching = main.SummarizeCompletedScanAsync(switched, true);
                        // Picking another type while the payload is prepared changes what was disclosed, so nothing is sent.
                        main.SelectedAnalysisType = AnalysisType.Get(AnalysisKind.SpaceDistribution);
                        await switching;
                        Assert.Equal(3, sent.Count);
                        Assert.Contains("Nothing was sent", main.AnalysisStatus);
                        main.SelectedAnalysisType = AnalysisType.Get(AnalysisKind.CleanupOpportunities);
                        var cleanupScan = completed with { CapturedAt = completed.CapturedAt.AddSeconds(4) };
                        main.PresentSnapshot(cleanupScan, Children());
                        await main.SummarizeCompletedScanAsync(cleanupScan, true);
                        Assert.Equal(AnalysisKind.CleanupOpportunities, sent[3].Kind);
                        Assert.Equal(1, sent[3].FolderCount);
                        Assert.DoesNotContain("private-name", sent[3].Prompt);
                        Assert.Equal("Cleanup opportunities", main.AnalysisCaption);
                        Assert.Contains("matched by name and location", main.AnalysisStatus);

                        // Selected folder needs a folder below the scan root, so automatic summaries fall back to Largest folders.
                        main.SelectedAnalysisType = AnalysisType.Get(AnalysisKind.SelectedFolder);
                        Assert.False(main.CanReview);
                        Assert.Contains("Open a folder", main.ReviewHint);
                        main.Navigate(Assert.Single(main.Rows).Folder);
                        Assert.True(main.CanReview);
                        Assert.Contains(main.FocusFolder!.Path, main.AnalysisTypeDescription);
                        Assert.Contains("Selected folder runs only from Review", main.AutoSummaryDescription);
                        var fallback = completed with { CapturedAt = completed.CapturedAt.AddSeconds(5) };
                        main.PresentSnapshot(fallback, Children());
                        await main.SummarizeCompletedScanAsync(fallback, true);
                        Assert.Equal(AnalysisKind.LargestFolders, sent[4].Kind);
                        Assert.Equal("Largest folders", main.AnalysisCaption);
                        main.SelectedAnalysisType = AnalysisType.Get(AnalysisKind.LargestFolders);
                    });

                    Assert.Equal(5, sent.Count);

                    var map = new SpaceMap();
                    var large = new FolderEntry(Path.Combine(directory, "Large"), snapshot.Root);
                    var small = new FolderEntry(Path.Combine(directory, "Small"), snapshot.Root);
                    map.SetTiles([
                        new("Main", 80, Brushes.Aquamarine, snapshot.Root)
                        {
                            Children = [new("Large", 60, Brushes.Teal, large), new("Small", 20, Brushes.SeaGreen, small)]
                        },
                        new("Other", 20, Brushes.CornflowerBlue, null),
                        new("Empty", 0, Brushes.Gray, null)
                    ]);
                    map.Measure(new Size(700, 300));
                    map.Arrange(new Rect(0, 0, 700, 300));
                    // Inspect the recorded drawing rather than rasterized pixels, which are blank while the desktop is locked.
                    var drawing = VisualTreeHelper.GetDrawing(map);
                    Assert.NotNull(drawing);
                    Assert.InRange(drawing.Bounds.Width, 690, 700);
                    Assert.InRange(drawing.Bounds.Height, 290, 300);
                    Assert.Same(large, map.FolderAt(new Point(100, 150)));
                    Assert.Same(small, map.FolderAt(new Point(480, 150)));
                    Assert.Same(snapshot.Root, map.FolderAt(new Point(100, 10)));
                    Assert.Null(map.FolderAt(new Point(650, 150)));
                    var last = snapshot with { CapturedAt = snapshot.CapturedAt.AddMinutes(1) };
                    main.PresentSnapshot(last, snapshot.Folders.Where(f => f.Parent is not null)
                        .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray()));
                    Assert.True(main.CanAnalyze);
                    main.Close();
                    RunWithDispatcher(() => main.SummarizeCompletedScanAsync(last, true));
                    Assert.Equal(5, sent.Count);
                    app.Shutdown();
                    finished.TrySetResult();
                }
                catch (Exception ex) { finished.TrySetException(ex); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void VerifyReadableInertMarkdown()
    {
        var document = MarkdownView.CreateDocument("""
            # Heading

            **Important** and *readable* with `C:\folder\path`.

            - First item
            - Second item

            | Folder | Size |
            | --- | --- |
            | Cache | 2 GiB |

            [label](https://example.invalid/action) ![image alt](file:///C:/private.png)

            <script>never execute this</script>

            ```
            plain code
            ```

            Streaming **partial
            """);
        var plain = new TextRange(document.ContentStart, document.ContentEnd).Text;
        Assert.Contains("Heading", plain);
        Assert.DoesNotContain("# Heading", plain);
        Assert.DoesNotContain("**Important**", plain);
        Assert.Contains("image alt", plain);
        Assert.Contains(document.Blocks.OfType<Paragraph>(), p => p.FontSize == 19);
        Assert.Single(document.Blocks.OfType<System.Windows.Documents.List>());
        Assert.Single(document.Blocks.OfType<System.Windows.Documents.Table>());
        var elements = Descendants(document).ToArray();
        Assert.Contains(elements.OfType<Span>(), span => span.FontWeight == FontWeights.SemiBold);
        Assert.DoesNotContain(elements, element => element is Hyperlink or InlineUIContainer or BlockUIContainer or Image);
        var nested = MarkdownView.CreateDocument(string.Concat(Enumerable.Repeat("> ", 130)) + "deep");
        Assert.EndsWith("deep", new TextRange(nested.ContentStart, nested.ContentEnd).Text.TrimEnd());
    }

    /// <summary>Each storage type has its own artwork; the Windows and Dev Drive marks are badges that leave it visible.</summary>
    private static void VerifyDriveIcons(MainWindow main)
    {
        VolumeInfo hdd = new(@"H:\", "Data", "NTFS", 1000, 500) { Media = DriveMedia.Hdd },
            ssd = new(@"I:\", "", "NTFS", 1000, 500) { Media = DriveMedia.Ssd, IsSystem = true },
            vhd = new(@"J:\", "Dev", "ReFS", 1000, 500) { Media = DriveMedia.Virtual, IsDevDrive = true },
            unknown = new(@"K:\", "", "NTFS", 1000, 500);
        VolumeInfo[] drives = [hdd, ssd, vhd, unknown];
        foreach (var drive in drives) main.Drives.Add(drive);
        // The window is not shown yet (so collapsed): attach its pending bindings, then lay out its content directly.
        PumpMessages();
        var content = (UIElement)main.Content;
        content.Measure(new Size(1400, 960));
        content.Arrange(new Rect(0, 0, 1400, 960));
        var cards = VisualDescendants((ListBox)main.FindName("DrivePicker")).OfType<ListBoxItem>().ToDictionary(card => card.DataContext);
        var icons = drives.ToDictionary(drive => drive, drive =>
        {
            var parts = VisualDescendants(cards[drive]).ToArray();
            var controls = parts.OfType<ContentControl>().ToArray();
            return (Media: controls.Single(c => c.Style == main.FindResource("DriveMediaStyle")).ContentTemplate,
                Badge: controls.Single(c => c.Style == main.FindResource("DriveBadgeStyle")),
                ToolTip: parts.OfType<Viewbox>().Single().ToolTip);
        });
        object Resource(string key) => main.FindResource(key);

        Assert.Same(Resource("DriveIcon.Hdd"), icons[hdd].Media);
        Assert.Same(Resource("DriveIcon.Ssd"), icons[ssd].Media);
        Assert.Same(Resource("DriveIcon.Virtual"), icons[vhd].Media);
        // Undetected storage gets the neutral artwork rather than the hard disk or SSD icon.
        Assert.Same(Resource("DriveIcon.Drive"), icons[unknown].Media);
        Assert.Equal(4, icons.Values.Select(icon => icon.Media).Distinct().Count());
        Assert.Equal(Visibility.Visible, icons[ssd].Badge.Visibility);
        Assert.Same(Resource("DriveBadge.Windows"), icons[ssd].Badge.ContentTemplate);
        Assert.Equal(Visibility.Visible, icons[vhd].Badge.Visibility);
        Assert.Same(Resource("DriveBadge.Dev"), icons[vhd].Badge.ContentTemplate);
        Assert.Equal(Visibility.Collapsed, icons[hdd].Badge.Visibility);
        Assert.Equal(Visibility.Collapsed, icons[unknown].Badge.Visibility);
        Assert.Equal("Hard disk", icons[hdd].ToolTip);
        Assert.Equal("SSD, Windows drive", icons[ssd].ToolTip);
        Assert.Equal("Virtual disk, Dev Drive", icons[vhd].ToolTip);
        Assert.Equal("Local disk, storage type not detected", icons[unknown].ToolTip);
        // The badge backdrop follows the card color, so the mark stays legible in both themes.
        var backdrop = VisualDescendants(icons[ssd].Badge).OfType<Border>().Single();
        main.IsLightTheme = true;
        Assert.Equal("#FFFFFFFF", backdrop.Background.ToString());
        main.IsLightTheme = false;
        Assert.Equal("#FF161D28", backdrop.Background.ToString());
        foreach (var drive in drives) main.Drives.Remove(drive);
    }

    private static IEnumerable<DependencyObject> VisualDescendants(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in VisualDescendants(child)) yield return nested;
        }
    }

    private static void VerifyCaptionButtons(MainWindow main)
    {
        // Windows 11 shows Snap Layouts only when the maximize button reports HTMAXBUTTON from WM_NCHITTEST.
        var maximize = (Button)main.FindName("MaximizeButton");
        var center = maximize.PointToScreen(new Point(maximize.ActualWidth / 2, maximize.ActualHeight / 2));
        nint lParam = ((int)Math.Round(center.Y) << 16) | ((int)Math.Round(center.X) & 0xFFFF);
        Assert.Equal(9, (int)SendMessage(new WindowInteropHelper(main).Handle, 0x0084, 0, lParam));
        maximize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpMessages();
        Assert.Equal(WindowState.Maximized, main.WindowState);
        Assert.Equal("Restore", main.MaximizeLabel);
        Assert.True(((Grid)main.FindName("WindowRoot")).Margin.Left > 0, "Maximized content must be inset from the off-screen frame.");
        maximize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        PumpMessages();
        Assert.Equal(WindowState.Normal, main.WindowState);
        Assert.Equal(0, ((Grid)main.FindName("WindowRoot")).Margin.Left);
    }

    private static void VerifyInsightsLayout(MainWindow main)
    {
        PumpMessages();
        var help = (Button)main.FindName("AnalysisTypeHelp");
        Assert.Equal(main.AnalysisTypeDescription, help.ToolTip);
        var automatic = (CheckBox)main.FindName("AutoSummaryToggle");
        Assert.Equal(main.AutoSummaryDescription, automatic.ToolTip);
        var pane = (Border)main.FindName("InsightsPane");
        var response = (Border)main.FindName("AiResponseCard");
        var questions = (ItemsControl)main.FindName("FollowUpList");
        var content = (FrameworkElement)main.Content;
        double previousWidth = content.Width;
        double previousHeight = content.Height;
        var originalQuestions = main.FollowUps.ToArray();
        try
        {
            foreach (var size in new[] { new Size(1400, 960), new Size(1280, 800), new Size(1100, 760) })
            {
                // A hidden Window can re-layout its content to the runner's desktop size during UpdateLayout.
                content.Width = size.Width;
                content.Height = size.Height;
                content.Measure(size);
                content.Arrange(new Rect(size));
                content.UpdateLayout();
                Assert.Equal(size.Width, content.ActualWidth);
                Assert.Equal(size.Height, content.ActualHeight);
                Assert.True(response.ActualHeight >= 150,
                    $"Response occupies {response.ActualHeight} of {pane.ActualHeight} at {size}; rows: " +
                    string.Join(", ", ((Grid)pane.Child).RowDefinitions.Select(row => row.ActualHeight)));
                var followUp = Assert.Single(VisualDescendants(questions).OfType<Button>(),
                    button => Equals(button.DataContext, main.FollowUps[0]));
                Assert.Equal(11, followUp.FontSize);
                Assert.True(followUp.ActualHeight >= 24);
                var responseBottom = response.TranslatePoint(new Point(0, response.ActualHeight), pane).Y;
                var questionsTop = questions.TranslatePoint(new Point(), pane).Y;
                Assert.True(questionsTop >= responseBottom, "Follow-ups must not cover the response.");
                var scroller = Assert.Single(VisualDescendants(pane).OfType<ScrollViewer>(),
                    viewer => ReferenceEquals(viewer.Content, questions));
                Assert.Equal(Visibility.Collapsed, scroller.ComputedVerticalScrollBarVisibility);
                foreach (var button in VisualDescendants(questions).OfType<Button>())
                {
                    var top = button.TranslatePoint(new Point(), scroller).Y;
                    Assert.True(top >= 0 && top + button.ActualHeight <= scroller.ViewportHeight,
                        $"Follow-up '{button.DataContext}' is clipped at {size}: {top} + {button.ActualHeight} > {scroller.ViewportHeight}.");
                }
            }
            // Unexpectedly verbose model output remains reachable without consuming the entire response pane.
            for (int i = 0; i < main.FollowUps.Count; i++)
                main.FollowUps[i] = originalQuestions[i] + string.Concat(Enumerable.Repeat(" Please explain the safe cleanup steps.", 12));
            PumpMessages();
            var compactSize = new Size(1280, 800);
            content.Width = compactSize.Width;
            content.Height = compactSize.Height;
            content.Measure(compactSize);
            content.Arrange(new Rect(compactSize));
            content.UpdateLayout();
            Assert.True(((Grid)pane.Child).RowDefinitions[2].ActualHeight <= 186);
            var overflow = Assert.Single(VisualDescendants(pane).OfType<ScrollViewer>(),
                viewer => ReferenceEquals(viewer.Content, questions));
            Assert.Equal(Visibility.Visible, overflow.ComputedVerticalScrollBarVisibility);
            overflow.ScrollToBottom();
            content.UpdateLayout();
            var last = Assert.Single(VisualDescendants(questions).OfType<Button>(),
                button => Equals(button.DataContext, main.FollowUps[^1]));
            var lastBottom = last.TranslatePoint(new Point(0, last.ActualHeight), overflow).Y;
            Assert.True(lastBottom > 0 && lastBottom <= overflow.ViewportHeight,
                "Scrolling must reveal the end of the last follow-up.");
        }
        finally
        {
            for (int i = 0; i < originalQuestions.Length; i++) main.FollowUps[i] = originalQuestions[i];
            content.Width = previousWidth;
            content.Height = previousHeight;
        }
    }

    private static void PumpMessages() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    // SystemCommands posts WM_SYSCOMMAND; let the message loop process it.
    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);

    private static void VerifyThemeSwitch(MainWindow main, ScanSnapshot snapshot, MarkdownView view)
    {
        var toggle = (ToggleButton)main.FindName("ThemeToggle");
        var document = view.Document;
        var code = Descendants(document).OfType<Run>().Single(run => run.Text.StartsWith(@"C:\Users\"));
        var consent = new ConsentWindow(snapshot);
        var preview = (TextBox)consent.FindName("Preview");
        main.Show();
        main.UpdateLayout();
        Assert.False(toggle.IsChecked);
        Assert.Equal("Switch to light mode", System.Windows.Automation.AutomationProperties.GetName(toggle));
        var origin = toggle.TransformToAncestor(main).Transform(new Point());
        Assert.True(origin.X > main.ActualWidth - 260 && origin.Y < 48, "The theme switch belongs in the top-right title bar.");
        VerifyCaptionButtons(main);
        var path = main.CurrentPath;
        toggle.IsChecked = true;
        main.UpdateLayout();
        Assert.True(main.IsLightTheme);
        Assert.Equal("Switch to dark mode", System.Windows.Automation.AutomationProperties.GetName(toggle));
        Assert.Equal("#FFF5F7FA", main.Background.ToString());
        Assert.Equal("#FF182334", document.Foreground.ToString());
        Assert.Equal("#FF2E5C20", code.Foreground.ToString());
        Assert.Equal("#FFF5F7FA", consent.Background.ToString());
        Assert.Equal("#FFEDF1F6", ((Border)main.FindName("AiResponseCard")).Background.ToString());
        Assert.Equal("#FF182334", preview.Foreground.ToString());
        Assert.Equal("#FFEDF1F6", preview.Background.ToString());
        Assert.Same(document, view.Document);
        Assert.Equal(path, main.CurrentPath);
        Assert.Single(main.Rows);
        toggle.IsChecked = false;
        main.UpdateLayout();
        Assert.False(main.IsLightTheme);
        Assert.Equal("#FF0E131B", main.Background.ToString());
        Assert.Equal("#FFF2F5FA", document.Foreground.ToString());
        Assert.Equal("#FFC5E4AC", code.Foreground.ToString());
        Assert.Equal("#FF111822", preview.Background.ToString());
        consent.Close();
    }

    private static void VerifyScanAccessDialog(App app)
    {
        var cancelled = new ScanAccessWindow(false);
        cancelled.ContentRendered += (_, _) =>
        {
            Assert.Equal("#FF0E131B", cancelled.Background.ToString());
            Assert.Equal("Current access: Standard user", ((TextBlock)cancelled.FindName("AccessLabel")).Text);
            var keep = (Button)cancelled.FindName("KeepStandardButton");
            Assert.True(keep.IsCancel);
            Assert.True(keep.IsDefault);
            Assert.Equal(Visibility.Visible, ((Button)cancelled.FindName("RestartButton")).Visibility);
            cancelled.Close();
        };
        Assert.False(cancelled.ShowDialog());

        var confirmed = new ScanAccessWindow(false);
        confirmed.ContentRendered += (_, _) =>
        {
            app.SetTheme(true);
            Assert.Equal("#FFF5F7FA", confirmed.Background.ToString());
            Assert.Equal("#FF182334", confirmed.Foreground.ToString());
            app.SetTheme(false);
            ((Button)confirmed.FindName("RestartButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        Assert.True(confirmed.ShowDialog());

        var elevated = new ScanAccessWindow(true);
        Assert.Equal(Visibility.Collapsed, ((Button)elevated.FindName("RestartButton")).Visibility);
        Assert.Equal(Visibility.Collapsed, ((Border)elevated.FindName("RestartNotice")).Visibility);
        Assert.Equal("Close", ((Button)elevated.FindName("KeepStandardButton")).Content);
        elevated.Close();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }

    private static void RunWithDispatcher(Func<Task> action)
    {
        var frame = new DispatcherFrame();
        Exception? error = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(async () =>
        {
            try { await action(); }
            catch (Exception ex) { error = ex; }
            finally { frame.Continue = false; }
        });
        Dispatcher.PushFrame(frame);
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }

#pragma warning disable MCPSDK001
    [Fact]
    public async Task EvenAnUnexpectedToolPermissionRequestIsRejected()
    {
        var options = CopilotAnalysis.CreateReadOnlyOptions(Path.GetTempPath());
        // The handler rejects requests independently of their contents.
        var result = await options.Permissions.OnRequest!(null!, null!);
        Assert.Equal(PermissionDecision.Reject("test").Kind, result.Kind);
        Assert.Empty(options.Tools.AvailableTools!);
        Assert.False(options.EnableConfigDiscovery);
        Assert.True(options.Instructions.SkipCustomInstructions);
        Assert.False(options.Extensions.Enabled);
        Assert.False(options.Skills.Enabled);
        Assert.Empty(options.Mcp.Servers!);
    }
#pragma warning restore MCPSDK001

    [Fact]
    public void CopilotCliComesFromTheConfiguredPathThenPathThenWinGet()
    {
        string root = Path.Combine(Path.GetTempPath(), "diskvibe-cli-" + Guid.NewGuid().ToString("N"));
        string Install(string directory)
        {
            string file = Path.Combine(root, directory, "copilot.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllBytes(file, []);
            return file;
        }
        try
        {
            string first = Install("first"), second = Install("second"), configured = Install("configured");
            string winGet = Install(@"local\Microsoft\WinGet\Packages\GitHub.Copilot_Microsoft.Winget.Source_8wekyb3d8bbwe");
            string local = Path.Combine(root, "local");
            var environment = new Dictionary<string, string?>
            {
                ["PATH"] = $"first;{Path.Combine(root, "missing")};{Path.GetDirectoryName(first)};{Path.GetDirectoryName(second)}"
            };
            string? Find() => CopilotCli.Find(environment.GetValueOrDefault, local);

            Assert.Equal(first, Find());
            environment["COPILOT_CLI_PATH"] = configured;
            Assert.Equal(configured, Find());
            // Relative locations are never trusted, so the PATH-less fallback is the WinGet install.
            environment["COPILOT_CLI_PATH"] = "copilot.exe";
            environment["PATH"] = "first";
            Assert.Equal(winGet, Find());
            Directory.Delete(Path.GetDirectoryName(winGet)!, true);
            Assert.Null(Find());
        }
        finally { Directory.Delete(root, true); }
    }

    private static Button FindButton(DependencyObject parent, string content)
        => FindButtonOrNull(parent, content) ?? throw new InvalidOperationException($"Button not found: {content}");

    private static Button? FindButtonOrNull(DependencyObject parent, string content)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
        {
            if (child is Button button && Equals(button.Content, content)) return button;
            if (FindButtonOrNull(child, content) is { } nested) return nested;
        }
        return null;
    }
}
