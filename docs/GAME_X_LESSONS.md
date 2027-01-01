# Lessons from Game X (2026-11-15 to 2026-12-13)

Written 2026-12-16 before starting a new corp on a new server. Game X: TWGS "Alpha Quadrant Invasion",
30,000 sectors, five-member corp `corp-x`, batch `b20261115-0117-e109e0`.

Sources: the corp bus and journal (`agents.db`), `trajectories.db`, `developer-feedback.jsonl`, the memory
notes and `docs/`.

## What to carry into the next game

### Strategy the user set
- CEO is the corp brain and delegates on the corp bus. Members have roles; no hard-coded per-agent priority lists.
- Build planets only in bubbles, citadels on every planet, several home sectors if wanted.
- Every planet upgrade gathers what it lacks (products, colonists) instead of giving up.
- Spare cash goes into defence: fighters and shields in proportion to credits held.
- Earners fly maximum-hold trade hulls; the CEO and defender stay topped up.
- Capture hulls the corp does not have yet; fly or store the good ones. Two-ship strikes beat solo hunts.
- One feature at a time until it runs a few rounds without a restart.

### Tactics that were verified
- Capture: the alien abandons a beaten ship while it still has fighters. Kill about three quarters of the count on
  the attack prompt. An exact full strip destroys the ship.
- The last capture shot may have at most a tenth of its fighters to spare (33 of 33 captured, December 2026 logs); with a fifth or more to
  spare the ship is "obliterated". The Soyuz shows no enemy shields; the Galaxy, Negh'Var, Vor'Cha and Defiant do. An emptied hull takes about
  maximum shields x its shield percentage x its defensive odds / our offensive odds.
- An interdictor that is ON did not stop an alien warping out in FedSpace. Outside FedSpace it is untested.
- FedSpace protects only good players under 1,000 experience.
- Transporting out of a ship switches its interdictor off.
- A towed manned ship must drop all its fighters first.
- Each agent has its own StarDock bank account (cap 500,000). Shared money goes in a citadel treasury.

### Operations
- Start and stop with `Corp.ps1`. Batch fixes: many restarts use up the TWGS login nodes.
- A ship left offline in deep space gets destroyed. Hold, then stop.
- After downtime, login replays every fighter report and can take 6-7 minutes.
- All MTC instances share `config.twx`; check `ScriptsDirectory` if World Trade cannot find its script.

## What went wrong, from the data

| Finding | Evidence | Done 2026-12-16, or still open |
| --- | --- | --- |
| Most fixes were game-text parsing: prompts, redisplayed menu lines, half-received lines | 3,175 live `prompt-wait` entries; most recent commits | Open. Expect a new round on a new server |
| Planet shield refill never worked | 109 `planet-shield-refill` entries: the Soyuz, which cannot land, kept asking | Fixed: the capture ship no longer asks |
| Planet trade left planets stranded at ports | 124 `planet-trade-failed`; `PlanetHome failed` recurs | Partly fixed: the parked fuel reserve now survives a restart. Dialog failures are unverified |
| Planet economy starved when the CEO was away | `rule-proposal` repeats "CEO not in the home sector" | Open. Another member would also need the planet surveys and a claim; build it once the new corp has planets |
| The strategic review did almost nothing | 2,386 reviews, nearly all "continued the current objective", about 107 s each | Scheduled interval raised from 20 minutes to 2 hours |
| Strategist lessons repeat and are vague | 460 distinct "lesson" posts, mostly rewordings | A lesson without a figure or a tunable is dropped |
| The playbook stayed empty | `playbook_entries` has 0 rows | Open. Learning lives in code, this file and memory until Phase 3 |
| No safe route boxed ships in | 69 `no-safe-route` | Open. Audit avoids early |
| Tests wrote into the live state folder | 563 `rule-override` entries from agent "meridian", a test fixture | Fixed: tests use a temporary folder |

## Settings that may differ on a new server

Verify these in the new game before relying on them: planets per sector (5), bank cap (500,000), Federal
commission alignment (+501), Enterprise experience (4,096), StarDock fighter stock (about 4-5k a visit),
whether "Shield points" is omitted at zero, TransWarp drive on the Enterprise, death lockout (removed on Game X),
and every sector number (StarDock, Rylos, Alpha Centauri, home). The code learns most of these; the comments that
quote Game X values are observations, not settings.

## Hull stats seen on Game X

The live catalog was archived so the new corp reads the new server's shipyard. These are the captured hulls
(holds, fighters, shields, offensive/defensive odds, turns per warp, TransWarp).

| Hull | Holds | Fighters | Shields | Odds | TPW | TransWarp |
|---|---:|---:|---:|---|---:|---|
| Keldon | 70 | 180,000 | 9,000 | 2.4 / 1.7 | 9 | no |
| D'deridex Warbird | 200 | 140,000 | 10,000 | 3.2 / 2.1 | 5 | yes |
| Battle Cruiser | 100 | 80,000 | 2,000 | 2.4 / 1.4 | 4 | yes |
| Merced Fighter | 75 | 40,000 | 1,000 | 1.3 / 1.0 | 2 | yes |
| Bioprobe | 75 | 20,000 | 100 | 2.5 / 1.5 | 6 | no |
| Hideki | 70 | 20,000 | 1,000 | 4.1 / 1.0 | 3 | no |
| Impulse Ship | 50 | 12,000 | 2,000 | 1.2 / 1.0 | 4 | no |
| Bird of Prey | 50 | 10,000 | 1,600 | 1.8 / 1.2 | 3 | no |
| Cargo Vessel | 200 | 8,000 | 500 | 0.8 / 1.0 | 3 | no |

## Where the data is

`%LOCALAPPDATA%\LLMSurvivingProxyAgent\archive\game-x-2026-12\` holds the Game X state files (grid fighter
sectors, planet shield and trade records, CIM markers, developer feedback, ship catalog).

From 2026-12-16 a corp's state files are kept per team id, in `games\<team id>\feedback` and
`games\<team id>\catalog` under the same data folder. Give each new game a new team id. `agents.db` and
`trajectories.db` stay shared; team id and batch keep their records apart.

## Starting the new corp

1. Create a base profile `LLMControlCenter\games\<name>.json` with the new host, port and game letter.
2. Run the first segment with a new team id (see `docs/CORP_LAUNCHER.md`, "Adding a corp"), keeping `--memory-id`
   at its default so the veteran memory carries over.
3. Add the corp to `corps.json` with the printed batch id and make it `defaultCorp`.
4. Run the first hour with one eye on `prompt-wait`: a new server's text is where the parsers break.
5. Use a new team id (not `corp-x` or `corp-y`), six members, and check the server and game letter first. The second game's
   state is archived under `archive\game-y-2026-12\corp-y`.
6. In the first hours check the three early-game rules from the last section: the CEO's flagship order and the funding
   request it posts, the colonizer role, and Genesis torpedoes landing only in home sectors.

# Lessons from the second Game X (corp-y, 2026-12-16 to 2026-12-19)

The server was reset on 2026-12-16 and played by six members (CEO 01, earners 02-06, batch `b20261216-2351-e3467b`).
It ended on 2026-12-19 when a server error removed every character ("You were not found in the player database").
Anything the agents would have to relearn in a third game is below.

## What worked

- The treasury drove everything once the citadel existed. The Equipment planet (#39) needed 2,000,000 colonists,
  3,000 Fuel Ore, 2,000 Organics and 2,500 Equipment; the first citadel appeared about 14 hours in. After that every
  member deposited all cash above 1,000,000, the treasury reached about 695,000,000, and members drew hulls, fighters
  and shields from it with a 15,000,000 reserve kept.
- Ships traded in for upgrades while there was no home, fighters left at home as defence, FlagShips parked.
- Members share planet names on the bus (`farmnames`): Game X planets are called "Meridian 02-0934-1", not "Farm 2",
  and a draw that lands on a name that does not exist fails.
- One member can be restarted alone (`Corp.ps1 restart -Members 04 -NoBuild`); the others keep playing.

## What cost time, and the fix

| Finding | Fix |
| --- | --- |
| Hulls behind the Federation commission are not only the Enterprise and Imperial: the Nova and Nebula refuse an uncommissioned member too. The CEO ordered them for 03 three times and each order drew treasury money | Nova is listed; a refusal now posts `commission no|<hull>` and every planner treats that hull as commission-only |
| Citadel supplies never accumulated: colonist runs over-delivered, TransWarp jumps drained the Fuel Ore depot, ferries split across three planets | Colonists capped at the citadel need, the depot is the Fuel Ore planet, ferries go to the citadel planet first |
| A Mass Colonise stall made the detector and the watchdog both send Y, which opened the NavPoint menu and froze the CEO | The detector re-reads the prompt before answering; Y is never sent at a Command prompt |
| Mass Upgrade refused to start ("requires a verified Command prompt") | A bare Enter redraws the Command line before the script loads |
| "Do you wish to construct one?" (citadel offer) held the CEO for 20 minutes; the back-out sent Q, which the question ignores | The watchdog answers N |
| Armed ships boxed in by the game's own avoid list: "DANGER! You have marked sector N to be avoided! Do you really want to warp there?" held 06 in a dead end for hours | After three declines a ship with 10,000 or more fighters clears the avoid list; dead-end toll fighters up to 10,000 are crossed |
| A long-range scan prompt ("Select (H)olo Scan or (D)ensity Scan") hung 04 for 20 minutes with only heartbeats | The abandoned-scan back-out now matches the question line as well as the title; restart that member alone if it still hangs |
| The corp page showed the previous game | The launcher passes the team id to the console and the console no longer blanks it |
| A death left 03 with a "wait 1 day" lockout that the server had already dropped | Try a new login before trusting a stored lockout |

## What to do differently

- Do not restart the TWGS server while the corp is playing without a backup of its player data. A reset wipes the
  characters, the treasury and the citadels; agents decline to create new characters, so they stop on login. Probing
  again only uses logins.
- Learn refusals once and post them: the CEO plans for six members from a shared picture, and a hull, a price or a
  commission only one member has discovered costs the others a purchase each.
- Expect the CEO login to take more than 6 minutes after any restart; the other members take 2-3.
- Keep the check interval at about 30 minutes: most blockers lasted under an hour and none needed more than a single member restart.
- Verify numbers after a game reset: planets per sector, citadel costs by planet class, Nova and Nebula hull costs
  (1,326,000 and 1,770,000 here), commission alignment.

## Early-game changes for the next game (2026-12-18, from the corp-y timeline)

What the data showed: the first CEO role plan came about 7 hours in; the CEO flew a starter hull for 38 hours and bought its
Defiant FlagShip only after the citadel treasury existed (warship budgets were a third of a treasury that did not exist yet);
the CEO made the colonist runs itself; 68 Genesis torpedoes (about 40,000 each) were launched in the first six hours, 5 of them
in the home sector.

What changed in the code:
- **Torpedoes:** the alignment farm buys only as many Genesis torpedoes as the home pocket has free planet slots (3 a sector),
  and none before a home exists.
- **CEO flagship early:** the planner names a FlagShip the CEO can pay for from its own credits (the Merced is 235,000 with no
  experience requirement, the Defiant 2,330,000), without waiting for a treasury. A CEO short of the price plus the 400,000
  outfit reserve posts a `need` for the shortfall at its meeting sector, so earners bring the money to it.
- **Colonizer early:** as soon as colonists are wanted, the earner whose hull has the most holds (TransWarp first, at least 100)
  becomes the colonizer. The CEO then stops colonist runs; it also stops them while holding 1,000,000 credits or more.

## Cleanup pass (2026-12-18)

- The strategist prompt named the treasury "Farm 2"; Game X's planets are "Meridian ...". It now says the corp treasury (the
  citadel on the Equipment farm planet) and carries the early-game rules: the CEO's early flagship, the named colonizer, and
  torpedoes for home slots only.
- The member and review prompts still open with first-hour scanner steps; `PromptFactAudit` strips them for a veteran, and
  logs that once per six hours (it was every half hour: 455 entries in two days). A new game's first hour still needs them.
- Open: 2,103 `prompt-wait` entries in this game. The top waits: the ship-info screen after a scan (275), the citadel build
  offer (148, now answered N), the TransWarp jump prompt (104 and about 100 more on its sub-prompts), the settings menu (45).
  The TransWarp jump prompt is the one to look at first in the next game.

# Lessons from the third Game X (corp-a and corp-b, 2026-12-19 to 2026-12-26)

Two corps of three played side by side. On 2026-12-26 at 22:43 the server went down, and at 23:18 it came back with a save from
about 2026-12-20 17:35: nearly six days were gone. Both corps were stopped at 23:26 and the game was given up. It was the third
server loss in three games, so back up the TWGS data regularly while a corp plays.

## How the game went

| Milestone | When |
|---|---|
| CEO in a Constellation | about 3 hours |
| First Genesis torpedo | about 4 hours |
| CEO in a Defiant FlagShip | 5-6 hours |
| Earners in a Daedalus GunStar | 3-8 hours |
| First citadel work | corp-b 5 hours, corp-a 11 hours |
| Treasury | corp-b 638M on day 4, 1.06 billion on day 7; corp-a between 22M and 220M |
| First captured alien ship | day 7-8 (22 captures in the last day, 15 by corp-a and 7 by corp-b) |

## What to carry into the next game

- **Three members are enough to hunt and capture, but only with a named capture pilot.** Nobody hunted until the role was given at
  a 60M treasury. Corp-b had ten times that by day 4, before the rule existed, so in a new game captures should start days earlier.
- **Money stops being the limit early.** Corp-b could not spend its billion: its citadels waited for colonists (14,000,000 for the
  home planet's TransWarp drive). Move colonists from the first day, and to the treasury planet first.
- **The first citadel's price depends on the planet's class** (fourth game, 2026-12-27; 0 days to build). Colonists count whatever product they
  work on, and a ship with 75 to 125 holds brings that many thousand a trip:

  | Class | Colonists | Fuel Ore | Organics | Equipment |
  |---|---|---|---|---|
  | L Mountainous | 400,000 | 15,000 | 10,000 | 15,000 |
  | H Volcanic | 1,600,000 | 5,000 | 3,000 | 6,000 |
  | M Earth | 2,000,000 | 3,000 | 2,000 | 2,500 |
  | K Desert, C Glacial | 2,000,000 | 4,000 | 3,000 | 6,000 |
  | O Oceanic | 2,800,000 | 10,000 | 20,000 | 40,000 |

  Class M is the cheapest to carry: about twenty loads of colonists and 7,500 units, against 40,000 units for class L.
- **An alien's return fire is the main cost of a capture:** 0.23 (D'Kora Marauder) to 1.15 (D'deridex Warbird) of our fighters for each
  of theirs. How many fighters it throws is chance; each one costs its offensive odds over our defensive odds. Estimates use that for hulls
  with known odds, and 1.25 less 8,000 for shields for the others.
- **The last shot decides between a prize and debris.** With at most a tenth of its fighters to spare it captured 33 of 33; with over a
  fifth to spare it nearly always destroyed the ship. The Soyuz does not show the enemy's shields, so its pilot holds the ship and calls a
  mate whose hull does (Galaxy, Negh'Var, Vor'Cha, Defiant).
- **A blind TransWarp destroys the ship.** Every script now waits for "TransWarp Locked"; none may type "yy" ahead.
- **Leave big aliens at once.** Corp-a's pilot lost 127,322 fighters in eight seconds beside a Vor'Cha it would not fight.
- **A lost sighting is worthless after minutes.** All 13 probes sent after sightings over ten minutes old found nothing.
- **Look after held farm sites.** Corp-a's CEO went through 23 sites and destroyed 153 of 224 planets because its own planets made a site
  look taken (fixed).
- **Two corps on one map hinder each other:** toll fighters block each other's beams and probes, and their reports flood the radio.

## Operations

- Run one Ollama server for the corps. A second copy (the desktop app's) filled the graphics memory and cut prompt reading from 1,900 to 31
  tokens a second.
- Chat without "thinking" takes 2-3 seconds instead of 40-140.
- Two members whose experience falls to under half within 20 minutes now count as a server that went back to an old save: the corp notes it in
  the journal and the developer feedback, and holds its hunts and strikes for an hour.
- Nothing from an old map reaches a new corp: maps, bus, treasury, farm sites and port lists are per member or per team id. The playbook
  memories ("veteran", "veteran-b") are shared, but empty (see `LONG_TERM_ISSUES.md`).
- The odds of alien hulls hold from game to game (Vor'Cha 1.89-1.92 on the first server, 1.905 here), so a new corp starts with them.

# Lessons from the fourth Game X (corp-c and corp-d, 2026-12-27 to 2026-12-28)

Two corps of three played for 20.5 hours. A power outage took the server down on 2026-12-28 at 05:11 UTC; it came back without the characters
(user, 2026-12-28). It is the third game in a row ended by a server loss.

## How the game went

| Milestone (hours after the start) | corp-c | corp-d |
|---|---|---|
| Home sector chosen | 0.3 | 0.3 |
| CEO in a Merced, then a Defiant FlagShip | 1.7, then 4.0 | 1.8, then 4.2 |
| First colonists on a home planet | 1.8 | 2.2 |
| First citadel | 5.3 | 7.0 |
| Earners' deposits accepted | about 9.5 | about 11.5 |
| Capture pilot in a Soyuz | 19.0 | 19.7 |
| Ships captured | 5 (two Marauders) | 1, and its Soyuz lost to N'pok |

The third game's first captures took seven days, so the capture pilot at a 60M treasury works. What held it back was how slowly the treasury started.

## What cost the most time, and what a new game has from its first hour

| Loss | Seen | In the code since |
|---|---|---|
| The CEO sat at home for most of eight hours (12:00 to 20:00) while one ship carried every colonist | active in 4 to 19 minutes of most hours checked | the pilot's menu offers colonist runs (first taken 02:35, 18 hours in) |
| Every deposit refused: the treasury planet had no 10,000 fighters | 20 refusals over 6.5 hours, 17 over 8.5 | the CEO posts the guard before it banks |
| The hauler's holds full of Fuel Ore it had no jump for | corp-c: 82 trips with 20 colonists instead of 100, two hours; corp-d: 57 or 75 of 100 | a colonizer under 1,000 alignment empties them first |
| Hauling sector by sector | 75 to 140 seconds a delivery | express routes: 16 to 25 seconds, 100 to 160 deliveries an hour |

None of these four was in place when this game began. Check each of them in the first three hours of the next one.

## What to carry into the next game

- **Back the server up.** The last three games all ended with lost TWGS data. A copy of the game's data folder every few hours, on another disk,
  and a battery supply would have saved this one. The agents cannot do it: the server is not on this machine.
- **The first 2,000,000 colonists set the pace.** They open the citadel, which opens the treasury, which pays for the capture pilot.
- **"187 hops from Terra" was not so.** The home choice counts hops on the few warps known in the first 20 minutes. Corp-d's real trips were
  12 out and 17 to 25 back, corp-c's 13 each way (its choice said 61). Do not judge a home by that figure.
- **An alien's fire can be priced:** each fighter it throws costs its offensive odds over our defensive odds. See `LONG_TERM_ISSUES.md`, "Built 06:32".
- **A capture pilot must not wait beside its target.** N'pok took 115,442 from the Soyuz and 37,209 from its partner in five and three volleys.

## Setup of the fifth game

`corps.json` has `corp-e` (Meridian Collective, memory "veteran") and `corp-f` (Halcyon Syndicate, memory "veteran-b"), both without a batch.
Once the game is reset: `Corp.ps1 create -Corp corp-e`, and `-Corp corp-f` when its three members are in the game.

# The fifth Game X (corp-e and corp-f, from 2026-12-28): learning evil play

Measured results stand in each member's `EvilPlay` journal; this section holds what they showed.

## The first half hour

- **Ports around StarDock (2623) are Federation ports.** 7147 and 17956 refuse every attack ("Attacks on Federation ports are prohibited!"). It costs
  nothing: alignment 0 -> 0, experience unchanged, over 100 tries. Their sectors count as FedSpace, as StarDock's does, so colonists
  must be carried further out to be dumped. Port attacks now wait for 5,000 fighters and 500 shields (user: a stronger ship first).
- **Dumping colonists cost no alignment.** At least five loads of 67 by corp-f's three members, jettisoned in 17956 at 0 to 2 experience: 0 -> 0. The game's
  own status 10 seconds after the first still read `Alignment=0`. The instructions say it leaves "a negative impression"; the user thinks the
  penalty may be turned off in this game. Each member tries at most two more loads once it has 1,000 experience.
- **World Trade first** (user): it earns the credits and experience a pirate needs. Corp-f's pilots went from about 21,000 credits to 1,000,000 in under
  fifteen minutes, at next to no experience. Turning evil waits for 500,000 credits or 1,000 experience, and then goes by killing colonists on a planet,
  good-ranked aliens and, from 5,000 fighters and 500 shields, ports outside FedSpace.
- **A scanner comes before any evil trip.** Without one a ship enters no unexplored sector, so all three of corp-e's trips to Terra ended where they began.
- **A corp forms in under a minute** once its leader is chosen (07:59:54 founded, 08:00:33 all three in). The choice waited five minutes for
  members four and five of a corp of three; the launcher now tells each member the corp's size.
- **Terra is four jumps from StarDock** (2623, 17956, 9, 2, 1): eight seconds one way.
- **Call home needs a home.** A corp without one now docks at StarDock.

## Ways to turn evil, from the SWATH page (http://www.swath.net/?page=WaysToTurnEvil)

Players' advice for the original game; what holds here must be measured. A summary of it that reached us read CBY as "Crewed by You":
**CBY is the computer's Begin Self Destruct**. It costs the ship and the experience, and our pilots do not use it.

| Way | Said to cost | Here |
|---|---|---|
| Attack a crippled port with 1 fighter at a time | -5 each | Federation ports refuse; others untried |
| Kill colonists on a planet | -1 each; one player says once a day | built, to be measured |
| Blow up a planet with colonists aboard | "quite a bit", and perhaps the ship | we kill the colonists first |
| Jettison colonists outside FedSpace | -100 for 90 | **-1 each** (123 dropped: 21 -> -102), but only the first drop |
| Post a contract in the Underground (`tt-buster.ts`): the Grimy Trader sells the password (topic "mafia"), any name will do, also one's own | 250 credits a point; shut from alignment 200 up | built, to be measured |
| Curse at the Grimy Trader | -1, and -1 experience | not built |
| Kill a good player's fighters | grows with their alignment | not built |

Order for our pilots (user: "try all the methods that don't get you blown up first"): the contract, then colonists on a planet and the planet
itself, then good-ranked aliens; ports only in a strong ship; self-destruct never. Each way is tried twice, and goes on only if it costs alignment.
A wrong password again and again gets a pilot murdered in the Underground: ours knocks once a visit.

### Only the first colonist drop counts (2026-12-28)

- A point for each colonist, once: 21 -> -102 with 123, 36 -> -64 with 100, 60 -> 1 with 59, 71 -> 1 with 70. Every later load by the same four
  pilots, about twenty of up to 125, cost nothing, and the game no longer printed "holds of Colonists jettisoned into deep space". Drops at exactly 0,
  before the first tax, counted for nothing either.
- So the one drop is a full load. Two readings before this one were wrong (that 0 alone is frozen; that only a drop from above zero counts), and the
  second cost corp-e's 02 and 03 their drop: 59 and 70 colonists where 125 fitted. A new login does not renew it (125 each at 09:54 and 09:55,
  still at 1). Whether a new day does is not known yet.
- Corp-e's CEO, whose drop was unused, went 6 -> -84 with 90 colonists and kept its 1,583 experience.
- "Rob this Port" is on the port's menu at -102 and was not at -64 (57 visits), so -100 is the line on Game X.
- Corp-f's 03 turned evil in one minute, lost no experience, and stayed in the corporation at -102 with its CEO at +36.

### Killing colonists on a planet (2026-12-28, not finished yet)

- On the planet: Z ("<Destroy Planet>"), then A ("Attack Colonists"), then the game asks "Do you wish to kill off some Colonists?".
- Corp-f's 02 landed 100 colonists on 'Halcyon Bust 12782' and reached that question at 09:35 UTC. Our dialog did not know it, and the ship was
  disconnected after 90 seconds. It is answered with yes now.
- At 11:50 the next question came: "Remember that your fighters will be used up after a few thousand firings. Halcyon Bust 12782 has 400,000 Colonists
  on it. ... How many fighters do you wish to use? 442 [0 to quit]". We sent 0, reading the number in the bracket; the one before it is what is
  aboard. Two visits, nobody killed, alignment unchanged.
- At 12:26 the first kill worked: 221 fighters, "For killing off 221,000 Colonists, your alignment went down by 22 point(s)." The 221 fighters are
  gone, experience did not change, nothing blew up. So one fighter kills 1,000 and 10,000 dead are one point: from 0 to -100 takes 1,000 fighters
  and 1,000,000 colonists, about eight loads of 125 thousand.
- At 13:09 160 fighters took corp-f's 02 from -86 to -102, and it stole its first Equipment two minutes later. The whole way from -64: 381 fighters,
  no experience and no danger. It is the way for whoever has the fighters; the contract is for whoever has the credits.

### Why no steal ever worked (2026-12-28)

"Which product? (1)Fuel Ore, (2)Organics or (3)Equipment (Q=Quit) ?" wants the number. We sent E, which the game ignores, and hung 90 seconds every
time, at a dock with 1,760 Equipment as at an empty one. A dock holds stock at a selling port, or at a buying port where somebody has sold.

### The first steal (2026-12-28 10:29 UTC)

Corp-f's 03, at -102 with 1,934 experience, sold 125 Equipment at 7147 (SBB) and took 123 back: "Success! For stealing from this port, your alignment
went down by 22 point(s). and you receive 11 experience point(s)." The dock showed 123, which was the limit, not the experience.

More steals on the same circuit (10:29 to 10:45 UTC): thirteen in all, no bust. A full load of 125 costs 22 alignment and gives 11 experience;
18 to 24 holds cost 3 or 4 and give 1 or 2: about one alignment point per 6 holds, half as much experience. A sold load brought about 14,000 to
24,000 credits. A buyer's dock holds what traders sold there and nothing refills it by itself: 3852 gave 24, 20 and 18 holds in turn, so a port that
gave less than half a load is now left for 30 minutes. In the mixed corp the thief's money goes to the good CEO; no one was put out.

Stealing or trading (2026-12-28): a 20-minute circuit between two ports made 764,112 credits and 388 experience in 37 steals, for 768 alignment
(-354 to -1,122), about 400,000 in ten minutes. World Trade in the same kind of ship made 800,000 to 1,300,000 in its good ten minutes, and more
experience. So with 125 holds a steal is for the alignment, not for the money, and the 40 minutes of trading between circuits stay.

The first bust (12:05:52, at 10382) came after 79 good steals: "Suddenly you're Busted!", 11 cargo holds and the whole cargo gone, alignment -11, 426
experience lost (a tenth), title down to Robber. That is as much experience as 38 full steals bring. The second bust (12:28:13, at
7147) cost the same tenth: 97 steals, two busts, close to the one in fifty that players quote. Both were the second steal at a port within a minute,
but so were most of the good ones: nothing shows yet that the pause matters. A busted port is left alone for a week here; the game's own list is
cleared daily.

### A new corp's first planet stands at home (2026-12-28)

Corp-e's strategist held colonizing at 08:53; the code took that for "the home farms are full" and sent the CEO to farm 9868 with no planet at home
yet. By 12:30 that farm held 624,000 colonists, and the corp had no citadel to work towards, no treasury and no place to bank before the day changes.

### What the login menu's settings say (2026-12-28)

"S" at the game's menu: 3.34b MBBS Gold; "Clear Busts Every: 1 Days", so a busted port is good again after a day, not a week; the game's clock is UTC-7, so
the day changes at 07:00 UTC; stealing from buying ports is on; rob and steal have no delay. The steal and rob factors are not shown.

### What a planet and an alien do to alignment (2026-12-28)

- An evil pilot that makes a planet goes down 10 alignment: corp-e's 03 went -723, -733, -743 with three Genesis torpedoes at home.
- A good CEO of a mixed corp that kills an evil alien rises fast: a Breen Scout (2,878 fighters) gave corp-f's CEO +385 experience and +1,752 alignment
  (171 to 1,923), past the 1,000 the Federation asks for.
- The mixed corp built its first citadel at 14:30, eleven hours into the game, once its CEO ferried colonists without a break: 67 a load, a load every
  100 seconds. All-evil corp-e got its first home farm at 14:40, when its CEO took over a planet 03 had made there.

### Money aboard, no treasury (2026-12-28)

- A pilot with millions aboard flew home to "the corp treasury" that corp-e does not have, into Tan'gapar's Vor'Cha (55,579 fighters), and lost
  3,626,954 credits, a tenth of its experience and the ship (14:15:53). Without a citadel money belongs in the bank (500,000 each), a stronger ship
  or fighters.

### Robbing a port's cash (2026-12-28, only looked at)

P, R, then R for rob instead of S: the port shows "in excess of N credits", nine tenths of what it has; answering 0 leaves at no cost. The safe
amount is experience x 3 (about 12,000 credits for 4,000 points), far under the 25,000 to 30,000 of a full steal, so robbing a port nobody has filled is not worth the
bust risk. The exception is the MBBS "mega rob" (Mombot's `mega`, megarob.ts): a port with 3,300,000 to 6,400,000 credits gives all of it in one safe
rob; of more, take 3,400,000, rob elsewhere and come back. Ports fill up when players buy from them, planet haggling above all: the first four
looked at (7147, 1241, 4708, 10266) showed "in excess of 0 creds onhand" (later looks, to 14:42: most 0, the rest from 1,901 to 11,667, the most at corp-e's own home port: a three-hundredth of what a mega rob needs), asked "How many credits do you want to try to embezzle ? (0 to quit)" and let
us go at 0. The steal circuit now
looks at each port's cash once in six hours and writes it to the journal.

### Inside the Underground (2026-12-28)

The Grimy Trader, asked about "mafia", offers: "Would ye like to know the password to get in?" (12:26). Yes leads to his price ("will ye pay?" in
tt-buster); we said no by mistake. At 12:58 the price
was 20 credits, "The password will cost ya 20, will ye pay?", and the answer 'The password today is ""': the word is empty, most likely since one of
our own cut-off visits sent an empty line at "Great, what is it?". An empty reply opened the door at 13:23. Behind it: "Can you
give me a new password?" No, P, "Which Trader ? (Full or Partial Name)", our own name, "How much do you want to offer? (You have 791,999)" 27750, "For
this malevolent act your alignment went down by 111 point(s)." So 250 credits a point: corp-e's 02 and 03 went from +1 to -110 for 27,750 credits each,
no experience lost, and stole their first Equipment within the minute. This is the quickest way to turn: any trader has the money after one World Trade. No gets "Then why did you ask in the first place?" and his ">" again; an empty line leaves.

- StarDock, U, "Your reply :", and the default password opens the door for both corps.
- Guido then asks '"Can you give me a new password?"', a question that ends in a quotation mark. Our dialog did not take it for a prompt, and all
  of corp-e and corp-f's 02 froze there. The server drops a pilot who waits at it after 24 minutes.
- After Y he asks '"Great, what is it?" >' (11:18). That one ends in ">" and held three pilots again. Inside the Underground any unfinished line that
  stays for a second now counts as a question, so the next unknown one is answered in the script's order.
- By 11:50 the default password was refused: "Get lost scum, or I'll murderize ya!" Three of our visits had been cut off at "what is it?" with
  nothing typed; whether that changed the word or another player did is not known. The word is then bought from the Grimy Trader: StarDock, T
  (Tavern), T, and at his bare ">" the subject; an empty line leaves.
- The new word, P, a trader's name, the credits and Q come next in `tt-buster.ts`; the game's own wording has not been seen yet.

### The game shows its own settings (from Mombot)

"S - View Game Settings" at the login menu; an evil corp reads it once per start. Game X on 2026-12-28:

- "Steal from BUY port: Yes" and "Clear Busts Every: 1 Days": selling Equipment and stealing it back is allowed, and a bust is forgotten within a day.
- No Steal Factor or Rob Factor on these pages, so 70% stays an assumption from an older game.
- "Aliens in game: 0 of max 95": the Breen, Klingons and others are not counted as the game's aliens.

### Attacking a port (2026-12-28)

"Attacks on Federation ports are prohibited!" came at all eight ports tried, most of them in uncharted space: it is the game's warning before an
attack on any port, not a mark of some ports. We answer No, so nothing happens. In an earlier game a barrage of 675 points followed the same warning
and destroyed a new ship. One warning now ends the attacks for the run, and such ports may be stolen from again.

### Why no contract was ever posted (2026-12-28)

The step needs the pilot's trader name and took it from the ship reading, which leaves it empty in this game. Corp-e's 02 stood at StarDock with
755,559 credits at alignment 1 and flew on. It takes the name from the corp bus now. At 10:24 the first visits reached the door; no contract has been posted yet.

### Next to learn: robbing a port's cash (`rob.ts`, Mombot `rob` and `mega`)

- P, R, R, then an amount. The game first says "this port has in excess of N credits"; the true amount is N x 10 / 9.
- A safe amount is experience x 3 / Rob Factor: about 5,000 credits at 1,700 experience, little next to World Trade.
- Mega rob: in an MBBS game (Game X's list says "MBBS") the scripts take 3,300,000 to 6,400,000 in one go from a port that holds that much, whatever
  the experience. Which ports here do is not known; looking costs nothing, as the amount 0 leaves again.

### Mixed corps (user, 2026-12-28: "Trans warp/transport colonization + pirate earners is a thing")

`"playstyle": "mixed"` in corps.json: the CEO stays good, makes and colonizes the home planets and works towards 1,000 alignment, where the
Federation beams it to Terra; the others are pirates. Corp-f tries it, corp-e stays all evil, so the two can be compared. The open question is
whether the game puts out members on the side opposite the CEO's: the `EvilPlay` journal says so if it happens.

### The day's tax and an evil pilot's cash (user, 2026-12-28)

- Once a day, at a login, the game collects the tax from whoever has much more than 50,000 credits: 5% of the credits on hand, and about +1 alignment per 30,000 credits (39,259 credits: +26;
  55,014: +36; 32,017: +21). An evil pilot that logs in with 3,000,000 aboard gains about 100 points and may no longer steal.
- So no evil pilot logs out rich when the day is about to change. The user's order: bank it, transfer it to the CEO, or put it in a treasury; if
  nothing else, buy holds, fighters and shields. A called member now banks at StarDock (the account holds 500,000), then deposits in the
  home treasury, or without one buys holds, fighters and shields. It keeps 350,000 to work with. The hand-over to the CEO is not built: on its
  own it only moves the tax to another member.

## The steal circuit, from the scripts

`SSM.ts` and `sellSteal.ts` (pink-scripts) work a pair of neighbouring ports that buy Equipment: sell the holds, steal
experience / 21 - 1 holds of the same Equipment back, move to the other port, repeat. `worldSSM.ts` keeps a file of busted ports and never
works them again. A bust costs holds, which `refurb.ts` buys back. Our busted ports and the last port stolen from are now saved with the agent, so a restart does not forget them.

### World SSM by script, like World Trade (user, 2026-12-28)

There are several WorldSSM scripts in `LLMProxyScripts/trading-cashing`: `2-worldssm.ts`, `worldssmsupg.ts`, `supgworldssm20.ts` and two `pinkssm`. The user's
pick is SupG's World SSM 2.0. It walks with a holo scanner until two neighbouring ports both buy Equipment, then loops: steal, sell back, move.

Compare every steal run with World Trade, which costs no experience: corp-e's 03 made 1,250,000 credits and 1,170 experience with it in the seven minutes
after 16:35 (2026-12-28), while 02's step-by-step circuit of 21 minutes made 16 steals, 241 experience and 321 points of evil alignment. By hand, stealing is for
alignment; only the script can compete on credits. Corp-f's two circuits to 17:04 agree: 35 steals without a bust gave
303 experience and 479 points of evil alignment in 20 minutes each.

**The script is the best earner of this game so far** (both corps, 2026-12-28 18:00-18:16, ships with 83 to 100 holds):

| Ship | Steals | Busts | Credits | Minutes | Alignment | Experience |
|---|---|---|---|---|---|---|
| corp-f 02 | 53 | 1 | +637,516 | 3 | -963 | 19,105 to 17,624 |
| corp-f 03 | 104 | 1 | +1,155,499 | 4 | -1,567 | 17,400 to 16,316 |
| corp-e 02 | 10 | 1 | +122,574 | 3 | -147 | 9,644 to 8,744 |
| corp-e 03 | 77 | 1 | +1,050,322 | 7 | -1,395 | 17,046 to 15,966 |

A steal of 100 holds pays about 12,000 credits, 9 experience and 18 points of evil alignment. Four busts in 244 steals: one in about 60. A bust takes a tenth of the
experience and some holds, and shuts that port for a day. World Trade earns about 90 experience a minute, so a bust at 18,000 experience is paid back in 20 minutes.
100 holds need only about 2,100 experience, so experience above that is for hulls, not for stealing.
A toll fighter at a port is worth paying: `P`, then `Y`, 5 credits.

Blowing up a corp planet (one detonator, no colonists on it, 2026-12-28 19:00): alignment -1, experience +50. Making it changed alignment by -10 for an evil CEO and gave 25
experience. So planet busting turns nobody evil here and is a poor way to rank; stealing 100 holds gives -18 and 9 in a second.

The bust is plain chance, about one steal in 45 (32 busts, 3 of them for docking at a busted port, in 1,318 steals by six ships on 2026-12-28). The first steal at a port
(3.0%) is no worse than a later one (2.0%), nor a port nobody stole from before (3.5%) than one used earlier (2.6%), nor the twentieth in a row than the third; the gaps are
within chance. So no port or run length is safer: only the tenth of experience at stake counts. A steal of 100 holds gives 9 experience, so stealing alone holds
experience near 4,000; a pirate above that keeps its rank by World Trade between circuits.

A port that busted you busts you again for merely docking to trade: "(You suddenly remember that you were caught stealing here before)". Each costs the same tenth of
experience, two or more holds and the cargo: 560 experience at 11127, 1,429 at 3981, 1,946 at 29235 (2026-12-28). So World Trade and the citadel scripts must know the
bust list too, not only the thief. The first bust at a port can come on the very first steal: 02 lost 2,162 at 29235 with none taken.

SST (sell, steal, transport; `includes/sst--*.ts`, read 2026-12-28, not built) is the same loop with two ships: `x` to the other ship takes the place of the move.
It saves turns, and this game has no turn limit, so it steals no faster than the script. It would allow two ports up to 5 hops apart (a Saber BattleShip's transport
range; a Daedalus GunStar's is 6) and pay no tolls. That is worth a second 100-hold ship only when neighbouring pairs run out through busts.

- Our step-by-step circuit did 17 to 47 steals in 20 minutes, as every hop brings a status check, a scan and a decision. The dialogue itself, sale and
  steal, takes about two seconds.
- The agent now writes a script for each run (`SellStealMoveScript.cs`): it picks the pair from the map, within 12 hops, flies there with Equipment aboard, and the
  script does up to 40 rounds. The old circuit remains for places without a pair.
- Changed from SupG's: (1) it sells first, so the load it brings fills the dock; (2) no port upgrade when a dock is empty, since that raises alignment (300 units: +45 here);
  (3) a bust ends the run instead of flying to a Class 0 port; (4) SupG's version saves busts from its file as `$busts` and looks them up as `$bust`, so it would work
  a busted port again.
- Script engine rule: after a trigger fires on a prompt, no trigger fires for the rest of that line. Waiting for the end of the prompt just answered never ends.
- `SellStealMoveScriptTests` runs the script in the real engine against two simulated ports.
- First runs in the game (corp-f, 2026-12-28 15:57-16:00): 40 steals in 0.9 minutes, against about one a minute step by step. But 03 began with one hold of
  Equipment, and a steal takes back only what was just sold: 40 holds, +5,102 credits. 02, with 17 holds, made +35,656 in 24 seconds. A load of at least half the
  stealable holds is now needed first, bought at a port that sells Equipment. A hold sells for about 110, so 100 holds should bring about 11,000 a steal.
- With a full load it did: corp-e's 03 stole 1,000 holds in 10 steals, +121,765 credits in 18 seconds, and was then caught (16:20; experience 10,891 to 9,887).
- The port's percentage and price stay as they were, since the steal takes back what was sold.
- A steal can fail at any size. 03 was caught taking 100 holds and 02 taking 17, both with about 12,000 experience, where some 580 would be allowed. A bust takes 10% of
  the experience (1,224 and about 1,200), a tenth of the holds (9 of 100 for 03), the cargo and 9 alignment. Three busts so far, too few for a rate:
  the script runs with real loads ended after 10 and 15 steals, the slow circuits before them went 68 steals without one.
- Corp-e's 02 had one steal at 100 holds for +10,896 credits (16:25), then met a guard: another player's or alien fighters at the second port end a run.
- The holds a bust takes are bought back at the next StarDock visit, and World Trade earned 03 of corp-f 2,180 experience in the 24 minutes after its bust.
- The script engine takes a folder that holds an `include` folder for its root, once it has run a script from there. `trading-cashing` has one, so a relative
  `trading-cashing/...` is found the first time only. Scripts must be started by their full path.
- One-hold steals gave 1 experience and no alignment change in 40, so alignment is moved by holds stolen, not by the number of steals.

### Homes, citadels and contracts (2026-12-28)

- The first citadel's price depends on the planet: class M 2,000,000 colonists, class H 1,600,000, class O 2,800,000 with 40,000 Equipment.
- A corp's home moves to its most developed farm while no home planet has a citadel. A full home (5 planets) uses the planets standing there.
- A contract in the Underground that takes a pilot past -100 costs a few thousand credits once the door's word is known. The word costs 100,000 at the Grimy Trader, and
  is the same for everyone until somebody resets it, so the first member to buy it tells the corp. Corp-e's 02 and 03 each paid, and its CEO still had none.
- "Steal circuit ... credits -1,428,752" was no loss: the pilot had bought fighters for over a million on the way. The script reports its own earnings.
- Port cash seen by looking (Rob, amount 0): mostly 0, else 1,500 to 12,000, and 36,589 at sector 21. A mega rob needs 3,300,000.

### Other corporations' tolls and truces (user, 2026-12-28)

- Another corporation's toll post (up to 100 fighters) is attacked by default, by the ship and by the scripts. One toll fighter cost a ship 1 to 9
  fighters (corp-f's 02, 18:08) and no alignment message came with it. Larger guards are left to the war orders: the ship retreats.
- A ship too weak to beat even one fighter (an escape pod) still pays, or it could not get home. Aliens' tolls are paid as before.
- A truce exists only between CEOs, by what they say on the Federation comm-link: one offers, the other agrees, either can say that it is over. While it holds,
  our ships pay the other corporation's tolls and leave its ships and planets alone, except a ship that fires on us.

### Steal on, do not rest (2026-12-28, 20:44 UTC)

- By script: 1,756 steals, 31 busts (one in 57), 20,371,024 credits in 57.5 minutes of running: 354,000 a minute. World Trade made corp-e's 03 130,000 a minute.
- A steal gives some 10 experience, a bust takes a tenth. So experience settles near 5,000, and 100 holds ask only 2,100, 165 holds 3,500. The rests of up
  to 20 minutes, meant to win experience back, protected nothing; and World Trade, once started, ran on until the next stop to bank.
- So an earner whose experience covers its hull's holds one and a half times goes from one circuit straight to the next, with a refit after a bust (it takes
  holds) and a deposit when one is due. The CEO still rests, for it has colonists to fetch. Live with the restart after 22:10 UTC.
- To watch: whether ports without a bust run out nearby (a bust closes a port for a day), and the lower rank.

### Mega rob, SDT, SST and furbing (user, 2026-12-28)

An untouched port holds next to nothing (25 looks: 0 to 13,643 credits), which says nothing against robbing: the pirates put the cash there themselves.

- SDT (sell, dump, transport) is part of the mega rob. Two ships stand at ports with planets under them: dump the product on the planet, transport to the
  other ship, sell there, and so on. It needs planetary trading, several planets and upgraded ports.
- Every purchase leaves its cash with the port. Once enough is loaded the pirate steals it in one mega rob, which needs MBBS mode (Game X has it).
- First come SST and furbing: the same idea without planets. Two steal ships, and somebody who tows furb ships and fighters to the thief.
- Order for us: SST, then furbing, then SDT with the mega rob, once there are several planets and upgraded ports.

What the scripts do (`1-sst--pink-scripts3.ts`, `sstsupg.ts`, `furbsupg.ts`, `refurb.ts`), and what we measured:

- SST: a ship at each of two ports that buy Equipment, within transport range. Sell, steal, beam to the other ship, repeat; never the last port again.
- Each ship must bring its own load of Equipment: a port's dock holds only what was sold to it.
- Beaming to a ship prints the ship list a second time, and Q leaves it.
- A steal takes 1.31 s, of which the move is 0.30 s; the rest is eight waits for a prompt. SST saves turns, and Game X has unlimited turns. Typing the
  answers ahead, as the scripts' fast mode does, is what should save time. The dock then holds what was just sold, so only a bust can surprise.
- Between 20:12 and 21:20 UTC the pirates spent 2 to 12 minutes of an hour stealing. After a bust they were away for 10 to 45 minutes, resting and refitting.
  Recovery, not the steal, is what limits the income.
- Furbing: a mate buys cheap personal ships at StarDock, fills their holds and tows them to the thief, who destroys them and salvages the holds. A corporate
  ship cannot be attacked.

### What raises the risk of a bust is still open (2026-12-28, 2,319 tries)

- 44 busts, 1 in 53.
- The load is not it: over 70% of the safe limit (experience / 21) 1 in 94, under 15% 1 in 76, with fewer tries and more busts in between.
- Corp-e's CEO was caught six times in 67 tries (20:58 to 21:40). At 1 in 53 that comes about 2 times in 1,000, so plain bad luck is doubtful.
- One suspect is very low alignment: below -10,000 it was 1 in 31 (10 of 314), above it 1 in 59. The other is low experience. Both were found by looking
  through the same data, so they need new data. Every script run now writes down the experience and alignment it began with.

### Typed-ahead stealing works (2026-12-28, 22:13 to 22:28 UTC)

- 40 steals take 0.5 to 0.7 minutes instead of 0.9 to 1.1. A bust with the next move typed ahead ends cleanly at the next port.
- After a bust corp-e's pirates steal again within about a minute, where it took 10 to 45. Its 02 and 03 stole 4.7 million credits in 12 minutes.
- Busts take a tenth of the experience and a steal gives about 9, so at 1 bust in 50 steals the experience settles near 5,000 points. That is still enough for
  100 holds (2,100), so resting to win it back is not needed.
- Other corporations' toll posts are attacked now: one or two fighters lost per post.
- Below -10,000 alignment the busts were again more frequent: 10 in 246 tries (1 in 25), above it 5 in 271 (1 in 54). This is new data and points the same
  way as before, but so big a gap still comes up by chance about 1 time in 9.
- The first truce offer went out at 22:19, while corp-f's CEO was logged off.

### The first 45 minutes of typed-ahead stealing (2026-12-28, 22:13 to 22:56 UTC)

- Both corps together stole 21.8 million credits: 2,012 steals, 53 busts (1 in 39).
- Below -10,000 alignment 44 busts in 1,606 tries (1 in 36), above it 9 in 459 (1 in 51). The gap shrank as data came in, and may be chance.
- At 1 bust in 39 the experience settles near 3,500 points (9 a steal, a tenth lost per bust). 100 holds need 2,121, so watch the pirates below 3,000.
- The dock sometimes shows one hold less than was just sold. The game then answers "There aren't that many holds of Equipment at this port!" and takes nothing.
  A script that types ahead must wait for that line too.
- A script engine trap: two include files with the same name share one namespace, and the first one read is used. Mass Upgrade got the old `move.ts` through
  `gather.ts`, so none of our rules in the scripts3 copy ever ran there. Check the compiled labels, not only the text of the file that was edited.
- The CEOs agreed on their first truce at 22:29:07 and broke it at 22:29:14: a mate's ship was at a toll post when the word went out.

### Income holds as alignment falls (2026-12-28, 22:56 to 23:56 UTC)

- Both corps stole 22.3 million credits in an hour: 2,076 steals, 42 busts (1 in 50), all below -10,000 alignment, down to -34,700. The 1 in 36 of the hour
  before was not repeated, so very low alignment does not seem to raise the risk.
- The second truce, agreed at 23:14, held at least until 23:16: corp-f's 03 paid its tolls and nobody attacked.
- Corp-f's treasury passed 60 million at 23:07. Its 02 has flown a Soyuz Destroyer since 23:33, with a TransWarp drive and 111,000 fighters.

### A guarded port gives no report (2026-12-29, 00:37 UTC)

- In a sector with another corporation's fighter the computer's port report says "I have no information about a port in that sector", also after the toll is
  paid and with the port in sight. Seen once, in sector 29829. Trade scripts must go on to the next port.
- The truce of 23:14 holds in both directions: at 00:31 and 00:37 corp-e's ships paid corp-f's tolls.
- 00:25 to 00:43: corp-e's CEO took 4.57 million in three minutes of stealing with up to 175 holds. Big holds and enough experience matter more than anything.
- Pirates that bust several times in a row drop toward 3,000 experience and then trade for a while to recover: both 03 pilots at 00:33 and 00:36.

### Where a pirate's time goes, and is furbing worth it? (2026-12-28 21:00 to 2026-12-29 00:47 UTC, four pilots)

| Share of the time | |
| --- | --- |
| Stealing by script | 16 to 29% |
| World Trade, mostly as a rest after busts | 27 to 43% |
| Trips home (bank, fuel) | 12 to 18% |
| Trips between steal ports | 7 to 19% |
| Trips to StarDock, mostly for new holds | 6 to 10% |

- **Furbing** would save part of the 6 to 10% for StarDock. A bust takes 9% of the holds (100, 91, 83, 76, 70), and the pilots already refit only at every third or
  fourth bust. It is not the first thing to build in a game with unlimited turns.
- **Resting costs money and experience.** A steal gives about 1 experience per 11 holds. At 36 steals a minute that is some 270 to 320 experience a minute;
  World Trade gives 70 to 90. At 1 bust in 48 steals, experience climbs while it is below about 43 per hold, and a full hull needs only 21.
- **Holds are the lever.** Credits per minute of script: 299,000 at 70 to 90 holds, 484,000 at 90 to 120, 1,261,000 at 120 to 200 (ten runs, all but a few by
  corp-e's CEO, so the pilot and ports may play a part).
- A pirate cannot get a big warship through a good mate: the game refused a member without commission who boarded a parked Nebula ("You are not commissioned by
  the Federation to captain this ship", seen 2026-12-01). The Enterprise (160 holds) and the Nova (180) are commission ships too.
- That makes **SST** worth trying for another reason than turns: it can use two cheap ships with big holds that never travel. A Colonial HoloShip has 250 holds,
  costs 71,000, needs neither experience nor commission, and beams 7 sectors. 250 holds need 5,271 experience.

### SST without the second ship (2026-12-29, 01:14 UTC)

- SST beams between two ships to save the turns of moving. Game X has unlimited turns, and a move between neighbouring ports takes about 0.25 s, no longer than
  a beam. After a bust the port is closed to that pirate for a day, so one of the two ships would have to be moved to a new port every minute or two. A single
  ship with big holds should give the same gain.
- The trial: a pirate of the all-evil corp whose experience covers 150 holds (3,171) flies an Oberth Courier (180 holds, 15,000 fighters, 117,000 credits, no
  TransWarp) and parks its warship; below 1,911 it goes back. Corp-f's pirates stay in their warships for comparison. A HoloShip has 250 holds but only 500
  fighters, and the user had such ships replaced because they kept being lost (2026-11-30).
- A number field in the game takes no more digits than its maximum has. "100" typed where 92 is the most becomes "10".

### SST with two ships and a furber (the user, 2026-12-29)

How it is flown:

- The pirate tows two steal ships (Oberth Couriers, Breen ships or HoloShips) to two ports within both ships' transport range, and keeps the large ship with them,
  beaming into it when needed.
- After a bust has taken holds, a furber brings a cheap ship with extra holds. The pirate's steal ship destroys it and takes the holds. Then that SST ship moves to a
  new port and the run starts again.
- How many holds a furb needs is learned by doing it; some TWX scripts help. SDT is much the same once there are several planets.

What the repo already knows:

- Sizes: mombot's `furb` buys 33 extra holds by default, SupG's furb script sends 22 a time.
- The game answers a kill with "You destroyed the ship and salvaged these cargo holds:", then lines such as "17 with equipment". Our logs have three (17, 8, 1),
  none with the destroyed ship's holds, so the ratio is unknown.
- `SellStealMoveScript.Build` already beams between two ships when given both ship numbers; nothing passes them yet. Towing, buying a ship and beaming exist as
  operations.
- Ships: an Oberth Courier has 180 holds and transport range 5, so the two ports and the parked warship must be within five hops. Cheap furb hulls: Peregrine Courier
  (56,000, up to 125 holds), Colonial HoloShip (71,000, up to 250).

Order of work, each taken to stable first:

1. Measure the salvage: the CEO buys a cheap personal ship with a known number of holds, tows it to corp-e's 02, who destroys it. Two or three sizes.
2. Two steal ships: a second Courier for 02, placed at the two ports; pass the ship numbers to the script; move a ship after a bust.
3. The furber routine: deliver when holds fall below the line, using the ratio from step 1.
4. Compare credits a minute against one Courier moving between two ports (7,079,752 in 20 minutes, 2026-12-29 02:53 to 03:14).

### Which hull for SST (2026-12-29; the user: rank on transport range and holds, fighters counting a little)

Ranges are read from the game's ship catalog pages in the logs. Score: holds 50% (of 250), range 40% (of 7), fighters 10% (of 15,000). Only hulls an evil pirate
can buy and afford: no commission, no 65,000+ experience, not CEO-only.

| Hull | Holds | Range | Fighters | Cost | Score |
|---|---|---|---|---|---|
| Colonial HoloShip | 250 | 7 | 500 | 71,000 | 0.90 |
| Oberth Courier | 180 | 5 | 15,000 | 117,000 | 0.76 |
| Hokulea Transport | 200 | 5 | 3,000 | 72,000 | 0.71 |
| Yorkshire Freighter | 150 | 5 | 4,000 | 72,000 | 0.61 |
| Peregrine Courier | 125 | 4 | 5,000 | 56,000 | 0.51 |
| Steamrunner | 140 | 3 | 9,000 | 87,000 | 0.51 |

HoloShip for the two SST ships: the most holds, the longest range and the cheapest of the top three. Its 500 fighters are its weakness, for a ship left at a
port; the single-ship trial stays on the Oberth Courier.

### How an empty ship is offered to an attacker (2026-12-29, from mombot's combat.ts; not yet seen on Game X)

- `Attack <trader> [<corp>]'s unmanned <hull> (...) (Y/N)`. The game offers our own corporation's empty ships too, which is why mombot passes them by.
- `FurbTarget.Matches` accepts only an "unmanned" offer naming the expected owner and hull, so a manned flagship or another parked ship can never match. Nothing
  attacks with it yet.

Next for the salvage measurement: the CEO buys a personal HoloShip or Peregrine Courier with a known number of holds, tows it to 02, and an attack operation
answers yes only where `FurbTarget` matches.

### Plan for the salvage measurement (2026-12-29, not built)

The ship swap (`TryRunSwapAsync` and the spare stocking beside it in `AutonomousTestWorker.cs`) already buys a hull without trade-in, tows it, and reports
failures. Reuse it rather than write a second one:

1. The CEO at StarDock buys a Peregrine Courier (cheapest; starting holds still to be read from the ship's status after purchase), buys a known number of
   extra holds, tows it home (`TowOwnedShipAsync`), releases it and posts `furb|sector|hull|holds` to the team.
2. 02 comes home to bank every 10 to 20 minutes. At home with a fresh `furb` post it calls `AttackUnmannedAsync(CEO, hull, fighters)`, and journals the holds
   put in against `CombatText.SalvagedHolds`.
3. Unknown, so journal the whole reply the first time: whether the game asks for a second confirmation before attacking a corpmate's ship, and what the
   attack costs in alignment or experience.

### Busts clear at the daily reset (user, 2026-12-29)

All port busts clear at 07:00 UTC, not 24 hours after each one. `CorpPlaystyle.BustStands` follows that.

### Out of a toll trap by transporter (2026-12-29)
A pilot too broke to pay a toll in a dead end can transport (X command) to a ship parked at home if it is within the flown ship's range
(Defiant: 15 hops). The toll trap does not stop the transporter. `TryBeamOutOfATrapAsync` does this after 15 minutes.

### How SupG's SST script works a port and a furb (`Legacy/TWX-Scripts/SupG/SSTSupG.ts`)
- Steal size is experience divided by a steal factor (21 by default), capped at the holds aboard.
- "There aren't that many holds" does not end the run: it upgrades the port's Equipment (`o3`, one unit per 10 holds wanted, plus 1) and steals again.
  Not for us: our script leaves this out on purpose, because upgrading a port raised alignment (+60 seen in Game X), and none of 471 runs since 07:00
  on 2026-12-29 ended on a short port. ("A steal takes only N holds" is about the pilot's experience being low, not the port's stock.)
- On a bust it furbs at once: `a`, waits for the offer naming the furb ship `... (Y/N) [N]?`, answers `y9` (9 fighters); "You destroyed the ship" means the holds
  were salvaged. It answers N to every other ship offered. This fits the unmanned-ship offer and `FurbTarget` already built.

### A furb ship must not be a corporate ship (2026-12-29, from the TWX scripts)
The game refuses an attack on a ship registered to the attacker's corporation: "SAFETY OVERRIDE ENGAGED! Attempt to attack Corporation...". The ship the CEO
brings for the salvage test (and any later furb) must be bought as a personal ship, and the attacker (`AttackUnmannedAsync`) is a different corp member.
Not yet seen on Game X: whether a mate's personal ship is offered without any other refusal.

### Fake busts (2026-12-29, from SupG's SST script and today's logs)
TWX scripts treat "Suddenly you're Busted!", seen on docking before any steal, as a *fake* bust, and furb differently for it. Stealing from the same port as
your last steal is what invites one. None appears in today's Game X terminal logs: every bust was a caught steal ("Busted!", and alignment goes down).
`FindStealPairAsync` already skips the last-stolen port, so nothing to change.

## ls_FURBY: the other kind of furb (read 2026-12-29)

`Legacy/TWX-Scripts/ls_FURBY.ts` is a self-refit, not a donor ship: a red ship TransWarps to one of its own fighters next to FedSpace, walks to sector 1, buys
holds at Sol and blind-warps back. It refuses to run without TransWarp, fuel for the trip and turns, and reports fighters, shields and limpets lost on the way.
It needs no second pilot, unlike the SST furb with an attacked donor hull. Our pilots already refit at StarDock, so nothing new was built from it.

## Robbing ports: what natural ports hold (2026-12-29)

Across 155 ports looked at by both corps, 107 held no cash, 16 held over 10,000, 4 over 50,000 and the most was 113,682. A mega rob needs a port loaded by
trading into it (SDT with planets under the port); looking around for rich ports does not find one. Looking is free, so it stays on.

## Mombot furb defaults (help/furb.txt, read 2026-12-29)

Mombot `furb` buys a ship and delivers it to a corpmate to attack: by default ship letter H with 33 extra holds. Its "CK furb" mode varies the order (33 holds
on H, or 97 on O as the "fake"). The SST and SDT modes are compiled (`.cts`) and could not be read, and the help says nothing of how many holds the attacker
gets back: that still has to be measured in game before building the furb run.

## Steal pairs run out (2026-12-30)

Game X has about 328 pairs of neighbouring buying ports. A heavy stealer busts enough of them in a day that none is free before the 07:00 reset (277 standing
busts left corp-e 02 none). Ports two warps apart are the next supply (241 free at the same moment); the script moves one warp at a time through the sector between.

## Steal size does not change the bust rate here (2026-12-30)

Across 53,390 script steals since 12-28 20:00 UTC the bust rate stayed between 1 in 37 and 1 in 45 whether the trader took close to
experience/21 holds or well under experience/45. Stealing the full load the agent works out (experience/21 - 1) costs no extra busts, so
it stays. The server does not show its steal factor in "View Game Settings"; 21 is the agent's assumption and has held.

## Old busts do clear, and bust streaks happen (2026-12-30)

corp-e 02 busted 16 times in 22 minutes (09:07-09:29 UTC), most at ports it had busted the day before. Test: in steal pairs where only
one port was busted before, the old port and the other one busted about equally (26 and 32 today, 154 and 171 the day before), so the
daily clear works. The trader's whole-day rate was still 1 in 38. No change to port choice.

## Some evil aliens show no rank (2026-12-30 12:03)

corp-e 03 killed "Qiza Kiusop" (Breen Scout) in a grid hunt: +197 experience, +1,132 alignment, the wrong way for an evil pilot. No rank
showed in the scans or hit reports, so the villain filter could not tell. About 1% of that pilot's -109,000; left as it is. Only three
fights since 07:00 UTC moved alignment upward. If it grows, read the alien rankings for alignment before hunting.

## Busts come in clusters, and experience recovers by itself (2026-12-30 07:00-15:44)

Hourly bust rates ran from 1 in 28 to 1 in 47, with no pilot caught twice at one port. After a bad half hour (1 in 31, both main steal ships
down to about 2,200 experience) the same ships were back to 3,200 and 4,500 half an hour later at 1 in 47. No pause or change is needed for a
dip like that.

## Mega rob: no port is near ready (2026-12-30 18:14)

`megarob.ts` robs only when the port shows at least 2,970,000 ("in excess of", nine tenths of its cash, so 3,300,000 held), takes the whole
amount up to a shown 6,400,000, and above that takes 3,400,000 and sends the pilot to rob elsewhere first. Today's 92 looks at 72 ports
found cash at 31, over 100,000 at only 2, and 187,980 at most (12396). Ordinary stealing and gathering do not load a port that far. A mega
rob needs a port loaded on purpose (SDT or planet haggling), so it waits for that step.

## A refused steal ends the pair (2026-12-30)

195 of the day's 856 busts, 23%, were fake busts: the dock refused the steal ("There aren't that many holds"), the script went on to the
other port, which was the last one stolen from, and stole there again. That is an automatic bust, costing a tenth of the experience and the
port for a day. The run now ends instead and the refusing port rests 30 minutes.

Radio lines were being cut at 150 characters mid-sentence by our own filter. They now end at a whole sentence, and the models are told
at most 20 words.

## What furbing would save (measured 2026-12-31 02:20, from the last 14 hours)

The two steal ships spent only 122-149 of about 853 minutes inside the sell-steal script. Gaps after a bust had a median of 1.3-1.9 minutes
and added up to 480-574 minutes; the other pilots' medians were 8-9 minutes, but they have other duties. A steal ship refits about twice a
half hour against 6-9 busts, so bringing holds to it (furbing) reaches only a few of those gaps. Before building furbing or SST, split the
gap into its parts (finding a pair, travel, refit, other errands) and shorten the largest.

## Where a steal ship's time goes (2026-12-31 00:00-02:44)

Steal script running: 9% of corp-f 02's time and 19% of corp-e 02's. The rest: travel to a pair, steal port or home; trips for strike fuel;
farm, Terra and yard errands; and on corp-f 02 16% holding. Of 70 Equipment purchases, 13 were followed by more than 30 s of holding on the old
cargo figure; the ship is now read again after the purchase. Still to shorten: strike-fuel trips by the steal ship.

## Holds, not experience, now limit a steal (2026-12-31 03:45)

A steal takes experience / 21 - 1 holds, no more than the ship has. corp-f 02 flies 137 holds and has 8,564 experience (13,088 an hour before),
so anything above about 2,900 adds nothing per steal, about 20,600 credits each. A rob would grow with experience (the scripts' MBBS figure is
about 3 x experience), but the ports we sell to hold little cash, so the next gain is more holds: compare steal hulls by holds and range
before building furbing or robbing.

## No hull beats the steal ships' for holds (2026-12-31 04:20)

Hull screens seen: Oberth Courier and Marauder take 180 holds (range 5 and 10), Defiant FlagShip 175, the rest 150 or fewer. Both steal ships
already fly a 180-hold hull; they carry 137-164 because busts take holds. A trip for holds is made only under three quarters of the maximum
(135). Refits already take 9-14% of a steal ship's time, and a tighter threshold would add about as much travel as it adds yield, so it
stays. Furbing (holds brought to the ship) is what would keep them full without the trip.

## How SupG's furbing script works (FurbSupG.ts, read 2026-12-31)

- The furber halts unless their alignment is at least 1000. corp-f's 01 stays good (alignment 6,827 at 2026-12-30 21:08), so qualifies.
- A pirate asks over subspace with a trigger phrase ("furb my ta"); the furber finds them in the corp list, buys furb ships at StarDock and
  tows them over one at a time, five a request. A second phrase asks for a larger delivery after a fake bust.
- The script announces 22 holds a furb. How the pirate takes them over, and what a furb costs here, is still to be measured before building.
