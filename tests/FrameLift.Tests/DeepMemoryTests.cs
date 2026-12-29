using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class DeepMemoryTests
{
    /// <summary>Memory model: three lists. Each command moves pages the way the real ones do, and the call order is recorded.</summary>
    private sealed class Ram : IMemoryApi
    {
        public long Free = 2000, Standby = 3000, Modified = 1500, Total = 16000;
        public readonly List<string> Calls = new();
        public bool FlushWorks = true, LowWorks = true, FullWorks = true;
        public long LowPart = 0;                       // how much of the standby list is low priority

        public MemoryStatus? Read() => new(Standby, Free, Total, Modified);
        public bool FlushModified() { Calls.Add("flush"); if (!FlushWorks) return false; Standby += Modified; Modified = 0; return true; }
        public bool PurgeLowPriorityStandby() { Calls.Add("low"); if (!LowWorks) return false; Free += LowPart; Standby -= LowPart; LowPart = 0; return true; }
        public bool PurgeStandby() { Calls.Add("full"); if (!FullWorks) return false; Free += Standby; Standby = 0; return true; }
    }

    private sealed class NoProcs : IProcessMemory
    {
        public IReadOnlyList<ProcMem> Snapshot() => new[] { new ProcMem(10, "chrome", "", 900, 1200) };
        public bool Trim(int pid) => true;
        public bool RequestClose(int pid) => false;
    }

    [Fact]
    public void Standard_clean_does_not_touch_the_modified_list()
    {
        var ram = new Ram();
        var r = new RamCleaner(new NoProcs(), ram, _ => { }).Clean(1, 0);
        Assert.Equal(new[] { "full" }, ram.Calls);
        Assert.False(r.Deep);
        Assert.Equal(0, r.ModifiedFlushedMb);
        Assert.Equal(1500, ram.Modified);
    }

    [Fact]
    public void Deep_clean_writes_modified_pages_out_first_so_the_final_purge_can_free_them()
    {
        var ram = new Ram();
        int waited = 0;
        var r = new RamCleaner(new NoProcs(), ram, ms => waited += ms).Clean(1, 0, deep: true);

        Assert.Equal(new[] { "flush", "full" }, ram.Calls);           // flush BEFORE the purge, or the purge frees less
        Assert.True(waited > 0);                                      // gave the disk write a moment
        Assert.True(r.Deep);
        Assert.Equal(1500, r.ModifiedFlushedMb);
        Assert.Equal(2000, r.FreeBeforeMb);
        Assert.Equal(6500, r.FreeAfterMb);                            // 2000 free + 3000 standby + 1500 flushed
        Assert.Equal(4500, r.FreedMb);
    }

    [Fact]
    public void Deep_clean_still_works_when_the_flush_is_refused()
    {
        var ram = new Ram { FlushWorks = false };
        int waited = 0;
        var r = new RamCleaner(new NoProcs(), ram, ms => waited += ms).Clean(1, 0, deep: true);
        Assert.Equal(0, waited);                                      // nothing was queued, so nothing to wait for
        Assert.Equal(0, r.ModifiedFlushedMb);
        Assert.True(r.StandbyPurged);
    }

    [Fact]
    public void Advice_flags_a_nearly_full_pagefile_and_says_cleaning_cannot_fix_it()
    {
        var p = new MemoryPressure(20600, 27070, 16320, 98);
        var tips = MemoryAdvice.For(new MemoryStatus(5000, 5000, 16320, 100), p);
        Assert.Contains(tips, t => t.Contains("pagefile") && t.Contains("cannot undo"));
        Assert.Contains(tips, t => t.Contains("more than the 16,320 MB of RAM") || t.Contains("16,320"));
    }

    [Fact]
    public void Advice_suggests_deep_clean_for_a_large_modified_list_and_stays_quiet_when_healthy()
    {
        Assert.Contains(MemoryAdvice.For(new MemoryStatus(1000, 8000, 16000, 2500), null), t => t.Contains("Deep clean"));
        Assert.Empty(MemoryAdvice.For(new MemoryStatus(1000, 8000, 16000, 100), new MemoryPressure(7000, 27000, 16000, 10)));
        Assert.Empty(MemoryAdvice.For(null, null));
    }

    [Fact]
    public void Pressure_numbers_derive_the_pagefile_from_the_commit_limit()
    {
        var p = new MemoryPressure(20619, 27071, 16319, 98);
        Assert.Equal(10752, p.PagefileMb);
        Assert.Equal(10536, p.PagefileUsedMb);   // 10752 * 98% = 10536.96, truncated
        Assert.Equal(76, p.CommitPercent);
    }

    [Fact]
    public void Hogs_are_ranked_by_footprint_so_an_app_pushed_to_disk_still_counts()
    {
        var procs = new[]
        {
            new ProcMem(1, "smallram", "", 400, 400),
            new ProcMem(2, "pushedout", "", 300, 2500),   // only 300 MB in RAM, but 2.5 GB promised
        };
        var top = MemoryHogs.Top(procs, 0, 0);
        Assert.Equal("pushedout", top[0].Name);
        Assert.Equal(2500, top[0].FootprintMb);
    }
}
