using System.Text.RegularExpressions;

namespace FrameLift.Core;

/// <summary>
/// Works out a game's tweaks from what is actually on this PC instead of from a hand-written list: it finds the game's settings
/// folder, reads the INI/CFG files in it, and offers a change only for a key that is really there and whose meaning is unambiguous
/// (an effect that can be switched off, a quality word that can be lowered, Unreal's documented sg.* scale where 0 is lowest).
/// It never invents a key, so a game's config is never filled with settings the game does not know.
/// </summary>
public sealed class GameScanner
{
    private readonly IReadOnlyList<string> _roots;
    private readonly string _localAppData;
    private readonly string _regRoot;
    private List<(string Path, string Norm)>? _index;
    private List<(string Path, string Norm)>? _regIndex;

    /// <param name="roots">Folders whose children (or grandchildren, for "Publisher\Game") are per-game settings folders.</param>
    /// <param name="registryRoot">Key under HKCU whose children (or grandchildren) are per-game settings keys.</param>
    /// <param name="nvidiaDriver">Offer NVIDIA driver-profile tweaks for every game (needs an NVIDIA driver).</param>
    public GameScanner(IReadOnlyList<string> roots, string localAppData, string registryRoot = "Software", bool nvidiaDriver = false)
    {
        _roots = roots; _localAppData = localAppData; _regRoot = registryRoot; _nv = nvidiaDriver;
    }

    private readonly bool _nv;

    // ---- NVIDIA driver profile ----------------------------------------------------------------------------

    private static readonly Regex NotTheGame = new(
        @"unins|crash|launcher|redist|setup|vc_?red|dxsetup|easyanticheat|(^|[^a-z])eac|battleye|(^|[^a-z])be_|prereq|dotnet|cef|webview|handler|updater|installer|helper|benchmark|report|config(urator)?\.exe|activation|bootstrap",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// The game's program files: the larger .exe files in its folder, minus launchers, installers and anti-cheat helpers. A driver profile
    /// is matched by file name, and games often start through a small launcher, so more than one name is returned.
    /// </summary>
    // A driver profile matches by file name alone, so a generic name would hand the game's settings to every program called that.
    private static readonly HashSet<string> GenericExeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "game.exe", "main.exe", "app.exe", "client.exe", "start.exe", "run.exe", "play.exe", "node.exe", "python.exe", "pythonw.exe",
        "java.exe", "javaw.exe", "electron.exe", "cmd.exe", "powershell.exe", "unity.exe", "launcher.exe", "steam.exe", "setup.exe",
    };

    /// <summary>
    /// The game's program files, for matching a driver profile. In order of trust: a program with a "&lt;name&gt;_Data" folder beside it (a Unity game),
    /// then one named like the game, and only if neither exists the largest programs. Launchers, installers, anti-cheat helpers, tools and generic
    /// names are never used.
    /// </summary>
    public static IReadOnlyList<string> FindExecutables(string installDir, string gameName)
    {
        var found = new List<(string Name, string Dir, long Size)>();
        void Walk(string dir, int depth)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
                {
                    var name = Path.GetFileName(f);
                    if (!NotTheGame.IsMatch(name) && !GenericExeNames.Contains(name)) found.Add((name, dir, new FileInfo(f).Length));
                }
                if (depth <= 0) return;
                foreach (var sub in Directory.EnumerateDirectories(dir))
                    if (Path.GetFileName(sub) is not ("Engine" or "Content" or "Plugins" or "_CommonRedist" or "redist" or "__Installer" or "EasyAntiCheat" or "BattlEye"))
                        Walk(sub, depth - 1);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        Walk(installDir, 3);

        var wanted = new[] { gameName, Path.GetFileName(installDir.TrimEnd('\\', '/')) }.Select(GameLocator.Normalize).Where(n => n.Length >= 4).ToList();
        var abbreviations = Abbreviations(gameName).Where(a => a.Length >= 4).ToHashSet();
        bool Unity((string Name, string Dir, long Size) f) => Directory.Exists(Path.Combine(f.Dir, Path.GetFileNameWithoutExtension(f.Name) + "_Data"));
        bool Named((string Name, string Dir, long Size) f)
        {
            var stem = GameLocator.Normalize(Path.GetFileNameWithoutExtension(f.Name));
            if (stem.Length < 4) return false;
            return abbreviations.Contains(stem) || wanted.Any(w => stem.Contains(w) || (w.Contains(stem) && stem.Length * 10 >= w.Length * 6));
        }

        var picked = found.Where(f => Unity(f) || Named(f)).ToList();
        if (picked.Count == 0) picked = found.Where(f => f.Size >= 20_000_000).OrderByDescending(f => f.Size).Take(3).ToList();
        return picked.OrderByDescending(f => f.Size).Select(f => f.Name).Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToList();
    }

    /// <summary>NVIDIA Control Panel's per-game settings, written to a profile for this game's programs only. The game's own files stay untouched.</summary>
    internal static GameTweak[] DriverTweaks()
    {
        const string Src = "https://docs.nvidia.com/nvapi/NvApiDriverSettings_8h.html";
        return new[]
        {
            new GameTweak("nv-power", "NVIDIA: prefer maximum performance",
                "Stops the driver slowing the GPU's clocks between busy moments, which causes uneven frame times. Runs the GPU warmer. Applies to this game only.", Tier.Aggressive, Src,
                Array.Empty<IniSetting>()) { Nv = new[] { new NvSetting(NvIds.PowerMode, NvIds.PowerPreferMax) } },
            new GameTweak("nv-latency", "NVIDIA: low input lag (1 pre-rendered frame)",
                "Lets the CPU run only one frame ahead of the GPU, so what you see is more recent. Same limit as NVIDIA's \"Low Latency: On\". Can cost a few FPS when the CPU is the bottleneck.", Tier.Safe, Src,
                Array.Empty<IniSetting>()) { Nv = new[] { new NvSetting(NvIds.PrerenderLimit, 1) } },
            new GameTweak("nv-shadercache", "NVIDIA: unlimited shader cache",
                "Lets the driver keep every shader it compiles for this game, so the game stops recompiling them (and stuttering) once the default cache fills.", Tier.Safe, Src,
                Array.Empty<IniSetting>()) { Nv = new[] { new NvSetting(NvIds.ShaderCacheMaxSize, NvIds.ShaderCacheUnlimited) } },
            new GameTweak("nv-vsync-off", "NVIDIA: force VSync off",
                "Removes the VSync wait, which lowers input lag and can raise FPS. The picture may tear.", Tier.Aggressive, Src,
                Array.Empty<IniSetting>()) { Nv = new[] { new NvSetting(NvIds.VSyncMode, NvIds.VSyncForceOff) } },
            new GameTweak("nv-texfilter", "NVIDIA: faster texture filtering",
                "NVIDIA Control Panel's \"High performance\" texture filtering. A small FPS gain; distant textures can look slightly less sharp.", Tier.Aggressive, Src,
                Array.Empty<IniSetting>()) { Nv = new[] { new NvSetting(NvIds.TexFilterQuality, NvIds.TexFilterHighPerformance) } },
        };
    }

    public static GameScanner ForThisPc()
    {
        string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var docs = F(Environment.SpecialFolder.MyDocuments);
        var profile = F(Environment.SpecialFolder.UserProfile);
        var local = F(Environment.SpecialFolder.LocalApplicationData);
        return new GameScanner(new[]
        {
            docs, Path.Combine(docs, "My Games"), Path.Combine(profile, "Saved Games"),
            local, F(Environment.SpecialFolder.ApplicationData), Path.Combine(profile, "AppData", "LocalLow"),
        }, local, nvidiaDriver: NvApiDrs.DriverPresent());
    }

    // ---- which games --------------------------------------------------------------------------------------

    private static readonly Regex NotAGame = new(
        @"redistributable|steamworks|steam linux runtime|proton|sdk|dedicated server|wallpaper engine|soundtrack|benchmark|\btool\b|\bdemo\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Every installed game on the PC. Games in the hand-checked catalog keep their verified tweaks; the rest are detected.</summary>
    public IReadOnlyList<InstalledGame> Scan(GameLocator locator)
    {
        var result = new List<InstalledGame>();
        foreach (var (name, appId, dir) in locator.AllInstalled().OrderBy(g => g.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (NotAGame.IsMatch(name)) continue;
            var norm = GameLocator.Normalize(name);
            var known = GameCatalog.All.FirstOrDefault(g => (g.SteamAppId != 0 && g.SteamAppId == appId) || GameLocator.Normalize(g.Name) == norm);
            try
            {
                var def = known ?? Build(name, appId, dir);
                if (_nv && known is not null)
                    def = known with { Tweaks = known.Tweaks.Concat(DriverTweaks()).ToArray(), Executables = FindExecutables(dir, name) };
                result.Add(new InstalledGame(def, dir));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { result.Add(new InstalledGame(new GameDef("auto-" + norm, name, appId, dir, false), dir)); }
        }
        return result;
    }

    // ---- one game -----------------------------------------------------------------------------------------

    private static readonly HashSet<string> GenericFolders = new()
    {
        "microsoft", "packages", "temp", "programs", "nvidia", "google", "steam", "unity", "unrealengine", "games",
        "mygames", "savedgames", "cache", "crashdumps", "low", "common",
    };

    private static readonly Regex SkipFile = new(@"input|bind|key|control|save|log|crash|launcher|account|profile|cache|steam|epic|deps|runtimeconfig|manifest|package|appinfo|localiz|language",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly string[] AntiCheatMarks = { "EasyAntiCheat", "BattlEye", "BEService", "vgc.exe", "PunkBuster", "Ricochet" };

    public GameDef Build(string name, int appId, string installDir)
    {
        var norm = GameLocator.Normalize(name);
        var configDirs = new List<string>();

        // Unreal games keep settings in %LocalAppData%\<Project>\Saved\Config\Windows*. The project name is the folder that has Binaries\Win64.
        string? ueDir = FindUnrealConfig(installDir);
        if (ueDir is not null) configDirs.Add(ueDir);
        foreach (var d in MatchingFolders(name, installDir))
            if (!configDirs.Contains(d, StringComparer.OrdinalIgnoreCase)) configDirs.Add(d);

        var root = configDirs.FirstOrDefault() ?? installDir;
        var files = new List<string>();
        foreach (var d in configDirs) files.AddRange(ConfigFiles(d, 3));
        files.AddRange(ConfigFiles(installDir, 1));
        files = files.Distinct(StringComparer.OrdinalIgnoreCase).Take(80).ToList();

        var entries = new List<Entry>();
        foreach (var f in files) entries.AddRange(Read(f));
        entries.AddRange(RegistryEntries(name, installDir));

        var tweaks = new List<GameTweak>();
        if (ueDir is not null) tweaks.AddRange(GameCatalog.UeTweaks());

        // A setting belongs to the first rule that matches it. Two tweaks changing the same value would undo each other
        // in the wrong order, so each value is claimed once.
        var claimed = new HashSet<Entry>();
        foreach (var rule in Rules)
        {
            var settings = new List<IniSetting>();
            var xml = new List<XmlSetting>();
            var json = new List<JsonSetting>();
            var reg = new List<RegSetting>();
            foreach (var e in entries)
            {
                if (claimed.Contains(e) || !rule.Applies(e)) continue;
                var target = rule.Target(e.Value);
                if (target is null) continue;
                claimed.Add(e);
                var rel = e.Fmt == Format.Registry ? "" : Path.GetRelativePath(root, e.File);
                switch (e.Fmt)
                {
                    case Format.Ini: AddOnce(settings, new IniSetting(rel, e.Section, e.Key, target)); break;
                    case Format.Xml: AddOnce(xml, new XmlSetting(rel, e.XPath!, e.Attr, target)); break;
                    // A JSON string stays a string: put its quotes back around the new text.
                    case Format.Json: AddOnce(json, new JsonSetting(rel, e.XPath!, e.Attr == "string" ? "\"" + target + "\"" : target)); break;
                    case Format.Registry: AddOnce(reg, new RegSetting(e.RegPath!, e.RegName!, target)); break;
                }
                if (settings.Count + xml.Count + json.Count + reg.Count >= 20) break;
            }
            int count = settings.Count + xml.Count + json.Count + reg.Count;
            if (count == 0) continue;
            var where = string.Join(", ", settings.Select(s => s.File).Concat(xml.Select(x => x.File)).Concat(json.Select(j => j.File))
                .Select(Path.GetFileName).Concat(reg.Count > 0 ? new[] { "the registry" } : Array.Empty<string>()).Distinct());
            tweaks.Add(new GameTweak("auto-" + rule.Id, rule.Title, rule.Description + $" ({count} setting{(count == 1 ? "" : "s")} in {where}.)",
                rule.Tier, "Found by FrameLift in this game's own settings. Only settings that already exist there are changed.", settings.ToArray())
            { Xml = xml, Json = json, Registry = reg });
        }

        if (_nv) tweaks.AddRange(DriverTweaks());
        return new GameDef("auto-" + norm, name, appId, root, HasAntiCheat(installDir), tweaks.ToArray())
        {
            Executables = _nv ? FindExecutables(installDir, name) : Array.Empty<string>(),
        };
    }

    private static void AddOnce<T>(List<T> list, T item) { if (!list.Contains(item)) list.Add(item); }

    // ---- registry -----------------------------------------------------------------------------------------

    private static readonly Regex UnityHash = new(@"_h\d+$", RegexOptions.Compiled);

    /// <summary>
    /// Games, Unity ones above all, keep settings as DWORD values under HKCU\Software\&lt;Company&gt;\&lt;Game&gt;. Unity appends a hash to every name
    /// ("UnityGraphicsQuality_h1669003810"), which is stripped for matching and kept for writing. Only DWORDs are read: Unity stores
    /// floats and strings as bytes that cannot be edited safely.
    /// </summary>
    private IEnumerable<Entry> RegistryEntries(string name, string installDir)
    {
        _regIndex ??= BuildRegistryIndex();
        var found = new List<Entry>();
        foreach (var rel in Match(_regIndex, name, installDir).Take(4))
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(rel);
                if (key is null) continue;
                var fullPath = "HKCU\\" + rel;
                AddDwords(key, fullPath, found);
                foreach (var sub in key.GetSubKeyNames().Take(20))
                {
                    using var sk = key.OpenSubKey(sub);
                    if (sk is not null) AddDwords(sk, fullPath + "\\" + sub, found);
                }
            }
            catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        }
        return found;
    }

    private static void AddDwords(Microsoft.Win32.RegistryKey key, string path, List<Entry> found)
    {
        var section = path[(path.LastIndexOf('\\') + 1)..];
        foreach (var valueName in key.GetValueNames().Take(300))
        {
            if (key.GetValueKind(valueName) != Microsoft.Win32.RegistryValueKind.DWord) continue;
            var clean = UnityHash.Replace(valueName, "");
            if (clean.Length == 0 || NotGraphics.IsMatch(clean)) continue;
            var value = Convert.ToString(key.GetValue(valueName), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            found.Add(new Entry("", section, clean, value, Fmt: Format.Registry, RegPath: path, RegName: valueName));
        }
    }

    private List<(string Path, string Norm)> BuildRegistryIndex()
    {
        var list = new List<(string, string)>();
        try
        {
            using var root = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(_regRoot);
            if (root is null) return list;
            foreach (var child in root.GetSubKeyNames())
            {
                var childPath = _regRoot + "\\" + child;
                list.Add((childPath, GameLocator.Normalize(child)));
                try
                {
                    using var ck = root.OpenSubKey(child);
                    foreach (var grand in ck?.GetSubKeyNames() ?? Array.Empty<string>())
                        list.Add((childPath + "\\" + grand, GameLocator.Normalize(grand)));
                }
                catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
            }
        }
        catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
        return list;
    }

    private static bool HasAntiCheat(string installDir)
    {
        try
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(installDir, "*", SearchOption.TopDirectoryOnly))
                if (AntiCheatMarks.Any(m => Path.GetFileName(entry).Contains(m, StringComparison.OrdinalIgnoreCase))) return true;
            foreach (var sub in Directory.EnumerateDirectories(installDir))
            {
                if (Path.GetFileName(sub) is "Engine" or "Content") continue;
                foreach (var entry in Directory.EnumerateFileSystemEntries(sub, "*", SearchOption.TopDirectoryOnly))
                    if (AntiCheatMarks.Any(m => Path.GetFileName(entry).Contains(m, StringComparison.OrdinalIgnoreCase))) return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private string? FindUnrealConfig(string installDir)
    {
        try
        {
            foreach (var project in Directory.EnumerateDirectories(installDir))
            {
                if (!Directory.Exists(Path.Combine(project, "Binaries", "Win64"))) continue;
                var p = Path.GetFileName(project);
                if (p.Equals("Engine", StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var platform in new[] { "Windows", "WindowsNoEditor", "WindowsClient" })
                {
                    var cfg = Path.Combine(_localAppData, p, "Saved", "Config", platform);
                    if (Directory.Exists(cfg)) return cfg;
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// How publishers abbreviate a title in a folder name: the initials of the first few words, then the rest as written.
    /// "Grand Theft Auto V Enhanced" gives "gtavenhanced" (Rockstar's folder is "GTAV Enhanced"); "Red Dead Redemption 2" gives "rdr2".
    /// </summary>
    internal static IEnumerable<string> Abbreviations(string name)
    {
        var words = Regex.Split(name.ToLowerInvariant().Replace("'", ""), "[^a-z0-9]+").Where(w => w.Length > 0).ToArray();
        for (int k = 3; k <= words.Length; k++)
            yield return string.Concat(words.Take(k).Select(w => w[0])) + string.Concat(words.Skip(k));
    }

    private IEnumerable<string> MatchingFolders(string name, string installDir) => Match(_index ??= BuildIndex(), name, installDir);

    private static IEnumerable<string> Match(List<(string Path, string Norm)> index, string name, string installDir)
    {
        var wanted = new[] { name, Path.GetFileName(installDir.TrimEnd('\\', '/')) }
            .Select(GameLocator.Normalize).Where(n => n.Length >= 4).Distinct().ToList();
        var abbreviations = Abbreviations(name).Where(a => a.Length >= 4).ToHashSet();
        foreach (var (path, norm) in index)
        {
            if (norm.Length < 4 || GenericFolders.Contains(norm)) continue;
            if (abbreviations.Contains(norm)) { yield return path; continue; }
            foreach (var w in wanted)
                // Equal, a folder that adds a suffix to the game's name ("GameName2"), or a shortened form that is most of the name.
                // A short folder that merely appears inside a long title ("store" in "PC Store Together") is not a match.
                if (norm == w || (w.Length >= 5 && norm.Contains(w)) || (norm.Length >= 5 && norm.Length * 10 >= w.Length * 7 && w.Contains(norm))) { yield return path; break; }
        }
    }

    private List<(string, string)> BuildIndex()
    {
        var list = new List<(string, string)>();
        foreach (var root in _roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                foreach (var child in Directory.EnumerateDirectories(root))
                {
                    list.Add((child, GameLocator.Normalize(Path.GetFileName(child))));
                    try
                    {
                        foreach (var grand in Directory.EnumerateDirectories(child))
                            list.Add((grand, GameLocator.Normalize(Path.GetFileName(grand))));
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return list;
    }

    private static IEnumerable<string> ConfigFiles(string dir, int depth)
    {
        var found = new List<string>();
        Walk(dir, depth, found);
        return found;
    }

    private static void Walk(string dir, int depth, List<string> found)
    {
        if (found.Count >= 60 || !Directory.Exists(dir)) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var ext = Path.GetExtension(f);
                if (!ext.Equals(".ini", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".xml", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (SkipFile.IsMatch(Path.GetFileNameWithoutExtension(f))) continue;
                if (new FileInfo(f).Length is 0 or > 1_000_000) continue;
                found.Add(f);
            }
            if (depth <= 0) return;
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                if (Path.GetFileName(sub) is "Engine" or "Content" or "Binaries" or "Plugins" or "Logs" or "SaveGames" or "Crashes") continue;
                Walk(sub, depth - 1, found);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    // ---- reading ------------------------------------------------------------------------------------------

    public enum Format { Ini, Xml, Json, Registry }

    /// <param name="XPath">XML element path or JSON property path. Null for INI and registry entries.</param>
    /// <param name="Attr">XML attribute name; for JSON the token type ("string" or "other"), so a string stays a string.</param>
    public sealed record Entry(string File, string Section, string Key, string Value, string? XPath = null, string? Attr = null,
        Format Fmt = Format.Ini, string? RegPath = null, string? RegName = null);

    /// <summary>Reads simple settings out of a JSON file: booleans, numbers and short strings that are properties of an object.
    /// Properties whose name repeats in the same object are left out, because an edit addresses a property by its path.</summary>
    internal static IEnumerable<Entry> ReadJson(string file)
    {
        var found = new List<Entry>();
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(IniFile.Read(file).text,
                new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true });
            CollectJson(file, doc.RootElement, "", "", found);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or IOException or UnauthorizedAccessException) { }
        return found;
    }

    private static void CollectJson(string file, System.Text.Json.JsonElement obj, string path, string parent, List<Entry> found)
    {
        if (obj.ValueKind != System.Text.Json.JsonValueKind.Object || found.Count >= 3000) return;
        var props = obj.EnumerateObject().ToList();
        foreach (var p in props.GroupBy(p => p.Name).Where(g => g.Count() == 1).Select(g => g.First()))
        {
            if (p.Name.Contains('/')) continue;
            var full = path.Length == 0 ? p.Name : path + "/" + p.Name;
            if (NotGraphics.IsMatch(p.Name) || NotGraphics.IsMatch(parent)) { CollectJson(file, p.Value, full, p.Name, found); continue; }
            switch (p.Value.ValueKind)
            {
                case System.Text.Json.JsonValueKind.True: found.Add(new Entry(file, parent, p.Name, "true", full, "other", Format.Json)); break;
                case System.Text.Json.JsonValueKind.False: found.Add(new Entry(file, parent, p.Name, "false", full, "other", Format.Json)); break;
                case System.Text.Json.JsonValueKind.Number: found.Add(new Entry(file, parent, p.Name, p.Value.GetRawText(), full, "other", Format.Json)); break;
                case System.Text.Json.JsonValueKind.String:
                    var s = p.Value.GetString() ?? "";
                    // Only plain words: anything with quotes, backslashes or odd characters is not a setting we can write back safely.
                    if (s.Length is > 0 and < 30 && Regex.IsMatch(s, @"^[A-Za-z0-9 ._-]+$")) found.Add(new Entry(file, parent, p.Name, s, full, "string", Format.Json));
                    break;
                case System.Text.Json.JsonValueKind.Object: CollectJson(file, p.Value, full, p.Name, found); break;
            }
        }
    }

    /// <summary>Reads simple settings out of an XML file: an element's "value" attribute, or the text of a leaf element. Only elements whose
    /// name is unique under their parent are listed, because <see cref="XmlConfig"/> addresses an element by name and takes the first.</summary>
    internal static IEnumerable<Entry> ReadXml(string file)
    {
        var found = new List<Entry>();
        try
        {
            var doc = System.Xml.Linq.XDocument.Parse(IniFile.Read(file).text);
            if (doc.Root is not null) Collect(file, doc.Root, doc.Root.Name.LocalName, "", found);
        }
        catch (Exception e) when (e is System.Xml.XmlException or IOException or UnauthorizedAccessException) { }
        return found;
    }

    private static void Collect(string file, System.Xml.Linq.XElement el, string path, string parent, List<Entry> found)
    {
        if (found.Count >= 3000) return;
        var name = el.Name.LocalName;
        if (!NotGraphics.IsMatch(name) && !NotGraphics.IsMatch(parent))
        {
            var attr = el.Attribute("value");
            if (attr is not null && attr.Value.Length > 0) found.Add(new Entry(file, parent, name, attr.Value.Trim(), path, "value", Format.Xml));
            else if (!el.HasElements && el.Value.Trim().Length > 0 && el.Value.Trim().Length < 40 && !el.Attributes().Any())
                found.Add(new Entry(file, parent, name, el.Value.Trim(), path, null, Format.Xml));
        }
        foreach (var group in el.Elements().GroupBy(c => c.Name.LocalName))
            if (group.Count() == 1) Collect(file, group.First(), path + "/" + group.Key, name, found);
    }

    private static readonly Regex NotGraphics = new(@"key|bind|input|control|mouse|sens|volume|audio|voice|chat|name|path|dir|file|url|server|token",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    internal static IEnumerable<Entry> Read(string file)
    {
        if (file.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) { foreach (var x in ReadXml(file)) yield return x; yield break; }
        if (file.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) { foreach (var x in ReadJson(file)) yield return x; yield break; }
        string text;
        try { text = IniFile.Read(file).text; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { yield break; }
        string? section = null;
        foreach (var raw in text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None))
        {
            var t = raw.Trim();
            if (t.Length > 1 && t[0] == '[' && t[^1] == ']') { section = t[1..^1].Trim(); continue; }
            if (section is null || section.Length == 0 || t.Length == 0 || t[0] is ';' or '#') continue;
            int eq = t.IndexOf('=');
            if (eq <= 0) continue;
            var key = t[..eq].Trim();
            var value = t[(eq + 1)..].Trim();
            if (key.Length == 0 || value.Length == 0 || NotGraphics.IsMatch(key) || NotGraphics.IsMatch(section)) continue;
            yield return new Entry(file, section, key, value);
        }
    }

    // ---- what a value means -------------------------------------------------------------------------------

    private static string Match(string like, string to) =>
        like.All(c => !char.IsLetter(c) || char.IsUpper(c)) && like.Any(char.IsLetter) ? to.ToUpperInvariant()
        : char.IsUpper(like[0]) ? char.ToUpperInvariant(to[0]) + to[1..] : to;

    /// <summary>"True" to "False", "1" to "0", "On" to "Off" (case kept). Anything else (a number above 1, a name) is not clearly a switch.</summary>
    internal static string? OffSwitch(string v) => v.ToLowerInvariant() switch
    {
        "true" => Match(v, "false"),
        "1" => "0",
        "on" => Match(v, "off"),
        "yes" => Match(v, "no"),
        "enabled" => Match(v, "disabled"),
        // Already off: map to itself. After a tweak is applied the file holds these values, and a rescan must still
        // produce the same tweak, or its switch would disappear while the change is still in place.
        "false" or "0" or "off" or "no" or "disabled" => v,
        _ => null,
    };

    /// <summary>For effects where 0 is off whatever the scale: a switch, or any plain number.</summary>
    internal static string? OffEffect(string v) =>
        OffSwitch(v) ?? (Regex.IsMatch(v, @"^-?\d+(\.\d+)?$") ? "0" : null);

    private static readonly HashSet<string> HighWords = new(StringComparer.OrdinalIgnoreCase)
    { "ultra", "very high", "veryhigh", "high", "medium", "max", "maximum", "epic", "extreme", "ultra high", "ultrahigh" };

    // "Low" maps to itself for the same reason as the off values above.
    internal static string? Lower(string v) => HighWords.Contains(v) ? Match(v, "Low") : v.Equals("low", StringComparison.OrdinalIgnoreCase) ? v : null;

    internal static string? LowerOrOff(string v) => Lower(v) ?? OffSwitch(v);

    // ---- the rules ----------------------------------------------------------------------------------------

    private sealed record Rule(string Id, string Title, string Description, Tier Tier, Regex Key, Func<string, string?> Target, string? Section = null)
    {
        public bool Applies(Entry e) => Key.IsMatch(e.Key) && (Section is null || e.Section.Equals(Section, StringComparison.OrdinalIgnoreCase));
    }

    private static Regex K(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Rule[] Rules =
    {
        new("blur", "Turn off motion blur", "Removes a post-processing effect that costs frames and smears the picture.", Tier.Safe,
            K(@"motion.?blur|moblur"), OffEffect),
        new("dof", "Turn off depth of field", "Removes the background blur effect. Small gain, sharper picture.", Tier.Safe,
            K(@"depth.?of.?field|(^|[^a-z])dof([^a-z]|$)"), OffEffect),
        new("grain", "Turn off film grain, chromatic aberration and lens flare", "Cosmetic camera effects that cost a little and blur the image.", Tier.Safe,
            K(@"film.?grain|chromatic|lens.?flare|lens.?dirt"), OffEffect),
        new("vsync", "Turn off VSync", "Lowers input lag and can raise FPS. The picture may tear.", Tier.Safe,
            K(@"v.?sync|vertical.?sync"), OffSwitch),
        new("shadows", "Lower shadow quality to Low", "Shadows are one of the most expensive settings. Biggest gain on a weak GPU, flatter look.", Tier.Aggressive,
            K(@"shadow"), Lower),
        new("lighting", "Turn off ambient occlusion, volumetric light and reflections", "Heavy lighting effects that a GTX-class GPU struggles with.", Tier.Aggressive,
            K(@"ambient.?occlusion|ssao|hbao|gtao|volumetric|god.?ray|screen.?space.?reflection|reflection"), LowerOrOff),
        new("aa", "Lower or turn off anti-aliasing", "Edges look rougher, but frames come back.", Tier.Aggressive,
            K(@"anti.?alias|msaa|fxaa|smaa|(^|[^a-z])taa([^a-z]|$)"), LowerOrOff),
        new("unity-quality", "Unity: lowest graphics preset", "Switches the game to the first preset in its quality list, which Unity orders from lowest up unless the developer changed it.", Tier.Aggressive,
            K(@"^UnityGraphicsQuality$"), _ => "0"),
        new("ue-groups","Unreal: lowest shadows, effects, post-processing and shading", "Sets Epic's own scalability groups to Low (0).", Tier.Aggressive,
            K(@"^sg\.(Shadow|PostProcess|Effects|Foliage|Shading|AntiAliasing)Quality$"), _ => "0", "ScalabilityGroups"),
        new("ue-groups-max", "Unreal: lowest view distance, textures and reflections", "Epic's Low (0) for the rest of the scalability groups. Looks rough.", Tier.Extreme,
            K(@"^sg\.(ViewDistance|Texture|GlobalIllumination|Reflection)Quality$"), _ => "0", "ScalabilityGroups"),
    };
}
