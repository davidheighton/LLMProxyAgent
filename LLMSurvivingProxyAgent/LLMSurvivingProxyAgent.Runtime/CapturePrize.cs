namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Taking an alien ship that has no fighters left. 76 kills in the December 2026 logs show the rule: a last shot with at most a
/// tenth of its fighters to spare captured the ship every time (33 of 33), one with over a fifth to spare nearly always
/// "obliterated the target". So the last shot has to be sized from the shields that are really left, and only some hulls show
/// them ("Combat scanners show enemy shields at 47%"): the Galaxy, Negh'Var, Vor'Cha and Defiant did, the Soyuz never in about 100 attacks.
/// </summary>
public static class CapturePrize
{
    /// <summary>An alien hull's maximum shields, defensive odds (what our waves lose to it) and offensive odds (what its own fire takes).</summary>
    public sealed record HullSheet(string Name, int MaxShields, double DefensiveOdds, double OffensiveOdds);

    // Read from ships the corps captured in Game X in December 2026; the hulls captured again since show the same figures.
    private static readonly HullSheet[] Sheets =
    [
        new("Assault Trader", 1_000, 1.4, 1.2), new("B'rel Bird of Prey", 2_000, 1.2, 1.8), new("Battle Cruiser", 2_000, 1.4, 2.4),
        new("Bioprobe", 100, 1.5, 2.5), new("Bird of Prey", 1_600, 1.2, 1.8), new("Cargo Vessel", 500, 1, 0.8), new("D'Kora Marauder", 10_000, 1.8, 1.9),
        new("D'deridex Warbird", 10_000, 2.1, 3.2), new("Defender", 4_000, 2, 1), new("Dreadnaught", 1_500, 1.7, 1.5), new("Freighter", 600, 1, 0.8),
        new("Galor", 6_000, 1.8, 1.4), new("Hideki", 1_000, 1, 4.1), new("Impulse Ship", 2_000, 1, 1.2), new("K'Tinga Battle Cruiser", 2_000, 1.4, 2.4),
        new("K'Vort Bird of Prey", 4_000, 1.5, 2.5), new("Keldon", 9_000, 1.7, 2.4), new("Marauder", 5_000, 1.7, 1.9), new("Negh'Var FlagShip", 12_000, 2.3, 3.7),
        new("Peregrine Interceptor", 1_000, 1, 1), new("Raider", 3_000, 1.2, 1.8), new("Science Vessel", 1_000, 1.2, 1), new("Scout", 1_000, 1, 1.2),
        new("Tradeship", 1_500, 1, 1.2), new("Vor'Cha Attack Cruiser", 10_000, 1.9, 3.3), new("Warship", 1_500, 1.6, 2.1)
    ];

    /// <summary>The largest share of what the shields should take that a sized shot sends: short is repeated, over destroys.</summary>
    public const double ShotShare = 0.9;

    /// <summary>The most one shot at an empty ship sends (MTC caps it at the same figure).</summary>
    public const int LargestShot = 2_500;

    /// <summary>Fighters a corp mate needs to answer a call: the biggest hull's full shields several times over.</summary>
    public const int AnswerMinimumFighters = 20_000;

    /// <summary>How long the capture pilot holds the ship for a mate who can read its shields.</summary>
    public static readonly TimeSpan HoldFor = TimeSpan.FromMinutes(3);

    /// <summary>The sheet of an alien hull, the longest name first; null for one never captured (the Breen Interdictor Warship).</summary>
    public static HullSheet? SheetFor(string? hull) =>
        string.IsNullOrWhiteSpace(hull) || hull.Contains("Interdictor", StringComparison.OrdinalIgnoreCase)
            ? null
            : Sheets.Where(sheet => hull.Contains(sheet.Name, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(sheet => sheet.Name.Length)
                .FirstOrDefault();

    /// <summary>Whether a hull we fly has been seen to show the enemy's shields before a shot.</summary>
    public static bool ReadsShields(string? hull) =>
        hull is not null && new[] { "Galaxy", "Negh'Var", "Vor'Cha", "Defiant" }
            .Any(name => hull.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// What we lose for each fighter an alien throws at us: its offensive odds over our defensive odds. 207 answers to our waves in the terminal logs of
    /// December 2026 give a median of 1.005 times this, 88% of them within a tenth: a Warbird took 2.47 a fighter from the Soyuz and 1.68 from the Galaxy.
    /// Null for a hull without a sheet or a ship of ours whose odds are not known.
    /// </summary>
    public static double? FireRate(string? alienHull, double? ourDefensiveOdds) =>
        SheetFor(alienHull) is { } sheet && ourDefensiveOdds is > 0 and { } defense ? sheet.OffensiveOdds / defense : null;

    /// <summary>
    /// Fighters one percent of the hull's shields takes. Checked against two empty ships: a Galor at 41% took 1,436 (this says
    /// 1,342) and an Assault Trader at 100% took 432 (this says 424).
    /// </summary>
    public static double? FightersPerPercent(string? alienHull, double ourOffensiveOdds) =>
        SheetFor(alienHull) is { } sheet && ourOffensiveOdds > 0
            ? sheet.MaxShields / 100.0 * sheet.DefensiveOdds / ourOffensiveOdds
            : null;

    /// <summary>The same figure measured on a hull without a sheet: a sized shot between two readings at least five points apart.</summary>
    public static double? MeasuredPerPercent(int? before, int? after, int? sizedShot) =>
        before is { } first && after is { } second && sizedShot is { } shot && first - second >= 5 ? shot / (double)(first - second) : null;

    /// <summary>The shields left after a wave that found them at a given percentage: shields go before fighters.</summary>
    public static int PercentLeft(int percentBefore, int sent, double fightersPerPercent) =>
        Math.Max(0, percentBefore - (int)Math.Floor(sent / Math.Max(0.01, fightersPerPercent)));

    /// <summary>
    /// The next shot of a ship that reads shields. A reading is taken before its own shot, so it is good for the next one only when
    /// that shot was a single fighter: every sized shot is followed by one fighter that reads again, and captures if none are left.
    /// </summary>
    public static int NextShot(int? percentBeforeLastShot, int? lastShot, int? lastSizedShot, double? fightersPerPercent)
    {
        if (lastShot != 1 || percentBeforeLastShot is not > 0)
        {
            return 1;
        }
        return fightersPerPercent is { } each
            ? Math.Clamp((int)Math.Floor(percentBeforeLastShot.Value * each * ShotShare), 1, LargestShot)
            : (int)Math.Min(LargestShot, (lastSizedShot ?? 1) * 4L);
    }

    /// <summary>
    /// Whether a mate goes to take the ship: the call is fresh and open. The mate it names goes at once and the others after 45 seconds; both
    /// of corp-a's answered its first call, each before it had read the other's post (2026-12-27 04:46). Without a name the CEO waits.
    /// </summary>
    public static bool Answers(TimeSpan age, bool answered, bool readsShields, bool transWarp, int fighters, bool waitsForOthers) =>
        !answered && readsShields && transWarp && fighters >= AnswerMinimumFighters && age < HoldFor &&
        (!waitsForOthers || age > TimeSpan.FromSeconds(45));
}
