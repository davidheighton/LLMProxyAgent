using LLMSurvivingProxyAgent.Core;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>A validated, expiring role or duty directive for one member.</summary>
/// <param name="Member">The member it applies to.</param>
/// <param name="Role">The role to hold instead of the fleet plan's (earner or colonizer), or null to keep the plan's.</param>
/// <param name="Add">Duties added to the member's bundle.</param>
/// <param name="Remove">Duties taken out of the member's bundle.</param>
/// <param name="Why">The strategist's reason.</param>
/// <param name="Expires">When it wears off.</param>
public sealed record MemberDirective(
    string Member,
    string? Role,
    IReadOnlySet<CorpDuty> Add,
    IReadOnlySet<CorpDuty> Remove,
    string Why,
    DateTimeOffset Expires);

/// <summary>
/// Role and duty directives (2026-12-06, step 4 of docs/POLICY_PRIORITY_GAP_ANALYSIS.md). The strategist's role advice used to be
/// journaled and dropped. Now it is validated here and applied by the CEO on top of the fleet plan for a few hours. What a model may
/// do is narrow on purpose: the CEO stays operations, the capture pilot is steered by earner mode, only the earner and colonizer
/// roles are assignable (the planner still chooses the defender and capturer from hulls and experience), and duties limited to ones
/// with working routines.
/// </summary>
public static class CorpDirectives
{
    /// <summary>How long a directive lasts unless the strategist renews it.</summary>
    public static readonly TimeSpan Lasts = TimeSpan.FromHours(3);

    /// <summary>Roles a directive may give.</summary>
    public static readonly IReadOnlySet<string> AssignableRoles =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { CorpFleetPlanner.RoleEarner, CorpFleetPlanner.RoleColonizer };

    public static IReadOnlyDictionary<string, string[]> RoleOptions(string ceo, string? capturePilot, IEnumerable<string> members) =>
        members.Where(id => !string.Equals(id, ceo, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToDictionary(id => id, id => string.Equals(id, capturePilot, StringComparison.OrdinalIgnoreCase)
                ? new[] { CorpFleetPlanner.RoleEarner, CorpFleetPlanner.RoleCapturer }
                : AssignableRoles.Order(StringComparer.Ordinal).Prepend("keep").ToArray(), StringComparer.OrdinalIgnoreCase);

    /// <summary>Duties a directive may add or remove: each has routines behind it today.</summary>
    public static readonly IReadOnlySet<CorpDuty> ChangeableDuties = new HashSet<CorpDuty>
    {
        CorpDuty.Trader, CorpDuty.Gridder, CorpDuty.Explorer, CorpDuty.Colonizer, CorpDuty.Builder, CorpDuty.Hunter, CorpDuty.Killer
    };

    /// <summary>Checks a recommendation; returns the directive, or the reason it was refused.</summary>
    public static (MemberDirective? Directive, string? Refusal) Validate(
        CorpRoleRecommendation recommendation,
        string ceo,
        string? capturePilot,
        IEnumerable<string> members,
        DateTimeOffset now,
        bool colonizing = true)
    {
        if (!members.Contains(recommendation.Member, StringComparer.OrdinalIgnoreCase))
        {
            return (null, $"{recommendation.Member} is not a member");
        }
        if (string.Equals(recommendation.Member, ceo, StringComparison.OrdinalIgnoreCase))
        {
            return (null, "the CEO stays operations");
        }
        if (capturePilot is not null && string.Equals(recommendation.Member, capturePilot, StringComparison.OrdinalIgnoreCase))
        {
            return (null, "the capture pilot is steered by earner mode, not by role directives");
        }
        string? role = null;
        string asked = recommendation.Role.Trim();
        if (asked.Length > 0 && !asked.Equals("keep", StringComparison.OrdinalIgnoreCase))
        {
            if (!AssignableRoles.Contains(asked))
            {
                return (null, $"the role '{asked}' is chosen by the fleet plan, not assigned by directive");
            }
            role = asked.ToLowerInvariant();
            // One answer held colonizing and made corp-a's defender the colonizer, "to focus on TransWarp readiness" (2026-12-26 09:38):
            // the corp lost its defender for work it had just stopped.
            if (!colonizing && role == CorpFleetPlanner.RoleColonizer)
            {
                return (null, "colonizing is held, so there is no work for a colonizer");
            }
        }
        HashSet<CorpDuty> add = Parse(recommendation.AddDuties);
        HashSet<CorpDuty> remove = Parse(recommendation.RemoveDuties);
        add.IntersectWith(ChangeableDuties);
        remove.IntersectWith(ChangeableDuties);
        remove.ExceptWith(add);
        if (role is null && add.Count == 0 && remove.Count == 0)
        {
            return (null, "it changes nothing the directives allow");
        }
        return (new MemberDirective(recommendation.Member, role, add, remove, recommendation.Why, now + Lasts), null);
    }

    private static HashSet<CorpDuty> Parse(IEnumerable<string> names) =>
        names.Select(name => Enum.TryParse(name.Trim(), ignoreCase: true, out CorpDuty duty) ? (CorpDuty?)duty : null)
            .OfType<CorpDuty>()
            .ToHashSet();

    /// <summary>
    /// The role to hold: the directive's while it lasts, else the plan's. The CEO and the capture pilot keep the plan's: advice given
    /// to a member before it became the pilot does not take it off the hunt.
    /// </summary>
    public static string ApplyRole(string planned, MemberDirective? directive, DateTimeOffset now) =>
        directive is { Role: { } role } && directive.Expires > now && !planned.Equals(CorpFleetPlanner.RoleOps, StringComparison.OrdinalIgnoreCase) &&
        !planned.Equals(CorpFleetPlanner.RoleCapturer, StringComparison.OrdinalIgnoreCase)
            ? role
            : planned;

    /// <summary>The bundle to hold: the plan's with the directive's changes while it lasts. A member never ends up with no duty.</summary>
    public static IReadOnlySet<CorpDuty> ApplyDuties(IReadOnlySet<CorpDuty> planned, MemberDirective? directive, DateTimeOffset now)
    {
        if (directive is null || directive.Expires <= now)
        {
            return planned;
        }
        var bundle = new HashSet<CorpDuty>(planned);
        bundle.ExceptWith(directive.Remove);
        bundle.UnionWith(directive.Add);
        return bundle.Count == 0 ? planned : bundle;
    }
}
