using System.IO;

namespace DiskVibe;

/// <summary>Finds the GitHub Copilot CLI installed on this PC. DiskVibe bundles no Copilot runtime of its own.</summary>
internal static class CopilotCli
{
    internal const string NotFoundMessage =
        "GitHub Copilot CLI was not found on this PC. Install it (for example, winget install GitHub.Copilot), sign in once, then retry. " +
        "Disk browsing still works. See Copilot setup & sign-in help.";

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
