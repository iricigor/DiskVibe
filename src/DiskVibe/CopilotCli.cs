using System.IO;

namespace DiskVibe;

/// <summary>Finds the GitHub Copilot CLI installed on this PC. DiskVibe bundles no Copilot runtime of its own.</summary>
internal static class CopilotCli
{
    internal const string NotFoundMessage =
        "DiskVibe could not find GitHub Copilot CLI. It may not be installed or available in DiskVibe's PATH.";

    internal const string InstallationHelp =
        "Open a new PowerShell window and run `winget install GitHub.Copilot`. Then open another new PowerShell window " +
        "and run `copilot --version` to check that it is available.\n\n" +
        "If Copilot is already installed but the command is not found, add the folder containing copilot.exe to your user PATH, " +
        "or set COPILOT_CLI_PATH to the full path to copilot.exe. Restart DiskVibe after changing PATH or COPILOT_CLI_PATH.";

    internal const string ConnectionHelp =
        "In PowerShell, run `copilot`, enter `/login`, and follow the prompts to sign in with your GitHub account. " +
        "Then ask `What day is today?` to check that Copilot can answer a basic question. " +
        "You can also test from PowerShell with `copilot -p \"What day is today?\"`.\n\n" +
        "If that query fails, check your network and Copilot access for that GitHub account. " +
        "For an outdated or incompatible WinGet installation, run `winget upgrade GitHub.Copilot`; " +
        "otherwise update using the method you installed it with. DiskVibe may also need an update.";

    internal const string ReturnHelp =
        "Return to DiskVibe and choose **Re-check Copilot**. This checks the CLI and sign-in without sending scan data; " +
        "it does not test an AI response or retry analysis automatically.\n\n" +
        "When ready, use **Review & summarize** for the selected analysis or **What changed? Ask Copilot** for a comparison, " +
        "review the message, and confirm to retry. For a failed question, enter it again and choose **Ask**. " +
        "You do not need to scan again. Local scanning and browsing remain available.";

    internal static string FailureHelp(Exception error) =>
        $"{error.Message}\n\n" +
        (error.Message == NotFoundMessage ? $"{InstallationHelp}\n\n" : "") +
        $"{ConnectionHelp}\n\n{ReturnHelp}";

    internal static string? Find() =>
        Find(Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData));

    /// <summary>
    /// COPILOT_CLI_PATH first, then copilot.exe in PATH order, then the per-user WinGet install. Only fully qualified
    /// paths are used, so a relative PATH entry or the current directory can never supply the executable.
    /// </summary>
    internal static string? Find(Func<string, string?> environment, string localAppData)
    {
        if (environment("COPILOT_CLI_PATH") is { Length: > 0 } configured && Path.IsPathFullyQualified(configured) && File.Exists(configured))
            return configured;
        foreach (string entry in (environment("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string directory = entry.Trim('"');
            if (!Path.IsPathFullyQualified(directory)) continue;
            string candidate = Path.Combine(directory, "copilot.exe");
            if (File.Exists(candidate)) return candidate;
        }
        string winGet = Path.Combine(localAppData, "Microsoft", "WinGet");
        string link = Path.Combine(winGet, "Links", "copilot.exe");
        if (File.Exists(link)) return link;
        string packages = Path.Combine(winGet, "Packages");
        if (!Directory.Exists(packages)) return null;
        try
        {
            foreach (string package in Directory.EnumerateDirectories(packages, "GitHub.Copilot*").Order(StringComparer.OrdinalIgnoreCase))
            {
                string candidate = Path.Combine(package, "copilot.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
