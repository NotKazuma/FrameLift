using System.Globalization;

namespace FrameLift.Core;

/// <summary>Average FPS and the "1% low" (the FPS of the slowest 1 % of frames, which is what stutter feels like).</summary>
public sealed record FrameSummary(double AvgFps, double Low1Fps, int Frames);

/// <summary>Frame times over the last few seconds. Pure maths, so it is tested without PresentMon.</summary>
public sealed class FrameWindow
{
    private readonly TimeSpan _span;
    private readonly Queue<(DateTime At, double Ms)> _frames = new();

    public FrameWindow(TimeSpan? span = null) => _span = span ?? TimeSpan.FromSeconds(5);

    public void Add(double frameMs, DateTime now)
    {
        if (frameMs <= 0 || double.IsNaN(frameMs) || double.IsInfinity(frameMs)) return;
        _frames.Enqueue((now, frameMs));
        while (_frames.Count > 0 && now - _frames.Peek().At > _span) _frames.Dequeue();
    }

    public void Clear() => _frames.Clear();

    /// <summary>Null until at least 30 frames have been seen, so a loading screen does not show a wild number.</summary>
    public FrameSummary? Summary()
    {
        if (_frames.Count < 30) return null;
        var ms = _frames.Select(f => f.Ms).OrderBy(x => x).ToArray();
        double avgMs = ms.Average();
        // 1 % low: the average of the slowest 1 % of frames (at least one), shown as FPS.
        int worst = Math.Max(1, (int)Math.Ceiling(ms.Length * 0.01));
        double worstMs = ms.Skip(ms.Length - worst).Average();
        return new FrameSummary(1000.0 / avgMs, 1000.0 / worstMs, ms.Length);
    }
}

/// <summary>Reads PresentMon's CSV output. Column names differ between PresentMon 1.x and 2.x, so the header is looked up by name.</summary>
public sealed class PresentMonCsv
{
    private static readonly string[] FrameTimeColumns = { "MsBetweenPresents", "FrameTime", "msBetweenPresents" };
    private int _col = -1;

    /// <summary>True once the header row has been seen and holds a frame-time column.</summary>
    public bool Ready => _col >= 0;

    /// <summary>Feed every line. Returns the frame time in ms for a data row, else null (the header, blanks and junk).</summary>
    public double? Feed(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var cells = line.Split(',');
        if (_col < 0)
        {
            for (int i = 0; i < cells.Length; i++)
                if (FrameTimeColumns.Contains(cells[i].Trim(), StringComparer.OrdinalIgnoreCase)) { _col = i; break; }
            return null;
        }
        if (_col >= cells.Length) return null;
        return double.TryParse(cells[_col], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) && ms > 0 ? ms : null;
    }
}
