namespace FrameLift.Core;

/// <summary>
/// "Run this app on the high-performance GPU": the per-app setting Windows keeps under Settings > System > Display > Graphics.
/// On a laptop with Intel and NVIDIA graphics, a game that lands on the Intel chip runs several times slower, so this is the
/// single biggest lever on such machines. It is built as a normal tweak, so it is journaled and undone like the others.
/// </summary>
public static class GpuPreference
{
    public const string Key = @"HKCU\Software\Microsoft\DirectX\UserGpuPreferences";
    public const string HighPerformance = "GpuPreference=2;";

    /// <summary>Tweak ids look like <c>gpu:c:\games\x.exe</c>, one per app.</summary>
    public static string IdFor(string exePath) => "gpu:" + exePath.ToLowerInvariant();

    public static TweakDef TweakFor(string exePath) =>
        new(IdFor(exePath), "Graphics", "Run " + Path.GetFileName(exePath) + " on the high-performance GPU",
            "Windows' own per-app graphics setting. Takes effect the next time the app starts.", Risk.Low, false,
            new RegChange(Key, exePath, "String", HighPerformance))
        { Evidence = "Windows' own Graphics setting. A few launchers ignore it" };

    /// <summary>The preference Windows has stored for this exe: 0 let Windows decide, 1 power saving, 2 high performance, null none.</summary>
    public static int? Current(IRegistry reg, string exePath)
    {
        var v = reg.Read(Key, exePath);
        if (!v.Exists) return null;
        var m = System.Text.RegularExpressions.Regex.Match(v.Data, @"GpuPreference=(\d)");
        return m.Success ? int.Parse(m.Groups[1].Value) : null;
    }

    public static string Describe(int? pref) => pref switch
    {
        2 => "NVIDIA / high-performance GPU",
        1 => "Intel / power-saving GPU",
        0 => "Windows decides",
        _ => "Windows decides (not set)",
    };
}
