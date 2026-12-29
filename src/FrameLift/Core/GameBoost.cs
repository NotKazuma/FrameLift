using System.Diagnostics;
using System.Runtime.InteropServices;
using FrameLift.Native;

namespace FrameLift.Core;

public sealed record ProcInfo(int Pid, string Name, int SessionId, ProcessPriorityClass Priority);

/// <param name="ModifiedMb">Pages changed in RAM but not yet written to disk. Windows must write them out before it can reuse that memory.</param>
public sealed record MemoryStatus(long StandbyMb, long FreeMb, long TotalMb, long ModifiedMb = 0);

/// <summary>How far the PC has promised more memory than it has. Committed above RAM size means Windows is leaning on the pagefile.</summary>
/// <param name="PagefileUsedPercent">Share of the pagefile in use, or null when the counter could not be read.</param>
public sealed record MemoryPressure(long CommittedMb, long CommitLimitMb, long RamMb, int? PagefileUsedPercent)
{
    public long PagefileMb => Math.Max(0, CommitLimitMb - RamMb);
    public long? PagefileUsedMb => PagefileUsedPercent is int p ? PagefileMb * p / 100 : null;
    public int CommitPercent => CommitLimitMb == 0 ? 0 : (int)(CommittedMb * 100 / CommitLimitMb);
}

public interface IMemoryApi
{
    MemoryStatus? Read();
    bool PurgeStandby();

    // The deeper memory-list commands. Defaults keep older fakes working: "not supported".
    /// <summary>Writes changed pages to disk now, so that RAM becomes reusable instead of waiting on a write later.</summary>
    bool FlushModified() => false;
    /// <summary>Frees only the standby pages Windows ranks least likely to be needed again, keeping the useful cache.</summary>
    bool PurgeLowPriorityStandby() => false;
    MemoryPressure? Pressure() => null;
}

public sealed class SystemMemoryApi : IMemoryApi
{
    private bool _privileged;

    private bool EnsurePrivilege()
    {
        if (_privileged) return true;
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), 0x28, out var tok)) return false;
        try
        {
            if (!NativeMethods.LookupPrivilegeValue(null, "SeProfileSingleProcessPrivilege", out var luid)) return false;
            var tp = new NativeMethods.TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = 2 };
            NativeMethods.AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            _privileged = Marshal.GetLastWin32Error() == 0;
        }
        finally { NativeMethods.CloseHandle(tok); }
        return _privileged;
    }

    public MemoryStatus? Read()
    {
        // SYSTEM_MEMORY_LIST_INFORMATION: Zero, Free, Modified, ModifiedNoWrite, Bad, PageCountByPriority[8], ...
        const int size = 256;
        var buf = Marshal.AllocHGlobal(size);
        try
        {
            if (NativeMethods.NtQuerySystemInformation(NativeMethods.SystemMemoryListInformation, buf, size, out _) != 0)
                return null;
            long page = Environment.SystemPageSize, ptr = IntPtr.Size;
            long Get(int i) => Marshal.ReadIntPtr(buf, (int)(i * ptr)).ToInt64();
            long standby = 0;
            for (int i = 5; i < 13; i++) standby += Get(i);
            long free = Get(0) + Get(1);
            long modified = Get(2) + Get(3);
            long total = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
            return new MemoryStatus(standby * page / (1024 * 1024), free * page / (1024 * 1024), total, modified * page / (1024 * 1024));
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    private bool Command(int command)
    {
        if (!EnsurePrivilege()) return false;
        var buf = Marshal.AllocHGlobal(4);
        try
        {
            Marshal.WriteInt32(buf, command);
            return NativeMethods.NtSetSystemInformation(NativeMethods.SystemMemoryListInformation, buf, 4) == 0;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public bool PurgeStandby() => Command(NativeMethods.MemoryPurgeStandbyList);
    public bool FlushModified() => Command(NativeMethods.MemoryFlushModifiedList);
    public bool PurgeLowPriorityStandby() => Command(NativeMethods.MemoryPurgeLowPriorityStandbyList);

    private System.Diagnostics.PerformanceCounter? _pagefile;
    private bool _pagefileFailed;

    public MemoryPressure? Pressure()
    {
        if (!NativeMethods.GetPerformanceInfo(out var pi, Marshal.SizeOf<NativeMethods.PERFORMANCE_INFORMATION>())) return null;
        long page = (long)pi.PageSize, mb = 1024 * 1024;
        int? pfPercent = null;
        if (!_pagefileFailed)
            try
            {
                _pagefile ??= new System.Diagnostics.PerformanceCounter("Paging File", "% Usage", "_Total", readOnly: true);
                pfPercent = (int)Math.Round(_pagefile.NextValue());
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException) { _pagefileFailed = true; }
        return new MemoryPressure((long)pi.CommitTotal * page / mb, (long)pi.CommitLimit * page / mb, (long)pi.PhysicalTotal * page / mb, pfPercent);
    }
}

/// <summary>
/// One Game Boost session: High Performance power plan, game at High priority, background apps lowered,
/// standby RAM purged. Everything is journaled under the owner "boost" so it can always be undone.
/// </summary>
public sealed class GameBoost
{
    public const string Owner = "boost";

    // Never lowered, whatever the user does: the shell, security software, anti-cheat, and capture/overlay tools.
    internal static readonly HashSet<string> NeverTouch = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "dwm", "csrss", "winlogon", "wininit", "services", "lsass", "smss", "svchost", "system", "idle",
        "sihost", "taskhostw", "fontdrvhost", "ctfmon", "audiodg", "searchhost", "startmenuexperiencehost", "shellexperiencehost",
        "msmpeng", "nissrv", "securityhealthservice", "securityhealthsystray",
        "easyanticheat", "easyanticheat_eos", "beservice", "battleye", "vgc", "vgtray", "faceitclient", "eaanticheat",
        "obs64", "obs32", "nvcontainer", "nvdisplay.container", "nvidia share", "rtss", "msiafterburner", "dsound",
        "steam", "steamwebhelper", "discord", "voicemeeter", "voicemeeterpro", "razer synapse", "lghub", "icue",
        "framelift", "stutterfix", "thermalguard",
    };

    // Chat and voice apps. Boost never lowers these, and while boosting it lifts them a step: a game at High priority takes CPU time from
    // anything at Normal, and on a four-core laptop a voice call or its window is the first thing to stutter.
    internal static readonly HashSet<string> CommsApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord", "discordptb", "discordcanary", "teams", "ms-teams", "zoom", "skype", "slack", "telegram", "whatsapp", "signal",
        "mumble", "ts3client_win64", "teamspeak", "spotify", "losslessscaling",
    };

    private readonly HashSet<int> _raised = new();
    private readonly Func<IEnumerable<ProcInfo>> _snapshot;

    /// <summary>Chat apps that are still at Normal priority and not yet lifted. Pure, so it can be tested without real processes.</summary>
    public static IReadOnlyList<ProcInfo> SelectComms(IEnumerable<ProcInfo> procs, int userSession, int ownPid, ISet<int> alreadyRaised) =>
        procs.Where(p => p.SessionId == userSession && p.Pid != ownPid && p.Priority == ProcessPriorityClass.Normal &&
                         !alreadyRaised.Contains(p.Pid) && CommsApps.Contains(Normalize(p.Name))).ToList();

    private readonly IProcessOps _ops;
    private readonly IPower _power;
    private readonly IMemoryApi _mem;
    private readonly Journal _journal;
    private readonly Reverter _reverter;
    private readonly Func<AppConfig> _cfg;
    private readonly HeatGuard? _heat;
    private readonly EfficiencyTuner? _tuner;
    private readonly Func<DateTime> _now;
    private readonly HashSet<int> _suppressed = new();
    private DateTime _lastPurge = DateTime.MinValue;

    public bool Active { get; private set; }
    public int GamePid { get; private set; }
    public string? GameName { get; private set; }
    public int SuppressedCount => _suppressed.Count;
    public long FreedMb { get; private set; }
    /// <summary>How many times standby memory was freed during this session, including the one at the start.</summary>
    public int Purges { get; private set; }
    /// <summary>What Cool Boost could not change this session, or null.</summary>
    public string? EfficiencyNote => _tuner?.Note;

    /// <summary>
    /// Background services that are paused while boosting and started again afterwards. Only services that are running when
    /// Boost starts are touched, and none of them is a protected service (a test checks that).
    /// </summary>
    public static readonly IReadOnlyList<string> PausableServices = new[]
    {
        "WSearch",  // Windows Search indexer: constant disk and CPU use while it indexes
        "DoSvc",    // Delivery Optimization: uploads and downloads Windows update pieces in the background
        "DiagTrack" // Connected User Experiences and Telemetry
    };

    private readonly IServiceRunner? _svc;
    /// <summary>How many background services were paused for this session.</summary>
    public int PausedServices { get; private set; }

    public GameBoost(IProcessOps ops, IPower power, IMemoryApi mem, Journal journal, Reverter reverter, Func<AppConfig> cfg,
        HeatGuard? heat = null, Func<DateTime>? now = null, EfficiencyTuner? tuner = null, IServiceRunner? svc = null,
        Func<IEnumerable<ProcInfo>>? snapshot = null)
    {
        _snapshot = snapshot ?? (() => Snapshot());
        _ops = ops; _power = power; _mem = mem; _journal = journal; _reverter = reverter; _cfg = cfg;
        _heat = heat;
        _tuner = tuner;
        _svc = svc;
        _now = now ?? (() => DateTime.UtcNow);
    }

    private void PauseServices()
    {
        PausedServices = 0;
        if (_svc is null) return;
        foreach (var name in PausableServices)
        {
            if (TweakCatalog.ProtectedServices.Contains(name) || !_svc.IsRunning(name)) continue;
            // Journal first, same rule as everything else: a crash after this line restarts the service, never leaves it off.
            _journal.Add(new JournalEntry { Owner = Owner, Kind = EntryKind.ServiceRunning, Name = name });
            if (_svc.Stop(name)) PausedServices++;
        }
    }

    private static string Normalize(string n) => n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;

    /// <summary>Pure selection of what to lower, separated from the Win32 calls so it is testable.</summary>
    public static IReadOnlyList<ProcInfo> Select(IEnumerable<ProcInfo> procs, int gamePid, int foregroundPid,
        int ownPid, int userSession, ISet<string> userAllow) =>
        procs.Where(p =>
            p.Pid != gamePid && p.Pid != foregroundPid && p.Pid != ownPid &&
            p.SessionId == userSession &&
            p.Priority == ProcessPriorityClass.Normal &&
            !NeverTouch.Contains(Normalize(p.Name)) && !CommsApps.Contains(Normalize(p.Name)) &&
            !userAllow.Contains(Normalize(p.Name))).ToList();

    public static List<ProcInfo> Snapshot()
    {
        var list = new List<ProcInfo>();
        foreach (var p in Process.GetProcesses())
        {
            try { list.Add(new ProcInfo(p.Id, p.ProcessName, p.SessionId, p.PriorityClass)); }
            catch (Exception) { /* protected or exited: not ours to touch */ }
            finally { p.Dispose(); }
        }
        return list;
    }

    /// <param name="game">The game to raise, or null for a manual boost with no specific game.</param>
    public void Start(RunningProc? game)
    {
        if (Active) return;
        Active = true;
        var cfg = _cfg();
        _suppressed.Clear();
        _raised.Clear();
        FreedMb = 0;
        Purges = 0;
        _lastPurge = DateTime.MinValue;

        if (cfg.BoostSwitchPowerPlan)
        {
            var current = _power.GetActiveScheme();
            // Already on Ultimate/High/custom performance plan: switching could only make it weaker.
            var target = _power.IsPerformancePlan(current) ? current : _power.EnsureScheme(TweakCatalog.HighPerformance);
            if (current != target)
            {
                _journal.Add(new JournalEntry { Owner = Owner, Kind = EntryKind.PowerPlan, Data = current.ToString() });
                _power.SetActiveScheme(target);
            }
        }

        // After the plan switch, so Cool Boost tunes the plan the game will actually run on.
        if (cfg.BoostEfficiency) _tuner?.Apply(cfg);

        if (cfg.BoostPauseServices) PauseServices();

        if (game is not null)
        {
            var ticks = _ops.GetStartTicks(game.Pid);
            if (ticks != 0)
            {
                try
                {
                    var orig = _ops.GetPriority(game.Pid);
                    _journal.Add(new JournalEntry
                    {
                        Owner = Owner, Kind = EntryKind.Process, Pid = game.Pid, StartTicks = ticks, Data = orig.ToString(),
                    });
                    _ops.SetPriority(game.Pid, ProcessPriorityClass.High); // never Realtime: it can starve input and audio
                    if (cfg.BoostHighQos) _ops.SetHighQos(game.Pid); // undone with the priority: the journal entry above resets QoS too
                    GamePid = game.Pid;
                    GameName = game.Name;
                }
                catch (Exception) { /* exited or access denied */ }
            }
        }

        Suppress();

        if (cfg.BoostPurgeMemory)
        {
            var before = _mem.Read();
            if (_mem.PurgeStandby())
            {
                if (before is not null) FreedMb = before.StandbyMb;
                Purges++;
                _lastPurge = _now();
            }
        }

        _heat?.Begin(GamePid);
    }

    /// <summary>
    /// Call periodically while active: lowers newly started background apps and, when standby memory has grown large
    /// and free memory is low, frees it again (at most once per cooldown). Returns how many apps were lowered.
    /// </summary>
    public int Tick()
    {
        if (!Active) return 0;
        int n = Suppress();
        if (_cfg().BoostPurgeMemory) MaybePurge();
        return n;
    }

    private void MaybePurge()
    {
        var cfg = _cfg();
        var now = _now();
        if ((now - _lastPurge).TotalSeconds < cfg.StandbyCooldownSeconds) return;
        var s = _mem.Read();
        if (s is null || s.StandbyMb < cfg.StandbyThresholdMb || s.FreeMb >= cfg.FreeBelowMb) return;

        // Gentle first: drop only the cache Windows ranks least likely to be needed again, which keeps what the game is still reading.
        // Only if memory is still short afterwards, take the rest.
        bool low = _mem.PurgeLowPriorityStandby();
        var mid = low ? _mem.Read() ?? s : s;
        bool full = false;
        if (mid.FreeMb < cfg.FreeBelowMb && mid.StandbyMb >= cfg.StandbyThresholdMb) full = _mem.PurgeStandby();
        if (!low && !full) return;

        _lastPurge = now;
        Purges++;
        if (full) FreedMb += s.StandbyMb;
        else if (_mem.Read() is { } end) FreedMb += Math.Max(0, s.StandbyMb - end.StandbyMb);
    }

    private int Suppress()
    {
        using var self = Process.GetCurrentProcess();
        var allow = new HashSet<string>(_cfg().Ignored.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        var all = _snapshot().ToList();
        var targets = Select(all, GamePid, WindowProbe.ForegroundPid(), Environment.ProcessId, self.SessionId, allow)
            .Where(t => !_suppressed.Contains(t.Pid)).ToList();

        if (_cfg().BoostKeepComms) RaiseComms(all, self.SessionId);

        int n = 0;
        foreach (var t in targets)
        {
            var ticks = _ops.GetStartTicks(t.Pid);
            if (ticks == 0) continue;
            // Journal first: a crash between the save and the change is harmless, the reverse is not.
            _journal.Add(new JournalEntry
            {
                Owner = Owner, Kind = EntryKind.Process, Pid = t.Pid, StartTicks = ticks, Data = t.Priority.ToString(),
            });
            _suppressed.Add(t.Pid);
            try
            {
                _ops.SetPriority(t.Pid, ProcessPriorityClass.BelowNormal);
                _ops.SetEcoQos(t.Pid, true);
                n++;
            }
            catch (Exception) { /* access denied or exited: the journal entry restores to the same value */ }
        }
        return n;
    }

    /// <summary>Lifts chat apps one step (Normal to Above normal) and keeps them out of power throttling. Journaled like every other process change.</summary>
    private void RaiseComms(IReadOnlyList<ProcInfo> all, int userSession)
    {
        foreach (var p in SelectComms(all, userSession, Environment.ProcessId, _raised))
        {
            var ticks = _ops.GetStartTicks(p.Pid);
            if (ticks == 0) continue;
            // Journal first: a crash between the save and the change is harmless, the reverse is not.
            _journal.Add(new JournalEntry { Owner = Owner, Kind = EntryKind.Process, Pid = p.Pid, StartTicks = ticks, Data = p.Priority.ToString() });
            _raised.Add(p.Pid);
            try
            {
                _ops.SetPriority(p.Pid, ProcessPriorityClass.AboveNormal);
                if (_cfg().BoostHighQos) _ops.SetHighQos(p.Pid);
            }
            catch (Exception) { /* exited or access denied: the journal entry restores to the same value */ }
        }
    }

    public bool GameStillRunning() => GamePid == 0 || _ops.GetStartTicks(GamePid) != 0;

    public void Stop()
    {
        _heat?.End(); // undoes its own limits first; whatever else is left under "boost" goes next
        _reverter.RevertOwner(Owner);
        _suppressed.Clear();
        _raised.Clear();
        GamePid = 0;
        GameName = null;
        Active = false;
    }
}
