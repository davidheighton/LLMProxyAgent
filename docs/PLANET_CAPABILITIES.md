# Planets: what the game and the TWX scripts offer, and what the bot does

Status 2026-12-07 (user: planetary shielding is available on several planets, planetary TransWarp has been for some time;
learn to move, shield and arm planets as the scripts do). Sources: `LLMProxyScripts/GAME_INSTRUCTIONS.md`, `GAME_MENUS.md`,
`ROLE_CATALOG.md`, and the scripts under `planet-citadel/`, `combat-defense/`, `navigation-grid/`, `trading-cashing/`.

## The game's planet and citadel screens

- Planet command: A take all, C enter citadel, D display, M military levels, O claim, P population, S colonists, T take/leave
  product, Z destroy, Q leave.
- Citadel command: B transporter, C ship's computer, D traders here, E exchange ships, **G shield generator**, I info,
  **L quasar cannon R-level**, M military reaction, **N interdictor control (level 6)**, **P planetary TransWarp**, R remain,
  S scan sector, T treasury, U upgrade, V evict others, X corp menu.
- **G Shield Generator Control** (level 5 citadel): the ship's shields move to the planet at 10 ship shields per planetary shield.
  Stored shields defend the planet, stop photon missiles from disabling its defenses, and block scans of it.
- **L Quasar cannon**: a share of the planet's Fuel Ore per shot, set separately for the atmosphere and the sector. The sector
  share, if high, burns the whole fuel stock on one weak intruder.
- **N Interdictor** (level 6): a planet-held interdictor, the basis of the planet-capture tactic in `INTERDICTOR_TACTICS.md`.
- **P Planetary TransWarp**: moves the planet itself, using its Fuel Ore.

## Script families (what each does with planets)

| Family | Scripts | What it does |
| --- | --- | --- |
| Planet trading | `trading-cashing/oz-planet-trade-best.ts`, `oz-planet-trade-speed.ts`, `worldptrade.ts` | A citadel planet warps to ports and trades with the planetary trade agreement. Bot: `PlanetTrade` (built 2026-12-06). |
| Planet grid (pGrid) | `planet-citadel/pgrid2--pink-scripts3.ts`, `ls-pgridder06.ts`, `oz-planet-grid.ts`, `dny-simple-pgridder.ts`, `rin-quick-pgridder.ts`, `ram-pgrid-driver.ts` | The planet TransWarps sector to sector laying fighters (a grid) from the citadel, on its Fuel Ore. Bot: not built. |
| Planet hunting | `planet-citadel/fire-horse.ts`, `2shipclear.ts`, `1shipclearsupg.ts`, `ls-swat-v10.ts`, `oz-dend-pdrop.ts`, `ph-pdrop.ts`, `supgpdrop.ts`, `ls-limp-pdrop-3.ts` | The planet warps to a target sector next to two ships, drops fighters on it and clears it. `ls-limp-pdrop-3` tracks a limpet-tagged target and drops the planet on it. Bot: not built. |
| Planet photon | `oz-foton.ts`, `oz-flex-foton.ts`, `supgpwarpphoton.ts`, `ls-boton-v13.ts`, `navigation-grid/oz-anticipation-pwarp-*.ts` | Photon missiles with planet warps. Bot: no photons. |
| Home protection | `combat-defense/protect.ts`, `ls-surround-v2.ts`, `rin-surround.ts`, `pbot2*.ts` | A Fuel Ore planet and a long-range transport planet guard home: the planet warps to intruders. Bot: partly (`RunHomeDefense`). |
| Shielding | citadel `G`; `includes/refurb.ts`, `makeplanet.ts`, `combat.ts` (buy shields at a class-0 port), `ptorpsupg.ts` | Buy shields on the ship at a class-0 port or StarDock, move to a level-5 citadel, store them with G. Bot: ship shields only. |
| Colonising / building | `2-masscolonise`, `proecolonizer5.ts`, `pro-masscitbuilder-v09.ts`, `1-tcol`, `1-ecol` | Mass colonise, transport colonists, mass citadel upgrades. Bot: built. |
| Planet moves | `dny-planet-vacuum.ts`, `ls-planet-stripper-v103.ts`, `md-planetstripper.ts`, `al-planetsectorfigdump.ts` | Strip an enemy planet's stores, dump planet fighters into a sector. Bot: sector fighters only (`SetSectorFightersAsync`). |

## What the scripts show about shield handling (read 2026-12-07; compare with the captured G text)

- `planet-citadel/rin-loader.ts` and `navigation-grid/rin-figme.ts` (Rincrast's reloaders) drive the generator by keystrokes from
  the citadel: `g f<N> * q`. `g` opens Shield Generator Control, `f` takes planetary shields **from** the planet to the
  ship, `<N>` is the amount in planetary shields, `*` is Enter, `q` leaves the generator. The loader reads the ship's
  "Maximum Shields:16,000" from the computer's ship info (`c;`) and asks for `max / 10`, so a ship's shield bar refills to full
  from the planet's store without buying anything.
- The planet store is read from the planet display line "Planetary Defense Shielding Power Level = N" (`ls-swat-v10.ts`,
  `includes/planet.ts`); planet lists mark a shielded planet "<<<< SHIELDED".
- Ship shields are bought at StarDock or a class-0 port with "How many shield armor points do you want to buy (Max N)"
  (`ship-upgrades/ls-dock-shopper-v33.ts`, `ls-ore-v162.ts`, `intel-data/phx-stats.ts`): the bot's `BuyShieldPointsAsync`.
- Captured live 2026-12-07 (planet-shield-refill): the generator asks "Transfer To or From the Planetary Shield System (T/F) [T]?" (F takes from the planet, T stores; default T), then "How many shields (tens of shields) to transfer?". "It takes ten (10) ship shields to equal one (1) Planetary Shield." Farm 2 held 0, so every refill so far moved nothing; the refill now backs off 3 hours after an empty answer. Stocking the depot (buy ship shields, store with T) is the next step.
- Use this opens a new job: a planet as a **shield depot**. Fill a planet's generator once, then every member that lands
  at home takes planetary shields back to its ship (`g f<N>`) after a fight, instead of buying shields at a distant port.

## What the bot has

Planet land, citadel build and upgrade, population moves, colonist runs, product moves, fighters on and off, treasury
transfers, military reaction, transporter order, the planetary trade agreement, planetary TransWarp (`PlanetaryTransWarpAsync`),
the sell-off and the planet trade, ship shields from the Emporium. Missing: shield generator (G), quasar cannon (L),
interdictor control (N), planet scan (S), planet-based hunting, planet grid, planet photon.

## Roadmap (each step is its own check)

1. **Capture** (built, deployed with this change): the CEO reads G, N and P once at Farm 2 with every answer left at its
   default. The lines go to the developer feedback file as `planet-menu-capture`. Marker:
   `%LOCALAPPDATA%\LLMSurvivingProxyAgent\feedback\planet-menus-captured.flag`.
2. **Planet shielding**: buy ship shields at a class-0 port, store them on the citadel planets with G (10:1). Order: the
   planets the corp built last and the home planets first. Needs the captured G prompts for the store key. Then a
   **shield refill** from the home planet (`g f<N>`, known from the Rin scripts) for members back from a fight.
3. **Quasar cannon levels**: set L to a share of the planet's Fuel Ore that cannot burn the whole stock.
4. **Planet hunting**: the planet warps to a strike's staging sector beside two ships (`fire-horse.ts`), as a third striker.
5. **Planet grid**: the Fuel Ore planets lay fighter grid with planetary TransWarp.
