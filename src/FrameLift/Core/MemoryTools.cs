using System.Diagnostics;
using FrameLift.Native;

namespace FrameLift.Core;

/// <summary>An app and how much RAM it holds. <see cref="Title"/> is its window title, empty for background processes.</summary>
/// <param name="CommitMb">Memory the app has promised itself (private bytes), whether in RAM or pushed out to the pagefile. 0 when unknown.</param>
public sealed record ProcMem(int Pid, string Name, string Title, long WorkingSetMb, long CommitMb = 0)
{
    /// <summary>The honest size of its footprint: what it uses in RAM plus what Windows has had to push out for it.</summary>
    public long FootprintMb => Math.Max(WorkingSetMb, CommitMb);
}

/// <summary>What one "Clean RAM" pass did, in numbers that can be shown to the user.</summary>
/// <param name="ModifiedFlushedMb">Changed pages written to disk, so that RAM became reusable (deep clean only).</param>
public sealed record CleanResult(int Trimmed, long FreedMb, bool StandbyPurged, long ModifiedFlushedMb = 0, long FreeBeforeMb = 0, long FreeAfterMb = 0, bool Deep = false);

/// <summary>Reads and trims per-process memory. A seam, so the cleaning logic can be tested without touching real processes.</summary>
public interface IProcessMemory
{
    IReadOnlyList<ProcMem> Snapshot();
    /// <summary>Asks the process to give back RAM it is not using right now. Returns false when Windows refused.</summary>
    bool Trim(int pid);
    /// <summary>Politely asks the app to close (like pressing its X). Never kills. False when it has no window to ask.</summary>
    bool RequestClose(int pid);
}

public sealed class SystemProcessMemory : IProcessMemory
{
    public IReadOnlyList<ProcMem> Snapshot()
    {
        var list = new List<ProcMem>();
        int session = Process.GetCurrentProcess().SessionId;
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.SessionId != session) continue;
                list.Add(new ProcMem(p.Id, p.ProcessName, p.MainWindowHandle != IntPtr.Zero ? p.MainWindowTitle : "", p.WorkingSet64 / (1024 * 1024),
                    p.PrivateMemorySize64 / (1024 * 1024)));
            }
            catch (Exception) { /* protected or exited */ }
            finally { p.Dispose(); }
        }
        return list;
    }

    public bool Trim(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_SET_QUOTA | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return false;
        try { return NativeMethods.EmptyWorkingSet(h); }
        finally { NativeMethods.CloseHandle(h); }
    }

    public bool RequestClose(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return p.CloseMainWindow(); }
        catch (Exception) { return false; }
    }
}

public static class MemoryHogs
{
    /// <summary>Never offered for closing or trimming: the shell, security software, anti-cheat, overlays, FrameLift itself.</summary>
    public static bool IsProtected(string name) =>
        GameBoost.NeverTouch.Contains(name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);

    /// <summary>The biggest RAM users the user could reasonably close, largest first. Protected and tiny ones are left out.</summary>
    public static IReadOnlyList<ProcMem> Top(IEnumerable<ProcMem> procs, int ownPid, int protectPid, int take = 12, long minMb = 80) =>
        procs.Where(p => p.Pid != ownPid && p.Pid != protectPid && p.FootprintMb >= minMb && !IsProtected(p.Name))
             .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)          // a browser is dozens of processes: show it once
             .Select(g => new ProcMem(g.OrderByDescending(p => p.FootprintMb).First().Pid, g.Key,
                                      g.Select(p => p.Title).FirstOrDefault(t => t.Length > 0) ?? "",
                                      g.Sum(p => p.WorkingSetMb), g.Sum(p => p.CommitMb)))
             // Ranked by footprint, not just RAM: an app that Windows has pushed out to the pagefile still weighs on the PC.
             .OrderByDescending(p => p.FootprintMb).Take(take).ToList();
}

/// <summary>Plain-language findings about the PC's memory, most important first. Empty when nothing needs saying.</summary>
public static class MemoryAdvice
{
    public static IReadOnlyList<string> For(MemoryStatus? s, MemoryPressure? p)
    {
        var tips = new List<string>();
        if (p is { PagefileUsedMb: long used, PagefileMb: > 0 } && p.PagefileUsedPercent >= 80)
            tips.Add($"Windows has pushed about {used:N0} MB of memory out to the pagefile ({p.PagefileUsedPercent}% full). That memory is slow to get back, so apps and games stutter when they need it. " +
                     "Cleaning the cache cannot undo this: close the biggest apps below, or add RAM.");
        if (p is { CommitPercent: >= 85 })
            tips.Add($"Apps have promised {p.CommittedMb:N0} of the {p.CommitLimitMb:N0} MB Windows can back. Near that limit, programs start failing to allocate memory. Close something big.");
        else if (p is not null && p.CommittedMb > p.RamMb)
            tips.Add($"Apps have promised {p.CommittedMb:N0} MB, more than the {p.RamMb:N0} MB of RAM you have, so part of it lives in the pagefile on disk.");
        if (s is { ModifiedMb: >= 1024 })
            tips.Add($"{s.ModifiedMb:N0} MB of changed data is still waiting to be written to disk. Windows cannot reuse that memory until it is. Deep clean writes it out now.");
        return tips;
    }
}

/// <summary>
/// "Clean RAM". Standard: trim the working sets of ordinary apps, then free the standby list. Deep adds a step in between: write
/// the modified list to disk, because those pages cannot be reused until they are written, and in a game that wait shows up as a stall.
/// The order matters: trimming pushes pages to the modified and standby lists, flushing turns modified pages into standby, and the final
/// purge frees all of it at once. This gives memory back right now; apps take what they need again, so it helps most before launching
/// a game, not as something to run all day.
/// </summary>
public sealed class RamCleaner
{
    private readonly IProcessMemory _procs;
    private readonly IMemoryApi _mem;
    private readonly Action<int> _sleep;

    public RamCleaner(IProcessMemory procs, IMemoryApi mem, Action<int>? sleep = null)
    {
        _procs = procs; _mem = mem; _sleep = sleep ?? Thread.Sleep;
    }

    public CleanResult Clean(int ownPid, int protectPid, bool deep = false)
    {
        var before = _mem.Read();
        int trimmed = 0;
        foreach (var p in _procs.Snapshot())
        {
            if (p.Pid == ownPid || p.Pid == protectPid || MemoryHogs.IsProtected(p.Name)) continue;
            if (_procs.Trim(p.Pid)) trimmed++;
        }
        if (deep && _mem.FlushModified()) _sleep(1200); // the write to disk takes a moment; purging first would free less
        bool purged = _mem.PurgeStandby();
        var after = _mem.Read();
        // Free RAM is what the user feels; standby counts as available but is also what we just emptied, so compare free only.
        long freed = before is not null && after is not null ? Math.Max(0, after.FreeMb - before.FreeMb) : 0;
        long flushed = deep && before is not null && after is not null ? Math.Max(0, before.ModifiedMb - after.ModifiedMb) : 0;
        return new CleanResult(trimmed, freed, purged, flushed, before?.FreeMb ?? 0, after?.FreeMb ?? 0, deep);
    }
}
