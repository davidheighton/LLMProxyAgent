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
        // A ship row of a sector display, unterminated: "MC Colonial 02 [Owned by]".
        @"\[Owned by\]|" +
        @"^\s*Warps to Sector\(s\)\s*$|" + // half received, before its colon
        // An alien listing's race name before its ships arrive ("Dominion:"), and a Corporate command line before its
        // "(?=Help)?" (both 2026-12-12).
        @"^\s*(?:Borg|Breen|Cardassi(?:an)?|Dominion|Ferengi|Hirogen|Kazon|Klingon|Romulan|Romulen|Species 8472|Vidiians?)\s*:\s*$|" +
        @"^\s*Corporate command \[TL=[\d:]+\]\s*$|" +
        // A planet scan's owner line before the owner's name arrives (a Farm 4 landing, corp-b 2026-12-21, 12 times).
        // "Claimed by:" on a Farm 1 landing (corp-a 2026-12-23 04:54), and the whole line caught before the next one
        // ("Owned by: Meridian Collective [1]", corp-a's CEO landing on Farm 1, 2026-12-23 19:01).
        @"^\s*(?:Owned|Claimed) by:(?:\s+[^?]*)?$|" +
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

    /// <summary>Whether a dialog should wait past this "prompt" rather than give up on it.</summary>
    public static bool MistakenForPrompt(string text) => DataLine.IsMatch(text);
}
