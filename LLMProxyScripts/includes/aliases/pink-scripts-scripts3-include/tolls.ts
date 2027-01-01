# Another corporation's toll fighters (user, 2026-12-28): attacked, unless the CEOs have agreed on a truce. The agent keeps the numbers of the
# corporations we have a truce with in the parameter TRUCE of sector 1, as ",2,5,". The same rule stands in RivalTolls.cs.

# At the "Fighters: 1 (belong to Corp#2, ...) [Toll]" line.
:Owner
getText CURRENTLINE $corp "Corp#" ","
return

# At the "You have to destroy the fighters to remain" line: there is no toll to pay. A truce partner's guard is left alone, and the ship goes back
# where it came from ($peace is then above 0). Corp-e's CEO destroyed a corp-f fighter at its own farm and ended the truce (2026-12-29 01:42).
:Guard
setVar $peace 0
if ($corp > 0)
getSectorParameter 1 "TRUCE" $truces
setVar $seek "," & $corp & ","
getWordPos $truces $peace $seek
end
if ($peace > 0)
send "r"
else
send "a9999*"
end
return

# At the "You have to destroy the fighters or pay their toll" line. Aliens and lone players are paid, as before.
:Answer
if ($corp = 0)
setVar $paid 1
send "py"
return
end
setTextLineTrigger TollOdds :TollOdds "vs. theirs:"
pause
:TollOdds
getWord CURRENTLINE $ours 3
stripText $ours ","
getWord CURRENTLINE $theirs 6
stripText $theirs ","
getSectorParameter 1 "TRUCE" $truces
setVar $peace 0
setVar $seek "," & $corp & ","
getWordPos $truces $peace $seek
setVar $need $theirs
multiply $need 3
add $need 10
if ($peace > 0) or ($theirs > 100) or ($ours < $need)
setVar $paid 1
send "py"
else
setVar $wave $theirs
multiply $wave 3
add $wave 50
if ($wave > $ours)
setVar $wave $ours
end
send "a" $wave "*"
end
return
