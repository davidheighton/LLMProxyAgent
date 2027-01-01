using System.Globalization;
using System.Text.RegularExpressions;

namespace LLMSurvivingProxyAgent.Core;

/// <summary>What one run of the sell-steal-move script did.</summary>
/// <param name="Earned">Credits between the first docking and the last sale.</param>
public sealed record SellStealMoveResult(int Steals, int Holds, int? LastStealSector, int? BustedAt, string End, long Earned = 0, int? ShortAt = null);

/// <summary>
/// The loop of SupG's World SSM 2.0 (trading-cashing/supgworldssm20.ts; user, 2026-12-28) between two neighbouring ports that buy Equipment: sell,
/// steal it back, move, again. The agent picks the pair from its map, so the script's own search is left out, and so are three things that do harm
/// here: its busts were saved under one name and looked up under another, it upgraded a port with an empty dock (+60 alignment in Game X), and after
/// a bust it flew to a Class 0 port on its own. It sells before it steals, so that the load it brings fills the dock.
/// </summary>
public static class SellStealMoveScript
{
    public static string FileName(string agentId) => $"sell-steal-move-{agentId}.ts";

    /// <summary>
    /// With two ship numbers it is SST (user, 2026-12-28): each port has a ship of ours, and beaming to the other one takes the place of the move.
    /// Once a load as large as the ship may steal has gone through, the answers are typed ahead: the dock then holds what was just sold, so the only
    /// open question is a bust. Each wait for a prompt costs 0.13 s, and there were eight of them in a steal of 1.31 s.
    /// </summary>
    public static string Build(int first, int second, int holds, int steals, string resultsPath, string truceCorps = "", int firstShip = 0, int secondShip = 0,
        int viaFirst = 0, int viaSecond = 0)
    {
        bool transports = firstShip > 0 || secondShip > 0;
        // Two warps apart: the sector between, on the way to the first port and to the second. Each warp is its own move, so tolls and guards
        // are met as between neighbours. Adjacent pairs run out: 277 busted ports left corp-e's 02 none (2026-12-30).
        if (transports && (viaFirst > 0 || viaSecond > 0))
        {
            throw new ArgumentException("A transport needs no sector between.", nameof(viaFirst));
        }
        if (transports && (firstShip < 1 || secondShip < 1 || firstShip == secondShip))
        {
            throw new ArgumentException("Selling, stealing and transporting needs two different ships.", nameof(secondShip));
        }
        ArgumentOutOfRangeException.ThrowIfLessThan(first, 11);
        ArgumentOutOfRangeException.ThrowIfLessThan(second, 11);
        ArgumentOutOfRangeException.ThrowIfLessThan(holds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(steals, 1);
        if (resultsPath.AsSpan().ContainsAny('"', '*', '\n'))
        {
            throw new ArgumentException("The path cannot stand in a script.", nameof(resultsPath));
        }
        return string.Create(CultureInfo.InvariantCulture, $"""
            # Written by the agent for each run; after SupG's World SSM 2.0.
            reqRecording
            logging off
            cutText CURRENTLINE $location 1 12
            setVar $results "{resultsPath}"
            setVar $port[1] {first}
            setVar $port[2] {second}
            setVar $holds {holds}
            setVar $left {steals}
            setVar $at 1
            setVar $go[1] "{(transports ? $"x{firstShip}*q*" : $"m{(viaFirst > 0 ? viaFirst : first)}*")}"
            setVar $go[2] "{(transports ? $"x{secondShip}*q*" : $"m{(viaSecond > 0 ? viaSecond : second)}*")}"
            setVar $mid[1] {viaFirst}
            setVar $mid[2] {viaSecond}
            setVar $on[1] "m{first}*"
            setVar $on[2] "m{second}*"
            setVar $via 0
            setVar $take 0
            setVar $loaded[1] 0
            setVar $loaded[2] 0
            setVar $over 0
            setVar $behind 0
            setVar $last 0
            setVar $truces "{truceCorps}"
            # A line of the message switch may stand where the prompt was (corp-f, 2026-12-28 15:58): ask for a new prompt, do not halt.
            if ($location <> "Command [TL=")
              setDelayTrigger late :late 20000
              setTextTrigger ready :sell "Command [TL="
              send "*"
              pause
            end

            :sell
            killAllTriggers
            if ($over = 1)
              goto :out
            end
            # Which hold is sold: the one just moved, or the one waiting in the ship at this port.
            setVar $aboard {(transports ? "$loaded[$at]" : "$take")}
            setVar $typed 0
            setVar $empty 0
            setVar $here "]:[" & $port[$at] & "]"
            setDelayTrigger late :late 20000
            setTextLineTrigger docked :selling "Commerce report for"
            if ($aboard > 0) and ($aboard = $holds)
              setVar $typed 2
              send "pt**"
            else
              send "pt"
            end
            pause

            # A trigger that fired on a prompt keeps the rest of that line from firing another, so a prompt is never answered twice.
            :selling
            killAllTriggers
            setDelayTrigger late :late 20000
            setTextTrigger sellq :sellq "do you want to sell ["
            setTextTrigger buyq :buyq "do you want to buy ["
            setTextTrigger offer :offer "Your offer ["
            setTextLineTrigger purse :purse "empty cargo holds"
            setTextTrigger undocked :steal $here
            pause

            :purse
            getWord CURRENTLINE $credits 3
            stripText $credits ","
            getWord CURRENTLINE $empty 6
            write $results "credits " & $credits
            goto :selling

            :sellq
            :offer
            if ($typed > 0)
              subtract $typed 1
            else
              send "*"
            end
            goto :selling

            :buyq
            send "0*"
            goto :selling

            :steal
            killAllTriggers
            setVar $next 1
            if ($at = 1)
              setVar $next 2
            end
            setVar $ahead 0
            setDelayTrigger late :late 20000
            if ($aboard > 0) and ($aboard = $holds) and ($empty >= $holds)
              setVar $take $holds
              # Now and then the dock shows one hold less than was just sold, and the steal is refused. Unanswered, that cost six runs their
              # last two minutes each (2026-12-28 22:28-22:45).
              setTextLineTrigger short :short "There aren't that many holds"
              setTextLineTrigger success :success "Success!"
              setTextLineTrigger caught :caught "Busted!"
              if ($left > 1)
                setVar $ahead 1
                send "pr*s3" $take "*" $go[$next]
              else
                send "pr*s3" $take "*"
              end
              pause
            end
            setTextLineTrigger ondock :ondock "Equipment  Buying"
            setTextLineTrigger caught :caught "Busted!"
            send "pr*s"
            pause

            :ondock
            getWord CURRENTLINE $take 4
            stripText $take ","
            if ($take > $holds)
              setVar $take $holds
            end
            # Other cargo takes holds too. With 8 Fuel Ore aboard "100" was typed where 92 fit: the game kept "10", and the pilot stole ten holds at
            # a time for four runs (corp-e's 03, 2026-12-29 01:03-01:11).
            if ($empty > 0) and ($take > $empty)
              setVar $take $empty
            end
            killAllTriggers
            setDelayTrigger late :late 20000
            setTextLineTrigger caught :caught "Busted!"
            setTextTrigger which :which "Which product?"
            pause

            :which
            killAllTriggers
            # Empty here because the other dock kept its load: go and take that one.
            if ($take < 1) and ($behind = 1)
              setVar $behind 0
              setVar $loaded[$at] 0
              setDelayTrigger late :late 20000
              setTextTrigger stolen :stolen $here
              send "q"
              pause
            end
            if ($take < 1)
              setVar $why "dry"
              send "q"
              goto :leave
            end
            setDelayTrigger late :late 20000
            setTextLineTrigger short :short "There aren't that many holds"
            setTextLineTrigger success :success "Success!"
            setTextLineTrigger caught :caught "Busted!"
            send "3" $take "*"
            pause

            # Nothing was taken: the load stays on this dock. On to the next port, whose move may be typed already.
            :short
            killAllTriggers
            setVar $take 0
            setVar $loaded[$at] 0
            setVar $behind 1
            write $results "short " & $port[$at]
            # The other port is where the last steal went through, and a second one there running is an automatic bust: 195 of the
            # 856 busts of 2026-12-30 followed a refusal this way. The run ends; the next one takes another pair.
            if ($port[$next] = $last)
              setVar $why "short"
              if ($ahead = 1)
                setVar $over 1
                setVar $at $next
                goto :leg
              end
              goto :leave
            end
            if ($ahead = 1)
              setVar $at $next
              goto :leg
            end
            setDelayTrigger late :late 20000
            setTextTrigger stolen :stolen $here
            pause

            :success
            killAllTriggers
            write $results "steal " & $port[$at] & " " & $take
            setVar $last $port[$at]
            setVar $loaded[$at] $take
            subtract $left 1
            if ($ahead = 1)
              setVar $at $next
              goto :leg
            end
            setDelayTrigger late :late 20000
            setTextTrigger stolen :stolen $here
            pause

            :stolen
            killAllTriggers
            if ($left < 1)
              write $results "end done"
              halt
            end
            setVar $at $next
            setVar $here "]:[" & $port[$at] & "]"
            if ($mid[$at] > 0)
              setVar $via 1
              setVar $here "]:[" & $mid[$at] & "]"
            end
            setDelayTrigger late :late 20000
            setTextLineTrigger moving :moving "{(transports ? "<Transport to Ship>" : "<Move>")}"
            send $go[$at]
            pause

            # The move is typed already: what to wait for is the sector between, when there is one.
            :leg
            setVar $here "]:[" & $port[$at] & "]"
            if ($mid[$at] > 0)
              setVar $via 1
              setVar $here "]:[" & $mid[$at] & "]"
            end

            :moving
            setVar $theirs 999999
            setVar $ours 0
            setVar $corp 0

            :arriving
            killAllTriggers
            setDelayTrigger late :late 20000
            setTextTrigger arrived :arrived $here
            setTextLineTrigger owner :owner "(belong to Corp#"
            setTextLineTrigger count :count "vs. theirs:"
            setTextTrigger toll :toll "Option? (A,D,I,R,P"
            setTextTrigger guarded :guarded "Option? (A,D,I,R,?"
            setTextTrigger guarded2 :guarded "Option? (A,D,I,R,S"
            setTextTrigger mined :mined "Avoid this sector"
            setTextTrigger avoided :avoided "Do you really want to warp there"
            pause

            :arrived
            if ($via = 0)
              goto :sell
            end
            killAllTriggers
            setVar $via 0
            setVar $here "]:[" & $port[$at] & "]"
            send $on[$at]
            goto :moving

            :owner
            getText CURRENTLINE $corp "Corp#" ","
            goto :arriving

            :count
            getWord CURRENTLINE $ours 3
            stripText $ours ","
            getWord CURRENTLINE $theirs 6
            stripText $theirs ","
            goto :arriving

            # The rule of RivalTolls: another corporation's post is attacked, unless the CEOs have a truce.
            :toll
            if ($theirs > {RivalTolls.LargestPost})
              goto :guarded
            end
            killAllTriggers
            setVar $peace 0
            setVar $seek "," & $corp & ","
            getWordPos $truces $peace $seek
            setVar $need $theirs
            multiply $need 3
            add $need 10
            if ($corp > 0) and ($peace = 0) and ($ours >= $need)
              setVar $wave $theirs
              multiply $wave 3
              add $wave 50
              if ($wave > $ours)
                setVar $wave $ours
              end
              setDelayTrigger late :late 20000
              setTextTrigger howmany :howmany "How many fighters do you wish to use"
              send "a"
              pause
            end
            setDelayTrigger late :late 20000
            setTextTrigger pay :pay "Do you want to pay it"
            send "p"
            pause

            :pay
            killAllTriggers
            send "y"
            goto :moving

            :howmany
            killAllTriggers
            send $wave "*"
            goto :moving

            # A sector marked to be avoided: unanswered, corp-e's CEO sat two minutes at the question (2026-12-30 02:30). Stay out.
            :avoided
            killAllTriggers
            setVar $why "avoided"
            send "n"
            goto :leave

            :mined
            send "n"
            goto :moving

            :guarded
            killAllTriggers
            setVar $why "guarded"
            send "r"
            goto :leave

            :caught
            killAllTriggers
            write $results "bust " & $port[$at]
            setVar $why "busted"
            # The way to the next port is typed already: see it through, a toll fighter may ask there.
            if ($ahead = 1)
              setVar $over 1
              setVar $at $next
              goto :leg
            end
            goto :leave

            :leave
            killAllTriggers
            setDelayTrigger late :late 20000
            setTextTrigger out :out "Command [TL="
            # The sector it falls back to may have its own toll fighter.
            setTextTrigger owed :owed "Option? (A,D,I,R,P"
            pause

            :owed
            killAllTriggers
            setDelayTrigger late :late 20000
            setTextTrigger pays :pays "Do you want to pay it"
            send "p"
            pause

            :pays
            send "y"
            goto :leave

            :out
            killAllTriggers
            write $results "end " & $why
            halt

            :late
            killAllTriggers
            write $results "end late"
            halt

            """).ReplaceLineEndings("\r\n");
    }

    /// <summary>Reads the lines the script left; a run that was stopped has no "end".</summary>
    public static SellStealMoveResult Read(IEnumerable<string> lines)
    {
        int steals = 0, holds = 0;
        int? last = null, busted = null, dry = null;
        long? before = null, after = null;
        string end = "stopped";
        foreach (string line in lines)
        {
            Match steal = Regex.Match(line, @"^steal (?<sector>\d+) (?<holds>\d+)\s*$");
            if (steal.Success)
            {
                steals++;
                holds += int.Parse(steal.Groups["holds"].Value, CultureInfo.InvariantCulture);
                last = int.Parse(steal.Groups["sector"].Value, CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("bust ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(5).Trim(), out int at))
            {
                busted = at;
            }
            else if (line.StartsWith("short ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(6).Trim(), out int refused))
            {
                dry = refused;
            }
            else if (line.StartsWith("credits ", StringComparison.Ordinal) && long.TryParse(line.AsSpan(8).Trim(), out long credits))
            {
                before ??= credits;
                after = credits;
            }
            else if (line.StartsWith("end ", StringComparison.Ordinal))
            {
                end = line[4..].Trim();
            }
        }
        return new SellStealMoveResult(steals, holds, last, busted, end, (after ?? 0) - (before ?? 0), dry);
    }
}
