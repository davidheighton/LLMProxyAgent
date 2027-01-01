setVar $Header~Script "Port fuel to planet (agent)"
cutText CURRENTLINE $location 1 12
if ($location <> "Command [TL=")
  clientMessage "This script must be run from the command menu"
  halt
end
reqRecording
logging off
gosub :Header~Pack2Header
setVar $Gather~Sector 11671
setVar $Gather~Product 1
setVar $Gather~StayOnPlanet 0
setVar $Gather~IgnoreList 9
setVar $Gather~PlanetID 9
setVar $Gather~Quantity 15339
setVar $Haggle~HaggleFactor 0
setVar $Gather~Seek 0
setVar $Gather~Holds 200
gosub :Gather~Gather
halt

include "..\includes\aliases\pink-scripts-scripts3-include\header.ts"
# These three first: gather.ts brings the scripts2 copies of them, the names are the same, and the first one read is used. Mass Upgrade ran on that old copy,
# without our rules for tolls, mines and strong fighters, until 2026-12-28.
include "..\includes\aliases\pink-scripts-scripts3-include\move.ts"
include "..\includes\aliases\pink-scripts-scripts3-include\findProduct.ts"
include "..\includes\aliases\pink-scripts-scripts3-include\moveProduct.ts"
include "..\includes\aliases\pink-scripts-scripts3-include\gather.ts"
