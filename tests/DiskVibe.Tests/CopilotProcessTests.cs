using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using DiskVibe;

namespace DiskVibe.Tests;

public sealed class CopilotProcessTests
{
    [Fact]
    public async Task LauncherPreservesTransportOrRejectsAnUnavailableUnelevatedDesktop()
    {
        using var identity = WindowsIdentity.GetCurrent();
        bool elevated = new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        string directory = Path.Combine(Path.GetTempPath(), "DiskVibe launcher " + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        string script = Path.Combine(directory, "child process.ps1");
        await File.WriteAllTextAsync(script, """
            param([string] $Value)
            $ErrorActionPreference = 'Stop'
            $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
            [Console]::WriteLine($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator))
            [Console]::WriteLine([Console]::ReadLine())
            [Console]::WriteLine($Value)
            [Console]::WriteLine($env:DISKVIBE_LAUNCH_TEST)
            [Console]::WriteLine([Environment]::CurrentDirectory)
            [Console]::Error.WriteLine('child stderr')
            exit 23
            """);
        string value = "value with spaces and \"quotes\" and a trailing slash\\";
        try
        {
            var start = CreateStartInfo(directory);
            start.Environment["DISKVIBE_LAUNCH_TEST"] = "inherited environment";
            foreach (string arg in new[]
            {
                "-NoProfile", CopilotProcess.LaunchArgument,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
                "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, value
            })
                start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                var error = child.StandardError.ReadToEndAsync(timeout.Token);
                string? childElevation = await child.StandardOutput.ReadLineAsync(timeout.Token);
                if (childElevation is null)
                {
                    await child.WaitForExitAsync(timeout.Token);
                    string failure = await error;
                    Assert.True(elevated, failure);
                    Assert.Equal(1, child.ExitCode);
                    Assert.True(
                        failure.Contains("No unelevated Windows desktop is available.", StringComparison.Ordinal)
                        || failure.Contains("The Windows desktop must belong to the same user and run without administrator privileges.", StringComparison.Ordinal),
                        failure);
                    Assert.Contains("Nothing was sent.", failure);
                    return;
                }
                Assert.Equal("False", childElevation);
                var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
                await child.StandardInput.WriteLineAsync("SDK input");
                child.StandardInput.Close();
                await child.WaitForExitAsync(timeout.Token);
                string stderr = await error;
                string stdout = await output;
                Assert.True(child.ExitCode == 23, $"Exit {child.ExitCode}: {stderr}");
                Assert.Equal(new[] { "SDK input", value, "inherited environment", directory },
                    stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
                Assert.Contains("child stderr", stderr);
            }
            finally
            {
                if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public async Task InvalidLauncherTargetFailsWithoutStartingTheGuiOrAChild()
    {
        var start = CreateStartInfo(Path.GetTempPath());
        start.ArgumentList.Add(CopilotProcess.LaunchArgument);
        start.ArgumentList.Add("copilot.exe");
        using var child = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var output = child.StandardOutput.ReadToEndAsync(timeout.Token);
            var error = child.StandardError.ReadToEndAsync(timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            Assert.Equal(1, child.ExitCode);
            Assert.Empty(await output);
            Assert.Contains("existing absolute path", await error);
        }
        finally
        {
            if (!child.HasExited) { child.Kill(entireProcessTree: true); await child.WaitForExitAsync(); }
        }
    }

    private static ProcessStartInfo CreateStartInfo(string directory) => new(
        Path.ChangeExtension(typeof(CopilotAnalysis).Assembly.Location, ".exe"))
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        WorkingDirectory = directory
    };
}
