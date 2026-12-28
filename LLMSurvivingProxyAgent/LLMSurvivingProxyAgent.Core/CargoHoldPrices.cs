namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// What cargo holds cost at StarDock and Class 0 ports in Game X: 247 credits and 20 more for each hold already aboard, on every hull seen
/// (1,047 at 40 holds, 2,247 at 100; 82 holds on a ship with 12 cost 106,354, 2026-12-27).
/// </summary>
public static class CargoHoldPrices
{
    public const int StepPerHold = 20;

    /// <summary>The price of this many holds when the next one costs <paramref name="nextHoldCost"/>.</summary>
    public static long Total(int nextHoldCost, int holds) =>
        holds <= 0 ? 0 : (long)holds * nextHoldCost + (long)StepPerHold * holds * (holds - 1) / 2;

    /// <summary>The most holds the budget pays for, up to the number the hull still takes.</summary>
    public static int Affordable(int nextHoldCost, int available, long budget)
    {
        int holds = 0;
        while (holds < available && Total(nextHoldCost, holds + 1) <= budget)
        {
            holds++;
        }
        return holds;
    }

    /// <summary>The credits at which a trading ship short of holds leaves its trade to buy them.</summary>
    public const long TripCredits = 200_000;

    /// <summary>
    /// Whether a ship makes a trip for holds: under three quarters of its hull's. From 40 holds to a Courier's 125 costs 160,000 credits, which a
    /// new corp's trader earns back in minutes; corp-d's three earned about 80,000 a minute on 40 holds and would never have stopped to buy more
    /// (2026-12-27 09:58).
    /// </summary>
    public static bool WorthATrip(long credits, int? holds, int maxHolds) =>
        credits >= TripCredits && holds is { } aboard && aboard < maxHolds * 3 / 4;
}
