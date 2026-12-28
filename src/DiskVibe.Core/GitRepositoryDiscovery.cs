using System.ComponentModel;
using System.Diagnostics;

namespace DiskVibe.Core;

internal static class GitRepositoryDiscovery
{
    internal static async Task EnrichAsync(ScanSnapshot snapshot, CancellationToken ct)
    {
        foreach (var folder in snapshot.Folders)
            if (folder.Name.Equals(".git", StringComparison.OrdinalIgnoreCase) && folder.Parent is { } parent)
                parent.GitCandidate = true;
        var candidates = snapshot.Folders.Where(f => f.GitCandidate).ToArray();
        if (candidates.Length == 0) return;
        var folders = snapshot.Folders.ToDictionary(f => Path.TrimEndingDirectorySeparator(f.Path), StringComparer.OrdinalIgnoreCase);
        await Parallel.ForEachAsync(candidates, new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct },
            async (folder, token) =>
            {
                try
                {
                    var repository = await RunAsync(folder.Path, ["rev-parse", "--is-inside-work-tree",
                        "--path-format=absolute", "--git-common-dir", "--show-toplevel"], token).ConfigureAwait(false);
                    var lines = repository.Output.Trim().Split('\n', StringSplitOptions.TrimEntries);
                    if (repository.ExitCode != 0 || lines.Length != 3 || lines[0] != "true"
                        || !Path.TrimEndingDirectorySeparator(Path.GetFullPath(lines[2])).Equals(
                            Path.TrimEndingDirectorySeparator(folder.Path), StringComparison.OrdinalIgnoreCase))
                    {
                        folder.Git = new(GitRemoteStatus.Unchecked, null, null, false, false,
                            repository.Error.Length > 0 ? repository.Error : "Git did not confirm this folder as a working-tree root.");
                        return;
                    }
                    string common = Path.TrimEndingDirectorySeparator(Path.GetFullPath(lines[1]));
                    folders.TryGetValue(common, out var storage);
                    var remote = await RunAsync(folder.Path, ["remote"], token).ConfigureAwait(false);
                    folder.Git = new(remote.ExitCode != 0 ? GitRemoteStatus.Unchecked
                        : string.IsNullOrWhiteSpace(remote.Output) ? GitRemoteStatus.None : GitRemoteStatus.Configured,
                        common, storage?.RecursiveBytes, storage?.Incomplete ?? false,
                        !common.Equals(Path.Combine(folder.Path, ".git"), StringComparison.OrdinalIgnoreCase),
                        remote.ExitCode != 0 ? remote.Error : null);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
                {
                    folder.Git = new(GitRemoteStatus.Unchecked, null, null, false, false, ex.Message);
                }
            }).ConfigureAwait(false);
        foreach (var group in candidates.Where(f => f.Git?.CommonDirectory is not null)
            .GroupBy(f => f.Git!.CommonDirectory!, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            foreach (var folder in group) folder.Git = folder.Git! with { SharedStorage = true };
        ct.ThrowIfCancellationRequested();
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunAsync(string folder, string[] arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(folder);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var process = Process.Start(start) ?? throw new IOException("Git could not be started.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return (process.ExitCode, await output.ConfigureAwait(false), (await error.ConfigureAwait(false)).Trim());
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(output, error).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            throw new IOException("Git verification timed out after 10 seconds.");
        }
    }
}
