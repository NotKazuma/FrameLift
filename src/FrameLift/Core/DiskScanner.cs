using System.Runtime.InteropServices;
using FrameLift.Native;

namespace FrameLift.Core;

public sealed record BigFile(string Path, long Bytes, DateTime Modified);
public sealed record FolderUse(string Path, long Bytes);
public sealed record DiskProgress(string Root, int Files, long Bytes);

public sealed record DiskReport(string Root, IReadOnlyList<FolderUse> Folders, IReadOnlyList<BigFile> BigFiles, int FilesSeen, long BytesSeen, bool Cancelled);

/// <summary>
/// Finds where a drive's space went: the biggest folders and the biggest single files. It only reads. Nothing here deletes anything,
/// and it never follows junctions or symbolic links, so a link cannot make the same data count twice or lead out of the drive.
/// </summary>
public static class DiskScanner
{
    /// <summary>Folders it does not walk: Windows' own files, the bin and the volume's restore data. Their space is not ours to suggest removing.</summary>
    private static readonly HashSet<string> SkippedAtRoot = new(StringComparer.OrdinalIgnoreCase)
    { "$Recycle.Bin", "System Volume Information", "Windows", "$WinREAgent", "Recovery", "$Windows.~BT", "$WINDOWS.~WS" };

    /// <param name="folderDepth">Folders are grouped this many levels below the drive root, so "D:\SteamLibrary\steamapps\common" is one row.</param>
    public static DiskReport Scan(string root, long minBigBytes, int topFiles, int topFolders, IProgress<DiskProgress>? progress, CancellationToken ct, int folderDepth = 3)
    {
        root = System.IO.Path.GetFullPath(root);
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var big = new List<BigFile>();
        int files = 0, nextReport = 0; long total = 0;
        var stack = new Stack<string>();
        stack.Push(root);
        int rootParts = Parts(root);

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) break;
            var dir = stack.Pop();
            DirectoryInfo di;
            IEnumerable<FileInfo> fs; IEnumerable<DirectoryInfo> ds;
            try { di = new DirectoryInfo(dir); fs = di.EnumerateFiles().ToList(); ds = di.EnumerateDirectories().ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }

            long here = 0;
            foreach (var f in fs)
            {
                if ((f.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                long len;
                try { len = f.Length; } catch (IOException) { continue; }
                here += len; files++; total += len;
                if (len >= minBigBytes) AddBig(big, new BigFile(f.FullName, len, f.LastWriteTime), topFiles);
            }
            if (here > 0)
            {
                var key = Truncate(dir, rootParts + folderDepth);
                sizes[key] = sizes.GetValueOrDefault(key) + here;
            }
            if (files >= nextReport) { progress?.Report(new DiskProgress(root, files, total)); nextReport = files + 2000; }

            foreach (var d in ds)
            {
                if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (Parts(dir) == rootParts && SkippedAtRoot.Contains(d.Name)) continue;
                stack.Push(d.FullName);
            }
        }

        var folders = sizes.OrderByDescending(kv => kv.Value).Take(topFolders).Select(kv => new FolderUse(kv.Key, kv.Value)).ToList();
        return new DiskReport(root, folders, big.OrderByDescending(b => b.Bytes).Take(topFiles).ToList(), files, total, ct.IsCancellationRequested);
    }

    private static void AddBig(List<BigFile> list, BigFile f, int top)
    {
        list.Add(f);
        // Keep the list from growing without bound: trim to the biggest `top` whenever it doubles.
        if (list.Count > top * 2) { list.Sort((a, b) => b.Bytes.CompareTo(a.Bytes)); list.RemoveRange(top, list.Count - top); }
    }

    private static int Parts(string path) => path.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>The first <paramref name="parts"/> segments of a path (the drive counts as one).</summary>
    private static string Truncate(string path, int parts)
    {
        var segs = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (segs.Length <= parts) return path.TrimEnd('\\');
        return string.Join("\\", segs.Take(parts));
    }
}

/// <summary>Moves a file to the Recycle Bin, so it can be restored. Refuses anything that belongs to Windows, installed programs or FrameLift.</summary>
public static class Recycler
{
    private static readonly HashSet<string> ProtectedNames = new(StringComparer.OrdinalIgnoreCase)
    { "pagefile.sys", "hiberfil.sys", "swapfile.sys", "NTUSER.DAT", "bootmgr", "BOOTNXT" };

    // Folders that hold installed software. Removing one file from inside corrupts the program or game, so the right move is to uninstall it.
    private static readonly string[] InstalledMarkers = { @"\steamapps\common\", @"\Epic Games\", @"\GOG Games\", @"\GOG Galaxy\Games\", @"\XboxGames\", @"\WindowsApps\" };

    /// <summary>True for files inside an installed game or program (a launcher's game folder, Program Files, Windows). Not offered for removal; uninstall instead.</summary>
    public static bool IsInstalledSoftware(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path); } catch (Exception) { return false; }
        if (InstalledMarkers.Any(m => full.Contains(m, StringComparison.OrdinalIgnoreCase))) return true;
        foreach (var g in new[] { Environment.GetFolderPath(Environment.SpecialFolder.Windows), Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                  Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) })
            if (!string.IsNullOrEmpty(g) && Under(full.TrimEnd('\\'), g)) return true;
        return false;
    }

    public static bool IsProtected(string path)
    {
        string full;
        try { full = System.IO.Path.GetFullPath(path).TrimEnd('\\'); } catch (Exception) { return true; }
        if (IsInstalledSoftware(full)) return true;
        if (System.IO.Path.GetPathRoot(full)!.TrimEnd('\\').Equals(full, StringComparison.OrdinalIgnoreCase)) return true;
        if (ProtectedNames.Contains(System.IO.Path.GetFileName(full))) return true;

        string[] guarded =
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FrameLift"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NVIDIA Corporation"),
        };
        foreach (var g in guarded)
            if (!string.IsNullOrEmpty(g) && Under(full, g)) return true;
        // Every drive's bin and restore data, wherever the drive letter is.
        var rootLess = full[System.IO.Path.GetPathRoot(full)!.Length..];
        if (rootLess.StartsWith("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) || rootLess.StartsWith("System Volume Information", StringComparison.OrdinalIgnoreCase)) return true;

        try
        {
            var attr = File.GetAttributes(full);
            if ((attr & (FileAttributes.System | FileAttributes.ReparsePoint)) != 0) return true;
        }
        catch (Exception) { return true; }
        return false;
    }

    private static bool Under(string path, string folder) =>
        path.Equals(folder.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || path.StartsWith(folder.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends one file to the Recycle Bin. A file too big for the bin makes Windows ask before it is deleted for good. Throws if protected.</summary>
    public static bool Send(string file)
    {
        if (IsProtected(file)) throw new InvalidOperationException("That file belongs to Windows, an installed program or FrameLift, so it is not offered for removal.");
        if (!File.Exists(file)) return false;
        var op = new NativeMethods.SHFILEOPSTRUCT
        {
            wFunc = NativeMethods.FO_DELETE,
            pFrom = file + "\0",                       // the shell wants a double-null-terminated list
            fFlags = (ushort)(NativeMethods.FOF_ALLOWUNDO | NativeMethods.FOF_WANTNUKEWARNING),
        };
        int rc = NativeMethods.SHFileOperation(ref op);
        return rc == 0 && op.fAnyOperationsAborted == 0 && !File.Exists(file);
    }
}
