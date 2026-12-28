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
