using System.Diagnostics;

namespace FrameLift.Core;

/// <summary>A running app that has a window the user can see. <see cref="Title"/> is the window title.</summary>
public sealed record AppWindow(int Pid, string Name, string Title, string Path = "");

/// <summary>
/// Which apps the user can pick to boost by hand, and which remembered ("always boost") apps are running now.
/// Selection rules are pure so they can be tested; <see cref="Snapshot"/> is the only part that touches Windows.
/// </summary>
public static class BoostTargets
{
    /// <summary>The apps to offer in the picker, in the order they should be shown.</summary>
    /// <param name="neverOffer">Names (no .exe) that must not be offered, e.g. the shell and FrameLift itself.</param>
    public static IReadOnlyList<AppWindow> Candidates(IEnumerable<AppWindow> windows, int ownPid, ISet<string> neverOffer)
    {
        // TODO(human): decide what belongs in the picker and how it is ordered.
        // Placeholder behaviour: every windowed app except FrameLift itself and the names in neverOffer, sorted by name.
        return windows
            .Where(w => w.Pid != ownPid && !neverOffer.Contains(GameDetector.Normalize(w.Name)))
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>The first running app whose name is in the user's "always boost" list, or null.</summary>
    public static AppWindow? FindPinned(IEnumerable<AppWindow> windows, IEnumerable<string> pinned)
    {
        var set = new HashSet<string>(pinned.Select(GameDetector.Normalize), StringComparer.OrdinalIgnoreCase);
        if (set.Count == 0) return null;
        return windows.FirstOrDefault(w => set.Contains(GameDetector.Normalize(w.Name)));
    }

    private static string SafePath(Process p)
    {
        try { return p.MainModule?.FileName ?? ""; }
        catch (Exception) { return ""; } // protected process or a 32/64-bit mismatch: the GPU setting just won't be offered
    }

    public static List<AppWindow> Snapshot()
    {
        var list = new List<AppWindow>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.MainWindowHandle != IntPtr.Zero && p.MainWindowTitle.Length > 0)
                    list.Add(new AppWindow(p.Id, p.ProcessName, p.MainWindowTitle, SafePath(p)));
            }
            catch (Exception) { /* protected or exited */ }
            finally { p.Dispose(); }
        }
        return list;
    }
}
