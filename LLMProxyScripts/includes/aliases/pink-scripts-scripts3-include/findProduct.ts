:FindProduct
sys_check
  
if ($Sector = 0)
send "d"
setTextLineTrigger getSector :getSector "Sector  : "
pause
:getSector
getWord CURRENTLINE $Sector 3
end
setVar $Location 0
  
if (SECTOR.PLANETCOUNT[$Sector] > 0)
setVar $PlanetCheck~IgnoreList $IgnoreList
setVar $PlanetCheck~PlanetCheckSub :FindProduct~checkProduct    
gosub :PlanetCheck~PlanetCheck
    
if ($PlanetCheck~Found > 0)
setVar $Location $PlanetCheck~Found
      
if ($StayOnPlanet = 0)
send "q"
end
      
return
end
end
  
if (PORT.CLASS[$Sector] > 0) and (PORT.CLASS[$Sector] < 8)
if ((PORT.BUYFUEL[$Sector] = 0) and ($Product = 1)) or ((PORT.BUYORG[$Sector] = 0) and ($Product = 2)) or ((PORT.BUYEQUIP[$Sector] = 0) and ($Product = 3))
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
getWord CURRENTLINE $ProdAmount 4
else
getWord CURRENTLINE $ProdAmount 3
end
      
if ($ProdAmount >= $Quantity)
setVar $Location "P"
end
end
end
  
return
  
  
:checkProduct
setVar $PlanetInfo~NoHeader 1
gosub :PlanetInfo~PlanetInfo
  
if ($Product = "C")
    
setVar $i 1
while ($i <= 3)
if ($PlanetInfo~Colo[$i] >= $Quantity)
setVar $Category $i
setVar $PlanetCheck~Found 1
return
end
add $i 1
end
else
if ($PlanetInfo~Amount[$Product] >= $Quantity)
setVar $PlanetCheck~Found 1
end
end
  
if ($PlanetCheck~Found = 0)
setVar $IgnoreList ($IgnoreList & " " & $PlanetCheck~Check_Planet)
end
  
return
  
include "..\includes\aliases\pink-scripts-scripts2-include\planetCheck.ts"
include "..\includes\aliases\pink-scripts-scripts2-include\planetInfo.ts"
