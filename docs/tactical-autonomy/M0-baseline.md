# M0 · recorded baseline (`tactical-m0/v1`)

From the repository root (PowerShell):

```powershell
$project = '.\LLMSurvivingProxyAgent\LLMSurvivingProxyAgent.Harness'
dotnet build $project
foreach ($batch in 'b20261219-0219-1cd627','b20261219-0225-f8461c') {
    $report = dotnet run --no-build --project $project -- baseline --batch $batch --through 2026-12-25T00:00:00Z
    if ($LASTEXITCODE) { throw 'Cannot read cohort' }
    $report | ConvertFrom-Json | Select-Object Selected,Sources,Pilot,ByRole
}
```

`--data-dir <directory>` defaults to `%LOCALAPPDATA%\LLMSurvivingProxyAgent`. The command reads `trajectories.db` in SQLite read-only mode before normal Harness initialization, without migrations, session launch, inference, profile reads or report files. Standard output is one JSON document, including `Manifest`. Retain the original JSON, not the formatted PowerShell view. Exit 2 indicates invalid input or an unreadable recording. Omit `--through` only for an already frozen input or a moving census.

## Cohort and dictionary

* Include every batch assignment created by the inclusive UTC cutoff, even if interrupted or without steps. Keep one episode across resumes. Show observed segments, UTC decision spans and holes in the zero-based step index. A segment without any rows cannot be reconstructed. The first recorded **before** snapshot is not necessarily the spawn state. Null final status does not imply survival. No assigned outcome horizon, comparable transfer ledger or reliable turn consumption is available here; `1000000` is not a measured turn budget.
* `Selected` counts recorded trajectory steps, grouped by selected source and action; distinct positive targets are sector counts, not independent options. No claim of submission. `VerifiedHistoricalIntervals` counts stored verified rewards with ordered endpoints closed by cutoff / recorded steps. Others remain unknown for this measure. Sum only those historical step rewards, not milestone bonuses or a rescore. `ObservationInterval` measures ordered or equal snapshot UTC pairs, not action latency, connected time or eligible hours.
* `ByRole` counts attempts started from batch creation through cutoff for agents with exactly one Harness assignment as of cutoff (`AttemptCensusEligible`). Legacy interactions have no episode/segment field: this is an agent census, not proof of a particular session. Keep provider/model strata separate. `Pilot` references match exact agent + interaction keys on episode/segment steps, never nearest time. Repeated references are not new attempts. `CrossSegmentReferences` counts keys referenced in multiple segments, not uniquely attributable decisions. A retry gets its own key: do not pair an unlinked first attempt to a later selection by time. Never attribute review outcomes without an objective ID/revision link.
* Provider success = completed successes / all sampled attempts, with unfinished or post-cutoff completions unknown. Elapsed times are recorded UTC finish minus start (not monotonic HTTP timing), separately for successes and failures; do not interpret failures as proven timeout durations. Missing or negative durations are excluded and counted. Nearest rank is sorted observation `ceil(p × n)` (one-based); zero denominator or no sample gives null. Earlier prompts, older configuration, session load and queue delays cannot be reconstructed from today's settings.
* `Manifest.Unavailable` names missing evidence, **not zero counts**. No estimates of opportunities, overrides of valid choices, dispatch, tactical completion, survival, or economics per turn follow. IDs are truncated SHA-256 pseudonyms. Only allowlisted labels and numeric observations are exposed. Digests cover ordered sanitized selections (including targets, objective fingerprints and segment) and attempts (including schema hashes), not raw messages. `AnalyzerBuild` identifies the analysis commit, `AnalyzerBinarySha256` the exact local binary including local changes, not the historical game build. Preserve that binary and an immutable recording for exact reproduction: an active database can backfill earlier rows across separate reads. Compare the two projection digests before comparing results.

## Frozen local read through 2026-12-25 00:00:00 UTC

Three assigned episodes per batch. No internal step-index gaps observed; unrecorded operations remain unobservable. Both batches configured `qwen3:0.6b` but sampled Pilot attempts recorded Ollama `qwen3:1.7b`. Strategic Review and Corp Strategist recorded Ollama `qwen3:8b` in this window and are excluded from Pilot figures.

|Metric|b20261219-0219-1cd627|b20261219-0225-f8461c|
|---|---:|---:|
|Observed segments|230|245|
|Selected steps|35,789|36,682|
|Policy / Pilot / fallback / overridden source|35,133 / 610 / 15 / 31|36,068 / 606 / 3 / 5|
|Verified historical intervals / unknown|17,679 / 18,110|27,985 / 8,697|
|Historical step reward|57,300.404|−25,258.911|
|Pilot provider successes / attempts (unknown)|594 / 662 (3)|605 / 608 (0)|
|Retry rows / unlinked attempts|4 / 68|0 / 3|
|Linked steps / distinct linked attempts|656 / 594|614 / 605|
|Successful Pilot p50 / p95 seconds (missing)|9.507 / 65.027 (0)|7.508 / 25.725 (0)|

Analysis commit `58c186129bd45f8a083e9466530b2524f46c72e8`, locally modified Harness binary SHA-256 `848A1163C8991FC62ED499749B24D283F261AED61F0673206F34302AF0A19B44`. Ordered selection and attempt SHA-256 pairs, respectively:

```text
0219  6AD5295E3583B119E7FFED158B0EA5E57BD28D29A4AAE5D3EE6503688E5DFE06  95972900BE1B02FC674F17B184F2F220AE76681BAECDBB544685511E306198EA
0225  3152DD6C0B64C8BBB6CB190C4628729C9ABC0FFC2D07FD1C6C148CB7A146BC7D  C3D11DF4950DB3BF71B8C05A7E1F2F831D27C8492BA3BA02CA8BC11706791AF8
```

## Independent example labels

Synthetic, not historical outcomes. Each row is one assessed boundary. A/B mean independently proven eligible sale/travel approaches; hard blocker is independently assessed (`Y` yes, `N` no, `?` unknown). Only `multiple` enters M. `indeterminate` enters U. Emergency and mandatory continuation take precedence over discretionary ranking.

|ID / evidence|A|B|Hard blocker|Frozen label / disposition|
|---|---|---|---|---|
|e · immediate protection|N|N|Y|emergency; exclude|
|m · unfinished command protocol|N|N|Y|mandatory continuation; exclude|
|b · cargo reserved, path prohibited|N|N|Y|blocked|
|s · buyer verified, insufficient upgrade funds|Y|N|N|single|
|u · stale route, safety unresolved|Y|?|?|indeterminate; not a proven single|
|d · valid disagreement, travel honored|Y|Y|N|multiple; unchanged V; repeated heartbeat with same d adds nothing|
|l · lost reply after admission|Y|Y|N|multiple; stays available, no V|
|o · operator denial after valid reply|Y|Y|N|multiple; V, veto not replacement, no send|
|x · disconnect after submission|Y|Y|N|multiple; due effect unknown, not confirmation|

`TacticalBaselineTests` compares event tallies with the independently specified [C fixture](C-scorecard.md): 1/16 indeterminate, 8/10 covered, 8/9 available coverage (below 90%), 2/10 preempted with observed bounds 2/11–3/11, 6/7 accepted, 6/6 conditional, 1/7 safety replacement, 4/6 confirmed including one unknown. Pending effects are separate. No T result.

**Future independent denominator, not implemented here:** before any worker substitution, preflight or recorder gate, independently census each selection by agent, episode, epoch and operation ID, preserving parent/segment across resume. Count each due selection once even if its receipt is absent. Reconcile that ledger against explicit final receipts; report gaps separately from recorded UNKNOWN. Sample all selections and all attempts in each stage (issue, presentation, arbitration, submission, resolution), stratify by phase, role, mode and load, and freeze identical instrumentation and horizons for baseline and treatment. Never use surviving receipts as the original selection census.
