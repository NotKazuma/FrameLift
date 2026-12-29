using System.Diagnostics;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class CommsBoostTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lsb-comms-" + Guid.NewGuid().ToString("N"));
    private readonly FakeProcs _proc = new();
    private readonly Journal _journal;
    private readonly Reverter _reverter;
    private readonly AppConfig _cfg = new();
    private readonly int _session = Process.GetCurrentProcess().SessionId;

    public CommsBoostTests()
    {
        Directory.CreateDirectory(_dir);
        _journal = new Journal(Path.Combine(_dir, "journal.json"));
        _reverter = new Reverter(_journal, new FakeRegistry(), new FakeServices(), new FakePower(), _proc);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private GameBoost Boost(params ProcInfo[] procs)
    {
        foreach (var p in procs) _proc.P[p.Pid] = (start: 100 + p.Pid, pri: p.Priority, eco: false);
        return new GameBoost(_proc, new FakePower(), new FakeMemory(), _journal, _reverter, () => _cfg, snapshot: () => procs);
    }

    private ProcInfo P(int pid, string name, ProcessPriorityClass pri = ProcessPriorityClass.Normal) => new(pid, name, _session, pri);

    [Fact]
    public void Discord_is_lifted_one_step_and_kept_out_of_power_throttling_then_restored()
    {
        var boost = Boost(P(100, "Discord"), P(101, "Discord"), P(102, "Discord", ProcessPriorityClass.AboveNormal), P(200, "chrome"));
        boost.Start(null);

        Assert.Equal(ProcessPriorityClass.AboveNormal, _proc.P[100].pri);
        Assert.Equal(ProcessPriorityClass.AboveNormal, _proc.P[101].pri);
        Assert.Contains(100, _proc.HighQos);
        Assert.Equal(ProcessPriorityClass.AboveNormal, _proc.P[102].pri);     // already above normal: left exactly as Discord set it
        Assert.DoesNotContain(102, _proc.HighQos);
        Assert.Equal(ProcessPriorityClass.BelowNormal, _proc.P[200].pri);     // ordinary background apps are still lowered

        boost.Stop();
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[100].pri);
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[101].pri);
        Assert.Equal(ProcessPriorityClass.AboveNormal, _proc.P[102].pri);
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[200].pri);
        Assert.False(_journal.HasOwner(GameBoost.Owner));
    }

    [Fact]
    public void The_option_can_be_turned_off()
    {
        _cfg.BoostKeepComms = false;
        var boost = Boost(P(100, "Discord"));
        boost.Start(null);
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[100].pri);          // untouched: not lifted, and never lowered either
        boost.Stop();
    }

    [Fact]
    public void Chat_apps_are_never_lowered_even_when_not_on_the_protected_list()
    {
        var procs = new[] { P(1, "Teams"), P(2, "zoom"), P(3, "slack"), P(4, "chrome") };
        var lowered = GameBoost.Select(procs, 0, 0, 0, _session, new HashSet<string>());
        Assert.Equal(new[] { "chrome" }, lowered.Select(p => p.Name));
    }

    [Fact]
    public void A_Discord_that_starts_mid_game_is_lifted_on_the_next_tick()
    {
        var running = new List<ProcInfo>();
        _proc.P[300] = (start: 400, pri: ProcessPriorityClass.Normal, eco: false);
        var boost = new GameBoost(_proc, new FakePower(), new FakeMemory(), _journal, _reverter, () => _cfg, snapshot: () => running);
        boost.Start(null);
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[300].pri);

        running.Add(P(300, "Discord"));
        boost.Tick();
        Assert.Equal(ProcessPriorityClass.AboveNormal, _proc.P[300].pri);
        boost.Tick();                                                          // a second tick must not journal it twice
        Assert.Single(_journal.Entries.Where(e => e.Pid == 300));
        boost.Stop();
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[300].pri);
    }

    [Fact]
    public void SelectComms_skips_other_sessions_and_FrameLift_itself()
    {
        var procs = new[] { new ProcInfo(1, "Discord", _session + 1, ProcessPriorityClass.Normal), P(Environment.ProcessId, "Discord"), P(3, "Discord") };
        var picked = GameBoost.SelectComms(procs, _session, Environment.ProcessId, new HashSet<int>());
        Assert.Equal(new[] { 3 }, picked.Select(p => p.Pid));
    }
}
