# PGrid: moving planets (user, 2026-12-07)

The user wrote `planet-citadel/pgrid2--pink-scripts3.ts` and asked for a robust PGrid system: a planet, or a pair of planets,
as a mobile command center that the corp moves from port to port, with bulk buying and selling, converting time into credits
instead of endless world trades. This note holds what the scripts do, what the bot has, and what is built.

## What the scripts agree on

Read: pgrid2 (the user's), ls-pgridder06, dny-simple-pgridder, rin-quick-pgridder, ram-pgrid-driver, oz-planet-grid (skimmed).

- **A planet jump needs a locating beam**: one of our fighters in the target sector. `p <sector> * y` at the citadel. The game
  first prints "Sector N is X hops away from here." (X is the fuel cost in hops), then "Planetary TransWarp Drive Engaged!"
  (success), "You are already in that sector!", "You do not have any fighters in Sector N" (no beam) or "You do not have
  enough Fuel Ore on this planet to make the jump."
- **Fuel is hops.** The planet display shows "TransWarp power = N hops" (Farm 5: 196,325 Fuel Ore = 490 hops). ls-pgridder06
  keeps a Fuel Ore limit (halved from the planet's stock) and stops when the next jump passes it ("Planet ORE Safety Level
  Has Been Reached"); it also needs turns for the walk ship.
- **Two ships.** pgrid2 uses a planet ship (lands on the planet, carries the citadel) and a walk ship (moves ahead, clears the
  sector, deploys the fighter beacon, scans). Per hop: walk ship moves and drops a fighter; planet ship jumps; the transporter
  beam brings the walk ship back or the planet ship lands.
- **Safety.** Never grid into FedSpace or StarDock; avoid sectors with density at or over 499 (pgrid2's default; a high
  density means defenders or a mine/fighter field); abort on "Enemy in sector"; a photon hit ("Density Spoofing drew enemy
  photon") aborts; "saveme" brings a planet to a ship in trouble (dny, rin); ram-pgrid-driver keeps resending the jump until
  "You are already in that sector!" because of lag, up to 150 tries; if the planet lands early, the driver brings it back.
- Planet shields (G) stop photons from disabling its defenses and block scans (see `PLANET_CAPABILITIES.md`).

## What the bot has

- `PlanetTrade` (corp CEO): the ship goes ahead to the port and lays one fighter (`DeployFightersAsync`), the planet jumps to
  the beacon (`PlanetaryTransWarpAsync`), trades through the planetary trade agreement, and jumps home. This is already the
  two-ship hop cycle in its smallest form.
- `PlanetaryTransWarpAsync` stages: citadel `P`, sector, `N` to "blind", `Y`. Outcomes: Arrived, NoLocatorBeam, NotEnoughFuel,
  NoDrive, Refused.

## Built now

- `Core/PGridPlanner.cs`: the script rules as a tested pure function. `Evaluate` checks a jump (already there, FedSpace /
  StarDock / avoided, density at or over the limit, no beacon, unreachable, too many hops with the way home kept in reserve) and
  `PlanLegs` breaks a long move into beacon-to-beacon legs within the usable hops.
- Planet trade now checks the PGrid rules before it sends the planet: `PlanetReport.PowerHops` is read from the planet display
  ("TransWarp power = N hops"); a port that is too far for the hops there and back is skipped for the hold period, so no
  jump is sent that the fuel cannot finish.
- `PlanetaryTransWarpAsync` now recognises "Planetary TransWarp Drive Engaged!" as success (the 2026-12-06 planet trades
  never printed the old texts it waited for) and "You do not have any fighters in Sector" as a missing beacon.

## Next (each its own check)

1. **Read the live text**: the first real planet jump will show the exact success and refusal lines; compare with the list
   above and fix the matcher if it differs (the capture goes to the developer feedback file).
2. **Density and avoid**: ship-side `d` (density scan) of the target before the planet jumps; feed `Density` and the avoid list
   into `PGridMap` (the planner already refuses at 499).
3. **Planet pair**: two citadel planets move together (fuel and defense split: one Fuel Ore planet, one trading planet), the
   ship rides the trading planet; the CEO plans legs with `PlanLegs`.
4. **Hunt and mass trade**: the pair follows the best ports from the ether-probe scouting (`ETHER_PROBES.md`), sells the farms'
   surplus in bulk and buys Fuel Ore at SBB ports; the planet shield refill keeps the members armed from the planet.
5. **Retreat**: on a photon hit, density spike or enemy in sector, jump to the nearest beacon in our own space (the fighter
   grid the corp already keeps).

## Port rest and corp trading (user, 2026-12-08)

- A port is visited by a planet trade once every 24 hours: it needs that time to restock and reset its buying power. The planner keeps a corp-shared
  visit file (`feedback/planet-trade-port-visits.txt`) and skips resting ports, so the planet works down a list of targets until its surplus is sold.
- Planned next, as a corp effort: ships buy and upgrade at an SSS port and sell and upgrade at a BBB port; profitable pairs (SBS with SSB: take the
  Fuel Ore and Equipment from one, sell the Equipment at the other, buy its Fuel and Organics, then a port that buys Organics and sells Equipment);
  all members dump their loads onto the planet, so the planet's stock turns over quickly. Not built yet: needs a route planner over port pairs and a
  shared target list for the members.

## Planet walk (user, 2026-12-08)

The pairs above are examples, not limits: the planet moves to the next closest good port, whatever its type, as long as it has product to sell
there or Fuel Ore to buy. `PlanetTradeNextPortAsync` does this: after a port's work it re-reads the planet, plans from the planet's present sector
(ports that rest are skipped), the ship flies ahead to lay the beam, and the planet warps on. A walk of up to 15 ports in a row (resized by what is
left to trade) makes one 24-hour route; every port visited rests 24 hours, then the walk can be made again.
