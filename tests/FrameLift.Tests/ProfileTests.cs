using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class ProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fl-prof-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRegistry _reg = new();
    private readonly Journal _journal;
    private readonly ProfileService _svc;
    private readonly TweakEngine _engine;
    private readonly GameConfigService _games;
    private readonly string _cfg;

    public ProfileTests()
    {
        _cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(_cfg);
        _journal = new Journal(Path.Combine(_dir, "journal.json"));
        var power = new FakePower();
        var svc = new FakeServices();
        var reverter = new Reverter(_journal, _reg, svc, power, new FakeProcs());
        _engine = new TweakEngine(_reg, svc, power, _journal, reverter);
        _games = new GameConfigService(_journal, reverter, Path.Combine(_dir, "b"), p => p.Replace("{LocalAppData}", _cfg));
        _svc = new ProfileService(_engine, _games);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Each_profile_contains_the_one_before_it_and_every_id_exists()
    {
        var ids = ProfileCatalog.All.Select(p => p.TweakIds.ToHashSet()).ToList();
        for (int i = 1; i < ids.Count; i++) Assert.True(ids[i - 1].IsSubsetOf(ids[i]), $"profile {i} drops tweaks of profile {i - 1}");
        foreach (var id in ProfileCatalog.All.SelectMany(p => p.TweakIds)) Assert.NotNull(TweakCatalog.Find(id));
    }

    [Fact]
    public void Only_the_Maximum_profile_includes_medium_risk_tweaks()
    {
        foreach (var p in ProfileCatalog.All)
        {
            bool hasMedium = p.TweakIds.Any(id => TweakCatalog.Find(id)!.Risk == Risk.Medium);
            Assert.Equal(p.Id == "maximum", hasMedium);
        }
    }

    private static InstalledGame Installed(bool anti = false)
    {
        var g = new GameDef("g", "Game", 0, @"{LocalAppData}", anti,
            new GameTweak("safe", "Safe one", "d", Tier.Safe, "http://x", new IniSetting("Engine.ini", "SystemSettings", "a", "1")) { CanCreate = true },
            new GameTweak("agg", "Aggressive one", "d", Tier.Aggressive, "http://x", new IniSetting("Engine.ini", "SystemSettings", "b", "2")) { CanCreate = true });
        return new InstalledGame(g, null);
    }

    [Fact]
    public void Game_tiers_follow_the_profile_and_anti_cheat_blocks_aggressive()
    {
        var game = Installed();
        var anti = Installed(anti: true);

        Assert.Empty(ProfileService.GameSteps(ProfileCatalog.Find("light")!, new[] { game }));
        Assert.Equal(new[] { "safe" }, ProfileService.GameSteps(ProfileCatalog.Find("balanced")!, new[] { game }).Select(s => s.Tweak.Id));
        Assert.Equal(new[] { "safe", "agg" }, ProfileService.GameSteps(ProfileCatalog.Find("maximum")!, new[] { game }).Select(s => s.Tweak.Id));
        Assert.Equal(new[] { "safe" }, ProfileService.GameSteps(ProfileCatalog.Find("maximum")!, new[] { anti }).Select(s => s.Tweak.Id));
    }

    [Fact]
    public void Apply_runs_everything_once_and_Plan_is_then_empty()
    {
        var p = ProfileCatalog.Find("balanced")!;
        var games = new[] { Installed() };

        Assert.NotEmpty(_svc.Plan(p, games));
        var r = _svc.Apply(p, games);
        Assert.True(r.Applied >= p.TweakIds.Count - 1); // services that aren't installed on the fake PC are no-ops but still journaled steps
        Assert.Empty(r.Skipped);
        Assert.Empty(_svc.Plan(p, games));
        Assert.True(File.Exists(Path.Combine(_cfg, "Engine.ini")));

        // second run changes nothing
        Assert.Equal(0, _svc.Apply(p, games).Applied);
    }

    [Fact]
    public void One_failing_step_is_reported_and_the_rest_still_apply()
    {
        // The game's folder for this profile does not exist, so its step fails; system tweaks must still go through.
        var broken = new InstalledGame(new GameDef("x", "Broken", 0, Path.Combine(_dir, "missing"), false,
            new GameTweak("t", "T", "d", Tier.Safe, "http://x", new IniSetting("Engine.ini", "S", "k", "v")) { CanCreate = true }), null);

        var r = _svc.Apply(ProfileCatalog.Find("balanced")!, new[] { broken });

        Assert.Single(r.Skipped);
        Assert.Contains("Broken", r.Skipped[0]);
        Assert.True(_engine.IsApplied("fx-transparency"));
    }

    [Fact]
    public void Undo_all_reverts_a_whole_profile_including_game_files()
    {
        var p = ProfileCatalog.Find("balanced")!;
        var games = new[] { Installed() };
        File.WriteAllText(Path.Combine(_cfg, "Engine.ini"), "[SystemSettings]\nz=9\n");
        _svc.Apply(p, games);

        var reverter = new Reverter(_journal, _reg, new FakeServices(), new FakePower(), new FakeProcs());
        reverter.RevertAll();

        Assert.Equal("[SystemSettings]\nz=9\n", File.ReadAllText(Path.Combine(_cfg, "Engine.ini")));
        Assert.False(_engine.IsApplied("fx-transparency"));
        Assert.Empty(_journal.Entries);
    }
}
