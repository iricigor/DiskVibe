using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using DiskVibe.Core;

namespace DiskVibe.Tests;

public sealed class NativeUiTests
{
    [Fact]
    public async Task NativeViewsRenderScanResultsHistoryAndThemes()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "DiskVibe-ui-" + Guid.NewGuid().ToString("N"))).FullName;
        var historyFolder = Path.Combine(Path.GetTempPath(), "DiskVibe-ui-history-" + Guid.NewGuid().ToString("N"));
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
                    var history = new ScanHistoryStore(historyFolder);
                    string performanceSettingsPath = Path.Combine(historyFolder, "performance.json");
                    var main = new MainWindow(refreshDrives: false, history: history, activitySource: () => new DiskActivityTests.FakeSource(DiskActivityTests.Sample()),
                        performanceSettingsPath: performanceSettingsPath);
                    main.Measure(new Size(1400, 960));
                    main.Arrange(new Rect(0, 0, 1400, 960));
                    Assert.False(main.HasSnapshot);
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
                    VerifyDiskActivityOnThisPc(main, snapshot.Volume, performanceSettingsPath);
                    VerifyScanAccessDialog(app);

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

                    RunWithDispatcher(() =>
                    {
                        var completed = snapshot with { ErrorCount = 1 };
                        main.PresentSnapshot(completed, snapshot.Folders.Where(f => f.Parent is not null)
                            .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.ToArray()));
                        Assert.Contains("incomplete", main.ScanNotice);
                        VerifyThemeSwitch(main);
                        return Task.CompletedTask;
                    });

                    RunWithDispatcher(() => VerifyHistoryAndComparisonAsync(main, directory, history));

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
                    Assert.True(main.HasSnapshot);
                    main.Close();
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
            if (Directory.Exists(historyFolder)) Directory.Delete(historyFolder, recursive: true);
        }
    }

    /// <summary>
    /// Saves a scan, changes the folder, rescans and compares: change columns, removed rows, warnings,
    /// and choosing or deleting saved scans in the history window.
    /// </summary>
    private static async Task VerifyHistoryAndComparisonAsync(MainWindow main, string directory, ScanHistoryStore history)
    {
        var volume = new VolumeInfo(Path.GetPathRoot(directory)!, "UI test", "NTFS", 1_000_000, 500_000);
        string cache = Path.Combine(directory, "Users", "private-name", "Cache");
        static Dictionary<FolderEntry, FolderEntry[]> Children(ScanSnapshot scan) => scan.Folders.Where(f => f.Parent is not null)
            .GroupBy(f => f.Parent!).ToDictionary(g => g.Key, g => g.OrderByDescending(f => f.RecursiveBytes).ToArray());
        var grid = (DataGrid)main.FindName("FolderGrid");
        DataGridColumn Column(string header) => grid.Columns.Single(c => Equals(c.Header, header));

        await File.WriteAllBytesAsync(Path.Combine(cache, "folder-0", "old.bin"), new byte[300]);
        var before = await new DiskScanner().ScanAsync(volume, directory, false, null, CancellationToken.None);
        main.PresentSnapshot(before, Children(before));
        await main.RememberScanAsync(before);
        var saved = Assert.Single(history.List());
        Assert.Equal(saved.Id, main.SavedScan!.Id);
        Assert.False(main.CanCompareWithPrevious);
        Assert.Contains("saved to history", main.HistoryText);

        // Grow one folder, add another and remove a third, then scan again.
        Directory.Delete(Path.Combine(cache, "folder-0"), recursive: true);
        await File.WriteAllBytesAsync(Path.Combine(cache, "data.bin"), new byte[4096]);
        await File.WriteAllBytesAsync(Path.Combine(Directory.CreateDirectory(Path.Combine(directory, "Added")).FullName, "new.bin"), new byte[2048]);
        var after = await new DiskScanner().ScanAsync(volume with { FreeBytes = 490_000 }, directory, false, null, CancellationToken.None);
        main.PresentSnapshot(after, Children(after));
        await main.RememberScanAsync(after);
        Assert.Equal(2, history.List().Count);
        Assert.True(main.CanCompareWithPrevious);
        Assert.Contains("Previous scan of this drive", main.HistoryText);
        Assert.Equal(Visibility.Collapsed, Column("Change").Visibility);

        FindButton(main, "Compare with previous").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 300 && !main.IsComparing; i++) await Task.Delay(10);
        Assert.True(main.IsComparing);
        var comparison = main.Comparison!;
        Assert.Equal(saved.Id, comparison.Baseline.Id);
        await main.CompareAsync(null);
        using (var locked = new FileStream(Path.Combine(history.Location, saved.Id + ".json.gz"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await main.CompareAsync(saved);
            Assert.Same(comparison, main.Comparison);
        }
        Assert.Equal("", main.ComparisonWarnings);
        Assert.Contains("Compared with the scan from", main.HistoryText);
        Assert.Contains("used space +9.8 KiB".Replace(".", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator), main.HistoryText);
        Assert.Equal((Visibility.Visible, Visibility.Visible, Visibility.Collapsed),
            (Column("Before").Visibility, Column("Change").Visibility, Column("Direct").Visibility));
        var users = Assert.Single(main.Rows, r => r.Folder.Name == "Users");
        Assert.Equal((FolderChangeKind.Grown, 4096L - 428), (users.Change!.Kind, users.ChangeBytes));
        var added = Assert.Single(main.Rows, r => r.Folder.Name == "Added");
        Assert.Equal((FolderChangeKind.Added, "—"), (added.Change!.Kind, added.BeforeLabel));
        Assert.EndsWith("(new)", added.ChangeLabel);

        var cacheFolder = after.Folders.Single(f => f.Path == cache);
        main.Navigate(cacheFolder);
        var removed = Assert.Single(main.Rows, r => r.IsMissing);
        Assert.Equal(("folder-0 (removed)", "—", -300L), (removed.Name, removed.RecursiveLabel, removed.ChangeBytes));
        Assert.Contains("Files directly inside", main.ComparisonDetail);
        // Removed folders are listed but cannot be opened.
        grid.SelectedItem = removed;
        FindButton(main, "Open folder").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(cache, main.CurrentPath);

        // The history window offers the previous scan of this drive, never the open results themselves.
        string otherRoot = volume.Root.Equals(@"Q:\", StringComparison.OrdinalIgnoreCase) ? @"P:\" : @"Q:\";
        var unrelated = history.Save(before with { Volume = volume with { Root = otherRoot }, Scope = otherRoot })!;
        var picker = new HistoryWindow(history, after, main.SavedScan!.Id);
        picker.ContentRendered += (_, _) =>
        {
            var list = (DataGrid)picker.FindName("ScanList");
            var compare = (Button)picker.FindName("CompareButton");
            Assert.Equal(saved.Id, ((HistoryRow)list.SelectedItem).Scan.Id);
            Assert.True(compare.IsEnabled);
            list.SelectedItem = Assert.Single(picker.Rows, r => r.IsCurrent);
            Assert.False(compare.IsEnabled);
            var other = Assert.Single(picker.Rows, r => r.Scan.Id == unrelated.Id);
            Assert.True(other.ComparisonUnavailable);
            list.SelectedItem = other;
            list.ScrollIntoView(other);
            list.UpdateLayout();
            var disabledRow = (DataGridRow)list.ItemContainerGenerator.ContainerFromItem(other);
            Assert.Equal(.55, disabledRow.Opacity);
            Assert.False(compare.IsEnabled);
            Assert.True(((Button)picker.FindName("DeleteButton")).IsEnabled);
            compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(picker.SelectedScan);
            list.SelectedItem = Assert.Single(picker.Rows, r => r.CanCompare);
            compare.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        };
        Assert.True(picker.ShowDialog());
        Assert.Equal(saved.Id, picker.SelectedScan!.Id);
        history.Delete(unrelated);

        var manager = new HistoryWindow(history);
        manager.ContentRendered += (_, _) =>
        {
            Assert.Equal(Visibility.Collapsed, ((Button)manager.FindName("CompareButton")).Visibility);
            Assert.All(manager.Rows, row => Assert.False(row.ComparisonUnavailable));
            ((DataGrid)manager.FindName("ScanList")).SelectedItem = manager.Rows.Single(r => r.Scan.Id == saved.Id);
            ((Button)manager.FindName("DeleteButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Single(manager.Rows);
            ((CheckBox)manager.FindName("SaveToggle")).IsChecked = false;
            manager.Close();
        };
        manager.ShowDialog();
        Assert.False(history.SaveEnabled);
        // Deleting the saved scan being compared with ends the comparison.
        await main.RefreshHistoryAsync();
        Assert.False(main.IsComparing);
        Assert.False(main.CanCompareWithPrevious);
        Assert.Equal(Visibility.Visible, Column("Direct").Visibility);
        Assert.All(main.Rows, r => Assert.Null(r.Change));

        var unsaved = after with { CapturedAt = after.CapturedAt.AddMinutes(1) };
        main.PresentSnapshot(unsaved, Children(after));
        await main.RememberScanAsync(unsaved);
        Assert.Null(main.SavedScan);
        Assert.Contains("Saving scans to history is off", main.HistoryText);
        Assert.Single(history.List());
        history.SaveEnabled = true;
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

    private static void PumpMessages() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);

    // SystemCommands posts WM_SYSCOMMAND; let the message loop process it.
    [DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, int msg, nint wParam, nint lParam);

    private static void VerifyThemeSwitch(MainWindow main)
    {
        var toggle = (ToggleButton)main.FindName("ThemeToggle");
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
        Assert.Equal(path, main.CurrentPath);
        Assert.Single(main.Rows);
        toggle.IsChecked = false;
        main.UpdateLayout();
        Assert.False(main.IsLightTheme);
        Assert.Equal("#FF0E131B", main.Background.ToString());
    }

    private static void VerifyDiskActivityOnThisPc(MainWindow main, VolumeInfo volume, string performanceSettingsPath) => RunWithDispatcher(() =>
    {
        // Monitoring is optional: nothing is sampled until the start page's button is used.
        var panel = (DiskActivityPanel)main.FindName("DrivesActivityPanel");
        var button = (ToggleButton)main.FindName("MonitorButton");
        // The window is not shown yet, so let pending data binding run first.
        PumpMessages();
        Assert.Same(main.Activity, panel.DataContext);
        Assert.False(main.Activity.IsRunning);
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        button.IsChecked = true;
        PumpMessages();
        Assert.True(main.Activity.IsRunning);
        Assert.Equal(Visibility.Visible, panel.Visibility);
        Assert.Equal("Monitor performance", System.Windows.Automation.AutomationProperties.GetName(button));

        main.Activity.Apply(DiskActivityTests.Sample(DiskActivityTests.Disk($"0 {volume.Root[..2]}", 100, 3 * 1024 * 1024, response: 12)));
        // An unshown window is not laid out, so the rendering is checked on a standalone panel bound to the same monitor.
        var view = new DiskActivityPanel { DataContext = main.Activity };
        void Layout(double width)
        {
            view.Measure(new Size(width, 600));
            view.Arrange(new Rect(0, 0, width, 600));
            view.UpdateLayout();
        }
        Layout(1200);
        Assert.False(view.IsCompact);
        var graphs = VisualDescendants(view).OfType<ActivityGraph>().ToArray();
        Assert.Equal(5, graphs.Length);
        var graph = graphs[1];
        Assert.Equal(0, graph.Maximum);
        Assert.Equal(3 * 1024 * 1024, graph.Values[^1]);
        // Inspect the recorded drawing rather than rasterized pixels, which are blank while the desktop is locked.
        var drawing = VisualTreeHelper.GetDrawing(graph);
        Assert.NotNull(drawing);
        Assert.InRange(drawing.Bounds.Width, graph.ActualWidth - 1, graph.ActualWidth + 1);
        Assert.Contains(VisualDescendants(view).OfType<TextBlock>(), text => text.Text == "3 MiB/s");

        // Unreadable counters are explained instead of being shown as an idle disk.
        const string error = "Windows denied access to its disk performance counters. (PDH status 0xC0000BDB)";
        main.Activity.Apply(new ActivitySample(DateTimeOffset.Now, []) { DiskError = error });
        Assert.Equal(error, ((TextBlock)view.FindName("DiskErrorText")).Text);
        Assert.DoesNotContain(VisualDescendants(view).OfType<TextBlock>(), text => text.Text is "0%" or "0 B/s");

        // Narrow hosts, such as the results page's map area, switch to two-line rows instead of clipping columns.
        Layout(600);
        Assert.True(view.IsCompact);
        Assert.Equal(5, VisualDescendants(view).OfType<ActivityGraph>().Count());
        Assert.Equal(Visibility.Collapsed, ((Grid)view.FindName("WideHeader")).Visibility);
        Assert.Contains(VisualDescendants(view).OfType<TextBlock>(), text => text.Text.StartsWith("Read n/a  •  Write n/a"));
        Layout(1200);
        Assert.False(view.IsCompact);

        var restarted = new MainWindow(refreshDrives: false,
            activitySource: () => new DiskActivityTests.FakeSource(DiskActivityTests.Sample()),
            performanceSettingsPath: performanceSettingsPath);
        Assert.True(restarted.MonitorPerformance);
        PumpMessages();
        Assert.True(((ToggleButton)restarted.FindName("MonitorButton")).IsChecked);
        restarted.Close();
        button.IsChecked = false;
        PumpMessages();
        Assert.False(main.Activity.IsRunning);
        Assert.Equal(Visibility.Collapsed, panel.Visibility);
        return Task.CompletedTask;

    });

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
