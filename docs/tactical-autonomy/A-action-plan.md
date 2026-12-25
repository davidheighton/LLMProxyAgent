# A. Tactical autonomy action plan

**Planning only · 2026-12-25 · no implementation approval implied.** Start here, then read [B: delivery roadmap](B-roadmap.md), [C: scorecard](C-scorecard.md), [D: authority contract](D-authority-contract.md), [E: first three specifications](E-first-three.md) and [F: validation](F-validation.md).

**Implementation follow-up:** The roadmap was subsequently approved. The original evidence cut below is historical. See the [measured baseline](M0-baseline.md) and [collection and replay instructions](../../LLMSurvivingProxyAgent/README.md#tactical-observation-and-offline-comparison). Approval is not a substitute for passing the gates in F.

## What autonomy means

Strategic authority chooses the goal, priority, budget and horizon. **Tactical authority chooses how to achieve that goal when materially different safe approaches are feasible, including whether to wait or reconsider.** Operational authority is shared: the model selects a typed, offered operation; the harness validates and authorizes it. Mechanical execution belongs to the harness: commands, TWX triggers, prompts, script ownership, timing, safety, reconciliation and recovery. An extra model request, a chosen key, or agreement with policy demonstrates none of these by itself.

The architectural decision is to make **eligibility separate from preference**. A hard constraint can remove a candidate. A preference can explain a ranking, not secretly change a delegated choice. Record both even in the baseline.

## Evidence cut and review reconciliation

Reviewed `design-improvements`, HEAD `58c1861` **plus local changes**, not just the commit. The six initial reviews were session artifacts under `files/`, not repository documents. No later commit or substantive new milestone was identified in the inspected paths. The modified/untracked file set matched the prior review; `LLMControlCenter/config.twx` had a newer write time. That is not evidence of changed runtime behavior. No timestamped source snapshot exists here to prove byte identity. The earlier Qwen tuning, state delta, recent experience and untracked `EpisodeReplay.cs` were already present, not new milestones. No gameplay, inference or implementation tests were run for this plan.

|Prior assessment|Current verification or correction|
|---|---|
|01-current-architecture.md: two control paths|Confirmed: [worker](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Runtime/AutonomousTestWorker.cs) `RunTestActionAsync` builds a dictionary of executable delegates around 22403; `OrderedCascade()` returns on first claim at 22863. The late Pilot path does not see all earlier choices.|
|02-control-matrix.md: 988 policy, 9 Pilot, 3 overridden in 1,000 steps|Historical, mixed versions, not remeasured. [TrajectoryStep](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Core/TrajectoryContracts.cs) records selected action/source, not all alternatives. Neither coverage nor the number of **valid** overrides can be inferred.|
|03-gap-analysis.md: G02 depends on G01|Confirmed, with a second gap: `RecordTrajectoryStepAsync` at 23692 precedes the target substitution near 24348, operator denial at 24418 and late hazard checks at 24684. The stored target can differ from what is submitted.|
|04-target-architecture.md: build on current mechanisms|Keep [PolicyRegistry](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Core/PolicyRegistry.cs), [PolicyOrder](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Core/PolicyOrder.cs), and [ledger](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Runtime/AutonomousTestWorker.Ledger.cs). Rule metadata and claim counts are not pure feasibility probes. `TryCreateTravelDestinationAsync` (24794–24865) can relax avoids and write `_deadEndExit` or `_noRouteSince`. Never invoke it for shadow discovery.|
|05-roadmap.md: economic fork after control foundations|Narrow it: observe at the existing port-plan arbitration boundary before its five-minute throttle. `GetTravelDestinationsAsync` (24961) offers StarDock and conditionally a Class 0 refurb port, **not** arbitrary alternative buyers. No assumption these options co-occur often.|
|06-first-milestone.md: movement receipt|Retain as first runtime change, preceded by a measurement specification. Reuse pending-move checks at 20679 and [sender](../../LLMControlCenter/MtcGameCommandSender.cs) `MoveToSectorAsync` at 1092. Keep a deferred move tied to one decision across status refresh (24455, 24503).|

**Unknown:** frequency of safe competing approaches, the share of earlier claims that really preempt them, reliability of causal attribution, representative p95 under load, and whether a delegated choice improves gameplay. No existing test or class located establishes M1–M5 end to end.

## Priority order and decisions

1. **P0 — M0: freeze the denominator.** Define the fork, trust rules, baseline version, observation horizon and matched outcomes before reading treatment results. Score existing data only where evidence exists.
2. **P0 — M1: verify the actual move.** Correlate selection, substitution, authorization, command phases and observed result. This is a supporting slice, not a general instrumentation program.
3. **P0 — M2: expose missed choices.** Observe before commitment and before throttling. Log unclassifiable states, not assumed lost opportunities. Validate frequency and probe purity before adding calls.
4. **P1 — M3/M4: give one fork a contract and a shadow comparison.** Test sale here versus positioning for an eligible upgrade, with evidence-bound waiting. No second writer, policy change or live consequence from shadow.
5. **P1 — M5: let one agent's choice stand.** Existing safety checks remain final. Compare against matched policy episodes and withdraw authority if quality, safety, measured progress or resource gates fail.

**Smallest useful proof:** on two otherwise identical eligible fixtures, the model can select either an immediate verified sale or a one-hop repositioning for a funded upgrade; each distinct choice reaches the existing executor without preference substitution. A valid wait sends nothing. In a later canary, require a real, valid deviation from the baseline and a verified receipt, not merely a stub choosing both branches. That establishes discretion; only comparative gameplay evidence establishes value.

**Do not front-load** a general tool registry, vector database, plan engine, model fleet, new service or extra agent. Use only the minimum G03–G10 safeguards for this fork; expand after results. If the fork is absent, report that and revisit scope rather than manufacture choices.

## Approval points

Approve the measurement cohort, operational risk limits and allowed wait causes before M0 is frozen. Approve any new shadow inference budget separately. Before live use, authorize one named agent/game, economic limits, exposure cap, outcome horizon, primary metric, tolerated resource/latency margins and who can revoke control. Broader rollout and automatic tip promotion require separate decisions. Nothing here enables a flag.
