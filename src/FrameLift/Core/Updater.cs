using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace FrameLift.Core;

/// <summary>A published release that is newer than this copy and safe to offer.</summary>
public sealed record UpdateInfo(Version Version, string Notes, string FileName, Uri FileUrl, long Size, string Sha256);

/// <summary>
/// Finds, downloads and starts updates from this project's GitHub releases.
/// FrameLift runs as administrator, so whatever is downloaded here also will. Two rules follow: the installer is only ever
/// stored in a folder that needs administrator rights to write to, and it only runs if it matches the SHA-256 GitHub lists for it.
/// </summary>
public sealed class Updater
{
    public const string Repo = "NotKazuma/FrameLift";
    private const long MaxSize = 500L << 20;

    private readonly HttpClient _http;
    private readonly string _dir;
    public Version Current { get; }

    public Updater(HttpClient? http = null, Version? current = null, string? downloadDir = null)
    {
        Current = Normalize(current ?? Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0));
        // No overall timeout: a slow line may need minutes for the download. The check has its own limit below.
        _http = http ?? new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        if (_http.DefaultRequestHeaders.UserAgent.Count == 0) _http.DefaultRequestHeaders.UserAgent.ParseAdd("FrameLift/" + Current);
        _dir = downloadDir ?? Path.Combine(InstallDir, "Updates");
    }

    public static string InstallDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "FrameLift");

    /// <summary>True for the copy Setup installed, false for one run from any other folder.</summary>
    public static bool IsInstalled =>
        string.Equals(Path.GetDirectoryName(Environment.ProcessPath), InstallDir, StringComparison.OrdinalIgnoreCase);

    /// <summary>The newest release if it is newer than this copy, otherwise null. Throws when GitHub cannot be reached.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var res = await _http.GetAsync($"https://api.github.com/repos/{Repo}/releases/latest", limit.Token).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        return Parse(await res.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false), Current);
    }

    /// <summary>Reads GitHub's release JSON. Null unless it is newer and carries an installer with a checksum, from this repository.</summary>
    public static UpdateInfo? Parse(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!Version.TryParse(Text(root, "tag_name").TrimStart('v', 'V'), out var parsed)) return null;
        var version = Normalize(parsed);
        if (version <= Normalize(current)) return null;
        if (!root.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;

        var wanted = $"FrameLift-Setup-{version}.exe";
        foreach (var a in assets.EnumerateArray())
        {
            if (Text(a, "name") != wanted) continue;
            var digest = Text(a, "digest");
            if (!digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || digest.Length != 7 + 64) return null;
            if (!Uri.TryCreate(Text(a, "browser_download_url"), UriKind.Absolute, out var url)) return null;
            if (url.Scheme != Uri.UriSchemeHttps || url.Host != "github.com" ||
                !url.AbsolutePath.StartsWith($"/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase)) return null;
            if (!a.TryGetProperty("size", out var s) || !s.TryGetInt64(out var size) || size is <= 0 or > MaxSize) return null;
            return new UpdateInfo(version, Text(root, "body").Trim(), wanted, url, size, digest[7..]);
        }
        return null;
    }

    /// <summary>Downloads the installer and returns its path. A file that does not match its published size and checksum is deleted, never returned.</summary>
    public async Task<string> DownloadAsync(UpdateInfo info, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, info.FileName);
        try
        {
            using (var res = await _http.GetAsync(info.FileUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                res.EnsureSuccessStatusCode();
                await using var from = await res.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var to = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[128 * 1024];
                long done = 0;
                while (true)
                {
                    // A connection that goes silent must not leave the page saying "Downloading" forever.
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stall.CancelAfter(TimeSpan.FromSeconds(60));
                    int n = await from.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                    if (n == 0) break;
                    done += n;
                    if (done > info.Size) throw new InvalidDataException("The download is larger than it should be.");
                    hash.AppendData(buffer, 0, n);
                    await to.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    progress?.Report((double)done / info.Size);
                }
                if (done != info.Size) throw new InvalidDataException("The download stopped early.");
                if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download does not match the published checksum, so it was thrown away.");
            }
            return path;
        }
        catch
        {
            try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Starts the installer. The caller must quit right after: Setup waits for this copy to end, replaces it and opens the new one.</summary>
    public static void StartInstaller(string path)
    {
        var psi = new ProcessStartInfo(path) { UseShellExecute = false };
        foreach (var a in new[] { "/SILENT", "/NORESTART", "/UPDATE" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Setup did not start.");
    }

    /// <summary>Removes installers left from earlier updates.</summary>
    public void DeleteOldDownloads()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Debug.WriteLine("Old update not removed: " + e.Message); }
    }

    private static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
}
