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

    /// <summary>The chat line for a bus post, or null when it is not worth saying.</summary>
    public static string? Line(string kind, string body, Func<string, string> nameOf)
    {
        string[] parts = body.Split('|');
        string? line = kind switch
        {
            "role" when parts is [var member, var role] => $"{nameOf(member)}, you're on {RoleDuty(role)}.",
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
            "escort-need" when parts is [_, var at, var to, var where, ..] =>
                $"Need an escort: beacon down in sector {at}, bound for {where} {to}. Holding position.",
            "escort-ack" when parts is [var whom] => $"On my way to you, {nameOf(whom)}. Hold at your beacon.",
            "escort-done" when parts is [var whom, var to] => $"{nameOf(whom)} delivered to sector {to}. Releasing the tow.",
            "escort-cancel" when parts is [var whom, var why] => $"Escort for {nameOf(whom)} called off: {why}.",
            "colonize-claim" => null,
            _ => null
        };
        return line is null ? null : Clean(line);
    }

    private static string RoleDuty(string role) => role switch
    {
        CorpFleetPlanner.RoleOps => "operations at home",
        CorpFleetPlanner.RoleCapturer or "hunter" => "capture duty: bring us an alien ship",
        CorpFleetPlanner.RoleDefender => "defense: guard home and destroy threats",
        CorpFleetPlanner.RoleColonizer => "colonizing the home farms",
        CorpFleetPlanner.RoleEarner => "earning: trade and bank the profits",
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
