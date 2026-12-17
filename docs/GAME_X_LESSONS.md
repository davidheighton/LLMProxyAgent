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
