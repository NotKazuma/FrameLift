using System.Text;
using System.Text.RegularExpressions;

namespace FrameLift.Core;

/// <summary>How far a tweak goes. Safe stays inside what the game's menu allows, Aggressive is the menu's floor and then some, Extreme goes below it.</summary>
public enum Tier { Safe, Aggressive, Extreme }

/// <param name="File">Path relative to a config root, e.g. <c>Fallout4Prefs.ini</c>.</param>
public sealed record IniSetting(string File, string Section, string Key, string Value);

/// <param name="Source">Where the setting came from. Every entry must have one: no setting is shipped on guesswork.</param>
public sealed record GameTweak(string Id, string Title, string Description, Tier Tier, string Source, params IniSetting[] Settings)
{
    /// <summary>Create the file if the game has not made it (Unreal's Engine.ini usually does not exist until someone adds it).</summary>
    public bool CanCreate { get; init; }

    /// <summary>XML edits, for games whose config is not an INI file.</summary>
    public IReadOnlyList<XmlSetting> Xml { get; init; } = Array.Empty<XmlSetting>();

    /// <summary>Tweaks sharing a group change the same settings at different strengths, so only one can be on at a time.</summary>
    public string? Group { get; init; }

    /// <summary>JSON edits, for games that keep their settings in a .json file.</summary>
    public IReadOnlyList<JsonSetting> Json { get; init; } = Array.Empty<JsonSetting>();

    /// <summary>DWORD values under HKCU, for games (mostly Unity ones) that keep their settings in the registry.</summary>
    public IReadOnlyList<RegSetting> Registry { get; init; } = Array.Empty<RegSetting>();

    /// <summary>NVIDIA driver profile settings for this game's executables. Nothing in the game's own files is touched.</summary>
    public IReadOnlyList<NvSetting> Nv { get; init; } = Array.Empty<NvSetting>();

    public int ChangeCount => Settings.Length + Xml.Count + Json.Count + Registry.Count + Nv.Count;
    public IEnumerable<string> Files => Settings.Select(s => s.File).Concat(Xml.Select(x => x.File)).Concat(Json.Select(j => j.File)).Distinct();
}

/// <param name="SteamAppId">Used to find the install; 0 when the game is not on Steam.</param>
/// <param name="ConfigRoot">Folder holding the config. May contain {Documents}, {AppData}, {LocalAppData} or {GameDir}, and several
/// alternatives separated by '|' (the first one that exists wins), because games keep their settings in different places.</param>
/// <param name="AntiCheat">Games with online anti-cheat: only Safe-tier edits are offered, since modified configs can get flagged.</param>
public sealed record GameDef(string Id, string Name, int SteamAppId, string ConfigRoot, bool AntiCheat, params GameTweak[] Tweaks)
{
    /// <summary>File names (not paths) of the game's programs, such as <c>Cyberpunk2077.exe</c>. Needed for NVIDIA driver profiles.</summary>
    public IReadOnlyList<string> Executables { get; init; } = Array.Empty<string>();
}

public static class GameCatalog
{
    // ---- Unreal Engine games --------------------------------------------------------------------------
    // The cvars below are the ones Epic's Scalability Reference lists as set by the Low level (0) of
    // sg.PostProcessQuality, sg.ShadowQuality and sg.EffectsQuality. Config folders come from player and
    // modder guides. Unreal builds sometimes ignore Engine.ini after a patch.
    private const string UeDocs = "https://dev.epicgames.com/documentation/en-us/unreal-engine/scalability-reference-for-unreal-engine";

    internal static GameTweak[] UeTweaks() => new[]
    {
        new GameTweak("ue-post", "Turn off motion blur and depth of field",
            "Removes two post-processing effects. Small FPS gain, and many people prefer the sharper picture.", Tier.Safe, UeDocs,
            new IniSetting("Engine.ini", "SystemSettings", "r.MotionBlurQuality", "0"),
            new IniSetting("Engine.ini", "SystemSettings", "r.DepthOfFieldQuality", "0")) { CanCreate = true },
        new GameTweak("ue-vram", "Keep textures inside your video memory",
            "Stops the engine reserving more texture memory than the GPU has. Going over spills into system RAM and causes stutter, which matters on a 6 GB card. No visual cost.", Tier.Safe,
            "https://dev.epicgames.com/documentation/en-us/unreal-engine/texture-streaming-configuration-in-unreal-engine",
            new IniSetting("Engine.ini", "SystemSettings", "r.Streaming.LimitPoolSizeToVRAM", "1")) { CanCreate = true },
        new GameTweak("ue-res-75", "Render at 75% resolution (softer picture, much higher FPS)",
            "Draws the 3D scene at three quarters of the screen size and scales it up. The biggest single FPS gain on a weak GPU. Some games override this setting.", Tier.Extreme, UeDocs.Replace("scalability-reference-for-unreal-engine", "screen-percentage-with-temporal-upscale-in-unreal-engine"),
            new IniSetting("Engine.ini", "SystemSettings", "r.ScreenPercentage", "75")) { CanCreate = true },
        new GameTweak("ue-low-effects","Lowest shadows and effects (looks much flatter)",
            "Epic's own Low level for shadows (resolution 512) and effects (no screen-space reflections, lowest detail mode). Biggest gain on weak GPUs, biggest visual cost.", Tier.Aggressive, UeDocs,
            new IniSetting("Engine.ini", "SystemSettings", "r.ShadowQuality", "0"),
            new IniSetting("Engine.ini", "SystemSettings", "r.Shadow.MaxResolution", "512"),
            new IniSetting("Engine.ini", "SystemSettings", "r.SSR", "0"),
            new IniSetting("Engine.ini", "SystemSettings", "r.DetailMode", "0")) { CanCreate = true },
    };

    private static readonly GameDef[] Unreal =
    {
        new("hogwarts-legacy", "Hogwarts Legacy", 990080, @"{LocalAppData}\Hogwarts Legacy\Saved\Config\WindowsNoEditor", false, UeTweaks()),
        new("black-myth-wukong", "Black Myth: Wukong", 2358720, @"{LocalAppData}\b1\Saved\Config\Windows", false, UeTweaks()),
        new("stellar-blade", "Stellar Blade", 0, @"{LocalAppData}\SB\Saved\Config\WindowsNoEditor", false, UeTweaks()),
        new("gothic-1-remake", "Gothic 1 Remake", 0, @"{LocalAppData}\G1R\Saved\Config\Windows", false, UeTweaks()),
        // Online co-op with anti-cheat: only the safe tweak is offered.
        new("ready-or-not", "Ready or Not", 0, @"{LocalAppData}\ReadyOrNot\Saved\Config\Windows", true, UeTweaks()),
    };

    // ---- Bethesda games -------------------------------------------------------------------------------
    // Section and key names were checked against real SkyrimPrefs.ini / Fallout4Prefs.ini files. Values are
    // community-reported (see each Source), so they are labelled as such. Fallout 4 edits go into Fallout4Custom.ini,
    // the game's own override file that PCGamingWiki says to create if it does not exist, so it works even before the
    // game has been run and the launcher's presets do not rewrite it.
    private const string SseLowSpec = "https://pastebin.com/dj57rVgL";
    private const string SseDocs = "https://www.pcgamingwiki.com/wiki/The_Elder_Scrolls_V:_Skyrim_Special_Edition";

    private static readonly GameDef[] Bethesda =
    {
        // Level 2 is Skyrim's own Low preset, copied from the Low.ini that ships in the game folder (every value
        // below was read from that file). Level 3 goes past it, using values from a low-spec creator's published config.
        new("skyrim-se", "Skyrim Special Edition", 489830, @"{Documents}\My Games\Skyrim Special Edition", false,
            new GameTweak("sse-godrays", "Turn off volumetric lighting (god rays)",
                "Removes the light shafts. A solid FPS gain on weak GPUs. The launcher's Low preset does this too.", Tier.Safe,
                SseDocs,
                new IniSetting("SkyrimPrefs.ini", "Display", "bVolumetricLightingEnable", "0")),

            new GameTweak("sse-low-preset", "The launcher's Low preset, applied for real",
                "Exactly the values Skyrim's own Low graphics preset uses (shadows 1024 at 3000 distance, no decals, no reflections, short grass and terrain distance). Applying it here also survives the launcher resetting your choices.", Tier.Aggressive,
                SseDocs,
                new IniSetting("SkyrimPrefs.ini", "General", "uLargeRefLODGridSize", "5"),
                new IniSetting("SkyrimPrefs.ini", "Display", "iShadowMapResolution", "1024"),
                new IniSetting("SkyrimPrefs.ini", "Display", "iNumFocusShadow", "1"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fShadowDistance", "3000.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "bVolumetricLightingEnable", "0"),
                new IniSetting("SkyrimPrefs.ini", "Display", "iVolumetricLightingQuality", "0"),
                new IniSetting("SkyrimPrefs.ini", "Display", "bScreenSpaceReflectionEnabled", "0"),
                new IniSetting("SkyrimPrefs.ini", "Display", "bUsePrecipitationOcclusion", "0"),
                new IniSetting("SkyrimPrefs.ini", "Display", "bUse64bitsHDRRenderTarget", "0"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fMeshLODLevel1FadeDist", "4000.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fMeshLODLevel2FadeDist", "1600.0000"),
                new IniSetting("SkyrimPrefs.ini", "Decals", "bDecals", "0"),
                new IniSetting("SkyrimPrefs.ini", "Decals", "bSkinnedDecals", "0"),
                new IniSetting("SkyrimPrefs.ini", "Decals", "uMaxDecals", "0"),
                new IniSetting("SkyrimPrefs.ini", "Decals", "uMaxSkinDecals", "0"),
                new IniSetting("SkyrimPrefs.ini", "Decals", "iMaxDecalsPerFrame", "0"),
                new IniSetting("SkyrimPrefs.ini", "Decals", "iMaxSkinDecalsPerFrame", "0"),
                new IniSetting("SkyrimPrefs.ini", "LOD", "fLODFadeOutMultObjects", "5.0000"),
                new IniSetting("SkyrimPrefs.ini", "LOD", "fLODFadeOutMultActors", "5.0000"),
                new IniSetting("SkyrimPrefs.ini", "LOD", "fLODFadeOutMultItems", "1.5000"),
                new IniSetting("SkyrimPrefs.ini", "Grass", "fGrassStartFadeDistance", "1000.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fTreeLoadDistance", "12500.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fBlockLevel0Distance", "15000.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fBlockLevel1Distance", "25000.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fBlockMaximumDistance", "100000.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fSplitDistanceMult", "0.5000")),

            // Below the Low preset. From the config LowSpecGamer published for a dual-core laptop with Intel HD 4000
            // graphics (linked from his video's description); every key was checked against a real SkyrimPrefs.ini.
            new GameTweak("sse-shadows-min", "Tiny shadows (below the launcher's lowest)",
                "Shadow resolution 512 and 3000 distance. Shadows get blocky and can show dark artifacts. From a low-spec creator's config.", Tier.Extreme,
                SseLowSpec,
                new IniSetting("SkyrimPrefs.ini", "Display", "iShadowMapResolution", "512"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fShadowDistance", "3000.0000")),
            new GameTweak("sse-water-off", "Turn off water effects",
                "No water reflections, refraction, depth or ripples: water becomes a flat surface. Not available in the launcher. From a low-spec creator's config.", Tier.Extreme,
                SseLowSpec,
                new IniSetting("SkyrimPrefs.ini", "Water", "bUseWaterDisplacements", "0"),
                new IniSetting("SkyrimPrefs.ini", "Water", "bUseWaterRefractions", "0"),
                new IniSetting("SkyrimPrefs.ini", "Water", "bUseWaterReflections", "0"),
                new IniSetting("SkyrimPrefs.ini", "Water", "bUseWaterDepth", "0")),
            new GameTweak("sse-no-grass", "Turn off grass",
                "Grass fade distance zero, so no grass is drawn. A large saving in open fields. From a low-spec creator's config.", Tier.Extreme,
                SseLowSpec,
                new IniSetting("SkyrimPrefs.ini", "Grass", "fGrassStartFadeDistance", "0.0000"),
                new IniSetting("SkyrimPrefs.ini", "Grass", "fGrassMaxStartFadeDistance", "0.0000"),
                new IniSetting("SkyrimPrefs.ini", "Grass", "fGrassMinStartFadeDistance", "0.0000")),
            new GameTweak("sse-trees-min", "Cheapest trees",
                "Trees stop casting shadows, animated trees are off, and trees switch to flat models almost immediately. From a low-spec creator's config.", Tier.Extreme,
                SseLowSpec,
                new IniSetting("SkyrimPrefs.ini", "Display", "bTreesReceiveShadows", "0"),
                new IniSetting("SkyrimPrefs.ini", "Trees", "bRenderSkinnedTrees", "0"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fTreesMidLODSwitchDist", "0.0000")),
            new GameTweak("sse-view-min", "Tiny view distance (the world close up only)",
                "Terrain, trees, objects and lights fade out very close to you and distant scenery disappears. The biggest saving and the biggest change to how the game looks. From a low-spec creator's config.", Tier.Extreme,
                SseLowSpec,
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fTreeLoadDistance", "500.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fBlockMaximumDistance", "1000.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fBlockLevel0Distance", "100.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fBlockLevel1Distance", "100.0000"),
                new IniSetting("SkyrimPrefs.ini", "TerrainManager", "fSplitDistanceMult", "0.5000"),
                new IniSetting("SkyrimPrefs.ini", "MAIN", "fSkyCellRefFadeDistance", "1000.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fMeshLODLevel1FadeDist", "1000.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fMeshLODLevel2FadeDist", "600.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fMeshLODLevel1FadeTreeDistance", "1844.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fMeshLODLevel2FadeTreeDistance", "1048.0000"),
                new IniSetting("SkyrimPrefs.ini", "Display", "fLightLODStartFade", "1500.0000"),
                new IniSetting("SkyrimPrefs.ini", "General", "uLargeRefLODGridSize", "5"),
                new IniSetting("SkyrimPrefs.ini", "LOD", "fLODFadeOutMultObjects", "1.0000"),
                new IniSetting("SkyrimPrefs.ini", "LOD", "fLODFadeOutMultItems", "1.0000"),
                new IniSetting("SkyrimPrefs.ini", "LOD", "fLODFadeOutMultActors", "2.0000"))),
        new("fallout4", "Fallout 4", 377160, @"{Documents}\My Games\Fallout4", false,
            new GameTweak("fo4-no-dof", "Turn off depth of field and bokeh",
                "Removes two post-processing blur effects. Saves some GPU work with little visual loss.", Tier.Safe,
                "https://chazu.arkku.net/mod/fo4/tweaks/fallout4_tweaks",
                new IniSetting("Fallout4Custom.ini", "Imagespace", "bDoDepthOfField", "0"),
                new IniSetting("Fallout4Custom.ini", "Imagespace", "bScreenSpaceBokeh", "0")) { CanCreate = true },
            new GameTweak("fo4-godrays", "Turn off volumetric lighting (god rays)",
                "Removes the light shafts, the most expensive effect in the game. Community-reported.", Tier.Safe,
                "https://steamcommunity.com/sharedfiles/filedetails/?id=1652401594",
                new IniSetting("Fallout4Custom.ini", "Display", "bVolumetricLightingEnable", "0")) { CanCreate = true },
            new GameTweak("fo4-shadows-min", "Short shadow distance (below the launcher's lowest)",
                "Shadow distance 2500, much shorter than the launcher allows. Shadows pop in noticeably. Community-reported.", Tier.Extreme,
                "https://segmentnext.com/fallout-4-pc-tweaks-guide-improve-performance-edit-fallout4prefs-ini-and-graphics/",
                new IniSetting("Fallout4Custom.ini", "Display", "fDirShadowDistance", "2500.0000"),
                new IniSetting("Fallout4Custom.ini", "Display", "fShadowDistance", "2500.0000")) { CanCreate = true }),
    };

    // ---- Other engines --------------------------------------------------------------------------------
    // Element names and the values they take (kSettingLevel_Low and so on) were checked against a real
    // system.xml and GraphicsConfig.xml. Which values to use comes from the linked player guides.
    private const string Rdr2Xml = "rage__fwuiSystemSettingsCollection";
    // Video that walks through editing system.xml by hand and lists the resolution-scale values (SettingScale_Mode3o4 = 75%, 1o2 = 50%).
    private const string Rdr2Video = "https://www.youtube.com/watch?v=RE5zNnx63xg";

    private static readonly GameDef[] Others =
    {
        new("rdr2", "Red Dead Redemption 2", 1174180, @"{Documents}\Rockstar Games\Red Dead Redemption 2\Settings", false,
            new GameTweak("rdr2-low", "Low tessellation, shadows, particles and water",
                "Sets the heaviest graphics options to Low. Opening the game's graphics menu afterwards resets them. Community-reported.", Tier.Aggressive,
                "https://steamcommunity.com/app/1174180/discussions/0/1750142370278645736/")
            {
                Xml = new[]
                {
                    new XmlSetting("system.xml", Rdr2Xml + "/graphics/tessellation", null, "kSettingLevel_Low"),
                    new XmlSetting("system.xml", Rdr2Xml + "/graphics/farShadowQuality", null, "kSettingLevel_Low"),
                    new XmlSetting("system.xml", Rdr2Xml + "/advancedGraphics/terrainShadowQuality", null, "kSettingLevel_Low"),
                    new XmlSetting("system.xml", Rdr2Xml + "/graphics/particleQuality", null, "kSettingLevel_Low"),
                    new XmlSetting("system.xml", Rdr2Xml + "/advancedGraphics/waterReflectionQuality", null, "kSettingLevel_Low"),
                },
            },
            new GameTweak("rdr2-post", "Turn off motion blur and lower ambient occlusion",
                "Motion blur off and ambient occlusion from Ultra down to Low. Small to medium FPS gain. Community-reported.", Tier.Safe,
                Rdr2Video)
            {
                Xml = new[]
                {
                    new XmlSetting("system.xml", Rdr2Xml + "/advancedGraphics/motionBlur", "value", "false"),
                    new XmlSetting("system.xml", Rdr2Xml + "/graphics/ssao", null, "kSettingLevel_Low"),
                },
            },
            new GameTweak("rdr2-res-75", "Render at 75% resolution",
                "The biggest single GPU saving: the game draws fewer pixels and scales the picture up, so it looks softer. Community-reported.", Tier.Aggressive,
                Rdr2Video)
            {
                Group = "rdr2-scale",
                Xml = new[] { new XmlSetting("system.xml", Rdr2Xml + "/advancedGraphics/scalingMode", null, "kSettingScale_Mode3o4") },
            },
            new GameTweak("rdr2-res-50", "Render at 50% resolution (very soft picture)",
                "Renders at half the width and height (a quarter of the pixels): a large FPS gain and a clearly blurry image. Community-reported.", Tier.Extreme,
                Rdr2Video)
            {
                Group = "rdr2-scale",
                Xml = new[] { new XmlSetting("system.xml", Rdr2Xml + "/advancedGraphics/scalingMode", null, "kSettingScale_Mode1o2") },
            },
            new GameTweak("rdr2-lod", "Shorter object draw distance (below the menu)",
                "Level-of-detail scale 0.75; the menu does not go below 1.0. Players report 10 to 25 extra FPS, with distant objects appearing closer in. Community-reported.", Tier.Extreme,
                "https://steamcommunity.com/app/1174180/discussions/0/1750142483353368985/")
            {
                Xml = new[] { new XmlSetting("system.xml", Rdr2Xml + "/advancedGraphics/lodScale", "value", "0.750000") },
            }),

        // Elden Ring has online anti-cheat, so only the safe tweak is offered.
        new("elden-ring", "Elden Ring", 1245620, @"{AppData}\EldenRing", true,
            new GameTweak("er-post", "Turn off motion blur, depth of field and ambient occlusion",
                "Disables three post-processing effects in the graphics config. Re-opening the in-game graphics menu can reset them. Community-reported.", Tier.Safe,
                "https://steamcommunity.com/app/1245620/discussions/0/601891815092652354")
            {
                Xml = new[]
                {
                    new XmlSetting("GraphicsConfig.xml", "config/MotionBlur", null, "DISABLE"),
                    new XmlSetting("GraphicsConfig.xml", "config/DepthOfField", null, "DISABLE"),
                    new XmlSetting("GraphicsConfig.xml", "config/SSAO", null, "DISABLE"),
                },
            }),
    };

    // ---- More single-player games (locations from PCGamingWiki; values from the linked sources) ---------------
    private const string PcgwCyberpunk = "https://www.pcgamingwiki.com/wiki/Cyberpunk_2077";

    private static readonly GameDef[] MoreGames =
    {
        // Cyberpunk keeps this override file in its install folder, not in Documents or AppData. The game reads any
        // .ini in that folder. The wiki's tweak was tested on an early (2020) version, so it is labelled as such.
        new("cyberpunk-2077", "Cyberpunk 2077", 1091500, @"{GameDir}\engine\config\platform\pc", false,
            new GameTweak("cp-ssr", "Turn off screen-space reflections",
                "Removes the reflective shine on wet roads and glass. A big saving on weak GPUs. Community-reported on an early version.", Tier.Aggressive,
                PcgwCyberpunk,
                new IniSetting("user.ini", "Developer/FeatureToggles", "ScreenSpaceReflection", "false")) { CanCreate = true, Group = "cp-fx" },
            new GameTweak("cp-ssr-taa", "Turn off reflections and temporal anti-aliasing (grainy image)",
                "Also removes the anti-aliasing the game relies on, so edges look jagged and hair and foliage look noisy. Community-reported on an early version.", Tier.Extreme,
                PcgwCyberpunk,
                new IniSetting("user.ini", "Developer/FeatureToggles", "Antialiasing", "false"),
                new IniSetting("user.ini", "Developer/FeatureToggles", "ScreenSpaceReflection", "false")) { CanCreate = true, Group = "cp-fx" }),

        // Starfield's StarfieldCustom.ini is its override file (PCGamingWiki: create it if missing). The key and its default
        // (1) come from Step Mods' list of every known Starfield ini setting.
        new("starfield", "Starfield", 1716740, @"{Documents}\My Games\Starfield", false,
            new GameTweak("sf-volumetric", "Turn off volumetric lighting",
                "Removes volumetric light and fog shafts. Players report about 5 FPS back. Community-reported.", Tier.Safe,
                "https://stepmodifications.org/forum/topic/19019-starfield-default-values-for-all-known-valid-ini-settings/",
                new IniSetting("StarfieldCustom.ini", "Display", "bVolumetricLightingEnable", "0")) { CanCreate = true }),

        new("ac-odyssey", "Assassin's Creed Odyssey", 0, @"{Documents}\Assassin's Creed Odyssey", false,
            new GameTweak("aco-bloom", "Turn off bloom",
                "Removes the glow around bright areas, from a low-end hardware guide. Community-reported.", Tier.Safe,
                "https://www.pcgamingwiki.com/wiki/Assassin%27s_Creed_Odyssey",
                new IniSetting("ACOdyssey.ini", "Graphics", "Bloom", "0"))),
    };

    public static readonly IReadOnlyList<GameDef> All = Bethesda.Concat(Others).Concat(MoreGames).Concat(Unreal).ToList();

    public static GameDef? Find(string id) => All.FirstOrDefault(g => g.Id == id);
}

public sealed record InstalledGame(GameDef Def, string? InstallDir);

/// <summary>Finds which catalog games are installed by reading Steam's library files.</summary>
public static class SteamLocator
{
    /// <summary>Steam's install folder from the registry, falling back to the default location.</summary>
    public static string SteamRoot()
    {
        try
        {
            var p = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string;
            if (!string.IsNullOrEmpty(p)) return p.Replace('/', '\\');
        }
        catch (Exception) { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
    }

    public static IReadOnlyList<string> LibraryFolders(string steamRoot)
    {
        var libs = new List<string>();
        var main = Path.Combine(steamRoot, "steamapps");
        if (Directory.Exists(main)) libs.Add(main);
        var vdf = Path.Combine(main, "libraryfolders.vdf");
        if (File.Exists(vdf))
            foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
            {
                var p = Path.Combine(m.Groups[1].Value.Replace(@"\\", @"\"), "steamapps");
                if (Directory.Exists(p) && !libs.Contains(p, StringComparer.OrdinalIgnoreCase)) libs.Add(p);
            }
        return libs;
    }

    /// <summary>Every app Steam has installed, read from the appmanifest files. Unreadable manifests are skipped.</summary>
    public static IEnumerable<(string Name, int AppId, string Dir)> AllInstalled(IEnumerable<string> libraries)
    {
        foreach (var lib in libraries)
        {
            IEnumerable<string> manifests;
            try { manifests = Directory.EnumerateFiles(lib, "appmanifest_*.acf").ToList(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var manifest in manifests)
            {
                string text;
                try { text = File.ReadAllText(manifest); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
                var id = Regex.Match(text, "\"appid\"\\s+\"(\\d+)\"");
                var name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"");
                var dir = Regex.Match(text, "\"installdir\"\\s+\"([^\"]+)\"");
                if (!id.Success || !name.Success || !dir.Success) continue;
                var full = Path.Combine(lib, "common", dir.Groups[1].Value);
                if (Directory.Exists(full)) yield return (name.Groups[1].Value, int.Parse(id.Groups[1].Value), full);
            }
        }
    }

    /// <summary>Install folder for a Steam app id, or null.</summary>
    public static string? FindInstall(IEnumerable<string> libraries, int appId)
    {
        foreach (var lib in libraries)
        {
            var manifest = Path.Combine(lib, $"appmanifest_{appId}.acf");
            if (!File.Exists(manifest)) continue;
            var m = Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s+\"([^\"]+)\"");
            if (!m.Success) continue;
            var dir = Path.Combine(lib, "common", m.Groups[1].Value);
            if (Directory.Exists(dir)) return dir;
        }
        return null;
    }
}

/// <summary>Applies game config tweaks with a backup of every file first, and undoes them from that backup.</summary>
public sealed class GameConfigService
{
    private readonly Journal _journal;
    private readonly Reverter _reverter;
    private readonly string _backupDir;
    private readonly Func<string, string> _expand;
    private readonly IRegistry _reg;
    private readonly INvDrs? _drs;
    private readonly string? _drsDir;

    /// <param name="drs">NVIDIA driver access. Null means driver-profile tweaks are refused (no NVIDIA driver, or a test without one).</param>
    /// <param name="drsDir">Where the driver keeps its settings database, copied to the backup folder before the first change.</param>
    public GameConfigService(Journal journal, Reverter reverter, string backupDir, Func<string, string>? expand = null, IRegistry? registry = null,
        INvDrs? drs = null, string? drsDir = null)
    {
        _journal = journal; _reverter = reverter; _backupDir = backupDir; _expand = expand ?? DefaultExpand; _reg = registry ?? new SystemRegistry();
        _drs = drs; _drsDir = drsDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NVIDIA Corporation", "Drs");
    }

    /// <summary>The profile each of the game's programs is covered by. Programs with no profile yet go into one of ours, made on demand.</summary>
    private List<string> NvProfilesFor(GameDef g)
    {
        if (_drs is null) throw new InvalidOperationException("The NVIDIA driver's settings interface is not available on this PC.");
        if (g.Executables.Count == 0) throw new InvalidOperationException($"FrameLift could not find a program file for {g.Name}.");
        var profiles = new List<string>();
        var loose = new List<string>();
        foreach (var exe in g.Executables)
        {
            var p = _drs.FindProfile(exe);
            if (p is null) loose.Add(exe);
            else if (!profiles.Contains(p, StringComparer.OrdinalIgnoreCase)) profiles.Add(p);
        }
        if (loose.Count > 0)
        {
            var ours = NvApiDrs.ProfilePrefix + new string(g.Name.Where(c => !char.IsControl(c) && c != '"').ToArray()).Trim();
            if (ours.Length > 100) ours = ours[..100];
            if (!_drs.ProfileExists(ours)) _drs.CreateProfile(ours);
            foreach (var exe in loose) _drs.AddApplication(ours, exe);
            profiles.Add(ours);
        }
        return profiles;
    }

    /// <summary>Copies the driver's settings database aside before the first change, keeping the last few copies.</summary>
    private void BackupDrs()
    {
        try
        {
            if (!Directory.Exists(_drsDir)) return;
            var dest = Path.Combine(_backupDir, "nvdrs-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(dest);
            foreach (var f in Directory.EnumerateFiles(_drsDir, "nvdrs*.bin")) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), overwrite: true);
            foreach (var old in Directory.EnumerateDirectories(_backupDir, "nvdrs-*").OrderByDescending(d => d).Skip(5)) Directory.Delete(old, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* a missed backup must not block the change; the journal still undoes it */ }
    }

    public static string DefaultBackupDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FrameLift", "backups");

    public static string DefaultExpand(string path) => path
        .Replace("{Documents}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), StringComparison.OrdinalIgnoreCase)
        .Replace("{AppData}", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), StringComparison.OrdinalIgnoreCase)
        .Replace("{LocalAppData}", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), StringComparison.OrdinalIgnoreCase);

    private static string Owner(GameDef g, GameTweak t) => "game:" + g.Id + ":" + t.Id;

    public bool IsApplied(GameDef g, GameTweak t) => _journal.HasOwner(Owner(g, t));

    /// <summary>
    /// The folder holding the game's config. Tries each alternative in <see cref="GameDef.ConfigRoot"/> and returns the first that exists,
    /// so a game that keeps its settings in Documents on one launcher and in its install folder on another still works.
    /// </summary>
    public string ConfigDir(GameDef g, string? installDir)
    {
        var candidates = g.ConfigRoot.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(r => installDir is not null || !r.Contains("{GameDir}", StringComparison.OrdinalIgnoreCase))
            .Select(r => _expand(r.Replace("{GameDir}", installDir ?? "", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (candidates.Count == 0) return "";
        return candidates.FirstOrDefault(Directory.Exists) ?? candidates[0];
    }

    /// <summary>The files a tweak would change that are missing (the game has not been run yet, or is not installed).</summary>
    public IReadOnlyList<string> MissingFiles(GameDef g, GameTweak t, string? installDir) =>
        t.CanCreate ? Array.Empty<string>() : t.Files
            .Where(f => !File.Exists(Path.Combine(ConfigDir(g, installDir), f))).ToList();

    /// <summary>Returns the number of settings written. Throws if a config file does not exist: we never create game configs from nothing.</summary>
    public int Apply(GameDef g, GameTweak t, string? installDir)
    {
        if (g.AntiCheat && t.Tier > Tier.Safe)
            throw new InvalidOperationException($"{g.Name} uses online anti-cheat, so only safe tweaks are offered.");
        if (IsApplied(g, t)) return 0;

        var dir = ConfigDir(g, installDir);
        var missing = MissingFiles(g, t, installDir);
        if (missing.Count > 0)
            throw new FileNotFoundException($"Run {g.Name} once so it creates its settings files, then try again. Missing: {string.Join(", ", missing)}");

        if (t.CanCreate && !Directory.Exists(dir))
        {
            // A game we know is installed but has never been run has no settings folder yet. For files that games treat as
            // overrides we can make it. Without an install we would only be littering the user's Documents.
            if (installDir is null)
                throw new DirectoryNotFoundException($"{g.Name} does not look installed yet. Install it, then try again.");
            Directory.CreateDirectory(dir);
        }

        // A stronger or weaker version of the same change: take that one off first so the backups never overlap.
        if (t.Group is not null)
            foreach (var other in g.Tweaks.Where(o => o != t && o.Group == t.Group && IsApplied(g, o))) Revert(g, other, installDir);

        var owner = Owner(g, t);
        Directory.CreateDirectory(_backupDir);
        int n = 0;
        try
        {
            foreach (var file in t.Files)
            {
                var path = Path.Combine(dir, file);
                bool existed = File.Exists(path);
                var backup = Path.Combine(_backupDir, Guid.NewGuid().ToString("N") + "_" + Path.GetFileName(path));
                if (existed) File.Copy(path, backup, overwrite: false);
                // Journal first: if we die after this line but before the write, undo just copies the same bytes back
                // (or deletes the file we were about to create).
                _journal.Add(new JournalEntry { Owner = owner, Kind = EntryKind.File, Path = path, Data = backup, Existed = existed });

                var (text, enc) = existed ? IniFile.Read(path) : ("", new UTF8Encoding(false));
                var ini = t.Settings.Where(s => s.File == file).ToList();
                var xml = t.Xml.Where(x => x.File == file).ToList();
                var json = t.Json.Where(j => j.File == file).ToList();
                foreach (var s in ini) text = IniFile.Set(text, s.Section, s.Key, s.Value);
                if (xml.Count > 0) text = XmlConfig.Edit(text, enc, xml);
                if (json.Count > 0) text = JsonConfig.Edit(text, json);
                File.WriteAllText(path, text, enc);
                n += ini.Count + xml.Count + json.Count;
            }

            // NVIDIA driver profile: each setting's previous state is journaled before it is written.
            if (t.Nv.Count > 0)
            {
                var profiles = NvProfilesFor(g);
                Directory.CreateDirectory(_backupDir);
                BackupDrs();
                foreach (var profile in profiles)
                    foreach (var s in t.Nv)
                    {
                        var prev = _drs!.GetDword(profile, s.Id);
                        _journal.Add(new JournalEntry
                        {
                            Owner = owner, Kind = EntryKind.NvSetting, Path = "nvidia-drs", Name = profile, ValueKind = s.Id.ToString(),
                            Existed = prev is not null, Data = prev?.ToString() ?? "",
                        });
                        _drs.SetDword(profile, s.Id, s.Value);
                        n++;
                    }
            }

            // Registry values: the old value (or its absence) is journaled before each write, and the normal undo puts it back.
            foreach (var r in t.Registry)
            {
                if (!r.Path.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Game registry settings are only changed under HKCU.");
                var cur = _reg.Read(r.Path, r.Name);
                _journal.Add(new JournalEntry { Owner = owner, Kind = EntryKind.Registry, Path = r.Path, Name = r.Name, Existed = cur.Exists, ValueKind = cur.Kind, Data = cur.Data });
                _reg.Write(r.Path, r.Name, "DWord", r.Value);
                n++;
            }
        }
        catch
        {
            // Never leave a half-applied tweak behind, or the switch would read "on" for a change that did not happen.
            _reverter.RevertOwner(owner);
            throw;
        }
        return n;
    }

    /// <summary>
    /// Turns one tweak off. Each tweak's undo is a copy of the file as it was just before that tweak, so if later tweaks
    /// changed the same file they are taken off first (newest first) and put back on afterwards. Otherwise undoing an
    /// older tweak would silently wipe a newer one that still shows as "on".
    /// </summary>
    public int Revert(GameDef g, GameTweak t, string? installDir = null)
    {
        var owner = Owner(g, t);
        var entries = _journal.Entries.ToList();
        int first = entries.FindIndex(e => e.Owner == owner);
        var replay = new List<GameTweak>();
        if (first >= 0)
        {
            var files = entries.Where(e => e.Owner == owner && e.Kind == EntryKind.File).Select(e => e.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var prefix = "game:" + g.Id + ":";
            var later = entries.Skip(first + 1)
                .Where(e => e.Kind == EntryKind.File && e.Owner != owner && e.Owner.StartsWith(prefix, StringComparison.Ordinal) && files.Contains(e.Path))
                .Select(e => e.Owner).Distinct().ToList();
            foreach (var o in Enumerable.Reverse(later))
            {
                _reverter.RevertOwner(o);
                var t2 = g.Tweaks.FirstOrDefault(x => Owner(g, x) == o);
                if (t2 is not null) replay.Insert(0, t2); // ends up oldest first
            }
        }
        var n = _reverter.RevertOwner(owner);
        foreach (var t2 in replay)
        {
            try { Apply(g, t2, installDir); }
            catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException) { /* stays off */ }
        }
        return n;
    }
}
