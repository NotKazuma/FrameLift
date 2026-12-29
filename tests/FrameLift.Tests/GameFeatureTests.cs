using System.Diagnostics;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class GameFeatureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lsb-feat-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _reg = new();
    private readonly FakeServices _svc = new();
    private readonly FakePower _power = new();
    private readonly FakeProcs _proc = new();
    private readonly Journal _journal;
    private readonly Reverter _reverter;
    private readonly TweakEngine _engine;
    private readonly AppConfig _cfg = new();
    private readonly GameBoost _boost;

    public GameFeatureTests()
    {
        Directory.CreateDirectory(_dir);
        _journal = new Journal(Path.Combine(_dir, "journal.json"));
        _reverter = new Reverter(_journal, _reg, _svc, _power, _proc);
        _engine = new TweakEngine(_reg, _svc, _power, _journal, _reverter);
        _boost = new GameBoost(_proc, _power, new FakeMemory(), _journal, _reverter, () => _cfg);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string Exe = @"C:\Games\Zelda\zelda.exe";

    [Fact]
    public void Gpu_preference_writes_the_per_app_value_and_undo_removes_it()
    {
        var t = GpuPreference.TweakFor(Exe);
        Assert.Null(GpuPreference.Current(_reg, Exe));

        Assert.Equal(1, _engine.Apply(t));
        Assert.Equal(2, GpuPreference.Current(_reg, Exe));
        Assert.True(_engine.IsApplied(t.Id));

        _engine.Revert(t.Id);
        Assert.Null(GpuPreference.Current(_reg, Exe));
    }

    [Fact]
    public void Gpu_preference_restores_a_value_the_user_already_had()
    {
        _reg.Seed(GpuPreference.Key, Exe, "String", "GpuPreference=1;");
        var t = GpuPreference.TweakFor(Exe);
        _engine.Apply(t);
        Assert.Equal(2, GpuPreference.Current(_reg, Exe));
        _engine.Revert(t.Id);
        Assert.Equal(1, GpuPreference.Current(_reg, Exe));
    }

    [Fact]
    public void Gpu_preference_ids_are_per_app_and_case_insensitive()
    {
        Assert.Equal(GpuPreference.IdFor(Exe), GpuPreference.IdFor(Exe.ToUpperInvariant()));
        Assert.NotEqual(GpuPreference.IdFor(Exe), GpuPreference.IdFor(@"C:\Games\Other\other.exe"));
    }

    [Fact]
    public void Describe_names_each_preference()
    {
        Assert.Contains("NVIDIA", GpuPreference.Describe(2));
        Assert.Contains("Intel", GpuPreference.Describe(1));
        Assert.Contains("not set", GpuPreference.Describe(null));
    }

    [Fact]
    public void Boost_opts_the_game_out_of_power_throttling_and_stop_hands_it_back()
    {
        _proc.P[4242] = (1000, ProcessPriorityClass.Normal, false);
        _boost.Start(new RunningProc(4242, "zelda"));
        Assert.Contains(4242, _proc.HighQos);
        _boost.Stop();
        Assert.Equal(ProcessPriorityClass.Normal, _proc.P[4242].pri);
        Assert.False(_proc.P[4242].eco); // back to system-managed
    }

    [Fact]
    public void High_QoS_can_be_switched_off()
    {
        _cfg.BoostHighQos = false;
        _proc.P[4242] = (1000, ProcessPriorityClass.Normal, false);
        _boost.Start(new RunningProc(4242, "zelda"));
        Assert.DoesNotContain(4242, _proc.HighQos);
        _boost.Stop();
    }

    [Fact]
    public void Windows_11_only_tweaks_are_hidden_on_Windows_10()
    {
        var timer = TweakCatalog.Find("adv-timer")!;
        Assert.False(timer.IsAvailable(19045));
        Assert.True(timer.IsAvailable(22631));
        Assert.True(TweakCatalog.Find("adv-hags")!.IsAvailable(19045));
    }

    [Fact]
    public void Advanced_tweaks_say_how_well_they_are_backed()
    {
        foreach (var id in new[] { "adv-hags", "adv-timer" })
        {
            var t = TweakCatalog.Find(id)!;
            Assert.NotEmpty(t.Evidence);
            Assert.Equal(Risk.Medium, t.Risk);
        }
    }
}
