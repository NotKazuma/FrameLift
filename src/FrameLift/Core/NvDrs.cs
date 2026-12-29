using System.Runtime.InteropServices;
using System.Text;

namespace FrameLift.Core;

/// <summary>Driver setting IDs and values, copied from NVIDIA's NvApiDriverSettings.h (NVAPI reference, Release 590).</summary>
public static class NvIds
{
    public const uint PowerMode = 0x1057EB71;            // PREFERRED_PSTATE_ID
    public const uint PowerPreferMax = 1;                // PREFERRED_PSTATE_PREFER_MAX
    public const uint PrerenderLimit = 0x007BA09E;       // PRERENDERLIMIT_ID, 0 = application controlled
    public const uint VSyncMode = 0x00A879CF;            // VSYNCMODE_ID
    public const uint VSyncForceOff = 0x08416747;        // VSYNCMODE_FORCEOFF
    public const uint ShaderCacheMaxSize = 0x00AC8497;   // PS_SHADERDISKCACHE_MAX_SIZE_ID, MAX = 0xffffffff
    public const uint ShaderCacheUnlimited = 0xFFFFFFFF;
    public const uint TexFilterQuality = 0x00CE2691;     // QUALITY_ENHANCEMENTS_ID
    public const uint TexFilterHighPerformance = 0x14;   // QUALITY_ENHANCEMENTS_HIGHPERFORMANCE
}

/// <summary>One DWORD driver setting.</summary>
public sealed record NvSetting(uint Id, uint Value);

/// <summary>
/// Access to the NVIDIA driver's application profiles (the settings behind NVIDIA Control Panel's "Manage 3D settings").
/// Every call opens its own driver session, saves, and closes it, so a crash never leaves one open.
/// </summary>
public interface INvDrs
{
    /// <summary>The profile that already covers this executable (a built-in game profile or one we made), or null.</summary>
    string? FindProfile(string exeName);
    bool ProfileExists(string profileName);
    void CreateProfile(string profileName);
    void AddApplication(string profileName, string exeName);
    /// <summary>The value set in this profile itself. Null when the profile does not set it (the driver default applies).</summary>
    uint? GetDword(string profileName, uint settingId);
    void SetDword(string profileName, uint settingId, uint value);
    /// <summary>Puts a setting back: to <paramref name="previous"/>, or removes it when null. Then removes a FrameLift-made profile that has nothing left in it.</summary>
    void Restore(string profileName, uint settingId, uint? previous);
}

/// <summary>NVAPI's driver-settings (DRS) interface. Layouts and signatures are from NVIDIA's NVAPI reference; function IDs are checked at run time.</summary>
public sealed class NvApiDrs : INvDrs
{
    public const string ProfilePrefix = "FrameLift - ";

    // ---- native plumbing ----------------------------------------------------------------------------------
    [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterface(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnInit();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnCreateSession(out IntPtr h);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnSession(IntPtr h);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnFindProfile(IntPtr h, IntPtr name, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnFindApp(IntPtr h, IntPtr appName, out IntPtr profile, IntPtr app);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnCreateProfile(IntPtr h, IntPtr info, out IntPtr profile);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnProfilePtr(IntPtr h, IntPtr profile, IntPtr data);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnGetSetting(IntPtr h, IntPtr profile, uint id, IntPtr setting);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDeleteSetting(IntPtr h, IntPtr profile, uint id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FnDeleteProfile(IntPtr h, IntPtr profile);

    // Interface IDs for nvapi_QueryInterface. NVIDIA does not publish them; they are the ones open-source NvAPI users rely on, and
    // Open() refuses to run if the driver does not know any one of them.
    private const uint IdInitialize = 0x0150E828, IdCreateSession = 0x0694D52E, IdDestroySession = 0xDAD9CFF8, IdLoadSettings = 0x375DBD6B,
        IdSaveSettings = 0xFCBC7E14, IdFindProfile = 0x7E4A9A0B, IdFindApp = 0xEEE566B2, IdCreateProfile = 0xCC176068, IdDeleteProfile = 0x17093206,
        IdCreateApp = 0x4347A9DE, IdSetSetting = 0x577DD202, IdGetSetting = 0x73BF8338, IdDeleteSetting = 0xE4A26362, IdGetProfileInfo = 0x61CD6FD6;

    // Struct sizes: NVAPI_UNICODE_STRING_MAX = 2048 UTF-16 units = 4096 bytes; a binary setting is 4 + 4096 bytes.
    private const int Str = 4096, Setting = 4 + Str + 5 * 4 + 2 * 4100, Profile = 4 + Str + 4 * 4;
    private const int SettingId = 4 + Str, SettingType = SettingId + 4, SettingLocation = SettingType + 4, SettingCurrent = Setting - 4100;
    private const int ProfileGpuSupport = 4 + Str, ProfileNumSettings = Profile - 4;
    private static uint Ver(int size, int version) => (uint)size | ((uint)version << 16);

    // NVDRS_APPLICATION_V1..V3 differ only by trailing fields; the driver accepts an older version, so try them in order.
    private static readonly (int Size, int Version)[] AppVersions = { (8 + 3 * Str, 1), (8 + 4 * Str, 2), (8 + 4 * Str + 4, 3) };

    private sealed class Api
    {
        public FnInit Initialize = null!; public FnCreateSession CreateSession = null!; public FnSession DestroySession = null!, LoadSettings = null!, SaveSettings = null!;
        public FnFindProfile FindProfile = null!; public FnFindApp FindApp = null!; public FnCreateProfile CreateProfile = null!; public FnDeleteProfile DeleteProfile = null!;
        public FnProfilePtr CreateApp = null!, SetSetting = null!, GetProfileInfo = null!; public FnGetSetting GetSetting = null!; public FnDeleteSetting DeleteSetting = null!;
    }

    private static Api? _api;
    private static string? _apiError;
    private static readonly object Gate = new();

    /// <summary>True when an NVIDIA driver with the settings interface is installed.</summary>
    public static bool DriverPresent() => File.Exists(Path.Combine(Environment.SystemDirectory, "nvapi64.dll"));

    private static T Bind<T>(uint id) where T : Delegate
    {
        var p = QueryInterface(id);
        if (p == IntPtr.Zero) throw new NotSupportedException($"The NVIDIA driver does not provide interface 0x{id:X8}");
        return Marshal.GetDelegateForFunctionPointer<T>(p);
    }

    private static Api Load()
    {
        if (_api is not null) return _api;
        if (_apiError is not null) throw new NotSupportedException(_apiError);
        try
        {
            var a = new Api
            {
                Initialize = Bind<FnInit>(IdInitialize), CreateSession = Bind<FnCreateSession>(IdCreateSession), DestroySession = Bind<FnSession>(IdDestroySession),
                LoadSettings = Bind<FnSession>(IdLoadSettings), SaveSettings = Bind<FnSession>(IdSaveSettings), FindProfile = Bind<FnFindProfile>(IdFindProfile),
                FindApp = Bind<FnFindApp>(IdFindApp), CreateProfile = Bind<FnCreateProfile>(IdCreateProfile), DeleteProfile = Bind<FnDeleteProfile>(IdDeleteProfile),
                CreateApp = Bind<FnProfilePtr>(IdCreateApp), SetSetting = Bind<FnProfilePtr>(IdSetSetting), GetProfileInfo = Bind<FnProfilePtr>(IdGetProfileInfo),
                GetSetting = Bind<FnGetSetting>(IdGetSetting), DeleteSetting = Bind<FnDeleteSetting>(IdDeleteSetting),
            };
            if (a.Initialize() != 0) throw new NotSupportedException("NvAPI_Initialize failed");
            return _api = a;
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or NotSupportedException or BadImageFormatException)
        {
            _apiError = e.Message;
            throw new NotSupportedException(e.Message, e);
        }
    }

    private sealed class Session : IDisposable
    {
        public readonly Api A;
        public readonly IntPtr H;
        public bool Dirty;
        public Session(Api a)
        {
            A = a;
            Check(a.CreateSession(out H), "create session");
            try { Check(a.LoadSettings(H), "load settings"); }
            catch { a.DestroySession(H); throw; }
        }
        public void Dispose()
        {
            try { if (Dirty) Check(A.SaveSettings(H), "save settings"); }
            finally { A.DestroySession(H); }
        }
    }

    private static void Check(int status, string what)
    {
        if (status != 0) throw new InvalidOperationException($"NVIDIA driver refused to {what} (NvAPI status {status})");
    }

    private T WithSession<T>(Func<Session, T> body)
    {
        lock (Gate)
        {
            using var s = new Session(Load());
            return body(s);
        }
    }

    // ---- buffers ------------------------------------------------------------------------------------------
    private static IntPtr Alloc(int size)
    {
        var p = Marshal.AllocHGlobal(size);
        Marshal.Copy(new byte[size], 0, p, size);
        return p;
    }

    private static void PutString(IntPtr buf, int offset, string s)
    {
        if (s.Length >= Str / 2) throw new ArgumentException("name too long for the NVIDIA driver");
        var bytes = Encoding.Unicode.GetBytes(s);
        Marshal.Copy(bytes, 0, buf + offset, bytes.Length);
    }

    private static IntPtr NameBuf(string s) { var p = Alloc(Str); PutString(p, 0, s); return p; }

    private IntPtr? FindProfileHandle(Session s, string name)
    {
        var n = NameBuf(name);
        try { return s.A.FindProfile(s.H, n, out var h) == 0 ? h : null; }
        finally { Marshal.FreeHGlobal(n); }
    }

    // ---- INvDrs -------------------------------------------------------------------------------------------

    public string? FindProfile(string exeName) => WithSession(s =>
    {
        var name = NameBuf(exeName);
        try
        {
            foreach (var (size, ver) in AppVersions)
            {
                var app = Alloc(size);
                try
                {
                    Marshal.WriteInt32(app, (int)Ver(size, ver));
                    int rc = s.A.FindApp(s.H, name, out var profile, app);
                    if (rc == 0) return ProfileName(s, profile);
                    if (rc != -9) return null; // -9 = struct version not accepted: try the next layout. Anything else: not found.
                }
                finally { Marshal.FreeHGlobal(app); }
            }
            return null;
        }
        finally { Marshal.FreeHGlobal(name); }
    });

    private static string ProfileName(Session s, IntPtr profile)
    {
        var info = Alloc(Profile);
        try
        {
            Marshal.WriteInt32(info, (int)Ver(Profile, 1));
            Check(s.A.GetProfileInfo(s.H, profile, info), "read a profile");
            return Marshal.PtrToStringUni(info + 4)!;
        }
        finally { Marshal.FreeHGlobal(info); }
    }

    public bool ProfileExists(string profileName) => WithSession(s => FindProfileHandle(s, profileName) is not null);

    public void CreateProfile(string profileName) => WithSession(s =>
    {
        var info = Alloc(Profile);
        try
        {
            Marshal.WriteInt32(info, (int)Ver(Profile, 1));
            PutString(info, 4, profileName);
            Marshal.WriteInt32(info, ProfileGpuSupport, 7); // GeForce, Quadro and NVS, like the driver's own profiles
            Check(s.A.CreateProfile(s.H, info, out _), "create a profile");
            s.Dirty = true;
            return 0;
        }
        finally { Marshal.FreeHGlobal(info); }
    });

    public void AddApplication(string profileName, string exeName) => WithSession(s =>
    {
        var profile = FindProfileHandle(s, profileName) ?? throw new InvalidOperationException("profile not found: " + profileName);
        foreach (var (size, ver) in AppVersions)
        {
            var app = Alloc(size);
            try
            {
                Marshal.WriteInt32(app, (int)Ver(size, ver));
                PutString(app, 8, exeName);
                PutString(app, 8 + Str, exeName);
                int rc = s.A.CreateApp(s.H, profile, app);
                if (rc == 0) { s.Dirty = true; return 0; }
                if (rc != -9) Check(rc, "add the game to its profile");
            }
            finally { Marshal.FreeHGlobal(app); }
        }
        throw new InvalidOperationException("NVIDIA driver accepted none of the known application layouts");
    });

    public uint? GetDword(string profileName, uint settingId) => WithSession(s =>
    {
        var profile = FindProfileHandle(s, profileName);
        return profile is null ? null : ReadDword(s, profile.Value, settingId);
    });

    private static uint? ReadDword(Session s, IntPtr profile, uint settingId)
    {
        var buf = Alloc(Setting);
        try
        {
            Marshal.WriteInt32(buf, (int)Ver(Setting, 1));
            if (s.A.GetSetting(s.H, profile, settingId, buf) != 0) return null;
            // Location 0 = this profile. Anything else means the value comes from the base profile or the driver default.
            if (Marshal.ReadInt32(buf, SettingLocation) != 0) return null;
            return (uint)Marshal.ReadInt32(buf, SettingCurrent);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public void SetDword(string profileName, uint settingId, uint value) => WithSession(s =>
    {
        var profile = FindProfileHandle(s, profileName) ?? throw new InvalidOperationException("profile not found: " + profileName);
        var buf = Alloc(Setting);
        try
        {
            Marshal.WriteInt32(buf, (int)Ver(Setting, 1));
            Marshal.WriteInt32(buf, SettingId, (int)settingId);
            Marshal.WriteInt32(buf, SettingType, 0);       // NVDRS_DWORD_TYPE
            Marshal.WriteInt32(buf, SettingLocation, 0);   // NVDRS_CURRENT_PROFILE_LOCATION
            Marshal.WriteInt32(buf, SettingCurrent, (int)value);
            Check(s.A.SetSetting(s.H, profile, buf), "change a setting");
            s.Dirty = true;
            return 0;
        }
        finally { Marshal.FreeHGlobal(buf); }
    });

    public void Restore(string profileName, uint settingId, uint? previous)
    {
        if (previous is uint v) { SetDword(profileName, settingId, v); }
        else
        {
            WithSession(s =>
            {
                var profile = FindProfileHandle(s, profileName);
                if (profile is null) return 0; // profile already gone: nothing to put back
                int rc = s.A.DeleteSetting(s.H, profile.Value, settingId);
                if (rc == 0) s.Dirty = true;
                return 0; // not set any more is the goal, so "not found" is fine too
            });
        }
        DeleteIfEmpty(profileName);
    }

    /// <summary>Only ever removes a profile FrameLift made, and only when no setting is left in it.</summary>
    private void DeleteIfEmpty(string profileName)
    {
        if (!profileName.StartsWith(ProfilePrefix, StringComparison.Ordinal)) return;
        WithSession(s =>
        {
            var profile = FindProfileHandle(s, profileName);
            if (profile is null) return 0;
            var info = Alloc(Profile);
            try
            {
                Marshal.WriteInt32(info, (int)Ver(Profile, 1));
                Check(s.A.GetProfileInfo(s.H, profile.Value, info), "read a profile");
                if (Marshal.ReadInt32(info, ProfileNumSettings) == 0)
                {
                    Check(s.A.DeleteProfile(s.H, profile.Value), "remove an empty profile");
                    s.Dirty = true;
                }
            }
            finally { Marshal.FreeHGlobal(info); }
            return 0;
        });
    }
}
