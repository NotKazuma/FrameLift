namespace FrameLift.Core;

public enum Risk { Low, Medium }

public abstract record Change;
public sealed record RegChange(string Path, string Name, string Kind, string Data) : Change;
/// <summary>Sets a service's start type (2 auto, 3 manual, 4 disabled) and stops it if running.</summary>
public sealed record ServiceChange(string Service, int StartType) : Change;
public sealed record PowerChange(Guid Template) : Change;
/// <summary>A processor setting on the active plan, only ever moved toward efficiency (see <see cref="PowerSettings.Resolve"/>).</summary>
public sealed record PowerSettingChange(PowerTarget Target) : Change;

public sealed record TweakDef(
    string Id, string Category, string Title, string Description, Risk Risk, bool NeedsSignOut, params Change[] Changes)
{
    /// <summary>How well the effect is backed, in a few words, shown next to the tweak. Empty when it needs no caveat.</summary>
    public string Evidence { get; init; } = "";
    /// <summary>Lowest Windows build the tweak does anything on (22000 = Windows 11). 0 = any.</summary>
    public int MinBuild { get; init; }
    public bool IsAvailable(int build) => build >= MinBuild;
}

public static class TweakCatalog
{
    private const string Explorer = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer";
    private const string Svc = @"HKLM\SYSTEM\CurrentControlSet\Services\";

    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    public static readonly IReadOnlyList<TweakDef> All = new TweakDef[]
    {
        // Visual effects (applied per user, take effect after sign-out)
        new("fx-transparency", "Visual effects", "Turn off transparency",
            "Removes the glass blur on the taskbar, Start and windows. Saves GPU and memory.", Risk.Low, true,
            new RegChange(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", "DWord", "0")),
        new("fx-window-anim", "Visual effects", "Turn off window animations",
            "Windows minimise and maximise instantly instead of animating.", Risk.Low, true,
            new RegChange(@"HKCU\Control Panel\Desktop\WindowMetrics", "MinAnimate", "String", "0")),
        new("fx-taskbar-anim", "Visual effects", "Turn off taskbar animations",
            "Taskbar buttons stop sliding and fading.", Risk.Low, true,
            new RegChange(Explorer + @"\Advanced", "TaskbarAnimations", "DWord", "0")),
        new("fx-menu-delay", "Visual effects", "Instant menus",
            "Removes the short delay before menus open.", Risk.Low, true,
            new RegChange(@"HKCU\Control Panel\Desktop", "MenuShowDelay", "String", "0")),
        new("fx-peek", "Visual effects", "Turn off Aero Peek",
            "Stops the desktop preview when hovering the taskbar corner.", Risk.Low, true,
            new RegChange(@"HKCU\Software\Microsoft\Windows\DWM", "EnableAeroPeek", "DWord", "0")),
        new("fx-shadows", "Visual effects", "Turn off icon label shadows",
            "Removes the shadow behind desktop icon text.", Risk.Low, true,
            new RegChange(Explorer + @"\Advanced", "ListviewShadow", "DWord", "0")),

        // Gaming
        new("game-mode", "Gaming", "Turn on Windows Game Mode",
            "Lets Windows prioritise the game and hold back background updates while you play.", Risk.Low, false,
            new RegChange(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled", "DWord", "1"),
            new RegChange(@"HKCU\Software\Microsoft\GameBar", "AllowAutoGameMode", "DWord", "1")),
        new("game-dvr", "Gaming", "Turn off background game recording",
            "Stops Xbox Game Bar from recording in the background, which costs FPS on weak PCs.", Risk.Low, false,
            new RegChange(@"HKCU\System\GameConfigStore", "GameDVR_Enabled", "DWord", "0"),
            new RegChange(@"HKCU\Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", "DWord", "0")),
        new("game-mouse-accel", "Gaming", "Turn off pointer acceleration",
            "Mouse movement matches your hand exactly, which makes aiming more consistent.", Risk.Low, true,
            new RegChange(@"HKCU\Control Panel\Mouse", "MouseSpeed", "String", "0"),
            new RegChange(@"HKCU\Control Panel\Mouse", "MouseThreshold1", "String", "0"),
            new RegChange(@"HKCU\Control Panel\Mouse", "MouseThreshold2", "String", "0")),
        new("game-fso", "Gaming", "Turn off fullscreen optimizations",
            "Makes games use true exclusive fullscreen instead of Windows' borderless hybrid. Can lower input lag; a few games prefer it on, so undo it if one misbehaves.", Risk.Medium, false,
            new RegChange(@"HKCU\System\GameConfigStore", "GameDVR_FSEBehaviorMode", "DWord", "2"),
            new RegChange(@"HKCU\System\GameConfigStore", "GameDVR_HonorUserFSEBehaviorMode", "DWord", "1")),
        new("game-mmcss", "Gaming", "Give games a higher scheduling priority",
            "Tells the Windows multimedia scheduler to favour the \"Games\" task for CPU and GPU time over background media work.", Risk.Low, false,
            new RegChange(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "GPU Priority", "DWord", "8"),
            new RegChange(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Priority", "DWord", "6"),
            new RegChange(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games", "Scheduling Category", "String", "High")),
        new("game-net-throttle", "Gaming", "Stop network throttling",
            "Windows limits network packet rate while multimedia is playing. This removes the limit, which can steady ping in online games.", Risk.Low, false,
            new RegChange(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile", "NetworkThrottlingIndex", "DWord", "4294967295")),
        new("adv-hags", "Advanced", "Hardware GPU scheduling (HAGS)",
            "Lets the graphics card manage its own work queue, which can smooth frame pacing. Needs a recent NVIDIA/AMD driver and a restart. Gains are small (a few percent at most), and a few games stutter with it, so undo it if one does.", Risk.Medium, false,
            new RegChange(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", "DWord", "2"))
            { Evidence = "Feature documented by Microsoft; setting and gains from community testing" },
        new("adv-timer", "Advanced", "Honour high-resolution timers in the background (Windows 11)",
            "Windows 11 stops honouring a game's request for a precise timer once its window is hidden. This restores the old behaviour, which helps some games and capture tools. Does nothing on Windows 10.", Risk.Medium, true,
            new RegChange(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", "DWord", "1"))
            { Evidence = "Behaviour documented by Microsoft; the setting is community-sourced", MinBuild = 22000 },
        new("power-high", "Gaming", "High Performance power plan",
            "Keeps the CPU from down-clocking mid game. Runs hotter, so watch temperatures on a laptop.", Risk.Low, false,
            new PowerChange(HighPerformance)),
        new("cpu-rest", "Gaming", "Let the CPU rest when idle",
            "Lowers the plan's minimum processor state and lets idle cores sleep deeply. The CPU still reaches full speed in games, but stops running hot while doing nothing.", Risk.Low, false,
            new PowerSettingChange(new(PowerSettings.MinState, 5)),
            new PowerSettingChange(new(PowerSettings.IdleDemote, 40)),
            new PowerSettingChange(new(PowerSettings.IdlePromote, 60))),

        // Background
        new("bg-apps", "Background", "Stop apps running in the background",
            "Store apps no longer run, sync and update while closed.", Risk.Low, false,
            new RegChange(@"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", "DWord", "1")),
        new("bg-startup-delay", "Background", "Remove desktop startup delay",
            "Windows loads your startup apps right away instead of waiting a few seconds.", Risk.Low, true,
            new RegChange(Explorer + @"\Serialize", "StartupDelayInMSec", "DWord", "0")),

        // Services
        new("svc-telemetry", "Services", "Disable telemetry service (DiagTrack)",
            "Stops the data-collection service that uses disk and CPU in the background.", Risk.Low, false,
            new ServiceChange("DiagTrack", 4)),
        new("svc-errorreport", "Services", "Disable Windows Error Reporting",
            "Stops crash reports from being collected and sent.", Risk.Low, false,
            new ServiceChange("WerSvc", 4)),
        new("svc-xbox", "Services", "Set Xbox services to manual",
            "They only start when a game asks for them. Xbox sign-in still works.", Risk.Low, false,
            new ServiceChange("XblAuthManager", 3), new ServiceChange("XblGameSave", 3),
            new ServiceChange("XboxNetApiSvc", 3), new ServiceChange("XboxGipSvc", 3)),
        new("svc-misc", "Services", "Disable Fax, Maps and Retail Demo services",
            "Rarely used services that sit in memory for nothing.", Risk.Low, false,
            new ServiceChange("Fax", 4), new ServiceChange("MapsBroker", 4), new ServiceChange("RetailDemo", 4)),
        new("svc-sysmain", "Services", "Disable SysMain (Superfetch)",
            "Frees RAM and disk activity on an SSD. Leave this off if the game is installed on a hard drive, where it helps loading.", Risk.Medium, false,
            new ServiceChange("SysMain", 4)),
        new("svc-search", "Services", "Set Windows Search to manual",
            "Stops constant file indexing. Start menu and Explorer search become slower.", Risk.Medium, false,
            new ServiceChange("WSearch", 3)),
    };

    public static TweakDef? Find(string id) => All.FirstOrDefault(t => t.Id == id);

    /// <summary>Services that must never be changed by any tweak. Enforced by the engine, not just by the catalog.</summary>
    public static readonly IReadOnlySet<string> ProtectedServices = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "wscsvc", "MpsSvc", "BFE", "EventLog", "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs",
        "Dhcp", "Dnscache", "nsi", "Winmgmt", "PlugPlay", "Power", "ProfSvc", "UserManager", "TrustedInstaller",
        "wuauserv", "CryptSvc", "AudioSrv", "Audiosrv", "AudioEndpointBuilder", "Themes", "SENS", "gpsvc",
    };

    public static string ServicePath(string service) => Svc + service;
}

/// <summary>Everything a tweak would do, in plain words, shown before the user applies it.</summary>
public static class TweakPreview
{
    public static IEnumerable<string> Describe(TweakDef t, IRegistry reg)
    {
        foreach (var c in t.Changes)
        {
            switch (c)
            {
                case RegChange r:
                    var cur = reg.Read(r.Path, r.Name);
                    yield return $"{r.Path}\\{r.Name}: {(cur.Exists ? cur.Data : "(not set)")} -> {r.Data}";
                    break;
                case ServiceChange s:
                    var st = reg.Read(TweakCatalog.ServicePath(s.Service), "Start");
                    yield return st.Exists
                        ? $"Service {s.Service}: start type {st.Data} -> {s.StartType}"
                        : $"Service {s.Service}: not installed, skipped";
                    break;
                case PowerChange:
                    yield return "Active power plan -> High Performance";
                    break;
            }
        }
    }
}
