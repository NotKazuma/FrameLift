using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class GameLocatorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "fl-loc-" + Guid.NewGuid().ToString("N"));

    public GameLocatorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Epic_manifests_are_read_and_broken_ones_are_skipped()
    {
        var manifests = Path.Combine(_dir, "Manifests");
        Directory.CreateDirectory(manifests);
        var install = Path.Combine(_dir, "Games", "Cyberpunk 2077");
        Directory.CreateDirectory(install);
        File.WriteAllText(Path.Combine(manifests, "a.item"),
            "{\"DisplayName\":\"Cyberpunk 2077\",\"InstallLocation\":" + System.Text.Json.JsonSerializer.Serialize(install) + "}");
        File.WriteAllText(Path.Combine(manifests, "broken.item"), "{ not json");
        File.WriteAllText(Path.Combine(manifests, "partial.item"), "{\"DisplayName\":\"No location\"}");

        var found = GameLocator.EpicInstalls(manifests).ToList();

        Assert.Equal(new[] { ("Cyberpunk 2077", install) }, found);
    }

    [Fact]
    public void Missing_manifest_folder_is_not_an_error()
    {
        Assert.Empty(GameLocator.EpicInstalls(Path.Combine(_dir, "nope")));
    }

    [Fact]
    public void Games_match_by_name_ignoring_punctuation_and_case_and_only_if_the_folder_exists()
    {
        var real = Path.Combine(_dir, "ac");
        Directory.CreateDirectory(real);
        var locator = new GameLocator(Array.Empty<string>(), new[]
        {
            ("assassins creed: ODYSSEY", real),
            ("Stellar Blade", Path.Combine(_dir, "gone")), // uninstalled but still listed
        });

        Assert.Equal(real, locator.FindInstall(new GameDef("a", "Assassin's Creed Odyssey", 0, "x", false)));
        Assert.Null(locator.FindInstall(new GameDef("s", "Stellar Blade", 0, "x", false)));
        Assert.Null(locator.FindInstall(new GameDef("o", "Other Game", 0, "x", false)));
    }

    [Fact]
    public void Steam_is_tried_first_by_app_id()
    {
        var lib = Path.Combine(_dir, "lib", "steamapps");
        Directory.CreateDirectory(Path.Combine(lib, "common", "Fallout 4"));
        File.WriteAllText(Path.Combine(lib, "appmanifest_377160.acf"), "\"AppState\"\n{\n\t\"installdir\"\t\t\"Fallout 4\"\n}\n");
        var other = Path.Combine(_dir, "epic-fo4");
        Directory.CreateDirectory(other);

        var locator = new GameLocator(new[] { lib }, new[] { ("Fallout 4", other) });

        Assert.Equal(Path.Combine(lib, "common", "Fallout 4"), locator.FindInstall(GameCatalog.Find("fallout4")!));
    }
}
