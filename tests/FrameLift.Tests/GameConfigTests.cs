using System.Text;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class GameConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lsb-game-" + Guid.NewGuid().ToString("N"));
    private readonly string _cfg;
    private readonly Journal _journal;
    private readonly GameConfigService _svc;

    public GameConfigTests()
    {
        _cfg = Path.Combine(_dir, "cfg");
        Directory.CreateDirectory(_cfg);
        _journal = new Journal(Path.Combine(_dir, "journal.json"));
        var reverter = new Reverter(_journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs());
        _svc = new GameConfigService(_journal, reverter, Path.Combine(_dir, "backups"), p => p.Replace("{Documents}", _cfg));
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static GameDef Game(bool anti = false, params GameTweak[] t) => new("g", "Game", 0, "{Documents}", anti, t);
    private static GameTweak Tweak(Tier tier, params IniSetting[] s) => new("t", "T", "d", tier, "src", s);

    [Fact]
    public void Set_changes_only_the_asked_key_and_keeps_everything_else()
    {
        var src = "; header\r\n[Display]\r\niPresentInterval=1\r\n  fFov = 70 \r\n\r\n[Other]\r\niPresentInterval=1\r\n";
        var r = IniFile.Set(src, "display", "ipresentinterval", "0");
        Assert.Equal("; header\r\n[Display]\r\niPresentInterval=0\r\n  fFov = 70 \r\n\r\n[Other]\r\niPresentInterval=1\r\n", r);
    }

    [Fact]
    public void Set_adds_missing_key_inside_its_section_and_missing_section_at_the_end()
    {
        var a = IniFile.Set("[A]\nx=1\n\n[B]\ny=2\n", "A", "z", "3");
        Assert.Equal("[A]\nx=1\nz=3\n\n[B]\ny=2\n", a);

        var b = IniFile.Set("[A]\nx=1\n", "New", "k", "v");
        Assert.Equal("[A]\nx=1\n[New]\nk=v\n", b);
        Assert.Equal("v", IniFile.Get(b, "New", "k"));
    }

    [Fact]
    public void Set_ignores_commented_out_keys()
    {
        var r = IniFile.Set("[A]\n;k=1\nk=2\n", "A", "k", "9");
        Assert.Equal("[A]\n;k=1\nk=9\n", r);
    }

    [Fact]
    public void Apply_backs_up_edits_preserving_encoding_and_Revert_restores_exact_bytes()
    {
        var file = Path.Combine(_cfg, "Prefs.ini");
        var original = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("[Imagespace]\r\nbDoDepthOfField=1\r\n")).ToArray();
        File.WriteAllBytes(file, original);
        var g = Game(false, Tweak(Tier.Safe, new IniSetting("Prefs.ini", "Imagespace", "bDoDepthOfField", "0")));

        Assert.Equal(1, _svc.Apply(g, g.Tweaks[0], null));
        Assert.True(_svc.IsApplied(g, g.Tweaks[0]));
        var edited = File.ReadAllBytes(file);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, edited.Take(3).ToArray()); // BOM kept
        Assert.Contains("bDoDepthOfField=0", Encoding.UTF8.GetString(edited));

        _svc.Revert(g, g.Tweaks[0]);
        Assert.Equal(original, File.ReadAllBytes(file));
        Assert.False(_svc.IsApplied(g, g.Tweaks[0]));
    }

    [Fact]
    public void Apply_refuses_when_the_game_has_not_created_its_config_yet()
    {
        var g = Game(false, Tweak(Tier.Safe, new IniSetting("Missing.ini", "S", "k", "v")));
        var ex = Assert.Throws<FileNotFoundException>(() => _svc.Apply(g, g.Tweaks[0], null));
        Assert.Contains("Missing.ini", ex.Message);
        Assert.False(File.Exists(Path.Combine(_cfg, "Missing.ini")));
    }

    [Fact]
    public void Anti_cheat_games_get_only_safe_tweaks()
    {
        File.WriteAllText(Path.Combine(_cfg, "a.ini"), "[S]\nk=1\n");
        var g = Game(true, Tweak(Tier.Aggressive, new IniSetting("a.ini", "S", "k", "2")));
        Assert.Throws<InvalidOperationException>(() => _svc.Apply(g, g.Tweaks[0], null));
        Assert.Equal("1", IniFile.Get(File.ReadAllText(Path.Combine(_cfg, "a.ini")), "S", "k"));
    }

    [Fact]
    public void Crash_recovery_from_a_fresh_journal_restores_the_game_file()
    {
        var file = Path.Combine(_cfg, "a.ini");
        File.WriteAllText(file, "[S]\nk=1\n");
        var g = Game(false, Tweak(Tier.Safe, new IniSetting("a.ini", "S", "k", "2")));
        _svc.Apply(g, g.Tweaks[0], null);

        var reborn = new Journal(Path.Combine(_dir, "journal.json"));
        new Reverter(reborn, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs()).RevertAll();
        Assert.Equal("[S]\nk=1\n", File.ReadAllText(file));
    }

    [Fact]
    public void Steam_locator_reads_library_folders_and_app_manifests()
    {
        var steam = Path.Combine(_dir, "Steam");
        var lib2 = Path.Combine(_dir, "Lib2");
        Directory.CreateDirectory(Path.Combine(steam, "steamapps", "common"));
        Directory.CreateDirectory(Path.Combine(lib2, "steamapps", "common", "Fallout 4"));
        File.WriteAllText(Path.Combine(steam, "steamapps", "libraryfolders.vdf"),
            "\"libraryfolders\"\n{\n \"1\"\n {\n  \"path\"\t\t\"" + lib2.Replace(@"\", @"\\") + "\"\n }\n}\n");
        File.WriteAllText(Path.Combine(lib2, "steamapps", "appmanifest_377160.acf"), "\"AppState\"\n{\n\t\"installdir\"\t\t\"Fallout 4\"\n}\n");

        var libs = SteamLocator.LibraryFolders(steam);
        Assert.Equal(2, libs.Count);
        Assert.Equal(Path.Combine(lib2, "steamapps", "common", "Fallout 4"), SteamLocator.FindInstall(libs, 377160));
        Assert.Null(SteamLocator.FindInstall(libs, 1));
    }

    [Fact]
    public void Every_catalog_tweak_has_a_source_and_settings_and_ids_are_unique()
    {
        Assert.Equal(GameCatalog.All.Count, GameCatalog.All.Select(g => g.Id).Distinct().Count());
        foreach (var g in GameCatalog.All)
            foreach (var t in g.Tweaks)
            {
                Assert.StartsWith("http", t.Source);
                Assert.True(t.ChangeCount > 0);
                Assert.All(t.Settings, s => Assert.False(string.IsNullOrWhiteSpace(s.Section + s.Key + s.File)));
                Assert.All(t.Xml, x => Assert.False(string.IsNullOrWhiteSpace(x.Path + x.File + x.Value)));
            }
    }

    [Fact]
    public void Catalog_paths_contain_no_control_characters_or_unknown_tokens()
    {
        foreach (var g in GameCatalog.All)
        {
            Assert.DoesNotContain(g.ConfigRoot, c => char.IsControl(c)); // catches a mangled "1" style escape
            var expanded = GameConfigService.DefaultExpand(g.ConfigRoot.Replace("{GameDir}", "X"));
            Assert.DoesNotContain("{", expanded);
        }
        Assert.Equal(@"{LocalAppData}\b1\Saved\Config\Windows", GameCatalog.Find("black-myth-wukong")!.ConfigRoot);
    }

    [Fact]
    public void CanCreate_tweak_creates_the_file_and_Revert_deletes_it()
    {
        var g = Game(false, new GameTweak("t", "T", "d", Tier.Safe, "src",
            new IniSetting("Engine.ini", "SystemSettings", "r.MotionBlurQuality", "0")) { CanCreate = true });
        var file = Path.Combine(_cfg, "Engine.ini");

        Assert.Equal(1, _svc.Apply(g, g.Tweaks[0], null));
        Assert.Equal("0", IniFile.Get(File.ReadAllText(file), "SystemSettings", "r.MotionBlurQuality"));

        _svc.Revert(g, g.Tweaks[0]);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void CanCreate_tweak_adds_to_an_existing_Engine_ini_without_losing_other_lines_then_restores()
    {
        var file = Path.Combine(_cfg, "Engine.ini");
        const string original = "[Core.System]\r\nPaths=..\r\n\r\n[SystemSettings]\r\nr.Foo=1\r\n";
        File.WriteAllText(file, original);
        var g = Game(false, new GameTweak("t", "T", "d", Tier.Safe, "src",
            new IniSetting("Engine.ini", "SystemSettings", "r.MotionBlurQuality", "0")) { CanCreate = true });

        _svc.Apply(g, g.Tweaks[0], null);
        var edited = File.ReadAllText(file);
        Assert.Contains("r.Foo=1", edited);
        Assert.Contains("[Core.System]", edited);
        Assert.Equal("0", IniFile.Get(edited, "SystemSettings", "r.MotionBlurQuality"));

        _svc.Revert(g, g.Tweaks[0]);
        Assert.Equal(original, File.ReadAllText(file));
    }

    private GameConfigService PlainService() => new(_journal,
        new Reverter(_journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs()),
        Path.Combine(_dir, "b"), p => p);

    [Fact]
    public void CanCreate_tweak_refuses_when_the_game_is_not_installed_so_no_folders_are_littered()
    {
        var nope = Path.Combine(_dir, "nope");
        var g = new GameDef("g", "Game", 0, nope, false,
            new GameTweak("t", "T", "d", Tier.Safe, "src", new IniSetting("Engine.ini", "S", "k", "v")) { CanCreate = true });

        Assert.Throws<DirectoryNotFoundException>(() => PlainService().Apply(g, g.Tweaks[0], null));
        Assert.False(Directory.Exists(nope));
    }

    [Fact]
    public void CanCreate_tweak_builds_the_settings_folder_and_file_for_an_installed_game_that_was_never_run()
    {
        var cfg = Path.Combine(_dir, "My Games", "Fallout4");
        var g = new GameDef("g", "Game", 0, cfg, false,
            new GameTweak("t", "T", "d", Tier.Safe, "src", new IniSetting("Fallout4Custom.ini", "Display", "bVolumetricLightingEnable", "0")) { CanCreate = true });
        var install = Path.Combine(_dir, "install");
        Directory.CreateDirectory(install);

        Assert.Equal(1, PlainService().Apply(g, g.Tweaks[0], install));
        Assert.Equal("0", IniFile.Get(File.ReadAllText(Path.Combine(cfg, "Fallout4Custom.ini")), "Display", "bVolumetricLightingEnable"));

        PlainService().Revert(g, g.Tweaks[0]);
        Assert.False(File.Exists(Path.Combine(cfg, "Fallout4Custom.ini")));
    }

    [Fact]
    public void Games_whose_config_is_a_full_file_never_get_one_invented()
    {
        // XML configs (RDR2, Elden Ring) and Prefs files are written by the game itself; a made-up one could be rejected.
        foreach (var t in GameCatalog.Find("rdr2")!.Tweaks.Concat(GameCatalog.Find("elden-ring")!.Tweaks).Concat(GameCatalog.Find("skyrim-se")!.Tweaks))
            Assert.False(t.CanCreate, t.Id);
        Assert.All(GameCatalog.Find("fallout4")!.Tweaks, t => { Assert.True(t.CanCreate); Assert.All(t.Files, f => Assert.Equal("Fallout4Custom.ini", f)); });
    }
}
