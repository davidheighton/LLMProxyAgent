# Policy and rules gap analysis: LLM influence on priority (2026-12-06)

Scope: which rules and policies the autonomous workers run, which of them an LLM can influence today, and what it takes to
let each layer influence priority: the **pilot** (short term, "what next"), the **strategist** (long term goals and the way
there) and the **reflexive layer** (analyses and documents reflexive work, guides development).

This follows `LLM_FACT_GAP_ANALYSIS.md`, which covered what the models are told. This one covers what they can steer.

## Findings

1. **The decision is a fixed cascade.** `AutonomousTestWorker` tries about 40 routines in a hard-coded order
   (`TryEscortHandover`, `TryRunHunterPlanetErrand`, `TryBoardSpareCorpShip`, `TryRunCeoMaintenance`, `TryRunPlanetSellOff`,
   `TryRunPlanetTrade`, `TryRunHomeDefense`, ... `TryRunPlanetRoutine`, travel). The first routine that claims the cycle wins.
   Nothing but code order sets priority. A routine early in the list starves every routine after it (the sell-off sits
   behind CEO maintenance, which runs every 5 minutes; planet trade sits behind the sell-off).
2. **The strategist steers three numbers.** `CorpStrategySettings` holds `HuntBudgetShare`, `Colonizing` and `TreasuryReserve`.
   Each is read by a handful of routines. `Priority` ("economy", "defense", ...) is stored in `_team.StrategyPriority` and only
   shown in the fact lines (`AutonomousTestWorker.cs` ~8090): **no routine reads it.**
3. **Role advice is mostly journaled.** `CorpRoleRecommendation` is applied to one thing only (earner mode, 2026-12-06). Every
   other role, duty or ship suggestion is written to the journal and dropped.
4. **The pilot cannot reorder anything.** The pilot is asked only when no routine claims the cycle, or for exploration. When
   it picks an action a rule disagrees with, the rule wins and a `rule-override` note goes to the developer feedback file.
   The feedback shows the same override again and again (a pilot wanting sector 3 while the verified trade plan chooses 2).
   The pilot's wish has no weight, only a log line.
5. **Thresholds are constants.** Examples: `EarnerModeOnBelow` 6M and `EarnerModeOffAbove` 15M, `ClassZeroMinimumCredits` 400k,
   `OutfitMinimumCredits` 40k, `SwapMinimumFuel` 190, `SellFromFill` 0.6, `KeepFill` 0.4, the 45 minute and 1 hour planet
   trade intervals, the 30 minute sell-off interval. The strategist cannot move any of them. Several already needed a
   mid-session code change because the constant was wrong for the corp's situation (05 sat 147 cycles between a 40k wake line
   and a 400k re-arm line).
6. **The reflexive layer reads, it does not guide.** `ReflexMonitor` scores flee reflexes and surfaces repeated failures to the
   strategist and the feedback file. Nothing records which rule produced an outcome, so a pattern cannot point at the
   constant or ordering that caused it.
7. **No routine reports its own gate.** Most routines return null silently. The sell-off ran zero times today and nothing said
   which of its eleven gates failed (a diagnostic was added 2026-12-06). Neither the strategist nor the developer can see a
   starved rule.

## Inventory of rule groups, by who can influence them today

| Group | Routines (cascade order) | Strategist | Pilot | Reflex layer |
|---|---|---|---|---|
| Survival | flee, escape pod, distress answer, tow, escort, swap | none | none | scored |
| Fleet and ship | spare ship boarding, TransWarp fit and fuel keep, ship upgrade, re-arm | role advice (journal only) | none | none |
| CEO upkeep | military reaction, farm survey, sell-off, planet trade, colonist balance | `Colonizing`, `TreasuryReserve` | none | none |
| Defense | home defense, collect fighters, port upgrade, gate fighters | `TreasuryReserve` | none | none |
| Hunting and capture | villain hunt, strike, capture pilot errands, interdictor tactics | `HuntBudgetShare` | none | scored |
| Income | World Trade, port trade, savings bank, bank in citadel | earner mode | trade product only | none |
| Growth | planet routine, citadels, colonize, alignment | `Colonizing` | none | none |
| Travel and exploration | travel destinations, exploration | none | picks the sector | none |

## Target model

Three layers, one shared vocabulary. Every rule that a model may influence is registered once, with its class, default
weight, allowed range and tunables.

### Rule classes

- **Class A, safety.** Escape pod handling, flee and pursuit, distress answers, tow, prompt recovery. Always first, never
  reorderable, never switched off by a model. The strategist can only tune named parameters within hard bounds.
- **Class B, work.** The economic, growth, defense and hunting routines. Each has an **effective weight** (0 holds the routine,
  higher runs it earlier). The cascade runs Class A in fixed order, then Class B routines sorted by effective weight.
- **Class C, tunables.** Numeric thresholds and intervals (the constants in finding 5), each with a default, a minimum and a
  maximum.

### Who sets what

| Layer | Horizon | Sets | Bounds |
|---|---|---|---|
| Strategist (CEO LLM) | hours, with a time to live | Class B weights per role or member; Class C tunables; priority themes that map to a weight set; role and duty changes; earner mode | Class A is out of reach; every change carries a reason and expires |
| Pilot (member LLM) | minutes | a short "what next" nudge: a weight bonus for named routines for one member, expiring in minutes or when the routine runs | cannot exceed the strategist's range; cannot touch Class A |
| Reflexive layer | continuous | records which rule fired and what it cost or gained; scores outcomes; proposes weight and tunable changes to the strategist and to the developer feedback file | **never sets a weight itself**; it proposes, the strategist decides |

The reflexive layer's job is to make the other two layers' decisions evaluable: for each rule, runs, refusals, gate that
blocked it, credits or fighters gained and lost, time spent. Its output feeds the strategist's digest (so the strategist
learns what its weights did) and the developer feedback file (so a human sees which constants and orderings hurt).

## Gaps to close

| # | Gap | Closes with |
|---|---|---|
| G1 | No registry of rules | `PolicyRegistry`: id, class, group, default weight, range, owner of each tunable |
| G2 | Order is code order | cascade sorts Class B by effective weight; Class A stays fixed |
| G3 | `Priority` string unused | priority themes ("economy", "defense", "growth", "hunt", "capital") each map to a weight set the registry applies |
| G4 | Constants unreachable | Class C tunables read through the registry, defaults equal today's constants |
| G5 | Role advice dropped | duties and roles from the strategist reach `CorpDuties` through a validated, expiring directive |
| G6 | Pilot has no weight | pilot nudge directive (routine ids, bonus, expiry), clamped by the strategist's range |
| G7 | Routines fail silently | each routine reports its blocking gate once per interval to a per-rule ledger |
| G8 | Reflex outcomes not tied to rules | outcome records carry the rule id and tunables in force |
| G9 | Strategist cannot see what its weights did | digest gets a per-rule ledger summary (runs, blocked by, gain, loss) over the last hours |
| G10 | Developer feedback is free text | feedback entries carry a rule id and a proposed tunable change, so they aggregate |
| G11 | LLM output validation is per knob | one validator for all directives: unknown ids dropped, values clamped, reasons required, expiry required |

## Proposed order of work

Step 6 is built (`Core/ReflexAnalyst.cs`, `AutonomousTestWorker.Proposals.cs`). Every 20 minutes each member reads its ledger for the last hour
and proposes: a work rule that never ran with one gate stopping it 50+ times (pointing at the tunable behind the gate when there is one), a
rule that took 70%+ of 100+ claimed cycles, or a member that claimed nothing in 200+ passes. Each finding is reported once per 3 hours, to the
developer feedback file (`rule-proposal`, source `reflex`) and, over the bus (`proposal`), to the CEO's strategist digest next to the policy
changes now in force. The layer proposes only. The strategist can answer with `ruleAdjustments` or, new in this step, `tunableAdjustments`
(id, value, why: clamped into range, 3 hours, shared on the bus as `tunables`). Only nine tunables are adjustable so far (the earner mode
thresholds and hold, the re-arm line, and the sell-off and planet trade intervals and survey age); the rest are listed but fixed until the code
that reads them goes through `Tunable(id)`.

Step 5 is built: the pilot's decision may carry `nextFocus` (none, income, defense, hunt, home, outfit, growth). The worker keeps it for
15 minutes, or until a rule of the favoured groups runs, and `PolicyOrder` adds +500 to those groups' work rules for that member only. That
is below a priority theme (+1,000) and a rule level (+/-2,000), is ignored for any rule the strategist set low or held, never crosses a
safety rule, and never changes the action the pilot chose for the current cycle. The pilot is asked only when no routine claims the
cycle, so a nudge appears when it has nothing else to do. Ledger entry `PilotFocus` counts each nudge.

Step 4 is built (`Runtime/CorpDirectives.cs`): the strategist's `roleRecommendations` carry `role` (keep, earner, colonizer; others are refused with
a reason), `addDuties` and `removeDuties` (Trader, Gridder, Explorer, Colonizer, Builder, Hunter, Killer). The CEO validates them, holds what
passes for 3 hours, replans at once, and applies them over the fleet plan's roles and the duty bundles. The CEO stays ops, the capture pilot
follows earner mode, the planner still chooses defender and capturer and orders the hulls, and a member never ends with no duty. Refusals are
journaled (`CEO directives: not applied ...`). Directives live in the CEO's memory only, so a CEO restart drops them until the strategist's
next hourly answer renews them.

Status 2026-12-06: step 1 is built (`RuleLedger`, `AutonomousTestWorker.Ledger.cs`, 33 cascade routines wrapped, gate reasons named for the
sell-off and planet trade, hourly `rule-ledger` lines in the developer feedback file, ledger lines in the strategist's digest
signals, `RuleLedgerTests`). It changes no behaviour.
Step 2 is built (`PolicyRegistry`, `PolicyValues` in `Core/PolicyRegistry.cs`): 33 rules with class, group and default weight
(the weights reproduce the cascade order, tested), 16 tunables with default and bounds, and `PolicyValues` which accepts a
change only with a reason and an expiry (at most 24 h) and clamps it into range. Wired to read through the registry: earner mode
thresholds and hold, the capture pilot's funding wake, the sell-off and planet trade intervals and survey age. The rest of the
constants are registered and move behind `Tunable(id)` as each routine is touched. No model can set a value yet.
Step 3 is built: the cascade is a table of 34 steps (`cascade` in `AutonomousTestWorker.cs`) run in `PolicyOrder` order. With no theme or
levels the order is the old code order (tested). A priority theme favours its rule groups (+1,000); the strategist's `ruleAdjustments`
(hold, low, normal, high) shift a work rule (+/-2,000) for 3 hours, shared on the bus as `rule-levels`. Safety rules never move, and a
work rule moves only inside its stretch between safety rules (a promoted rule cannot pass a pending distress call, escort or swap).
Upkeep rules (CEO maintenance, corporation, ship survey) can be moved but not held. Held rules are logged in the ledger.
Known limit: because of the stretches, a rule from one stretch (the planet sell-off, before `AnswerDistress`) cannot be moved ahead of
one in another (hunting, after `RequestSwap`). Widening that means moving the safety rules to the front, a separate reviewed change. Gate reasons for the other routines are added as each one is looked at.

1. **Ledger first (G7, G8, G9, G10).** Every routine reports run or blocked-by to a per-rule ledger. This gives the strategist and
   the developer the evidence every later step needs, and changes no behaviour.
2. **Registry and tunables (G1, G4).** Register Class B routines and the existing constants with their current values as
   defaults and sensible ranges. Behaviour unchanged.
3. **Weights and themes (G2, G3, G11).** Cascade orders Class B by effective weight; the strategist sets a priority theme and
   per-rule overrides. Defaults reproduce today's order exactly (proved by a test, as the duty bundles were).
4. **Role and duty directives (G5).** The strategist's role advice becomes validated, expiring directives.
5. **Pilot nudges (G6).** The pilot's "what next" becomes a clamped, expiring bonus instead of a log line.
6. **Reflex-guided proposals (built).** The reflexive layer turns ledger patterns into proposed changes for the strategist and the
   developer feedback file.

## Risks

- A model that sets a weight to starve a routine can stall the corp (the sell-off starved by CEO maintenance is the same shape
  by accident). Mitigation: every override expires, every weight has a floor for routines that other routines depend on
  (maintenance surveys feed the sell-off and planet trade), and the ledger shows starvation within an hour.
- The small pilot model (qwen3:1.7b) cannot manage a large vocabulary. Pilot nudges use a short list of routine ids drawn from
  the member's own role.
- Reordering must not break the sequencing some routines rely on (a sell-off before a planet trade, an escort before a swap).
  Dependent routines are grouped, and a group moves as one.
