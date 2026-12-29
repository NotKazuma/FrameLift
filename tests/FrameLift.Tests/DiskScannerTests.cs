using FrameLift.Core;

namespace FrameLift.Tests;

public sealed class DiskScannerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lsb-disk-" + Guid.NewGuid().ToString("N"));

    public DiskScannerTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private string Make(string rel, int bytes)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllBytes(p, new byte[bytes]);
        return p;
    }

    [Fact]
    public void Finds_the_biggest_files_and_groups_folders_three_levels_down()
    {
        var big = Make(@"Games\Space\Data\level1.pak", 5_000_000);
        Make(@"Games\Space\Data\deeper\more\x.bin", 1_000);          // rolls up into Games\Space\Data
        Make(@"Games\Space\small.txt", 100);
        Make(@"Docs\a.txt", 200);

        var r = DiskScanner.Scan(_root, minBigBytes: 1_000_000, topFiles: 10, topFolders: 10, null, CancellationToken.None);

        Assert.Equal(big, r.BigFiles.Single().Path);
        Assert.Equal(5_000_000, r.BigFiles[0].Bytes);
        Assert.Equal(4, r.FilesSeen);
        Assert.Equal(Path.Combine(_root, "Games", "Space", "Data"), r.Folders[0].Path);   // grouped at depth 3, not per sub-folder
        Assert.Equal(5_001_000, r.Folders[0].Bytes);
        Assert.False(r.Cancelled);
    }

    [Fact]
    public void Windows_and_bin_folders_at_the_drive_root_are_not_walked()
    {
        Make(@"Windows\System32\huge.dll", 3_000_000);
        Make(@"$Recycle.Bin\S-1\junk.bin", 3_000_000);
        Make(@"System Volume Information\x.dat", 3_000_000);
        Make(@"Keep\Windows\notroot.bin", 2_000_000);                // a folder NAMED Windows deeper down is ordinary
        var r = DiskScanner.Scan(_root, 1_000_000, 10, 10, null, CancellationToken.None);
        Assert.Equal(new[] { Path.Combine(_root, "Keep", "Windows", "notroot.bin") }, r.BigFiles.Select(b => b.Path));
    }

    [Fact]
    public void Biggest_files_list_is_capped_and_sorted_largest_first()
    {
        for (int i = 1; i <= 30; i++) Make($@"f\file{i}.bin", 1_000_000 + i * 1000);
        var r = DiskScanner.Scan(_root, 1_000_000, topFiles: 5, topFolders: 5, null, CancellationToken.None);
        Assert.Equal(5, r.BigFiles.Count);
        Assert.Equal(new long[] { 1_030_000, 1_029_000, 1_028_000, 1_027_000, 1_026_000 }, r.BigFiles.Select(b => b.Bytes).ToArray());
    }

    [Fact]
    public void A_link_to_another_folder_is_not_followed_so_nothing_is_counted_twice()
    {
        var real = Make(@"real\data.bin", 2_000_000);
        try { Directory.CreateSymbolicLink(Path.Combine(_root, "link"), Path.Combine(_root, "real")); }
        catch (Exception) { return; }   // needs privilege on some machines
        var r = DiskScanner.Scan(_root, 1_000_000, 10, 10, null, CancellationToken.None);
        Assert.Equal(new[] { real }, r.BigFiles.Select(b => b.Path));
    }

    [Fact]
    public void A_cancelled_scan_stops_and_says_so()
    {
        Make(@"a\x.bin", 10);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var r = DiskScanner.Scan(_root, 1, 10, 10, null, cts.Token);
        Assert.True(r.Cancelled);
        Assert.Equal(0, r.FilesSeen);
    }

    [Fact]
    public void Progress_is_reported_during_a_scan()
    {
        for (int i = 0; i < 5; i++) Make($@"p\f{i}.txt", 10);
        var seen = new List<DiskProgress>();
        DiskScanner.Scan(_root, 1_000_000, 5, 5, new Progress<DiskProgress>(seen.Add), CancellationToken.None);
        Thread.Sleep(200);   // Progress<T> posts to the thread pool
        Assert.NotEmpty(seen);
    }

    [Fact]
    public void Recycler_refuses_windows_program_files_system_files_roots_and_missing_files()
    {
        var notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "notepad.exe");
        if (File.Exists(notepad)) Assert.True(Recycler.IsProtected(notepad));
        Assert.True(Recycler.IsProtected(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "anything.exe")));
        Assert.True(Recycler.IsProtected(@"C:\pagefile.sys"));
        Assert.True(Recycler.IsProtected(@"D:\"));
        Assert.True(Recycler.IsProtected(Path.Combine(_root, "does-not-exist.bin")));
        Assert.True(Recycler.IsProtected(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FrameLift", "backups", "x.bin")));
        Assert.Throws<InvalidOperationException>(() => Recycler.Send(@"C:\Windows\notepad.exe"));
    }

    [Fact]
    public void Files_inside_installed_games_and_programs_are_never_offered_for_removal()
    {
        var steam = Make(@"SteamLibrary\steamapps\common\Some Game\Content\Paks\pakchunk0.pak", 100);
        var epic = Make(@"Epic Games\Other Game\data.bin", 100);
        var xbox = Make(@"XboxGames\Third\game.exe", 100);
        foreach (var p in new[] { steam, epic, xbox })
        {
            Assert.True(Recycler.IsInstalledSoftware(p), p);
            Assert.True(Recycler.IsProtected(p), p);
            Assert.Throws<InvalidOperationException>(() => Recycler.Send(p));
            Assert.True(File.Exists(p));                                  // and nothing happened to it
        }
        // The same kind of file outside a game folder is the user's own.
        Assert.False(Recycler.IsInstalledSoftware(Make(@"Downloads\movie.mkv", 100)));
        // steamapps\shadercache is not an install folder, only \common\ is.
        Assert.False(Recycler.IsInstalledSoftware(Make(@"SteamLibrary\steamapps\shadercache\x.bin", 100)));
    }

    [Fact]
    public void Deeper_folder_grouping_splits_a_game_library_into_separate_games()
    {
        Make(@"SteamLibrary\steamapps\common\GameA\a.bin", 3_000);
        Make(@"SteamLibrary\steamapps\common\GameB\b.bin", 2_000);
        var shallow = DiskScanner.Scan(_root, 1_000_000, 5, 10, null, CancellationToken.None, folderDepth: 3);
        var deep = DiskScanner.Scan(_root, 1_000_000, 5, 10, null, CancellationToken.None, folderDepth: 4);
        Assert.Single(shallow.Folders);                                   // one "common" lump
        Assert.Equal(new[] { "GameA", "GameB" }, deep.Folders.Select(f => Path.GetFileName(f.Path)).OrderBy(n => n));
    }

    [Fact]
    public void Recycler_allows_an_ordinary_user_file()
    {
        Assert.False(Recycler.IsProtected(Make(@"Downloads\installer.exe", 100)));
    }
}
