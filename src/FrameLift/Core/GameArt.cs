namespace FrameLift.Core;

/// <param name="Path">Image file.</param>
/// <param name="Portrait">True for the tall library cover; false for the wide header (shown cropped to the centre).</param>
public sealed record GameImage(string Path, bool Portrait);

/// <summary>Finds a game's cover art in the Steam client's own library cache. Nothing is downloaded: no cached art means a placeholder tile.</summary>
public static class GameArt
{
    private static readonly string[] PortraitNames = { "library_600x900.jpg", "library_capsule.jpg" };
    private const long MinBytes = 2048; // Steam leaves 1-byte stubs for art it has not fetched

    public static GameImage? Find(string steamRoot, int appId)
    {
        if (appId <= 0) return null;
        var cache = Path.Combine(steamRoot, "appcache", "librarycache");
        try
        {
            var files = new List<string>();
            var dir = Path.Combine(cache, appId.ToString());
            if (Directory.Exists(dir)) files.AddRange(Directory.EnumerateFiles(dir, "*.jpg", SearchOption.AllDirectories));
            // Older Steam clients kept flat files: <appid>_library_600x900.jpg
            if (Directory.Exists(cache)) files.AddRange(Directory.EnumerateFiles(cache, appId + "_*.jpg"));

            bool Big(string f) => new FileInfo(f).Length >= MinBytes;
            foreach (var name in PortraitNames)
                if (files.FirstOrDefault(f => Path.GetFileName(f).EndsWith(name, StringComparison.OrdinalIgnoreCase) && Big(f)) is { } p)
                    return new GameImage(p, true);
            if (files.FirstOrDefault(f => Path.GetFileName(f).EndsWith("library_header.jpg", StringComparison.OrdinalIgnoreCase) && Big(f)) is { } h)
                return new GameImage(h, false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }
}
