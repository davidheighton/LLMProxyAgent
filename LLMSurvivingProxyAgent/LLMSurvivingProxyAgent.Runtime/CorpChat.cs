using System.Globalization;
using System.Text;

namespace LLMSurvivingProxyAgent.Runtime;

/// <summary>
/// Corp chatter on the private sub-space channel (user, 2026-11-27): the corp coordinates on its message bus, and the
/// member that posts something worth hearing also says it on the radio, so the clients' comms windows show the corp
/// at work. Only bus posts a corp mate would talk about become chat; bookkeeping posts stay silent.
/// </summary>
public static class CorpChat
{
    /// <summary>The game takes one line of plain text; keep well under the 200-character input limit.</summary>
    public const int MaximumLength = 160;

    /// <summary>
    /// Whether a queued line announces the hunt of this alien, so it is dropped once the alien is beaten: "Hunting: Captain Lous" went out 95
    /// seconds after corp-a's pilot had captured it (2026-12-27 04:25).
    /// </summary>
    public static bool AnnouncesHuntOf(string line, string alien) =>
        line.StartsWith("Hunting: ", StringComparison.Ordinal) && AutonomousTestWorker.SightingIsOf("0|" + line["Hunting: ".Length..], alien);

    /// <summary>The chat line for a bus post, or null when it is not worth saying.</summary>
    public static string? Line(string kind, string body, Func<string, string> nameOf)
    {
        string[] parts = body.Split('|');
        string? line = kind switch
        {
            "role" when parts is [var member, var role] => $"{nameOf(member)}, you're on {RoleDuty(role)}.",
            // Only a bundle beyond the role's defaults is news: the strongest combat hull's pilot made Flagger.
            "duties" when parts is [var member, var role, var list] &&
                          CorpDuties.Parse(list).Except(CorpDuties.DefaultBundle(role)).Any() =>
                $"{nameOf(member)}, you're {CorpDuties.Format(CorpDuties.Parse(list))}: you fly the corp's biggest stick.",
            "fleet" when parts is [var member, var ship, ..] && ship.Length > 0 =>
                $"{nameOf(member)}, your ship is the {ship}" + (parts.Length > 2 && Reason(parts[2]) is { } why ? $": {why}." : "."),
            "threat" when parts is [var sector, var who] => $"Heads up: {who} in sector {sector}. Keep clear unless you outgun it.",
            "villain" when parts is [var sector, _, var name, var hull, var fighters] =>
                $"Hunting: {name} ({hull}, {Thousands(fighters)} fighters) at sector {sector}.",
            "colonize" => "Taking a colonist run out for the home farms.",
            "colonize-full" => "Home farms and the Organics reservoir are full; colonizing pauses for six hours.",
            "defense" => body.Replace("Home defense:", "Home defense update:", StringComparison.Ordinal),
            "ship-odds" when body.Split(';') is [var hull, var odds, var killed] =>
                $"Fought a {hull}: {Thousands(killed)} of its fighters down, its defense works out to {odds}:1.",
            "upgrade" => body,
            "soyuz" => "I'm taking the corp's capture ship, the Soyuz.",
            "distress" when parts is [_, var at, var alien, var hull, var count] =>
                $"Mayday! {alien} ({hull}, {Thousands(count)} fighters) in sector {at}. Beacon down, sheltering in port - capture crew, come get it!",
            "distress-arrived" when parts is [var whom, var at] => $"Capture crew on scene in sector {at} for {nameOf(whom)}. Interdictor on.",
            "distress-failed" when parts is [var whom, var why] => $"Can't answer {nameOf(whom)}'s call: {why}.",
            "swap-need" when parts is [_, var at, _, _, var why] => $"Beacon down in sector {at}: bring me a fresh trade ship ({why}).",
            "swap-ack" when parts is [var whom] => $"{nameOf(whom)}, a fresh ship is on its way to your beacon.",
            "swap-ready" when parts is [var whom, var at, var spare] => $"{nameOf(whom)}, {spare} is waiting for you in sector {at}. Hop aboard.",
            "swap-done" when parts is [_, var old, var given] => $"Moved into the fresh ship and sent {Thousands(given)} credits home. {old} is all yours.",
            "spare" when parts is [var spare, var at, "ready"] => $"{spare} is stocked and ready at home (sector {at}).",
            "yard" when parts is [var ship, var at, var hull] => $"Bringing {ship} ({hull}) home from sector {at}.",
            "escort-need" when parts is [_, var at, var to, var where, ..] =>
                $"Need an escort: beacon down in sector {at}, bound for {where} {to}. Holding position.",
            "escort-ack" when parts is [var whom] => $"On my way to you, {nameOf(whom)}. Hold at your beacon.",
            "escort-done" when parts is [var whom, var to] => $"{nameOf(whom)} delivered to sector {to}. Releasing the tow.",
            "handover" when parts is [_, var whom, var given] && given != "0" =>
                $"Thanks for the lift, {nameOf(whom)}. Sent {Thousands(given)} credits with you for the treasury.",
            "strike" when parts is [_, var at, var target, var alien, var ship, var fighters, var whom, var leave] =>
                $"{nameOf(whom)}, strike on {alien} ({ship}, {Thousands(fighters)} fighters) in sector {target}. Meet me in {at}; wear it down to {Thousands(leave)} and I take the rest.",
            "strike-ready" => "In position. Say when.",
            "strike-go" => "Go go go!",
            "strike-softened" when parts is [_, var left] => $"Salvos done, {Thousands(left)} fighters left on it. It's yours.",
            "prize" when parts is [var at, var alien, var ship] =>
                $"Holding {alien}'s {ship} in sector {at}, no fighters left. I can't read its shields: come and take it.",
            "prize-answer" when parts is [var whom, _] => $"With you, {nameOf(whom)}. Reading its shields now.",
            "strike-cancel" when parts is [_, var why] => $"Strike called off: {why}.",
            "escort-cancel" when parts is [var whom, var why] => $"Escort for {nameOf(whom)} called off: {why}.",
            "colonize-claim" => null,
            // The CEO strategist's word to the corp (Phase 2).
            "strategy" when CorpStrategist.Decode(body) is { Message: { } said } => said,
            _ => null
        };
        return line is null ? null : Clean(line);
    }

    private static string RoleDuty(string role) => role switch
    {
        CorpFleetPlanner.RoleOps => "CEO + XO + Intel: operations at home",
        CorpFleetPlanner.RoleCapturer or "hunter" => "Hunter + Capper: bring us an alien ship",
        CorpFleetPlanner.RoleDefender => "Flagger + Killer: guard home and destroy threats",
        CorpFleetPlanner.RoleColonizer => "Colonizer + Builder: grow the home farms",
        CorpFleetPlanner.RoleEarner => "Trader + Gridder: trade and bank the profits",
        _ => $"{role} duty"
    };

    /// <summary>The planner's reason, shortened to its first clause.</summary>
    private static string? Reason(string reason)
    {
        string first = reason.Split(';')[0].Split(": ")[0].Trim();
        return first.Length is > 0 and <= 100 ? first : null;
    }

    private static string Thousands(string number) =>
        long.TryParse(number.Replace(",", string.Empty), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
            ? value.ToString("N0", CultureInfo.InvariantCulture)
            : number;

    /// <summary>Plain printable ASCII only (the game's text input), trimmed to the chat length.</summary>
    public static string Clean(string text)
    {
        var clean = new StringBuilder(text.Length);
        foreach (char character in text)
        {
            clean.Append(character is >= ' ' and <= '~' && character is not '|' ? character : ' ');
        }
        string result = clean.ToString().Trim();
        while (result.Contains("  ", StringComparison.Ordinal))
        {
            result = result.Replace("  ", " ", StringComparison.Ordinal);
        }
        return result.Length <= MaximumLength ? result : result[..(MaximumLength - 3)].TrimEnd() + "...";
    }

    /// <summary>Joins queued lines into one transmission while they fit (the radio is one line per message).</summary>
    public static (string Message, int Used) Combine(IReadOnlyList<string> queued)
    {
        if (queued.Count == 0)
        {
            return (string.Empty, 0);
        }
        string message = queued[0];
        int used = 1;
        while (used < queued.Count && message.Length + 3 + queued[used].Length <= MaximumLength)
        {
            message += " / " + queued[used];
            used++;
        }
        return (message, used);
    }
}
