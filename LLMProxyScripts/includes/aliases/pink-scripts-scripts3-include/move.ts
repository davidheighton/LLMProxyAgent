:Move
sys_check
  
setTextLineTrigger 1 :GetSector "Sector  : "
# An avoided exit asks "Do you really want to warp there? (Y/N)" and the Enter after the sector does not answer it: the
# script waited for good (2026-11-29: 03 and 04 stalled every few minutes). Decline, mark the exit and choose again.
setTextLineTrigger AvoidWarn :AvoidWarn "to be avoided!"
setTextTrigger AutoPilot :AutoPilot "Engage the Autopilot?"
pause
:AvoidWarn
killTrigger 1
killTrigger AutoPilot
setVar $avoidMark[$bestWarp] 1
send "n"
waitOn "Command [TL="
goto :Assess
:Retreated
killTrigger TollOwner
killTrigger TollFigs
killTrigger Figs
killTrigger Mines
killTrigger Arrived
killTrigger WayBack
setVar $avoidMark[$bestWarp] 1
# The way back can have a post of its own, to be paid again: corp-f's gathering sat at one, unanswered, until the server dropped the ship
# (2026-12-30 10:32).
setVar $Tolls~corp 0
setTextLineTrigger TollOwner :TollOwner "(belong to Corp#"
setTextLineTrigger TollFigs :TollFigs "You have to destroy the fighters or pay"
setTextLineTrigger Figs :Figs "You have to destroy the fighters to remain"
setTextTrigger WayBack :WayBack "Command [TL="
pause
:WayBack
killTrigger TollOwner
killTrigger TollFigs
killTrigger Figs
setVar $curSector $cameFrom
goto :Assess
:AutoPilot
killTrigger 1
killTrigger AvoidWarn
setVar $avoidMark[$bestWarp] 1
send "n"
waitOn "Command [TL="
goto :Assess
:GetSector
killTrigger AvoidWarn
killTrigger AutoPilot
getWord CURRENTLINE $curSector 3
setVar $history[9] $history[8]
setVar $history[8] $history[7]
setVar $history[7] $history[6]
setVar $history[6] $history[5]
setVar $history[5] $history[4]
setVar $history[4] $history[3]
setVar $history[3] $history[2]
setVar $history[2] $history[1]
setVar $history[1] $curSector
if ($confirmSector = 1)
setVar $Tolls~corp 0
setVar $Tolls~paid 0
setTextLineTrigger TollOwner :TollOwner "(belong to Corp#"
setTextLineTrigger TollFigs :TollFigs "You have to destroy the fighters or pay"
setTextLineTrigger Figs :Figs "You have to destroy the fighters to remain"
setTextTrigger Mines :MinePrompt "Mined Sector:"
setTextTrigger Arrived :Arrived "Command [TL="
pause
    
:TollOwner
gosub :Tolls~Owner
pause

:TollFigs
if ($attack = 3)
gosub :Tolls~Answer
else
send "a9999*"
end
pause
    
:Figs
gosub :Tolls~Guard
if ($Tolls~peace > 0)
goto :Retreated
end
pause
    
:MinePrompt
send "n"
pause
    
:Arrived
killTrigger TollOwner
killTrigger TollFigs
killTrigger Figs
killTrigger Mines
else
waitOn "Command [TL="
end
getSector $curSector $curSector
setVar $confirmSector 0
setVar $Found 0
setVar $NoScan 0
gosub $checkSub
  
if ($Found = 1)
return
end
if ($scanHolo = 2) and ($NoScan < 2)
setVar $scannedHolo 1
send "shsd"
waitOn "Relative Density Scan"
waitOn "Command [TL="
elseif ($NoScan = 0)
setVar $scannedHolo 0
if ($DensityOnlyScanner = 1)
send "s"
else
send "sd"
end
waitOn "Relative Density Scan"
waitOn "Command [TL="
end
getSector $curSector $curSector
:Assess
setVar $i 1
setVar $bestScore 1000000
setVar $bestWarp 0
setVar $bestAttack 0
setVar $willHolo 0
:TestWarp
if ($curSector.warp[$i] > 0)
setVar $score 0
setVar $safe 1
    
getSector $curSector.warp[$i] $thisSector
if ($avoidMark[$curSector.warp[$i]] = 1)
add $score 100000
end
# A density this high means fighters or mines in force (2026-11-29 10:30: 15455 read 252,500 - 50,000 Vulcan fighters and
# 250 mines - and the holo figures never reached the sector record; 04's HoloShip warped in and was lost to the mines).
# Ports read 100, our planet sectors 1,000-2,000.
if ($thisSector.density >= 5000)
add $score 100000
end
  
if ($evasion <> 2)
if ($scannedHolo = 0)
        
if ($thisSector.density <> 0) and ($thisSector.density <> 100)
if ($thisSector.density = 5) or ($thisSector.density = 105)
setVar $safe 2
else
setVar $safe 0
end
end
end
if ($scannedHolo = 1)
       
if ($thisSector.anomoly = YES)
setVar $safe 0
end
if ($thisSector.figs.owner <> "belong to your Corp") and ($thisSector.figs.owner <> "yours") and ($thisSector.figs.quantity > 0)
if ($evasion = 1)
setVar $safe 0
else
setVar $safe 2
            
if ($thisSector.figs.quantity > 20)
setVar $safe 0
end
end
# Never into another owner's fighters (2026-11-28/29: World Trade took two HoloShips into 18492's 1,990 and 1,179
# "(The Dominion) [Offensive]" fighters, picked at random against a corp-planet sector that also scored unsafe).
if ($thisSector.figs.quantity > 20)
add $score 100000
end
end
# Runs for every holo-scanned sector, recorded fighters or not (2026-11-30 01:10: inside the block above it never ran
# for a sector whose record showed no fighters, and 03 warped into 956 Breen fighters at density 4,880).
# Density the holo scan does not explain is unseen fighters or mines (2026-11-29 23:35: the holo showed "Fighters: 461
# (The Klingons) [Offensive]" in 22489 but the sector record still read no fighters, and 04's HoloShip warped in and was
# destroyed). A port reads 100, a planet 500, a ship or trader about 40, a fighter 5, a mine about 10.
setVar $unexplained $thisSector.density
if ($thisSector.port.exists = 1)
subtract $unexplained 100
end
setVar $x $thisSector.planets
multiply $x 500
subtract $unexplained $x
setVar $x $thisSector.traders
add $x $thisSector.ships
multiply $x 40
subtract $unexplained $x
setVar $x $thisSector.figs.quantity
multiply $x 5
subtract $unexplained $x
setVar $x $thisSector.armidmines.quantity
multiply $x 10
subtract $unexplained $x
if ($unexplained >= 500)
add $score 100000
end
if ($thisSector.density > 0)
setVar $density $thisSector.density
          
if ($thisSector.figs.quantity > 0)
setVar $x $thisSector.figs.quantity
multiply $x 5
subtract $density $x
end
          
if (($density <> 100) or ($thisSector.port.exists = 0)) and ($density > 0)
setVar $safe 0
end
end
        
end
end
if ($safe = 2) and ($evasion = 1)
add $score 500
end
if ($safe = 0)
add $score 500
setVar $willHolo 1
end
setVar $x 1
:CheckHistory
if ($x <= 10)
# Recent sectors cost more than a merely unusual one (2026-11-29 09:52-10:18: 03 bounced 878 times among four dead ends
# around 16990 because planets and StarDock next door scored "unsafe" at 500 and revisits at most about 90).
# Any revisit costs more than an unsafe-looking new sector (500), which a holo scan checks before entry (2026-11-29
# 17:35-17:48: 03 cycled four dead ends round 16990 452 times; alternating with the hub, the oldest one cost only 200).
if ($history[$x] = $curSector.warp[$i])
setVar $m 10
subtract $m $x
multiply $m 100
add $m 500
add $score $m
end
add $x 1
goto :CheckHistory
end
if ($portPriority = 1)
if (($scannedHolo = 1) and ($thisSector.port.exists = 1)) or (($scannedHolo = 0) and ($thisSector.density = 100))
subtract $score 3
end
end
    
if ($dedPriority = 1)
if ($thisSector.warps = 1)
subtract $score 3
end
end
getRnd $random 1 5
add $score $random
if ($score < $bestScore)
setVar $bestScore $score
setVar $bestWarp $curSector.warp[$i]
setVar $bestSafe $safe
end
add $i 1
goto :TestWarp
end
  
if ($bestScore > 400)
setVar $willHolo 1
end
if ($willHolo = 1) and ($scannedHolo = 0) and ($scanHolo = 1)
send "sh"
waitFor "Sector  : "
waitFor "Command [TL="
setVar $scannedHolo 1
goto :Assess
end
  
if ($bestScore > 400) and ($evasion = 1)
clientMessage "No safe options!"
halt
end
# Blocked exits score 100000; the port and dead-end bonuses (-3 each) and the tie-break (+1-5) can take one a few points
# below that, so the refusal uses a margin no ordinary score reaches.
if ($bestWarp = 0) or ($bestScore >= 90000)
clientMessage "Only fighter-held sectors ahead!"
halt
end
# Grid drops only where no fighters stand: "f1" sets the count to one and would pull a mate's or the home sector's fighters aboard.
# A single fighter dropped before the corporation existed is dropped again as the corp's: a mate pays its toll at every pass and never
# trades there (corp-d's 02 and 03 paid their CEO's 1,300 times in 15 minutes, 2026-12-27).
setVar $gridDrop 0
if (SECTOR.FIGS.QUANTITY[$CurSector] = 0)
setVar $gridDrop 1
elseif (CURRENTCORP > 0) and (SECTOR.FIGS.QUANTITY[$CurSector] = 1) and (SECTOR.FIGS.OWNER[$CurSector] = "yours")
setVar $gridDrop 1
end
# A post we paid still stands, though the sector record may say 0 after the density scan: the drop was refused ("These fighters are not under
# your control."), its "1" flew the ship toward sector 1, and corp-e's Mass Upgrade hung at the autopilot's question (2026-12-28 21:00-21:13).
if ($Tolls~paid = 1)
setVar $gridDrop 0
end
if ($ExtraSend <> "") and ($CurSector > 10) and (PORT.CLASS[$CurSector] < 9) and ($gridDrop = 1)
send $ExtraSend
end
if (SECTORS > 5000) or ($bestWarp < 600)
setVar $warpSuffix "*"
else
setVar $warpSuffix "."
end
  
setVar $cameFrom $curSector
if (($bestSafe = 2) and ($attack = 1)) or ($attack = 2)
send $bestWarp $warpSuffix "*na9999**"
else
send $bestWarp $warpSuffix
setVar $confirmSector 1
end
  
goto :Move
:Menu
addMenu $Menu "Move" "Navigation Settings" "M" "" "Nav" FALSE
addMenu "Move" "Holoscan" "Holo-scan frequency" "H" :Menu_Holoscan "" FALSE
addMenu "Move" "Evasion" "Evasion pattern" "E" :Menu_Evasion "" FALSE
addMenu "Move" "Attack" "Attack preference" "A" :Menu_Attack "" FALSE
addMenu "Move" "ExtraSend" "Extra commands" "X" :Menu_ExtraSend "" FALSE
  
setMenuHelp "Holoscan" "This option determines how often the script will perform holo-scans while it navigates.*There are three settings.**NEVER: The script will navigate using only a density scanner.*STANDARD: The script will use a holo-scanner only if it spots something unusual.*ALWAYS: The script will holo-scan from every sector."
setMenuHelp "Evasion" "This option adjusts the script's hazard evasion pattern.  There are three settings.**STANDARD: If it has any choice, the script will avoid unusual looking sectors.  It will still enter the sector of small groups of enemy fighters.*PARANOID: The script will avoid any possible hazard, including enemy fighters.  If the script has no safe options it will immediately shut down.*RECKLESS: The script performs no hazard checking and will enter any sector in its path."
setMenuHelp "Attack" "This option adjusts how the script behaves in response to enemy fighters.  There are four settings.**STANDARD: The script will destroy any enemy fighters that hang it up when it enters a sector.*RAPID: The script attempt to destroy the fighters as a part of its sector entry - this will make it more resistant to planet-drops.*CRAZY: The script will attempt to destroy fighters in every sector it enters.*PAY TOLLS: The same as standard, although the script will pay toll fighters rather than destroying them."
setMenuHelp "ExtraSend" "This option allows you to configure extra text the script will send before it leaves a sector.  This text can be anything from deploying a group of fighters to destroying a starport."
  
gosub :sub_SetMenu
return
  
:Menu_Holoscan
if ($ScanHolo = 2)
setVar $ScanHolo 0
else
add $ScanHolo 1
end
saveVar $ScanHolo
gosub :sub_SetMenu
openMenu "Move"
  
:Menu_Evasion
if ($Evasion = 2)
setVar $Evasion 0
else
add $Evasion 1
end
saveVar $Evasion
gosub :sub_SetMenu
openMenu "Move"
    
:Menu_Attack
if ($Attack = 3)
setVar $Attack 0
else
add $Attack 1
end
saveVar $Attack
gosub :sub_SetMenu
openMenu "Move"
  
:Menu_ExtraSend
getInput $ExtraSend "Enter the additional commands/text to be sent on sector entry"
saveVar $ExtraSend
replaceText $ExtraSend #42 "*"
gosub :sub_SetMenu
openMenu "Move"
  
:sub_SetMenu
if ($ScanHolo = 0)
setMenuValue "Holoscan" "NEVER"
elseif ($ScanHolo = 1)
setMenuValue "Holoscan" "STANDARD"
else
setMenuValue "Holoscan" "ALWAYS"
end
  
if ($Evasion = 0)
setMenuValue "Evasion" "STANDARD"
elseif ($Evasion = 1)
setMenuValue "Evasion" "PARANOID"
else
setMenuValue "Evasion" "RECKLESS"
end
  
if ($Attack = 0)
setMenuValue "Attack" "STANDARD"
elseif ($Attack = 1)
setMenuValue "Attack" "FAST"
elseif ($Attack = 2)
setMenuValue "Attack" "CRAZY"
else
setMenuValue "Attack" "PAY TOLLS"
end
  
setMenuValue "ExtraSend" $ExtraSend
  
return
include "..\includes\aliases\pink-scripts-scripts3-include\tolls.ts"
