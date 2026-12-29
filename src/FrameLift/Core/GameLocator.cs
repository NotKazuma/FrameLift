using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace FrameLift.Core;

/// <summary>Finds where a catalog game is installed, whichever launcher it came from: Steam by app id, Epic and GOG by name.</summary>
public sealed class GameLocator
{
    private readonly IReadOnlyList<string> _steamLibs;
    private readonly IReadOnlyList<(string Name, string Dir)> _others;

    public GameLocator(IReadOnlyList<string> steamLibs, IReadOnlyList<(string Name, string Dir)> others)
    {
        _steamLibs = steamLibs; _others = others;
    }

    /// <summary>Reads the real launchers on this PC.</summary>
    public static GameLocator ForThisPc()
    {
        var others = new List<(string, string)>();
        others.AddRange(EpicInstalls(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Epic", "EpicGamesLauncher", "Data", "Manifests")));
        others.AddRange(GogInstalls());
        return new GameLocator(SteamLocator.LibraryFolders(SteamLocator.SteamRoot()), others);
    }

    /// <summary>Every game installed through Steam, Epic or GOG (name, Steam app id or 0, install folder), whether or not we know it.</summary>
    public IEnumerable<(string Name, int AppId, string Dir)> AllInstalled()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in SteamLocator.AllInstalled(_steamLibs))
            if (seen.Add(s.Dir)) yield return s;
        foreach (var (name, dir) in _others)
            if (Directory.Exists(dir) && seen.Add(dir)) yield return (name, 0, dir);
    }

    public string? FindInstall(GameDef g)
    {
        if (g.SteamAppId != 0 && SteamLocator.FindInstall(_steamLibs, g.SteamAppId) is { } steam) return steam;
        var want = Normalize(g.Name);
        foreach (var (name, dir) in _others)
            if (Normalize(name) == want && Directory.Exists(dir)) return dir;
        return null;
    }

    /// <summary>Lower-case letters and digits only, so "Assassin's Creed: Odyssey" and "assassins creed odyssey" match.</summary>
    public static string Normalize(string s) => Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]", "");

    /// <summary>Epic keeps one JSON manifest per installed game. Unreadable ones are skipped, never fatal.</summary>
    public static IEnumerable<(string Name, string Dir)> EpicInstalls(string manifestDir)
    {
        if (!Directory.Exists(manifestDir)) yield break;
        foreach (var file in Directory.EnumerateFiles(manifestDir, "*.item"))
        {
            string? name = null, dir = null;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                var r = doc.RootElement;
                if (r.TryGetProperty("DisplayName", out var n)) name = n.GetString();
                if (r.TryGetProperty("InstallLocation", out var l)) dir = l.GetString();
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
            if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(dir)) yield return (name!, dir!);
        }
    }

    /// <summary>GOG Galaxy registers each game under HKLM\SOFTWARE\WOW6432Node\GOG.com\Games.</summary>
    public static IEnumerable<(string Name, string Dir)> GogInstalls()
    {
        var found = new List<(string, string)>();
        try
        {
            using var games = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
            if (games is null) return found;
            foreach (var id in games.GetSubKeyNames())
            {
                using var k = games.OpenSubKey(id);
                if (k?.GetValue("gameName") is string n && k.GetValue("path") is string p) found.Add((n, p));
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return found;
    }
}
