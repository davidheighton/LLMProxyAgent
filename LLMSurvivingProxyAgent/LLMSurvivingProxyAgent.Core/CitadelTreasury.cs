using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>Citadel treasury arithmetic shared by the worker and the MTC session.</summary>
public static class CitadelTreasury
{
    private static readonly Regex TreasuryHas = new(@"the Treasury has (?<n>[\d,]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// A withdrawal that leaves at least <paramref name="keep"/> in the treasury when its live balance is known (observed
    /// 2026-12-01 09:26: the Soyuz drew 1,434,436 sized from a stale balance and left 3,789,229 under the 4M reserve).
    /// </summary>
    public static long CappedWithdrawal(long requested, long? treasuryNow, long keep) =>
        treasuryNow is { } balance ? Math.Max(0, Math.Min(requested, balance - keep)) : Math.Max(0, requested);

    /// <summary>Less than this in a second citadel is left where it is.</summary>
    public const long WorthMoving = 1_000_000;

    private static readonly Regex TreasuryContains = new(@"treasury contains (?<n>[\d,]+) credits", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The balance a citadel shows on entry ("Citadel treasury contains N credits."), if any.</summary>
    public static long? EntryBalance(IEnumerable<string> lines) =>
        lines.Select(line => TreasuryContains.Match(line))
            .Where(match => match.Success)
            .Select(match => long.TryParse(match.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None,
                CultureInfo.InvariantCulture, out long balance) ? (long?)balance : null)
            .LastOrDefault(balance => balance is not null);

    /// <summary>
    /// Brings what a second citadel holds to the corp's treasury planet (corp-a, 2026-12-26: 170,115,088 credits stood on
    /// "Meridian 03-1424-14" from the day "Farm 1" became the treasury; nobody counted or drew it, and the corp passed for too
    /// poor to hunt). Starts and ends at Command in the planets' sector. The treasury planet's guard is checked before any money
    /// leaves the other citadel. Returns what was done; <c>Aboard</c> is money withdrawn that is still in the ship.
    /// </summary>
    public static async Task<(long Moved, long Aboard, string Note)> MoveAsync(
        IAutonomousPlanetOperations planets, string agentId, string from, string to, long balance,
        int guard, int shipFightersToSpare, CancellationToken cancellationToken)
    {
        bool landed = false;
        long aboard = 0;
        try
        {
            await planets.LandOnPlanetAsync(agentId, to, cancellationToken).ConfigureAwait(false);
            landed = true;
            int left = await planets.LeavePlanetFightersAsync(agentId, guard, shipFightersToSpare, cancellationToken).ConfigureAwait(false);
            await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
            landed = false;
            if (left < 0)
            {
                return (0, 0, $"Left {balance:N0} credits on {from}: {to} is short of {guard:N0} fighters.");
            }
            await planets.LandOnPlanetAsync(agentId, from, cancellationToken).ConfigureAwait(false);
            landed = true;
            IReadOnlyList<string> drawn = await planets.WithdrawCitadelTreasuryAsync(agentId, balance, cancellationToken).ConfigureAwait(false);
            // Only what the citadel says it paid out is deposited, so the ship's own credits stay aboard.
            long? remaining = LastBalance(drawn);
            aboard = Math.Max(0, balance - (remaining ?? 0));
            await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
            landed = false;
            if (remaining is null)
            {
                return (0, aboard, $"Asked {from} for {balance:N0} credits; the citadel did not say what it paid out.");
            }
            if (aboard == 0)
            {
                return (0, 0, $"{from} paid out nothing of its {balance:N0} credits: {string.Join(" | ", drawn.TakeLast(3))}");
            }
            await planets.LandOnPlanetAsync(agentId, to, cancellationToken).ConfigureAwait(false);
            landed = true;
            IReadOnlyList<string> banked = await planets.DepositCitadelTreasuryAsync(agentId, aboard, cancellationToken).ConfigureAwait(false);
            long moved = aboard;
            aboard = 0;
            await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
            landed = false;
            // Every member reads the corp's reserve from this text. The full stop matters: a number that ends a post is taken
            // for one cut off (corp-a went on counting 43M after 170M came in, 2026-12-26 14:45).
            string now = LastBalance(banked) is { } total ? $"the Treasury has {total:N0}." : "the citadel did not show its new balance.";
            return (moved, 0, $"Moved {moved:N0} credits from {from} to the {to} treasury: {now}");
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            if (landed)
            {
                try
                {
                    await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception leaveException) when (leaveException is not OperationCanceledException)
                {
                    // The caller's note says what failed first; the next step finds the ship's real prompt.
                }
            }
            return (0, aboard, aboard > 0
                ? $"Took {aboard:N0} credits from {from}, not yet banked on {to} ({exception.Message})"
                : $"Left the credits on {from}: {exception.Message}");
        }
    }

    /// <summary>
    /// Banks credits from Command in the planet's sector, once the planet has its guard: the same rule as every other deposit (user: the
    /// treasury must be well defended). Corp-d's CEO banked 10,443,884 on a planet with 24 fighters and left none of its own 64,957, so its
    /// earner's deposit was refused two minutes later (2026-12-27 16:00). Lifts off again whatever happens.
    /// </summary>
    public static async Task<(bool Banked, long? Balance, string Note)> BankAsync(
        IAutonomousPlanetOperations planets, string agentId, string planet, long deposit,
        int guard, int shipFightersToSpare, CancellationToken cancellationToken)
    {
        await planets.LandOnPlanetAsync(agentId, planet, cancellationToken).ConfigureAwait(false);
        try
        {
            if (await planets.LeavePlanetFightersAsync(agentId, guard, shipFightersToSpare, cancellationToken).ConfigureAwait(false) < 0)
            {
                return (false, null, $"Not banked: {planet} could not be brought to {guard:N0} fighters.");
            }
            long? balance = LastBalance(await planets.DepositCitadelTreasuryAsync(agentId, deposit, cancellationToken).ConfigureAwait(false));
            return (true, balance, balance is null
                ? $"Banked {deposit:N0} credits in the {planet} treasury."
                : $"Banked {deposit:N0} credits in the {planet} treasury: the Treasury has {balance:N0}.");
        }
        finally
        {
            await planets.LeavePlanetAsync(agentId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The balance in the citadel's last "You have X credits, and the Treasury has N" line, if any.</summary>
    public static long? LastBalance(IEnumerable<string> lines) =>
        // A post joins the citadel's screens in one line: the first figure there is the balance before the deposit.
        lines.SelectMany(line => TreasuryHas.Matches(line))
            .Select(match => long.TryParse(match.Groups["n"].Value.Replace(",", string.Empty), NumberStyles.None,
                CultureInfo.InvariantCulture, out long balance) ? (long?)balance : null)
            .LastOrDefault(balance => balance is not null);
}

/// <summary>Reading combat text.</summary>
public static class CombatText
{
    /// <summary>
    /// The cargo holds a kill gave back: "You destroyed the ship and salvaged these cargo holds:", then "17 with equipment" and the like. It is
    /// what a furb is measured by (user, 2026-12-29).
    /// </summary>
    public static int SalvagedHolds(IEnumerable<string> lines)
    {
        int holds = 0;
        bool listing = false;
        foreach (string line in lines)
        {
            if (line.Contains("salvaged these cargo holds", StringComparison.OrdinalIgnoreCase))
            {
                listing = true;
            }
            else if (listing && System.Text.RegularExpressions.Regex.Match(line, @"^\s*(?<n>\d+)\s+(with\s|empty)") is { Success: true } held)
            {
                holds += int.Parse(held.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture);
            }
            else if (line.Trim().Length > 0)
            {
                listing = false;
            }
        }
        return holds;
    }

    /// <summary>
    /// Whether a round's text says the enemy ship was destroyed. Our own ship's loss is not that (observed 2026-12-01 21:49:
    /// "For getting blown up, you lost 8354 experience points" and "Ferengi Sereb destroyed your Soyuz Destroyer!!!" were
    /// journaled as "the enemy ship was destroyed").
    /// </summary>
    public static bool EnemyDestroyed(IEnumerable<string> lines)
    {
        string[] text = lines.ToArray();
        if (OurShipDestroyed(text) || Captured(text) ||
            text.Any(line => line.Contains("For getting blown up", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }
        return text.Any(line => line.Contains("destroyed the", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("obliterated the target", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("For defeating this", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("ship explodes", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("blown up", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Whether a round's text says the enemy ship was captured: "The ship is abandoned! Its all yours!" (observed 2026-12-02
    /// 00:51: the Galaxy took Bokton's D'Kora Marauder, and "For defeating this villain" in the same round had it journaled
    /// as destroyed).
    /// </summary>
    public static bool Captured(IEnumerable<string> lines) =>
        lines.Any(line => line.Contains("captur", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("is abandoned", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("all yours", StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a round's text says our own ship was destroyed.</summary>
    public static bool OurShipDestroyed(IEnumerable<string> lines) =>
        lines.Any(line => line.Contains("destroyed your", StringComparison.OrdinalIgnoreCase) ||
                          line.Contains("fled in your Escape Pod", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the round's text says the target warped out. With a known target only a line naming it counts: a corp mate
    /// leaving the sector prints the same words (observed 2026-12-01 12:13: "VORTEXCLIMB warps out of the sector." ended a
    /// capture while Vulcan Sewick sat there with 1,554 fighters).
    /// </summary>
    public static bool TargetWarpedOut(IEnumerable<string> lines, string? targetName)
    {
        string? surname = targetName?.Split(' ', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
        return lines.Any(text =>
            text.Contains("warps out of the sector", StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(surname) || text.Contains(surname, StringComparison.OrdinalIgnoreCase)));
    }
}
