using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace DiskVibe.Core;

public sealed class DiskScanner
{
    public async Task<ScanSnapshot> ScanAsync(VolumeInfo volume, string scope, bool fast,
        IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var snapshot = await (fast ? new NtfsMftScanner().ScanAsync(volume, scope, progress, cancellationToken)
            : Task.Run(() => ScanCoreAsync(volume, scope, progress, cancellationToken), cancellationToken)).ConfigureAwait(false);
        if (snapshot.Folders.Any(f => f.GitCandidate || f.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)))
            progress?.Report(new(snapshot.Folders.Count, snapshot.Root.FileCount, snapshot.Root.RecursiveBytes,
                snapshot.ReparseSkipped, snapshot.ErrorCount, timer.Elapsed) { Phase = "Checking Git repositories locally" });
        await GitRepositoryDiscovery.EnrichAsync(snapshot, cancellationToken).ConfigureAwait(false);
        return snapshot with { Elapsed = timer.Elapsed, CapturedAt = DateTimeOffset.Now };
    }

    private static async Task<ScanSnapshot> ScanCoreAsync(VolumeInfo volume, string scope,
        IProgress<ScanProgress>? progress, CancellationToken ct)
    {
        scope = Path.GetFullPath(scope);
        if ((File.GetAttributes(scope) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The scan root is a reparse point. Select its physical drive instead.");

        var timer = Stopwatch.StartNew();
        var folders = new ConcurrentBag<FolderEntry>();
        var issues = new ConcurrentQueue<ScanIssue>();
        var queue = Channel.CreateUnbounded<FolderEntry>(new() { SingleWriter = false, SingleReader = false });
        var root = new FolderEntry(scope, null);
        folders.Add(root);
        queue.Writer.TryWrite(root);
        long pending = 1, files = 0, bytes = 0, reparses = 0, errors = 0, lastReport = 0;

        void Report(bool force = false)
        {
            long now = timer.ElapsedMilliseconds;
            long previous = Interlocked.Read(ref lastReport);
            if (!force && (now - previous < 120 || Interlocked.CompareExchange(ref lastReport, now, previous) != previous))
                return;
            progress?.Report(new(folders.Count, Interlocked.Read(ref files), Interlocked.Read(ref bytes),
                Interlocked.Read(ref reparses), Interlocked.Read(ref errors), timer.Elapsed));
        }

        void RecordError(FolderEntry folder, string path, Exception ex)
        {
            folder.Incomplete = true;
            folder.ListingIncomplete = true;
            if (Interlocked.Increment(ref errors) <= 200)
                issues.Enqueue(new(path, ex.Message));
        }

        async Task WorkAsync()
        {
            await foreach (var folder in queue.Reader.ReadAllAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Recheck immediately before enumeration: a directory may have changed since discovery.
                    if ((File.GetAttributes(folder.Path) & FileAttributes.ReparsePoint) != 0)
                    {
                        Interlocked.Increment(ref reparses);
                        continue;
                    }
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = false, IgnoreInaccessible = false,
                        AttributesToSkip = 0, ReturnSpecialDirectories = false, BufferSize = 64 * 1024
                    };
                    foreach (var entry in new DirectoryInfo(folder.Path).EnumerateFileSystemInfos("*", options))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                            {
                                Interlocked.Increment(ref reparses);
                                continue;
                            }
                            if (entry.Name.Equals(".git", StringComparison.OrdinalIgnoreCase)) folder.GitCandidate = true;
                            if ((entry.Attributes & FileAttributes.Directory) != 0)
                            {
                                var child = new FolderEntry(entry.FullName, folder);
                                folders.Add(child);
                                Interlocked.Increment(ref pending);
                                queue.Writer.TryWrite(child);
                            }
                            else
                            {
                                var size = ((FileInfo)entry).Length;
                                folder.DirectBytes += size;
                                folder.DirectFileCount++;
                                Interlocked.Add(ref bytes, size);
                                Interlocked.Increment(ref files);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                        {
                            RecordError(folder, entry.FullName, ex);
                        }
                        Report();
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    RecordError(folder, folder.Path, ex);
                }
                finally
                {
                    if (Interlocked.Decrement(ref pending) == 0) queue.Writer.TryComplete();
                    Report(force: folder.Parent is null);
                }
            }
        }

        // Separate workers prevent blocking enumeration from occupying the UI thread.
        await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(WorkAsync, ct)));
        ct.ThrowIfCancellationRequested();
        var result = folders.OrderByDescending(f => f.Depth).ToArray();
        foreach (var folder in result)
        {
            ct.ThrowIfCancellationRequested();
            folder.RecursiveBytes += folder.DirectBytes;
            folder.FileCount += folder.DirectFileCount;
            if (folder.Parent is { } parent)
            {
                parent.RecursiveBytes += folder.RecursiveBytes;
                parent.FileCount += folder.FileCount;
                parent.Incomplete |= folder.Incomplete;
            }
        }
        timer.Stop();
        Report(true);
        ct.ThrowIfCancellationRequested();
        return new(volume, scope, "Standard enumeration (2 workers)",
            DateTimeOffset.Now, timer.Elapsed, result, reparses, errors, issues.ToArray());
    }
}
