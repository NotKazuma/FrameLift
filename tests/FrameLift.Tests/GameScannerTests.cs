using System.Text;
using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class GameScannerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lsb-scan-" + Guid.NewGuid().ToString("N"));
    private readonly string _docs, _local, _install;

    public GameScannerTests()
    {
        _docs = Path.Combine(_dir, "Documents");
        _local = Path.Combine(_dir, "Local");
        _install = Path.Combine(_dir, "games", "Space Racer");
        Directory.CreateDirectory(_docs); Directory.CreateDirectory(_local); Directory.CreateDirectory(_install);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private GameScanner Scanner() => new(new[] { _docs, Path.Combine(_docs, "My Games"), _local }, _local);

    [Fact]
    public void Finds_the_settings_folder_by_game_name_and_offers_only_keys_that_exist()
    {
        var cfg = Path.Combine(_docs, "My Games", "Space Racer");
        Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Combine(cfg, "Graphics.ini"),
            "[Video]\r\nbMotionBlur=True\r\niVSync=1\r\nShadowQuality=Ultra\r\nFov=90\r\n[Controls]\r\nMouseSensitivity=5\r\n");

        var def = Scanner().Build("Space Racer", 0, _install);

        Assert.Equal(cfg, def.ConfigRoot);
        var blur = def.Tweaks.Single(t => t.Id == "auto-blur");
        Assert.Equal("False", blur.Settings.Single().Value);       // case style of the original is kept
        Assert.Equal(Tier.Safe, blur.Tier);
        Assert.Equal("0", def.Tweaks.Single(t => t.Id == "auto-vsync").Settings.Single().Value);
        Assert.Equal("Low", def.Tweaks.Single(t => t.Id == "auto-shadows").Settings.Single().Value);
        Assert.DoesNotContain(def.Tweaks, t => t.Settings.Any(s => s.Key is "Fov" or "MouseSensitivity")); // never touches unrelated keys
    }

    [Fact]
    public void Numbers_that_could_mean_either_direction_are_left_alone()
    {
        var cfg = Path.Combine(_docs, "Space Racer");
        Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Combine(cfg, "Settings.ini"), "[Video]\r\nShadowQuality=3\r\nMSAA=8\r\n");
        var def = Scanner().Build("Space Racer", 0, _install);
        Assert.Empty(def.Tweaks);
    }

    [Fact]
    public void Unreal_games_get_scalability_groups_and_the_engine_ini_tweaks()
    {
        Directory.CreateDirectory(Path.Combine(_install, "SpaceRacer", "Binaries", "Win64"));
        var cfg = Path.Combine(_local, "SpaceRacer", "Saved", "Config", "WindowsNoEditor");
        Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Combine(cfg, "GameUserSettings.ini"),
            "[ScalabilityGroups]\r\nsg.ShadowQuality=3\r\nsg.ViewDistanceQuality=3\r\n");

        var def = Scanner().Build("Space Racer", 0, _install);

        Assert.Equal(cfg, def.ConfigRoot);
        Assert.Contains(def.Tweaks, t => t.Id == "ue-post");
        Assert.All(def.Tweaks.Single(t => t.Id == "auto-ue-groups").Settings, s => Assert.Equal("0", s.Value));
        Assert.Equal(Tier.Extreme, def.Tweaks.Single(t => t.Id == "auto-ue-groups-max").Tier);
    }

    [Fact]
    public void Xml_settings_are_detected_edited_and_restored()
    {
        var cfg = Path.Combine(_docs, "Space Racer");
        Directory.CreateDirectory(cfg);
        var file = Path.Combine(cfg, "settings.xml");
        var original = Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?>\r\n<Settings>\r\n  <video>\r\n    <MotionBlurStrength value=\"1.0\"/>\r\n    <Resolution value=\"1920\"/>\r\n  </video>\r\n</Settings>\r\n");
        File.WriteAllBytes(file, original);

        var def = Scanner().Build("Space Racer", 0, _install);
        var tweak = def.Tweaks.Single(t => t.Id == "auto-blur");
        Assert.Equal("Settings/video/MotionBlurStrength", tweak.Xml.Single().Path);

        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var svc = new GameConfigService(journal, new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs()), Path.Combine(_dir, "backups"));
        svc.Apply(def, tweak, _install);
        Assert.Equal("0", XmlConfig.Get(IniFile.Read(file).text, "Settings/video/MotionBlurStrength", "value"));
        Assert.Equal("1920", XmlConfig.Get(IniFile.Read(file).text, "Settings/video/Resolution", "value"));
        svc.Revert(def, tweak, _install);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Fact]
    public void Json_edit_changes_only_the_value_bytes_and_keeps_comments_and_layout()
    {
        var src = "{\r\n  // video\r\n  \"graphics\": { \"motionBlur\": true, \"quality\": \"Ultra\", \"scale\": 1.5 },\r\n  \"list\": [ { \"motionBlur\": true } ],\r\n  \"name\": \"x\"\r\n}\r\n";
        var r = JsonConfig.Edit(src, new[] { new JsonSetting("f", "graphics/motionBlur", "false"), new JsonSetting("f", "graphics/quality", "\"Low\"") });
        Assert.Equal("{\r\n  // video\r\n  \"graphics\": { \"motionBlur\": false, \"quality\": \"Low\", \"scale\": 1.5 },\r\n  \"list\": [ { \"motionBlur\": true } ],\r\n  \"name\": \"x\"\r\n}\r\n", r);
        Assert.Equal("1.5", JsonConfig.Get(src, "graphics/scale"));
        Assert.Null(JsonConfig.Get(src, "list/motionBlur")); // arrays are never addressed
        Assert.Throws<InvalidDataException>(() => JsonConfig.Edit(src, new[] { new JsonSetting("f", "graphics/missing", "0") }));
    }

    [Fact]
    public void Json_settings_are_detected_edited_and_restored()
    {
        var cfg = Path.Combine(_docs, "Space Racer");
        Directory.CreateDirectory(cfg);
        var file = Path.Combine(cfg, "options.json");
        var original = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(
            "{\n  \"video\": {\n    \"MotionBlur\": true,\n    \"ShadowQuality\": \"High\",\n    \"Fov\": 90\n  }\n}\n")).ToArray();
        File.WriteAllBytes(file, original);

        var def = Scanner().Build("Space Racer", 0, _install);
        Assert.Equal("false", def.Tweaks.Single(t => t.Id == "auto-blur").Json.Single().Value);
        Assert.Equal("\"Low\"", def.Tweaks.Single(t => t.Id == "auto-shadows").Json.Single().Value); // a string stays a string
        Assert.DoesNotContain(def.Tweaks, t => t.Json.Any(j => j.Path.EndsWith("Fov")));

        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var svc = new GameConfigService(journal, new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs()), Path.Combine(_dir, "backups"));
        foreach (var t in def.Tweaks) svc.Apply(def, t, _install);
        var now = IniFile.Read(file).text;
        Assert.Equal("false", JsonConfig.Get(now, "video/MotionBlur"));
        Assert.Equal("\"Low\"", JsonConfig.Get(now, "video/ShadowQuality"));
        Assert.Equal("90", JsonConfig.Get(now, "video/Fov"));
        foreach (var t in def.Tweaks.Reverse()) svc.Revert(def, t, _install);
        Assert.Equal(original, File.ReadAllBytes(file));
    }

    [Fact]
    public void Registry_values_are_detected_written_and_restored_and_names_keep_their_unity_hash()
    {
        var root = @"Software\FrameLiftTest-" + Guid.NewGuid().ToString("N");
        try
        {
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(root + @"\Some Studio\Space Racer"))
            {
                k.SetValue("UnityGraphicsQuality_h1669003810", 3, Microsoft.Win32.RegistryValueKind.DWord);
                k.SetValue("MotionBlur_h42", 1, Microsoft.Win32.RegistryValueKind.DWord);
                k.SetValue("Screenmanager Resolution Width_h182942802", 1920, Microsoft.Win32.RegistryValueKind.DWord);
                k.SetValue("Notes_h7", "text", Microsoft.Win32.RegistryValueKind.String);
            }
            var scanner = new GameScanner(new[] { _docs }, _local, root);
            var def = scanner.Build("Space Racer", 0, _install);

            var q = def.Tweaks.Single(t => t.Id == "auto-unity-quality").Registry.Single();
            Assert.Equal("UnityGraphicsQuality_h1669003810", q.Name);
            Assert.Equal("0", q.Value);
            Assert.StartsWith("HKCU\\" + root, q.Path);
            Assert.Equal("MotionBlur_h42", def.Tweaks.Single(t => t.Id == "auto-blur").Registry.Single().Name);
            Assert.DoesNotContain(def.Tweaks, t => t.Registry.Any(r => r.Name.StartsWith("Screenmanager") || r.Name.StartsWith("Notes")));

            var reg = new SystemRegistry();
            var journal = new Journal(Path.Combine(_dir, "journal.json"));
            var svc = new GameConfigService(journal, new Reverter(journal, reg, new FakeServices(), new FakePower(), new FakeProcs()), Path.Combine(_dir, "backups"), registry: reg);
            var tweak = def.Tweaks.Single(t => t.Id == "auto-unity-quality");
            svc.Apply(def, tweak, _install);
            Assert.Equal("0", reg.Read(q.Path, q.Name).Data);
            Assert.True(svc.IsApplied(def, tweak));
            svc.Revert(def, tweak, _install);
            Assert.Equal("3", reg.Read(q.Path, q.Name).Data);
        }
        finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false); }
    }

    [Fact]
    public void A_setting_is_claimed_by_one_tweak_only()
    {
        var cfg = Path.Combine(_docs, "Space Racer");
        Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Combine(cfg, "g.ini"), "[v]\r\nShadowReflection=High\r\n");
        var def = Scanner().Build("Space Racer", 0, _install);
        Assert.Single(def.Tweaks.SelectMany(t => t.Settings));
    }

    [Fact]
    public void Registry_writes_outside_HKCU_are_refused()
    {
        var def = new GameDef("g", "G", 0, _dir, false);
        var t = new GameTweak("t", "T", "d", Tier.Safe, "s") { Registry = new[] { new RegSetting(@"HKLM\Software\X", "a", "0") } };
        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var svc = new GameConfigService(journal, new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs()), Path.Combine(_dir, "backups"), registry: new FakeRegistry());
        Assert.Throws<InvalidOperationException>(() => svc.Apply(new GameDef("g", "G", 0, _dir, false, t), t, null));
    }

    [Fact]
    public void Cover_art_prefers_the_portrait_image_and_ignores_empty_stubs()
    {
        var cache = Path.Combine(_dir, "steam", "appcache", "librarycache");
        var a = Path.Combine(cache, "42", "abc"); Directory.CreateDirectory(a);
        File.WriteAllBytes(Path.Combine(a, "library_header.jpg"), new byte[5000]);
        File.WriteAllBytes(Path.Combine(a, "library_capsule.jpg"), new byte[5000]);
        var b = Path.Combine(cache, "43", "def"); Directory.CreateDirectory(b);
        File.WriteAllBytes(Path.Combine(b, "library_capsule.jpg"), new byte[1]);          // stub
        File.WriteAllBytes(Path.Combine(b, "library_header.jpg"), new byte[5000]);
        var root = Path.Combine(_dir, "steam");

        Assert.True(GameArt.Find(root, 42)!.Portrait);
        var wide = GameArt.Find(root, 43)!;
        Assert.False(wide.Portrait);
        Assert.EndsWith("library_header.jpg", wide.Path);
        Assert.Null(GameArt.Find(root, 44));
        Assert.Null(GameArt.Find(root, 0));
    }

    /// <summary>In-memory stand-in for the NVIDIA driver: profiles, their apps and DWORD settings, with the same rules as the real one.</summary>
    private sealed class FakeNv : INvDrs
    {
        public readonly Dictionary<string, (HashSet<string> Apps, Dictionary<uint, uint> Settings)> Profiles = new(StringComparer.OrdinalIgnoreCase);
        public string? FindProfile(string exe) => Profiles.FirstOrDefault(p => p.Value.Apps.Contains(exe)).Key;
        public bool ProfileExists(string n) => Profiles.ContainsKey(n);
        public void CreateProfile(string n) => Profiles[n] = (new(StringComparer.OrdinalIgnoreCase), new());
        public void AddApplication(string n, string exe) => Profiles[n].Apps.Add(exe);
        public uint? GetDword(string n, uint id) => Profiles.TryGetValue(n, out var p) && p.Settings.TryGetValue(id, out var v) ? v : null;
        public void SetDword(string n, uint id, uint v) => Profiles[n].Settings[id] = v;
        public void Restore(string n, uint id, uint? prev)
        {
            if (!Profiles.TryGetValue(n, out var p)) return;
            if (prev is uint v) p.Settings[id] = v; else p.Settings.Remove(id);
            if (n.StartsWith(NvApiDrs.ProfilePrefix) && p.Settings.Count == 0) Profiles.Remove(n);
        }
    }

    [Fact]
    public void Driver_tweaks_make_a_profile_for_loose_programs_and_undo_removes_it_again()
    {
        File.WriteAllBytes(Path.Combine(_install, "SpaceRacer.exe"), new byte[3_000_000]);
        File.WriteAllBytes(Path.Combine(_install, "unins000.exe"), new byte[3_000_000]);      // installer: not the game
        File.WriteAllBytes(Path.Combine(_install, "tiny.exe"), new byte[1000]);               // too small to be the game
        var def = new GameScanner(new[] { _docs }, _local, nvidiaDriver: true).Build("Space Racer", 0, _install);
        Assert.Equal(new[] { "SpaceRacer.exe" }, def.Executables);

        var nv = new FakeNv();
        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var reverter = new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs(), drs: nv);
        var svc = new GameConfigService(journal, reverter, Path.Combine(_dir, "backups"), drs: nv, drsDir: Path.Combine(_dir, "nodrs"));
        var power = def.Tweaks.Single(t => t.Id == "nv-power");
        var latency = def.Tweaks.Single(t => t.Id == "nv-latency");

        svc.Apply(def, power, _install);
        svc.Apply(def, latency, _install);
        var profile = nv.FindProfile("SpaceRacer.exe")!;
        Assert.StartsWith("FrameLift - ", profile);
        Assert.Equal(1u, nv.GetDword(profile, NvIds.PowerMode));
        Assert.Equal(1u, nv.GetDword(profile, NvIds.PrerenderLimit));
        Assert.True(svc.IsApplied(def, power));

        svc.Revert(def, power, _install);
        Assert.Null(nv.GetDword(profile, NvIds.PowerMode));
        Assert.Equal(1u, nv.GetDword(profile, NvIds.PrerenderLimit));     // the other tweak is untouched
        Assert.True(nv.ProfileExists(profile));
        svc.Revert(def, latency, _install);
        Assert.False(nv.ProfileExists(profile));                          // nothing left: our empty profile is removed
    }

    [Fact]
    public void Program_detection_never_picks_generic_tools_or_launchers_and_finds_unity_games_by_their_data_folder()
    {
        // A Unity game: small exe, "<name>_Data" folder beside it. node.exe and a tools exe sit in the same tree.
        File.WriteAllBytes(Path.Combine(_install, "Racer.exe"), new byte[600_000]);
        Directory.CreateDirectory(Path.Combine(_install, "Racer_Data"));
        File.WriteAllBytes(Path.Combine(_install, "node.exe"), new byte[80_000_000]);
        File.WriteAllBytes(Path.Combine(_install, "tools.exe"), new byte[50_000_000]);
        File.WriteAllBytes(Path.Combine(_install, "Game.exe"), new byte[50_000_000]);
        Assert.Equal(new[] { "Racer.exe" }, GameScanner.FindExecutables(_install, "Space Racer Deluxe"));

        // No name or Unity match: fall back to the big programs, still without generic names.
        var other = Path.Combine(_dir, "games", "Other"); Directory.CreateDirectory(other);
        File.WriteAllBytes(Path.Combine(other, "GTA5_Enhanced.exe"), new byte[90_000_000]);
        File.WriteAllBytes(Path.Combine(other, "node.exe"), new byte[80_000_000]);
        File.WriteAllBytes(Path.Combine(other, "small.exe"), new byte[100_000]);
        Assert.Equal(new[] { "GTA5_Enhanced.exe" }, GameScanner.FindExecutables(other, "Grand Theft Auto V Enhanced"));
    }

    [Fact]
    public void Driver_tweaks_on_a_built_in_profile_restore_the_previous_value_not_just_delete_it()
    {
        File.WriteAllBytes(Path.Combine(_install, "SpaceRacer.exe"), new byte[3_000_000]);
        var def = new GameScanner(new[] { _docs }, _local, nvidiaDriver: true).Build("Space Racer", 0, _install);
        var nv = new FakeNv();
        nv.CreateProfile("Space Racer (NVIDIA built-in)");
        nv.AddApplication("Space Racer (NVIDIA built-in)", "SpaceRacer.exe");
        nv.SetDword("Space Racer (NVIDIA built-in)", NvIds.PrerenderLimit, 3);

        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var svc = new GameConfigService(journal, new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs(), drs: nv),
            Path.Combine(_dir, "backups"), drs: nv, drsDir: Path.Combine(_dir, "nodrs"));
        var latency = def.Tweaks.Single(t => t.Id == "nv-latency");

        svc.Apply(def, latency, _install);
        Assert.Single(nv.Profiles);                                        // no extra profile: the built-in one was used
        Assert.Equal(1u, nv.GetDword("Space Racer (NVIDIA built-in)", NvIds.PrerenderLimit));
        svc.Revert(def, latency, _install);
        Assert.Equal(3u, nv.GetDword("Space Racer (NVIDIA built-in)", NvIds.PrerenderLimit));
        Assert.True(nv.ProfileExists("Space Racer (NVIDIA built-in)"));    // never deleted: it is not ours
    }

    [Fact]
    public void Driver_tweaks_are_refused_without_a_driver_or_without_a_program_file()
    {
        var def = new GameScanner(new[] { _docs }, _local, nvidiaDriver: true).Build("Space Racer", 0, _install); // no exe in the folder
        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var reverter = new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs());
        var noDriver = new GameConfigService(journal, reverter, Path.Combine(_dir, "backups"));
        Assert.Throws<InvalidOperationException>(() => noDriver.Apply(def, def.Tweaks.First(t => t.Id == "nv-latency"), _install));

        var withDriver = new GameConfigService(journal, reverter, Path.Combine(_dir, "backups"), drs: new FakeNv());
        var ex = Assert.Throws<InvalidOperationException>(() => withDriver.Apply(def, def.Tweaks.First(t => t.Id == "nv-latency"), _install));
        Assert.Contains("program file", ex.Message);
        Assert.False(withDriver.IsApplied(def, def.Tweaks.First(t => t.Id == "nv-latency")));
    }

    [Fact]
    public void Abbreviated_publisher_folder_names_are_matched()
    {
        var cfg = Path.Combine(_docs, "Rockstar Games", "GTAV Enhanced");
        Directory.CreateDirectory(cfg);
        File.WriteAllText(Path.Combine(cfg, "settings.xml"), "<Settings><video><MotionBlurStrength value=\"0.5\"/></video></Settings>");
        var def = Scanner().Build("Grand Theft Auto V Enhanced", 0, _install);
        Assert.Equal(cfg, def.ConfigRoot);
        Assert.Contains(def.Tweaks, t => t.Id == "auto-blur");    }

    [Fact]
    public void A_short_folder_inside_a_long_title_is_not_a_match()
    {
        Directory.CreateDirectory(Path.Combine(_local, "pnpm", "store"));
        File.WriteAllText(Path.Combine(_local, "pnpm", "store", "x.ini"), "[a]\nbMotionBlur=1\n");
        var def = Scanner().Build("PC Store Together", 0, _install);
        Assert.Empty(def.Tweaks);
    }

    [Fact]
    public void Anti_cheat_in_the_install_folder_marks_the_game()
    {
        Directory.CreateDirectory(Path.Combine(_install, "EasyAntiCheat"));
        Assert.True(Scanner().Build("Space Racer", 0, _install).AntiCheat);
    }

    [Fact]
    public void Detected_tweak_applies_with_backup_and_undo_restores_exact_bytes()
    {
        var cfg = Path.Combine(_docs, "My Games", "Space Racer");
        Directory.CreateDirectory(cfg);
        var file = Path.Combine(cfg, "Graphics.ini");
        var original = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes("[Video]\r\nbMotionBlur=True\r\nFov=90\r\n")).ToArray();
        File.WriteAllBytes(file, original);

        var def = Scanner().Build("Space Racer", 0, _install);
        var journal = new Journal(Path.Combine(_dir, "journal.json"));
        var reverter = new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs());
        var svc = new GameConfigService(journal, reverter, Path.Combine(_dir, "backups"));
        var tweak = def.Tweaks.Single(t => t.Id == "auto-blur");

        Assert.Equal(1, svc.Apply(def, tweak, _install));
        Assert.Equal("False", IniFile.Get(IniFile.Read(file).text, "Video", "bMotionBlur"));
        Assert.Equal("90", IniFile.Get(IniFile.Read(file).text, "Video", "Fov"));

        svc.Revert(def, tweak, _install);
        Assert.Equal(original, File.ReadAllBytes(file));

        // A fresh scan after applying still finds the same tweak, so its switch stays reachable to turn off.
        svc.Apply(def, tweak, _install);
        var again = Scanner().Build("Space Racer", 0, _install);
        Assert.Contains(again.Tweaks, t => t.Id == "auto-blur");
    }

    [Fact]
    public void Scan_lists_every_installed_game_and_skips_tools()
    {
        var other = Path.Combine(_dir, "games", "Another Game");
        Directory.CreateDirectory(other);
        var locator = new GameLocator(Array.Empty<string>(), new[] { ("Space Racer", _install), ("Another Game", other), ("Steamworks Common Redistributables", _dir) });
        var found = Scanner().Scan(locator);
        Assert.Equal(new[] { "Another Game", "Space Racer" }, found.Select(g => g.Def.Name).OrderBy(n => n).ToArray());
    }
}
