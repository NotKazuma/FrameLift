namespace FrameLift.Core;

/// <summary>
/// Switches for finished-but-parked features. The code and tests stay; the app just does not show or run them.
/// Per-game settings are parked (KIV) until the game list has enough verified values. See docs\KIV-game-settings.md.
/// </summary>
public static class Features
{
    public const bool GameSettings = true;
    /// <summary>The GPU upscaler and frame generator (Scaler page). Private build only.</summary>
    public const bool Scaler = true;
}
