namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>How the corp treats players of other corporations; the CEO switches it.</summary>
public enum RivalPosture
{
    /// <summary>Fight back only: a rival ship that attacked us or our planets, when our fighters clearly outnumber its own.</summary>
    Defensive,

    /// <summary>Also take a rival ship in our way when our fighters outnumber its own by a wide margin; never its planets or home sector.</summary>
    Opportunistic,

    /// <summary>Press the rival: ships at a modest margin, and its planets and home sector when our fighters double their defenses.</summary>
    War
}

/// <summary>What a rival target is: another corp's ship, or fixed defenses (a planet or a fighter-held home sector).</summary>
public enum RivalTargetKind
{
    Ship,
    FixedDefense
}

/// <summary>
/// The corp's rules for other players. Other corporations are other players: nothing here knows or cares who runs them. The
/// CEO's strategist asks for a posture; <see cref="Choose"/> keeps the choice inside guardrails, and <see cref="MayEngage"/> is
/// the question every attack routine asks before it fires.
/// </summary>
public static class RivalDoctrine
{
    public static readonly TimeSpan MinimumDwell = TimeSpan.FromMinutes(30);
    public const long WarMinimumTreasury = 50_000_000;
    public const long MinimumFightersToEngage = 1_000;
    public const double DefensiveMargin = 1.5;
    public const double OpportunisticMargin = 3.0;
    public const double WarShipMargin = 1.5;
    public const double WarFixedDefenseMargin = 2.0;

    public static RivalPosture? Parse(string? text) =>
        Enum.TryParse(text?.Trim(), ignoreCase: true, out RivalPosture posture) && Enum.IsDefined(posture) ? posture : null;

    /// <summary>
    /// The posture after the strategist's request. A change waits out <see cref="MinimumDwell"/> since the last one; war is
    /// reached only from opportunistic (never in one step from defensive) and only while the treasury can replace losses;
    /// the corp drops back from war at once when the treasury falls below the same line.
    /// </summary>
    public static RivalPosture Choose(RivalPosture current, RivalPosture? requested, DateTimeOffset changedAt, DateTimeOffset now, long? treasury)
    {
        if (current == RivalPosture.War && (treasury ?? 0) < WarMinimumTreasury)
        {
            return RivalPosture.Opportunistic;
        }
        if (requested is not { } wanted || wanted == current || now - changedAt < MinimumDwell)
        {
            return current;
        }
        if (wanted == RivalPosture.War && (current != RivalPosture.Opportunistic || (treasury ?? 0) < WarMinimumTreasury))
        {
            return current;
        }
        return wanted;
    }

    /// <summary>
    /// Whether a fight with a rival target is allowed now. <paramref name="provoked"/> is true when the target attacked us or
    /// our planets first.
    /// </summary>
    public static bool MayEngage(RivalPosture posture, RivalTargetKind kind, long ourFighters, long theirFighters, bool provoked)
    {
        if (ourFighters < MinimumFightersToEngage)
        {
            return false;
        }
        return (posture, kind) switch
        {
            (RivalPosture.Defensive, RivalTargetKind.Ship) => provoked && Outnumbers(ourFighters, theirFighters, DefensiveMargin),
            (RivalPosture.Opportunistic, RivalTargetKind.Ship) =>
                Outnumbers(ourFighters, theirFighters, provoked ? DefensiveMargin : OpportunisticMargin),
            (RivalPosture.War, RivalTargetKind.Ship) => Outnumbers(ourFighters, theirFighters, WarShipMargin),
            (RivalPosture.War, RivalTargetKind.FixedDefense) => Outnumbers(ourFighters, theirFighters, WarFixedDefenseMargin),
            _ => false
        };
    }

    private static bool Outnumbers(long ours, long theirs, double margin) => ours >= theirs * margin;
}
