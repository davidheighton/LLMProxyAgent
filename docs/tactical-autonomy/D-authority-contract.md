# D. Proposed tactical authority contract

[Evidence](A-action-plan.md) · [Measurements](C-scorecard.md) · [First fork](E-first-three.md). Names below are design vocabulary, not claims about current types.

## One decision owner, one execution owner

The strategic reviewer supplies an objective and bounded intent. The worker identifies a discretionary fork. The Pilot chooses **one** offered approach in live delegated mode. The existing MTC session remains the only dispatch authority for this path. Never send model-generated keys, script references, callbacks or free-form conditions to the game.

|Condition at a safe checkpoint|Owner and result|
|---|---|
|Operator stop, revoked approval, disconnect, safety event, mandatory recovery, script owns input|Harness bypasses inference, revokes outstanding grants and takes the existing safe response or waits for reconciliation. Record which gate applied.|
|An authorized commitment is still valid|Continue its next deterministic step without another call. Arrival, failure, budget exhaustion or a material contradiction reopens evaluation. A new heartbeat alone does not.|
|Incomplete evidence or no eligible work|Mark indeterminate or blocked. Use existing safe refresh/recovery if authorized; do not infer safety.|
|Exactly one permitted approach|Use existing policy, unless the sole item is optional and no action is required. Do not ask a model to endorse inevitability.|
|Multiple meaningful approaches, outside grant or flag off|Record preemption or baseline choice. Legacy behavior remains intact.|
|Shadow|Blind independent reply, recorded separately. The live path is unchanged even if the shadow answer is better.|
|Delegated, healthy and within budget|Ask once for the complete bounded offer. Honor a valid, still-authorized response, even when not top-ranked. No policy substitution for taste.|

**Hard versus advisory.** Hard: actual permission, game/session identity, prompt and freshness, role prohibitions, coach rules, resource floors, verified route, current hazards, script exclusivity and outstanding handoffs. Advisory: preference for earning here, nearest port, rule weight, prior reward, tip or sector ordering. A priority is not by itself proof of an obligation. Classify each check by explicit rule ID and reason, not just by `RuleClass.Work` versus `Safety`; work routines also contain mandatory checks. Preserve existing guards when classification is uncertain: exclude the fork pending review.

## Minimal typed exchange

|Proposed record|Fields and invariants|
|---|---|
|Offer|Opaque opportunity ID; agent, game, episode, epoch; objective ID/revision and goal; deadline; permitted options with immutable bindings, costs, required proof and failure conditions; evidence IDs, timestamps and conflicts. Keep baseline ranking in instrumentation, **not** in the model prompt.|
|Choice|Echo offer ID; exactly one option ID; brief reason and supplied evidence IDs. Optional wait or read-only query payload only if offered. No mutable product, quantity, sector or credit parameter outside its binding.|
|Grant|Single-use worker token bound to revision, actor, scope, state dependencies and expiry; not a model credential. Consume once at critical dispatch; independent human approval remains required where configured.|
|Result|Selection, baseline, arbitration, denial/replacement reason, dispatch phases, actual operation and target, observed postcondition, attempt ID, next checkpoint and timing. Preserve decisions even if no command follows.|

Adapt `IAutonomousTestActionProvider.DecideAsync` or a fork-specific projection beside it, not a terminal API. Generate prompt, schema and evaluation options from the same frozen candidates. Validate IDs, expiry and evidence first. Map only approved options to existing typed requests (`TradeAtCurrentPort` target 0; `TravelToSector` listed destination; `MoveToAdjacentSector` verified hop). Keep final checks independent of the schema. The [current provider](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Models/OllamaAutonomousTestActionProvider.cs) has a conflicting full-prompt target rule at 251 versus travel validation at 549 and corrected retry guidance at 865. Contract tests must cover all three paths. A dedicated fork prompt must not say the policy-preferred sale is mandatory.

**WAIT is not legacy `None`.** Require a reason code, a linked observation, one offered wake predicate (e.g. pending market update or team confirmation) and an absolute expiry capped by the worker's earliest safe deadline. Allow one wait per unchanged generation, no repeated extension. Keep the event loop active; issue no tactical input. Wake on predicate, deadline, withdrawal, hazard, changed goal or ownership. On expiry recapture and reassess; do not default to buying. A pure hope for better prices without an incoming observation is not eligible.

**Invalidation and fallback.** Match identity, objective revision, prompt, sector, budget, ownership and option-specific inputs at issue, acceptance and immediately before sending. A benign log line does not invalidate. Missing/unsupported fields, invented evidence and unoffered targets are invalid. An unavailable model, timeout or invalid answer releases the grant; re-evaluate current policy on fresh evidence once. A stale or newly blocked choice requires recapture, not reuse of the old runner-up. Operator denial cannot be routed around. If no safe fallback exists, hold and escalate. If submission may already have happened, reconcile first, never send a substitute blindly. Cancel on session end; ignore late replies. Do not reuse the existing automatic target rewrite inside delegated execution.

## Later capabilities, not prerequisites

**M6 — evidence on demand.** Start with one cached `routeEvidence` or `lastFailure` lookup, one query per fork, up to three results, one continuation inside the original deadline. Use an immutable projection over `GameSituationReport`, [MtcFreshAdjacentSectorProvider](../../LLMControlCenter/MtcFreshAdjacentSectorProvider.cs), receipt history and [IAutonomousActionKnowledgeProvider](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Runtime/IAutonomousActionKnowledgeProvider.cs). The latter currently takes an agent ID, not a tactical question. Extend only for measured needs: ship/resource state, nearby ports, prior sector observations and relevant procedures. Each result includes source ID, subject, observed time, freshness/expiry, verification or confidence, unknown fields and conflicting evidence. Cache miss returns unknown. No terminal, side-effecting route planner, paid scan or CIM refresh in this interface; propose paid observations as separate budgeted operations.

**M7 — plan checkpoint.** Persist `(objective ID/revision, plan ID/revision, approach, stage, dependencies, expected effect, remaining resource/time limits, last verified checkpoint, wake/reconsider triggers, completion predicate, failure/disposition, child receipt IDs, epoch)`. Use a side record with the existing trajectory store, not a workflow service. Continue only while prerequisites and owner hold. Resource loss, new hazards, script takeover, failed postcondition, changed objective or operator takeover suspend the plan. On restart invalidate the old grant and reconcile before resuming from confirmed evidence. At a checkpoint the Pilot may continue, seek evidence, switch approach or abandon a blocked tactic without discarding its strategic goal. A revision supersedes prior work, never retroactively changes its outcome.

**M9 — evidence-based advice.** Existing [PlaybookLearner](../../LLMSurvivingProxyAgent/LLMSurvivingProxyAgent.Runtime/PlaybookLearner.cs) credits verified reward at `OnStepClosedAsync`, checks offered evidence IDs and can create a tip from one life. `TrajectoryDecisionSource` is not an execution receipt. Keep separate labels for proposer, policy replacement, executed actor, confirmed effect, tactic success and goal progress. Only credit the executed tactic with unambiguous linked evidence; exclude shadow, blocked, unrelated wealth, overlapping actions and unknowns. Preserve legacy reward reporting separately.

Store conditions, prerequisites, scope/game version, expected benefit, known failure conditions, positive and negative receipt IDs, support count, observed success interval, confidence, expiry and review owner. Quarantine until at least three independent lives with verified outcomes, held-out benefit and no safety regression; repeated segments are not independent. Conflicts or changed game rules reopen review. Only advisory tips may be promoted; operator-authored rules and hard gates cannot be rewritten by advice. Team sharing requires explicit scope and reviewed evidence.
