# TWX Script Catalog by Corp Role

Phase 3, step 1 (2026-12-01). The 509 runnable scripts in `LLMProxyScripts` (plus 273 includes) sorted by the veteran
TradeWars corp roles the corp uses (CEO, XO, Intel Officer, Explorer, Trader, Pirate, Colonizer, Builder, Gridder, Miner,
Hunter, Killer, Capper, Flagger). A role is a responsibility, not a technique: a script is listed under the role whose work
it does. **Scripts were read, not run.** The per-script roles below the curated section are an automatic first pass
(filename, folder and capability keywords) and should be reviewed before a script is wired in.

Machine-readable form: `role-catalog.json` (primary role, secondary roles, capability tags, header excerpt, prompts it
waits for, includes).

## Curated: key scripts per role and what they teach

### Capper (ship capture) — the biggest lesson
- **`combat-defense/supgshipcap.ts`** (SupG). The capture shot is computed once:
  `fighters to send = (target shield points + target fighters) × target defensive odds ÷ (own offensive odds × 0.95)`,
  halved for an unmanned ship. Shield points come from the hull's catalog shields × the "Combat scanners show enemy shields
  at N%" line. The aim is to strip exactly the defenses: overkill destroys the ship instead of capturing it.
- **`trading-cashing/include/combat.ts` `:combat~fastcapture`** (MomBot). Same idea at about 70% per shot, repeated, and
  self-calibrating: when a shot leaves the shield percentage unchanged it adds 2 fighters; otherwise it scales from the
  fighters-per-percent observed. Alien defenders without shields are finished with **bursts of three 1-fighter attacks**.
  It treats "The Interdictor Generator on …" and being attacked back as signals to drop to 1-fighter shots.
- **`combat-defense/scapture.ts`** (Pinky): surround then capture: deploy into each exit, attack with matched odds.
- **What this means for the corp:** when the target hull's odds are known (the corp's `ship-odds` posts, e.g. Vulcan
  Defender 1.904), the Soyuz already fires the SupG exact shot. For unknown hulls it used to fall back to cautious
  "leave a quarter" waves for the whole fight. Since 2026-12-01 it calibrates like MomBot fastcapture: the first wave's
  exact losses/kills set the odds and the following waves are exact shots, and a shields shot that moves nothing adds
  2 fighters to the next one (cumulative). Still to borrow: 1-fighter finishing bursts on shieldless alien defenders.

### Gridder (fighter networks; PGrid with planets)
- **`planet-citadel/pgrid2--pink-scripts3.ts`** (Pink, pGrid 2.0), **`planet-citadel/ls-pgridder06.ts`** (LoneStar, needs a
  holo scanner, run at the Citadel prompt, plans hops from the planet's Fuel Ore), **`planet-citadel/oz-planet-grid.ts`**,
  **`planet-citadel/dny-simple-pgridder.ts`**, **`planet-citadel/rin-quick-pgridder.ts`** (bursts in, clears fighters, calls a
  saveme pickup). All move a **planet with a TransWarp drive** sector to sector, using its Fuel Ore, to lay and clear grid
  from the citadel: the user's "exceptionally powerful once planets have TransWarp and large Fuel Ore stocks". Farm 2's
  Planetary TransWarp Drive is under construction now.
- **`navigation-grid/ls-passivegridder-010.ts`**, **`navigation-grid/dny-easy-gridder.ts`** (lays fighters as it goes, kills
  fighters it hits, can auto-decline ewarp), **`navigation-grid/grid--pink-scripts.ts`/`usogrid.ts`** (WarpGrid: sets
  avoids, replots on density): ship-based gridding today.
- Surround scripts (`combat-defense/ls-surround-v2.ts`, `rin-surround.ts`, `surround--*.ts`) also live here and under Killer.

### Flagger / Killer (heavy combat, planet strikes)
- **`planet-citadel/fire-horse.ts`** (SupG/Res Judicata): two ships plus a warpable planet clear sectors; the planet warps to
  the target after transporting. A Flagger operation once a planet can TransWarp.
- **`combat-defense/protect.ts`** (Pinky): home-sector and FedSpace protection with a Fuel Ore planet, a long-range
  transport planet, photon missiles, fighters and limpets: watches fighter/limpet reports and strikes (or captures) intruders.
- Photon and citadel-kill scripts (`combat-defense/*photon*`, `dny-citkilla.ts`, `oz-cit-killa.ts`, `tt-cit-killah.ts`,
  `tt-dock-killah-3.ts`): planetary war and dock killing (Phase 3 Killer/Capper tracks).

### Hunter / Intel Officer
- `intel-data/ls-cimhunter-v20.ts`, `supgcimhunter.ts`, `tucimhunter.ts`: find traders from CIM port changes.
- `navigation-grid/ls-yourit-v360.ts`: track and chase targets; `combat-defense/man-alienhunt.ts`: detect alien space.
- `combat-defense/misc-kl-limpet-watcher1.ts`, `planet-citadel/dny-coordinator.ts` (announces limpet tags, planet moves,
  photon hits on sub-space), `intel-data/phx-stats.ts`: Intel feeds for the CEO strategist digest.

### Miner
- `combat-defense/rin-minedeploy.ts` (armids and limpets), `end-sd.ts` (leave a fighter/mine in each sector),
  `planet-citadel/ls-limp-pdrop-3.ts` (limpet tracking plus planet drop: the interdictor-planet capture in the alien-capture
  notes).

### Colonizer / Builder
- `planet-citadel/2-masscolonise--*.ts` (already used), `proecolonizer5.ts`, `utilities/colosupg.ts`.
- `planet-citadel/pro-masscitbuilder-v09.ts` (moves colonists/product from a donor planet for citadel upgrades), the Mass
  Upgrade agent (already used), `trading-cashing/include/planet.ts` (planet arrays incl. military reaction).

### Trader / Pirate / Explorer
- Trader: `trading-cashing/2-worldtrade.ts` (in use), PPT/haggle includes, `include/merchant.ts` (sell-off routing).
- Pirate (evil track): `trading-cashing/1-ssm--*.ts`, `1-sst--*.ts`, `supgworldssm20.ts`/`pinkssm--*.ts` (search the universe
  for good SSM spots), `tt-buster.ts` (safer planet busting for experience, for reds).
- Explorer: `navigation-grid/1-ztm*.ts` (zero-turn mapping), `1-scout--*.ts`, `ls-mapart.ts`.

### CEO / XO
- **`bots/mom-bot3-1045.ts`** (Mind Over Matter bot, 11.5k lines): a corp bot that lets corpies use you while AFK; its
  includes (`trading-cashing/include/*.ts`: combat, grid, planet, player, move) are the richest function library to borrow
  from. `planet-citadel/rin-bot.ts`, `utilities/oz-bot-109b.ts`, `utilities/botsupg.ts` are smaller corp bots.

## Integration proposals (for review)
1. **Capper:** done 2026-12-01 (SupG exact shot when odds are known, in-fight odds calibration and +2 stuck-shield
   escalation from MomBot). Remaining: 1-fighter finishing bursts and staging next to the defender's fight.
2. **Gridder:** once Farm 2's Planetary TransWarp Drive is built, run `ls-pgridder06.ts` or pGrid 2.0 from the citadel as
   an approved script for the Gridder duty, fuelled from the farms' Fuel Ore.
3. **Intel Officer:** feed limpet and fighter-hit reports (coordinator/limpet-watcher patterns) into the strategist digest.
4. **Flagger:** study `fire-horse.ts` and `protect.ts` for planet-backed home defense and strikes.


## All scripts by primary role (automatic first pass)


### CEO (18)

- `bots/mom-bot3-1045.ts` (11496 lines) — also Pirate, Gridder: TWX Script : Mind Over Matter Bot / Authors : Mind Dagger / The Bounty Hunter / Lonestar / Contributions/QA : Misbehavin / DaCreeper / The B
- `navigation-grid/oz-twarp-saveme-botver.ts` (233 lines) — also Gridder, Builder: This script must be run from the Command or Citadel Prompt / Load and reset variable. / Specified scrub?
- `planet-citadel/backup-pbot2.ts` (1611 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/hbotedited.ts` (1240 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/ls-boton-v13.ts` (1426 lines) — also Builder, Miner: =-------- -------=# / =---------------------------- LoneStar's BWarp Photon ------------------------------=# / =-------- -------=# / Incep D
- `planet-citadel/pbot--pink-scripts--variant-2.ts` (821 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/pbot--pink-scripts.ts` (1206 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/pbot2--pink-scripts2.ts` (1624 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/pbot2--pink-scripts3.ts` (1624 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/pbot2backup.ts` (1272 lines) — also Builder, Miner: Exiled TWX Script: planet/photon/hide/protect pbot script / Author : pinky / Description : script with many options / Warnings : still in te
- `planet-citadel/rin-bot.ts` (1240 lines) — also Builder, Miner: RinBot.ts -- for leaving a message for my corpies and more! / ver 3.9 / requires Rin_Team_SDT.cts, surround.ts, Rintaliation.ts, Saarfub.ts,
- `planet-citadel/saveme--twx-supg.ts` (150 lines) — also Builder, XO: This script must be run from the Citadel prompt / SupGSaveMe Settings for / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / *Press the number of the
- `trading-cashing/rin-team-sdt.ts` (1342 lines) — also Pirate, Trader: ----- SCRIPT NAME AND VERSION ----- / **----- / & $version & / ----- INCLUDES ----- / include "include\_ckinc_voidadjacent.ts" / added SupG'
- `trading-cashing/xbot.ts` (532 lines) — also Trader, Capper: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/xbotcmd.ts` (819 lines) — also Trader, Capper: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `utilities/botsupg.ts` (2030 lines) — also Miner, Killer: *No user list for this game, creating profile... / bot.cfg not found. Please place your bot.cfg file in the scripts/supgbot/ directory.
- `utilities/oz-bot-109b.ts` (2802 lines) — also Pirate, Miner: Oz-Bot 2.0 / Initializations =-=-=-=-=-=-=-=-=-=-=-=-=-=-=-=-=-=-=- / * You need to download Cherokee's Buydown for bot to function* / * You
- `utilities/saveme--pink-scripts.ts` (5 lines) — also Utility: 

### Intel Officer (15)

- `combat-defense/misc-kl-limpet-watcher1.ts` (117 lines) — also Killer, XO: Copyright (C) 2008 Karl Leifeste / This program is free software; you can redistribute it and/or / modify it under the terms of the GNU Gene
- `intel-data/misc-ans-code-generator.ts` (781 lines) — also CEO, XO: AlphaNumericSymbolic (ANS) Corporate Code Generator v1.0 - / Copyright 2018 by: RexxCrow, founding member of The Affinity Group, An Alliance
- `intel-data/phx-stats.ts` (846 lines) — also Miner, Builder: Status Window / 1.0? / Add - Updates cloaking devices when purchased. / v1.06 / Fix - Was changing ore in holds after a planet xport / v1.05
- `intel-data/psii-avoidmgr.ts` (288 lines) — also Explorer, Hunter: small change, should not write 0s now.... / TWX Script : Psion's Avoid Handler / Version : 1.1 / Author : Psion / Description : Complete avo
- `intel-data/subspacescan.ts` (92 lines) — also XO, Hunter: 
- `intel-data/tt-macro-mgr.ts` (896 lines) — also Hunter: Script Name : Traitor's Macro Manager / Author : Traitor <traitor@tw-cabal.com> / Description : A simple tool for macro management. / TODO: 
- `login-session/1-login--pink-scripts.ts` (42 lines) — also Utility, Hunter: TWX Script Pack 1: TWGS Login Script / Author : Xide / Description : A login script for standard TWGS systems (tested for / version 1.01.39)
- `login-session/1-login--pink-scripts3.ts` (40 lines) — also Utility, Hunter: TWX Script Pack 1: TWGS Login Script / Author : Xide / Description : A login script for standard TWGS systems (tested for / version 1.01.39)
- `login-session/tt-auto-extern-login.ts` (364 lines) — also Utility, XO: Traitor's AFK RED Extern Log on/off script / *----------------------------------------------------------------------------- / * Traitor's AF
- `planet-citadel/dny-coordinator.ts` (198 lines) — also Builder, Miner: Information coordinator written by Dnyarri on July 20th, 2005. / Triggers a scan on ck buydown or ck planet nego. / Announces limpet tags on
- `planet-citadel/dny-quicklogs.ts` (77 lines) — also Builder, Hunter: Dnyarri's quicklogs. Pulls the logs for the current date quickly, / answers pauses, etc. Good for looking up torp shots and stuff. / Re-docu
- `trading-cashing/ep-tunnelreport.ts` (200 lines) — also Trader, Explorer: ----==== Script Info & Signature ====----# / *+EP+ Tunnel Report, v1.0 / *October 2005 / *ElderProphet@comcast.net / *http://jroller.com/pag
- `utilities/misc-quickstat.ts` (72 lines) — also Utility, XO: Below, just delete any lines which gathers information that you do not need for your script.
- `utilities/phx-incommunicado.ts` (313 lines) — also Utility, Capper: InCommunicado by phx, check version number 2 lines down. / -initial setup--------------------------------------------------------------- / -
- `utilities/tt-commwatch.ts` (621 lines) — also Miner, Utility: Comm Watcher / ** / Traitor's / This script monitors incoming messages from Fed, Sub Space and Private Hails.* / It puts those transmissions

### Explorer (30)

- `navigation-grid/1-scout--pink-scripts.ts` (166 lines) — also Gridder, Miner: TWX Script Pack 1: Scout script / Author : Xide / Description : Navigates the game through the use of a density scanner, / running holo scan
- `navigation-grid/1-scout--pink-scripts3.ts` (165 lines) — also Gridder, Miner: TWX Script Pack 1: Scout script / Author : Xide / Description : Navigates the game through the use of a density scanner, / running holo scan
- `navigation-grid/1-ztm--pink-scripts.ts` (159 lines) — also Gridder, Hunter: TWX Script Pack 1: Zero Turn Mapping script / Author : Xide / Description : A HORRIFICALLY slow ZTM script. Plots courses from / a source se
- `navigation-grid/1-ztm--pink-scripts3.ts` (142 lines) — also Gridder, Hunter: TWX Script Pack 1: Zero Turn Mapping script / Author : Xide / Description : A HORRIFICALLY slow ZTM script. Plots courses from / a source se
- `navigation-grid/1-ztmfast.ts` (190 lines) — also Gridder, Hunter: TWX Script Pack 1: Fast Zero Turn Mapping script / Author : Xide / Description : This version of the TWX Proxy ZTM script is much faster tha
- `navigation-grid/ls-mapart.ts` (309 lines) — also Gridder, Miner: =-------- -------=# / =--------------------------- LoneStar's MapArt -----------------------------=# / =-------- -------=# / Incep Date : Ju
- `navigation-grid/ls-scout-v20.ts` (1162 lines) — also Gridder, Miner: =-------- -------=# / =--------------------- LoneStar's Unexplored Sector Scout -------------------------=# / =-------- -------=# / Incep Da
- `navigation-grid/ls-tfinder-v11.ts` (551 lines) — also Gridder, Hunter: My first .TS Release - Remeber, I'm a Weekend Warrior Scriptor so don't expect much in the / way of Prof. coding :) / JAN 8 Added invisible 
- `navigation-grid/ls-tunnel-finder-v10.ts` (534 lines) — also Gridder, Hunter: / & ANSI_8 & / * LoneStar's Tunnel Finder / * --/-- / * Version / / & ANSI_8 & / / & ANSI_6 & / / Z.T.M. Check Running / setTextOutTrigger A
- `navigation-grid/ls-unexscout-v3.ts` (1158 lines) — also Gridder, Miner: & $TagLine & / & ANSI_14 & / & ANSI_14 & / & ANSI_14 & / Backwards / Forwards / & ANSI_14 & / & ANSI_14 & / &ANSI_8& / &ANSI_15& / & ANSI_14
- `navigation-grid/ls-warpfinder-v13.ts` (786 lines) — also Miner, Gridder: =-------- -------=# / =---------------------------- LoneStar's Warp Finder ------------------------------=# / =-------- -------=# / Incep Da
- `navigation-grid/oz-explore-v1.ts` (1131 lines) — also Gridder, Miner: heh yeh baby / hunter in the house / charge clears nnf dead ends / lets check for dead ends here first / need to have them exported to file 
- `navigation-grid/oz-explorer.ts` (641 lines) — also Gridder, Miner: explorer / checks checks for nnf and nnf dead ends / logs as u grid - uses subspace commands / check if we can run it from here / This scrip
- `navigation-grid/phx-sectorlist.ts` (623 lines) — also Gridder, XO: phx Sector List Generator v3.2 / -----Set Initial Variables--------------------------------------------------- / -----pHx Logo--------------
- `navigation-grid/pro-ztm-speed.ts` (351 lines) — also Gridder: ProZTM_Speed / Written by: Promethius / May 2006 / This script is written for speed and not total accuracy. Good to use / when StarDock is h
- `navigation-grid/pro-ztm4.ts` (1205 lines) — also Gridder, CEO: Please leave this header intact. This script is released for the players / and scripters to use. / proZTM Originally written by Promethius /
- `navigation-grid/ztmsupg.ts` (443 lines) — also Gridder, Builder: This script needs to be run from a global-friendly prompt. / SupGZTM Settings for / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_1
- `trading-cashing/2-probe--pink-scripts2.ts` (248 lines) — also Pirate, Trader: check location / This script must be run from the command menu / get defaults / create setup menu / **Value must be a number* / **Bad value*
- `trading-cashing/2-probe--pink-scripts3.ts` (232 lines) — also Pirate, Trader: check location / This script must be run from the command menu / get defaults / create setup menu / **Value must be a number* / **Bad value*
- `trading-cashing/3-probe.ts` (138 lines) — also Pirate, Trader: TWX Script : E-Probe Deadends or Bubbles -- Modified to do Unexplored Sectors -- from HOMESECTOR! -- / Author : Sam - chemicalppl@mindless.c
- `trading-cashing/class0supg.ts` (42 lines) — also Trader, Builder: TWX SupG Script : Class0SupG.ts / Author : SupG / Date Completed/Updated: 12/22/02 / Description : Simple script that uses ZTM data to find 
- `trading-cashing/eprobe.ts` (142 lines) — also Pirate, Trader: TWX Script : E-Probe Deadends or Bubbles -- Modified to do Unexplored Sectors -- from HOMESECTOR! -- / Author : Sam - chemicalppl@mindless.c
- `trading-cashing/prober.ts` (294 lines) — also Pirate, Trader: Script Name : SupGProber / Author : SupG / Description : Sends out probes, either from a file, randomly, or to unexplored / sectors. Creates
- `trading-cashing/supgclass0.ts` (38 lines) — also Trader, Builder: TWX SupG Script : SupGClass0.ts / Author : SupG / Description : Simple script that uses ZTM data to find likely / sectors that may contain a
- `trading-cashing/supgportcompare.ts` (462 lines) — also Trader, XO: * -= / SupG's Port Report Comparison Script / * -= / Version 3.0 / ANSI_11 / ANSI_15 / ANSI_15 / ANSI_8 / ANSI_10 / ANSI_8 / ANSI_10 / ANSI_
- `trading-cashing/supgprober.ts` (291 lines) — also Pirate, Trader: Script Name : SupGProber / Author : SupG / Description : Sends out probes, either from a file, randomly, or to unexplored / sectors. Creates
- `trading-cashing/supgtunnelfinder.ts` (252 lines) — also Trader: Author : SupG / Description : Reads CIM information and reports tunnel information / Tunnel: group of sectors, with two warps out, linked to
- `trading-cashing/tt-q-probe.ts` (330 lines) — also Pirate, Trader: _T_q_probe.ts / Script Name : Traitor's Quick Prober / Author : Traitor <traitor@tw-cabal.com> / Description : A simple tool to speed up man
- `utilities/MTC_PortCIM.ts` (4 lines) — also Utility: 
- `utilities/MTC_WarpCIM.ts` (4 lines) — also Utility: 

### Trader (29)

- `trading-cashing/1-port--pink-scripts.ts` (205 lines) — also Hunter: TWX Script Pack 1: Port pair trading script / Author : Xide / Description : Trades between two sectors with ports, buying and / selling prod
- `trading-cashing/1-port--pink-scripts3.ts` (199 lines) — also Hunter: TWX Script Pack 1: Port pair trading script / Author : Xide / Description : Trades between two sectors with ports, buying and / selling prod
- `trading-cashing/1-portfast--pink-scripts.ts` (65 lines): TWX Script Pack 1: Fast port pair trading script / Author : Xide / Description : A faster but much less efficient version of 1_Port.twx. / S
- `trading-cashing/1-portfast--pink-scripts3.ts` (64 lines): TWX Script Pack 1: Fast port pair trading script / Author : Xide / Description : A faster but much less efficient version of 1_Port.twx. / S
- `trading-cashing/1-trade--pink-scripts.ts` (175 lines) — also Killer, Explorer: TWX Script Pack 1: Basic trade script / Author : Xide / Description : Navigates the game through the use of a density scanner, / running hol
- `trading-cashing/1-trade--pink-scripts3.ts` (174 lines) — also Killer, Explorer: TWX Script Pack 1: Basic trade script / Author : Xide / Description : Navigates the game through the use of a density scanner, / running hol
- `trading-cashing/2-buydown.ts` (187 lines): check location / This script must be run from a planet surface / get defaults / **Value must be a number* / **Value must be a number* / auto
- `trading-cashing/2-sdt.ts` (251 lines) — also Pirate: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / **Value must be a num
- `trading-cashing/2-worldtrade.ts` (170 lines) — also Miner, XO: check location / This script must be run from the command menu / get defaults / create setup menu / set move routine prefs / WorldTrade must
- `trading-cashing/admintool--pink-scripts--variant-2.ts` (54 lines): Exiled TWX Script: Exiled Admin Script / Borg / Author : Pinky / Description : / Warnings : / Other : / check if we can run it from here / T
- `trading-cashing/buydownsupg.ts` (436 lines) — also CEO, XO: This script must be run from the game Command prompt. / SupGBuydown Settings for / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10
- `trading-cashing/end-ne.ts` (43 lines) — also Builder: Ender No EXP Upgrade v1.0 / Upgrades a port to a specified point without gaining exp or align. / *What unit would you like to upgrade?* / *H
- `trading-cashing/end-qx.ts` (40 lines) — also Hunter: Ender's quick xport v1.0 / Quicly xports you into a safe ship. / *What ship number would you like to xport to?* / *What key would you like t
- `trading-cashing/ep-class-0.ts` (56 lines) — also Explorer, Builder: Script: EP_Class_0.ts, v1.2 / Author: ElderProphet - ElderProphet@comcast.net / Last Update: 12/2005 / Future Plans: Update for use with CUR
- `trading-cashing/furbsupg.ts` (659 lines) — also Miner, Pirate: check if we can run it from here / This script must be run from the command menu at StarDock / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_
- `trading-cashing/ls-ports.ts` (288 lines) — also Explorer, Builder: =-------- -------=# / =------------------------ LoneStar's Port Emporium ----------------------------=# / =-------- -------=# / Incep Date :
- `trading-cashing/mob-shipscrubber-v18.ts` (205 lines) — also Miner, Colonizer: ShipScrubber v1 / by mobby / This is my first publicly scructured script released / I decided to release the source so that others might be 
- `trading-cashing/oz-planet-trade-best.ts` (1236 lines) — also Pirate, Explorer: **NEED TO BE AT CIT PROMPT!!** / new code for allowing of MegaRobs / *----------------------------------------* / / / *---------------------
- `trading-cashing/oz-planet-trade-speed.ts` (1236 lines) — also Pirate, Explorer: **NEED TO BE AT CIT PROMPT!!** / new code for allowing of MegaRobs / *----------------------------------------* / / / *---------------------
- `trading-cashing/pairfindersupg.ts` (259 lines) — also Explorer, Pirate: TWX SupG Script : PairFinderSupG / Author : SupG / Date Completed/Updated : 12/21/02 / Description : Searches CIM information for port pairs
- `trading-cashing/pro-adjacentspeedbuy.ts` (265 lines) — also Hunter: adjacent sector speedbuy / ** This script must start at the planet prompt!! ** / ** Please get to the planet prompt... ** / *<<<<<<<<<< / Pr
- `trading-cashing/sdtsupg.ts` (671 lines) — also Pirate, CEO: Turn off AutoHaggle/Steal on SupGQuikPanel (if running) / check prompt / This script must be run from the command prompt / initialize Variab
- `trading-cashing/supgpairfinder.ts` (362 lines) — also Explorer, Pirate: Author : SupG / Description : Reads CIM information and reports Port Pair Information / to a file. / Trigger Point : Sector command prompt /
- `trading-cashing/supgripeports.ts` (109 lines) — also Explorer, Colonizer: TWX SupG Script : SupGRipePorts / Author : SupG / Description : Script reads CIM data and reports via subspace or corporate / memo, ports th
- `trading-cashing/supgtripdistance.ts` (33 lines) — also XO, Gridder: run from command prompt, when corp/personal fig is tripped, the script will report the distance from your current location over fedcomm / Th
- `trading-cashing/tt-eq-buy-mcic.ts` (452 lines) — also Miner, XO: Traitor's Equipment Buying MCIC Tracker / Based on Cherokee's CK Equip Haggle Tracker / It was a lot easier to rewrite his than to rewrite m
- `trading-cashing/tunnellistsupg.ts` (136 lines) — also Explorer: TWX SupG Script : SupGTunnelList / Author : SupG / Date Completed/Updated : 01/30/02 / Description : Searches CIM information for tunnels, a
- `trading-cashing/worldptrade.ts` (471 lines) — also CEO, Builder: This script must be run from the citadel or planet prompt. / halt / setVar $botloaded $botloaded_inc~botloaded / SupGWorldPTrade Settings fo
- `trading-cashing/xan-amtrak.ts` (142 lines) — also Explorer, Builder: Amtrak fig calculator/checker / version 1.0 by Xanos 10/19/2005 / for TWXProxy 2.03 Final / computes sectors to fig, / optionally checks whi

### Pirate (28)

- `planet-citadel/ep-no-mugging.ts` (131 lines) — also Builder, Capper: Script Name : No_Mugging.ts / : aka Traitor's "I'm a moron at SD" script / Author : Inspired by Traitor, mostly written by Elder Prophet / :
- `trading-cashing/1-ssm--pink-scripts.ts` (122 lines) — also Trader, Hunter: TWX Script Pack 1: Sell-Steal-Move script / Author : Xide / Description : SSM script for evils. The first steal is from the / OPPOSITE secto
- `trading-cashing/1-ssm--pink-scripts3.ts` (143 lines) — also Trader, Hunter: TWX Script Pack 1: Sell-Steal-Move script / Author : Xide / Description : SSM script for evils. The first steal is from the / sector the pla
- `trading-cashing/1-ssm--twx30-scripts-pack1.ts` (166 lines) — also Trader, Hunter: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/1-sst--pink-scripts.ts` (120 lines) — also Trader, Hunter: TWX Script Pack 1: Sell-Steal-Transport script / Author : Xide / Description : SST money making script for evils - a more advanced / version
- `trading-cashing/1-sst--pink-scripts3.ts` (119 lines) — also Trader, Hunter: TWX Script Pack 1: Sell-Steal-Transport script / Author : Xide / Description : SST money making script for evils - a more advanced / version
- `trading-cashing/2-sst--pink-scripts3.ts` (200 lines) — also Trader: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / **Value must be a num
- `trading-cashing/2-sst--twx30-scripts-pack2.ts` (223 lines) — also Trader: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/2-worldssm.ts` (174 lines) — also Trader, Hunter: check location / This script must be run from the command menu / get defaults / create setup menu / set move routine prefs / set SSM prefs /
- `trading-cashing/busttrack.ts` (70 lines) — also Hunter, Trader: 
- `trading-cashing/end-sst.ts` (9 lines) — also Trader, XO: Ender's Team SST / Will automate the SST process... / create setup menu
- `trading-cashing/ls-bust-manager.ts` (165 lines) — also Trader: =-------- -------=# / =--------------------- LoneStar's Bust Manager I/O -------------------------=# / =-------- -------=# / Incep Date : Ju
- `trading-cashing/megarob.ts` (41 lines) — also Trader: Quick Megarob script / Author: Tweety / Description: Just a lazy way to rob a port when your done buying it down. / Script Aborted: Must be 
- `trading-cashing/megarob1.ts` (51 lines) — also Trader, Builder: Quick Megarob script / Author: Tweety/Grave / Description: Just a lazy way to rob a port when your done buying it down. / Script Aborted: Mu
- `trading-cashing/pinkssm--pink-scripts-supg.ts` (816 lines) — also Miner, Trader: TWX SupG Script : SupGWorldSSM2 / Author : SupG / Description : Searches universe for good SSM spots and makes / you tons of cash / Trigger 
- `trading-cashing/pinkssm--pink-scripts.ts` (863 lines) — also Miner, Trader: TWX SupG Script : SupGWorldSSM2 / TWX Pink Mods : pinkSSM / Author : SupG / Description : Searches universe for good SSM spots and makes / y
- `trading-cashing/rin-team-sst.ts` (1062 lines) — also CEO, Trader: ----- SCRIPT NAME AND VERSION ----- / CREDITS / Written by Rincrast, based on Cherokee's SST + Jet / KNOWN ISSUES / None / REVISION HISTORY 
- `trading-cashing/sstsupg.ts` (498 lines) — also Trader, XO: Turn off AutoHaggle/Steal on SupGQuikPanel (if running) / check prompt / This script must be run from the command prompt / initialize Variab
- `trading-cashing/supgbusttracker.ts` (100 lines) — also Hunter, Trader: *Would you like to clear busts?* / *Busts Cleared*
- `trading-cashing/supgworldssm20.ts` (805 lines) — also Miner, Trader: TWX SupG Script : SupGWorldSSM2 / Author : SupG / Description : Searches universe for good SSM spots and makes / you tons of cash / Trigger 
- `trading-cashing/tt-buster.ts` (1242 lines) — also Trader, Killer: Script Name : Traitor's Safer Planet Busting Script / : _0_0_T_Buster.ts / : / Author : Traitor traitor@tw-cabal.com / : / Description : A s
- `trading-cashing/tupbuster.ts` (206 lines) — also Trader, Hunter: This script must be run from the game <StarDock> prompt. / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / *Press the number of the option you*wish 
- `trading-cashing/turbosst.ts` (175 lines) — also Trader, Builder: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/worldssmsupg.ts` (578 lines) — also Miner, Trader: This script must be run from the command menu / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / $fignum / AN
- `utilities/2-evil.ts` (310 lines) — also Utility, XO: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / **Value must be a num
- `utilities/2-sdf.ts` (280 lines) — also Utility, Trader: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / **Value must be a num
- `utilities/2-ssf.ts` (226 lines) — also Utility, Trader: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / **Value must be a num
- `utilities/quikpanelsupg.ts` (692 lines) — also Miner, Utility: **Would You like to clear your busts?** / Settings for / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANSI_15 / ANSI_10 / ANS

### Colonizer (5)

- `planet-citadel/2-masscolonise--pink-scripts3.ts` (78 lines) — also Builder, Hunter: check location / This script must be run from the command menu / create setup menu / open config menu / disconnected. Wait for the prompt th
- `planet-citadel/2-masscolonise--twx30-scripts-pack2.ts` (99 lines) — also Builder, Hunter: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `planet-citadel/ls-terra-alarm.ts` (281 lines) — also Miner, Builder: ANSI_14 / ANSI_14 / ANSI_14 / ANSI_14 / & ANSI_14 & / & ANSI_15 & / do nothing
- `planet-citadel/proecolonizer5.ts` (1222 lines) — also Builder, XO: proEZcolonizer version 5.0 / need done - monitor cols / verify bwarp from multiple planets / **Script must start at Citadel, Planet, or Sect
- `utilities/colosupg.ts` (770 lines) — also Utility, CEO: This script must be run from the game Command prompt. / obtain ship information / clear avoids

### Builder (60)

- `planet-citadel/1-ecol--pink-scripts.ts` (116 lines) — also Colonizer, Hunter: TWX Script Pack 1: Express colonisation script / Author : Xide / Description : Express warps between terra and the planet, grabbing / and dr
- `planet-citadel/1-ecol--pink-scripts3.ts` (111 lines) — also Colonizer, Hunter: TWX Script Pack 1: Express colonisation script / Author : Xide / Description : Express warps between terra and the planet, grabbing / and dr
- `planet-citadel/1-tcol--pink-scripts.ts` (147 lines) — also Colonizer, Hunter: TWX Script Pack 1: Trans-colonisation script / Author : Xide / Description : Colonisation script which twarps to terra and back. Can / obtai
- `planet-citadel/1-tcol--pink-scripts3.ts` (146 lines) — also Colonizer, Hunter: TWX Script Pack 1: Trans-colonisation script / Author : Xide / Description : Colonisation script which twarps to terra and back. Can / obtai
- `planet-citadel/1shipclearsupg.ts` (644 lines) — also Explorer, XO: This Script must be run from either the Citadel prompt / This script requires a holo scanner to run. / SupG1ShipClear Settings for / ANSI_15
- `planet-citadel/2-col.ts` (216 lines) — also Colonizer: check location / This script must be run from the surface of a planet / get defaults / create setup menu / open config menu / **Value must b
- `planet-citadel/2-gather.ts` (231 lines) — also Colonizer, Trader: check location / This script must be run from a planet surface / get defaults / set move routine prefs
- `planet-citadel/2shipclear.ts` (91 lines) — also Killer, Hunter: TWX SupG Script : Fire Horse Advanced Online Combat Script / Author : SupG and Res Judicata / Description : Script Requires 2 ships and a wa
- `planet-citadel/admintool--pink-scripts.ts` (86 lines): Exiled TWX Script: Exiled Admin Script / Borg / Author : Pinky / Description : / Warnings : / Other : / show script banner / ANSI_3 / ANSI_1
- `planet-citadel/admintool--pink-scripts3.ts` (92 lines): Exiled TWX Script: Exiled Admin Script / Borg / Author : Pinky / Description : / Warnings : / Other : / show script banner / ANSI_3 / ANSI_1
- `planet-citadel/al-planetsectorfigdump.ts` (148 lines) — also Killer: Author : Alexio / Generation 8008 / modified by Rincrast / Script Name : Planet to Sector Fighter Dump / Last Modified : April. 17, 2003 / D
- `planet-citadel/cannon-calculator.ts` (145 lines): Script Title : Quasar Cannon Blast Calculator / Author : RammaR / Revision Date : 10/10/02 / Description : Input the blast data from 2 conse
- `planet-citadel/cannonperc.ts` (31 lines) — also Hunter: Quick script to calculate % for amount to fire on sector q-gun. / Author: Gravedigr / Description: Start in citadel and will set % for accur
- `planet-citadel/chat.ts` (26 lines) — also Colonizer, Pirate: Chat.TS / Author: Grim Reaper aka BETA / Comments: Shrug, I needed something to let me talk. / Desc: Chat Script. I can make one with auto r
- `planet-citadel/createplanet.ts` (343 lines) — also Hunter: Script name : Create Planets / Last Update : 4.9.2003 / Description : Select multiple planets and stop if / : any of them are created. Use's
- `planet-citadel/dny-counter-torp.ts` (187 lines) — also Hunter, Killer: Dnyarri's counter-torper. Ender wrote one a while back, it never / worked... and the idea is useful in some situations. Only real / problem 
- `planet-citadel/dny-planet-vacuum.ts` (853 lines) — also Colonizer, XO: Dnyarri's Planet Vacuum. A 2-pass sector stripper with a handful / of options for moving products, colonists, and fighters from / multiple s
- `planet-citadel/dny-refiller.ts` (221 lines) — also CEO, XO: === Dnyarri's corpie refiller === / Lifts from a planet and refills a corpie's ship. / Designed to be called from a bot. / 4 vars: / $target
- `planet-citadel/end-bd.ts` (71 lines): Ender's Quick Backdoor finder v1.0 / Will quickly find the back door of Terra or StarDock / You can find back door to terra anywhere, but fo
- `planet-citadel/end-xpd.ts` (37 lines): Ender's Deploy/Xport/PlanetDrop v1.0 / Script used by solo players to quickly deploy fig, xport, land, drop planet. / *What ship number woul
- `planet-citadel/fire-horse.ts` (137 lines) — also Killer, Hunter: TWX SupG Script : Fire Horse Advanced Online Combat Script / Author : SupG and Res Judicata / Description : Script Requires 2 ships and a wa
- `planet-citadel/hide.ts` (406 lines) — also Miner, CEO: Exiled TWX Script: Planet Relocation Hide Script V. 0.01 / Author : Pinky / Description : / Warnings : / Other : / check if we can run it fr
- `planet-citadel/ls-dock-me.ts` (531 lines) — also Miner, Explorer: =-------- -------=# / =------------------------------ DocMe w/Auto Return ------------------------------=# / =-------- -------=# / Incep Dat
- `planet-citadel/ls-dtorp-v1.ts` (495 lines) — also Miner, Colonizer: =-------- -------=# / =-------------------------- LoneStar's Density Photon -------------------------=# / =-------- -------=# / Incep Date :
- `planet-citadel/ls-mcic-001.ts` (299 lines) — also Hunter, Trader: =-------- -------=# / =--------------------- LoneStar's MCIC Eqip Filter -------------------------=# / =-------- -------=# / Incep Date : Ju
- `planet-citadel/ls-merc.ts` (110 lines) — also CEO, Explorer: This is for users of the Mind-Over-Matter BOT. / A simple script that utilizes the MOMBot Modules to MERCH ORG & EQU from / planets in a sec
- `planet-citadel/ls-planet-creation-v10a.ts` (564 lines) — also XO, Hunter: =-------- -------=# / =--------------------- LoneStar's Pop Goes The World -------------------------=# / =-------- -------=# / Incep Date : 
- `planet-citadel/ls-planet-stripper-v103.ts` (650 lines) — also Miner, Colonizer: &$TAG& / &$TAG& / &$TAG& / &$TAG& / waiton "Planet command (?=help)" / &$TAG&
- `planet-citadel/ls-planet.ts` (166 lines) — also Hunter: =---------------- Prompt Check ------------------------------ / & ANSI_12 & / =---------------- CN1 Check --------------------------------- 
- `planet-citadel/ls-swat-v10.ts` (992 lines) — also Miner, Killer: =-------- -------=# / =------------------------------ LoneStar's S.W.A.T E1 ------------------------------=# / =-------- -------=# / Incep D
- `planet-citadel/md-planetstripper.ts` (550 lines) — also Colonizer, Hunter: MD Planet Stripper / ANSI_14 / ANSI_6 / ANSI_14 / ANSI_6
- `planet-citadel/misc-optimizer.ts` (313 lines) — also Pirate, Colonizer: mental notes / tweak same planet col transfer (needs the loop) / script multi planet col transfer / script express and Twarp multi planet tr
- `planet-citadel/oz-dend-pdrop.ts` (451 lines) — also CEO, Gridder: OZ anticipation pwarp drop for dead ends- for level 6- for those pesky chargers that clear dead ends / see if we can run here... / **NEED TO
- `planet-citadel/oz-reload.ts` (161 lines) — also Miner, Hunter: OZ Relaoder 2.0 / :D / check if we can run it from here / This script must be run from the Planet Prompt / *--------------------------------
- `planet-citadel/ph-pdrop.ts` (700 lines) — also Miner, CEO: Parrothead Pdropper (Sub Prompt) - Public Version / =-=-=-=-=-check for file exists=-=-=-=- / *What is the 'in game' name of the bot? (one w
- `planet-citadel/phs-pdrop.ts` (699 lines) — also Miner, CEO: Parrothead Pdropper (Sub Prompt) - Public Version / =-=-=-=-=-check for file exists=-=-=-=- / *What is the 'in game' name of the bot? (one w
- `planet-citadel/phx-quickdraw.ts` (721 lines) — also Pirate, Explorer: QuickDraw 3.0 by p][x / 0 : Report class 0 locations via Subspace, or ask for them if needed. / 1 : TWarp to NavPoint 1. / 2 : TWarp to NavP
- `planet-citadel/placef.ts` (66 lines) — also Miner, XO: Exiled TWX Script: Homesector Fedspace Protection Fighter Mine Placement Script! -;) / Author : Pinky / Description : / Warnings : Must Have
- `planet-citadel/pro-masscitbuilder-v09.ts` (772 lines) — also Colonizer, XO: move cols/product to planet from a donor planet for Citadel upgrade / Original Script by: Promethius - Released as .cts 01/2011 / 03/2011 - 
- `planet-citadel/pro-planet-display.ts` (88 lines) — also XO, Hunter: planetDisplay.ts by Promethius / planet displays sorted by sector order / display lines used to seperate bases / echos to screen display onl
- `planet-citadel/psii-mslcheck.ts` (298 lines) — also Hunter: TWX Script : MSL Checker / Version : 1.4 / Author : Psion / Description : Either lists all MSL sectors or checks if a single sector is in th
- `planet-citadel/psii-plander.ts` (102 lines) — also Killer: TWX Script : Photon, move, and the land on a designated planet / Version : 2.2 / Author : Psion / Description : Photons an adjacent sector, 
- `planet-citadel/ptorpsupg.ts` (468 lines) — also Miner, XO: Script Name : SupGAllInOnePhoton TWX V2 / Script Author : SupG / Date Completed/Updated : 11/15/03 / Start Prompt : Command or Citadel promp
- `planet-citadel/pws.ts` (130 lines) — also Explorer, Hunter: Exiled TWX Script: Planet Product Selling Script / Author : Pinky / Description : Places Figs in defined sectors twarps planet to sectors an
- `planet-citadel/rin-burst-and-retreat.ts` (209 lines) — also Miner, Gridder: Rincrast's burst and retreat / Bursts into sector and back out, options to deploy fighters / Works from planet surface or from citadel; will
- `planet-citadel/rin-loader.ts` (86 lines) — also Gridder: Rincrast's Tholian Reloader script, version 1.1.1 / Works with Rinbot and is NEEDED for the rinbot reloader feature / *Would you like the re
- `planet-citadel/slice.ts` (264 lines) — also Hunter, Killer: WarpSlice 1.0 - Beta 03/19/03: Pink / Set's Avoids while going and replots course, on anomolys and density. / Note: Avoids Stardock Sectors 
- `planet-citadel/supgpdrop.ts` (51 lines) — also Gridder, Hunter: Pdrop Script / Drops a planet on someone stupid enough to hit one of your figs / Start Script from citadel of the planet you wanna use. / no
- `planet-citadel/target.ts` (120 lines) — also Explorer, Hunter: Script Name : SupGTarget / Script Author : SupG / Date Completed/Updated : 01/22/02 / Start Prompt : Command / Script Requirements : SupGInc
- `planet-citadel/test.ts` (60 lines) — also Miner: Exiled TWX Script: Homesector Fedspace Protection Fighter Mine Placement Script! -;) / Author : Pinky / Description : / Warnings : Must Have
- `planet-citadel/tripdistance.ts` (52 lines) — also XO, Gridder: TWX SupG Script : TripDistanceSupG / Author : SupG / Date Completed/Updated : 01/30/03 / Description : Monitors fig hits and sends a subspac
- `planet-citadel/tutandemptorp.ts` (177 lines) — also Miner, Gridder: This script must be run from the Command or Citadel prompt. / This script requires photons to run. / **Fighter list was last refreshed : / ,
- `ship-upgrades/ls-dock-shopper-v33.ts` (3007 lines) — also Miner, Colonizer: Version 2.50 / Dec 21 06 - fixed haz warning when Max'n everything --increasing self-torp avoidance / Dec 21 06 - fixed sector Fig detection
- `ship-upgrades/ls-ore-v162.ts` (1068 lines) — also Miner, Explorer: =-------- -------=# / =--------------------------- LoneStar's OREinator ---------------------------------=# / =-------- -------=# / Incep Da
- `ship-upgrades/saar-furb.ts` (611 lines) — also Pirate, XO: ----- SCRIPT NAME AND VERSION ----- / ----- Adapted from Cherokees Furbing script, sits on dock ----- / ----- between runs and replenishs Sh
- `trading-cashing/2-massupgrade-agent.ts` (98 lines) — also Trader, Hunter: check location / This script must be run from the command menu / get defaults / create setup menu / set move routine prefs / Agent copy (202
- `trading-cashing/2-massupgrade.ts` (92 lines) — also Trader, Hunter: check location / This script must be run from the command menu / get defaults / create setup menu / set move routine prefs / open config men
- `trading-cashing/misc-kl-no-aln-upgrade.ts` (164 lines) — also Trader, Hunter: Karl's 0 alignment gain port upgrading script / v 0.1 / You want XP but no alignment change? Here's a solution. / Check fuel max / Check org
- `utilities/2-build.ts` (337 lines) — also Trader, Utility: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu
- `utilities/ph-msl-echo.ts` (383 lines) — also Utility, XO: ANSI_3 / ANSI_11 / [1;5;32m / Msl Sector / * STARDOCK is in Sector / ******************************************add sector bounds check / Fin

### Gridder (76)

- `combat-defense/ls-surround-v2.ts` (1432 lines) — also Killer, Miner: =-------- -------=# / =------------------------------ Surround Drop v1.0e ------------------------------=# / =-------- -------=# / Incep Dat
- `combat-defense/rin-surround.ts` (104 lines) — also Killer, Miner: currently does whatever you want. :) / Rincrast's surround, based on SupG's / Version 1.1 / Added option to deploy space mines in the surrou
- `combat-defense/suddendeath.ts` (384 lines) — also Killer, Hunter: TWX : Generic Sudden Death / Author : Fornax. Parts and ideas borrowed from other scripts. / Credits to : Xide, SupG / Description : / Trigg
- `combat-defense/surround--pink-scripts.ts` (88 lines) — also Killer: Are we at the correct prompt? / This script must be run from the game command menu / ASK: Number of fighters to leave in each sector / ASK: 
- `combat-defense/surround--twx-supg.ts` (17 lines) — also Killer: 
- `navigation-grid/1-move--pink-scripts.ts` (182 lines) — also Hunter: TWX Script Pack 1: Move product script / Author : Xide / Description : Move products from one planet to another. Can work / with planets whi
- `navigation-grid/1-move--pink-scripts3.ts` (179 lines) — also Hunter: TWX Script Pack 1: Move product script / Author : Xide / Description : Move products from one planet to another. Can work / with planets whi
- `navigation-grid/1-movecol--pink-scripts.ts` (193 lines) — also Colonizer, Hunter: TWX Script Pack 1: Move colonist script / Author : Xide / Description : Move colonists from one planet to another. Can work / with planets w
- `navigation-grid/1-movecol--pink-scripts3.ts` (192 lines) — also Colonizer, Hunter: TWX Script Pack 1: Move colonist script / Author : Xide / Description : Move colonists from one planet to another. Can work / with planets w
- `navigation-grid/1-movefig--pink-scripts.ts` (178 lines) — also Hunter: TWX Script Pack 1: Move fighter script / Author : Xide / Description : Move figs from one planet to another. Can work / with planets which a
- `navigation-grid/1-movefig--pink-scripts3.ts` (174 lines) — also Hunter: TWX Script Pack 1: Move fighter script / Author : Xide / Description : Move figs from one planet to another. Can work / with planets which a
- `navigation-grid/1-movefig--twx30-scripts-pack1.ts` (200 lines) — also Hunter: Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `navigation-grid/2-find.ts` (142 lines) — also Hunter: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / set script prefs to r
- `navigation-grid/2-query.ts` (102 lines): create setup menu / open config menu / loop through all sectors - report the ones that match our query / clear out query output file / $port
- `navigation-grid/3-collecttolls.ts` (100 lines) — also XO, Explorer: CollectTolls v1.1 / by synack / retrieves all of the tolls that your deployed figs have collected / notes: / - works best when combined with
- `navigation-grid/blindwarp.ts` (16 lines) — also Hunter: Author : The Bounty Hunter / Description : Simple script that protects you from blind / warping. / Trigger Point : Any blind Warp / Advertis
- `navigation-grid/dny-casual-grid.ts` (153 lines) — also Trader, XO: Casual gridder by Aaron Colman, aaron@ibasics.biz. / This script is released under the GPL on June 8th, 2005 / Go here for the license: http
- `navigation-grid/dny-casual-gridmow.ts` (263 lines) — also Trader, Capper: Casual gridder by Aaron Colman, aaron@ibasics.biz. / This script is released under the GPL on June 8th, 2005 / Go here for the license: http
- `navigation-grid/dny-easy-gridder.ts` (280 lines) — also Killer, Hunter: Easy gridder by Dnyarri. / Script that helps to automate the casual gridding process. / Kills figs if it hits them, lays figs as it goes, ca
- `navigation-grid/dny-fighit-snippet.ts` (57 lines) — also Hunter: When dealing with fighit responses like torps, drops, / etc, it's important to check for certain conditions. / Is it an alien? Is it a spoof
- `navigation-grid/dny-print-alien-spaces.ts` (94 lines) — also Explorer: A simple script to spit out a list of known alien spaces / for a game to a file. This file will be in your base / (root) TWXPROXY directory.
- `navigation-grid/dny-quick-figs.ts` (197 lines) — also Builder, Hunter: Dnyarri's quick figs - A fig refresh that works from / several prompts, turns off ansi and writes the data in / both a CK figfile and as sec
- `navigation-grid/end-pg.ts` (232 lines) — also Miner, XO: Ender Passive Grid, version 1.0 / This is to be used in games where hitting enemy figs is NOT an option. But gridding is to be done all the 
- `navigation-grid/figdelay.ts` (124 lines) — also Miner, Killer: figDelay.ts / by Onyx / 11.12.2002 Ver. .01b (beta) / Thanks to Xide for his 1_Trade.ts script, to SupG / for the great scripts at the scrip
- `navigation-grid/gravegrid.ts` (18 lines): Gridding script by Gravedigr and Xide / Macro to save ship: b4577*yx60**l86*c
- `navigation-grid/grid--pink-scripts.ts` (316 lines) — also Builder, Hunter: WarpGrid 1.0 - Beta : Pink, Grid Macro/Code: Gravedigr, Xide / Set's Avoids while going and replots course, on anomolys and density. / Warni
- `navigation-grid/grids.ts` (114 lines) — also Builder, Hunter: Grid - Beta : clear avoids account and have your warp paths planned. / Setup / Leave Ship Above Planet / Start In This Ship / If Anomoly or 
- `navigation-grid/kaus-inefficent-tmilker.ts` (119 lines) — also Colonizer, Hunter: Inefficent TMilker / By: Kaus / Version 1.0 / **SCRIPT ASSUMES YOU HAVE A VALID ZTM!!! / *YOU MUST BE FEDSAFE/HAVE A FIG/PLANET IN YOUR SECT
- `navigation-grid/lawnmowersupg.ts` (158 lines) — also Hunter, Killer: SupGLawnMower / *Density scan while mowing? (Pointless if CN9 = ALL KEYS) / *1. Warp to / *2. Warp and photon into / *3. Warp to Stardock an
- `navigation-grid/ls-alien411.ts` (391 lines) — also Miner, XO: =-------- -------=# / =--------------------- LoneStar's Alien Directory Assistance ------------------------=# / =-------- -------=# / Incep 
- `navigation-grid/ls-grid-maker-v104.ts` (1226 lines) — also Miner, Builder: =-------- -------=# / =------------------------------ Grid Target Lister v1 ------------------------------=# / =-------- -------=# / Incep D
- `navigation-grid/ls-move-helper.ts` (279 lines) — also Miner, Pirate: & $TAGLINE & / & $TAGLINE & ANSI_1& / &ANSI_9& / & $TAGLINE & / * Press '@' To Use Course-Lock Feature / &$TAGLINE& / & #27 & / & $LINES & /
- `navigation-grid/ls-passivegridder-010.ts` (1470 lines) — also Miner, Explorer: =-------- -------=# / =--------------------- LoneStar's Passive Gridder -------------------------=# / =-------- -------=# / Incep Date : Cir
- `navigation-grid/ls-safemow.ts` (175 lines) — also Colonizer, Hunter: Routine finds safe path to mow when stuck in a pod / & ANSI_15 & / & ANSI_7 & / & $DEST & / & ANSI_7 & / & ANSI_7 & / & ANSI_7 & / & ANSI_14
- `navigation-grid/ls-speed-mow.ts` (287 lines) — also Miner, Explorer: LoneStar's LawnMow - Inspired in Part By Mind Dagger / Flips CN9, doesn't lay figs, tracks fig Loss along mow Path / More To do / *Run from 
- `navigation-grid/ls-tr-v103.ts` (1036 lines) — also XO, Explorer: =-------- -------=# / =------------------------------ Grid Target Lister v1 ------------------------------=# / =-------- -------=# / Incep D
- `navigation-grid/ls-txt-spitter.ts` (289 lines) — also XO, Hunter: =-------- -------=# / =------------------ LoneStar's Text-File Spitter --------------------------=# / =-------- -------=# / Incep Date : May
- `navigation-grid/ls-warpspec.ts` (371 lines) — also Explorer: =-------- -------=# / =-------------------------- LoneStar's WARPSPEC -----------------------------=# / =-------- -------=# / Incep Date : M
- `navigation-grid/md-lawnmow.ts` (153 lines) — also Explorer, Colonizer: MD Lawn Mow / **This script must be started from the*Command, Computer, Corporation, StarDock, or Terra prompt.** / *Drop Fighters? (Y/N)*
- `navigation-grid/mgrid.ts` (314 lines) — also Builder, Hunter: WarpGrid 1.0 - Beta : Pink, Grid Macro/Code: Gravedigr, Xide / Set's Avoids while going and replots course, on anomolys and density. / Warni
- `navigation-grid/misc-striptrailing.ts` (54 lines): Remove Trailing Spaces from value - Text/Numbers or any combo / Passed : $StripTrailing~Value - Multi/Single word value with trailing spaces
- `navigation-grid/nearfigsupg.ts` (236 lines) — also XO, Explorer: Script Name : SupGNearFig TWX V2 / Script Author : SupG / Date Completed/Updated : 12/22/02 / Start Prompt : Command / Script Requirements :
- `navigation-grid/oz-anticipation-bwarp-phot.ts` (379 lines) — also Builder, XO: OZ beam anticipation photon - for those pesky chargers / see if we can run here... / **NEED TO BE AT CIT PROMPT!!** / *---------------------
- `navigation-grid/oz-anticipation-pwarp-drop.ts` (342 lines) — also Builder, Hunter: OZ beam anticipation pwarp drop - for level 6- for those pesky chargers / see if we can run here... / **NEED TO BE AT CIT PROMPT!!** / *----
- `navigation-grid/oz-anticipation-pwarp-phot.ts` (369 lines) — also Builder, XO: OZ pwarp anticipation photon - for those pesky chargers / see if we can run here... / **NEED TO BE AT CIT PROMPT!!** / *--------------------
- `navigation-grid/oz-dend-bdrop.ts` (456 lines) — also CEO, Builder: OZ anticipation bwarp drop for dead ends for those pesky chargers that clear dead ends / see if we can run here... / **NEED TO BE AT CIT PRO
- `navigation-grid/oz-grid-test-for-beta2.ts` (1019 lines) — also Miner, Builder: heh yeh baby / hunter in the house / charge clears nnf dead ends / lets check for dead ends here first / need to have them exported to file 
- `navigation-grid/oz-nnf-gridder.ts` (748 lines) — also CEO, Hunter: OZ - nearest non figged sector gridder for twx 2 / duh / check if we can run it from here / This script must be run from the command prompt 
- `navigation-grid/oz-responder2-0.ts` (864 lines) — also Miner, Builder: OZ - Responder 2.0 for TWX2 / Multi-Option style responder for fig hit response / check if we can run it from here / This script must be run
- `navigation-grid/pathgridder.ts` (379 lines) — also Explorer, CEO: ansi_12 / check turns per day / check ship status / No long range scanner detected! / $min_figs / *Invalid Number* / $min_turns / *Invalid N
- `navigation-grid/ph-klearsector.ts` (115 lines) — also Miner, Builder: Team Kraaken Clear Sector / author Parrothead / thanks to Caretaker / thanks to Dnyarri's white paper on macro's / modification of this scri
- `navigation-grid/ph-scrolling-banner.ts` (61 lines) — also CEO, XO: scrolling banner / setvar with gosub so you can put clutter at bottom of script / show banner with gosub / script here / send "'" & $author 
- `navigation-grid/phx-figmover.ts` (213 lines) — also Builder, Hunter: Author: p][x / Script: Fighter Mover 1.0 / ** Do you want to empty all planet fighters into the sector? / ** Then you must start this script
- `navigation-grid/pinkfiglayer.ts` (108 lines) — also Hunter, Miner: Script Name : pinkfiglayer.ts / Author : pink (thanks SupG/Xide for lawnmower code/macro) / Description : Lawnmower to each sector in a list
- `navigation-grid/pmower2--pink-scripts2.ts` (324 lines) — also Hunter, Killer: PMower 2.0 - Beta 04/28/03: Pink / Set's Avoids while going and replots course, on anomolys and density. / Note: Avoids Stardock Sectors and
- `navigation-grid/pmower2--pink-scripts3.ts` (328 lines) — also Hunter, Killer: PMower 2.0 - Beta 05/05/03: Pink / Set's Avoids while going and replots course, on anomolys and density. / Note: Avoids Stardock Sectors and
- `navigation-grid/pro-sswarpspec.ts` (169 lines) — also XO, Hunter: Into the wild: 10/05/2008 / Please leave the above intact and / if you make changes, please note them / if you give this script out. / Yes, 
- `navigation-grid/psii-pmove.ts` (83 lines) — also Killer: TWX Script : Photon move / Version : 2.3 / Author : Psion / Description : Photons an adjacent sector, then enters the sector / Trigger Point
- `navigation-grid/rape.ts` (82 lines) — also Capper, Killer: Exiled TWX Script: / Author : Pinky / Description : / Warnings : / Other : / Rape Sector Script 1 / show script banner / ANSI_3 / ANSI_11 / 
- `navigation-grid/rin-figme.ts` (89 lines) — also Builder, XO: Rincrast's "FigMe" Reloader script, version 1.1 / Works with Rinbot and is NEEDED for the Rinbot figme feature / Script will attempt to rest
- `navigation-grid/saar-fin.ts` (85 lines): Saarducci Find v 1.0 / Running Saarducci Find 1.0** / fig array blatently stolen from oz / getdistance $d $f $t / if ($d=5) / if ($d>1) / if
- `navigation-grid/saar-ztm.ts` (199 lines) — also Explorer, Hunter: Saarducci ZTM v 1.0 / Running Saarducci ZTM 1.0 / Befor starting create a new database and toggle client deaf / Actually a new DB not necess
- `navigation-grid/slicetest.ts` (233 lines) — also Builder, Hunter: Setup / Get Turns / Avoid Fed Sectors / Main / ANSI_11 / ANSI_12 $currentturns ANSI_9 / ANSI_11 / ANSI_14 $currentwarps[$displaycheckloop] A
- `navigation-grid/supgbwarp.ts` (28 lines) — also Builder: TWX SupG Script : SupGBWarp / Author : SupG / Description : Simple script that uses the planetary transporter / to warp you to a sector bein
- `navigation-grid/supglawnmower.ts` (78 lines) — also Explorer, Hunter: Script Name : SupGLawnMower.ts / Author : SupG / Description : Warps you from one spot to another killing figs and laying figs as it goes / 
- `navigation-grid/supgnearfig.ts` (136 lines) — also CEO, XO: TWX Script : SupGNearFig / Author : SupG / Description : Bot script that calculates the nearest fig to sector / specified. / Directions : Sc
- `navigation-grid/usogrid.ts` (305 lines) — also Builder, Hunter: WarpGrid 1.0 - Beta 03/20/03: Pink, Grid By: Gravedigr, Xide / Set's Avoids while going and replots course, on anomolys and density. / Note:
- `navigation-grid/usogrid2.ts` (305 lines) — also Builder, Hunter: WarpGrid 1.0 - Beta 03/20/03: Pink, Grid By: Gravedigr, Xide / Set's Avoids while going and replots course, on anomolys and density. / Note:
- `planet-citadel/dny-simple-pgridder.ts` (144 lines) — also Builder, XO: Dnyarri's really simple callsaveme planet gridder. / I trust you're smart enough to scan before you go. / Make sure you have a planet scanne
- `planet-citadel/ls-pgridder06.ts` (1693 lines) — also Builder, Miner: gosub :IS_SAVEME_ON / *You must have a holoscanner to run this script. / **NEED TO BE AT CIT PROMPT!!**
- `planet-citadel/oz-planet-grid.ts` (538 lines) — also Builder, Miner: check if we can run it from here / **This script must be run from the citadel** / get denisty limit / *Invalid Number* / *Invalid Number* / 
- `planet-citadel/pgrid2--pink-scripts2.ts` (515 lines) — also Builder, Miner: WarpGrid 2.0 - Beta (06/25/03): By Pink / Set's Avoids while going and replots course on density. / Note: Avoids Stardock and Fedspace at st
- `planet-citadel/pgrid2--pink-scripts3.ts` (617 lines) — also Builder, Miner: pGrid 2.0 - Beta (07/06/03): By Pink / Set's Avoids while going and replots course on density. / Note: Avoids Stardock and Fedspace at start
- `planet-citadel/ram-pgrid-driver.ts` (116 lines) — also Builder, XO: echo ANSI_12&"**WARNING: " ANSI_15&"You " ANSI_13&"MUST" ANSI_15&" stay at the " ANSI_13&"Citadel Prompt" ANSI_15&" for the script to work.*
- `planet-citadel/rin-quick-pgridder.ts` (112 lines) — also Builder, Hunter: Rincrast's Quick Planet Gridder / Bursts into sector, destroys figs, if any, and then calls _ck_saveme.cts to get a pickup / Works from plan
- `utilities/misc-deploy.ts` (59 lines) — also Miner, Utility: ansi_15 / Deployment amount hardcoded for quick load up

### Miner (22)

- `combat-defense/end-sd.ts` (45 lines) — also Killer: Ender sector deploy 1.0 / Script used to leave a fighter, mine, etc. in each sector. Users editable. / *Would you like to lay figthers in ea
- `combat-defense/rin-minedeploy.ts` (104 lines) — also Gridder, Killer: Rincrast's mine deploy! / Deploys armids and limpets / Version 1.0 / *Invalid number of mines.* / *Invalid number of mines.* / *Invalid numb
- `combat-defense/rin-plocker.ts` (32 lines) — also Killer, Hunter: Rin's plock waiter, ver 1.2 / Limpet mine in 4770 activated
- `combat-defense/tt-0-0-02-dataminer.ts` (1408 lines) — also Killer, Explorer: Traitor's Data Miner Script / To run this script, you must create a subdirectory under your twx / dircetory called dataminer. All the files 
- `intel-data/dataman.ts` (365 lines) — also Intel Officer, Explorer: ANSI_14 / $cimhunt_inc~used_port_count / SupGDataman Settings for / ANSI_15 / ANSI_15 / ANSI_15 / $mencnt / ANSI_15 / ANSI_15
- `intel-data/ls-clv-sort.ts` (321 lines) — also Intel Officer, Colonizer: -------------------------------------- / * -------------------------------------- / # Rank Alignment Corp Trader Name Ship Type / --- ------
- `intel-data/ls-clv.ts` (456 lines) — also Intel Officer, Builder: =-------- -------=# / =-------------------------- LoneStar's CLV Monitor -------------------------=# / =-------- -------=# / Incep Date : FE
- `intel-data/pro-assetcheck.ts` (812 lines) — also Intel Officer, CEO: proAssetCheck.ts --- Provide an asset report for the corp. / This script will broadcast over subspace (make sure it isn't set to 0) / a repo
- `navigation-grid/ls-combined-mover-v11.ts` (1360 lines) — also Gridder, Builder: Version 1.1 / Fixed output stuff.. added commasize'n as well. / **Must Start From Planet Prompt** / * LoneStar's Combined Mover / * --------
- `navigation-grid/ls-ztm-11.ts` (1023 lines) — also Explorer, Gridder: Zero Warp Search / Warp search respective to $pass value / OneWay Search / & $TAGLINE & / Clearing SectorParameter / & $TAGLINE & / & $TAGLI
- `planet-citadel/ls-limp-pdrop-3.ts` (1267 lines) — also Builder, Killer: *** / !!POWERING UP!! / / * / Version / / A) / Get Active Limp Scan* / B) / Track Which Active Limp* / / / C) / Kill Type / Do Nothing* / Ci
- `planet-citadel/ls-new-game-v192.ts` (704 lines) — also Builder, Explorer: =-------- -------=# / =----------------------------- LoneStar's NewGame ---------------------------------=# / =-------- -------=# / Incep Da
- `planet-citadel/ls-sect-v162.ts` (732 lines) — also Builder, Explorer: =-------- -------=# / =--------------------- LoneStar's Express Col & Tow -------------------------=# / =-------- -------=# / Incep Date : J
- `planet-citadel/oz-dtorp.ts` (154 lines) — also Builder, Colonizer: density torp / checks for torps and fedspace...then density scans for greater dens / fires one time sends subspace sector info and halts / c
- `trading-cashing/ls-furby.ts` (491 lines) — also Trader, Explorer: This Script is designed to Find an adj FIG to Fed (1 to 10), using SectorParams. / It will Twarp to a jump point (obviously for Reds), mow t
- `trading-cashing/oz-passive-v1.ts` (1136 lines) — also Builder, Trader: heh yeh baby / hunter in the house / charge clears nnf dead ends / lets check for dead ends here first / need to have them exported to file 
- `utilities/ls-berightback-v1.ts` (694 lines) — also Utility, Builder: Turn Denial / LS_brb Version 1.0 (aka LoneStar's Black Rose Boogie) / Finished December 11 2006 / Used by Holo routine (better to spend cpu 
- `utilities/ls-brb-v1.ts` (711 lines) — also Utility, Builder: Turn Denial / LS_brb Version 1.0 (aka LoneStar's Black Rose Boogie) / Finished December 11 2006 / Used by Holo routine (better to spend cpu 
- `utilities/ls-shipmanifest.ts` (542 lines) — also Killer, Utility: =-------- -------=# / =--------------------------- LoneStar's Ship Manifest -------------------------------=# / =-------- -------=# / Incep 
- `utilities/oz-charge.ts` (390 lines) — also Utility, Colonizer: oz-charge / optional pickup / check if we can run it from here / This script must be run from the Command Prompt / *------------------------
- `utilities/pmenu.ts` (357 lines) — also Killer, Utility: 
- `utilities/rescue.ts` (91 lines) — also Utility, Builder: 

### Hunter (7)

- `combat-defense/man-alienhunt.ts` (78 lines) — also Killer, XO: Script to parse sector space and see if it is alien space / Written 11/29/05 by Maniac / Successfully used in subzero games / 12/10/05 added
- `intel-data/ls-cimhunter-v20.ts` (849 lines) — also Explorer, Miner: =-------- -------=# / =-------------------------- LoneStar's CIM Hunter -------------------------=# / =-------- -------=# / Incep Date : May
- `intel-data/ls-defiler-v1.ts` (320 lines) — also Miner, Intel Officer: =-------- -------=# / =-------------------------- LoneStar's defiler -----------------------------=# / =-------- -------=# / Incep Date : Ma
- `intel-data/supgcimhunter.ts` (160 lines) — also Explorer, Intel Officer: Script Name : SupGCimHunter / Author : SupG / Description : Attempts to hunt down traders by reporting over Subspace radio, / changes in por
- `intel-data/tucimhunter.ts` (40 lines) — also Explorer, Intel Officer: *Ignore port percentage changes?*
- `navigation-grid/ls-yourit-v360.ts` (1942 lines) — also Gridder, Miner: appear to have a perfect MAP, so let's not use the courseplot / *You have no fighters.* / *You have no targets.* / *You have no valid target
- `trading-cashing/oz-hunter2-0.ts` (361 lines) — also Trader, CEO: heh yeh baby / hunter in the house / charge clears nnf dead ends / lets check for dead ends here first / need to have them exported to file 

### Killer (43)

- `combat-defense/3-blasttolls.ts` (39 lines): BlastTolls / Auto-attack toll fighters when you come across them / by synack
- `combat-defense/attack.ts` (184 lines) — also XO, Hunter: *Current macro recorded is : / *Current macro is empty.* / *Current macro recorded is : / *Current macro is empty.* / *Current macro recorde
- `combat-defense/circle.ts` (49 lines): get the sector we're in / determine warps out of sector / *[ Warps : / move to each warp / drop current line
- `combat-defense/dedendkiller.ts` (164 lines) — also Gridder, Hunter: 
- `combat-defense/dny-adj-fig-hit-killa.ts` (90 lines) — also Miner, XO: Small attack script teaching example I just threw together. / It doesn't get your current fig count so if it's less than / max figs you'll f
- `combat-defense/dny-citkilla.ts` (582 lines) — also Builder, XO: Dnyarri's CitKilla - v1.1 release. / Thanks to Vid and Parrothead for the real-life testing. / Kills traders in your sector by lifting from 
- `combat-defense/dny-holokilla-v2.ts` (164 lines) — also Hunter, Miner: Dnyarri's "Holo killa" version 2. / Holoscans, goes adj and kills enemy before trying to retreat to safety. / A bit dangerous, but hey... so
- `combat-defense/dny-holokilla.ts` (118 lines) — also Hunter, Miner: Dnyarri's "Holo killa" ... Holoscans, goes adj and kills enemy before trying / to retreat to safety. A bit dangerous, but hey... so is life.
- `combat-defense/dny-killfig.ts` (58 lines) — also XO, Gridder: Dnyarri fig killer by Aaron Colman, aaron@ibasics.biz. / This script is released under the GPL on June 22th, 2005 / Go here for the license:
- `combat-defense/dny-quick-foton.ts` (410 lines) — also Miner, Builder: Dnyarri's quick pwarp foton. Uses sector parms and macros / the torp process. About as fast as you're going to get / while still catching er
- `combat-defense/dny-target.ts` (200 lines) — also Hunter, Trader: Dnyarri target script by Aaron Colman, aaron@ibasics.biz. / This script is released under the GPL on June 8th, 2005 / Go here for the licens
- `combat-defense/end-dp.ts` (58 lines) — also Gridder: Ender's Dock Photon v1.0 / Photon script that you can use while on dock.
- `combat-defense/end-erp.ts` (51 lines): Ender's Hit/Retreat/Photon V1.0 / Script will hit a preset sector, retreat off fig, and photon. / *What sector would you like to hit/photon?
- `combat-defense/end-re.ts` (57 lines) — also Gridder: Ender's Red Evac v1.0 / Will wait for a fig hit a sepcified number of hoops away, then order the reds to warp to a safe jp. / *How many hops
- `combat-defense/end-rer.ts` (35 lines) — also XO: Ender's Red Evac (Red) v1.1 / Waits for a custom message from a blue running Ender's Red Evac, then evacs to a safe jp. / *On what message w
- `combat-defense/ep-sin.ts` (81 lines): Sin.ts, v1.0, by ElderProphet / This script will determine the Sin(x), where x is a positve integer. / This script can be called as an inclu
- `combat-defense/ig.ts` (21 lines) — also Capper: Script Name : IGSupG.ts / Script Author : SupG / Date Completed/Updated : 01/22/02 / Start Prompt : none / Script Requirements : Your ship r
- `combat-defense/ls-invader.ts` (295 lines) — also Hunter: invader 1.00a / added: / single attack wave to landing macro, in order to wipe out remaining shields / option to abort cannon damage display
- `combat-defense/oz-cit-killa.ts` (140 lines) — also Miner, Builder: check if we can run it from here / **This script must be run from the Citadel Prompt / send "'OZ - Cit Killa - Powering Up!*" / send "szn* "
- `combat-defense/oz-flex-foton.ts` (783 lines) — also Miner, Builder: OZ pwarp anticipation photon - for those pesky chargers / see if we can run here... / **NEED TO BE AT CIT PROMPT!!** / OZ Fast Foton: Need t
- `combat-defense/oz-foton.ts` (783 lines) — also Miner, Builder: OZ pwarp anticipation photon - for those pesky chargers / see if we can run here... / **NEED TO BE AT CIT PROMPT!!** / OZ Fast Foton: Need t
- `combat-defense/oz-improved-foton.ts` (838 lines) — also Miner, Builder: OZ pwarp anticipation photon - for those pesky chargers / Improved by Rincrast, version 3.2, allows calling from Rinbot / see if we can run 
- `combat-defense/oz-pre-foton.ts` (449 lines) — also Builder, Gridder: OZ pwarp anticipation photon - for those pesky chargers / see if we can run here... / **NEED TO BE AT CIT PROMPT!!** / *--------------------
- `combat-defense/oz-sd-attack.ts` (436 lines) — also Miner, Gridder: sd attack for twx 2.0 / check if we can run it from here / This script must be run from the Command Prompt / **Must Start at StarDock!!** / 
- `combat-defense/ph-menu.ts` (184 lines) — also Hunter: Parrots Menu fun / text file containing masks / any name will do or store in array and call with subroutine / example of text file below / s
- `combat-defense/protect-ts-backup.ts` (323 lines) — also Miner, Gridder: Exiled TWX Script: Homesector Fedspace Protection Script! -;) 0.06 / Author : Pinky / Description : / Warnings : Must Have Homesector with f
- `combat-defense/protect.ts` (605 lines) — also Miner, Capper: Exiled TWX Script: Homesector Fedspace Protection Script! -;) 0.95 / Author : Pinky / Description : / Warnings : Must Have Homesector with f
- `combat-defense/rin-taliation.ts` (212 lines) — also XO, Hunter: Rin-taliation script for attacking people who might catch / you while you are afk. It is great in unlim games / if you are cashing afk, espe
- `combat-defense/ryder-gpm.ts` (1531 lines) — also Miner, CEO: lsd [1-atomics] [2-beacons] [3-corbo] [4-cloaks] [5-probes] <6-pscan> [7-limps] [8-mines] / [9-photons] <10-lrscan> [11-disr] [12-torps] <13
- `combat-defense/smack.ts` (46 lines) — also Gridder: Exiled TWX Script: Exiled Smack Script Booby Trap Script / Author : Pinky / Description : Photon Attacks Protected Sectors (must be modified
- `combat-defense/supgambushphoton.ts` (391 lines) — also Gridder, Miner: Script Name : SupGAmbushPhoton / Author : SupG / Description : Surrounds current sector (if chosen), and waits for someone to / hit a fighte
- `combat-defense/supgbwarpphoton.ts` (91 lines) — also Builder, Gridder: TWX SupG Script : SupGBWarpPhoton / Author : SupG / Description : Simple script that uses the planetary transporter / to warp you to a secto
- `combat-defense/supgkillfigs.ts` (52 lines) — also Hunter: Script Name : SupGKillFigs.ts / Author : SupG / Description : Warps you from one spot to another killing figs as it goes / Safer and simpler
- `combat-defense/supgphoton.ts` (83 lines) — also Miner, Builder: SupGPhoton Ver 1.0 / by SupG / Run from Citadel or Command prompt / simple FAST photon script / this photon script should be faster than tho
- `combat-defense/supgpwarpphoton.ts` (76 lines) — also Builder, Gridder: TWX SupG Script : SupGPwarpPhoton.ts / Author : SupG / Description : Uses the Level 4+ planet to drop in on an adjacent fighter / being stru
- `combat-defense/tt-0-0-2-dock-kill.ts` (1053 lines) — also Capper, XO: Dock Lock and Kill / version 3.0 / **Dock Killah v3.0 By Traitor!** / ***Remember to turn / ANSI_12 / **Must start at Command Prompt.*Haltin
- `combat-defense/tt-0-0-lurk-offline-photoner.ts` (121 lines) — also Miner, Builder: Script Name : The Cabal's Offline Loading Adjacent Photon from Planet Script (OLAP) / Author : Traitor <traitor@tw-cabal.com> / Description 
- `combat-defense/tt-cit-killah.ts` (137 lines) — also Miner, Builder: _T_cit_killah.ts / Script Name : Traitor's Cit Killah / Author : Traitor <traitor@tw-cabal.com> / Description : A faster, better version of 
- `combat-defense/tt-dock-killah-3.ts` (1060 lines) — also Capper, XO: Dock Lock and Kill / By Traitor / ** / Traitor's / ***Remember to turn / ANSI_12 / **Must start at Command Prompt.*Halting script!** / added
- `planet-citadel/smack2.ts` (108 lines) — also Builder, Capper: Exiled TWX Script: Exiled Smack Script Booby Trap Script / Author : Pinky / Description : Photon Attacks Protected Sectors (must be modified
- `planet-citadel/smack3.ts` (79 lines) — also Builder, Gridder: Exiled TWX Script: Exiled Smack Script Booby Trap Script / Author : Pinky / Description : Photon Attacks Protected Sectors (must be modified
- `utilities/end-rt.ts` (96 lines) — also Utility, Capper: Ender's Retaliation v1.0 / Will stop all scripts, and perfrom prespecified actions. / Specifiy what action you would like to perform upon so
- `utilities/ls-load-v30.ts` (358 lines) — also Gridder, Utility: & ANSI_14 / & ANSI_15 & / & ANSI_14 / & ANSI_15 & / / Input Scripts in this Format:** / / scripts/path/Filename.ts

### Capper (5)

- `combat-defense/capture.ts` (118 lines) — also Killer, Hunter: Exiled TWX Script: Exiled Capture Script Rev. 01 / Author : Pinky / Description : / Warnings : / Other : / show script banner / ANSI_3 / ANS
- `combat-defense/scapture.ts` (181 lines) — also Killer, Hunter: Exiled TWX Script: Exiled Surround Capture Script Rev. 03 / Author : Pinky / Description : / Warnings : Some Ships May Over Power Other Ship
- `combat-defense/shipcapsupg--pink-scripts3.ts` (267 lines) — also Killer, Builder: Script Name : SupGShipCap / Author : SupG / Description : Calculates appropriate amount of figs to shoot at an enemy ship / to capture it, s
- `combat-defense/shipcapsupg--twx-supg.ts` (183 lines) — also Killer, Builder: Script Name : SupGShipCap / Author : SupG / Description : Calculates appropriate amount of figs to shoot at an enemy ship / to capture it, s
- `combat-defense/supgshipcap.ts` (258 lines) — also Killer, Hunter: Script Name : SupGShipCap / Author : SupG / Description : Calculates appropriate amount of figs to shoot at an enemy ship / to capture it, s

### Utility (32)

- `login-session/1-keepalive.ts` (17 lines) — also Explorer: TWX Script Pack 1: Keepalive script / Author : Xide / Description : A VERY simple script which sends a "#" every 60 / seconds to keep the co
- `login-session/dny-invisible-keepalive.ts` (52 lines) — also XO, Hunter: Dnyarri's (semi) invisible keepalive 2.0 / Modeled after EP's which is modeled after Rev's / use of char 27 for keepalive. / Pretty quiet, d
- `utilities/1-multipart-xf8ff-2-worst-dump.ts` (132 lines) — also CEO, Builder: parm1 is dump type parm2 is cycle length / **NEED TO BE AT CIT PROMPT!!** / send "cn7qq" / haggle it!
- `utilities/2-ping.ts` (209 lines) — also Pirate, Hunter: check location / This script must be run from the command menu / get defaults / create setup menu / open config menu / repeat getTarget for 
- `utilities/2-sentinel--pink-scripts2.ts` (274 lines) — also Explorer, Builder: get defaults / jump to inactivity mode / No connection detected - jumping to inactivity mode with last used settings
- `utilities/2-sentinel--pink-scripts3.ts` (274 lines) — also Explorer, Builder: get defaults / jump to inactivity mode / No connection detected - jumping to inactivity mode with default settings
- `utilities/amtrak.ts` (131 lines) — also Builder: *Not enough class 0s to run script, I have : / *Would you like to enter the remaining class 0s? / Invalid sector number.. / Invalid sector n
- `utilities/clear.ts` (164 lines): CFCOURSE
- `utilities/dedendtrapper.ts` (172 lines) — also Builder, Gridder: 
- `utilities/dny-dock-kit.ts` (1195 lines) — also Miner, XO: Dnyarri's dock kit active - Hit the underscore key, _, to load at dock. / Cannot run here! - Must be at one of the StarDock prompts. / -=( /
- `utilities/dny-fed-echo.ts` (21 lines) — also Hunter: More scripts and info at http://www.navhaz.com / **Dnyarri's FedEcho active.
- `utilities/ep-ansi.ts` (84 lines): ANSI COLOR STUFF / * TWXPROXY'S BUILT IN CODES / * ANSI_1* / ANSI_2* / ANSI_3* / ANSI_4* / ANSI_5* / ANSI_6* / ANSI_7* / ANSI_8* / ANSI_9* /
- `utilities/ep-cinemaviewer.ts` (95 lines) — also Hunter: Script Info: / CinemaViewer.ts, v1.0, by +ElderProphet+ / June, 2006 / Contact Info: / ElderProphet@comcast.net / http://jroller.com/page/El
- `utilities/ep-displayansiline.ts` (139 lines) — also Capper: ----===={ Script Info & Signature }====----# / *+EP+ ASCII Code Parser / *Created: March 2005 / *Last Updated: Oct 2006 / *ElderProphet@comc
- `utilities/ep-findsin.ts` (13 lines): Example use of the Sin include, by ElderProphet / This script just demonstrates how to setup and call an include. / You need to know what to
- `utilities/hello.ts` (1 lines): **************************************
- `utilities/kaus-borg-gpmakerpub.ts` (462 lines) — also XO, Hunter: GPMaker V.40 By Kaus / Do what you want with it just give the original maker credit (I.E. Me Kaus) / -----------------------Check Prompt----
- `utilities/ls-traffic.ts` (373 lines) — also Explorer, Gridder: &$TAGLINE& / &ANSI_14&$TRAFFIC_FILE& / &$TAGLINE& / Echo "*" & $TAGLINE & ANSI_14 & " LoneStar's Traffic Analyzer" / & $TAGLINE & ANSI_1& / 
- `utilities/ls-who-002.ts` (63 lines) — also Hunter: &ANSI_2& / &ANSI_7& / &ANSI_2& / &ANSI_7&
- `utilities/misc-reader.ts` (21 lines): * FILE : / Does Not Exist!* / ANSI_3 / ANSI_11
- `utilities/oz-delay-macro.ts` (120 lines): oz delay macro / u set the macro and the delay and thats is :D / check if we can run it from here / This script must be run from the Command
- `utilities/ph-filereader.ts` (113 lines) — also Hunter: Parrots Menu fun / text file containing masks / set key codes here / & #27 & / & $ansistuff & $ansistuff & $ansistuff & $ansistuff & $pompou
- `utilities/phx-afk.ts` (46 lines) — also Hunter: AFK 1.2 / ** .\\ //. / * . \ \ / /. / * .\ ,\ //_ /,.- / * -. \ <^// . / * ` - `-' \ - / * '. /.\` / * - .- / * :`//.' / * /( / * ((( / ANSI
- `utilities/phx-macroloop.ts` (292 lines) — also Explorer, XO: -read macro file if it exists and set up variables--------------------------- / -p][x logo--------------------------------------------------
- `utilities/plot.ts` (81 lines): Test Plot Read / **PATH:
- `utilities/pro-ping.ts` (269 lines) — also CEO, Builder: proPing.ts by Promethius / Released: January 2007 / *Save to file? y/n / *5 seconds to run default, no file* / getConsoleInput $file singlek
- `utilities/refill.ts` (93 lines) — also Hunter: $refillnum / out of figs
- `utilities/twowaytorp.ts` (216 lines) — also Builder, XO: 
- `utilities/vid-clrmess.ts` (30 lines) — also Builder, Hunter: **Must start at Citadel or Command Prompt to work** / YOU are @ the / Prompt! *
- `utilities/vid-cr-check.ts` (168 lines) — also Builder, XO: * -= / =-** / ANSI_11 / ansi_10 / ansi_11 / ansi_10 / *No File to WORK With / ** There are / Lines in the FILE / * There are / sector(s) in 
- `utilities/vid-startup.ts` (115 lines) — also XO, Hunter: Vid Kid/CareTaker / get current game settings / Set current game settings to new ones - and apply changes / makes TransWarp drive always ava
- `utilities/vid-timecheck.ts` (38 lines) — also Builder, XO: Vid Kid/CareTaker Timed Game Sub-Space Time Checker

### Library (139)

- `trading-cashing/include/bot.ts` (1174 lines): *Bot timed out, unfreezing..*
- `trading-cashing/include/cache--unencrypted-pink-scripts-scripts2-include.ts` (173 lines): 
- `trading-cashing/include/cache--unencrypted-pink-scripts-scripts3-include.ts` (51 lines): 
- `trading-cashing/include/checkcim--unencrypted-pink-scripts-scripts2-include.ts` (116 lines): 
- `trading-cashing/include/checkcim--unencrypted-pink-scripts-scripts3-include.ts` (112 lines): 
- `trading-cashing/include/checkclv--unencrypted-pink-scripts-scripts2-include.ts` (230 lines): 
- `trading-cashing/include/checkclv--unencrypted-pink-scripts-scripts3-include.ts` (230 lines): 
- `trading-cashing/include/checkonline.ts` (108 lines): 
- `trading-cashing/include/cimhunt-inc.ts` (136 lines): 
- `trading-cashing/include/clv-inc.ts` (108 lines): 
- `trading-cashing/include/colonise--twx30-scripts-include.ts` (334 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/colonise--unencrypted-pink-scripts-scripts2-include.ts` (259 lines): 
- `trading-cashing/include/combat.ts` (1190 lines): COMBAT.TS -- Combat related functions and subroutines. / Exposed routines: / :combat~fastattack - The routine that will calculate and send a
- `trading-cashing/include/connectivity.ts` (589 lines): *-= Time: / Fig Grid: / &ansi_15& / &ansi_3&
- `trading-cashing/include/corp-inc.ts` (563 lines): 
- `trading-cashing/include/db-inc.ts` (944 lines): 
- `trading-cashing/include/evil--unencrypted-pink-scripts-scripts2-include.ts` (176 lines): 
- `trading-cashing/include/evil--unencrypted-pink-scripts-scripts3-include.ts` (177 lines): 
- `trading-cashing/include/fighters.ts` (106 lines): Deploy fighters to sector. Uses the following variables which can be set: / $fighters~personal Make fighters personal (TRUE/FALSE; default=c
- `trading-cashing/include/findproduct--twx30-scripts-include.ts` (133 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/findproduct--twx30-scripts-mombot-include.ts` (88 lines): 
- `trading-cashing/include/findproduct--unencrypted-pink-scripts-scripts2-include.ts` (89 lines): 
- `trading-cashing/include/game.ts` (629 lines): 
- `trading-cashing/include/gameinfo-inc.ts` (222 lines): =-=-=-= Change CN Settings =-=-=-=-
- `trading-cashing/include/gameprefs--twx30-scripts-include.ts` (208 lines): 
- `trading-cashing/include/gameprefs--twx30-scripts-mombot-include.ts` (154 lines): 
- `trading-cashing/include/gameprefs--unencrypted-pink-scripts-scripts2-include.ts` (156 lines): 
- `trading-cashing/include/gameprefs.ts` (141 lines): 
- `trading-cashing/include/gather--twx30-scripts-include.ts` (146 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/gather--unencrypted-pink-scripts-scripts2-include.ts` (90 lines): 
- `trading-cashing/include/getattack.ts` (14 lines): 
- `trading-cashing/include/gettarget.ts` (55 lines): 
- `trading-cashing/include/grid--twx30-scripts-mombot-include.ts` (526 lines): 
- `trading-cashing/include/haggle--twx30-scripts-include.ts` (47 lines): 
- `trading-cashing/include/haggle--twx30-scripts-mombot-include.ts` (276 lines): If defined, $haggle~buyprod will limit the routine to buying one of: Fuel, Organics, or Equipment. / If not defined, the routine will attemp
- `trading-cashing/include/haggle-inc.ts` (68 lines): =-=-=-= Haggle =-=-==-=-=-=-=-=-=-= / \/\ Variable Definitions /\/\ / $ni - Boolean value for trading / 1 - Port did not accept your offer /
- `trading-cashing/include/haggle.ts` (234 lines): 
- `trading-cashing/include/header--twx30-scripts-include.ts` (44 lines): ANSI_15 / Version 2.00** / For script information please refer to the*Pack2 Documentation. Remember that you can*always use the help option 
- `trading-cashing/include/header.ts` (20 lines): ANSI_15 / Version 2.00** / For script information please refer to the*Pack2 Documentation. Remember that you can*always use the help option 
- `trading-cashing/include/help.ts` (161 lines): 
- `trading-cashing/include/internal-commands.ts` (620 lines): ansi_15 / ansi_14
- `trading-cashing/include/invader.ts` (223 lines): 
- `trading-cashing/include/land.ts` (26 lines): 
- `trading-cashing/include/loadvars.ts` (86 lines): 
- `trading-cashing/include/makeplanet.ts` (186 lines): 
- `trading-cashing/include/map.ts` (774 lines): GETSTARDOCK routine by Shadow / ansi_4 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #196 #
- `trading-cashing/include/masscolonise--twx30-scripts-include.ts` (152 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/masscolonise--unencrypted-pink-scripts-scripts2-include.ts` (105 lines): 
- `trading-cashing/include/masscolonise--unencrypted-pink-scripts-scripts3-include.ts` (106 lines): 
- `trading-cashing/include/massupgrade--twx30-scripts-include.ts` (125 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/massupgrade--unencrypted-pink-scripts-scripts2-include.ts` (77 lines): 
- `trading-cashing/include/massupgrade--unencrypted-pink-scripts-scripts3-include.ts` (78 lines): 
- `trading-cashing/include/menus.ts` (2428 lines): 
- `trading-cashing/include/merchant.ts` (1301 lines): selloff first to all the high value ports / go to the rest of the good ports in order of proximity / found good port / That wasn't it, so le
- `trading-cashing/include/mines.ts` (1029 lines): ============================== END MINES (ARMID AND LIMP) SUB ==============================
- `trading-cashing/include/move--twx30-scripts-include.ts` (378 lines): 
- `trading-cashing/include/move--twx30-scripts-mombot-include.ts` (653 lines): MOVE.TS -- Movement related functions and subroutines. / Exposed routines: / :move~move - Automated adjacent movement. / :move~moveintosecto
- `trading-cashing/include/move.ts` (279 lines): 
- `trading-cashing/include/moveai-inc.ts` (386 lines): gosub :nearfig_inc~fig_List / **Done / * Cannot get to target sector, moving on / * Cannot get to target sector, moving on
- `trading-cashing/include/moveproduct--twx30-scripts-include.ts` (414 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/moveproduct--unencrypted-pink-scripts-scripts2-include.ts` (342 lines): 
- `trading-cashing/include/nearfig--twx30-scripts-include.ts` (142 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/nearfig--unencrypted-pink-scripts-scripts2-include.ts` (95 lines): 
- `trading-cashing/include/nearfig--unencrypted-pink-scripts-scripts3-include.ts` (36 lines): 
- `trading-cashing/include/nearfig-inc.ts` (403 lines): =-=-=-=-=-=--= Near Fig =-=-=-=-=-=-=-=-=-=-=-= / Input Variables: / <Required> / $nearfig~origsec - Sector to find closest fig/port to / <O
- `trading-cashing/include/nearfig-incnew.ts` (269 lines): =-=-=-=-=-=--= Near Fig =-=-=-=-=-=-=-=-=-=-=-= / Input Variables: / <Required> / $nearfig~origsec - Sector to find closest fig/port to / <O
- `trading-cashing/include/parseansi-inc.ts` (59 lines): =-=-=-=-=-=-=- Parse ANSI =-=-=-=-=-=-= / only works with basic ansi, animation will not show correctly / \/\ Variable Definitions /\/\ / $d
- `trading-cashing/include/phaggle-inc.ts` (918 lines): Could not obtain port information, unable to use Advanced Planet Trading.
- `trading-cashing/include/planet-inc.ts` (263 lines): 
- `trading-cashing/include/planet.ts` (1897 lines): Creates the following array: / $planetcount = number of planets / $planets[1] = id of planet 1 / $planets[1][1] = level of planet 1 / $plane
- `trading-cashing/include/planetcheck--twx30-scripts-include.ts` (153 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/planetcheck--unencrypted-pink-scripts-scripts2-include.ts` (115 lines): 
- `trading-cashing/include/planethaggle.ts` (2003 lines): 
- `trading-cashing/include/planetinfo--twx30-scripts-include.ts` (238 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/planetinfo--unencrypted-pink-scripts-scripts2-include.ts` (174 lines): 
- `trading-cashing/include/planetinfo.ts` (167 lines): 
- `trading-cashing/include/planetloop--twx30-scripts-include.ts` (149 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/planetloop--unencrypted-pink-scripts-scripts2-include.ts` (112 lines): 
- `trading-cashing/include/planetnames.ts` (1006 lines): 
- `trading-cashing/include/planetupgrade--twx30-scripts-include.ts` (201 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/planetupgrade--unencrypted-pink-scripts-scripts2-include.ts` (153 lines): 
- `trading-cashing/include/player--twx30-include.ts` (1020 lines): 
- `trading-cashing/include/player--twx30-scripts-mombot-include.ts` (1222 lines): PLAYER.TS -- Routines related to the player, such as getting player info / Routines: / :player~quikstats - Gets the player's current stats b
- `trading-cashing/include/playerinfo--twx30-scripts-include.ts` (167 lines): 
- `trading-cashing/include/playerinfo.ts` (111 lines): 
- `trading-cashing/include/port-inc.ts` (53 lines): =-=-=-=-=- Class =-=-==-==-=-=-=-= / \/\ Variable Definitions /\/\ / $classchk - Numerical class of port / $class - Alpha class of port / \/
- `trading-cashing/include/port.ts` (656 lines): 
- `trading-cashing/include/portcheck--twx30-scripts-include.ts` (270 lines): 
- `trading-cashing/include/portcheck.ts` (212 lines): 
- `trading-cashing/include/ppt--twx30-scripts-include.ts` (412 lines): 
- `trading-cashing/include/ppt--unencrypted-pink-scripts-scripts2-include.ts` (353 lines): 
- `trading-cashing/include/ppt-inc.ts` (340 lines): =-=-=-= Haggle =-=-==-=-=-=-=-=-=-= / \/\ Variable Definitions /\/\ / $ni - Boolean value for trading / 1 - Port did not accept your offer /
- `trading-cashing/include/ppt.ts` (337 lines): 
- `trading-cashing/include/probe.ts` (251 lines): 
- `trading-cashing/include/promptcheck-inc.ts` (7 lines): 
- `trading-cashing/include/refurb--twx30-scripts-include.ts` (218 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/refurb--unencrypted-pink-scripts-scripts2-include.ts` (170 lines): **Value must be a number* / **Bad sector number*
- `trading-cashing/include/rob.ts` (65 lines): 
- `trading-cashing/include/sdf--unencrypted-pink-scripts-scripts2-include.ts` (115 lines): 
- `trading-cashing/include/sdf--unencrypted-pink-scripts-scripts3-include.ts` (108 lines): 
- `trading-cashing/include/sdt--unencrypted-pink-scripts-scripts2-include.ts` (82 lines): 
- `trading-cashing/include/sdt--unencrypted-pink-scripts-scripts3-include.ts` (75 lines): 
- `trading-cashing/include/search.ts` (536 lines): 
- `trading-cashing/include/sector.ts` (710 lines): SECTOR.TS -- Gets data about the current sector and adjacent sectors, including traders, fake traders, empty ships, and beacons. / External 
- `trading-cashing/include/seekproduct.ts` (61 lines): 
- `trading-cashing/include/sellsteal--twx30-scripts-include.ts` (208 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/sellsteal--unencrypted-pink-scripts-scripts2-include.ts` (148 lines): 
- `trading-cashing/include/ship-inc.ts` (462 lines): =-=-=-=-=-Express=-=-=-=-=-=
- `trading-cashing/include/ship.ts` (513 lines): 
- `trading-cashing/include/shipinfo-inc.ts` (263 lines): get ship specifications
- `trading-cashing/include/signature-inc.ts` (76 lines): ansi_5 / ansi_6 / ANSI_5 / ansi_6 / ansi_5 / ansi_6 / ANSI_5 / ansi_6 / ansi_5 / ansi_6 / ANSI_5 / ansi_6 / ansi_5 / ansi_6 / ANSI_5 / ansi_
- `trading-cashing/include/ssf--unencrypted-pink-scripts-scripts2-include.ts` (116 lines): 
- `trading-cashing/include/ssf--unencrypted-pink-scripts-scripts3-include.ts` (109 lines): 
- `trading-cashing/include/ssm--twx30-scripts-include.ts` (172 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/ssm--unencrypted-pink-scripts-scripts2-include.ts` (130 lines): **Value must be a number* / **Bad percentage*
- `trading-cashing/include/ssm--unencrypted-pink-scripts-scripts3-include.ts` (123 lines): **Value must be a number* / **Bad percentage*
- `trading-cashing/include/ssm-inc.ts` (271 lines): =-=-=-=-=-=-= SSM =-=-=-=-=-=-=-=-=-=-=- / *Not enough experience* / \/\ Variable Definitions /\/\ / $sec - Current sector / $port1 - Port n
- `trading-cashing/include/sst--twx30-scripts-include.ts` (117 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/sst--unencrypted-pink-scripts-scripts2-include.ts` (77 lines): 
- `trading-cashing/include/sst--unencrypted-pink-scripts-scripts3-include.ts` (70 lines): 
- `trading-cashing/include/stardock-inc.ts` (52 lines): 
- `trading-cashing/include/stealdump.ts` (242 lines): 
- `trading-cashing/include/stripcorp.ts` (22 lines): 
- `trading-cashing/include/striprank.ts` (224 lines): 
- `trading-cashing/include/supgbot-inc.ts` (30 lines): 
- `trading-cashing/include/switchboard--twx30-include.ts` (210 lines): 
- `trading-cashing/include/switchboard--twx30-scripts-mombot-include.ts` (213 lines): 
- `trading-cashing/include/testsector.ts` (606 lines): 
- `trading-cashing/include/trim-inc.ts` (18 lines): 
- `trading-cashing/include/update.ts` (455 lines): ============================= REFRESH FIGHTER SUBROUTINE =======================================
- `trading-cashing/include/user-interface.ts` (1271 lines): &ansi_14& / &ansi_15&
- `trading-cashing/include/warp--twx30-scripts-include.ts` (403 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/warp--unencrypted-pink-scripts-scripts2-include.ts` (277 lines): 
- `trading-cashing/include/worldssm--twx30-scripts-include.ts` (159 lines): Copyright (C) 2005 Remco Mulder / This program is free software; you can redistribute it and/or modify / it under the terms of the GNU Gener
- `trading-cashing/include/worldssm--unencrypted-pink-scripts-scripts2-include.ts` (114 lines): 
- `trading-cashing/include/worldtrade--twx30-scripts-include.ts` (93 lines): 
- `trading-cashing/include/worldtrade--unencrypted-pink-scripts-scripts2-include.ts` (63 lines): 
- `trading-cashing/include/worldtrade.ts` (64 lines): 
- `trading-cashing/include/xenter.ts` (56 lines): 
