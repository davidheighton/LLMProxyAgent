# LLM information and direction gap analysis (2026-12-06)

Scope: what the pilot (`OllamaAutonomousTestActionProvider`, qwen3:1.7b per the corp's pilot setting) and the CEO
strategist (`OllamaCorpStrategyProvider`, the larger model) are told, what the worker already knows, and which
directions the models can give that the worker will carry out.

## Summary

1. The pilot is told to choose `None` when it has no active objective. Every outfitting purchase, the TransWarp fit
   included, is a rule routine, so the model is never asked to want one.
2. The only drive fact the model sees is that a TransWarp hull "can TransWarp to any sector". Nothing says whether the
   drive is fitted, what it costs, or whether the member can pay. The prompt then forbids warp routes whenever the facts
   say the hull can TransWarp. On a hull without a drive that is the wrong instruction; the game answers "NoDrive".
3. The treasury, the CEO's strategy (priority and the three knobs), the member's duties, the CEO's current ship order,
   the corp's lessons, the teammates' positions and the threat ledger never reach the pilot. The strategist sees the
   treasury, members, threats, events and lessons, but not per-ship outfitting state.
4. The model has no outfitting vocabulary. The pilot's actions are movement, trade, refurb buys (holds, fighters,
   shields), script input and World Trade. The strategist sets three knobs, a priority and role advice. Nothing either
   model can say reaches the drive, scanner, probe or mine purchases.

Recent refusals in the logs (2026-12-05 and 12-06) that no fact covers: `NotEnoughFuel` 58, `NoLocatorBeam` 14,
`Refused` 8, `NoDrive` 5. The first and last are the drive and fuel state the models cannot see.

## What the pilot receives today

From `OllamaAutonomousTestActionProvider` (the context object) and `AutonomousTestActionContext`:

- Live game state: presence, authentication, synchronization, current prompt, script input prompt, integrated game
  client (sector records, scripts), synchronized snapshot (credits, holds, fighters, shields, scanner flags, ship type),
  twelve recent server lines (capped at a short length to fit a small model).
- Corp: `TeamId`, `CorpRole` (the role's name only).
- `ShipFacts`: hull, holds against the hull maximum, fighters and shields against the maximum, Holo and Density
  scanner state, TransWarp (a hull-can-warp statement only), federal commission, StarDock sector.
- Objective and routes: `ActiveObjective`, `StarDockSector`, `TravelDestinations`, `ActiveTravel`,
  `AvailableAdjacentSectors`, `AdjacentSectorKnowledge`.
- Trade and World Trade: `PortTradeOpportunity`, attempted flags, `WorldTradeModeRunning`, `WorldTradeStopReady`,
  `WorldTradeAllowed`, `PreferredTradeProduct`.
- Refurb and Dock Shopper: refurb class, menu stage and quote, StarDock shopper state, scanner target and shortfall.
- Learning: `RelevantKnowledge` (playbook), `LearnedOutcomes` (per-action records for this agent), `Home` candidate,
  `RecentReactiveSignals`, `SituationTags`, `ExplorationRequired`, `CurrentSectorIsFederationSpace`.

## What the pilot does not receive

| Gap | What the worker knows | Pilot sees | Why it matters |
|---|---|---|---|
| Drive fitted or not | `_transWarpOwned` from the quick stats ("TWarp 2" / "TWarp No") | Only "can TransWarp" | A drive-less ship is told to avoid warp routes; NoDrive refusals follow |
| Drive price and funding | 130,000 constant; treasury balance (`_lastTreasuryBalance`); reserve | Nothing | The model cannot weigh a purchase against the treasury |
| Fuel aboard for TransWarp | Fuel is read in the game; the worker logs `NotEnoughFuel` | Nothing | 58 refusals; a warp escape that cannot happen |
| Treasury balance and reserve | `_lastTreasuryBalance`, `Strategy.TreasuryReserve` | Nothing | The pilot cannot see the funds a CEO or Defender can draw |
| CEO priority and knobs | `_team.StrategyPriority`, `_team.Strategy` (hunt share, colonizing, reserve) | Nothing | A pilot cannot tell an economy hour from a defense hour |
| Member duties | `_team.Duties`, `CorpDuties` | Only the role name | The pilot does not know what its role is for |
| CEO's current order | `MyShipOrder`, `ShipOrderPending` | Nothing | An ordered hull or drive waits silently |
| Corp lessons | `_team.Lessons` (last 10 to the strategist) | Nothing | Lessons learned never guide a move |
| Teammates | `TeamMembers`, `_team.ShipTypes`, `_team.ShipFighters` | Not in the context | No escort, strike or rescue coordination |
| Parked and captured hulls | `_team.ParkedHulls`, `_shipUpgrade` stage | Nothing | A spare hull at home is invisible to the member that could fly it |
| Hunt value and capture targets | `CorpHuntValue.Assess`, `HuntBudget` | Nothing | The pilot cannot choose a worthwhile target |
| Threat ledger and avoid sectors | `_team.Threats`, `AvoidLedger`, `AvoidSectors` | Reactive signals only | Known danger ahead is not in the decision |
| Refusal history per action | Log lines (NoDrive, NotEnoughFuel, NoLocatorBeam) | `LearnedOutcomes` (partial) | The same refused action is retried |
| Cooldowns | `_transWarpBlockedUntil`, `_holoBlockedUntil`, `_nextDriveTripAt` | Nothing | A proposed purchase may be blocked, so the model's choice is ignored |
| Planet scanner and psychic probe | Not read at all (no snapshot field) | Nothing | Cannot be used or bought correctly |
| Cloak, beacons, ether probes, limpets, space mines, mine disruptors | Not read; purchase keys confirmed on the live menu (2026-12-06) | Nothing | Cannot be used for logouts, warnings, scouting or mines |

## What the strategist receives today

The digest carries: the treasury and its change, the home sector, each member's role, duties, ship type, fighters,
credits, experience, sector and active goal, the threats of the last hour, the recent events, the lessons (last 10),
the settings in force and the duties not yet available.

Missing from it: per-member outfitting state (drive, scanners, probes, mines), per-member funding shortfalls, refusal
counts by reason, stall counts from the watchdog, pending CEO orders, and the hunt budget's spend.

## What the models are allowed to direct

Pilot (`AutonomousTestAction`): None, RequestShipInformation, MoveToAdjacentSector, TradeAtCurrentPort, the Dock
Shopper actions, RespondToScriptInputPrompt, StartWorldTradeMode, StopWorldTradeMode, InspectRefurbMenu, BuyCargoHolds,
BuyFighters, BuyShields, CloseRefurbMenu, TravelToSector. No drive, scanner (other than Holo through Dock Shopper),
probe, beacon, cloak, mine or disruptor action. The prompt says to choose None without an objective.

Strategist: priority (economy, defense, expansion, capture, colonize), three knobs (hunt budget share, colonizing,
treasury reserve), lessons, a corp message and role advice (ops, earner, colonizer, defender, capturer). No outfit
priority, no drive directive, no treasury draw, no fleet order.

## Ranked fixes

**Priority 1: facts and rule (small, immediate).** Add to `BuildShipFacts`:
- "TransWarp drive: fitted" / "not fitted" / "unknown" (from the quick stats), and its price (130,000).
- "Fuel aboard for TransWarp: N" (from the game, or "unknown").
- "Treasury: N; reserve: M; this member can fund the drive: yes / no (draw from the treasury at home)."
- Change the rule text to: warp route only when the drive is fitted and fuel is aboard.

**Priority 2: pilot context (small).** Send the CEO's priority and knobs, the member's duties, the pending CEO order,
the corp's recent threats near the member's sector, and a compact teammate list (sector, activity, hull). Keep it
short: the pilot is a small model.

**Priority 3: strategist digest (small).** Add per-member outfitting state, funding shortfalls, refusal counts by reason
and watchdog stall counts. The strategist then has the evidence to set priorities.

**Priority 4: give the models a say (medium).** Add a strategist directive `outfitFirst` (or a drive priority) that the
deterministic routine obeys ahead of hunting and banking, and a worker-made objective "fit TransWarp drive" that the
pilot can execute. The objective is worker-generated, so the model chooses how to reach it, not whether.

**Priority 5: data capture (medium).** Read the planet scanner and psychic probe state from the quick stats. For the
new items (ether probes, beacons, cloak, limpets, space mines, mine disruptors) confirm the purchase prompts first; the
live menu letters are now known (see GAME_MENUS.md).

**Priority 6: measurement.** Log pilot calls against policy decisions per day and the stall count per member, so each
change can be judged by its effect on the logs.

## Caveats

- The pilot's context budget is small. Each added field must be short, and the existing twelve-line cap stays.
- This analysis is from code reading and the logs of 2026-12-05 and 12-06. The effect of the current build has not been
  measured, and the strategist's recent answers could not be read (no sqlite CLI here).
- The corp members on the live build (`corp-x-20261206-001243`) predate the drive-priority change.
