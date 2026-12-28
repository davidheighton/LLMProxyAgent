:Colonise
sys_check
  
if ($FastStart)
goto :colo
end
  
setVar $Cycles 0
setVar $TerraColonists 999999
  
send "d"
gosub :PlanetInfo~PlanetInfo
  
setVar $targetID $PlanetInfo~ID
setVar $sector $PlanetInfo~Sector
setVar $full[1] $PlanetInfo~FullFuel
setVar $full[2] $PlanetInfo~FullOrg
setVar $full[3] $PlanetInfo~FullEquip
setVar $colo[1] $PlanetInfo~ColoFuel
setVar $colo[2] $PlanetInfo~ColoOrg
setVar $colo[3] $PlanetInfo~ColoEquip
setVar $fuel $PlanetInfo~Amount[1]
  
gosub :PlayerInfo~InfoQuick
  
setVar $credits $PlayerInfo~Credits
setVar $align $PlayerInfo~Align
setVar $holds $PlayerInfo~Holds
setVar $planetScanner $PlayerInfo~PlanetScanner
  
if ($PlayerInfo~TWarp = 0)
setVar $Method 0
end
  
  
if ($FuelSource = "P")
setVar $PortCheck "cr*q"
else
setVar $PortCheck ""
end
  
send "qid" $PortCheck "cf*1*f1*" $sector "*ql" $targetID "*"
    
if ($FuelSource = "P")
setTextLineTrigger getPortFuel :getPortFuel "Fuel Ore  "
end
  
setTextLineTrigger getTPW :getTPW "Turns to Warp  :"
setTextLineTrigger getTurns :getTurns "Turns left     :"
setTextLineTrigger getDistance1 :getDistance1 " to sector 1 is:"
setTextLineTrigger getDistance2 :getDistance2 ") from sector 1 to sector"
pause
  
:getPortFuel
getWord CURRENTLINE $portFuel 4
pause
  
:getTPW
getWord CURRENTLINE $TPW 5
pause
  
:getTurns
getWord CURRENTLINE $Turns 4
  
if ($Turns = "Unlimited")
setVar $Turns 99999999
end
pause
    
:getDistance1
getWord CURRENTLINE $distance1 4
stripText $distance1 "("
pause
    
:getDistance2
getWord CURRENTLINE $distance2 4
stripText $distance2 "("
waitOn "Planet command (?=help)"
if ($Method <> "0")
if ($align < 1000)
setVar $Result "9"
return
end
if (SECTOR.FIGS.OWNER[$sector] <> "belong to your Corp") and (SECTOR.FIGS.OWNER[$sector] <> "yours")
setVar $Result "10"
return
end
end
  
if ($Method = "0")
setVar $pickup 0
setVar $fuelNeeded 0
setVar $turnsPerCycle (($distance1 + $distance2) * $TPW + 1)
setVar $colosPerCycle $holds
setVar $fuelSource "0"
elseif ($Method = "1")
setVar $pickup (($distance1 + $distance2) * 3)
setVar $fuelNeeded $pickup
setVar $turnsPerCycle ($TPW * 2 + 2)
setVar $colosPerCycle ($holds - $distance2 * 3)
elseif ($Method = "2")
setVar $pickup ($distance2 * 3)
setVar $fuelNeeded ($distance1 * 10 + $pickup)
setVar $turnsPerCycle ($TPW + 3)
setVar $colosPerCycle ($holds - $distance2 * 3)
end
  
:colo
  
if ($full[$Category]) and ($Overload = 0)
setVar $Result "0"
return
end
if ($Cycles >= $CycleLimit) and ($CycleLimit > 0)
setVar $Result "3"
return
end
  
if (($Turns - $turnsPerCycle) <= $TurnLimit)
setVar $Result "4"
return
end
if ($FuelSource = "P")
    
if ($portFuel < $fuelNeeded)
setVar $Result "2"
return
end
if ($credits < 5000)
setVar $Result "6"
return
end
    
subtract $portFuel $fuelNeeded
elseif (($FuelSource = "T") or ($FuelSource = $targetID)) and ($fuel < $fuelNeeded)
setVar $Result "2"
return
elseif ($FuelSource <> "0")
if ($FuelSource = "T")
send "d"
else
send "ql" $FuelSource "*"
end
gosub :PlanetInfo~PlanetInfo
setVar $fuel $PlanetInfo~Amount[1]
    
if ($fuel < $fuelNeeded)
send "ql" $targetID "*"
waitOn "Planet #" & $targetID
waitOn "Planet command "
setVar $Result "2"
return
end
end
  
if ($Method <> "0")
if ($FuelSource = "P")
setVar $send "qp t " & $fuelNeeded & "**"
    
if (PORT.BUYORG[$sector] = 0)
setVar $send $send & "0*"
end
if (PORT.BUYEQUIP[$sector] = 0)
setVar $send $send & "0*"
end
elseif ($Method = "1")
setVar $send "tnt1" & $fuelNeeded & "*q"
end
    
if ($Method = "1")
setVar $send $send & "1*yy "
else
setVar $send $send & "tnt1" & $fuelNeeded & "*cb1*y "
end
      
if ($planetScanner)
setVar $send $send & "l 1* "
else
setVar $send $send & "l "
end
    
setVar $send $send & "t*"
    
send $send
    
if ($FuelSource = "P")
waitOn "<Port>"
setTextLineTrigger getCredits :getCredits "You have "
pause
:getCredits
getWord CURRENTLINE $credits 3
stripText $credits ","
end
    
setTextLineTrigger terraDry :terraDry "There aren't that many on Terra!"
setTextLineTrigger notDry :notDry "You return to your ship and leave the planet."
pause
    
:terraDry
killTrigger notDry
setVar $Result 1
return
    
:notDry
killTrigger terraDry
setVar $jumpSend $sector
if (SECTORS > 5000) or ($sector < 600)
setVar $jumpSend $jumpSend & "*"
end
gosub :beamedJump
    
else
send "q"
setVar $Warp~Mode "E"
setVar $Warp~Pay "N"
setVar $Warp~Dest "1"
gosub :Warp~Warp
    
if ($planetScanner)
send "l 1* t*"
else
send "l t*"
end
    
setVar $Warp~Dest $sector
gosub :Warp~Warp
end
  
if ($planetScanner) or (SECTOR.PLANETCOUNT[$sector] > 0)
send "l " $targetID "*snl" $category "*"
else
send "lsnl" $category "*"
end
  
gosub :PlanetInfo~PlanetInfo
  
setVar $targetID $PlanetInfo~ID
setVar $sector $PlanetInfo~Sector
setVar $Full[1] $PlanetInfo~Full[1]
setVar $Full[2] $PlanetInfo~Full[2]
setVar $Full[3] $PlanetInfo~Full[3]
setVar $Colo[1] $PlanetInfo~Colo[1]
setVar $Colo[2] $PlanetInfo~Colo[2]
setVar $Colo[3] $PlanetInfo~Colo[3]
setVar $Fuel $PlanetInfo~Amount[1]
  
add $Cycles 1
subtract $Turns $turnsPerCycle
  
if ($FuelSource = "P")
subtract $fuelLeft $fuelNeeded
end
  
goto :colo
  
return

# MTC 2026-12-26: the jump is confirmed only on a locating beam. "yy" typed ahead says yes to a blind jump, which destroys the ship.
:beamedJump
setTextTrigger jumpEngage :jumpEngage "Do you want to engage the TransWarp drive?"
setTextLineTrigger jumpWalked :jumpDone "Warping to Sector"
setTextLineTrigger jumpBlind :jumpBlind "No locating beam found"
setTextLineTrigger jumpNoFuel :jumpNoFuel "You do not have enough Fuel Ore"
setTextLineTrigger jumpLocked :jumpLocked "TransWarp Locked"
send $jumpSend
pause

:jumpEngage
send "y"
pause

:jumpLocked
send "y "
:jumpDone
killTrigger jumpEngage
killTrigger jumpWalked
killTrigger jumpBlind
killTrigger jumpNoFuel
killTrigger jumpLocked
return

:jumpBlind
send "n"
:jumpNoFuel
echo "*No locating beam or Fuel Ore for the jump; the script stops here.*"
halt

include "..\includes\aliases\pink-scripts-scripts2-include\planetInfo.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\playerInfo.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\warp.ts"
