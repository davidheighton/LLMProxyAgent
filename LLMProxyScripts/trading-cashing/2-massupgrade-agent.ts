setVar $Header~Script "Mass Upgrade (agent)"

# check location
cutText CURRENTLINE $location 1 12
if ($location <> "Command [TL=")
        clientMessage "This script must be run from the command menu"
        halt
end

reqRecording
logging off

gosub :Header~Pack2Header

# get defaults
loadVar $MassUpgradeSaved

if ($MassUpgradeSaved)
  loadVar $MassUpgrade~IgnoreList
  loadVar $MassUpgrade~Seek
else
  setVar $MassUpgrade~IgnoreList ""
  setVar $MassUpgrade~Seek 1
  saveVar $MassUpgrade~IgnoreList
  saveVar $MassUpgrade~Seek

  setVar $MassUpgradeSaved 1
  saveVar $MassUpgradeSaved
end

# create setup menu
addMenu "" "MassUpgrade" "Mass Upgrade Settings" "." "" "Main" FALSE
addMenu "MassUpgrade" "GO" "GO!" "G" :Menu_Go "" TRUE

setVar $MassUpgrade~Menu "MassUpgrade"
gosub :MassUpgrade~Menu

# set move routine prefs
loadVar $Move~Saved

if ($Move~Saved)
  loadVar $Move~ScanHolo
  loadVar $Move~Evasion
  loadVar $Move~Attack
  loadVar $Move~PortPriority
  loadVar $Move~ExtraSend
  replaceText $Move~ExtraSend #42 "*"
else
  setVar $Move~ScanHolo 1
  setVar $Move~Evasion 0
  setVar $Move~Attack 3
  setVar $Move~PortPriority 1
  setVar $Move~ExtraSend "f1" & #42 & "ct"
  saveVar $Move~ExtraSend
  replaceText $Move~ExtraSend #42 "*"
  
  saveVar $Move~ScanHolo
  saveVar $Move~Evasion
  saveVar $Move~Attack
  saveVar $Move~PortPriority
  
  setVar $Move~Saved 1
  saveVar $Move~Saved
end

# Agent copy (2026-11-27): no fighter is left in each sector crossed (the default "f1*ct" extra-send dropped 816 toll
# fighters in one 20-minute run), and Seek is always on so the planets' upgrades gather what they lack.
setVar $Move~ExtraSend "f1" & #42 & "ct"
replaceText $Move~ExtraSend #42 "*"
setVar $MassUpgrade~Seek 1
# Toll fighters are answered by tolls.ts, whatever another script saved.
setVar $Move~Attack 3
# Seek also took colonists: the CEO's runs carried 410 and 453 groups off a farm planet to the home citadel while a mate
# ferried them there for its own first citadel (corp-b, 2026-12-26 11:22 and 13:26). Colonists come from Terra.
setVar $PlanetUpgrade~LeaveColonists 1

setVar $Move~Menu "MassUpgrade"
gosub :Move~Menu
setMenuHelp "Move" "This menu will let you configure how the script will behave as it navigates the game, searching for products to upgrade with."


# open config menu
openMenu "MassUpgrade"

:Menu_Go
setEventTrigger disconnect :disconnected "Connection lost"
gosub :MassUpgrade~MassUpgrade
halt

:disconnected
  # disconnected.  Wait for the prompt then restart
  killAllTriggers
  setEventTrigger disconnect :disconnected "Connection lost"
  
  waitFor "Command [TL="
  goto :Menu_Go
  

# includes:
include "..\includes\aliases\pink-scripts-scripts3-include\header.ts"
# These three first: gather.ts brings the scripts2 copies of them, the names are the same, and the first one read is used. Mass Upgrade ran on that old copy,
# without our rules for tolls, mines and strong fighters, until 2026-12-28.
include "..\includes\aliases\pink-scripts-scripts3-include\move.ts"
include "..\includes\aliases\pink-scripts-scripts3-include\findProduct.ts"
include "..\includes\aliases\pink-scripts-scripts3-include\moveProduct.ts"
include "..\includes\aliases\pink-scripts-scripts3-include\massUpgrade.ts"
