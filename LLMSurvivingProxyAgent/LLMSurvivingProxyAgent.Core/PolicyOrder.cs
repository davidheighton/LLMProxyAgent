namespace LLMSurvivingProxyAgent.Core;

/// <summary>One rule in the order the cascade will try it.</summary>
/// <param name="Rule">The rule.</param>
/// <param name="Weight">Its effective weight (higher runs earlier).</param>
/// <param name="Held">True when the rule is held for now and is skipped.</param>
public sealed record OrderedRule(RuleDefinition Rule, int Weight, bool Held);

/// <summary>
/// The pilot's short-term "what next" (step 5): a small, expiring nudge toward a kind of work, for the member's own rule order.
/// </summary>
public static class PilotFocus
{
    /// <summary>What the pilot may name, and the rule groups each one favours.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Focuses = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["income"] = ["ceo-planets", "bank"],
        ["defense"] = ["defense"],
        ["hunt"] = ["hunt", "capture-pilot"],
        ["home"] = ["home"],
        ["outfit"] = ["outfit", "fleet"],
        ["growth"] = ["growth"]
    };

    /// <summary>The nudge is smaller than a priority theme (1,000) and a rule level (2,000): the strategist always outranks it.</summary>
    public const int Shift = 500;

    /// <summary>How long a nudge lasts unless the rule it favoured runs first.</summary>
    public static readonly TimeSpan Lasts = TimeSpan.FromMinutes(15);

    /// <summary>The focus named in a decision, or null when it is empty, "none" or unknown.</summary>
    public static string? Parse(string? text) =>
        text is { Length: > 0 } && Focuses.Keys.FirstOrDefault(key => key.Equals(text.Trim(), StringComparison.OrdinalIgnoreCase)) is { } key ? key : null;
}

/// <summary>
/// Orders the cascade by effective weight (2026-12-06, step 3 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md). Safety rules keep their
/// default weights and so their places. A work rule moves only inside the stretch between two safety rules, so no model setting can
/// put an economic routine ahead of a distress call, an escort or a swap that is pending. With no theme and no levels the order is
/// exactly today's.
/// </summary>
public static class PolicyOrder
{
    /// <summary>What a priority theme adds to the weight of the groups it favours.</summary>
    public const int ThemeBoost = 1_000;

    /// <summary>What a rule level adds (high) or subtracts (low).</summary>
    public const int LevelShift = 2_000;

    /// <summary>The strategist's priority themes and the rule groups each favours.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> ThemeGroups = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
    {
        ["economy"] = ["ceo-planets", "bank"],
        ["defense"] = ["defense", "home"],
        ["expansion"] = ["home", "growth"],
        ["capture"] = ["hunt", "capture-pilot", "fleet"],
        ["colonize"] = ["growth"],
        ["outfit"] = ["outfit", "fleet"]
    };

    /// <summary>The cascade in the order to try it, held rules marked.</summary>
    public static IReadOnlyList<OrderedRule> Order(
        IReadOnlyList<RuleDefinition> rules,
        string? theme,
        IReadOnlyDictionary<string, RuleLevel>? levels,
        string? pilotFocus = null)
    {
        string[] pilotGroups = pilotFocus is not null && PilotFocus.Focuses.TryGetValue(pilotFocus, out string[]? focusGroups) ? focusGroups : [];
        string[] favoured = theme is not null && ThemeGroups.TryGetValue(theme, out string[]? groups) ? groups : [];
        var result = new List<OrderedRule>(rules.Count);
        for (int index = 0; index < rules.Count; index++)
        {
            RuleDefinition rule = rules[index];
            if (rule.Class == RuleClass.Safety)
            {
                result.Add(new OrderedRule(rule, rule.DefaultWeight, false));
                continue;
            }
            int ceiling = int.MaxValue;
            int floor = int.MinValue;
            for (int before = index - 1; before >= 0; before--)
            {
                if (rules[before].Class == RuleClass.Safety)
                {
                    ceiling = rules[before].DefaultWeight - 1;
                    break;
                }
            }
            for (int after = index + 1; after < rules.Count; after++)
            {
                if (rules[after].Class == RuleClass.Safety)
                {
                    floor = rules[after].DefaultWeight + 1;
                    break;
                }
            }
            int weight = rule.DefaultWeight + (favoured.Contains(rule.Group, StringComparer.OrdinalIgnoreCase) ? ThemeBoost : 0);
            bool held = false;
            // The pilot's nudge counts only where the strategist has not set the rule low or held it.
            bool strategistLowers = levels is not null && levels.TryGetValue(rule.Id, out RuleLevel set) && set is RuleLevel.Low or RuleLevel.Hold;
            if (!strategistLowers && pilotGroups.Contains(rule.Group, StringComparer.OrdinalIgnoreCase))
            {
                weight += PilotFocus.Shift;
            }
            if (levels is not null && levels.TryGetValue(rule.Id, out RuleLevel level))
            {
                switch (level)
                {
                    case RuleLevel.High: weight += LevelShift; break;
                    case RuleLevel.Low: weight -= LevelShift; break;
                    case RuleLevel.Hold: held = rule.Holdable; break;
                }
            }
            result.Add(new OrderedRule(rule, Math.Clamp(weight, floor, ceiling), held));
        }
        return result
            .OrderByDescending(item => item.Weight)
            .ThenByDescending(item => item.Rule.DefaultWeight)
            .ToArray();
    }
}
