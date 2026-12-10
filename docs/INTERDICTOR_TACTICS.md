# Interdictor tactics for hulls without TransWarp

Status: design plus the first guards (2026-12-06). Sections marked **Built** are in the code; sections marked **Design** are not.

## Scope

The corp's capture pilot flies a hull with an Interdictor Generator. Today that is the Soyuz Destroyer, which has a
TransWarp drive. Captured alien hulls can carry an Interdictor too (the first was a Keldon), and some of them cannot
mount a TransWarp drive. This document defines how a capture pilot plays such a hull.

The rule is keyed on two facts read from the ship itself, never on a hull name, so any interdictor hull found later gets
the same tactics:

1. The hull is an interdictor: its own screen prints an "Interdictor ON" line (`ShareInterdictorHullAsync`), or its spec
   says so (`ShipSpec.Interdictor`).
2. The hull cannot TransWarp: its spec says `TransWarp = false` (`AutonomousTestWorker.WalksOnly`).

The Keldon appears below only as an example: 70 holds, 180,000 fighters, 9,000 shields, 2.4:1 offensive odds, 9 turns
per warp.

## What a TransWarp drive does for the capture pilot today

| Use | Where | Without the drive |
|---|---|---|
| Jump to the strike beacon (a corp fighter next to the alien) | `TryCallGridStrikeAsync` | Impossible: the jump is the strike |
| Jump back to a home refuge when a stronger alien follows | flee reflex (`PursuitTransWarp`, `TransWarpEscape`) | Falls back to a warp step (`PursuitStep`, `WarpEscape`) |
| Answer a corp mate's distress call | distress answer | Cannot arrive in time |
| Spend Fuel Ore | strike fuel restock, "Strike calls paused" | Spends none |
| Travel home, to StarDock, to a port | `TravelPreferTransWarpAsync` | Already falls back to a warp route |

Turns are not the constraint (members hold 1,000,000). Time and exposure are: every warp is a move the hull spends in
open space, and a slow hull is easy to catch.

## Tactic rules

### 1. No Fuel Ore bookkeeping (Built)

A hull that cannot TransWarp spends no Fuel Ore on jumps. `TryStockStrikeFuelAsync` returns at once for it, and the
"Strike calls paused: N Fuel Ore aboard, restocking first" gate is skipped. Without this, a capture pilot in such a hull
would pause every strike forever.

### 2. Scan strikes only, no grid strikes (Built)

A grid strike is a TransWarp jump to a beacon sector after a fighter hit. The corp's own numbers show grid hits are
aliens on the move (51 grid strikes, none reached a fight). A walking hull skips `TryCallGridStrikeAsync` and calls
strikes only from its holo scan: the alien is next door, the pilot is already in place.

### 3. Hunt aliens that hold still (Design)

The walking hull patrols its own bubble and the sectors a route of at most 6 warps from home covers. It targets aliens
seen guarding a sector (a repeated sighting in the same sector), not wanderers. A target farther than the route cap is
left to a TransWarp-capable member.

### 4. Capture alone when the hull is strong enough (Built 2026-12-06)

The strike plan (`CorpStrike.Plan`) assumes a defender wears the alien down first. A heavy interdictor hull (the Keldon's
combat score is 432,000) can finish a smaller alien alone. Rule: when the alien's fighters are at most half the hull's
fighters and `LossPerKillAgainst` leaves the reserve intact, the pilot attacks with capture-sized waves and calls no
defender. Larger aliens still call the defender, who TransWarps to the staging sector as today.

### 5. Escape on warp routes (Design)

The flee reflex already falls back to `WarpEscape` and `PursuitStep`. For a walking hull the refuge list is shortened to
sectors one to three warps away, ranked by corp fighters present, and the interdictor is switched off while fleeing so the
hull does not hold a stronger alien in place beside it. The reflex monitor records each escape, so failures from one
sector surface as a pattern in the developer feedback.

### 6. The fleet plan (Built)

`CorpFleetPlanner.PlanCorpFleet` keeps a capture pilot in the interdictor it flies. For a hull without TransWarp it orders a
Soyuz instead only when the corp can pay twice its price and StarDock has one in stock. A Soyuz that was refused at the
yard is recorded as out of stock for two hours (`stock` bus post), and the plan then assigns a parked interdictor hull.
When the Soyuz is back, the pilot changes ship once its current hunt ends.

## Rollout and checks

- **Built:** rules 1, 2, 4 and 6, covered by `CorpCapturerHullTests` (rule 4 is `CorpStrike.SoloCaptureByStrength`, applied in the worker's `SoloHuntAffordable`).
- **Next live check:** a capture pilot in a walking interdictor logs no "Strike calls paused" line, calls no grid
  strike, and the developer feedback file shows no rule overrides from its brain for these rules.
- **Design, in order (user-approved 2026-12-06):** rule 3 (guarded targets), then rule 5 (refuge list). Each needs its own
  tests against `CorpStrike.Plan` and the flee routine before it goes live.

## Open questions

- Resolved 2026-12-06: the sheet's "TransWarp Drive: No" means no drive is FITTED, not that the hull cannot take one (05 bought
  a drive for the captured interdictor at the Emporium, 130,000). `WalksOnly` is false once a drive is fitted to the ship flown;
  the walking tactics are a fallback for the time before the drive is bought, or a hull the Emporium refuses.
- Whether the interdictor should stay on while a walking hull travels. Today it is switched on for the hunt and off for
  other work.
