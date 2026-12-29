using System.Diagnostics;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class FakeProcessMemory : IProcessMemory
{
    public List<ProcMem> All = new();
    public readonly List<int> Trimmed = new(), CloseAsked = new();
    public IReadOnlyList<ProcMem> Snapshot() => All;
    public bool Trim(int pid) { Trimmed.Add(pid); return true; }
    public bool RequestClose(int pid) { CloseAsked.Add(pid); return true; }
}

public sealed class MemoryAndFpsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lsb-mem-" + Guid.NewGuid().ToString("N"));
    public MemoryAndFpsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static readonly ProcMem[] Procs =
    {
        new(1, "chrome", "Tab", 900), new(2, "chrome", "", 700), new(3, "Discord", "Discord", 400),
        new(4, "explorer", "", 300), new(5, "FrameLift", "FrameLift", 200), new(6, "tiny", "t", 20),
        new(7, "zelda", "Zelda", 3000), new(8, "obs64", "OBS", 500),
    };

    [Fact]
    public void Hogs_group_processes_of_one_app_and_leave_out_protected_and_tiny_ones()
    {
        var top = MemoryHogs.Top(Procs, ownPid: 5, protectPid: 7);
        Assert.Equal("chrome", top[0].Name);
        Assert.Equal(1600, top[0].WorkingSetMb);            // 900 + 700, shown once
        Assert.Equal(1, top[0].Pid);                         // the biggest process of the group
        Assert.Equal("Tab", top[0].Title);
        var names = top.Select(p => p.Name).ToList();
        Assert.DoesNotContain("explorer", names);            // shell
        Assert.DoesNotContain("FrameLift", names);           // ourselves
        Assert.DoesNotContain("zelda", names);               // the game being boosted
        Assert.DoesNotContain("obs64", names);               // capture tool is protected
        Assert.DoesNotContain("tiny", names);                // under the size floor
    }

    [Fact]
    public void Cleaner_trims_ordinary_apps_only_and_reports_freed_memory()
    {
        var pm = new FakeProcessMemory { All = Procs.ToList() };
        var mem = new GrowingFreeMemory();
        var r = new RamCleaner(pm, mem).Clean(ownPid: 5, protectPid: 7);

        Assert.DoesNotContain(4, pm.Trimmed);   // explorer
        Assert.DoesNotContain(5, pm.Trimmed);   // FrameLift
        Assert.DoesNotContain(7, pm.Trimmed);   // the game
        Assert.DoesNotContain(8, pm.Trimmed);   // obs64
        Assert.Contains(1, pm.Trimmed);
        Assert.Equal(pm.Trimmed.Count, r.Trimmed);
        Assert.True(r.StandbyPurged);
        Assert.Equal(1500, r.FreedMb);
    }

    private sealed class GrowingFreeMemory : IMemoryApi
    {
        private int _reads;
        public MemoryStatus? Read() => new(2000, _reads++ == 0 ? 500 : 2000, 8192);
        public bool PurgeStandby() => true;
    }

    [Fact]
    public void Pausing_services_stops_only_running_ones_and_Stop_restarts_them()
    {
        var reg = new FakeRegistry(); var svc = new FakeServices(); var power = new FakePower(); var proc = new FakeProcs();
        var journal = new Journal(Path.Combine(_dir, "j.json"));
        var reverter = new Reverter(journal, reg, svc, power, proc);
        var cfg = new AppConfig();
        var boost = new GameBoost(proc, power, new FakeMemory(), journal, reverter, () => cfg, svc: svc);
        svc.Running.Add("WSearch");
        svc.Running.Add("DoSvc"); // DiagTrack is not running

        boost.Start(null);
        Assert.Equal(2, boost.PausedServices);
        Assert.DoesNotContain("WSearch", svc.Running);
        Assert.DoesNotContain("DiagTrack", svc.Stopped);

        boost.Stop();
        Assert.Contains("WSearch", svc.Running);
        Assert.Contains("DoSvc", svc.Running);
        Assert.DoesNotContain("DiagTrack", svc.Running);
    }

    [Fact]
    public void Pausing_services_can_be_switched_off_and_never_names_a_protected_service()
    {
        foreach (var s in GameBoost.PausableServices) Assert.DoesNotContain(s, TweakCatalog.ProtectedServices);

        var reg = new FakeRegistry(); var svc = new FakeServices(); var power = new FakePower(); var proc = new FakeProcs();
        var journal = new Journal(Path.Combine(_dir, "j2.json"));
        var cfg = new AppConfig { BoostPauseServices = false };
        var boost = new GameBoost(proc, power, new FakeMemory(), journal, new Reverter(journal, reg, svc, power, proc), () => cfg, svc: svc);
        svc.Running.Add("WSearch");
        boost.Start(null);
        Assert.Contains("WSearch", svc.Running);
        boost.Stop();
    }

    [Fact]
    public void Heat_advice_needs_a_hot_idle_streak_and_resets_on_load_or_boost()
    {
        var a = new HeatAdvice();
        for (int i = 0; i < HeatAdvice.Samples - 1; i++) Assert.Null(a.Observe(72, 5, false));
        Assert.Contains("72°C", a.Observe(72, 5, false));

        Assert.Null(a.Observe(72, 80, false));              // busy: streak resets
        for (int i = 0; i < HeatAdvice.Samples - 1; i++) Assert.Null(a.Observe(72, 5, false));
        Assert.Null(a.Observe(72, 5, true));                // boosting is expected to be hot
        Assert.Null(a.Observe(50, 5, false));               // cool
        Assert.Null(a.Observe(null, 5, false));             // no sensor
    }

    [Fact]
    public void Frame_window_reports_average_and_one_percent_low()
    {
        var w = new FrameWindow();
        var t = new DateTime(2026, 1, 1);
        for (int i = 0; i < 99; i++) w.Add(10.0, t.AddMilliseconds(i * 10));   // 100 FPS
        w.Add(50.0, t.AddMilliseconds(1000));                                   // one stutter
        var s = w.Summary()!;
        Assert.Equal(100, s.Frames);
        Assert.InRange(s.AvgFps, 95, 100);
        Assert.InRange(s.Low1Fps, 19, 21);                                       // the 50 ms frame is the 1 % low
    }

    [Fact]
    public void Frame_window_stays_quiet_until_enough_frames_and_forgets_old_ones()
    {
        var w = new FrameWindow(TimeSpan.FromSeconds(2));
        var t = new DateTime(2026, 1, 1);
        for (int i = 0; i < 29; i++) w.Add(16.7, t);
        Assert.Null(w.Summary());
        for (int i = 0; i < 40; i++) w.Add(8.0, t.AddSeconds(10));              // the first 29 are older than the window
        Assert.Equal(40, w.Summary()!.Frames);
        w.Add(0, t); w.Add(double.NaN, t);                                       // junk is ignored
        Assert.Equal(40, w.Summary()!.Frames);
    }

    [Fact]
    public void PresentMon_csv_finds_the_frame_time_column_in_either_version()
    {
        var v1 = new PresentMonCsv();
        Assert.Null(v1.Feed("Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,Dropped,TimeInSeconds,MsBetweenPresents,MsInPresentAPI"));
        Assert.True(v1.Ready);
        Assert.Equal(16.7, v1.Feed("game.exe,100,0x1,DXGI,1,0,0,1.5,16.7,0.2"));

        var v2 = new PresentMonCsv();
        Assert.Null(v2.Feed("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,CPUStartQPC,FrameTime,CPUBusy"));
        Assert.Equal(8.3, v2.Feed("game.exe,100,0x1,DXGI,1,0,0,Hardware,12345,8.3,4.0"));
    }

    [Fact]
    public void PresentMon_csv_ignores_blank_junk_and_files_without_a_frame_column()
    {
        var p = new PresentMonCsv();
        Assert.Null(p.Feed("hello,world"));
        Assert.False(p.Ready);
        Assert.Null(p.Feed(""));
        Assert.Null(p.Feed("a,b"));

        var q = new PresentMonCsv();
        q.Feed("Application,FrameTime");
        Assert.Null(q.Feed("game.exe,notanumber"));
        Assert.Null(q.Feed("game.exe"));
        Assert.Null(q.Feed("game.exe,-3"));
    }
}
