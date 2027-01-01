namespace LLMSurvivingProxyAgent.Core;

/// <summary>How far a model may reach into a rule.</summary>
public enum RuleClass
{
    /// <summary>Safety: always first, in fixed order, never reordered or switched off by a model.</summary>
    Safety,
    /// <summary>Work: economic, growth, defense and hunting routines whose weight a model may later set.</summary>
    Work
}

/// <summary>
/// One rule of the decision cascade.
/// </summary>
/// <param name="Id">The id the ledger uses (the routine's name without Try and Async).</param>
/// <param name="Class">Safety or work.</param>
/// <param name="Group">Rules that depend on each other share a group and move as one (a sell-off before a planet trade).</param>
/// <param name="DefaultWeight">Today's order as a weight: higher runs earlier. Defaults reproduce the code order exactly.</param>
/// <param name="Summary">What the rule does, in a line.</param>
public sealed record RuleDefinition(string Id, RuleClass Class, string Group, int DefaultWeight, string Summary)
{
    /// <summary>False for upkeep other rules depend on (surveys, the corporation): a model may reorder it but not hold it.</summary>
    public bool Holdable { get; init; } = true;
}

/// <summary>
/// A numeric threshold or interval a model may tune within bounds. The default is the constant the code used before.
/// </summary>
/// <param name="Id">Stable id, "area.name".</param>
/// <param name="Default">Today's value.</param>
/// <param name="Minimum">Lowest accepted value.</param>
/// <param name="Maximum">Highest accepted value.</param>
/// <param name="Unit">"credits", "minutes", "hours", "fraction", "units".</param>
/// <param name="Summary">What it controls.</param>
public sealed record TunableDefinition(string Id, double Default, double Minimum, double Maximum, string Unit, string Summary)
{
    /// <summary>True once the code reads the value through the registry, so a model's change takes effect. Others are listed but fixed.</summary>
    public bool Adjustable { get; init; }
}

/// <summary>
/// The registry of rules and tunables (2026-12-06, step 2 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md). It names every rule of the
/// decision cascade with its class, group and default weight, and every tunable constant with its default and bounds. Step 2
/// changes no behaviour: the defaults are today's values and today's order.
/// </summary>
public static class PolicyRegistry
{
    private static (string Id, RuleClass Class, string Group, string Summary, bool Holdable) S(string id, string group, string summary) =>
        (id, RuleClass.Safety, group, summary, false);

    private static (string Id, RuleClass Class, string Group, string Summary, bool Holdable) W(string id, string group, string summary, bool holdable = true) =>
        (id, RuleClass.Work, group, summary, holdable);

    /// <summary>Weight for the nth rule of the cascade: earlier rules weigh more, with room to insert between them.</summary>
    public static int Weight(int order) => 10_000 - order * 10;

    /// <summary>The cascade, in the order the worker tries it today.</summary>
    public static readonly IReadOnlyList<RuleDefinition> Rules = new[]
    {
        S("EscortHandover", "escort-swap", "Hand an escort the profits before any errand moves a ship out of the sector."),
        W("RunHunterPlanetErrand", "capture-pilot", "The capture pilot's treasury and planet errand (funds, fighters, fuel)."),
        W("BoardSpareCorpShip", "fleet", "Board a spare corp hull the fleet plan assigns."),
        W("RunCeoMaintenance", "ceo-planets", "Military reaction, farm surveys and colonist balance (the sell-off and planet trade read its surveys).", holdable: false),
        W("RunPlanetSellOff", "ceo-planets", "Carry the farms' spare Equipment and Organics to a port that buys them."),
        W("RunPlanetTrade", "ceo-planets", "A citadel planet TransWarps to a port, trades, and comes home."),
        W("RunHomeDefense", "defense", "Keep the home sector, planets and gates armed."),
        W("RefillShieldsFromPlanet", "defense", "Home with low ship shields: take the planet's stored shields (Shield Generator, 10 ship shields per planetary shield)."),
        W("RunTeamCorporation", "corp", "Create or join the team corporation.", holdable: false),
        W("PlayEvil", "goal", "An evil corp only: lose alignment (colonists dumped in space, one-fighter port attacks), then sell and steal Equipment."),
        S("AnswerDistress", "distress", "Answer a corp mate's distress call."),
        W("SayCorpChat", "corp", "Corp chat."),
        W("SayFedComm", "corp", "Banter on the Federation comm-link in the member's own words."),
        S("RunEscort", "escort-swap", "Escort a ship carrying profits."),
        S("RunSwap", "escort-swap", "Swap ships with a mate."),
        S("RequestSwap", "escort-swap", "Ask for a swap."),
        W("RunTeamShipSurvey", "fleet", "Survey the corp's ships.", holdable: false),
        W("FitTransWarpFirst", "outfit", "Fit a TransWarp drive before other work."),
        W("KeepTransWarpFuel", "outfit", "Keep Fuel Ore aboard a TransWarp ship between jobs."),
        W("HuntVillain", "hunt", "Hunt a villain or alien within the hunt budget."),
        W("WorkHomeCitadel", "home", "Build and upgrade the home citadels."),
        W("CollectHomeFighters", "home", "Collect fighters in the home sector."),
        W("BankInCitadel", "bank", "Bank credits in the citadel."),
        W("SellPersonalShuttle", "fleet", "Sell the starting shuttle."),
        W("TraderTakesIdleSpareFighters", "fleet", "A trader takes idle spare fighters."),
        W("RefillBank", "bank", "Refill the bank."),
        W("UpgradeHomePort", "home", "Upgrade the home port."),
        W("EnterpriseTrip", "fleet", "A commissioned, experienced member flies to StarDock to trade its Constellation for an Enterprise."),
        W("WithdrawSavings", "bank", "Withdraw savings for the Enterprise purchase."),
        W("BankSavings", "bank", "Bank savings."),
        W("BankProbe", "bank", "Read the Galactic Bank's help once and share it."),
        W("FarmAlignment", "home", "Raise alignment through the farms."),
        S("RunTeamRescue", "distress", "Rescue a mate."),
        W("RunNewPlayerGoal", "goal", "The new-player goal ladder."),
        W("RunShipUpgrade", "fleet", "Upgrade the ship flown."),
        W("RearmAtClassZeroPort", "outfit", "Re-arm at a class-0 port."),
        W("RunPlanetRoutine", "growth", "Colonize and build planets."),
        W("ScoutWithProbes", "scout", "Fly spare ether probes to unexplored exits to chart ports and guards."),
        W("CapturePlanetMenus", "planets", "The CEO reads the citadel's shield generator and interdictor screens once, for the planet shield routine.")
    }.Select((rule, index) => new RuleDefinition(rule.Id, rule.Class, rule.Group, Weight(index + 1), rule.Summary) { Holdable = rule.Holdable })
     .ToArray();

    /// <summary>The tunable constants.</summary>
    public static readonly IReadOnlyList<TunableDefinition> Tunables =
    [
        new("earner.on_below", 6_000_000, 500_000, 100_000_000, "credits", "Treasury under which the CEO's fallback rule turns earner mode on.") { Adjustable = true },
        new("earner.off_above", 15_000_000, 1_000_000, 200_000_000, "credits", "Treasury at which the fallback rule turns earner mode off.") { Adjustable = true },
        new("earner.hold_hours", 2, 0.25, 24, "hours", "Minimum time between earner mode changes.") { Adjustable = true },
        new("rearm.class_zero_min_credits", 400_000, 50_000, 10_000_000, "credits", "Credits a ship needs to re-arm at a class-0 port; below it the funding wake fires.") { Adjustable = true },
        new("outfit.min_credits", 40_000, 10_000, 2_000_000, "credits", "Credits under which an outfit purchase is not attempted."),
        new("fuel.swap_minimum", 190, 50, 1_000, "units", "Fuel Ore kept aboard a TransWarp ship for two towed jumps."),
        new("fuel.strike_reserve", 120, 20, 1_000, "units", "Fuel Ore the strike restock keeps as its reserve."),
        new("sell_off.interval_minutes", 30, 5, 480, "minutes", "Time between planet sell-off attempts.") { Adjustable = true },
        new("probe.vet_targets", 1, 0, 1, "switch", "1 sends an ether probe to a strike target first and goes on its fighter count; 0 goes on the older scan or grid figure.") { Adjustable = true },
        new("planet.shield_refill", 1, 0, 1, "switch", "1 lets a member home with low ship shields refill them from the planet's Shield Generator.") { Adjustable = true },
        new("planet.shield_refill_below", 0.6, 0.1, 0.95, "fraction", "Ship shields under this share of the hull's maximum trigger a planet refill.") { Adjustable = true },
        new("planet.shield_refill_minutes", 20, 5, 240, "minutes", "Time before a member asks the planet for shields again.") { Adjustable = true },
        new("planet.shield_stock", 1, 0, 1, "switch", "1 lets a member home with spare ship shields store them on the depot planet.") { Adjustable = true },
        new("planet.shield_stock_keep", 0.75, 0.6, 0.95, "fraction", "Share of the hull's maximum shields a member keeps when it stores the surplus.") { Adjustable = true },
        new("planet.shield_depot_target", 2_000, 100, 100_000, "planetary shields", "Stock the depot planet is filled to (10 ship shields each).") { Adjustable = true },
        new("probe.restock_below", 2, 0, 20, "probes", "The capture pilot buys more probes at StarDock when it holds this many or fewer.") { Adjustable = true },
        new("probe.restock_count", 10, 1, 25, "probes", "Probes bought per restock (6,000 credits each, at most 25 a purchase).") { Adjustable = true },
        new("probe.restock_min_credits", 80_000, 20_000, 5_000_000, "credits", "Credits the capture pilot needs before it restocks probes.") { Adjustable = true },
        new("probe.scout", 1, 0, 1, "switch", "1 lets members with spare ether probes probe unexplored exits to chart ports and guards; 0 keeps probes for strike vetting only.") { Adjustable = true },
        new("probe.keep_for_vetting", 3, 0, 25, "probes", "Probes held back for vetting strike targets; scouting only uses the surplus.") { Adjustable = true },
        new("probe.scout_batch", 3, 1, 10, "probes", "Most probes one scouting visit may fly.") { Adjustable = true },
        new("probe.scout_interval_minutes", 15, 2, 240, "minutes", "Time between scouting visits for a member.") { Adjustable = true },
        new("sell_off.go_home", 1, 0, 1, "switch", "1 sends the CEO home when a sell-off is due and it is elsewhere; 0 leaves it where it is.") { Adjustable = true },
        new("sell_off.idle_interval_minutes", 60, 10, 720, "minutes", "Time before the sell-off tries again after finding nothing to sell.") { Adjustable = true },
        new("sell_off.survey_max_age_hours", 2, 0.5, 12, "hours", "Oldest farm survey a sell-off or planet trade may plan from.") { Adjustable = true },
        new("sell_off.sell_from_fill", 0.6, 0.2, 0.95, "fraction", "A farm store at least this full is sold from."),
        new("sell_off.keep_fill", 0.4, 0.05, 0.9, "fraction", "What a sold farm store keeps for citadel upgrades."),
        new("planet_trade.interval_minutes", 15, 10, 30, "minutes", "Time between planet trade attempts.") { Adjustable = true },
        new("planet_trade.idle_interval_minutes", 20, 10, 720, "minutes", "Time before a planet trade is tried again after finding no trade.") { Adjustable = true },
        new("hunt.budget_share", 0.02, 0, 0.05, "fraction", "Share of the treasury a solo hunt may spend on fighters (the strategist's existing knob)."),
        new("treasury.reserve", 15_000_000, 0, 200_000_000, "credits", "Credits the treasury keeps for rebuilding ships (the strategist's existing knob).")
    ];

    private static readonly Dictionary<string, RuleDefinition> RulesById =
        Rules.ToDictionary(rule => rule.Id, StringComparer.OrdinalIgnoreCase);

    private static readonly Dictionary<string, TunableDefinition> TunablesById =
        Tunables.ToDictionary(tunable => tunable.Id, StringComparer.OrdinalIgnoreCase);

    public static RuleDefinition? Rule(string id) => RulesById.GetValueOrDefault(id);

    public static TunableDefinition? Tunable(string id) => TunablesById.GetValueOrDefault(id);

    /// <summary>The cascade ordered by default weight (highest first): today's order.</summary>
    public static IReadOnlyList<RuleDefinition> DefaultOrder() =>
        Rules.OrderByDescending(rule => rule.DefaultWeight).ToArray();
}

/// <summary>How a work rule is asked to run for a while.</summary>
public enum RuleLevel { Hold, Low, Normal, High }

/// <summary>Why a tunable change was refused.</summary>
public enum PolicyChangeResult
{
    Accepted,
    /// <summary>Accepted after being clamped into the tunable's range.</summary>
    Clamped,
    UnknownTunable,
    /// <summary>A reason is required so the change can be read back later.</summary>
    ReasonMissing,
    /// <summary>The expiry must be in the future and within the longest allowed span.</summary>
    BadExpiry,
    NotANumber,
    /// <summary>A safety rule cannot be reordered or held by a model.</summary>
    SafetyRule,
    /// <summary>The rule is upkeep other rules depend on: it can be reordered but not held.</summary>
    NotHoldable,
    UnknownRule
}

/// <summary>
/// The tunables in force: the defaults, plus changes a model asked for that are still unexpired. Every change carries who made it,
/// a reason and an expiry, so a bad setting wears off and the ledger can show what it did.
/// </summary>
public sealed class PolicyValues
{
    /// <summary>The longest a change may last.</summary>
    public static readonly TimeSpan LongestChange = TimeSpan.FromHours(24);

    private sealed record Change(double Value, string Source, string Reason, DateTimeOffset Expires);

    private readonly object _gate = new();
    private readonly Dictionary<string, Change> _changes = new(StringComparer.OrdinalIgnoreCase);
    private sealed record LevelChange(RuleLevel Level, string Source, string Reason, DateTimeOffset Expires);
    private readonly Dictionary<string, LevelChange> _levels = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The value in force now: an unexpired change, else the default.</summary>
    public double Get(string id, DateTimeOffset now)
    {
        TunableDefinition definition = PolicyRegistry.Tunable(id) ?? throw new ArgumentException($"Unknown tunable '{id}'.", nameof(id));
        lock (_gate)
        {
            return _changes.TryGetValue(id, out Change? change) && change.Expires > now ? change.Value : definition.Default;
        }
    }

    /// <summary>Whether an unexpired change is in force (the value may still equal the default).</summary>
    public bool IsChanged(string id, DateTimeOffset now)
    {
        lock (_gate)
        {
            return _changes.TryGetValue(id, out Change? change) && change.Expires > now;
        }
    }

    /// <summary>Asks for a change. Unknown ids, missing reasons and bad expiries are refused; a value out of range is clamped.</summary>
    public PolicyChangeResult Set(string id, double value, string source, string reason, DateTimeOffset expires, DateTimeOffset now)
    {
        if (PolicyRegistry.Tunable(id) is not { } definition)
        {
            return PolicyChangeResult.UnknownTunable;
        }
        if (double.IsNaN(value) || double.IsInfinity(value))
        {
            return PolicyChangeResult.NotANumber;
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            return PolicyChangeResult.ReasonMissing;
        }
        if (expires <= now || expires - now > LongestChange)
        {
            return PolicyChangeResult.BadExpiry;
        }
        double clamped = Math.Clamp(value, definition.Minimum, definition.Maximum);
        lock (_gate)
        {
            _changes[id] = new Change(clamped, source, reason.Trim(), expires);
        }
        return clamped == value ? PolicyChangeResult.Accepted : PolicyChangeResult.Clamped;
    }

    /// <summary>Asks for a work rule to run earlier (high), later (low) or not at all (hold) for a while.</summary>
    public PolicyChangeResult SetLevel(string ruleId, RuleLevel level, string source, string reason, DateTimeOffset expires, DateTimeOffset now)
    {
        if (PolicyRegistry.Rule(ruleId) is not { } rule)
        {
            return PolicyChangeResult.UnknownRule;
        }
        if (rule.Class == RuleClass.Safety)
        {
            return PolicyChangeResult.SafetyRule;
        }
        if (level == RuleLevel.Hold && !rule.Holdable)
        {
            return PolicyChangeResult.NotHoldable;
        }
        if (string.IsNullOrWhiteSpace(reason))
        {
            return PolicyChangeResult.ReasonMissing;
        }
        if (expires <= now || expires - now > LongestChange)
        {
            return PolicyChangeResult.BadExpiry;
        }
        lock (_gate)
        {
            _levels[rule.Id] = new LevelChange(level, source, reason.Trim(), expires);
        }
        return PolicyChangeResult.Accepted;
    }

    /// <summary>The rule levels in force now (unexpired changes only).</summary>
    public IReadOnlyDictionary<string, RuleLevel> Levels(DateTimeOffset now)
    {
        lock (_gate)
        {
            return _levels.Where(pair => pair.Value.Expires > now)
                .ToDictionary(pair => pair.Key, pair => pair.Value.Level, StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Drops a change before it expires.</summary>
    public void Reset(string id)
    {
        lock (_gate)
        {
            _changes.Remove(id);
        }
    }

    /// <summary>The changes in force, as lines for the digest and the developer feedback file.</summary>
    public IReadOnlyList<string> Describe(DateTimeOffset now)
    {
        lock (_gate)
        {
            return _changes
                .Where(pair => pair.Value.Expires > now)
                .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => $"{pair.Key} = {pair.Value.Value:0.###} until {pair.Value.Expires:HH:mm} ({pair.Value.Source}: {pair.Value.Reason})")
                .Concat(_levels
                    .Where(pair => pair.Value.Expires > now)
                    .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => $"rule {pair.Key} {pair.Value.Level.ToString().ToLowerInvariant()} until {pair.Value.Expires:HH:mm} ({pair.Value.Source}: {pair.Value.Reason})"))
                .ToArray();
        }
    }
}
