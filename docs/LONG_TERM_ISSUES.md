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
- Evil play (the fifth Game X, both corps): built and not yet seen live. Open points:
  - Next feature: the SSM shift (`1-ssm--pink-scripts3.ts`). Two neighbouring ports that buy Equipment: sell and steal at one, move to the
    other, never steal twice running at the port last stolen from. Today a member steals only at a port it happens to be at, and World
    Trade keeps it away from most. `GetPortsWithinHopsAsync` can find the pair.
  - Then SST (the same with a second ship and the transporter, no move), robbing port cash (`rob.ts`) and furbing (`ls-furby.ts`: a red jumps
    to a fighter next to FedSpace, walks to sector 1 for holds lost in busts and jumps back).
  - Assumed, not confirmed here: Rob and Steal open at alignment -100; the safe steal is experience / 21 - 1 holds.
  - Not built: blowing up a planet to lose alignment (one planet cost 1 point in an earlier game).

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
