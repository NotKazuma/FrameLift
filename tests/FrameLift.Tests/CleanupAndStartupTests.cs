using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class CleanupAndStartupTests : IDisposable
{
    private readonly string _top = Path.Combine(Path.GetTempPath(), "lsb-clean-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public CleanupAndStartupTests()
    {
        _root = Path.Combine(_top, "a", "cache");
        Directory.CreateDirectory(_root);
    }

    public void Dispose() { try { Directory.Delete(_top, true); } catch (IOException) { } }

    private CleanupCategory Cat(string id = "x") => new(id, "t", "d", new[] { _root });

    [Fact]
    public void Clean_deletes_files_and_reports_freed_bytes()
    {
        File.WriteAllBytes(Path.Combine(_root, "a.tmp"), new byte[1000]);
        Directory.CreateDirectory(Path.Combine(_root, "sub"));
        File.WriteAllBytes(Path.Combine(_root, "sub", "b.tmp"), new byte[500]);

        var svc = new CleanupService();
        Assert.Equal(1500, svc.Scan(Cat()).Bytes);
        Assert.Equal(1500, svc.Clean(Cat()));
        Assert.Empty(Directory.GetFileSystemEntries(_root)); // root kept, subfolder removed
    }

    [Fact]
    public void File_in_use_is_skipped()
    {
        var f = Path.Combine(_root, "locked.tmp");
        using (File.Open(f, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            Assert.Equal(0, new CleanupService().Clean(Cat()));
        }
        Assert.True(File.Exists(f));
    }

    [Fact]
    public void Junction_is_not_followed_out_of_the_folder()
    {
        var outside = Path.Combine(_top, "a", "outside");
        Directory.CreateDirectory(outside);
        var precious = Path.Combine(outside, "keep.txt");
        File.WriteAllText(precious, "x");
        try { Directory.CreateSymbolicLink(Path.Combine(_root, "link"), outside); }
        catch (Exception) { return; } // symlink creation needs privilege on some machines

        new CleanupService().Clean(Cat());
        Assert.True(File.Exists(precious));
    }

    [Fact]
    public void Thumbnail_category_only_deletes_cache_files()
    {
        File.WriteAllText(Path.Combine(_root, "thumbcache_256.db"), "x");
        File.WriteAllText(Path.Combine(_root, "other.dat"), "x");
        new CleanupService().Clean(Cat("thumbs"));
        Assert.False(File.Exists(Path.Combine(_root, "thumbcache_256.db")));
        Assert.True(File.Exists(Path.Combine(_root, "other.dat")));
    }

    [Fact]
    public void Wildcard_roots_match_every_profile_folder_and_only_the_named_subfolder()
    {
        var userData = Path.Combine(_top, "Browser", "User Data");
        foreach (var profile in new[] { "Default", "Profile 1", "Profile 2" })
        {
            Directory.CreateDirectory(Path.Combine(userData, profile, "Cache"));
            File.WriteAllBytes(Path.Combine(userData, profile, "Cache", "f_000001"), new byte[400]);
            Directory.CreateDirectory(Path.Combine(userData, profile, "Login Data Dir"));
            File.WriteAllText(Path.Combine(userData, profile, "Login Data Dir", "passwords.db"), "secret");
            File.WriteAllText(Path.Combine(userData, profile, "Bookmarks"), "keep");
        }
        Directory.CreateDirectory(Path.Combine(userData, "Safe Browsing"));   // has no Cache folder: must be ignored

        var cat = new CleanupCategory("chrome", "t", "d", new[] { Path.Combine(userData, "*", "Cache") });
        Assert.Equal(3, CleanupService.ExpandRoots(cat.Roots).Count());
        Assert.Equal(1200, new CleanupService().Scan(cat).Bytes);
        Assert.Equal(1200, new CleanupService().Clean(cat));

        foreach (var profile in new[] { "Default", "Profile 1", "Profile 2" })
        {
            Assert.True(File.Exists(Path.Combine(userData, profile, "Login Data Dir", "passwords.db")));   // logins untouched
            Assert.True(File.Exists(Path.Combine(userData, profile, "Bookmarks")));                       // bookmarks untouched
        }
    }

    [Fact]
    public void A_wildcard_that_matches_nothing_deletes_nothing()
    {
        var cat = new CleanupCategory("x", "t", "d", new[] { Path.Combine(_top, "nothing", "*", "Cache") });
        Assert.Empty(CleanupService.ExpandRoots(cat.Roots));
        Assert.Equal(0, new CleanupService().Clean(cat));
    }

    [Fact]
    public void Age_filter_keeps_recent_files()
    {
        var old = Path.Combine(_root, "old.log"); var fresh = Path.Combine(_root, "fresh.log");
        File.WriteAllBytes(old, new byte[300]); File.WriteAllBytes(fresh, new byte[300]);
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-30));
        var cat = new CleanupCategory("logs", "t", "d", new[] { _root }) { MinAgeDays = 14 };
        Assert.Equal(300, new CleanupService().Scan(cat).Bytes);
        new CleanupService().Clean(cat);
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public void Catalog_covers_steam_libraries_on_every_drive_and_risky_items_are_off_by_default()
    {
        var libs = new[] { @"D:\SteamLibrary\steamapps", @"E:\SteamLibrary\steamapps" };
        var cats = CleanupCatalog.Build(libs);
        var shader = cats.Single(c => c.Id == "steam-shader");
        Assert.Contains(@"D:\SteamLibrary\steamapps\shadercache", shader.Roots);
        Assert.Contains(@"E:\SteamLibrary\steamapps\shadercache", shader.Roots);
        var partial = cats.Single(c => c.Id == "steam-partial");
        Assert.Contains(@"E:\SteamLibrary\steamapps\downloading", partial.Roots);
        Assert.False(shader.DefaultOn);
        Assert.False(partial.DefaultOn);                       // would restart half-finished downloads
        Assert.All(cats.Where(c => c.Group == "Developer tools"), c => Assert.False(c.DefaultOn));
        Assert.All(cats.Where(c => c.Group == "Browsers"), c => Assert.True(c.DefaultOn));
        Assert.Equal(cats.Count, cats.Select(c => c.Id).Distinct().Count());
    }

    [Fact]
    public void Every_catalog_root_is_a_cache_folder_never_a_profile_or_drive_root()
    {
        foreach (var c in CleanupCatalog.Build(new[] { @"D:\SteamLibrary\steamapps" }).Where(c => !c.RecycleBin))
            foreach (var root in c.Roots)
            {
                var plain = root.Replace("*", "x");
                Assert.True(CleanupService.IsSafeRoot(plain), $"{c.Id}: {root}");
                // never a bare profile or data folder: the path must name a cache/temp/log/dump style folder
                Assert.Matches(@"(?i)cache|temp|logs|dumps|crash|storage|download|shader|Minidump|LiveKernel|report|queue|startup|webcache|Vault|Explorer|GPUCache|downloading", root);
            }
    }

    [Theory]
    [InlineData(@"C:\")]
    [InlineData(@"C:\Windows")]
    [InlineData("")]
    public void Unsafe_roots_are_refused(string root)
    {
        Assert.False(CleanupService.IsSafeRoot(root));
        Assert.Empty(CleanupService.Enumerate(root));
    }

    [Fact]
    public void Startup_toggle_round_trips_without_removing_the_entry()
    {
        var reg = new FakeRegistry();
        const string run = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run";
        reg.Seed(run, "Discord", "String", @"C:\d.exe");
        var mgr = new StartupManager(reg);

        var item = mgr.List().Single();
        Assert.True(item.Enabled);

        mgr.SetEnabled(item, false);
        Assert.False(mgr.List().Single().Enabled);
        Assert.True(reg.Read(run, "Discord").Exists);

        mgr.SetEnabled(item, true);
        Assert.True(mgr.List().Single().Enabled);
    }
}
