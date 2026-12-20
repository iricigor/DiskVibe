using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;

namespace DiskVibe;

public partial class UpdatesWindow : Window
{
    private readonly HttpClient _client = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly bool _canInstall;
    private ReleaseUpdate? _release;
    private bool _busy;

    internal UpdatesWindow(bool canInstall)
    {
        _canInstall = canInstall;
        InitializeComponent();
        VersionText.Text = $"Installed version: {ReleaseUpdates.CurrentVersion}";
        SourceInitialized += (_, _) => NativeWindow.ApplyTheme(this, ((App)Application.Current).IsLightTheme);
        Loaded += async (_, _) => await CheckAsync();
        Closed += (_, _) => { _lifetime.Cancel(); _client.Dispose(); };
    }

    private async void Check_Click(object sender, RoutedEventArgs e) => await CheckAsync();

    private async Task CheckAsync()
    {
        if (_busy) return;
        SetBusy(true);
        _release = null;
        StatusText.Text = "Checking GitHub for the latest stable release...";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            _release = await new ReleaseUpdates(_client).CheckAsync(timeout.Token);
            StatusText.Text = _release.Version <= ReleaseUpdates.CurrentVersion
                ? $"You are up to date. Latest release: {_release.Version}."
                : $"Version {_release.Version} is available."
                    + (!_canInstall ? " Finish the running scan or analysis and reopen Updates to install." : "")
                    + (_release.Installer is null || _release.Sha256 is null ? " Use GitHub releases; a verified installer is not available." : "");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsExpectedFailure(ex))
        {
            StatusText.Text = $"Could not check for updates: {ex.Message}. You can still open GitHub releases.";
        }
        finally { SetBusy(false); }
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || !_canInstall || _release is not { Installer: not null, Sha256: not null } release
            || release.Version <= ReleaseUpdates.CurrentVersion) return;
        SetBusy(true);
        string directory = Path.Combine(Path.GetTempPath(), "DiskVibe-update-" + Guid.NewGuid().ToString("N"));
        string installer = Path.Combine(directory, "DiskVibe-Setup-win-x64.exe");
        bool launched = false;
        try
        {
            Directory.CreateDirectory(directory);
            StatusText.Text = "Downloading installer...";
            await new ReleaseUpdates(_client).DownloadAsync(release, installer,
                new Progress<int>(percent =>
                {
                    if (_busy && !_lifetime.IsCancellationRequested) StatusText.Text = $"Downloading installer: {percent}%";
                }), _lifetime.Token);
            _lifetime.Token.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true })
                ?? throw new InvalidOperationException("Windows did not start the installer.");
            launched = true;
            StatusText.Text = "Installer opened. Follow its prompts to update DiskVibe, then launch the installed version.";
            _release = null;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsExpectedFailure(ex) || ex is Win32Exception)
        {
            StatusText.Text = $"Could not start the update: {ex.Message}. Use GitHub releases or try again.";
        }
        finally
        {
            if (!launched && Directory.Exists(directory))
            {
                try { Directory.Delete(directory, true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    StatusText.Text += $" Temporary download cleanup failed: {ex.Message}";
                }
            }
            SetBusy(false);
        }
    }

    private void Releases_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(_release?.Page.AbsoluteUri ?? ReleaseUpdates.ReleasesPage) { UseShellExecute = true })
                ?? throw new InvalidOperationException("Windows did not open the browser.");
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            StatusText.Text = $"Could not open your browser: {ex.Message}. Visit {ReleaseUpdates.ReleasesPage}";
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        CheckButton.IsEnabled = !busy;
        InstallButton.IsEnabled = !busy && _canInstall && _release is { Installer: not null, Sha256: not null } release
            && release.Version > ReleaseUpdates.CurrentVersion;
    }

    private static bool IsExpectedFailure(Exception ex) => ex is HttpRequestException or IOException or UnauthorizedAccessException
        or JsonException or InvalidOperationException or FormatException or KeyNotFoundException or OperationCanceledException;
}
