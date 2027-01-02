using System.Text.Json;

namespace FrameLift.Core;

/// <summary>One boosted play session. FPS is null when PresentMon was not set up; temperatures are null when unreadable.</summary>
public sealed record GameSession(string Game, DateTime Start, int Minutes, double? AvgFps, double? Low1Fps,
    int? CpuAvg, int? CpuMax, int? GpuAvg, int? GpuMax, bool Throttled);

/// <summary>The "before" half of a before/after test. Kept on disk, because many settings need the game restarted in between.</summary>
public sealed record FpsBaseline(string Game, DateTime At, bool Boost, List<FpsPiece> Pieces, List<string> Changes);

/// <summary>Gathers one session while Boost runs.</summary>
public sealed class SessionRecorder
{
    /// <summary>Shorter than this is a crash, a menu or a quick look, and would only muddy the history.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromMinutes(3);

    private string? _game;
    private DateTime _start;
    private long _cpuSum, _gpuSum;
    private int _cpuN, _gpuN, _cpuMax, _gpuMax;
    private bool _throttled;

    public bool Recording => _game is not null;

    public void Start(string game, DateTime now)
    {
        _game = game; _start = now;
        _cpuSum = _gpuSum = 0; _cpuN = _gpuN = _cpuMax = _gpuMax = 0; _throttled = false;
    }

    public void Observe(int? cpu, int? gpu, bool throttled)
    {
        if (cpu is int c) { _cpuSum += c; _cpuN++; _cpuMax = Math.Max(_cpuMax, c); }
        if (gpu is int g) { _gpuSum += g; _gpuN++; _gpuMax = Math.Max(_gpuMax, g); }
        _throttled |= throttled;
    }

    /// <summary>Ends the session. Null when it was too short or none was running.</summary>
    public GameSession? Finish(DateTime now, FrameSummary? fps)
    {
        var game = _game;
        _game = null;
        if (game is null || now - _start < Shortest) return null;
        return new GameSession(game, _start, (int)Math.Round((now - _start).TotalMinutes), fps?.AvgFps, fps?.Low1Fps,
            _cpuN == 0 ? null : (int)(_cpuSum / _cpuN), _cpuN == 0 ? null : _cpuMax,
            _gpuN == 0 ? null : (int)(_gpuSum / _gpuN), _gpuN == 0 ? null : _gpuMax, _throttled);
    }
}

/// <summary>Past sessions and the waiting "before" measurements, in one JSON file that never leaves this PC.</summary>
public sealed class GameHistory
{
    public const int KeepPerGame = 100;

    private sealed class Data
    {
        public List<GameSession> Sessions { get; set; } = new();
        public List<FpsBaseline> Baselines { get; set; } = new();
    }

    private readonly string _path;
    private readonly Data _data;

    public GameHistory(string path) { _path = path; _data = Load(path); }

    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "FrameLift", "history.json");

    /// <summary>Most recently played first; each game's sessions newest first.</summary>
    public IReadOnlyList<(string Game, IReadOnlyList<GameSession> Sessions)> ByGame() => _data.Sessions
        .GroupBy(s => s.Game, StringComparer.OrdinalIgnoreCase)
        .Select(g => (g.Key, (IReadOnlyList<GameSession>)g.OrderByDescending(s => s.Start).ToList()))
        .OrderByDescending(g => g.Item2[0].Start).ToList();

    public void Add(GameSession s)
    {
        _data.Sessions.Add(s);
        foreach (var old in _data.Sessions.Where(x => Same(x.Game, s.Game)).OrderByDescending(x => x.Start).Skip(KeepPerGame).ToList())
            _data.Sessions.Remove(old);
        Save();
    }

    public FpsBaseline? Baseline(string game) => _data.Baselines.FirstOrDefault(b => Same(b.Game, game));

    public void SetBaseline(FpsBaseline b)
    {
        _data.Baselines.RemoveAll(x => Same(x.Game, b.Game));
        _data.Baselines.Add(b);
        Save();
    }

    public void Forget(string game)
    {
        _data.Sessions.RemoveAll(s => Same(s.Game, game));
        _data.Baselines.RemoveAll(b => Same(b.Game, game));
        Save();
    }

    /// <summary>
    /// How the newest session compares with the usual (the median of up to ten before it), or null when there is too little to say.
    /// It reports what changed together; it does not claim that one caused the other.
    /// </summary>
    public static string? Trend(IReadOnlyList<GameSession> newestFirst)
    {
        var withFps = newestFirst.Where(s => s.AvgFps is > 0).ToList();
        if (withFps.Count < 4 || withFps[0] != newestFirst[0]) return null;
        var last = withFps[0];
        var before = withFps.Skip(1).Take(10).ToList();
        double usual = Median(before.Select(s => s.AvgFps!.Value)), change = (last.AvgFps!.Value - usual) / usual * 100;
        var text = Math.Abs(change) < 8 ? $"Last session ran as usual, around {usual:0} FPS."
            : $"Last session was {(change < 0 ? "slower" : "faster")} than usual: {last.AvgFps:0} FPS instead of about {usual:0}.";
        if (change > -8) return text;

        var temps = before.Where(s => s.CpuAvg is not null).Select(s => (double)s.CpuAvg!.Value).ToList();
        if (last.CpuAvg is int cpu && temps.Count >= 3 && cpu - Median(temps) >= 5) text += $" The CPU also ran {cpu - Median(temps):0}°C hotter.";
        if (last.Throttled && before.Count(s => s.Throttled) * 2 < before.Count) text += " The laptop was throttling, which it usually does not.";
        return text;
    }

    private static double Median(IEnumerable<double> x)
    {
        var s = x.OrderBy(v => v).ToArray();
        return s.Length % 2 == 1 ? s[s.Length / 2] : (s[s.Length / 2 - 1] + s[s.Length / 2]) / 2;
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_data));
        File.Move(tmp, _path, overwrite: true);
    }

    private static Data Load(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Data>(File.ReadAllText(path)) ?? new() : new(); }
        catch (JsonException)
        {
            // Keep the unreadable file aside instead of writing over it with an empty history.
            try { File.Move(path, path + ".bad", overwrite: true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return new();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(); }
    }
}
