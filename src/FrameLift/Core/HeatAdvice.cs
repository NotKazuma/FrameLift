namespace FrameLift.Core;

/// <summary>
/// Notices a CPU that runs hot while the PC is doing almost nothing. No setting fixes that, so the only honest advice is
/// physical: dust and dried-out thermal paste are the usual causes on an older laptop.
/// </summary>
public sealed class HeatAdvice
{
    /// <summary>Consecutive readings (about two seconds apart) before speaking up, so one spike never triggers it.</summary>
    public const int Samples = 8;

    private readonly int _idleHot;
    private int _streak;

    public HeatAdvice(int idleHotCelsius = 65) => _idleHot = idleHotCelsius;

    /// <summary>Feed one reading. Returns the advice once it has been hot and idle long enough, else null.</summary>
    public string? Observe(int? cpuTemp, int cpuLoadPercent, bool boosting)
    {
        if (boosting || cpuTemp is not int t || cpuLoadPercent >= 25 || t < _idleHot) { _streak = 0; return null; }
        if (++_streak < Samples) return null;
        return $"Your CPU sits at {t}°C while almost nothing is running. That points to dust in the fans or old thermal paste, " +
               "and no software setting can fix it. Cleaning the vents and fans, and fresh thermal paste, will help more than any tweak.";
    }
}
