using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>
/// Server text that is data, not a question, even when it reaches a dialog as a prompt: a line can sit unterminated for a
/// moment (a sector display's "Traders : Captain VORTEXCLIMB [1]" before its ", w/ 115,141 ftrs" continuation, an alien
/// listing's "Breen   :", or a corp fighter's "Deployed Fighters Report Sector 19848:" arriving mid-dialog).
/// </summary>
public static class ServerDataLines
{
    private static readonly Regex DataLine = new(
        // The hull line under a ship or pilot: "(Breen Scout)", "in MC Negh'Var R1 (Klingon Negh'Var FlagShip)". Corp-a's 03 lost two
        // holo scans to it (2026-12-26 21:17 and 21:37). "(Y/N)" and "(H)olo" are questions and stay so.
        @"^\s*(?:in [^?]*)?\([A-Z0-9][^()?/]{2,}\)\s*$|" +
        // A ship row of a sector display, unterminated: "MC Colonial 02 [Owned by]".
        @"\[Owned by\]|" +
        @"^\s*Warps to Sector\(s\)\s*$|" + // half received, before its colon
        // An alien listing's race name before its ships arrive ("Dominion:"), and a Corporate command line before its
        // "(?=Help)?" (both 2026-12-12).
        @"^\s*(?:Borg|Breen|Cardassi(?:an)?|Dominion|Ferengi|Hirogen|Kazon|Klingon|Romulan|Romulen|Species 8472|Vidiians?)\s*:\s*$|" +
        @"^\s*Corporate command \[TL=[\d:]+\]\s*$|" +
        // A planet scan's owner line before the owner's name arrives (a Farm 4 landing, corp-b 2026-12-21, 12 times).
        // "Created by:" on a farm landing (corp-b 02, 2026-12-26 18:42).
        // "Claimed by:" on a Farm 1 landing (corp-a 2026-12-23 04:54), and the whole line caught before the next one
        // ("Owned by: Meridian Collective [1]", corp-a's CEO landing on Farm 1, 2026-12-23 19:01).
        @"^\s*(?:Owned|Claimed|Created) by:(?:\s+[^?]*)?$|" +
        // The port upgrade menu's heading ("<Construct Starbase>" then "(Upgrade StarPort)"): the port upgrade dialog stopped
        // on it and corp-a's CEO sat at the menu's "Choice ?" for 12+ minutes (2026-12-24 10:28).
        @"^\s*\(Upgrade StarPort\)\s*$|" +
        // A planet's citadel upgrade in progress, often caught part-way ("Planetary TransWarp Drive under construction, 1 day(s)",
        // corp-a's CEO landing on Farm 1, 2026-12-24 05:05).
        @"^\s*[A-Za-z][A-Za-z ]* under construction,[\sA-Za-z\d().]*$|" +
        // A landing on a planet with a Combat Control citadel: "Active Combat Control system detected:" then "Fighters standing
        // down, landing site cleared". The landing dialog stopped on it and the watchdog lifted off a minute later, on every
        // planet trade landing (corp-a's CEO, 2026-12-24 16:31 and 17:03).
        @"^\s*Active Combat Control system detected:?\s*$|" +
        // A planet's display heading caught before its name ("Planet #85 in sector 4225:", corp-b's CEO landing, 2026-12-23 19:52).
        @"^\s*Planet #\d*(?: in sector \d+:?(?:\s+[^?]*)?)?\s*$|" +
        // The Hardware Emporium's price list redrawn after a purchase ("A  Cargo holds     :", corp-b 2026-12-23 03:29), and a
        // port report's column header before its rows ("Items     Status  Trading % of max OnBoard", corp-a 03:34).
        @"^\s*[A-Z]\s{2,}[A-Za-z][A-Za-z ]*:\s*$|" +
        @"^\s*Items\s+Status\s+Trading\s+% of max\s+OnBoard\s*$|" +
        // StarDock lines caught unterminated (corp-a's member 02, 2026-12-23 05:52 and 05:58): the Emporium's specials heading,
        // and the dock menu's question before its "?".
        @"^\s*Here's a list of some of our specials today:\s*$|" +
        @"^\s*Enter your choice \[[A-Z]\]\s*$|" +
        // A Genesis torpedo purchase stopped on this heading (corp-a's CEO, 2026-12-26 19:17).
        @"^[^A-Za-z]*The Emporium Daily Specials:\s*$|" +
        @"^\s*Commerce report for:?\s*$|" +
        // A port's docking heading and a report row caught before its percentages (corp-a's member 03, 2026-12-23 17:07).
        @"^\s*-=-=-\s+Docking Log\s+-=-=-\s*$|" +
        @"^\s*(?:Fuel Ore|Organics|Equipment)\s+(?:Buying|Selling)\s+[\d,]*\s*$|" +
        @"^\s*You have(?: [\d,]+ credits(?: and [\d,]+ empty cargo holds)?\.?)?\s*$|" + // a port's status line (corp-a 2026-12-23 14:29) // before its date and time (corp-a's member 02, 2026-12-23 06:38)
        @"^\s*(?:(?:Traders|Ships|Fighters|Planets|Ports|Beacon|Mines|Limpets|NavHaz|Federals|Aliens|Warps to Sector\(s\))\s*:" +
        @"|[A-Z][\w']*(?: [A-Z][\w']*)*\s{2,}:" +
        @"|Deployed Fighters Report\b" +
        @"|-{3}\s+\(\d+[KMBT]?\))", // citadel-less planet rows: "---   (0)", "---   (9M)"
        RegexOptions.Compiled);

    private static readonly Regex FighterReport = new(
        @"^\s*(?:Received from|>|Deployed Fighters Report|Fighters? \w+ in sector)|" +
        @"^(?!\s*You\b).*\b(?:destroyed [\d,]+ of|paid the toll of [\d,]+ credits? to) your fighters in sector \d+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Whether the line is news from the corp's fighters elsewhere, never the game's answer to a key. "Vexalax destroyed 1 of your
    /// fighters in sector 23447" was taken for the answer to J, so the dialog ended on an old Command prompt and corp-a 03 sat at
    /// "jettison all cargo? (Y/N)" until the game dropped it 24 minutes later (2026-12-26 17:32).
    /// </summary>
    public static bool IsFighterReport(string text) => FighterReport.IsMatch(text);

    /// <summary>
    /// The last lines of the game's own reply, for a message about it. With a rival crossing the corp's fighters, their reports pushed
    /// "potentially hazardous to place more than" out of a refused Genesis launch, so the full site was not seen as full and corp-b's 02
    /// tried it again (2026-12-26 18:45).
    /// </summary>
    public static IEnumerable<string> LastOfReply(IEnumerable<string> lines, int count) =>
        lines.Select(line => line.Trim()).Where(line => line.Length > 0 && !IsFighterReport(line)).TakeLast(count);

    /// <summary>
    /// Whether fighters may not be placed here: sectors 1-10, and any sector the game shows "in The Federation" (StarDock). Corp-a's new
    /// defender took "home" fighters while at StarDock, and the Intrepid destroyed 10% of its fighters and of its holds, twice
    /// (2026-12-26 20:04 and 20:20).
    /// </summary>
    public static bool FederationSpace(int? sector, IEnumerable<string> lines) =>
        sector is >= 1 and <= 10 ||
        sector is { } here && lines.Any(line => Regex.IsMatch(line, $@"^\s*Sector\s*:\s*{here} in The Federation\b"));

    /// <summary>Whether a dialog should wait past this "prompt" rather than give up on it.</summary>
    /// <summary>
    /// Whether prompts that arrived together are only the command prompt shown again (perhaps after a port's "nothing to trade" notice).
    /// The server is then back at Command: nothing competes for an answer (corp-f's steal ship failed five finished trades this way in
    /// half an hour, 2026-12-30 16:14-16:44).
    /// </summary>
    public static bool OnlyCommandAgain(IReadOnlyList<string> prompts) =>
        prompts.Count > 1 && IsCommand(prompts[^1]) &&
        prompts.All(prompt => IsCommand(prompt) || prompt.TrimStart().StartsWith("You don't have anything they want", StringComparison.Ordinal));

    private static bool IsCommand(string prompt) => prompt.TrimStart().StartsWith("Command [", StringComparison.Ordinal);

    public static bool MistakenForPrompt(string text) => DataLine.IsMatch(text);
}
