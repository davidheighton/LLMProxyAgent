:MoveProduct
sys_check
  
gosub :PlayerInfo~InfoQuick
  
setVar $pScan $PlayerInfo~PlanetScanner
setVar $credits $PlayerInfo~Credits
setVar $Moved 0
  
if ($Product = 4)
send "qc;ql " $Source "* "
    
setTextLineTrigger getMaxFigs :getMaxFigs "Max Fighters:"
pause
:getMaxFigs
cutText CURRENTLINE $holds 48 7
stripText $holds ","
stripText $holds " "
else
setVar $holds $PlayerInfo~Holds
end
  
if ($SourceSector <> $DestSector)
setVar $Safe 1
end
  
if ($Product = "C")
setVar $pickupText "snt" & $SourceCategory
setVar $dropOffText "snl" & $DestCategory
setVar $waitText "Which production group are you changing?"
elseif ($Product = 4)
setVar $pickupText "mnt"
setVar $dropOffText "mnl"
setVar $waitText "There are currently "
else
setVar $pickupText "tnt" & $Product
setVar $dropOffText "tnl" & $Product
setVar $waitText "Which product are you leaving?"
end
  
if ($Source = "P") and ($PortQuantity = 0)
# The Q typed ahead can cancel the report before it prints; the script then waited for good and the CEO lost the run (corp-c, 2026-12-27
# 15:43 and 19:20). "Computer deactivated" without a report: ask again.
setVar $reportAsked 0
:askReport
add $reportAsked 1
send "cr*q"
setTextLineTrigger reportHere :reportHere "Commerce report for "
setTextLineTrigger reportMissed :reportMissed "<Computer deactivated>"
pause
:reportMissed
killTrigger reportHere
killTrigger getProduct
if ($reportAsked < 5)
goto :askReport
end
pause
:reportHere
    
if ($Product = 1)
setTextLineTrigger getProduct :getProduct "Fuel Ore   "
elseif ($Product = 2)
setTextLineTrigger getProduct :getProduct "Organics   "
else
setTextLineTrigger getProduct :getProduct "Equipment  "
end
pause
    
:getProduct
killTrigger reportMissed
if ($Product = 1)
getWord CURRENTLINE $PortQuantity 4
else
getWord CURRENTLINE $PortQuantity 3
end
end
  
if ($Source = "P")
if ($PortQuantity < $Quantity)
setVar $Quantity $PortQuantity
end
# Read afresh for the next port. Kept, the first port's stock was used at every later one: corp-b's Mass Upgrade bought all 900
# Organics of Bacta Outpost, docked five more times for nothing and hung (2026-12-26 20:24).
setVar $PortQuantity 0
else
send "d"
gosub :PlanetInfo~PlanetInfo
    
if ($Product = "C")
if ($PlanetInfo~Colo[$SourceCategory] < $Quantity)
setVar $Quantity $PlanetInfo~Colo[$SourceCategory]
end
else
if ($PlanetInfo~Amount[$Product] < $Quantity)
setVar $Quantity $PlanetInfo~Amount[$Product]
end
end
end
  
if ($Safe)
setVar $firstRun 1
setVar $finished 0
    
if ($Product = "C")
setVar $planetAmount $PlanetInfo~Colo[$SourceCategory]
else
setVar $planetAmount $PlanetInfo~Amount[$Product]
end
    
:safeCycle
    
if ($Quantity < $holds)
setVar $pickup $Quantity
else
setVar $pickup $holds
end
      
if ($Source = "P")
if ($pickup = 0)
gosub :sub_LandDest
waitOn "Planet #" & $Dest
waitOn "Planet command (?=help)"
return
end
    
if ($Product = 1)
setVar $Haggle~BuyProd "Fuel"
elseif ($Product = 2)
setVar $Haggle~BuyProd "Organics"
else
setVar $Haggle~BuyProd "Equipment"
end
      
:RetryHaggle
send "pt"
setVar $Haggle~Sector $SourceSector
      
if ($pickup < $holds)
setVar $Haggle~Quantity $pickup
end
        
gosub :Haggle~Haggle
      
if ($Haggle~Abort)
goto :RetryHaggle
end
      
if ($Haggle~Credits < 10000)
setVar $finished 1
end
else
      
if ($firstRun = 0)
gosub :PlanetInfo~PlanetInfo
        
if ($Product = "C")
setVar $planetAmount $PlanetInfo~Colo[$SourceCategory]
else
setVar $planetAmount $PlanetInfo~Amount[$Product]
end
end
      
if ($planetAmount < $pickup)
setVar $pickup $planetAmount
end
      
if ($pickup = 0)
setVar $finished 1
send "q"
else
if ($pickup = $holds)
send $pickupText "*q"
else
send $pickupText $pickup "*q"
end
end
end
    
if ($SourceSector <> $DestSector)
setVar $Warp~Dest $DestSector
setVar $Warp~Mode "E"
gosub :Warp~Warp
end
    
if ($finished)
gosub :sub_landDest
waitOn "<Preparing ship to land"
else
if ($pScan) or (SECTOR.PLANETCOUNT[$DestSector] > 1)
send "l " $Dest "*" $dropOffText "*"
else
send "l " $dropOffText "*"
end
waitOn $waitText
end
    
waitOn "Planet command (?=help)"
subtract $Quantity $pickup
add $Moved $pickup
    
if ($Quantity <= 0) or ($finished)
return
end
    
send "q"
    
if ($SourceSector <> $DestSector)
setVar $Warp~Dest $SourceSector
setVar $Warp~Mode "E"
gosub :Warp~Warp
end
if ($Source <> "P")
gosub :sub_LandSource
end
    
setVar $firstRun 0
goto :safeCycle
    
else
setVar $cycles ($Quantity / $holds)
setVar $remainder ($Quantity - ($cycles * $holds))
    
if ($remainder > 0)
add $cycles 1
end
    
if ($Source <> "P")
send "q"
end
    
    
if ($cycles <= 0)
gosub :sub_LandDest
return
end
    
setVar $GamePrefs~Bank MoveProduct
setVar $GamePrefs~AbortDisplayAll[$GamePrefs~Bank] ON
setVar $GamePrefs~ANSI[$GamePrefs~Bank] ON
gosub :GamePrefs~SetGamePrefs
    
setVar $clock 3
    
:cycle
    
setVar $send ""
    
if ($Source = "P")
      
setVar $send "pt"
      
if (($Product = 2) or ($Product = 3)) and (PORT.BUYFUEL[$SourceSector] = 0)
setVar $send $send & "0*"
end
if ($Product = 3) and (PORT.BUYORG[$SourceSector] = 0)
setVar $send $send & "0*"
end
      
if ($cycles = 1) and ($remainder > 0)
setVar $send $send & $remainder & "**"
else
setVar $send $send & "**"
end
      
if (($Product = 1) or ($Product = 2)) and (PORT.BUYEQUIP[$SourceSector] = 0)
setVar $send $send & "0*"
end
if ($Product = 1) and (PORT.BUYORG[$SourceSector] = 0)
setVar $send $send & "0*"
end
      
else
      
if ($pScan) or (SECTOR.PLANETCOUNT[$SourceSector] > 1)
setVar $send $send & "l" & $Source & "*"
else
setVar $send $send & "l"
end
     
if ($cycles = 1) and ($remainder > 0)
setVar $send $send & $pickupText & $remainder & "*q"
else
setVar $send $send & $pickupText & "*q"
end
end
    
setVar $send $send & "l" & $Dest & "*" & $dropOffText & "*q"
    
send $send      
subtract $cycles 1
    
if ($cycles = 1) and ($remainder > 0)
add $Moved $remainder
else
add $Moved $holds
end
    
if ($cycles <= 0)
      
while ($clock < 4)
waitOn $waitText
add $clock 1
end
      
setVar $GamePrefs~Bank MoveProduct
gosub :GamePrefs~SetGamePrefs
      
send "l" $Dest "*"
waitOn "Planet command (?=help)"
      
return
end
    
if ($clock > 0)
subtract $clock 1
else
if ($Source = "P")
setTextLineTrigger getCredits :getCredits "Your offer ["
setDelayTrigger noOffer :noOffer 20000
pause
:noOffer
# The port ran dry (a mate traded there too): no offer will come. End the run on the destination planet.
killTrigger getCredits
setVar $GamePrefs~Bank MoveProduct
gosub :GamePrefs~SetGamePrefs
send "l" $Dest "*"
waitOn "Planet command (?=help)"
return
:getCredits
killTrigger noOffer
getWord CURRENTLINE $offer 3
stripText $offer ","
stripText $offer "["
stripText $offer "]"
subtract $credits $offer
        
if ($credits < 10000)
setVar $cycles 0
end
end
waitOn $waitText
end
    
goto :cycle
end
:sub_LandDest
if ($pScan) or (SECTOR.PLANETCOUNT[$DestSector] > 1)
send "l " $Dest "*"
else
send "l "
end
      
return
  
:sub_LandSource
if ($pScan) or (SECTOR.PLANETCOUNT[$SourceSector] > 1)
send "l " $Source "*"
else
send "l"
end
      
return
  
  
include "..\includes\aliases\pink-scripts-scripts2-include\playerInfo.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\planetInfo.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\gamePrefs.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\warp.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\haggle.ts"
