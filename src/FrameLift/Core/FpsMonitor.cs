using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;

namespace FrameLift.Core;

/// <summary>
/// Measures FPS and 1 % lows of one game by running Intel's PresentMon (MIT licence, signed by Intel) and reading its CSV.
/// PresentMon is a separate download kept in the FrameLift data folder. FrameLift runs as administrator and that folder can be
/// written by other accounts, so the file is only ever run when its SHA-256 matches the exact signed build this was written for.
/// </summary>
public sealed class FpsMonitor : IDisposable
{
    public const string Version = "2.6.1";
    /// <summary>SHA-256 of PresentMon-2.6.1-x64.exe from github.com/GameTechDev/PresentMon, Authenticode-signed by Intel Corporation.</summary>
    public const string ExpectedSha256 = "809c339627136cb618b1c702a330045614d90bed42a9a4c74f0d817d8142845a";

    public static string ExePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FrameLift", "PresentMon.exe");

    public static string DownloadPage => "https://github.com/GameTechDev/PresentMon/releases/tag/v" + Version;

    /// <summary>Null when the file is present and genuine, else a short reason to show the user.</summary>
    public static string? Problem(string path)
    {
        if (!File.Exists(path)) return "PresentMon is not installed.";
        try
        {
            using var s = File.OpenRead(path);
            var hash = Convert.ToHexString(SHA256.HashData(s));
            return string.Equals(hash, ExpectedSha256, StringComparison.OrdinalIgnoreCase)
                ? null
                : "The PresentMon file here is not the signed " + Version + " build, so FrameLift will not run it.";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return "PresentMon could not be read: " + e.Message; }
    }

    public static string DownloadUrl => $"https://github.com/GameTechDev/PresentMon/releases/download/v{Version}/PresentMon-{Version}-x64.exe";

    /// <summary>Downloads PresentMon and puts it in place, but only when it is byte for byte the signed build named above.</summary>
    public static async Task InstallAsync(HttpClient http, string? path = null, CancellationToken ct = default)
    {
        path ??= ExePath;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        using var res = await http.GetAsync(DownloadUrl, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
        res.EnsureSuccessStatusCode();
        await res.Content.LoadIntoBufferAsync(20 << 20, limit.Token).ConfigureAwait(false); // it is about 1 MB; anything huge is not it
        var bytes = await res.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
        if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(ExpectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The download is not the signed PresentMon " + Version + " build, so it was thrown away.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, bytes, limit.Token).ConfigureAwait(false);
    }

    /// <summary>Every frame time as it arrives, on a background thread.</summary>
    public event Action<double>? Frame;

    public static string Arguments(int pid) =>
        $"--process_id {pid} --output_stdout --no_console_stats --stop_existing_session --terminate_on_proc_exit --session_name FrameLiftFps";

    private readonly object _gate = new();
    private readonly FrameWindow _live = new(TimeSpan.FromSeconds(5));
    private readonly FrameWindow _session = new(TimeSpan.FromHours(8));
    private readonly Func<DateTime> _now;
    private Process? _proc;

    public FpsMonitor(Func<DateTime>? now = null) => _now = now ?? (() => DateTime.UtcNow);

    public bool Running => _proc is { HasExited: false };

    /// <summary>The last few seconds, or null while there are too few frames (loading screens, or the game is not drawing).</summary>
    public FrameSummary? Live { get { lock (_gate) return _live.Summary(); } }

    /// <summary>Everything since <see cref="Start"/>.</summary>
    public FrameSummary? Session { get { lock (_gate) return _session.Summary(); } }

    /// <summary>Records one frame time. Used by the reader below, and directly by tests.</summary>
    public void Record(double ms)
    {
        var t = _now();
        lock (_gate) { _live.Add(ms, t); _session.Add(ms, t); }
        Frame?.Invoke(ms);
    }

    /// <summary>Starts measuring. Returns the reason it could not, or null on success.</summary>
    public string? Start(int pid, string? exePath = null)
    {
        Stop();
        var path = exePath ?? ExePath;
        if (Problem(path) is string why) return why;
        lock (_gate) { _live.Clear(); _session.Clear(); }
        var csv = new PresentMonCsv();
        try
        {
            var p = new Process
            {
                StartInfo = new ProcessStartInfo(path, Arguments(pid))
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                },
                EnableRaisingEvents = true,
            };
            p.OutputDataReceived += (_, e) =>
            {
                if (e.Data is null) return;
                if (csv.Feed(e.Data) is double ms) Record(ms);
            };
            p.ErrorDataReceived += (_, _) => { }; // drained so PresentMon can never block on a full pipe
            p.Start();
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            _proc = p;
            return null;
        }
        catch (Exception e) { return "PresentMon could not start: " + e.Message; }
    }

    public void Stop()
    {
        var p = _proc;
        _proc = null;
        if (p is null) return;
        try { if (!p.HasExited) p.Kill(entireProcessTree: true); } // our own child, started by Start()
        catch (Exception) { /* already gone */ }
        p.Dispose();
    }

    public void Dispose() => Stop();
}
