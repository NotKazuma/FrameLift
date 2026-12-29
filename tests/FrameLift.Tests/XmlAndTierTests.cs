using System.Text;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class XmlAndTierTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fl-xml-" + Guid.NewGuid().ToString("N"));
    private readonly string _cfg;
    private readonly Journal _journal;
    private readonly GameConfigService _svc;

    public XmlAndTierTests()
    {
        _cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(_cfg);
        _journal = new Journal(Path.Combine(_dir, "journal.json"));
        var reverter = new Reverter(_journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs());
        _svc = new GameConfigService(_journal, reverter, Path.Combine(_dir, "b"), p => p.Replace("{Documents}", _cfg));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private const string Rdr2Like =
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\r\n\r\n<root>\r\n  <version value=\"37\" />\r\n  <graphics>\r\n" +
        "    <tessellation>kSettingLevel_High</tessellation>\r\n    <lodScale value=\"1.000000\" />\r\n  </graphics>\r\n</root>\r\n";

    private static GameDef Game(params GameTweak[] t) => new("g", "Game", 0, "{Documents}", false, t);

    [Fact]
    public void Xml_edit_changes_element_text_and_attribute_and_keeps_everything_else()
    {
        var r = XmlConfig.Edit(Rdr2Like, new UTF8Encoding(false), new[]
        {
            new XmlSetting("f.xml", "root/graphics/tessellation", null, "kSettingLevel_Low"),
            new XmlSetting("f.xml", "root/graphics/lodScale", "value", "0.750000"),
        });
        Assert.Equal("kSettingLevel_Low", XmlConfig.Get(r, "root/graphics/tessellation", null));
        Assert.Equal("0.750000", XmlConfig.Get(r, "root/graphics/lodScale", "value"));
        Assert.Equal("37", XmlConfig.Get(r, "root/version", "value"));
        Assert.Contains("\r\n  <graphics>\r\n", r); // layout untouched
        Assert.StartsWith("<?xml", r);
    }

    [Fact]
    public void Xml_edit_refuses_to_invent_missing_elements()
    {
        Assert.Throws<InvalidDataException>(() =>
            XmlConfig.Edit(Rdr2Like, Encoding.UTF8, new[] { new XmlSetting("f", "root/graphics/nope", null, "x") }));
        Assert.Throws<InvalidDataException>(() =>
            XmlConfig.Edit(Rdr2Like, Encoding.UTF8, new[] { new XmlSetting("f", "root/graphics/lodScale", "missing", "x") }));
    }

    [Fact]
    public void Utf16_xml_like_Elden_Ring_round_trips_through_apply_and_revert()
    {
        var path = Path.Combine(_cfg, "GraphicsConfig.xml");
        var original = "<?xml version=\"1.0\" encoding=\"UTF-16\" ?>\r\n<config><MotionBlur>ENABLE</MotionBlur></config>\r\n";
        File.WriteAllText(path, original, Encoding.Unicode);
        var originalBytes = File.ReadAllBytes(path);
        var t = new GameTweak("t", "T", "d", Tier.Safe, "http://x") { Xml = new[] { new XmlSetting("GraphicsConfig.xml", "config/MotionBlur", null, "DISABLE") } };

        Assert.Equal(1, _svc.Apply(Game(t), t, null));

        var bytes = File.ReadAllBytes(path);
        Assert.Equal(new byte[] { 0xFF, 0xFE }, bytes.Take(2).ToArray()); // still UTF-16 with BOM
        Assert.Equal("DISABLE", XmlConfig.Get(File.ReadAllText(path), "config/MotionBlur", null));

        _svc.Revert(Game(t), t);
        Assert.Equal(originalBytes, File.ReadAllBytes(path));
    }

    [Fact]
    public void A_failing_edit_leaves_no_trace_and_the_switch_does_not_read_as_on()
    {
        var path = Path.Combine(_cfg, "f.xml");
        File.WriteAllText(path, Rdr2Like);
        var t = new GameTweak("t", "T", "d", Tier.Safe, "http://x") { Xml = new[] { new XmlSetting("f.xml", "root/graphics/nope", null, "x") } };
        var g = Game(t);

        Assert.Throws<InvalidDataException>(() => _svc.Apply(g, t, null));

        Assert.False(_svc.IsApplied(g, t));
        Assert.Empty(_journal.Entries);
        Assert.Equal(Rdr2Like, File.ReadAllText(path));
    }

    [Fact]
    public void Tweaks_in_a_group_replace_each_other_and_revert_cleanly_to_the_original()
    {
        var path = Path.Combine(_cfg, "p.ini");
        File.WriteAllText(path, "[Display]\niShadowMapResolution=4096\nfShadowDistance=10000.0000\n");
        var mid = new GameTweak("mid", "Mid", "d", Tier.Aggressive, "http://x", new IniSetting("p.ini", "Display", "iShadowMapResolution", "2048")) { Group = "shadows" };
        var low = new GameTweak("low", "Low", "d", Tier.Extreme, "http://x",
            new IniSetting("p.ini", "Display", "iShadowMapResolution", "512"), new IniSetting("p.ini", "Display", "fShadowDistance", "3000.0000")) { Group = "shadows" };
        var g = Game(mid, low);

        _svc.Apply(g, mid, null);
        _svc.Apply(g, low, null);

        Assert.False(_svc.IsApplied(g, mid));
        Assert.True(_svc.IsApplied(g, low));
        var text = File.ReadAllText(path);
        Assert.Equal("512", IniFile.Get(text, "Display", "iShadowMapResolution"));

        _svc.Revert(g, low);
        Assert.Equal("[Display]\niShadowMapResolution=4096\nfShadowDistance=10000.0000\n", File.ReadAllText(path));
    }

    [Fact]
    public void Turning_off_an_older_tweak_keeps_a_newer_tweak_on_the_same_file_intact()
    {
        var path = Path.Combine(_cfg, "p.ini");
        const string original = "[Display]\niA=1\niB=1\n";
        File.WriteAllText(path, original);
        var a = new GameTweak("a", "A", "d", Tier.Aggressive, "http://x", new IniSetting("p.ini", "Display", "iA", "0"));
        var b = new GameTweak("b", "B", "d", Tier.Aggressive, "http://x", new IniSetting("p.ini", "Display", "iB", "0"));
        var g = Game(a, b);
        _svc.Apply(g, a, null);
        _svc.Apply(g, b, null);

        _svc.Revert(g, a);

        var text = File.ReadAllText(path);
        Assert.Equal("1", IniFile.Get(text, "Display", "iA"));
        Assert.Equal("0", IniFile.Get(text, "Display", "iB")); // B survived
        Assert.True(_svc.IsApplied(g, b));
        Assert.False(_svc.IsApplied(g, a));

        _svc.Revert(g, b);
        Assert.Equal(original, File.ReadAllText(path));
        Assert.Empty(_journal.Entries);
    }

    [Fact]
    public void Overlapping_tweaks_stay_consistent_when_the_older_one_is_turned_off()
    {
        var path = Path.Combine(_cfg, "o.ini");
        const string original = "[S]\nk=9\n";
        File.WriteAllText(path, original);
        var low = new GameTweak("low", "L", "d", Tier.Aggressive, "http://x", new IniSetting("o.ini", "S", "k", "5"));
        var min = new GameTweak("min", "M", "d", Tier.Extreme, "http://x", new IniSetting("o.ini", "S", "k", "1"));
        var g = Game(low, min);
        _svc.Apply(g, low, null);
        _svc.Apply(g, min, null);

        _svc.Revert(g, low);
        Assert.Equal("1", IniFile.Get(File.ReadAllText(path), "S", "k")); // the stronger one is still in force

        _svc.Revert(g, min);
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public void Undoing_the_tweak_that_created_a_file_replays_the_later_one_onto_a_fresh_file()
    {
        var path = Path.Combine(_cfg, "Engine.ini");
        var a = new GameTweak("a", "A", "d", Tier.Safe, "http://x", new IniSetting("Engine.ini", "SystemSettings", "r.A", "0")) { CanCreate = true };
        var b = new GameTweak("b", "B", "d", Tier.Safe, "http://x", new IniSetting("Engine.ini", "SystemSettings", "r.B", "0")) { CanCreate = true };
        var g = Game(a, b);
        _svc.Apply(g, a, null);
        _svc.Apply(g, b, null);

        _svc.Revert(g, a);

        var text = File.ReadAllText(path);
        Assert.Null(IniFile.Get(text, "SystemSettings", "r.A"));
        Assert.Equal("0", IniFile.Get(text, "SystemSettings", "r.B"));

        _svc.Revert(g, b);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Profile_picks_the_strongest_allowed_tweak_per_group_and_anti_cheat_stays_light()
    {
        var mid = new GameTweak("mid", "Mid", "d", Tier.Aggressive, "http://x", new IniSetting("p.ini", "S", "k", "2")) { Group = "g" };
        var low = new GameTweak("low", "Low", "d", Tier.Extreme, "http://x", new IniSetting("p.ini", "S", "k", "1")) { Group = "g" };
        var light = new GameTweak("light", "Light", "d", Tier.Safe, "http://x", new IniSetting("p.ini", "S", "j", "0"));
        var game = new InstalledGame(new GameDef("g", "G", 0, "x", false, light, mid, low), null);
        var anti = new InstalledGame(new GameDef("a", "A", 0, "x", true, light, mid, low), null);

        Assert.Equal(new[] { "light" }, ProfileService.GameSteps(ProfileCatalog.Find("balanced")!, new[] { game }).Select(s => s.Tweak.Id));
        Assert.Equal(new[] { "light", "mid" }, ProfileService.GameSteps(ProfileCatalog.Find("heavy")!, new[] { game }).Select(s => s.Tweak.Id));
        Assert.Equal(new[] { "light", "low" }, ProfileService.GameSteps(ProfileCatalog.Find("maximum")!, new[] { game }).Select(s => s.Tweak.Id));
        Assert.Equal(new[] { "light" }, ProfileService.GameSteps(ProfileCatalog.Find("maximum")!, new[] { anti }).Select(s => s.Tweak.Id));
    }

    [Fact]
    public void Config_dir_uses_the_first_alternative_that_exists_and_ignores_GameDir_when_not_installed()
    {
        var a = Path.Combine(_dir, "a");
        var b = Path.Combine(_dir, "b2");
        Directory.CreateDirectory(b);
        var g = new GameDef("g", "G", 0, "{GameDir}\\cfg|" + a + "|" + b, false);

        Assert.Equal(b, _svc.ConfigDir(g, null)); // first existing, GameDir skipped
        Directory.CreateDirectory(Path.Combine(_dir, "install", "cfg"));
        Assert.Equal(Path.Combine(_dir, "install", "cfg"), _svc.ConfigDir(g, Path.Combine(_dir, "install")));
    }

    [Fact]
    public void Cyberpunk_override_lives_in_the_install_folder_and_is_created_only_when_installed()
    {
        var cp = GameCatalog.Find("cyberpunk-2077")!;
        var install = Path.Combine(_dir, "Cyberpunk 2077");
        var cfg = Path.Combine(install, "engine", "config", "platform", "pc");
        Directory.CreateDirectory(cfg);
        var t = cp.Tweaks.Single(x => x.Id == "cp-ssr");

        Assert.Equal(cfg, _svc.ConfigDir(cp, install));
        Assert.Equal("", _svc.ConfigDir(cp, null)); // no install, nothing to guess
        Assert.Throws<DirectoryNotFoundException>(() => _svc.Apply(cp, t, null));

        Assert.Equal(1, _svc.Apply(cp, t, install));
        Assert.Equal("false", IniFile.Get(File.ReadAllText(Path.Combine(cfg, "user.ini")), "Developer/FeatureToggles", "ScreenSpaceReflection"));

        // The stronger version replaces it and undoing it leaves no user.ini behind.
        var strong = cp.Tweaks.Single(x => x.Id == "cp-ssr-taa");
        _svc.Apply(cp, strong, install);
        Assert.False(_svc.IsApplied(cp, t));
        Assert.Equal("false", IniFile.Get(File.ReadAllText(Path.Combine(cfg, "user.ini")), "Developer/FeatureToggles", "Antialiasing"));
        _svc.Revert(cp, strong);
        Assert.False(File.Exists(Path.Combine(cfg, "user.ini")));
    }

    [Fact]
    public void Shipped_games_use_real_section_and_element_names()
    {
        // Spot-check the names against what real files contain (taken from files on a real PC).
        var skyrim = GameCatalog.Find("skyrim-se")!;
        var skyrimSections = new[] { "Display", "Water", "Grass", "Decals", "Trees", "TerrainManager", "MAIN", "General", "LOD" };
        Assert.All(skyrim.Tweaks.SelectMany(t => t.Settings), s => { Assert.Equal("SkyrimPrefs.ini", s.File); Assert.Contains(s.Section, skyrimSections); });
        var rdr2 = GameCatalog.Find("rdr2")!;
        Assert.All(rdr2.Tweaks.SelectMany(t => t.Xml), x =>
            Assert.Matches("^rage__fwuiSystemSettingsCollection/(graphics|advancedGraphics)/", x.Path));
        Assert.True(GameCatalog.Find("elden-ring")!.AntiCheat);
        Assert.All(GameCatalog.Find("elden-ring")!.Tweaks, t => Assert.Equal(Tier.Safe, t.Tier));
    }
}
