namespace FrameLift.Core;

/// <summary>A named bundle: system tweaks by id, plus which tier of game config edits to apply to installed games.</summary>
/// <param name="GameTier">Null means leave game files alone.</param>
public sealed record Profile(string Id, string Name, string Tagline, IReadOnlyList<string> TweakIds, Tier? GameTier);

public sealed record PlannedStep(string Text, bool Risky);

public static class ProfileCatalog
{
    private static readonly string[] Light =
    {
        "fx-transparency", "fx-menu-delay", "game-mode", "game-dvr",
    };

    private static readonly string[] Medium = Light.Concat(new[]
    {
        "fx-window-anim", "fx-taskbar-anim", "fx-peek", "fx-shadows", "bg-apps", "bg-startup-delay",
        "svc-telemetry", "svc-errorreport",
    }).ToArray();

    private static readonly string[] Heavy = Medium.Concat(new[]
    {
        "power-high", "svc-xbox", "svc-misc",
    }).ToArray();

    // Everything, including the two medium-risk service tweaks.
    private static readonly string[] Maximum = Heavy.Concat(new[]
    {
        "svc-sysmain", "svc-search",
    }).ToArray();

    public static readonly IReadOnlyList<Profile> All = new Profile[]
    {
        new("light", "Light", "Cosmetic savings only. Nothing you'd notice is lost.", Light, null),
        new("balanced", "Balanced", "Turns off animations and background noise" + (Features.GameSettings ? ", and trims safe game settings." : "."), Medium, Tier.Safe),
        new("heavy", "Heavy", "Adds the High Performance power plan and more services off" + (Features.GameSettings ? ", and noticeably lowers game quality" : "") + ". Runs warmer.", Heavy, Tier.Aggressive),
        new("maximum", "Maximum", "Everything on, including the two medium-risk service tweaks" + (Features.GameSettings ? " and game settings pushed below what their menus allow. Games will look rough." : "."), Maximum, Tier.Extreme),
    };

    public static Profile? Find(string id) => All.FirstOrDefault(p => p.Id == id);
}

/// <summary>Works out and applies what a profile would do on this PC. Every step goes through the normal journaled engines.</summary>
public sealed class ProfileService
{
    private readonly TweakEngine _tweaks;
    private readonly GameConfigService _games;

    public ProfileService(TweakEngine tweaks, GameConfigService games)
    {
        _tweaks = tweaks; _games = games;
    }

    /// <summary>Game tweaks the profile would apply, limited to installed games and what anti-cheat allows.</summary>
    public static IEnumerable<(GameDef Game, GameTweak Tweak, string? Dir)> GameSteps(Profile p, IEnumerable<InstalledGame> installed)
    {
        if (p.GameTier is not { } profileTier) yield break;
        foreach (var ig in installed)
        {
            // Online anti-cheat games never go past Safe.
            var limit = ig.Def.AntiCheat ? Tier.Safe : profileTier;
            var allowed = ig.Def.Tweaks.Where(t => t.Tier <= limit).ToList();
            foreach (var t in allowed)
            {
                // Tweaks in one group are the same change at different strengths: take only the strongest the profile allows.
                if (t.Group is not null && allowed.Any(o => o.Group == t.Group && o.Tier > t.Tier)) continue;
                yield return (ig.Def, t, ig.InstallDir);
            }
        }
    }

    public IReadOnlyList<PlannedStep> Plan(Profile p, IEnumerable<InstalledGame> installed)
    {
        var steps = new List<PlannedStep>();
        foreach (var id in p.TweakIds)
        {
            var t = TweakCatalog.Find(id);
            if (t is null || _tweaks.IsApplied(id) || !_tweaks.IsApplicable(t)) continue;
            steps.Add(new PlannedStep(t.Title + (t.NeedsSignOut ? " (after sign-out)" : ""), t.Risk == Risk.Medium));
        }
        foreach (var (g, t, _) in GameSteps(p, installed))
            if (!_games.IsApplied(g, t)) steps.Add(new PlannedStep($"{g.Name}: {t.Title}", t.Tier > Tier.Safe));
        return steps;
    }

    public sealed record Result(int Applied, IReadOnlyList<string> Skipped);

    /// <summary>Applies everything in the plan. A failing step is reported and skipped, never allowed to stop the rest.</summary>
    public Result Apply(Profile p, IEnumerable<InstalledGame> installed)
    {
        int applied = 0;
        var skipped = new List<string>();
        foreach (var id in p.TweakIds)
        {
            var t = TweakCatalog.Find(id);
            if (t is null || _tweaks.IsApplied(id) || !_tweaks.IsApplicable(t)) continue;
            try { if (_tweaks.Apply(t) > 0) applied++; }
            catch (Exception e) { skipped.Add($"{t.Title}: {e.Message}"); }
        }
        foreach (var (g, t, dir) in GameSteps(p, installed))
        {
            if (_games.IsApplied(g, t)) continue;
            try { _games.Apply(g, t, dir); applied++; }
            catch (Exception e) { skipped.Add($"{g.Name} - {t.Title}: {e.Message}"); }
        }
        return new Result(applied, skipped);
    }
}
