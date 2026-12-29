using FrameLift.Core;

namespace FrameLift.Tests;

/// <summary>
/// Runs every shipped tweak against COPIES of the game config files on this PC (when the game has been run here),
/// to prove the section, key and element names in the catalog exist in real files. Games not present are skipped.
/// </summary>
public sealed class RealConfigTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fl-real-" + Guid.NewGuid().ToString("N"));

    public RealConfigTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    public static IEnumerable<object[]> Games() => new[] { "skyrim-se", "fallout4", "rdr2", "elden-ring" }.Select(id => new object[] { id });

    [Theory]
    [MemberData(nameof(Games))]
    public void Every_tweak_applies_to_a_copy_of_the_real_file_and_reverts_byte_for_byte(string id)
    {
        var game = GameCatalog.Find(id)!;
        var realDir = GameConfigService.DefaultExpand(game.ConfigRoot);
        if (!Directory.Exists(realDir)) return; // game not run on this PC

        // Files the tweaks may create (override files such as Fallout4Custom.ini) need not exist; all others must.
        var needed = game.Tweaks.Where(t => !t.CanCreate).SelectMany(t => t.Files).Distinct().ToList();
        if (needed.Any(f => !File.Exists(Path.Combine(realDir, f)))) return;

        var copy = Path.Combine(_dir, id);
        Directory.CreateDirectory(copy);
        var files = game.Tweaks.SelectMany(t => t.Files).Distinct().ToList();
        foreach (var f in files.Where(f => File.Exists(Path.Combine(realDir, f))))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(copy, f))!);
            File.Copy(Path.Combine(realDir, f), Path.Combine(copy, f));
        }
        var before = files.ToDictionary(f => f, f => File.Exists(Path.Combine(copy, f)) ? File.ReadAllBytes(Path.Combine(copy, f)) : null);

        var journal = new Journal(Path.Combine(_dir, id + "-journal.json"));
        var reverter = new Reverter(journal, new FakeRegistry(), new FakeServices(), new FakePower(), new FakeProcs());
        var svc = new GameConfigService(journal, reverter, Path.Combine(_dir, "b"), _ => copy);

        // Strongest first, the way the Maximum profile applies them.
        foreach (var t in game.Tweaks.OrderBy(t => t.Tier))
        {
            // Editing a file the game itself wrote: every key must already be there, in that section. Otherwise the
            // edit would silently add a setting the game never reads.
            if (!t.CanCreate)
                foreach (var s in t.Settings)
                    Assert.True(IniFile.Get(IniFile.Read(Path.Combine(copy, s.File)).text, s.Section, s.Key) is not null,
                        $"{t.Id}: [{s.Section}] {s.Key} is not in the real {s.File}");

            Assert.True(svc.Apply(game, t, null) > 0, t.Id);
            foreach (var s in t.Settings)
                Assert.Equal(s.Value, IniFile.Get(IniFile.Read(Path.Combine(copy, s.File)).text, s.Section, s.Key));
            foreach (var x in t.Xml)
                Assert.Equal(x.Value, XmlConfig.Get(IniFile.Read(Path.Combine(copy, x.File)).text, x.Path, x.Attribute));
        }

        reverter.RevertAll();
        foreach (var f in files)
        {
            var path = Path.Combine(copy, f);
            if (before[f] is null) Assert.False(File.Exists(path), f + " should be gone again");
            else Assert.Equal(before[f], File.ReadAllBytes(path));
        }
    }

    [Fact]
    public void Skyrim_low_preset_matches_the_Low_ini_that_ships_with_the_game()
    {
        var game = GameCatalog.Find("skyrim-se")!;
        var install = GameLocator.ForThisPc().FindInstall(game);
        var lowIni = install is null ? null : Path.Combine(install, "Low.ini");
        if (lowIni is null || !File.Exists(lowIni)) return; // not installed here
        var shipped = File.ReadAllText(lowIni);

        var tweak = game.Tweaks.Single(t => t.Id == "sse-low-preset");
        foreach (var s in tweak.Settings)
        {
            var official = IniFile.Get(shipped, s.Section, s.Key);
            Assert.True(official is not null, $"{s.Key} is not in the game's own Low.ini");
            Assert.Equal(double.Parse(official!, System.Globalization.CultureInfo.InvariantCulture),
                double.Parse(s.Value, System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public void Fallout4_override_file_uses_section_and_key_names_that_exist_in_the_real_Prefs_file()
    {
        var prefs = Path.Combine(GameConfigService.DefaultExpand(GameCatalog.Find("fallout4")!.ConfigRoot), "Fallout4Prefs.ini");
        if (!File.Exists(prefs)) return;
        var text = IniFile.Read(prefs).text;
        // [Display] keys are all present in a real Prefs file. (Imagespace ones are the optional depth-of-field extras.)
        foreach (var s in GameCatalog.Find("fallout4")!.Tweaks.SelectMany(t => t.Settings).Where(s => s.Section == "Display"))
            Assert.NotNull(IniFile.Get(text, s.Section, s.Key));
    }
}
