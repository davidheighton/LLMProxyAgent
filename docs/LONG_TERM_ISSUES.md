# Longer-term issues

Problems that need more than a check-in to fix. Each check-in adds what it finds and removes what has been fixed. Cleaned up on
2026-12-26, when the third Game X ended: fixed entries and those about that game's own ships and planets are gone (git and
`GAME_X_LESSONS.md` keep the lessons). "Seen" is the last date the problem was observed. Causes are only stated where they were confirmed.

## To check in the new game

The code for these is new and has had little or no play:

- Prize calls: the named mate comes at once, the others after 45 seconds. Does the ship stay, and is it taken?
- Capturing an empty ship with small shots, and the smaller finishing waves (0.45 times what the prompt shows).
- Capture pilots leave big aliens within a second or two, and still capture.
- The cost of return fire against the 1.25 estimate.
- The CEO's planet sell-off: whether it makes a trip that pays.
- A second hull of the same kind gets its own name ("MC NovaB 01").
- The notice after a server rollback, and radio messages waiting for a dialog under way.
- An alien of unknown hull with more than about 15,000 fighters is no longer hunted alone.
- The first hour. On 2026-12-19 all six ships armed and bought a scanner down to about 100 credits, and earned nothing for some two
  hours. A new ship now arms with what is left above 55,000 credits, buys the Holo scanner and starts World Trade; a poorer one takes
  the Density scanner. Watch for "TWX World Trade mode started" within minutes of the first StarDock visit.

- Corp members no longer ask for strategic reviews (47 model hours last game, 62% "no change"); solo players still do. Watch that a corp
  ship without a role or scanner keeps working on the fixed goal "Earn credits for the corp with safe, verified port trades."
- Strategist requests that cannot take effect are refused, and a setting is not turned back within three hours. The journal says "CEO
  strategist, not applied: ..." with the reason. The hold is kept in memory only, so a restart clears it.

## Costing time

| Issue | What was seen | Seen |
|---|---|---|
| Decision cycles stuck for about 100 s | In RunPlanetTrade, WorkHomeCitadel and the CIM refresh. From the next game a wait for Mass Upgrade or Mass Colonise is no longer counted, so what is left is real. | 2026-12-26 |
| World Trade tracking is lost while the script runs | The agent sends other keys into a running World Trade session. | 2026-12-26 |
| Fuel depot stocked one hold load at a time | Corp-b's CEO needed 25 loads of about 175, and the planet trade waited all that while. A bigger hull or the planet trade itself should bring the fuel. | 2026-12-26 |
| The capture pilot has nothing to look for | With no sightings it waits at home. Ideas: use spare probes near race space (`dny-print-alien-spaces.ts`, `2-probe--pink-scripts3.ts`). Aliens were seen in 0.8% of visits to named race space against 0.2% elsewhere: too few to build on yet. | 2026-12-26 |
| Farmers with a full site | A farmer whose site is full at its production peak has no rule that moves it on. Left alone on purpose: moving farmers on is what had corp-a's CEO burn through 23 sites. Watch one full site in play first. | 2026-12-26 |
| The strategist's lessons teach little | Lessons with a sector number or a ship's load are no longer kept, which was most of them. It also blames refused jumps on fuel when the signal says NoLocatorBeam. | 2026-12-26 |
| Review prompts carry facts that no longer apply (solo play only now) | Snapshots of an old ship, 41,000 characters on average. ("0 turns" for every milestone is gone.) | 2026-12-26 |
| The pilot prompt describes the Dock Shopper to corp ships | About a dozen sentences on Fuel Ore holds and the scanner script. A corp ship buys its scanner directly, so they only cost prompt space, but the script is still in the action list; take both out together. | 2026-12-27 |

## Learning from game to game

- The playbook memories "veteran" and "veteran-b" hold no lesson at all: 32 finished lives, 0 entries, and the lesson writer was never called
  once. The end-of-life reflection runs in the background and nothing waits for it, so the program closes first
  (`PlaybookLearner.WhenIdleAsync` has no caller). Leave it off: tried on four finished lives on 2026-12-26 (qwen3:4b, a scratch database),
  it wrote wrong lessons. It took ship purchases for trading losses and "0 turns" (turns are unlimited here) for speed. Rewards that
  tell an investment from a loss come first.
- Carried over since 2026-12-26: the odds of alien hulls that earlier corps measured (each at the weight of 10,000 fighters killed).
  The strategist's lessons and the tunables it set are not carried over.

## Game handling gaps

- The hunter arrives, refreshes its status and only then attacks, so a moving alien can leave first. Mombot's "holokill"
  (`LLMProxyScripts/includes/combat.ts`, from line 893) sends the move and the attack in one burst.
- Two corps' toll fighters block each other: no locating beam in a sector the other holds, probes die there, and one corp's World Trade floods
  the other with toll reports. The planet trade skips such ports; hunts and strikes do not.
- A ship held by an interdictor notices and retries, but does nothing to get free (`pinkSSM.ts` has "smart_escape", not studied).
- A planet in the farm records that no longer stands in the sector takes three failed landings to forget, and the count starts again at each
  restart. The landing list shows it on the first try.
- Money and landings go by planet name. New farm planets now take a name nobody at the site has; two members' planets in different sectors
  can still share one. Numbers would be safer.
- Without a Planet Scanner the landing list has no Citadel column, so the ship cannot tell which planet holds the treasury.
- `AlienNames` holds a fixed list of races. A new race would be treated as a player and never hunted.
- A call home is not heard during a long single step.
- A stopped Mass Colonise can leave a ship at Terra with colonists aboard.
- A new capture ship leaves the yard with 0 shields: the shield purchase waits for the yard's cooldown.
- The game cuts a speaker's name to six letters on the radio; sector displays give the full name.
- 25 economic boundaries were recorded as "unclear", so their results teach nothing.
- A rate of return fire per hull, learned like the odds, would be better than one factor.
- Idea (`ls-cimhunter-v20`): a port that vanishes between two port reports shows where a rival moved in. Not verified on this server.

## Decisions to make

- Should two corps on one map compete, leave each other alone or cooperate?
- What should a corp do with a billion credits? There is no setting for more ships, top hulls for every member or a war chest.
- An evil member has no evil money-making role.

## Infrastructure

- The game server has lost its data in each of three games. Back up the TWGS data regularly. `Corp.ps1 status` now
  says whether the server answers; nothing alerts the user by itself.
- A run ends by itself after 7 days (10 hours before 2026-12-26), and ships stop wherever they are. It should call them home first. Restart
  a corp within that time.
- `Corp.ps1 start -Members` or `restart -Members` with a new build force-closes the corp console and the docked windows in it. Restart a whole corp.
- `Corp.ps1 stop -NoHold` closes ships wherever they are; `shutdown` is the safe way.
- `agents.db` (1.2 GB) and `trajectories.db` (3.8 GB) only grow, mostly with records of games that have ended. They need a retention
  rule; nothing has been deleted.
- Harness report files sometimes fail to write with an IOException, and SQLite has reported "disk I/O error".
- The call-home blocks have no tests of their own.
- `design-improvements` has no pull request to `main` yet.
