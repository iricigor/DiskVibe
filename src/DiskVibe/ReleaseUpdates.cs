using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace DiskVibe;

internal sealed record ReleaseUpdate(Version Version, Uri Page, Uri? Installer, long Size, string? Sha256);

internal sealed class ReleaseUpdates(HttpClient client)
{
    internal const string ReleasesPage = "https://github.com/iricigor/DiskVibe/releases/latest";
    private const string InstallerName = "DiskVibe-Setup-win-x64.exe";
    private const long MaximumInstallerSize = 250 * 1024 * 1024;
    internal static Version CurrentVersion => typeof(ReleaseUpdates).Assembly.GetName().Version is { } version
        ? new Version(version.Major, version.Minor, version.Build) : throw new InvalidOperationException("Application version is unavailable.");

    internal async Task<ReleaseUpdate> CheckAsync(CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/iricigor/DiskVibe/releases/latest");
        request.Headers.UserAgent.ParseAdd("DiskVibe/" + CurrentVersion);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        using var response = await client.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return Parse(json.RootElement);
    }

    internal static ReleaseUpdate Parse(JsonElement release)
    {
        var tag = release.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.StartsWith('v') ? tag[1..] : tag, out var version)
            || version.Build < 0 || release.GetProperty("draft").GetBoolean() || release.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("GitHub did not return a stable, versioned release.");
        var page = new Uri(release.GetProperty("html_url").GetString() ?? "");
        if (!IsRepositoryUrl(page, "/releases/tag/"))
            throw new InvalidDataException("The release page is not in the DiskVibe repository.");
        foreach (var asset in release.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != InstallerName) continue;
            var url = new Uri(asset.GetProperty("browser_download_url").GetString() ?? "");
            if (!IsRepositoryUrl(url, "/releases/download/") || !url.AbsolutePath.EndsWith("/" + InstallerName, StringComparison.Ordinal))
                throw new InvalidDataException("The installer URL is not in the DiskVibe repository.");
            long size = asset.GetProperty("size").GetInt64();
            if (size <= 0 || size > MaximumInstallerSize)
                throw new InvalidDataException("The installer has an invalid size.");
            string? digest = asset.TryGetProperty("digest", out var value) ? value.GetString() : null;
            string? hash = digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal)
                && digest[7..].All(Uri.IsHexDigit) ? digest[7..] : null;
            return new(version, page, url, size, hash);
        }
        return new(version, page, null, 0, null);
    }

    private static bool IsRepositoryUrl(Uri url, string suffix) => url.Scheme == Uri.UriSchemeHttps
        && url.Host == "github.com" && url.IsDefaultPort && url.UserInfo.Length == 0
        && url.AbsolutePath.StartsWith("/iricigor/DiskVibe" + suffix, StringComparison.Ordinal);

    internal async Task DownloadAsync(ReleaseUpdate release, string destination, IProgress<int> progress, CancellationToken cancellationToken)
    {
        if (release.Installer is null || release.Sha256 is null)
            throw new InvalidDataException("This release has no installer with a GitHub SHA-256 digest. Use the releases page instead.");
        bool created = false;
        bool verified = false;
        try
        {
            using var response = await client.GetAsync(release.Installer, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            response.EnsureSuccessStatusCode();
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            created = true;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken)) != 0)
            {
                total += read;
                if (total > release.Size) throw new InvalidDataException("The installer exceeds its published size.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                progress.Report((int)(total * 100 / release.Size));
            }
            if (total != release.Size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The installer does not match the GitHub SHA-256 digest. It will not be run.");
            verified = true;
        }
        finally
        {
            // Never leave a partial or unverified executable available to launch.
            if (created && !verified && File.Exists(destination)) File.Delete(destination);
        }
    }
}
