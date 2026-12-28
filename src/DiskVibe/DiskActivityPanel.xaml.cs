using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using DiskVibe.Core;

namespace DiskVibe;

/// <summary>Live disk activity, bound to a <see cref="DiskActivityMonitor"/>.</summary>
public partial class DiskActivityPanel : UserControl
{
    internal const string About = """
        Disk activity comes from the Windows PhysicalDisk performance counters on this PC, the source Performance Monitor uses. DiskVibe reads them once per second, and only while monitoring is on. Nothing is uploaded and no AI is involved.

        Active time is the share of the last second in which the disk had at least one request in progress (100 minus "% Idle Time"), as in Task Manager. 100% means the disk was continuously busy, not that it reached its maximum speed: an SSD can serve many requests at once, and a hard disk can be 100% busy moving its heads for small reads while transferring only a few MiB/s. Throughput, I/O operations and response time show which case applies.

        A disk is called busy and responding slowly when, for at least 8 of the last 10 seconds, it was at least 90% active and its average response time was 100 ms or more (50 ms or more for an SSD). 100% active time alone is not enough. The notice goes away after 12 of the last 15 seconds are clearly better: below 75% active, or below half that response time. It describes how the disk responds now. It is not a check of the disk's health, has nothing to do with free space, and does not show which app is responsible. Windows Resource Monitor can show that.

        DiskVibe's own scan can keep a disk busy, so the scanned disk is not judged during a scan or for 5 seconds after it. The same applies to virtual disks and disks of an unknown type, because Windows does not report which disk stores a virtual one. If the scanned disk itself is one of those, no disk is judged. Seconds without the needed values are not counted as good or bad; with more than 2 of them in the last 10, the state is unavailable.

        Each row is one physical disk. During a scan, the disk holding the scanned drive and any backing disks Windows identifies for a virtual disk are shown. A failed backing-disk lookup is explained; unrelated disks are never guessed from activity. Drive letters on the same disk are listed together because they share its activity; they are not independent devices. A virtual disk (VHD or VHDX) is an image file on another disk, so its activity also appears on that disk. Do not add the virtual and backing disk values together. A guest VM's host disk may not be visible on this PC. Network and optical drives have no local disk row.

        Whole-disk values include every app and Windows itself. The DiskVibe line shows this app's own I/O for the whole process, across all drives, from Windows process I/O counters. It includes reads served from the file cache and directory listings (other), and it cannot include writes Windows makes later on DiskVibe's behalf, such as updated folder access times, so it is not physical disk traffic. Windows reports per-app activity per disk only to administrator tracing tools such as Resource Monitor, so DiskVibe does not split its own I/O by disk.

        A value Windows does not report is shown as n/a, never as zero. Graphs show the last minute of active time, read and write throughput, I/O operations, and response time. Active time uses a fixed 0-100% scale; the other graphs scale independently to their labelled maximum. Missing samples leave gaps. Samples taken during a scan are shaded on the graphs. When the scan ends, DiskVibe keeps a local report with the scan method, duration, and the average and peak values of each disk. Copy it to compare scan methods or share it yourself.
        """;

    /// <summary>Below this width the metric columns do not fit, so each disk uses a two-line layout above its graphs.</summary>
    internal const double CompactWidth = 940;

    public DiskActivityPanel()
    {
        InitializeComponent();
        SizeChanged += (_, e) => UseCompactLayout(e.NewSize.Width < CompactWidth);
    }

    internal bool IsCompact { get; private set; }

    private void UseCompactLayout(bool compact)
    {
        if (compact == IsCompact) return;
        IsCompact = compact;
        DiskRows.ItemTemplate = (DataTemplate)Resources[compact ? "CompactRow" : "WideRow"];
        WideHeader.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private DiskActivityMonitor? Monitor => DataContext as DiskActivityMonitor;

    private void About_Click(object sender, RoutedEventArgs e)
        => MessageBox.Show(Window.GetWindow(this)!, About, "About disk activity", MessageBoxButton.OK, MessageBoxImage.Information);

    private void ViewReport_Click(object sender, RoutedEventArgs e)
    {
        if (Monitor?.LastReport is { } report && Window.GetWindow(this) is { } owner) ShowReport(owner, report);
    }

    private void CopyReport_Click(object sender, RoutedEventArgs e)
    {
        if (Monitor?.LastReport is not { } report) return;
        try
        {
            Clipboard.SetText(report.ToText());
            CopyReportButton.Content = "Copied";
            var restore = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            restore.Tick += (_, _) => { restore.Stop(); CopyReportButton.Content = "Copy report"; };
            restore.Start();
        }
        catch (ExternalException ex)
        {
            MessageBox.Show(Window.GetWindow(this)!, $"The clipboard is in use by another app: {ex.Message}\n\nUse View report and copy the text from there.",
                "Copy report", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Shows the plain-text report in a selectable, read-only view.</summary>
    internal static void ShowReport(Window owner, ScanActivityReport report)
    {
        var text = new TextBox
        {
            Text = report.ToText(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontFamily = new("Consolas"),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(20)
        };
        var dialog = new Window
        {
            Owner = owner, Title = "Disk activity during the scan", Width = 720, Height = 600, Content = text,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        dialog.SetResourceReference(BackgroundProperty, "BackgroundBrush");
        dialog.SourceInitialized += (_, _) => NativeWindow.ApplyTheme(dialog, ((App)Application.Current).IsLightTheme);
        dialog.ShowDialog();
    }
}
