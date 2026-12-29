using System.Diagnostics;
using System.Globalization;

namespace FrameLift.Core;

/// <summary>NVML clock-event bits, from nvml.h. Idle (0x1) and applications-clocks (0x2) are normal states, not throttling.</summary>
[Flags]
public enum GpuThrottle : long
{
    None = 0, Idle = 0x1, AppClocks = 0x2, SwPowerCap = 0x4, HwSlowdown = 0x8, SyncBoost = 0x10,
    SwThermal = 0x20, HwThermal = 0x40, HwPowerBrake = 0x80,
}

/// <param name="GpuReasons">Raw NVML bitmask, or null when there is no readable NVIDIA GPU.</param>
/// <param name="CpuPerformance">Windows "% Processor Performance": 100 is the base clock, above 100 is turbo. Null when unreadable.</param>
public sealed record ThrottleSample(long? GpuReasons, int? GpuTemp, double? CpuPerformance, int CpuLoad);

public interface IThrottleProbe { ThrottleSample? Read(); }

/// <summary>Reads the GPU's own throttle reasons (nvidia-smi) and the CPU's real clock against its base clock (a Windows counter).</summary>
public sealed class SystemThrottleProbe : IThrottleProbe
{
    private PerformanceCounter? _cpu;
    private bool _cpuFailed;
    private string? _smi;
    private bool _smiSearched;

    public ThrottleSample? Read()
    {
        long? reasons = null; int? temp = null;
        if (!_smiSearched) { _smi = NvidiaSmi.Find(); _smiSearched = true; }
        if (_smi is not null)
        {
            // "clocks_throttle_reasons" is the long-standing name; newer drivers also call it clocks_event_reasons and keep this alias.
            var r = NvidiaSmi.Run(_smi, "--query-gpu=clocks_throttle_reasons.active,temperature.gpu --format=csv,noheader,nounits", 3000);
            (reasons, temp) = Parse(r?.Stdout);
        }
        return new ThrottleSample(reasons, temp, CpuPerformance(), 0);
    }

    /// <summary>"0x0000000000000004, 83" gives (4, 83). Anything else gives nulls.</summary>
    public static (long?, int?) Parse(string? line)
    {
        var parts = (line ?? "").Trim().Split(',', StringSplitOptions.TrimEntries);
        if (parts.Length < 2) return (null, null);
        long? reasons = parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(parts[0][2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? v : null;
        int? temp = int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var t) ? t : null;
        return (reasons, temp);
    }

    private double? CpuPerformance()
    {
        if (_cpuFailed) return null;
        try
        {
            if (_cpu is null)
            {
                _cpu = new PerformanceCounter("Processor Information", "% Processor Performance", "_Total", readOnly: true);
                _cpu.NextValue(); // the first read of a rate counter is always 0
                return null;
            }
            return _cpu.NextValue();
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            _cpuFailed = true;
            return null;
        }
    }
}

/// <summary>
/// Says <i>why</i> a game-running laptop is slow, once it has been throttled for several readings in a row. The GPU's own report
/// separates a power limit (charger, power mode) from heat (cooling), which need opposite fixes. The CPU check compares its real clock
/// with its base clock: a busy CPU that falls below base speed is being held back by heat or power, not by lack of work.
/// </summary>
public sealed class ThrottleDiagnosis
{
    /// <summary>Consecutive bad readings before speaking up (readings are several seconds apart), so a one-off dip never triggers it.</summary>
    public const int Samples = 4;

    private int _gpuPower, _gpuHeat, _gpuBrake, _cpuLow;

    public void Reset() { _gpuPower = _gpuHeat = _gpuBrake = _cpuLow = 0; }

    /// <param name="cpuCapByUs">FrameLift's heat guard has lowered the CPU limit itself, so a low clock is expected and must not be blamed on the laptop.</param>
    /// <param name="gpuCapByUs">FrameLift has lowered the GPU power limit itself.</param>
    public string? Observe(ThrottleSample s, bool cpuCapByUs, bool gpuCapByUs)
    {
        var g = (GpuThrottle)(s.GpuReasons ?? 0);
        _gpuPower = !gpuCapByUs && g.HasFlag(GpuThrottle.SwPowerCap) ? _gpuPower + 1 : 0;
        _gpuHeat = (g & (GpuThrottle.HwSlowdown | GpuThrottle.SwThermal | GpuThrottle.HwThermal)) != 0 ? _gpuHeat + 1 : 0;
        _gpuBrake = g.HasFlag(GpuThrottle.HwPowerBrake) ? _gpuBrake + 1 : 0;
        // Below base clock while the CPU is busy. 95 leaves room for a counter that wobbles around 100.
        _cpuLow = !cpuCapByUs && s.CpuPerformance is double p && p > 1 && p < 95 && s.CpuLoad >= 60 ? _cpuLow + 1 : 0;

        var t = s.GpuTemp is int temp ? $" at {temp}°C" : "";
        if (_gpuBrake >= Samples)
            return "The GPU's power brake is engaged. That signal comes from the power supply or battery side, not from heat: check the charger is the original " +
                   "full-wattage one and fully plugged in, and that the battery is healthy.";
        if (_gpuHeat >= Samples)
            return $"The GPU is slowing itself down because of heat{t}. Raise the back of the laptop for airflow, clear the vents and fans, " +
                   "use a cooling pad, or lower the game's graphics. Dried thermal paste is the usual cause on an older laptop.";
        if (_gpuPower >= Samples)
            return $"The GPU is held at its power limit{t}, not by heat. On a laptop that usually means the wrong or weak charger, running on battery, " +
                   "or a power mode that caps it. Plug in the original charger and set Windows power mode to Best performance.";
        if (_cpuLow >= Samples)
            return $"The CPU is running at {s.CpuPerformance:0}% of its base speed while busy, so something is holding it back. " +
                   "Heat, or a charger and battery problem that triggers the laptop's own power protection, are the usual causes. Check the charger first, then the fans.";
        return null;
    }
}
