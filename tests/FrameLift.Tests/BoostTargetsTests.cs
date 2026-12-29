using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class BoostTargetsTests
{
    private static readonly AppWindow[] Windows =
    {
        new(10, "Zelda", "Zelda Game"),
        new(11, "explorer", "File Explorer"),
        new(12, "FrameLift", "FrameLift"),
        new(13, "Blender.exe", "Blender"),
    };

    private static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase) { "explorer" };

    [Fact]
    public void Candidates_leave_out_FrameLift_itself_and_never_offer_names()
    {
        var names = BoostTargets.Candidates(Windows, ownPid: 12, Never).Select(w => w.Pid).ToList();
        Assert.DoesNotContain(12, names);
        Assert.DoesNotContain(11, names);
        Assert.Contains(10, names);
        Assert.Contains(13, names);
    }

    [Fact]
    public void FindPinned_matches_names_with_or_without_exe_and_any_case()
    {
        var hit = BoostTargets.FindPinned(Windows, new[] { "blender", "other" });
        Assert.Equal(13, hit?.Pid);
        Assert.Equal(10, BoostTargets.FindPinned(Windows, new[] { "ZELDA.EXE" })?.Pid);
    }

    [Fact]
    public void FindPinned_returns_null_when_nothing_pinned_or_running()
    {
        Assert.Null(BoostTargets.FindPinned(Windows, Array.Empty<string>()));
        Assert.Null(BoostTargets.FindPinned(Windows, new[] { "notepad" }));
    }

    [Fact]
    public void BoostApps_round_trips_through_config_file()
    {
        var path = Path.Combine(Path.GetTempPath(), "lsb-cfg-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            new AppConfig { BoostApps = { "zelda", "blender" } }.Save(path);
            Assert.Equal(new[] { "zelda", "blender" }, AppConfig.Load(path).BoostApps);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void New_gaming_tweaks_exist_and_preview_their_changes()
    {
        foreach (var id in new[] { "game-mouse-accel", "game-fso", "game-mmcss", "game-net-throttle" })
        {
            var t = TweakCatalog.Find(id);
            Assert.NotNull(t);
            Assert.NotEmpty(t!.Changes);
            Assert.All(t.Changes.OfType<RegChange>(), c => Assert.Contains(c.Kind, new[] { "DWord", "String" }));
        }
    }
}
