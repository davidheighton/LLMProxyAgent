# Longer-term issues

Problems that need more than a check-in to fix. Each check-in adds what it finds and removes what has been fixed. Cleaned up on
2026-12-26, when the third Game X ended: fixed entries and those about that game's own ships and planets are gone (git and
`GAME_X_LESSONS.md` keep the lessons). "Seen" is the last date the problem was observed. Causes are only stated where they were confirmed.

## To check in the new game

The code for these is new and has had little or no play:

- LM Studio as the model server (2026-12-28): replayed prompts only, no live game yet. Watch the time of a hunt choice (5 s limit), the radio
  lines, and any "LM Studio answered ... with" error, which means that another model is loaded.
- The CEO at colonist runs in the first hours: it is offered only on the pilot's menu, so it still depends on the pilot choosing it.
- Prize calls: the named mate comes at once, the others after 45 seconds. Does the ship stay, and is it taken?
- Capturing an empty ship with small shots, and the smaller finishing waves (0.45 times what the prompt shows).
- Capture pilots leave big aliens within a second or two, and still capture.
- The cost of a solo fight against the estimate from both hulls' odds ("Built 06:32" below).
- The CEO's planet sell-off: whether it makes a trip that pays.
- A second hull of the same kind gets its own name ("MC NovaB 01").
- The notice after a server rollback, and radio messages waiting for a dialog under way.
- An alien of unknown hull with more than about 15,000 fighters is no longer hunted alone.
- The first hour. On 2026-12-19 all six ships armed and bought a scanner down to about 100 credits, and earned nothing for some two
  hours. A new ship now arms with what is left above 55,000 credits, buys the Holo scanner and starts World Trade; a poorer one takes
  the Density scanner. Watch for "TWX World Trade mode started" within minutes of the first StarDock visit.
  Seen 2026-12-27: all six ships started World Trade within about four minutes, and one earned 581,000 credits in 11 minutes. Three
  then stalled: the CEO had no work without a home sector, one ship never retried a World Trade that had hung, and one was boxed in
  by its own fighters, recorded without an owner. All three are fixed; watch that no ship holds for more than a few minutes.
  The corps found a home before they had planets, and every landing there then waited 90 seconds; that is fixed too.
  Until the corp has planets, every member (the CEO too) now trades, asks no mate for money it can earn, spends at most 150,000 credits
  per visit on arms and buys no second ship. Watch that the first planets are bought at about a million credits, that the CEO then
  stops trading, and that hull orders resume.
- A ship with only the Density scanner found no port in a corp's own space: the World Trade script took a density of exactly 100 for a
  lone port, and each of the corp's toll fighters adds 5. On 2026-12-27 corp-d's 02 and 03 flew about 1,400 moves each in 15 minutes
  without a trade. The script now allows for the corp's own fighters. In a replay of those runs this offered 183 chances to trade
  where there had been none. After the restart at 09:54 all three ships traded within two minutes; 02 went from 26,000 to 166,000.
- Fighters a member dropped before the corporation existed stay that member's own. Mates pay their toll at each pass and never trade
  there. World Trade now replaces a single one with a corp fighter when their owner comes by again; the rest stay closed to mates.
- In a corp's first hours a ship short of holds buys holds on its first arming visit. Corp-d's CEO had 640,000 credits and bought
  200,000 of shields and fighters, but no holds beyond its 40 of 125.
- A trading ship with 200,000 credits and under three quarters of its hull's holds now stops World Trade to buy more. A hold costs 247
  credits plus 20 for each one aboard, so filling a Courier from 40 to 125 is 160,000. Not yet run in the game.
- Four older stops never ran, in 4,918 World Trade runs since 2026-12-10: re-arm a bare ship, leave a pod, fetch the ordered hull, buy the
  Soyuz. They were in a step that is skipped while the script trades. The first three now work from the trading loop, at most one stop per
  30 minutes. The Soyuz stop is removed; capture ships follow the CEO's plan. Watch that ships do not leave their trade too often.
- A donor that had just stopped for one mate ignored every other request for 15 minutes (corp-c's CEO waited seven for its first million).
  Another mate's request now gets through.
- Trips ended at a toll the ship had already paid, 10 times on 2026-12-27, twice with Genesis torpedoes aboard. The encounter check now
  looks past a half-printed prompt. Count "a fighter encounter interrupted the route" after the next restart.
- "No safe route" and "next hop 2623 never appeared as a fresh adjacent warp" (2026-12-27, both corps): every toll prompt shunned a sector
  for 12 minutes, paid or not, and the prompt's event mostly names the sector just left. Trips past the CEO's old personal fighters closed
  the only road from home, and sometimes StarDock itself. Fixed: a paid toll shuns nothing, and StarDock and home are never shunned. Still
  open: after a real retreat it is the sector behind the ship that is shunned, not the guarded one; the event needs the right sector.
- The CEOs' first toll fighters are personal, so corp mates pay 5 credits and a second or two at each. World Trade now swaps them for the
  corp's as it passes. Check that the number of toll prompts between mates falls.
- An escort request no longer outlives its trip, names the trader, and is not taken by a flagship without a TransWarp drive. Corp-d's CEO
  flies such a Merced (no drive, 20 holds, about 490,000 credits): check that it fits both before it is counted on for tows.
- Escorts: the docked ship now hears by post that its escort has come. Watch the first tow ("escort-here", then "Escort tow locked").
- "Backed out of the ... prompt" is logged even when the back-out knew no key and sent nothing (the tow question, 2026-12-27 10:24). The
  command should say whether it sent something.
- Every new character makes one wasted trip to buy a commission-only hull before the plan learns it is not commissioned, and each refusal
  reshuffles roles (corp-c, 2026-12-27 10:22-10:29: colonizer and earner swapped, with colonists aboard). Alignment is known beforehand.
- A new ship is outfitted holds first and keeps a trading stake of about 25,000 credits. On 2026-12-27 corp-c's 02 spent 952,000 credits
  on arming its old ship and buying a new one, and flew off with 12 holds and 120 credits. The new steps have not run in the game yet.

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
- The first citadel: the CEO posts its colonist need and the colonizer brings them (seen working 2026-12-27 11:40). The price's products
  still come 90 units a trip in the CEO's own ship; Mass Upgrade needs 500,000 credits aboard, which an early CEO never has. A trader with
  125 holds could bring the Organics and Equipment. A CEO with under 10,000 fighters does not work the citadel, so its corp hears no need.
- StarDock has no beam for a member under 1,000 alignment, so every trip there is walked (17 to 27 hops for corp-d). A corp fighter one hop
  from StarDock would let the whole corp jump next to it.
- A colonizer on foot kept 80 Fuel Ore in 100 holds and brought 20 groups a trip. Fixed 2026-12-27 but not yet seen running: check that a load
  is near the hull's holds after the next restart.
- Corp-c's 02 tries to land on "Farm 2", a planet that is not there, about every five minutes, right after a delivery. Which routine asks
  is not known; it costs about a second each time.
- Built 2026-12-27 12:08 and not yet seen running (corp-c and corp-d were restarted at 11:33 and 11:38): the CEO carries colonists from a full
  neighbour planet to the first citadel's, asks for no more money than its richest mate can give, and starts Mass Upgrade again sooner.
- Built 2026-12-27 14:05, running from the next restart: express in stages (below); a CEO does not start Mass Upgrade while a mate brings it
  money, nor call one for less than a tenth of what it holds; a donor waits five minutes, not ten, and gives what it can spare of a large request; no torpedo trip with colonists aboard; no
  sector is shunned in the seconds after a login, when the ship does not know its home yet.
- Built 2026-12-27 14:35, running from the next restart: a small toll counts as four hops instead of a wall (corp-d's earner turned back with
  14,000,000 for its CEO after 45 hops round two of corp-c's fighters); Mass Upgrade that could not start tries again after five minutes, not 40,
  and starts with 200,000 credits before the first citadel, which is then looked at every eight minutes. Watch what the tolls cost, and that
  the two corps' ships passing through each other's grids does not start a fight.
- Built 2026-12-27 15:10, running from the next restart: a toll of a few fighters no longer closes a sector for twelve minutes (corp-d's 03 stood
  at Terra with 100 groups, 14:45-14:57, for 5 credits paid next to the only way home), and FedSpace is never closed; an armed ship without a route tries the relaxed one at
  once; after the first citadel the CEO names the next home planet for colonists and carries them from a farm with more than 4,000,000.
  Watch: the class O planet asks for 40,000 Equipment, which may cost more than its citadel is worth.
- Mass Upgrade asks the computer for a port report and waits for it without an end; one report in 222 never came (corp-c, 2026-12-27 15:43:55, the
  home port, which showed nothing at all). The run now rests four minutes instead of 37 after such a stop. The script should ask again.
- Corp-c's CEO holds 1,500,000 while its treasury has 22,000,000, and asks its earner for the money its planets' goods cost. It could draw it, but
  a 15-minute run costs under 1,000,000, so time and holds are what limits it, not money.
- The sell-off sells from stores that are nearly full, whatever a citadel there still asks for: the class O planet needs 40,000 Equipment, which
  may be more than it lets stand. It has sold nothing yet (2026-12-27); check before that planet fills up.
- An encounter that is not a small toll still closes the sector the event names, which is often the one the ship has just left, not the guarded
  one. The guarded sector is on the display above the question and should be read from there.
- Built 2026-12-27 18:00, awaits a restart: the CEO posts the treasury's guard on its citadel visits. Until then corp-d's planet has 55 fighters and
  its earner cannot bank under 20,000,000, for its CEO never holds enough to bank itself. The strategist cannot raise a capture pilot's rule without one.
  The CEO also visits every home citadel, not three planets by role, and a planet that lends colonists keeps the number its own next level asked for.
- Built 2026-12-27 18:34, awaits a restart: the toll's answer also answers the autopilot's "Stop in this sector?" (check that "Fighter encounter
  response failed" stops), Terra and sector moves wait up to three seconds for the prompt, and the CEO reads its mail before it plans.
- Built 2026-12-27 18:38, awaits a restart: an express move pays tolls of up to 500 credits and flies on (P, Y, then N to "Stop in this sector?",
  as the TWX warp scripts do). Express took corp-d's colonizer 12 hops in 4 seconds, 40 on foot, but only once every 20 minutes, for a toll ended
  each return leg. Check: colonist trips of about 20 seconds instead of 95, "[Express] ... toll(s) paid" in the debug log, and no stray keys (NavPoint).
- Built 2026-12-27 19:00: a Mass Upgrade run that ends of itself rests 10 minutes, not 30; refused deposits leave the strategist's news once one went
  through; a message that misstates earner mode is not posted. Corp-c's class M citadel has been building its TransWarp drive since 18:53.
- Built 2026-12-27 19:28: Mass Upgrade asks for a port report again when the Q typed ahead cancelled it (it stalled at 15:43 and 19:20). The trade
  scripts' PPT.ts asks for two reports in the same way ("cr*r ... *q") and could stall alike; not seen so far.
- Built 2026-12-27 20:00: the pilot chooses its ship's next work every four minutes from a menu (gather, citadels, sell, bank, defend) and its choice
  ends that routine's wait; the strategist is woken by a big treasury move, a finished citadel or an attack (ten minutes apart at least); banter is
  written by qwen3:1.7b. Open: the colonizer has almost nothing on its menu (which farm gets the next load would be a real choice for it), hunting
  and refitting are not on it because no wait of theirs can be ended, and qwen3:0.6b, still the model for single moves, chose no better than chance.
- The test ReconnectedSessionResumesExistingAccountLogin fails when it runs alone (also on commit 4273b3b) and passes in the full suite: the login name is
  not typed within 20 seconds. Probably the test's timing on a cold start; not yet ruled out that a very quick reconnect misses its login.
- Fixed 2026-12-27 20:13: a colonizer whose home lies behind an unknown shortcut flew 1 > 3202 > 1 by express for 19 minutes (corp-d's 03, from 19:54).
  Every step was a success, so no watchdog saw it. Open: a watchdog on results, e.g. a colonizer that crosses sectors but delivers nothing for ten
  minutes, would catch the next loop of this kind.
- Pilot involvement, seen 2026-12-27 20:34-20:55 on corp-d: three menus in half an hour, each with one job and carry-on, so little to choose. Planet trade
  joins the menu with the next restart. Still without a wait the pilot could end: grid hunts, the fuel haul, probe scouting, refits.
- Fixed 2026-12-27 21:30: while a farm planet was out on its first planet trade, home moved with it for the whole corp. The CEO took its empty citadel
  for the treasury (0 of 40.8M, earner mode on) and the colonizer followed it with nothing to do. Home now moves only with the treasury planet.
  Left behind: alignment planets in 1644 and 12449, and 9,488 fighters on Meridian 01-0947-2.
- Fixed 2026-12-27 22:00: a request for credits outlived the asker's stay. Corp-c's earner waited for its CEO at port 12106 during a call home (that part
  runs since 21:49), and again after the restart (from the next one). Open: why a CEO with 40M in its treasury asks a mate for 4.7M mid planet trade.
- `Corp.ps1 restart` posts a hold and closes; it does not call the ships home. Use `shutdown`, then `start`. Every restart logged on 2026-12-27
  before 21:32 left the ships where they were. To decide: whether `restart` should call home itself.
- Answered 2026-12-27 22:07: corp-c's planet trades lost money. Its only planet with a TransWarp drive makes Fuel Ore alone (0 Organics, 0 Equipment), and
  ten ports in 24 minutes sold nothing for over a million credits of fuel and upgrades. Fixed: a planet goes out only with goods to sell. Open: the planet
  makes 14,497 Fuel Ore a day itself, so the CEO's 40-load haul to it only helps at the start; and ports that buy Fuel Ore are not planned for.
- Fixed 2026-12-27 22:18, in no running corp yet: the CEO carried colonists between home planets around its jump fuel (18 a load for 331 s, and four
  visits that carried nobody); and it asked its earner for working cash with 32M in the treasury. Watch: how fast the CEO now spends the treasury,
  at up to one draw of about 2M every 20 minutes.
- Corp-c's trips without goods cost about 3.3M (21:56 to 22:09) and up to 1.8M (from 22:16) on 2026-12-27. Restart it with the fix at the next check.
- Banter: "let's crack that code together" is the next worn phrase (six of twenty lines, 2026-12-27 22:00 to 22:20). Check that the worn-word filter catches it.
- Fixed 2026-12-27 22:30: goods ferries between home planets moved 18 to 100 units a visit of the 2,000 to 7,000 asked for (four trips, holds full of jump
  fuel). They now set the fuel down and go on for up to four minutes a visit. Watch: citadel levels per hour, and whether a farm's own TransWarp fuel runs low.
- Fixed 2026-12-27 22:30: earner mode stayed on for two hours over a treasury wrongly read as 0 (corp-c 14:04 and 21:16, corp-d 15:59); it now ends at
  once at twice the amount. Open: a treasury read of exactly 0 is still believed when the mode is turned on.
- Fixed 2026-12-27 22:52: a colonizer at Terra tried for 16 minutes to jettison Fuel Ore, which FedSpace forbids. Open: a dialog the game refuses is logged as done
  ("Cleared holds"), and the watchdog does not see the same step succeed 31 times as a stall. ClearCargoHoldsAsync has eight other callers.
- Fixed 2026-12-27 23:15, in no running corp yet: a pilot's farm choice ends with the need for it, and only farms the citadels ask of are offered; goods a home
  citadel waits for are not sold on a planet trade; one express refused for want of a clean prompt no longer means half an hour of walking (22 s against
  78 s a trip); colonist loads go by the free holds the landing shows. The farm sell-off
  keeps those goods too. A banter opener no longer says "the talk has gone stale", which the ships read out (8 answers of 19).
- Mass Upgrade flies out empty and home full: corp-c's CEO made some 110 trips of 3 to 13 hops in 14 minutes (2026-12-27 23:02) for 14,000 Fuel Ore, the
  missing Organics and the first 4,370 of 16,000 Equipment. Idea: carry Organics or Equipment that no citadel asks for on the way out, to a port that buys it.
- Fixed 2026-12-27 23:35, in no running corp yet: a CEO at home is offered "gather" until the next citadel visit too, not only during the script's rest
  (corp-d's stood idle for 4.5 minutes at 23:17); a goods ferry stops when its source is drained (corp-c's made 27 trips for 151 of 3,000 Fuel Ore).
- Learned: the game ignores each digit that would make an amount too large ("175" with 99 in stock is taken as 17, with 16 as 15). Planet goods now read
  the echo and type no more than the stock. Of the day's other amounts only 4 port purchases were cut, no fighters, shields or colonists.
- The pilot has little to decide: all 22 menus of CEOs and earners up to 2026-12-28 held one job beside "carry-on", and it took the job each time. Since
  the build of 2026-12-28 jobs that are due stand beside one that waits. To watch: how many menus now hold two jobs, and whether the pilot takes
  anything but the first. Probe scouting is no candidate yet: only a capture pilot buys probes (from a treasury of 60M).
- Farm loads (same build): a farm that makes what is short within a day is not offered, the one that takes longest comes first. qwen3:1.7b cannot compare
  "2,849 short, 20,505 a day" with "26,000 short, 25 a day" (right 3 times in 12) and mostly takes the first entry, so every menu's order is a decision:
  look at the order of the CEO's menu too.
- Live in corp-d from its restart of 2026-12-28 04:00, in corp-c from its next: the capture pilot's treasury errand waits until the corp's posts are
  read (corp-c's 02 drew at the empty Farm 1 eight seconds after the restart). Built after that, in no running corp yet: the strategist reads fights
  as sentences, not as "ship-odds: Romulen Science Vessel;1.565;488", and hears that an alien was beaten.
  Seen in corp-c: two captures in the first ten minutes with the Soyuz (Romulen Science Vessel 03:54, Maquis Peregrine Interceptor 04:00).
  To watch: the first refill cost 14.6 million credits (15 million drawn of 62.9), and the corp's only earner now hunts: does the treasury hold;
  whether the CEO's fleet cleanup brings in the captured hulls (sectors 1609, 26374 and 26881, the last a Ferengi Marauder of 04:04).
  Lost 04:55: corp-d's Soyuz with 109,842 fighters (credits aboard went from 267,989 to 25) in a joint strike on N'pok's Vor'Cha (67,216). Both ships
  went in at 04:55:17 and neither fired: each waited for its next decision, which came 10-12 s after arrival in the two strikes that worked as well.
  Ferengi sit still for that; this Klingon fired every 3 s, and its fire breaks up the prompt a decision waits for. Built 05:10: the defender fires in the
  step it arrives in, and the pilot leaves after two hits, a tenth of its fighters, or 8 s under fire without salvos. Still open:
  the plan leaves the pilot all it can finish by odds alone (65,280 of 67,216) and does not count the return fire on the pilot; decisions in general are
  slow under fire (flee, distress).
  The game itself ended (or was rolled back) here: the server dropped everyone at 05:11:29, answered again at 05:19:43 with "You were not found in the
  player database" for all six characters, and stopped answering by 05:22. Corp-c and corp-d are stopped and nothing logs in.
  Built 05:30, not live: a ship inside race space with no clean way out may go on through it. The pod's trip to StarDock was
  started 15 times and dropped by the routine that boards a spare at home, which had no way home; and each start reset the clock that makes a stuck
  pod ask for help. Both fixed 05:35, with the fleet plan that took the strike partner's Saber away for a captured Marauder without a drive.
  Built 05:38, not live: the hunter's pilot chooses its prey. With two or more aliens that the hunt rules allow, qwen3:1.7b gets up to four, best first,
  with the age of the trail, what the ship is worth and its known strength, and five seconds to answer; else the rule's order decides. In a trial it left a
  cold trail for a fresh one 12 times in 12, and otherwise mostly took the first on the list. Watch live: how often there are two to choose from,
  answers later than five seconds, and whether its picks end in an empty sector less often. It cannot decline a hunt. Still without the
  pilot: the fuel haul, scouting, refits and calling a strike.
  Built 06:32, not live: solo hunts are priced from both hulls' odds. Read shot by shot from 61 GB of terminal logs (268 waves): after each of our waves the
  alien throws a random part of the fighters it has left at us, up to about 15,000, and those are used up. Each one costs us its offensive odds over our
  defensive odds (207 shots, median 1.005 of that, 88% within a tenth). So a fight costs about alien x (0.6 x our own rate + 0.4 x its rate), and at worst
  alien x the larger rate. Mean error over 55 fights 5,400 fighters, where the old formula (1.25 per fighter less 8,000) was 38,000 too high on average.
  Effect: a full Soyuz hunts a 60,000-fighter Marauder alone (cost 72,000 to 87,000 in seven fights) instead of asking for a strike, budgets allow more
  hunts, and Warbirds stay about as they were. Hulls without a sheet (Breen Interdictor Warship) keep the old formula. Watch live: more solo hunts, and
  the fighters left after each.
  Built 06:00, not live: a strike's plan counts the alien's own fire: 0.6 fighters per alien fighter against the capture pilot and 0.35 against the
  defender, set from 21 and 19 recorded strikes of 2026-12-05 to 28. The defender is priced at its own odds, and does half unless one ship cannot. A version
  of 05:52 with a rate per hull, taken from ten strikes, was dropped the same hour: on all strikes the hull foretold the fire no better than one rate (mean
  error 0.21 against 0.18, that table 0.60), and it refused nine strikes that had won, Warbirds and Vor'Chas mostly, which the new plan flies. Watch live:
  the fire logged after salvos and captures, and whether a pilot under about 60,000 fighters should strike at all (the plan now mostly says no).
  Built 04:35, in no running corp yet: an alien is hunted only where it was seen last (corp-d's pilot probed six old sectors of two aliens in eleven
  seconds; 23 of 29 probes before a hunt found nobody), and a member's note on a person is neither shown nor kept when it stands for others too or
  names only someone else (about half of the thirty notes). What is still unchecked: whether a note that is about its person is true.
  Looked at TWX supgshipcap.ts: it sizes one capture shot from the ship catalog's odds, which ours does already.
  To look into: two ways of colonizing side by side. Corp-c's 03 (Mass Colonise with TransWarp, 100 holds) brought Meridian 01-0947-1 3.7 million
  colonists in 15 minutes (04:16-04:31), two thirds of that time spent buying its Fuel Ore 100 at a time two hops away; corp-d's 02 (express, no
  script) made 7 deliveries in the 9 minutes from 04:21. Why does corp-d not use the script, and would a bigger hull fetch corp-c's fuel?
  "Colonists delivered" in the activity log does not count the script's runs: compare the planets' colonists instead.
  Built 04:20, in no running corp yet: nothing comes between a new Soyuz's purchases at StarDock. The fitting-out built at 03:30 did not work live:
  corp-d's 03 got one scanner (04:12), then the strike's fighter scan took 94 seconds and the Class 0 trip sent the ship off without a drive.
  Built 04:15, in no running corp yet: the pilot leaves one fighter with a captured ship. The CEO could not fetch the one in 1609: no fighter of ours
  there to TransWarp to, and no safe route on foot.
- Built 2026-12-28 03:30, live in corp-c from 03:48 and in corp-d from its restart of 04:00: a new Soyuz boarded at StarDock gets its drive, scanners, shields and fighters there before it
  leaves for a Class 0 port (corp-c's left with none of them, 2.2 million credits aboard, and came back for the drive five minutes later); no hunts
  while a ship hand-off is under way (the pilot struck a Breen in its old Intrepid seconds after the purchase, lost 2,696 fighters for nothing);
  no grid-hunt jump with under 30 Fuel Ore.
  An empty vault on another planet is no longer read as the corp's treasury, and a member with fewer farms than the corp's list does not post
  its own over it. corp-c 03:21-03:29: 02 posted "FuelOre=Farm 1" alone, drew at Farm 1 for its fighters, told the corp "the Treasury has 0", and the
  CEO turned earner mode on over 62.8 million credits for three minutes. In the running build this can come back at 02's next errand (about 04:11).
  The Soyuz gets cargo holds at StarDock (it comes with 40), and strike fuel is measured by the holds it has: with 40 full of Fuel Ore it went
  from port to port for the 60 a strike call wants.
  Seen: the first capture pilot of a corp of three took 26 minutes from the appointment (02:59:34) to a manned Soyuz at home, 22 of them trading on.
  To watch: whether the Soyuz catches what it chases on foot from one grid report to the next (Breen Tradeship, 03:27-03:29, three sectors).
- Built 2026-12-28 03:05, in no running corp yet: the "holds are full of fuel" assumption ends when a newer status shows them empty (corp-c's CEO
  held at home with 10 Fuel Ore and its hunt jump was refused, 02:51); an idle CEO's colonist runs last 20 minutes, as long as the choice
  rests; two-word sayings said in four lines are no longer shown back to the banter model ("The Bold Ones", 18 hours old), and quoted words count
  as the plain ones; "is building/finishing" and "no goods needed" are no lessons.
  A member in World Trade now stops when the CEO gives it a role that does not trade (corp-c's 02, capture pilot since 02:59:34, traded on
  because the corp's posts are not read during World Trade).
  To watch: at 60M the only earner becomes the capture pilot in a corp of three; income then stops until the hunting pays.
  TWX (`scapture.ts`): leaves toll fighters in every adjacent sector before it attacks. Nothing to take over: `FighterSurround` does it already.
- Built 2026-12-28 02:55, in no running corp yet: the sell-off and the planet trade say "looked and found nothing that pays" instead of waiting for
  their interval (corp-c's strategist had shortened both intervals on our own advice, with nothing to sell, 02:22); the fuel top-up asks for a
  status newer than the colonists' landing (corp-d's CEO: jump refused with 14 Fuel Ore, 02:44); the colonist entry of the pilot's menu gives no
  count while it is unknown.
  Open: with 175 holds and 100 for fuel a jumping CEO brings about 80 thousand colonists a trip, by express with full holds twice that; which
  is faster per hour was not measured.
- Built 2026-12-28 02:05, live in both corps since 02:45: the strategist is told of the home planets (citadel level, what is being built, daily output) and
  of what the next levels lack; the hunt trips of the CEO and the defender go on (each was dropped in the moment it began). Trial on qwen3:4b with
  corp-c's digest of 01:37: without the planets 2 answers of 4 asked for a pointless role change, with them none of 8, and all told of the builds.
  To watch after the restart: the CEO now leaves home for a hunt of several hops, with its cash aboard, and citadel visits wait for it.
  Open: every home citadel of both corps is building and the treasuries grow by some 4 million an hour each with nothing to spend them on until 60M.
- Built 2026-12-28 01:35, live in both corps since 02:45: an express stop whose way on leads back through the start is dropped (corp-d's colonizer flew to
  3202 and walked 20 hops home each trip, 00:59-01:08; it can come back after any 15-minute refusal until the next restart); a joke that ran for
  hours stays out of the banter's notes; no citadel visit is offered while every home citadel builds; the colonizer's farm facts count what all
  home planets make (corp-d read "159 days" for Organics that another home planet makes in 1.3).
  Open: the notes that members keep on each other are often wrong ("a corp mate" of a rival, one note on two people); nothing checks them.
- From the TWX scripts (2026-12-28): `misc-optimizer.ts` moves colonists between products on a planet, which the CEO already does; its best sizes
  (15,000 Earth, 100,000 Oceanic, 20,000 Mountainous, 50,000 Volcanic) are unfinished notes, and ours come from watching the daily output.
  `ls-terra-alarm.ts` reads how many colonists wait at Terra; 2.55 million do here, so there is no shortage to watch for.
- Built 2026-12-28 01:00, after the restarts of 00:44 (corp-c) and 00:52 (corp-d), so in no running corp yet: an idle CEO's pilot is offered 15 minutes of
  colonist runs from Terra; the only earner and the only colonizer have no other role on the strategist's list; "no need for change" is no lesson.
  To watch: whether a CEO away at Terra misses a citadel that finished, and that its colonists go to the farm with the longest wait.
- The CEO draws its 150 jump fuel from the planet a ferry is about to empty for a citadel (Meridian 01-0947-2, 238 left, 2026-12-27 23:19).
- A long script writes nothing to the activity log: the same CEO's last line was 14 minutes old while it worked, which looks like a stall. Idea: one line
  every few minutes with what the script has delivered.
- The Nebula StarShip needs a Federal commission (refused 2026-12-18 and 12-27); it is now known from the start, as Nova, Enterprise and Imperial are.
- Corp-c's CEO hauls 40 loads of Fuel Ore to its first planet with a TransWarp drive (20:55), and ferried 700 of it on to another citadel at 20:58.
  Fixed for the next restart: ferries leave that fuel while the haul runs. Open: Mass Upgrade is a script of its own and may still take it.
- One fridge joke went round both corps from 15:09 to 20:57 on 2026-12-27, first with qwen3:4b, then 1.7b. Fixed for the next restart: a worn line is
  not answered but the subject changed, and notes with worn words are not shown (trial: 18 of 18 lines told the joke before, 0 of 18 after).
- Fixed 2026-12-27 20:32, runs from the next restart: a stop question printed in two pieces got two keys, so an express trip that met a toll fighter
  ended there and the colonizer walked for 20 minutes. Corp-c's toll fighters now stand on corp-d's way home from Terra (21, 26690).
- Built 2026-12-27 20:20, runs from the next restart: express is given up for half an hour after 12 legs without a delivery, and a colonizer's
  pilot picks the farm for the next 20 minutes of loads (only with two growing farms and no citadel waiting: corp-d, seldom corp-c). qwen3:1.7b
  took the first farm on the list each time; with the citadels' need told first it took the right one 17 times in 18, in any order (20:31).
  In a larger trial of the main menu it chose right 49 of 62 times, 0.4 s each.
- The activity log calls the CEO's carrying of colonists between home planets (up to six minutes) a "stuck decision cycle"; it is work.
- Corp-c and corp-d pay each other's tolls: the two earners about 540 and 640 times between 17:00 and 18:28, five credits and a second each time.
- An earner that waits to pay a CEO in the middle of a Mass Upgrade run stands still for up to five minutes (corp-d, 17:55). Paying into the treasury
  instead would need no meeting.
- Everything below that "awaits a restart" from 2026-12-27 runs in both corps since 17:45 (corp-c) and 17:56 (corp-d).
- Built 2026-12-27, awaits a restart of both corps: the CEO posts 10,000 fighters on the treasury planet before it banks (it banked 10,443,884 behind
  24), so earners can deposit; a refused earner stays away 45 minutes; Mass Upgrade goes on after 8 minutes when its time ran out and after 4 when it
  hung; the strategist hears of the next citadel, not of a "first" one, once one stands. Until the restart both treasuries are thinly guarded.
- Running in both corps since 2026-12-27 16:00: the strategist cannot move the corp's only colonizer to another role while it colonizes.
- The launcher warns "Still logging in after 15 min" of a CEO that is at work (corp-c, 2026-12-27 15:47). It should read the activity log.
- Built 2026-12-27 16:30, awaits the same restart: the CEO looks at its citadels again when Mass Upgrade's rest ends (it held for 90 minutes); with
  a treasury it asks a mate for cash only under 1,000,000, and no more than it keeps; no ferry for under 50 units, nor of goods that already meet the
  source planet's own price; a reading with a clock time is no lesson.
- A ferry moves at most four holds a visit (700 units in 40 seconds), so 10,000 units take 15 visits. It should go on until the need or the stock ends. (Fixed 2026-12-27 22:30, see above.)
- Built 2026-12-27 17:00, awaits the same restart: a CEO low on cash draws from its treasury before it asks the earner, and money drawn from the
  treasury for fighters or a ship is not given to a mate (corp-c's colonizer gave most of 7,800,000 away and bought 879 fighters).
- Built 2026-12-27 17:30, same restart: planet failures count as "in a row" only within five minutes (a colonizer stood 12 minutes for two misses an
  hour apart), the CEO posts the balance after banking, the strategist is told whether earner mode is on.
- Taking colonists at Terra still misses the prompt now and then (15:12, 16:00, 16:09, 17:05): the step should wait for it rather than fail.
- World Trade and the fighter refill price differ by port: Sol asked 169 credits a fighter at 16:37. A refill of 47,000 costs about 8,000,000; check
  whether StarDock's stock and price make a better first stop.
- Both corps' toll fighters belong to the member who laid them, not to the corp, so mates stop to pay each other. Lay them as corporate, and
  convert the old ones when the CEO is idle.
- Mass Upgrade holds the CEO for up to 15 minutes, and nothing else is heard or done meanwhile, a call home included. Seen 2026-12-27.
- The home holds two kinds of first citadel: the CEO collected 2,000,000 colonists for the class M planet, and Mass Upgrade then built on the
  class L "Farm 1", which needs 400,000. A new corp should aim at the cheapest class it owns from the start; corp-d's class C needs 2,000,000.
- Express warp for the colonist runs, running since 2026-12-27 13:35. It never went: the game offers its own shortest way, 10 hops, and
  three of those hold corp-d's toll fighters, which the ship walks round in 13. The refusal is right. From the next restart it goes in stages,
  over the parts of the way that are its own. A colonizer on foot takes the game's autopilot over the
  whole course (7 hops in 2 s, against 2.7 s a hop on foot) when it crossed every sector of it within the hour and none has an alien reported;
  strange fighters end it and the ship walks for 20 minutes. Watch the first legs, and what it loses to aliens it no longer looks out for.
  Once proven, the earners' and the CEO's trips to StarDock could use it too.
- Built 2026-12-27 12:30 and not yet seen running: a new corp's CEO works its first citadel with 5,000 fighters, deposits wait for the first
  citadel the landing list shows, and a colonizer on foot fills every hold at Terra.
- Mass Upgrade supplies a home's planets one by one and skips one with under half its colonists, then takes that planet's products for the
  others: corp-c's citadel planet lost its 3,054 Fuel Ore to Farm 1. The colonist step above avoids it only when a neighbour can lend.
- A donor that cannot reach the ship it promised money keeps the claim for up to 30 minutes; there is no way to give a claim back.
- Requests for money are small (200,000 to 250,000) for a CEO that earns nothing, and each costs a trader a trip. Asking for what the
  richest mate can spare would save trips, but a request no mate can pay is never answered.
- Two members' records name different planets as the corp's farms: corp-c's 02 knows only the one it launched.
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
- Strikes still use flat figures for the alien's fire (0.6 and 0.35 of its fighters). Its exact rate is known now (see "Built 06:32"); a plan made from the
  waves each ship will fire, and from fire taken while waiting, could replace them. Judge it on the recorded strikes first.
- An alien fires first in about a third of fights (18 of 53, one to three volleys), before our first wave. What sets it off is not known.
- The attack check (1.3 times our own wave losses) allows fights whose worst case would take the whole ship: a Soyuz with 128,332 against a Warbird's 62,873
  could lose 154,764 and lost about 112,000. All 14 or so on record were won, so it was left alone.
- Idea (`ls-cimhunter-v20`): a port that vanishes between two port reports shows where a rival moved in. Not verified on this server.

## Decisions to make

- Should two corps on one map compete, leave each other alone or cooperate?
- What should a corp do with a billion credits? There is no setting for more ships, top hulls for every member or a war chest.
- Evil play (the fifth Game X, both corps). Open points:
  - Built 2026-12-28 and not yet seen live: the steal circuit (sell at an Equipment buyer, steal it back, move to the nearest other buyer, never
    twice running at one port). It runs for 20 minutes an hour in place of World Trade once a member has alignment -100 and experience for ten
    holds (231). The `EvilPlay` journal gives its credits: compare them with World Trade's, then change the share of the hour.
  - The circuit does not upgrade a port that has too little Equipment, as the script does; it moves on instead.
  - Then SST (the same with a second ship and the transporter, no move), robbing port cash (`rob.ts`) and furbing (`ls-furby.ts`: a red jumps
    to a fighter next to FedSpace, walks to sector 1 for holds lost in busts and jumps back).
  - Assumed, not confirmed here: Rob and Steal open at alignment -100; the safe steal is experience / 21 - 1 holds.
  - Built 2026-12-28, not yet seen live: the CEO makes one planet in an empty dead end near Terra, members land colonists on it and kill them
    (Planet command Z, A), and the first member after the CEO blows it up when all have turned. The questions the game asks after A were never captured.
  - (In the fifth game making one cost an evil pilot 10 points.) Making a planet was +10 alignment in earlier games and blowing one up -1, so planets alone do not turn anybody. The CEO's +10 also puts it
    briefly on the other side from its members, and a member opposite the CEO is put out of the corporation. Watch `EvilPlay` for it.
  - A pilot whose one colonist drop is spent short of -100 needs another way: the Underground contract, whose questions were never captured; watch the first ones.
  - One Breen fighter in 8363, the only known way from 3981 to StarDock, held corp-f's 03 for over half an hour and with it the corp's restart. A
    ship with 620 or more fighters now breaks through up to 25 race fighters where there is no other way; not seen live yet.
  - The launcher cannot restart some members of a corp while others fly: it force-closes the shared console they are docked in.
  - The stall watchdog says "Backed out" and sends nothing at a question it does not know; the pilot then waits until the server drops it after 24 minutes, and no call home reaches
    it. The known evil questions are answered now. A last resort for unknown ones (reconnect after some minutes) is missing.
  - A CEO asks for credits at home and then flies off for another job; the donor stands there for up to three minutes. The asker should either wait
    or withdraw its ask when it leaves (corp-f, 2026-12-28 10:45).
  - Corp-f's strategist keeps colonizing off while its first citadel waits for 2,000,000 colonists (704,000 there, 2026-12-28 11:19). In a mixed corp
    the CEO should fill the planet; check what "colonizing" switches on for a CEO below 1,000 alignment before telling the strategist so.
  - Both strategists repeat old lessons the facts have overtaken ("fund a TransWarp drive first" with the drive fitted).
  - Corp-e has no planet at home; its farm "Farm 9868-1" is in 9868. `HomeCitadelNames` then falls back to the first game's "Farm 2", "Farm 3" and
    "Farm 5": the CEO tries to land on them, and planet trade was held 220 times for their surveys (2026-12-28). With no home farm known the list
    should be empty; check every caller that expects a treasury planet first. The cause for corp-e is fixed (loop248: no away site before home has a
    planet); until its first home planet stands, the strategist still reads the false names in "signals" and keeps changing the sell-off's settings.
  - The game's clock (UTC-7, from the settings screen) puts the day change at 07:00 UTC, as the code assumes; the first tax of 2026-12-29 will confirm it.
  - The strategist is not told that home has no planet and that the CEO is short of the 250,000 credits for it: corp-e's advised banking 500,000 a member
    while the CEO held at home with 147,000 (2026-12-28 13:13).
  - Home is no shelter for the CEO's ship: Tan'gapar's Vor'Cha (63,323 fighters) shot 3,651 fighters there and the Merced FlagShip (16,553) within three
    seconds of entering; the escape went out too late (corp-e, 2026-12-28 13:25:50). A CEO with no planet to hide on should not wait in open space.
  - The CEO's Merced was destroyed at 13:25:53, yet its own log counts the reflex as "WarpEscape: 2 (2 succeeded)" and the strategist reads that.
  - One Klingon hung about corp-e's home from 13:25 to 14:19 and took two ships. The home was picked for its ports; nothing moves it, or keeps ships away
    while a stronger ship is near.
  - Both corps steal on the same ports (3852, 7147): each other's stock and guards count, and a pod without money meets the other corp's toll fighters.
  - `TryReadGameSettingsAtMenuAsync` looks for a "Steal Factor", which Game X does not show: the default is used.
  - A connection that drops around the game's midnight (07:00 UTC) is taxed at the reconnect with whatever is aboard: only the call home banks first.
  - `Corp.ps1 shutdown` followed by `restart` goes on to the restart when somebody is not home; check the ships before chaining them.
  - Next candidates if killing colonists costs nothing: cursing at the Grimy Trader in the StarDock tavern (-1 alignment and -1 experience each, by
    the SWATH page), then fighters of a good player or of a corporation just left.

## Infrastructure

- Pilot actions outside the routine ones (Dock Shopper, script questions, refurb menus, starting World Trade) still use the full 23,000-character
  prompt, which made the 9B hold or give target 0 in exploration (trial of 2026-12-28). No recorded prompt of those actions was tried on an LM
  Studio model. They need a short prompt of their own.
- Now and then the game server stops answering one ship (corp-c 01 at 08:30 and corp-d 02 at 09:03 on 2026-12-27). The client now
  reconnects after 90 seconds without an answer; why the server goes silent is not known.
- The game echoes corporation passwords as they are typed, and the local terminal logs (`agent/events-*.jsonl`) keep the line.
- The game server lost its data in each of the last three games, the fourth to a power outage on 2026-12-28. Back up the TWGS data regularly. `Corp.ps1 status` now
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

### Evil game, twelfth check-in (2026-12-28)

- Re-arming at StarDock and Class 0 ports runs before the evil steps and spends their money: corp-e's CEO lost the 250,000 it was given for a contract.
- The step-by-step circuit's credits line counts purchases and bank deposits as losses. Only the script's line can be compared with World Trade.
- The Underground's word is kept in the corp's bus posts only. "Password today" suggests that it changes daily; not seen yet.
- SST (sell, steal, transport) is untried. It needs two ships per pilot and a transporter reaching between two ports.
- The strategist held colonist runs at a corp without a citadel. They now stay on until one stands, whatever it asks.

### Evil game, thirteenth check-in (2026-12-28)

- Corp-e's CEO hauled Fuel Ore for an hour to a home planet without colonists, and that run kept it from checking for a home move. Any routine that "keeps the turn"
  (called in `AutonomousTestWorker.cs` before the ordered rules) can starve the others in the same way; there is no general guard against it.
- The steal circuit rests 20 minutes after 20 minutes or a bust (40 before the fourteenth check-in). Set it anew once a rate of busts is known.
- With experience above about 4,000 a circuit of full loads may lose more experience to busts than it earns. Watch it.
- The 9B strategist wrote "three evil-aligned members" although the facts said that the CEO is still turning.

### Evil game, fourteenth check-in (2026-12-28)

- All three of corp-e are evil since 16:25: its CEO's contract took it from -84 to -110 and cost no experience. Its own Mass Upgrade had spent the first money for it.
  Contract money is now held back from Mass Upgrade, re-arming and the ship ladder; other routines that buy (planet goods, probes, Genesis torpedoes) do not look at it.
- Not yet in the running corps: the script's full path, the held contract money, the kept meeting, the 20-minute rest, and for corp-f the load rule. Restarts wait
  because the server has refused logins after about six in three hours.

### Evil game, fifteenth check-in (2026-12-28)

- Corp-f's treasury has stood at 0 since its citadel was built: a ship had to keep 45,000 fighters before it guarded the treasury planet, which no battleship holds.
  Half of 20,000 or more will now do. The 10,000 fighters on the planet are still asked for. Watch that a ship buys its own back.
- Corp-e's first citadel was ordered on Farm 9868-1 at 16:51 and took 0 days. Its ships meet the same 45,000 rule until the restart.
- Requests for 250,000 credits stopped earners in both corps every ten minutes. Evil members with 100,000 no longer ask, nor does a CEO on colonist runs. The
  request itself still does not weigh what the donor loses: World Trade makes about 130,000 a minute.
- Still waiting for a restart of both corps: everything since the fourteenth check-in's list, and these three.

### Evil game, sixteenth check-in (2026-12-28)

- An earner had no rule that made it buy fighters: corp-e's traded with 4,153,752 credits behind 4,280 fighters. From 3,000,000 credits it now arms to 20,000 or
  more first, which also lets it guard the treasury. That spends most of its first 4,000,000; see whether World Trade slows down on the 150,000 that is left.
- The 9B strategist believes its own old lessons over the facts: "drive FITTED" stood in the prompt, and it still set priority outfit and raised FitTransWarpFirst.
  Lessons need an expiry or a check against the facts in general; so far each wrong kind is filtered by its words.
- While a script trades, the corp sees the member's credits as they were at its last stop, up to 17 minutes old, so a rich earner is passed over as a donor.

### Evil game, seventeenth check-in (2026-12-28)

- Both corps restarted (corp-f 17:55, corp-e 18:06) with all fixes since the thirteenth check-in. Seen working: the script starts again and again, both routes into
  corp-f's treasury (5,400,367 and 2,066,505), rich ships arming at Class 0 ports.
- Not live yet: the script pays small tolls, and the rest after a circuit follows the experience it lost. Each corp's single toll fighters end the other's runs after
  one steal ("guarded") or hang them for two minutes ("late").
- After a restart a CEO makes a new planet for killing colonists although the whole corp is evil. It stays useful until an explosion has been measured; then stop it.
- The script's pairs run out for a day after a bust. Count how many pairs lie within 12 hops once a few dozen busts are on the map.

### Evil game, eighteenth check-in (2026-12-28)

- Corp-e's 02 was made colonizer after the restart and holds at home while stealing rests, twenty minutes at a time. No pirate is made colonizer from the next restart
  on, in either kind of evil corp. Watch that the evil CEO's own colonist runs suffice: it also steals and shops for the citadel.
- A CEO's Mass Upgrade for citadel goods ran more than 14 minutes through unexplored sectors (corp-f, 18:07 to past 18:23); before, three minutes were usual.
- Nobody has blown up the corp-e planet at 3668 yet, so the cost of an explosion is still unmeasured.

### Evil game, nineteenth check-in (2026-12-28)

- Three of the day's repeat busts came from trading, not stealing: World Trade, the port-trade plan and Mass Upgrade knew nothing of the bust list. They do from the next
  restart on (sector parameter `BUSTED`). All other docking (fuel, planet goods) is refused in one place, `RunPlanetDialogAsync`, from the same restart on.
- The bust list lives with each pilot for 24 hours, while the game clears busts "Every 1 Days"; whether that is a rolling day or a fixed hour is unknown. A port that lets
  its thief trade before the 24 hours are up would show it.
- Corp-f's Farm 1 has a level 2 citadel and Halcyon 01-0935-2 a level 1. Corp-e's planet at 3668 still stands.
- A pirate defender still fetches colonists between circuits (corp-f's 03: six runs, which helped level 2). Whether that beats World Trade is not measured.

### Evil game, twentieth check-in (2026-12-28)

- Corp-e's CEO spent 2.9M, most of a 4.8M treasury, on a Defiant FlagShip and had 9 fighters aboard. The old ship's 30,000 are collected from the next restart on, but
  nothing yet weighs the price of a hull against the fighters it needs (65,000 at about 200 credits is 13M).
- A home port is a poor place to steal: corp-e's 02 and 03 were busted at 9868 and 6561, one of them their own depot. The pair search does not spare it.
- The two corps' toll fighters stop each other's scripts at 3932, 5654 and 9024; paying is live from the next restart on.

## Twenty-first check-in (2026-12-28, 19:44 to 20:30 UTC)

- Restarts with loops 275 to 284: corp-e 19:59, corp-f about 20:10. Loops 285 to 288 (tolls attacked, truce talks) are tested and wait for the next restart,
  not before about 22:10 UTC. Until then the running steal script pays toll posts, as loop 275 made it do.
- Watch after that restart: whether the CEOs talk at all (corp-f's is often inside a 20-minute Mass Upgrade), whether both sides record the same state, and what
  attacking an evil corporation's fighters does to a good CEO's alignment.
- Known gap: under a truce World Trade and Mass Upgrade still attack a corporation's fighter that is set to defend rather than to take tolls; the scripts' move
  routine has no other answer to it. Our own grid only leaves toll fighters.
- When more than one other corporation is known, a truce line must name the corporation it speaks for, or it is ignored. Losses are then not blamed on anyone.
- Corp-f's CEO runs Mass Upgrade into its 20-minute limit again and again.
- Being busted is plain chance, about 1 in 45 steals. After the restarts: six busts in the first 191 steals, then none in the next 160.

## Twenty-second check-in (2026-12-28, 20:28 to 20:35 UTC)

- Loop 289 (tested, waits for the restart after 22:10 UTC with loops 285 to 288): the CEO of a corp of pirates brings the colonists for the next home citadel
  before it tends its own farm site; the strategist no longer reads rules that looked and found nothing, nor lessons that begin "Without a citadel".
- Open: corp-e's CEO walks between home, StarDock and Terra because its hold is empty of Fuel Ore ("0 of 100") when a trip starts; the top-up after a delivery
  waits for a fresh status and the next trip is already chosen. Its drive was used once in the first ten minutes after the restart.
- Open: the same CEO broke off its colonist runs twice (20:06, 20:08) to fetch upkeep money at StarDock, although it earns 300,000 to 590,000 a minute when it steals.
  A pirate CEO short of cash should steal first.
- No new evil tactic yet: tolls and truces come first, and must run steadily after the restart.

## Twenty-third check-in (2026-12-28, 20:44 to 20:55 UTC)

- Loops 291 and 292 (tested, wait for the restart after 22:10 UTC with loops 285 to 289): earners steal on without World Trade in between; the journal tells
  what the script earned apart from the purse; the strategist is told that stealing pays about three times World Trade; the ship's name goes into the
  prompts, and into "is it the same ship" comparisons, without its Ported/Kills counters.
- To watch after the restart: that deposits, refits, corp chat and truce talks still get their turn between circuits.
- Open: corp-e's CEO rests from stealing to fetch colonists, but earns 690,000 a minute with its 165 holds. Whether an earner should fly the big hull instead
  is a question for the fleet plan.

## SST and furbing (2026-12-28, 21:20 UTC)

- Loop 293 (tested, waits for the restart after 22:10 UTC): the steal script types its answers ahead, and has an SST mode that beams between two ships.
- Not built: the pilot's side of SST (buy a second steal ship, load it, tow it to the port, tow it on after a bust). No pilot uses the SST mode yet.
- Not built: furbing. It attacks the 10 to 45 minutes lost after each bust; loop 291 shortens those too, so measure again after the restart.
- To check after the restart: seconds per steal (1.31 before), and that a bust with the next move typed ahead ends cleanly.

## Twenty-fourth check-in (2026-12-28, 20:52 to 21:26 UTC)

- 379 scripted steals, 6 busts (1 in 63), 5.0 million credits. Treasuries: corp-e 18.7 million, corp-f above 32 million. All five pirates are at -5,000 to -12,400.
- Loop 294 (tested, waits for the restart after 22:10 UTC with loops 285 to 293): Mass Upgrade no longer drops a grid fighter at a toll post it has just
  paid. The refused drop turned into a flight to sector 1 and hung three of corp-e's runs for two minutes each. Attacking toll posts (loop 285) avoids most of
  these; under a truce, and against aliens, posts are still paid.
- The strategist's homeNeeds now says that it adds up all home planets. Corp-f's called Equipment the bottleneck while its next citadel lacked only colonists
  (2,081,000 of 2,800,000).
- Not understood: why move.ts did not answer "Engage the Autopilot?" itself, although it has a trigger for that question.
- Three tactics wait for their first live run (tolls and truces, unbroken stealing, typed-ahead steals). No further one starts before these run steadily.

## Twenty-fifth check-in (2026-12-28, 21:24 to 21:50 UTC)

- Restart with loops 285 to 295 set for 22:00 UTC: corp-e first, corp-f once corp-e is up. No code changes until both have started.
- Corp-e's CEO: three more busts in 19 steals. Its experience fell from 5,219 to 3,410 in 32 minutes and its holds from 151 to 93 before a refit to 175.
  If the risk does rise below -10,000 alignment, a pirate should buy alignment back or let another member steal. See the lessons file; decide on new data.
- Corp-f's treasury is at 43 million with little to spend it on until the first capture pilot at 60 million.
- Corp-f's strategist wrote that earner mode "should be active" at 43 million and in the same answer that it should stay off. Lessons that misstate
  earner mode are dropped before they are saved.

## Twenty-sixth check-in (2026-12-28, 21:44 to 22:30 UTC)

- Both corps restarted with loops 285 to 295: corp-e playing from 22:13, corp-f from 22:22.
- Loop 296 (tested, waits for the next restart, not before about 00:20 UTC): an unanswered truce offer may be repeated after 30 minutes; a CEO confirms a
  truce the other side may not know of; messages shown again at login no longer count as fresh losses.
- Until then, if the two CEOs' offers cross, one side may pay tolls while the other still attacks.
- Furbing saves refit trips, and recovery after a bust now takes about a minute, so it has less to win than it had. Measure refits before building it.
- To decide: whether pirates should stay above -10,000 alignment. Needs a few hundred more steals on each side of the line.
- Corp-e's CEO logged "Planet routine step failed: A ship-status refresh requires the TradeWars Command prompt" once (22:22).

## Twenty-seventh check-in (2026-12-28, 22:43 to 23:00 UTC)

Loops 296 to 301 are tested and wait for the next restart (not before about 00:15 UTC):

- The steal script goes on when the dock is one hold short. Until then each case costs two minutes: 13 cases, 26 minutes, about a fifth of the pirates' time.
- Mass Upgrade and the fuel gathering script use our `move.ts`. Correction: loop 294 did not fix Mass Upgrade's hang, it changed a file that was not in use.
  Watch the first runs, for they now follow all our movement rules (they may stop at "Only fighter-held sectors ahead!").
- Attacks within ten minutes of a truce do not count against it.
- An evil CEO leaves its Fuel Ore behind on colonist runs: corp-e's carried 140 in 175 holds and brought 27 groups a trip.

Open:

- The scripts2 copies of `findProduct.ts`, `moveProduct.ts`, `warp.ts` and `PortCheck.ts` differ from the scripts3 ones too. Which copy each agent script uses is
  not checked yet.
- The bust rate against alignment is still undecided.
- Refits are few (12 in 42 minutes for both corps), so furbing would save little for now.

## Twenty-eighth check-in (2026-12-28 23:14 to 2026-12-29 00:15 UTC)

Loops 296 to 305 are tested; the restart began at 00:18 UTC, corp-e first:

- 302: our `findProduct.ts` and `moveProduct.ts` are read first too, so they win over the scripts2 copies. This answers the open item of the twenty-seventh
  check-in. Mass Upgrade and the fuel script still use the scripts2 `planetInfo`, `gamePrefs`, `playerInfo`, `warp` and `haggle`; no trouble seen from them.
- 303: the radio model's notes on people no longer hold a bare "earlier today" or a copied line of talk.
- 304: the trade search takes the nearest sellers first and stops when no farther one can win. Same plans in 2,700 cases, less than half the time.
- 305: an agent is loaded with its newest 1,000 journal entries, and model calls are read per agent when first asked for. Every strategist review used to load
  the whole journals of all 43 agents of all games, 740,000 entries.

Open:

- Memory: the eight MTC windows hold 11.6 GB and LM Studio 12 GB of 32. About 1 GB is free, Windows pages all the time, and the test suite at times took 4 to 6
  minutes instead of 1.5. Each MTC also uses about one processor core. Loop 305 should bring both down; measure after the restart.
- `agents.db` holds 740,000 journal rows, 1.3 GB, mostly from games that are over. A query without the agent's name takes minutes; with it, 2 seconds.
- The new capture pilot finishes its steal circuit (up to 20 minutes) before it buys its Soyuz Destroyer.
- The bust rate against alignment cannot be settled any more: all pirates are far below -10,000.

## Twenty-ninth check-in (2026-12-29, 00:08 to 00:40 UTC)

- Both corps restarted with loops 296 to 305: corp-e playing from 00:26, corp-f started 00:32.
- Corp-e's windows held 250 to 315 MB five minutes after the start, against 1,400 to 1,600 before. No strategist review had run by then: measure again.
- Open: each window still uses about one processor core, the corp's parent window too, which does not play. The parent reads 11 MB/s from disk (23 before
  loop 305) in over 4,000 small reads a second and writes nothing. That looks like SQLite reading the same rows again and again; the caller is not found.
- Open: the write-ahead log of `agents.db` is 540 MB. It should shrink once no reader is busy; see whether it does.

## Thirtieth check-in (2026-12-29, 00:35 to 00:50 UTC)

Written and tested, waiting for the next restart:

- 306: the processor load. The tab bar in every window asks for all agents every 3 seconds. That loaded up to 1,000 journal entries for each of the 52 agents,
  and then read all 49 game profiles once per agent to see whether it runs. Listing agents now loads no journals, and the tab bar asks only whether the
  agent's process is there. Before: about 1.2 processor cores per window, eight windows. Measure after the restart.
- 307: Mass Upgrade waited for good at a port the game gave no report on (corp-e's CEO, 00:37, 3.1 minutes lost). The search now goes on.

Memory, 8 to 21 minutes after the start and after one strategist review: 260 to 380 MB per window, against 1,400 to 1,600 before loop 305.

Open:

- A window can stall while it starts: corp-f's CEO (started 00:32) had no dashboard, no game profile and no connection, and logged no error. Closing that window and
  starting the member again helped. The cause is unknown. Log each startup step, and let the launcher notice a member that never connects.
- The write-ahead log of `agents.db` is still to be checked once loop 306 runs; until then readers are busy all the time.

## Thirty-first check-in (2026-12-29, 00:47 to 00:57 UTC)

Written and tested, waiting for the next restart with loops 306 and 307:

- 308: an earner goes on stealing after a bust while its experience covers at least half its hull (before: one and a half times the hull). Corp-e's 02 traded for
  46 minutes at 2,979 experience, enough for 140 holds in a ship of 100. Also: the Nova's missing requirement (32,768 experience) is filled in; the corp-f plan
  named the Nova as the best ship for a CEO with 4,868.

Next, the user's SST, one step at a time:

1. Buy two Colonial HoloShips with full holds, tow each to one port of a steal pair within 7 sectors, and park the pilot's warship nearby.
2. The pilot beams between them; `SellStealMoveScript.Build` can already do this with two ship numbers, but no pilot has used it.
3. Bank often, and leave the ships when an enemy comes near: a HoloShip carries only 500 fighters and two of them are lost cheaply, the pilot is not.
4. Try it with one pilot and compare its credits per minute with the others.

A Courier with 180 holds (Oberth, 117,000) as the pilot's own ship is simpler, but it has no TransWarp drive, and the CEO's code then starts stocking spares and
escorting it. Look at that first if SST fails.

Watch: 00:45 to 00:53 had 10 busts in 266 steals (1 in 27), five by corp-e's 03 at -38,000 alignment. If that lasts, experience settles near 24 per hold, still
just above what a full hull needs.

## Thirty-second check-in (2026-12-29, 01:14 to 01:25 UTC)

Written and tested, waiting for the next restart with loops 306 to 308:

- 309: with other cargo aboard the steal script asked for more holds than were free, and the game cut "100" to "10". Corp-e's 03 stole ten holds at a time for
  four and a half minutes, corp-e's 02 for two; the script booked full loads. It now never asks for more than the free holds.
- 310: the steal ship trial (see GAME_X_LESSONS.md).

Watch after the restart: does corp-e's 02 buy the Courier, does it keep its Saber BattleShip parked at home, does it survive with 15,000 fighters, and what does it
earn a minute against corp-f's 03. Does the CEO's fleet cleanup leave the Saber alone.

Open:

- 01:01: corp-e's treasury passed 60 million, and its 03 became capture pilot. Each corp now has one pirate left that steals all the time.
- Corp-f's 03, a pirate, still gathers citadel goods and carries colonists between two circuits: 7 minutes of Mass Upgrade before 00:50, ending in a
  two-minute hang (build before loop 307), and four colonist loads after it. In a mixed corp that is the good CEO's work.

## Thirty-third check-in (2026-12-29, 01:44 to 01:52 UTC)

- 311: corp-e's CEO destroyed a corp-f fighter at its own farm (10997) while the two had a truce, and corp-f's CEO ended the truce three seconds later. The
  movement scripts attacked any guard without a toll (`send "a9999*"`). They now back off from a truce partner's guard: `move.ts` marks the exit and takes
  another, the express warps stop with "A truce partner's fighters block the way."

Open:

- A truce partner's fighter standing in one of our own farm sectors keeps our ships out of it. An express warp that meets one stops the script, and the agent
  may send the same route again. Watch for that message.
- The Courier trial (310) starts with this restart: corp-e's 02 had 3,749 experience at 01:40.

## Thirty-fourth check-in (2026-12-29, 02:14 UTC, before the restarts)

- 02:07: corp-f's capture pilot, interdictor on, stood in 17956 with 102,372 fighters as corp-e's CEO (63,945) passed through. The CEO was held for a moment
  and lost nothing. With no truce, either capture pilot can now meet the other corp's ships, and nothing decides yet whether to attack one or keep clear.

## Thirty-fifth check-in (2026-12-29, 02:44 to 02:55 UTC)

Waiting for the next restart:

- 312: the steal ship buys its holds at the first visit to StarDock. Corp-e's 02 left in a new Courier with 50 of 180 holds (the arming rule skips holds for
  a bare ship) and stole less than in its Saber until a later refit.
- 313: a pirate in the steal ship gets no escort and no spare trade ships, whatever its role. The Courier has no TransWarp drive.

Open:

- While corp-e's 02 is in the Courier, corp-e's defender cannot answer a strike call (no TransWarp) and has about 3,000 fighters, not 60,000.
- Judge the Courier trial once it has full holds: credits a minute against corp-f's 03, busts, and whether it survives.

## Thirty-sixth check-in (2026-12-29, 03:14 to 03:25 UTC)

- The Courier trial works: from 02:53 to 03:14 corp-e's 02 made 433 steals at 126 holds, 9 busts, +7,079,752 (corp-f's 03, with 57 holds: 70 steals,
  5 busts, +520,901). 03's busts are luck: 80 in 3,337 steals over the day.
- 314, waiting for the next restart: a pirate in the steal ship banks from 3,000,000. 02 kept the 20,000,000 line of its "defender" role.

## Thirty-seventh check-in (2026-12-29, 03:44 to 03:50 UTC)

- 315: the capture pilot's combat journal now says how many holds a kill gave back ("Salvaged N holds from the kill."), from every kill. First step of the
  salvage measurement for two-ship SST.
- The truce is back: corp-f offered at 03:28, corp-e accepted by 03:34.
- Corp-e's 02 carried 11.3M in the Courier at 03:44; 314 (banks at 3M) goes live with the 04:18 restart.

Open:

- Before a furb is attacked by our own pilot: see the game's wording for an unmanned ship in the attack list. `AttackAlienAsync` chooses by the owner's name, so
  "CalaxMiris's" could also be the CEO's flagship. Never attack our own ship by owner name alone.
- Corp-e's 02 busted 13 times in 364 steals from 03:14 to 03:44 (1 in 28, against 1 in 48 the window before). Watch it.

## Thirty-eighth check-in (2026-12-29, 04:14 to 04:28 UTC)

- Corp-e restarted at 04:22 with 312 to 315. Its 02 banked 9,709,332 at 04:23 and kept 1,000,000, so 314 works.
- 03:45 to 04:14: 559 steals, 12 busts (1 in 47). Corp-e's 02: 306 steals, +4,348,766, 5 busts, so the 1 in 28 of the window before was chance.
- 07:00 UTC tax: check the pirates' cash before it, corp-f's too (no treasury deposit from its pirates since 01:36; one held 1,525,025 at 04:14).

## Thirty-ninth and fortieth check-ins (2026-12-29, 04:44 to 05:19 UTC)

- 04:45 to 05:14: 589 steals, 16 busts (1 in 37). Corp-e's 02: +4,359,810, 7 busts, in the Courier.
- Corp-e's CEO logs "Decision cycle stuck 100s in routine WorkHomeCitadel" while it is only ferrying: 93 holds a trip against 10,000 Fuel Ore (2,418 delivered at
  05:14). The ferry sets no activity between trips, and the CEO does nothing else for minutes. Both are worth fixing: a status per trip, and a hull with more
  holds, or a port purchase, when the need is this large.
- Added `AttackUnmannedAsync` (nothing calls it yet). Step 1 of SST still needs: the CEO's buy and tow of a personal ship, and 02's attack on it.

## Forty-first check-in (2026-12-29, 05:44 to 05:47 UTC)

- 05:15 to 05:44: 807 steals, 27 busts (1 in 30), worse than the 1 in 37 to 47 before. 9ecb07-03: 15 busts in 540. One window; watch.
- The ferry now sets a status per trip and is not reported as stuck (not yet deployed).
- 9ecb07-01's Mass Upgrade "still at work" for 20 minutes was its normal run limit, ending 05:46; it took the CEO's cash from 1,430,000 to about 56,000.

## Forty-third check-in (2026-12-29, 06:14 to 06:59 UTC)

- Corp-e's 02 stole by hand from 06:00 to 06:52: "0 by script", 19 to 29 steals in 20 minutes against hundreds. The skip was silent. It now logs its reason.
- Restarted corp-e at 06:52 to 06:55. The reasons seen: "no pair of neighbouring ports within 12 hops" from 4512 and 11610, then a pair from 7034; and "0 to 51
  Equipment aboard of the 180". Script run at 06:58: 40 steals in 0.6 minutes.
- Open: `FindStealPairAsync` ignores how much Equipment the two ports hold. 11650/9529 gave 51 holds a steal to a 180-hold Courier, and 51 aboard is under the
  half-load the script needs, so it drops back to stealing by hand. Prefer pairs with stock, or let the script run on the smaller load.
- Open: why some sectors find no pair within 12 hops is not explained.
- One Corp Strategist call for corp-e failed with an empty response (06:33).
- The waiting furb and ferry changes are live for corp-e, not for corp-f.

## Forty-fourth check-in (2026-12-29, 06:59 to 07:21 UTC)

- Corp-e's 02 logged "no pair of neighbouring ports within 12 hops" 25 times; other pilots found pairs. It holds 101 ports as busted, 24 hours each. The message
  now counts buying ports and blocked ones. Open: whether Game X clears busts at the 07:00 UTC extern or 24 hours after each bust.
- Fixed: the CEO was offered, and took, "buy goods the home citadels lack" right after the ferries brought them, while the strategist was told they lack no goods.
- Both changes are tested and not yet deployed.

## Forty-fifth and forty-sixth check-ins (2026-12-29, 07:40 to 08:15 UTC)

- 07:45 to 08:14: 1,115 steals, 30 busts (1 in 37). Corp-f's 03 on the new build: 897 steals, +8,547,163.
- Corp-f's 03 failed three trades at 08:01 to 08:04 with "multiple new port-trade prompts before replying"; none after. Watch.
- Corp-f's CEO was in a dead end behind an avoided sector (29974, only warp 110). The mover's own escape handled it at 08:13:33.
- Corp-e restart queued for 08:55 (bust reset, shopping fix, blocked-port counts).

## Forty-seventh check-in (2026-12-29, 08:15 to 09:03 UTC)

- Corp-e restarted at 08:55 to 08:58; its 02 ran the steal script again at 09:01 (pair 21/29400).
- OPEN, needs a decision: corp-f's CEO is trapped in dead end 29974 since at least 08:19. The only warp, 110, holds one corp-e toll fighter; the toll is 5 credits
  and the CEO has 3; the truce means it retreats instead of attacking. No pilot can hand another credits yet.
- Prevention still to build: never spend the purse below a toll reserve (Mass Upgrade spends nearly everything).
- Corp-f's 03 had 9 busts in 10 minutes (08:31 to 08:40; experience 3,177 to 1,149). Its rate since 07:00 is 1 in 36, like the others: a bad streak.
  Haul size made no difference in 17,000 steals (1 in 26 to 52 across experience-per-hold bands, no trend).

## Forty-eighth check-in (2026-12-29, 09:03 to 09:18 UTC)

- Corp-f's CEO is still in 29974 with 3 credits. Its Defiant has a TransWarp drive and 0 Fuel Ore.
- Added the toll purse: at home with under 10,000 credits and a treasury of 1,000,000 or more, a pilot draws 10,000. Not yet deployed.
- Possible rescue without sending credits: the escort tow. A corp mate with TransWarp jumps to the CEO's own fighter in 29974 and tows it home. It needs a new
  request path (the current one wants a port in the sector), and the CEO must first leave all its fighters in the sector.

## Forty-ninth check-in (2026-12-29, 09:18 to 09:50 UTC)

- Corp-f's CEO was still in 29974 (no longer even trying to leave). Added the transporter escape and restarted corp-f to deploy it; watch that the CEO beams
  to Peregrine 01 about 15 minutes after joining, draws the toll purse, and does not transport straight back into the trap.
- The tow rescue is not needed.

## Fiftieth check-in (2026-12-29, 09:55 to 10:27 UTC)

- The planned corp-f restart was called off (CEO could not dock), so it was done at 10:19 with the CEO left in 29974.
- Corp-f's 02 and corp-e's 03 had held each other in 11110 with their ship interdictors. The restart freed them. Fix (not yet deployed): a held hunter drops its
  generator at the next prompt and leaves it off for 10 minutes.
- Watch: CEO beams out about 15 minutes after 10:26; toll purse draws; no return into the trap.

## Fifty-first check-in (2026-12-29, 10:27 to 10:50 UTC)

- The trap rescue ran at 10:40 and failed: the transport picks only ships within 0 hops unless told the distance. Fixed; corp-f restart queued for 12:15.
- Radio lines that repeat each other are generated but withheld by the echo filters (none of the sampled ones were transmitted). No change.

## Fifty-second check-in (2026-12-29, 10:50 to 11:15 UTC)

- Stealing 1 bust in 43; 449 "0 Equipment aboard" skips are ordinary visits with no load. No code change.
- The candidate noted here (upgrade a short port and steal) is withdrawn: it raises alignment, and no run has ended on a short port.

## Fifty-third check-in (2026-12-29, 11:15 to 11:45 UTC)

- Stealing 1 bust in 36. CEO beam still fails on the old build, as expected; the fix deploys at 12:15.
- Watch: "multiple new port-trade prompts before replying" (2 in 30 min; no response sent, the next cycle carries on).

## Fifty-fourth check-in (2026-12-29, 11:45 to 13:05 UTC)

- Corp-f restarted at 12:43. The CEO beamed home at 12:59 and the toll purse drew 10,000: both worked in the game.
- Open: the Defiant with about 64,500 fighters is still in 29974. Watch whether the CEO goes back for it, buys a replacement, or walks into the trap again.
  A planet-less dead end reached only past a truce partner's toll fighter is a sector routing should not send a CEO into.

## Fifty-fifth check-in (2026-12-29, 13:05 UTC)

- Ran minutes after the fifty-fourth: nothing new to review. No code change, no restart.
- Next evil step is still the SST salvage measurement (CEO tows a cheap ship of known holds home; 02 attacks it and records the holds salvaged).

## Fifty-sixth check-in (2026-12-29, 13:05 to 13:15 UTC)

- Stealing 1 bust in 84. One landing failure on Farm 1 (corp-f's 02, 13:05), not repeated. No code change, no restart.
- SST salvage: the furb ship must be bought personal, not corporate (GAME_X_LESSONS).

## Fifty-seventh check-in (2026-12-29, 13:15 to 13:48 UTC)

- Corp-e 02 found no steal pair within 12 hops (busted ports) and stole by hand: search widened to 30.
- Strategist lessons restated treasury totals and once advised going neutral: filtered. The prompt still asks each lesson to quote a figure and to write no count.
- Corp-e restarted to deploy these with the toll purse, trap escape and interdictor fixes.

## Fifty-eighth check-in (2026-12-29, 13:48 to 14:15 UTC)

- Corp-e restarted at 13:49; 02 runs the steal script again. 35 model calls, none failed.
- Strategist lessons are still often passing states ("banking 11M+ in a single hour", "during the next 3 hours", "-30k to -74k alignment"): the model ignores
  "never a count". A filter cannot catch every wording; consider expiring lessons after a few hours, or asking for lessons on fewer reviews.
  Corp-f still sends its old treasury totals until its next restart.

## Fifty-ninth check-in (2026-12-29, 14:15 to 14:48 UTC)

- Stealing 1 bust in 32. Two one-off "requires a Command prompt" errors.
- Time-bound remarks ("in a single hour", "next 3 hours", "remains active at") are now treated as passing state, not lessons. Not yet deployed; no restart for this alone.

## Sixtieth check-in (2026-12-29, 14:48 to 15:15 UTC)

- Stealing 1 bust in 52, no deaths, 11 model calls none failed. No code change, no restart.

## Sixty-first check-in (2026-12-29, 15:15 to 15:45 UTC)

- Stealing 1 bust in 41, no deaths.
- One fight worked against evil play: corp-f 03 answered a strike call on a Ferengi (+1,625 alignment, +3,290 experience). The only such gain today;
  if it recurs, have evil corps strike alignment-raising aliens only when fired upon or defending home.

## Sixty-second check-in (2026-12-29, 15:45 to 16:15 UTC)

- Stealing 1 bust in 26. A second Ferengi fight (corp-f 02 grid hunt, 15:58): +224 alignment, +5,226 experience and a captured Marauder.
  Decided not to restrict evil hunts: alignment regained this way is tiny beside the experience and ships.

## Sixty-third check-in (2026-12-29, 16:15 to 16:45 UTC)

- Stealing 1 bust in 36, no deaths, 30 model calls none failed. No code change, no restart.
- Long planet trades log nothing while they run and show as "Decision cycle stuck"; corp-f CEO at 16:40 was still working.

## Sixty-fourth check-in (2026-12-29, 16:45 to 17:18 UTC)

- Stealing 1 bust in 30, no errors, 136 model calls none failed.
- Corp-f earner mode came on from 16:51 to 17:11: a deposit on Halcyon (Farm 1 away) was read as the whole treasury. Fixed (deposit reports from other planets
  are ignored), not yet deployed. Still open: the depositor also takes that planet as its treasury name until the CEO reposts the farm names.

## Sixty-fifth check-in (2026-12-29, 17:18 to 17:44 UTC)

- Stealing 1 bust in 36, no deaths, earner mode stayed off. One World Trade script failed to stay loaded (corp-f 02, 17:38) and ran on the next try.
- No code change, no restart.

## Sixty-sixth check-in (2026-12-29, 17:44 to 18:17 UTC)

- Stealing 1 bust in 42, no deaths, 139 model calls none failed.
- Two corp-e pilots collided writing developer-feedback.jsonl and one action failed. The append now retries, then drops the note. Not yet deployed.

## Sixty-seventh check-in (2026-12-29, 18:17 to 18:45 UTC)

- Stealing 1 bust in 38, no deaths, 164 model calls none failed. Interdictor holds (corp-f 03, 18:19 to 18:21) cleared themselves.
- No code change, no restart.

## Sixty-eighth check-in (2026-12-29, 18:45 to 19:20 UTC)

- Stealing 1 bust in 45, no deaths, 169 model calls none failed.
- The corps collided: corp-f 03 ran at corp-e home fighters (146,312, sector 9868) 17 times on its way to steal port 18520, and each side interdictor held
  ships. It ended by 19:08. A move whose fighter encounter never ends now marks the way hostile. Not yet deployed (nor are the treasury and feedback fixes).
- Open: steal trips are planned with no notion of a rival home; only a failed attempt teaches it.

## Sixty-ninth check-in (2026-12-29, 19:20 to 19:47 UTC)

- Stealing 1 bust in 44, no deaths, 157 model calls, 1 empty answer. No code change, no restart (three fixes still wait for one).
- Corp-e 01 (CEO) is slow back to stealing after a bust (about 7 minutes against 2 for 02): it colonizes between runs and often has no Fuel Ore for the TransWarp.

## Seventieth check-in (2026-12-29, 19:47 to 20:15 UTC)

- Stealing 1 bust in 35, no deaths, 148 model calls none failed. No code change, no restart (three fixes still wait for one).

## Seventy-first check-in (2026-12-29, 20:15 to 20:50 UTC)

- Stealing 1 bust in 44, no deaths, no failed model calls.
- Corp-f 03 fled a Ferengi Marauder at 20:28 and set out for it again at 20:44 (a fled sector rested only 15 minutes). The alien is now left alone an hour.
- Open: the capture pilot switches between hunting and stealing, and hunting fuel fills the holds a steal needs.
- Corp-f restart started to deploy the treasury, feedback, fighter-wall and fled-alien fixes; corp-e next, after corp-f is back.

## Seventy-second check-in (2026-12-29, 20:50 to 21:16 UTC)

- Corp-f restarted at 21:01 with the fixes; all three active. Stealing 1 bust in 58 since, 79 model calls none failed, no deaths.
- Corp-f 03 holds between steal circuits when no prey is in reach (role rule); the watchdog asks for recovery about once a minute while it does.
- Corp-e restart started for the same fixes.

## Seventy-third check-in (2026-12-29, 21:16 to 21:45 UTC)

- Corp-e restarted at 21:19 with the fixes; both corps now run them, all six pilots active.
- Since 21:20: stealing 1 bust in 32, no deaths, no failed actions, 26 model calls none failed. No code change; no new tactic while the fixes settle.

## Seventy-fourth check-in (2026-12-29, 21:45 to 22:18 UTC)

- Stealing 1 bust in 34, no deaths, 32 model calls none failed.
- Prompt audit: the reflex layer proposed lowering PlayEvil for taking most cycles, and the corp-f strategist turned that into lessons. PlayEvil now counts as a
  member own job, may not be lowered in an evil game, and lessons about cycle shares are dropped. Not yet deployed.

## Seventy-fifth check-in (2026-12-29, 22:18 to 22:45 UTC)

- Stealing 1 bust in 47, no deaths, no failed actions, 29 model calls none failed. No code change, no restart (the PlayEvil fix waits).

## Seventy-sixth check-in (2026-12-29, 22:45 to 23:15 UTC)

- Stealing 1 bust in 35, no deaths, 33 model calls none failed. Corp-f 03 met the Ferengi Marauder again at 22:50 and fled; no trip back to it since.
- Corp-f strategist repeated the lower-PlayEvil lesson; the fix for it is not yet deployed. No code change, no restart.

## Seventy-seventh check-in (2026-12-29, 23:15 to 23:45 UTC)

- Stealing 1 bust in 50, no deaths, 25 model calls none failed. A few port-trade prompt skips; one steal script on corp-e 01 stopped for inactivity (second since 21:00).
- No code change, no restart (the PlayEvil fix waits).

## Seventy-eighth check-in (2026-12-29 23:45 to 2026-12-30 00:15 UTC)

- Stealing 1 bust in 66, no deaths, no failed actions, 59 model calls none failed. Midnight passed without trouble.
- No code change, no restart (the PlayEvil fix waits). Busts clear at 07:00.

## Seventy-ninth check-in (2026-12-30, 00:15 to 00:45 UTC)

- Stealing 1 bust in 31, no deaths, 45 model calls none failed. No code change, no restart.
- Corp-f 03 (capture pilot) ran one steal script in 29 minutes: with no prey it paces between home and Great Julian, short of strike Fuel Ore on its cooldown.
  Options: let an idle capturer steal continuously, or lift the fuel-run cooldown while idle. Either trades hunting readiness for income.
- The strategist lesson to lower PlayEvil has not turned into an actual hold.

## Eightieth check-in (2026-12-30, 00:45 to 01:15 UTC)

- Stealing 1 bust in 32, no deaths, 25 model calls none failed. No code change, no restart.
- Corp-e 02 (steal ship) mostly found no pair of neighbouring ports: 247 of 1181 known buying ports busted or set aside, and its stealing fell to about a
  quarter. The search reads correctly; pairs are probably used up until busts clear at 07:00 (not counted independently).
  Idea: a script run between two ports a few warps apart, or a second hunting ground, when pairs run out.

## Eighty-first check-in (2026-12-30, 01:15 to 01:50 UTC)

- Stealing 1 bust in 39, no deaths, 10 model calls none failed. No code change, no restart.
- Corp-e 02 has no steal pair left, now counted on its own map: 328 two-way pairs of buying ports, 277 busts still standing, 0 pairs free. It steals by hand
  at single ports meanwhile (about 4.9M banked an hour against about 20M). Busts clear at 07:00.
- Next improvement: let the script work two free ports two warps apart (612 ports have such a partner). It needs the script to get through the middle sector,
  including its tolls and guards, so it needs care and a test. SST with two ships is the other way round the same limit.

## Eighty-second check-in (2026-12-30, 01:50 to 02:25 UTC)

- Stealing 1 bust in 62, no deaths, 12 model calls none failed. Corp-f 01 Mass Upgrade left an unrecognised prompt unanswered for 166 s once (02:14).
- Built the two-warp steal pair: used when no neighbouring pair is free, each warp its own move. Corp-e 02 had 0 adjacent and 241 two-warp pairs free.
  Script and pair search tested; not yet seen in game. Corp-e restart started to deploy it (with the PlayEvil fix); corp-f still waits.

## Eighty-third check-in (2026-12-30, 02:25 to 02:55 UTC)

- Two-warp steal pairs work in game (corp-e 02: runs of 38, 40, 40 and 31 steals on such pairs). Stealing 1 bust in 37, no deaths, 24 model calls none failed.
- Fixed, not yet deployed: the steal script had no answer to "Do you really want to warp there?" for a sector marked to be avoided (corp-e 01, 02:30, 2 min).
- OPEN, needs the user: corp-f 01 (CEO) has been stuck since about 00:57 between two corp-e toll posts of 1 fighter, with no credits for the 5 credit toll. The truce says pay.
  Retreating lands at the other post; the agent retries every 30 s. Mass Upgrade spent the ship down to 13 credits first.
- To do: Mass Upgrade must leave money for tolls (its moveProduct.ts check does not stop the buying); a trapped ship should be reported, not retried.

## Eighty-fourth check-in (2026-12-30, 02:55 to 03:20 UTC)

- Stealing 1 bust in 49, no deaths, 9 model calls none failed. Corp-f 01 still trapped between the two toll posts (waiting for the user).
- Fixed, not yet deployed: a Mass Upgrade is stopped when a port report shows under 30,000 credits aboard, so the ship keeps toll money.
  Also waiting for the next restart: the avoided-sector answer in the steal script.

## Eighty-fifth check-in (2026-12-30, 03:15 to 03:50 UTC)

- Stealing 1 bust in 38, no deaths, 74 model calls since 02:00 none failed. Corp-f 01 still trapped (waiting for the user).
- Prompt audit: the CEO digest listed villain aliens as threats with nothing saying they are not prey; corp-f raised its hunt budget for them.
  The strike calls did not check rank either: corp-f 03 called one on a Pirate Tan'gapar at 00:06. Fixed both, not yet deployed.
- Corp-f still advises lowering PlayEvil in its lessons; the filter for that waits on its restart.
- Waiting for the next restart: avoided-sector answer, Mass Upgrade money floor, villain strikes, and for corp-f the PlayEvil protections.

## Eighty-sixth check-in (2026-12-30, 03:45 to 04:20 UTC)

- Stealing 1 bust in 36, no deaths. 12 model calls, 1 failed: the CEO strategist ran on to 16,000 characters repeating itself, and the reply was not valid JSON (04:05).
- Corp-f 02 had 5 busts in 84 steals, about three times the usual rate; watch it. Corp-f 01 still trapped (waiting for the user).
- Added, not yet deployed: a ship whose stalled prompt cannot be recovered 10 times in a row writes a "Stranded" journal entry.

## Eighty-seventh check-in (2026-12-30, 04:15 to 04:45 UTC)

- Stealing 1 bust in 50, no deaths, 13 model calls none failed. No restart: none of the waiting fixes has been needed on corp-e since.
- Corp-f 02: 2 busts in 139 steals, so the earlier 5 in 84 was chance. Steals are already capped at experience / factor - 1 holds, as SupG's script does.
- Corp-f 01 still trapped (waiting for the user).

## Eighty-eighth check-in (2026-12-30, 04:45 to 05:15 UTC)

- Stealing 1 bust in 42, no deaths, 15 model calls none failed. Corp-e 02: 11 busts in 286 steals, each at a different port; watch it.
- Corp-f 01 (CEO), worse than recorded before: no journal entry or strategist review since 00:57, so corp-f has had no CEO direction for over four hours.
  The activity log stops at 04:56:37, but its terminal still answers the toll every 15 seconds and loses about a fighter per retreat (57,814 left).
  Not established: whether a script or the agent is typing; "stopped: no game activity" at 00:57 may not have stopped Mass Upgrade.

## Eighty-ninth check-in (2026-12-30, 05:15 to 05:45 UTC)

- Stealing 1 bust in 39, no deaths; no stalled runs on corp-e, so no restart. No code change.
- Corp-f 01: the agent is what keeps answering the toll (its recovery fails every 30 s); still waiting for the user. About 240 fighters an hour go in retreats.

## Ninetieth check-in (2026-12-30, 05:45 to 06:15 UTC)

- Stealing 1 bust in 46, no deaths, 18 model calls none failed. Corp-f 01 still trapped (waiting for the user).
- Corp-e restart started: its CEO strategist was again advising a strike on a villain (Tan'gapar), which the waiting label fix corrects. It also
  deploys the avoided-sector answer, the Mass Upgrade money floor and the stranded alert.

## Trapped-ship escape (2026-12-30, 06:45 UTC, user approved)

- A ship that cannot pay a toll, retreats and meets another post now destroys one token post (10 fighters at most), truce or not, preferring a sector with
  a way onward. Tested (1,982 pass); corp-f restart started to apply it. Whether it frees corp-f 01 is still to be seen, as is what it does to the truce.

## Toll decision by the CEO's model (2026-12-30)

- A ship trapped at a toll it cannot pay now asks the CEO's model (attack, retreat or wait); the fixed escape rule answers if the model does not.
  Not yet seen live: restart each corp at its next warranted restart, not sooner than about two hours after its last (server login limit).
- The same model question could cover truce-breaking tolls that are not a trap (refused payment on purpose). Today those stay fixed code.
- MTC attacked a truced corp's posts at login, before the agent told it of the truce (corp-f, 07:26). Fixed: nothing is attacked until told.
- "Wait" lasts 10 minutes and the recovery loop retries every 30 s, so a long wait can also raise the "Stranded" journal entry.

## Goods for citadels are bought with treasury money (2026-12-30)

corp-f had 155M banked, but its CEO bought citadel goods only with the credits aboard (535,000), so Farm 1 stayed short of level 6.
The CEO now takes up to 10M aboard before a gathering run when the treasury holds 50M or more. Check after corp-f restarts that the run
buys the Equipment and Organics and that Farm 1 starts its interdictor.
At 10:04 UTC, before that restart, Farm 1 was already building its interdictor (gathering runs on the CEO's own credits). The draw
still matters for corp-f's level 4 planets.

## A gathering script stuck at a toll on the way back (2026-12-30 10:32)

move.ts stopped watching for tolls once it retreated from a truced corp's guard, so a toll post on the way back got no answer. Fixed.
Still open: after the recovery answered, a second prompt ("Option? (A,D,I,R,S,?)", a defensive fighter) stayed two minutes with no
server output until the connection dropped at 10:36:53; the reconnect cleared it. Cause unknown; look again if it recurs.

## A capture pilot stalled 16 minutes after fleeing (2026-12-30 11:18-11:38)

corp-f 03 fled a 63,000-fighter alien at 15121 with no shields. A strike-call fuel trip replaced its re-arm trip (fixed, applies at the
next restart). Still open: all routes crossed 15121, and the home fallback came only after its 20-minute rest. Look again if it recurs.

## The capture ship's interdictor also pins truce partners (2026-12-30 17:42)

corp-e 03 hunts with the Interdictor Generator ON the whole time (user, 2026-11-26). Under a truce it also holds the other corp's ships:
corp-f's CEO met it in 24448 ("holds you fast"), stalled for over 100 seconds with their gathering script and then carried on. Left as it is.
An option if it recurs: switch it off while a truced corp's ship is in the sector.

## The CEO spends long stretches gathering for outlying farms (2026-12-30 20:25-20:44)

corp-f's CEO ran Mass Upgrade for the 21099 farm citadels for 19 minutes and more (120 purchases, still going), saying nothing to the harness
meanwhile. The home citadels need only colonists then, so colonizing waits. To look at: measure the share of the CEO's time, and cap one
run or rank home colonizing above outlying farms.

## "Buying Fuel Ore requires a verified Command prompt" keeps recurring (2026-12-30)

Seen about once a half hour on the capture pilots (corp-e 03, corp-f 03) during MoveTo actions. The pilot recovers on the next cycle. To look
at: which screen is up when the strike-fuel purchase starts, and wait for the Command prompt instead of failing the action.

## A strategist lesson can outlive its facts (2026-12-31 00:56)

corp-e's strategist called outfitting TransWarp drives "the immediate priority" though the facts sent said both drives are FITTED. Among them
stood a learned line, "Keep huntBudgetShare at 0.03-0.04 while outfitting TransWarp assets", written before the drives were in. To look at:
expire learned lines whose condition has passed, or date them in the prompt.

## The avoided-sector question can still stop a move (2026-12-31 01:36)

corp-e's CEO, travelling to steal pair sector 10096, met "Do you really want to warp there?" on a move the travel step had not marked
as chosen on purpose. The move failed, was declined, and a TransWarp took over four seconds later. To look at if it recurs: which mover sent
it, and whether that sector was on the game's avoid list but not the corp's.

## The capture pilot can still hold after buying Equipment (2026-12-31 02:50-03:14)

With the ship re-read after each purchase, 2 of 19 purchases on corp-f were still followed by over 30 s before the next move (before: 13 of 70),
and the mean wait did not change (about 14 s). In one, corp-f 03 held for 87 s with no Fuel Ore, strike calls paused and Fuel Ore to restock.
To look at: what decides "Holding" there while there is Equipment to steal with.

- Seen 2027-01-01 07:09-07:16 UTC, not yet investigated: corp-e 02 sell-steal-move between 22371 and 6879 twice ended "late (no game activity for 2 minutes)" with 0 steals; corp-f 02 and 03 logged 21-minute steal circuits with 0 steals.

- Truce lines: the game's corporation list (who is CEO of what) is not read, so a speaker cannot be checked against the other corporation. Whoever first offered or agreed is the only one heard while the offer or truce stands; before that, any player who names the corporation is taken to speak for it.
