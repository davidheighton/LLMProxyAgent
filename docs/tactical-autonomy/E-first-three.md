# E. First three implementation specifications

**Specifications only.** [Roadmap](B-roadmap.md) · [Scorecard](C-scorecard.md) · [Contract](D-authority-contract.md). Source coordinates refer to the reviewed working tree. The [worker](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Runtime/AutonomousTestWorker.cs) and [worker tests](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.TradeWars.Tests/AutonomousTestWorkerTests.cs) are the principal seams.

## M0 — freeze the baseline and measurement dictionary

**Deliverable:** a versioned cohort manifest, labeled example set and reproducible read-only summary. No runtime change. Do not wait for perfect observability.

1. Record commit plus local patch identity, effective model and backend per role, actual configuration overrides, prompt and schema versions, game rules, map seed/hash, agent duties, phase, starting assets, turns, known map, team commitments, exposure window and exclusion rules. Use opaque IDs and sanitized snapshots; never export raw credentials, messages or player names.
2. Use `ITrajectoryStore.GetStepsAsync` for selected source, target and outcome interval. Join by episode, segment, agent and interaction ID when present, not timestamp proximity. Use `llm_interactions` for role, attempt, timing and model. Exclude non-Pilot roles from Pilot metrics. Match review outcomes to objectives, not to the most recent model call. Mark legacy receipt, opportunity and unknown queue fields unavailable.
3. Freeze unique event labels: emergency, mandatory continuation, blocked, single, multiple, indeterminate. Record independent yes/no/unknown for each candidate and hard blocker. Hand-label a repeated heartbeat, a stale route, a valid disagreement, a lost reply, an operator denial and a post-send disconnect. Include C's worked arithmetic as a fixture.
4. Specify an independent tally of selected operations at the worker boundary. Without it, a missing receipt vanishes from both numerator and denominator. Define per-stage sampling and preserve baseline under the same instrumentation as treatment.

**Tests / exit:** two reviewers or independent calculations agree on fixture counts, including zero denominators, one decision with two attempts, skipped records, unknown results and resumed segments. Reprocessing the same input yields identical output. Historical reward is not relabeled. Record unknown baselines rather than inferring a target gain. Existing anchors: [LearningTrajectoryTests](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.TradeWars.Tests/LearningTrajectoryTests.cs) `RecorderPersistsTransitionsAndEpisodeSummary`, `RecorderLeavesStepUnverifiedWhenNoFreshSnapshotFollows`; [EpisodeHarnessTests](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.TradeWars.Tests/EpisodeHarnessTests.cs) `PausedEpisodeResumesAsNextSegmentAndTerminalEpisodeDoesNot`.

## M1 — verified adjacent movement, the first runtime change

**Retain the prior first milestone.** One shared final `MoveToAdjacentSector` branch only. No tracing every script, retrofitting every routine, dashboard rebuild, additional game input, inference, permission, policy change, automatic retry or reward modification.

### Implementation boundary

1. At selection, create an opaque decision ID and retain original proposal, source, policy alternative and interaction ID if present. Capture before substitution at 23365–23393 or 23509–23549 and before the coach veto at 23634. At `RecordTrajectoryStepAsync` (19745, 23692) correlate any generated step ID. A move can exist without a model interaction or enabled trajectory recorder. Never use interaction ID as the operation key.
2. Use an additive operation event projection in [SqliteTrajectoryStore](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Runtime/SqliteTrajectoryStore.cs), separate from scoring. Key events by `(agent, episode/run, epoch, operationId, sequence)` with an idempotent terminal transition. Include segment, decision/parent IDs, optional step, UTC/monotonic time, origin, proposed/selected/authorized/submitted targets, reason, approval ID and evidence references. Preserve raw operation intent if no trajectory step exists. No new database or network dependency.
3. Observe early exits: episode ends, escort/swap hold (24099), target fallback (24348), denial (24418), aged prompt (24455/24503), route loss and final scan (24684). A deferred `PendingMoveDecision` retains identity through refresh; record the existing status request as a different operation, not a second move. A replacement target belongs to a linked disposition, never evidence for the original target.
4. At [MoveToSectorAsync](../../LLMControlCenter/MtcGameCommandSender.cs) (1092–1133), observe intent to submit the move key, local acknowledgement, recognized sector prompt, target submission and its acknowledgement. Use an optional observer linked to this request only. Do not infer submission from a method returning. A transport error after a possible write is uncertain.
5. Bind pending verification (24704–24721) to the actually submitted target. At 20679 onward consume existing healthy, valid, newer observations. Preserve normal grace, retreat, recovery, approval and hazard behavior. Record progress until a terminal result or the predeclared diagnostic horizon. Disconnect, shutdown or unreconciled restart closes unsettled effects as unknown; append later evidence without issuing input or rewriting history.
6. Expose a read-only trace and a count of missing/failed records. Keep observers off the critical path; report queue overflow or persistence failure explicitly, never block safety input. A lost trace fails the completeness gate. No synchronous logging promise of exactly-once network delivery.

### Required transcripts and expected dispositions

|Case|Expected evidence and invariant|
|---|---|
|Success, delayed arrival|One key/target pair, local accept then newer matching sector, confirmed once. Early origin echo stays pending.|
|Rejected movement|Separate explicit server refusal/retreat from proven local non-send; no false arrival.|
|Human denial|Matching approval refused; no movement input.|
|Policy override / post-record substitution|Original and replacement targets separately visible; only the submitted target can confirm.|
|Late hazard|Cancel before move send, record scan evidence and no target dispatch.|
|Stale observation / status refresh|Do not confirm from old time, wrong session or old origin. Resume the same intent once after revalidation.|
|Duplicate event|No new command, operation or second resolution.|
|Disconnect between key and target / after target|Show last known phase, unknown if ambiguous; receipt logic never resends.|
|Cancellation|Before any possible input: cancelled unsent. After possible input: unknown unless reconciled.|
|Wrong sector / absent result|Fresh contradictory evidence: contradicted; missing proof at horizon: unknown. Unrelated credits never prove movement.|
|Session restart|Close unresolved prior epoch, reject late cross-session match; link resumed segment without assuming arrival.|
|Telemetry unavailable|Visible degradation, unchanged ordered gameplay calls, incomplete study flagged and promotion blocked.|

Extend `SendsMovementOnlyToAStillAdjacentSectorFromAHealthySnapshot`, `ResumesDecidedExplorationMoveAfterStaleStatusRefresh`, `WaitsForMovementToSettleWhenFreshSnapshotStillShowsOrigin`, `RequestsFreshStatusOnceInsteadOfRepeatingMovementBeforePostconditionIsObserved`, `MovementApprovalGatePublishesAndResolvesOnlyTheMatchingRequest` and `TravelRoutineStopsBeforeHazardousHop`. Test both sender phases, not just worker fakes. Reuse `StoreMigratesStepOneSchema` for additive storage compatibility.

**Exit:** deterministic on/off transcript diff has zero extra sender calls, model requests, approvals or changed rewards. Exactly one disposition per due operation, zero false confirmations or duplicate phases. Fault injection must detect lost evidence. This finishes M1; do not expand it into a general workflow project.

## M2 — read-only opportunity visibility

**Deliverable:** a pure classifier and joined baseline report for one decision family. Do not reorder rules, make new reads from the game, call model providers, consume focus, set timers or run candidate delegates.

**Two observation points:** (a) immediately before ordered work claims around 22863, using only already captured inputs, paired with the first claiming rule and exit; (b) in the verified trade branch at 23459–23499 after baseline calculation but before the five-minute consultation throttle. Correlate them as one opportunity when dependencies match. Capture legacy Pilot input and selection if naturally present; preserve original, arbitrated and actual targets. Earlier emergency or mandatory exits are not forks. Earlier unobserved exits are outside coverage, not proven single choices.

**Classification algorithm:** copy only immutable facts from normal execution. Evaluate emergency, obligations, script/approval status, freshness, role, resources, reachable alternatives and objective relevance in that order. Return facts and reasons, not executable delegates. Rank afterward. Mark missing evidence indeterminate. Store scope, clock, option version and hard/soft decision for every removal. If a downstream fact is not available pre-cascade, record unknown; never infer that an earlier claim preempted a valid alternative from a later snapshot. Compare at the earliest point that has both proofs.

### Selected economic fork

At the verified current-port plan, compare **sell carried cargo now** with **move to a funded upgrade opportunity**. Policy normally selects the supplied sale. A listed `TravelToSector` can already survive arbitration (23530); changing who chooses during the throttle and preserving a valid wait is a smaller intervention than inventing a new market planner. This is bounded, **not reversible**: sales and turns have costs. Shadow first.

- Only a simple sale: `AutonomousPortTradeOpportunity.SellingExistingCargo`, current port, no follow-up purchase, verified buyer and quantity, viable ship, no attempted port, required cargo intact, fresh prompt and allowed role. Check actual revalidation at 23764–23868 and `IsPortTradeVerified` (19526, 20863) later. No sale of reserved fuel or committed cargo.
- Only a listed one-hop StarDock or Class 0 destination where the objective permits upgrading, a component is needed and already funded, the path is independently verified clear and the move is within budget. Do not include a hostile/relaxed/dead-end exception. `AutonomousTravelDestination` does not alone prove route safety. Capture provenance during the original route calculation if available; otherwise unknown. `StartTravel` (24729) sets a plan, **not** proof of dispatch. Recheck before the first hop and stop delegation at arrival; no automatic upgrade permission.
- Exclude active scripts, committed travel, pending partners, compulsory scanner returns, emergency responses, escrow/escort/swap, unstable input and conflicting duties. Wait only as defined in [D](D-authority-contract.md); do not rely on wait alone to qualify the initial sale/travel study.
- Never re-run `TryCreateTravelDestinationAsync` to enumerate options. Never call `Ledger` with a work delegate just to probe it. The fixed rank filter in `SelectExplorationCandidates` (25975) also hides alternatives; log preference exclusions separately from hazards.

**Tests / exit:** true fork, only sale, only travel, neither, economic goal mismatch, unknown route provenance, previously attempted sale, forced work, cold inference, identical heartbeat, cooldown preemption and no eligible route. Use `TradesAtACompatiblePortOnceBeforeResumingMovementDecisions`, `RevalidatesPortTradeWithTheSameFuelOrePreference`, `ReturnsToStarDockForAffordableScannerBeforeTakingOptionalPortTrade` and [PolicyOrderTests](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.TradeWars.Tests/PolicyOrderTests.cs) `SafetyRulesNeverMoveWhateverTheThemeOrLevels`. Require exact expected candidate sets and zero trace/state differences except observation records. Report frequency by phase and unassessable fraction.

**Feasibility veto:** if the economic alternatives cannot coexist or are too rare for F, do not loosen checks. Seek approval to rerun M2 on the exploration branch (23195, 23365): compare a verified route toward market evidence with a safe information-gathering frontier, only if both are already eligible, distinguishable and useful. Two interchangeable sector numbers do not qualify. Do not assume that fallback category exists either.
