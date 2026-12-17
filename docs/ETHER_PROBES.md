# Ether probes

Status 2026-12-07: all five steps are built. Sections marked **Confirmed** come from a live capture.

## What the game does (Confirmed 2026-12-06, member 04 at StarDock sector 23005)

- Hardware Emporium `E`: "We sell them for 6,000 credits each." then "How many Probes do you want (Max 25) [0] ?".
- Command prompt `E`: "SubSpace Ether Probe loaded in launch tube, 3 remaining." then
  "Please enter a destination for this probe :".
- Report, one block per sector flown: "Probe entering sector : N", then the usual sector display (Sector, Ports, Planets,
  Fighters, ships present), ending with "Probe Self Destructs" at the destination.
- The fighters line carries the count, the owner and the mode: `Fighters: 1 (belong to your Corp) [Toll]`. That count
  is what an attack or a strike needs before it commits a ship.
- **Not yet seen:** a route of several sectors, a probe stopped by fighters or mines, and what a probe with no destination
  path prints. The no-probe refusal is confirmed (2026-12-07): "You do not have any Ether Probes." The parser handles guesses for them, and every such flight is logged whole to the developer feedback file
  (`ether-probe-flight`) so the real text can replace the guess.

## Built

1. **Capture** (`AutonomousTestWorker.EtherProbe.cs`, `TryCaptureEtherProbeAsync`): one live buy and launch, guarded by the
   marker file `%LOCALAPPDATA%\LLMSurvivingProxyAgent\feedback\ether-probe-captured.flag`.
2. **Tool**: `MtcGameCommandSender.LaunchEtherProbeAsync` flies the probe and returns the lines;
   `EtherProbeParser` (Core) turns them into an `EtherProbeReport` of `ProbedSector`s (port, fighters, owner, mode, mines,
   planets, ships). `ProbeSectorAsync` in the worker launches, parses, stores each sector in `_team.ProbeIntel` and posts
   bus kind `probe` (`sector,portClass,portType,fighters,owner,mode,mines;...`), which every member reads into the same
   store. `FreshProbeIntel(sector)` returns a finding no older than an hour.

4. **Vet targets before committing** (`ProbeVetting`, Core; hook in `TryCallGridStrikeAsync`): before a grid strike's
   TransWarp jump the capture pilot probes the hit sector. The probe's reading of the alien's own fighters replaces the
   grid estimate (`CorpStrike.Plan` decides with it), and the strike is skipped when the alien is gone, the sector holds
   more than 1,000 hostile deployed fighters or 50 or more mines, the probe is destroyed on the way, or the plan no longer
   fits. With no probe aboard the strike goes on the older figure as before. The pilot buys ten probes at StarDock when it
   knows it holds two or fewer (`TryRestockEtherProbesAsync`). The tunable `probe.vet_targets` (1 on, 0 off) lets the
   strategist switch it off. Probes aboard come from the game's own "N remaining" line.
   Scan strikes (an alien next door on the holo scan) are not probed: the holo already shows its fighters.

3. **Scout unexplored sectors** (`TryScoutUnexploredAsync`): a member that knows it holds more than `probe.keep_for_vetting`
   (3) probes, while it holds on duty or sits at StarDock, probes up to `probe.scout_batch` (3) exits of its sector that
   are not explored and not probed in the last hour, every `probe.scout_interval_minutes` (15). Findings go to the bus
   (`probe`) and the activity log. Switch: `probe.scout`. Only the capture pilot buys probes, so scouting spends its surplus.
   Not yet done: feeding found ports into trade routes and the sell-off.

5. **Strategist control**: scouting is now the work rule `ScoutWithProbes` (group `scout`, last in the default order), so the
   strategist's rule levels and priority theme can raise, lower or hold it like any work rule. The probe budget is
   tunable: `probe.restock_below` (2), `probe.restock_count` (10, at most 25, passed to the Emporium's quantity prompt),
   `probe.restock_min_credits` (80,000), plus `probe.keep_for_vetting`, `probe.scout_batch`, `probe.scout_interval_minutes`
   and the switches `probe.vet_targets` and `probe.scout`.

## Still open

- Feed scouted ports into trade routes and the sell-off.
- Confirm a multi-sector route and a destroyed probe from `ether-probe-flight` feedback entries.
