using FrameLift.Native;

namespace FrameLift.Core;

/// <param name="Roots">Folders to empty. A "*" inside a path matches any one folder name there (every browser profile, every Steam library).</param>
/// <param name="Group">Heading it is listed under.</param>
/// <param name="DefaultOn">Ticked at first. Off for things that cost something to rebuild or that are only sometimes junk.</param>
/// <param name="MinAgeDays">Only files not changed for this many days are removed. 0 means any age.</param>
public sealed record CleanupCategory(string Id, string Title, string Description, IReadOnlyList<string> Roots, bool RecycleBin = false)
{
    public string Group { get; init; } = "Windows";
    public bool DefaultOn { get; init; } = true;
    public int MinAgeDays { get; init; }
}

public sealed record ScanResult(CleanupCategory Category, long Bytes, int Files);

public static class CleanupCatalog
{
    public static IReadOnlyList<CleanupCategory> Build() => Build(SafeLibraries());

    private static IReadOnlyList<string> SafeLibraries()
    {
        try { return SteamLocator.LibraryFolders(SteamLocator.SteamRoot()); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <param name="steamLibraries">Every Steam "steamapps" folder, on any drive.</param>
    public static IReadOnlyList<CleanupCategory> Build(IReadOnlyList<string> steamLibraries)
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        string steam = SteamLocator.SteamRoot();
        IReadOnlyList<string> PerLibrary(string sub) => steamLibraries.Select(l => Path.Combine(l, sub)).ToList();
        string[] Browser(string userData) => new[] { "Cache", "Code Cache", "GPUCache" }.Select(s => Path.Combine(userData, "*", s)).ToArray();

        return new CleanupCategory[]
        {
            // ---- Windows ----
            new("temp-user", "User temp files", "Leftovers from apps and installers in your temp folder.", new[] { Path.GetTempPath() }),
            new("temp-win", "Windows temp files", "System temp files that are safe to delete.", new[] { Path.Combine(win, "Temp") }),
            new("thumbs", "Thumbnail cache", "Explorer rebuilds it as needed.", new[] { Path.Combine(local, @"Microsoft\Windows\Explorer") }),
            new("wu-cache", "Windows Update downloads", "Already-installed update files.", new[] { Path.Combine(win, @"SoftwareDistribution\Download") }),
            new("do-cache", "Delivery Optimization cache", "Update pieces Windows keeps to share with other PCs. Rebuilt if needed.",
                new[] { Path.Combine(win, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache") }),
            new("win-logs", "Old Windows servicing logs", "Update and repair logs older than two weeks.", new[] { Path.Combine(win, @"Logs\CBS") }) { MinAgeDays = 14 },
            new("crash", "Crash dumps and error reports", "Memory dumps from crashed apps and Windows.",
                new[] { Path.Combine(local, "CrashDumps"), Path.Combine(common, @"Microsoft\Windows\WER\ReportArchive"),
                        Path.Combine(common, @"Microsoft\Windows\WER\ReportQueue"), Path.Combine(win, "Minidump"), Path.Combine(win, "LiveKernelReports") }),
            new("recycle", "Recycle Bin", "Everything you already deleted, on every drive.", Array.Empty<string>(), RecycleBin: true),

            // ---- Graphics ----
            new("shaders", "Shader caches", "Rebuilt by games and drivers; the first launch after may stutter once.",
                new[] { Path.Combine(local, "D3DSCache"), Path.Combine(local, @"NVIDIA\DXCache"), Path.Combine(local, @"NVIDIA\GLCache"),
                        Path.Combine(local, @"AMD\DxCache"), Path.Combine(common, @"NVIDIA Corporation\NV_Cache") }) { Group = "Graphics" },

            // ---- Browsers: caches only. Bookmarks, passwords, logins and history are never touched. ----
            new("chrome", "Chrome cache", "Pages and images saved for speed. Sites load a little slower once. Your logins stay.",
                Browser(Path.Combine(local, @"Google\Chrome\User Data"))) { Group = "Browsers" },
            new("edge", "Edge cache", "Pages and images saved for speed. Your logins stay.",
                Browser(Path.Combine(local, @"Microsoft\Edge\User Data"))) { Group = "Browsers" },
            new("brave", "Brave cache", "Pages and images saved for speed. Your logins stay.",
                Browser(Path.Combine(local, @"BraveSoftware\Brave-Browser\User Data"))) { Group = "Browsers" },
            new("firefox", "Firefox cache", "Pages and images saved for speed. Your logins stay.",
                new[] { Path.Combine(local, @"Mozilla\Firefox\Profiles\*\cache2"), Path.Combine(local, @"Mozilla\Firefox\Profiles\*\startupCache") }) { Group = "Browsers" },

            // ---- Apps ----
            new("discord", "Discord cache", "Images and files Discord saved. Re-downloaded when you scroll back.",
                new[] { "Cache", "Code Cache", "GPUCache" }.Select(s => Path.Combine(roaming, "discord", s)).ToArray()) { Group = "Apps" },
            new("vscode", "VS Code cache", "Compiled caches and logs. Rebuilt on next start.",
                new[] { "Cache", "CachedData", "Code Cache", "GPUCache", "logs" }.Select(s => Path.Combine(roaming, "Code", s)).ToArray()) { Group = "Apps" },
            new("spotify", "Spotify cache", "Streaming cache. Your offline downloads are kept.", new[] { Path.Combine(local, @"Spotify\Storage") }) { Group = "Apps" },
            new("epic", "Epic Games Launcher cache", "Launcher web cache and download leftovers.",
                new[] { Path.Combine(local, @"EpicGamesLauncher\Saved\webcache*"), Path.Combine(common, @"Epic\EpicGamesLauncher\VaultCache") }) { Group = "Apps" },

            // ---- Steam (every library, on every drive) ----
            new("steam-junk", "Steam logs, crash dumps and web cache", "Housekeeping files. Steam recreates what it needs.",
                new[] { Path.Combine(steam, "logs"), Path.Combine(steam, "dumps"), Path.Combine(steam, @"appcache\httpcache") }) { Group = "Steam" },
            new("steam-shader", "Steam shader caches (all drives)", "Compiled shaders for each game. Games stutter once while they rebuild.",
                PerLibrary("shadercache")) { Group = "Steam", DefaultOn = false },
            new("steam-partial", "Steam unfinished downloads (all drives)", "Half-downloaded game files. Removing them makes Steam start those downloads over.",
                PerLibrary("downloading").Concat(PerLibrary("temp")).ToList()) { Group = "Steam", DefaultOn = false },

            // ---- Developer tools: harmless, but they make the next install or build slower and need the network ----
            new("npm", "npm cache", "Downloaded packages. Fetched again on the next install.", new[] { Path.Combine(local, "npm-cache") }) { Group = "Developer tools", DefaultOn = false },
            new("pip", "pip cache", "Downloaded Python packages.", new[] { Path.Combine(local, @"pip\Cache") }) { Group = "Developer tools", DefaultOn = false },
            new("nuget", "NuGet web cache", "Downloaded .NET package data.", new[] { Path.Combine(local, @"NuGet\v3-cache") }) { Group = "Developer tools", DefaultOn = false },
        };
    }
}

public sealed class CleanupService
{
    // Only files matching these are deleted from the thumbnail folder (it also holds other Explorer data).
    private static bool Eligible(CleanupCategory c, string file)
    {
        if (c.Id == "thumbs")
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase) && !name.StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (c.MinAgeDays > 0)
        {
            try { if (DateTime.UtcNow - File.GetLastWriteTimeUtc(file) < TimeSpan.FromDays(c.MinAgeDays)) return false; }
            catch (Exception) { return false; }
        }
        return true;
    }

    public ScanResult Scan(CleanupCategory c)
    {
        long bytes = 0; int files = 0;
        if (c.RecycleBin)
        {
            var info = new NativeMethods.SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<NativeMethods.SHQUERYRBINFO>() };
            if (NativeMethods.SHQueryRecycleBin(null, ref info) == 0) { bytes = info.i64Size; files = (int)info.i64NumItems; }
            return new ScanResult(c, bytes, files);
        }
        foreach (var root in ExpandRoots(c.Roots))
            foreach (var f in Enumerate(root))
            {
                if (!Eligible(c, f)) continue;
                try { bytes += new FileInfo(f).Length; files++; } catch (Exception) { }
            }
        return new ScanResult(c, bytes, files);
    }

    /// <summary>Deletes what it can; files in use are skipped. Returns bytes freed.</summary>
    public long Clean(CleanupCategory c)
    {
        if (c.RecycleBin)
        {
            var before = Scan(c).Bytes;
            NativeMethods.SHEmptyRecycleBin(IntPtr.Zero, null,
                NativeMethods.SHERB_NOCONFIRMATION | NativeMethods.SHERB_NOPROGRESSUI | NativeMethods.SHERB_NOSOUND);
            return before;
        }
        long freed = 0;
        foreach (var root in ExpandRoots(c.Roots))
        {
            foreach (var f in Enumerate(root))
            {
                if (!Eligible(c, f)) continue;
                try
                {
                    long len = new FileInfo(f).Length;
                    File.Delete(f);
                    freed += len;
                }
                catch (Exception) { /* in use or access denied */ }
            }
            DeleteEmptyDirs(root, isRoot: true);
        }
        return freed;
    }

    /// <summary>
    /// Turns paths with "*" into the real folders they match. Each "*" stands for exactly one folder name, so
    /// <c>User Data\*\Cache</c> becomes the Cache folder of every browser profile. Only folders that exist are returned.
    /// </summary>
    public static IEnumerable<string> ExpandRoots(IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            if (!root.Contains('*')) { yield return root; continue; }
            foreach (var hit in Expand(root.Split('\\')))
                yield return hit;
        }
    }

    private static IEnumerable<string> Expand(string[] parts)
    {
        var current = new List<string> { parts[0] + "\\" };
        for (int i = 1; i < parts.Length; i++)
        {
            var next = new List<string>();
            foreach (var basePath in current)
            {
                if (!parts[i].Contains('*')) { next.Add(Path.Combine(basePath, parts[i])); continue; }
                string[] hits;
                try { hits = Directory.GetDirectories(basePath, parts[i]); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                next.AddRange(hits);
            }
            current = next;
        }
        return current.Where(Directory.Exists);
    }

    /// <summary>Every file under <paramref name="root"/>, never following junctions or symlinks out of it.</summary>
    public static IEnumerable<string> Enumerate(string root)
    {
        if (!IsSafeRoot(root) || !Directory.Exists(root)) yield break;
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
            catch (Exception) { continue; }
            foreach (var f in files)
            {
                if (IsReparse(f)) continue;
                yield return f;
            }
            foreach (var d in dirs)
                if (!IsReparse(d)) stack.Push(d);
        }
    }

    private static void DeleteEmptyDirs(string dir, bool isRoot)
    {
        string[] subs;
        try { subs = Directory.GetDirectories(dir); } catch (Exception) { return; }
        foreach (var d in subs)
            if (!IsReparse(d)) DeleteEmptyDirs(d, false);
        if (isRoot) return;
        try { if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir); } catch (Exception) { }
    }

    private static bool IsReparse(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch (Exception) { return true; }
    }

    /// <summary>Refuses drive roots and anything too shallow to be a cache folder.</summary>
    public static bool IsSafeRoot(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return false;
        var full = Path.GetFullPath(root).TrimEnd('\\');
        if (Path.GetPathRoot(full)!.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase)) return false;
        return full.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length >= 3;
    }
}
