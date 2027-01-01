# Corp launcher

`Corp.ps1` starts, stops and watches a TradeWars corp from one place: its MTC agents and the episode harness that
runs them. It replaces the manual steps (start the brains, build, copy the build to a free `HarnessRunN` folder, fix
`config.twx`, reset two database tables, run the harness with the right options, then watch the logs).

```powershell
.\Corp.ps1            # menu
.\Corp.ps1 start      # start every member of the default corp that is not running, and watch them log in
.\Corp.ps1 status     # brains, harness, members, processes, last activity
.\Corp.ps1 stop       # maintenance hold, wait, close MTC
```

`Corp.bat` runs the same script, so you can double-click it for the menu or use it from `cmd`
(`Corp.bat start -Members 03`). The script runs on PowerShell 7 (`pwsh`) or Windows PowerShell 5.1.

## Quick start

1. Check that `corps.json` at the repository root describes your corp (see [corps.json](#corpsjson)). `corp-x` is
   already there.
2. Run `.\Corp.ps1 start`.
3. Wait for every member to show `in game`. If the corp has been offline for a long time, each member first replays
   every message it got while offline, one pause per screen. After a day offline that takes 6–7 minutes per member, and
   the watch shows the pause count rising.
4. Later, run `.\Corp.ps1 status` at any time, `.\Corp.ps1 logs -Follow` to stream activity, and `.\Corp.ps1 stop` to
   shut down safely.

## What `start` does

Each step prints `OK`, `..` (information), `!!` (warning) or `XX` (failure).

| Step | What happens | Why |
| --- | --- | --- |
| Members | Reads the batch's members and skips any that already have an MTC running (found by `--agent-id` on the MTC command line). | Starting a running member twice would put two sessions on one character. |
| Brains | `ollama` corps: checks that Ollama answers, starts `ollama serve` if it doesn't, and checks the corp's models are pulled. `llamacpp` corps: checks both llama-server ports and runs `tools\llamacpp\start-brains.ps1` if they are down. `lmstudio` corps: starts LM Studio's server if it is off, loads the corp's models with the context they need, and points the members at them. | Agents with no brains stall. |
| Build and stage | Builds `LLMControlCenter`, copies `bin\Debug\net10.0` to a **new** folder `LLMControlCenter\bin\Corp\<corp>-<yyyyMMdd-HHmmss>\`, and builds the harness straight into `...\harness\`. It then checks that the staged `MTC.exe` and `LLMSurvivingProxyAgent.Runtime.dll` match the build output. | A running MTC locks its folder, so each start needs its own copy. Copying into a folder that already exists nests the build one level down, and the old `MTC.exe` runs instead. This happened on 2026-12-04. |
| Shared MTC config | Checks `<ScriptsDirectory>` in `LLMControlCenter\config.twx` against the corp's `scriptsDirectory`, and fixes it when no MTC is running. | A wrong value makes World Trade fail with "approved WorldTrade script was not found". |
| Episodes | Runs `corp-reset`, which sets each starting member's harness episode to `Paused` and its trajectory episode to `PausedOutOfTurns`. | When MTC closes, it records the episode as Stopped, Error or Completed, and those can't be resumed. |
| Harness | Starts `harness resume --batch <batch> --team-id <team> --agents <members> --cleanup false --mtc <staged MTC.exe>`, hidden, logging to `%LOCALAPPDATA%\LLMSurvivingProxyAgent\corp\harness-<corp>-<time>.log`. | `--team-id` makes members play for the corp (TeamCorporation goal), and `--cleanup false` keeps their profiles. |
| Watch | Reads the activity log and shows each member's progress: `starting`, `logging in`, `message replay (N pauses)`, `login retry`, `in game` or `ended`. | Without this you can't tell a slow login from a stuck one. |

Old staged builds are removed afterwards. The newest `keepStagedBuilds` are kept, along with any build that an MTC or
harness is still running from.

## Actions

| Action | What it does |
| --- | --- |
| `menu` | Default. A numbered menu covering every action below. |
| `start` | The steps above, for every member (or those named in `-Members`) not already running. |
| `stop` | Posts a maintenance hold, waits `holdSeconds`, and for a whole-corp stop asks the matching console to undock the member windows before closing them. A partial stop leaves the console alone. Members still running after 30 s are terminated, then the harness is allowed to finish. |
| `restart` | `stop`, then `start`. |
| `status` | Brain health, harness processes for the batch, a member table (harness state, episode status, segments, age of last live update, sector, turns, credits, current goal or end reason), and each member's MTC process, build folder and last activity line. |
| `logs` | The last `-Tail` activity lines for the members. `-Follow` keeps streaming. |
| `callhome` | Posts a call home to the corp and waits (up to `-HomeMinutes`, default 25) until every running member has docked at its home. Members return to the settled base rather than following a temporary planet trade location. They stop World Trade, finish the current job (a planet trade, a tow, a swap), fly home and post `docked`. A trip to fetch a parked ship is dropped if nothing is in tow yet; a later yard scan picks it up again. A member already docked answers a new call home with a fresh `docked`. A trade chain returns home instead of adding another port. Members stay docked until `resume`, a close, or a restart; a restarted corp ignores a call home posted before it started. |
| `shutdown` | `callhome`, then closes MTC (no maintenance hold needed, the members are home). If anyone has not docked in time, the corp stays up and the script says who is missing, so no ship is left in space. |
| `resume` | Ends a call home without a restart: members go back to work. |
| `hold` | Posts a maintenance hold only: for `holdMinutes`, no member starts a hunt, patrol or strike call. |
| `brains` | Checks the corp's brains and starts them if they're down. |
| `list` | The corps in `corps.json`; `*` marks the default. |

When a call home times out, a successful process stop is **not** proof that
the ships docked. Check the member acknowledgments and preserve any
`planet-trade-away.txt` recovery marker. Its sector can be a search candidate,
not a confirmed location. Recovery uses the corporate list's planet number
(including rows with a `T` flag) and the numbered landing list, since different
planets can share a name.

## Options

| Option | Applies to | Meaning |
| --- | --- | --- |
| `-Corp <name>` | all | Corp from `corps.json`. Default: `defaultCorp`. |
| `-Members 02,04` | start, stop, restart, logs | Only these members, by ordinal (`02`, `2`) or agent id (`learner-e109e0-02`). Default: all. |
| `-NoBuild` | start | Don't build MTC. Stage the existing `bin\Debug\net10.0` build and the current harness tools. |
| `-ReuseStaged` | start | Use the newest staged build as it is: no build and no new staging folder. Fastest, but it won't include code changes. |
| `-SkipBrains` | start | Skip the brain check. |
| `-NoWait` | start | Return as soon as the harness is launched. |
| `-WaitMinutes 15` | start | How long to watch the logins. |
| `-ShowHarness` | start | Run the harness in its own console window instead of a hidden one that logs to a file. |
| `-NoHold` | stop, restart | Close MTC at once, without the maintenance hold. |
| `-HoldMinutes 3` | stop, hold | Hold length posted to the corp (1–30). Default: the corp's `holdMinutes`. |
| `-HoldSeconds 90` | stop, restart | Wait between posting the hold and closing MTC. Default: the corp's `holdSeconds`. |
| `-Tail 40`, `-Follow` | logs | Number of lines to show, and keep streaming. |
| `-DryRun` | all | Print what would change (builds, resets, hold posts, process starts and stops) without doing it. |
| `-Config <path>` | all | Another corps file. Default: `corps.json` beside the script. |

Examples:

```powershell
.\Corp.ps1 start -Members 03                 # start one member that dropped out
.\Corp.ps1 restart -Members 02,04 -ReuseStaged
.\Corp.ps1 stop -HoldSeconds 120              # longer wait for a Soyuz mid-hunt
.\Corp.ps1 start -DryRun                      # see what a start would do
.\Corp.ps1 logs -Members 01 -Follow
.\Corp.ps1 status -Corp corp-y
```

## corps.json

```json
{
  "defaultCorp": "corp-x",
  "brains": {
    "ollama":   { "endpoint": "http://127.0.0.1:11434", "executable": "%LOCALAPPDATA%\\Programs\\Ollama\\ollama.exe" },
    "lmstudio": { "executable": "%USERPROFILE%\\.lmstudio\\bin\\lms.exe", "port": 1234, "parallel": 4, "gpu": "max" },
    "llamacpp": { "serverPath": "...", "pilotModel": "...", "strategicModel": "...", "strategicDraftModel": "",
                  "pilotPort": 8081, "strategicPort": 8082, "parallel": 5,
                  "pilotContext": 8192, "strategicContext": 8192, "extraArgs": "-fa on --device CUDA0 --main-gpu 0" }
  },
  "corps": [
    {
      "name": "corp-x",
      "description": "Game X five-member corp (CEO 01, members 02-05).",
      "batch": "b20261115-0117-e109e0",
      "teamId": "corp-x",
      "parallel": 5,
      "brains": "ollama",
      "ollamaModels": [ "qwen3:0.6b", "qwen3:1.7b", "qwen3:4b" ],
      "memoryId": "veteran",
      "scriptsDirectory": "C:\\Projects\\TWBot\\LLMProxyScripts",
      "holdMinutes": 3,
      "holdSeconds": 90,
      "keepStagedBuilds": 3
    }
  ]
}
```

| Field | Meaning |
| --- | --- |
| `defaultCorp` | The corp used when `-Corp` is not given. |
| `brains.ollama` | Where Ollama answers, and the executable `start` runs as `ollama serve` when it doesn't. |
| `brains.llamacpp` | Settings passed to `tools\llamacpp\start-brains.ps1` for corps with `"brains": "llamacpp"`. `extraArgs` goes to both servers. `parallel` should be at least the number of members. |
| `brains.lmstudio` | LM Studio's command line (`lms`; the Bionic app uses the same one), the port to start its server on, and `--parallel` and `--gpu` for the models it loads. The members get the port the server reports, which can differ. |
| `name` | The corp's name in the launcher and in its staging folder names. |
| `batch` | The harness batch that holds the members' episodes. `harness status` lists all batches. |
| `teamId` | The corp channel id (`--team-id`). Members share avoids, threats, banking and holds on it. |
| `parallel` | Most members the harness runs at once. |
| `brains` | `ollama`, `lmstudio`, `llamacpp` or `none`. `lmstudio` chooses the backend: the launcher sets `Brains__*` variables that the members inherit. For `llamacpp` it only starts the servers, and you set those variables yourself. |
| `lmStudioModels` | The LM Studio model keys (`lms ls`) of the `pilot`, `reactive` and `strategic` brains; all three are required. The launcher loads each once, with 16,384 tokens of context, or 24,576 for the strategist. Loaded by hand, a model takes its full context: 262,144 tokens of it filled the GPU on 2026-12-28. A model that is already loaded is left as it is. |
| `ollamaModels` | Models that must be pulled before an Ollama corp starts. |
| `memoryId` | Playbook memory lineage passed as `--memory-id`. Leave it out for the harness default (`veteran`). |
| `scriptsDirectory` | The `<ScriptsDirectory>` value `config.twx` must hold. Leave it out to skip the check. |
| `wallClockMinutes` | How long one run lasts before the members end by themselves, wherever their ships are. Default 10080 (7 days), at most 28800. Read by `create` only: the batch keeps it. |
| `holdMinutes`, `holdSeconds` | Defaults for the maintenance hold before a stop. |
| `keepStagedBuilds` | How many staged builds to keep. |

### Running two corps at once

Each corp is independent: its own team id (bus, journal, feedback and state are filtered by team id), its own corp console
window (the launch hand-off folder is `console\<team id>`), and its own names in the game. Give each `corps.json` entry its
own `corpName` and `shipPrefix` (the second corp might be `"Halcyon Syndicate"` / `"HS"`): the corporation, its ships
("HS Nova 02") and its planets are then named differently, so neither corp can tell from names that the other is run by
the same program. Entries without them keep "Meridian Collective" / "MC". The launcher passes the team id and names to the
console, the harness and every member through `LLMCONTROL_TEAM_ID`, `LLMCONTROL_CORP_NAME` and `LLMCONTROL_CORP_PREFIX`.

`"playstyle": "evil"` makes every member lose alignment once it has joined the corporation (colonists dumped in space, one-fighter port
attacks), hunt good-ranked aliens instead of villains, and steal Equipment from ports. Leave it out to play the good side. Results are
journaled under `EvilPlay`.

```powershell
.\Corp.ps1 start -Corp corp-a
.\Corp.ps1 start -Corp corp-b
```

What the two corps still share is the machine: one Ollama (twelve members queue for the same models, so expect slower
turns), and the `memoryId` playbook (give each corp its own id if their lessons must not mix). Neither corp's agents are
told about the other: another corp's ships are simply other players in the game.

### Rival posture (how a corp treats the other corp)

The other corporation is just another player. The CEO's strategist switches the corp between three postures (`rivalPosture`
in its answer; the digest shows the one in force), and the choice goes on the corp bus as a `posture` post:

| Posture | Rival ships | Rival planets / home sector |
| --- | --- | --- |
| `defensive` (start) | only one that attacked us or our planets, when we have 1.5x its fighters | never |
| `opportunistic` | also one in our way when we have 3x its fighters | never |
| `war` | at 1.5x its fighters | at 2x its defenses |

Guardrails (`RivalDoctrine`): a change waits 30 minutes after the last; war is reached only from opportunistic and only with a
treasury of 50,000,000 or more, and the corp drops back from war at once below that; no posture fights with under 1,000
fighters. **Status:** ships and, under `war`, planets and guard fighters are built. `ReadSectorAliens` now also reads the sector display's "Traders" lines (name, `[corp]` tag,
fighters, hull) as `Rivals`. At a Command prompt, outside FedSpace, a combat-role ship (not an earner or colonizer) asks
`RivalDoctrine.MayEngage` about each rival that is not itself, not carrying our corp tag and not a corp mate; it must also pass the
usual loss-per-kill odds check. A rival counts as provoking when the server text named it firing on us in the last ten minutes. The
fight reuses the alien attack loop (`A`, answer `Y` to the target's "Attack <name>'s <ship>?" prompt only, kill-sized waves, no
capture), retries the same rival no sooner than ten minutes later, and is journaled and posted as `rival-fight`. **War on planets and fighters (built from the archive, to be refined in play):** every sector display a member sees is
checked for rival planets (names that are not ours) and rival guard fighters ("Fighters : N (belong to X)"); each sighting is a
`RivalSite`, shared on the bus as `rival-site` and kept 24 hours. Under `war` only, a combat-role fleet ship that can commit
20,000+ fighters (`PlanetAssaultMinimumFighters`, because a planet's own defenders are unknown until landing) takes one step per
two minutes: in a site with rival planets and no guard left it lands (`L`, the planet's number from the landing list) and fights
with the option/wave prompts, retreating (`R`) when our fighters drop under 2x theirs and leaving the planet if it lands
(`AssaultPlanetAsync`); otherwise it travels to a neighbour of the weakest known site (guards first by size, planets only when
`MayEngage` allows 2x the guard), arms an assault order (`ArmSectorAssault`) and steps in, and the fighter-encounter handler
fights ("A", waves of up to 1.5x their fighters + 100, at most six rounds, while we hold the order's ratio) instead of paying a toll
or retreating. The research behind it: `TW-MacroGuide.txt` (the attack order, "m <sector> z a <n>" lawnmowing, the Option
(A,D,I,R) prompt), `combat-defense/ls-invader.ts` (land and attack with a wave on arrival) and `dny-citkilla.ts` (the planet's
own cannon fires from the citadel, so a rival citadel can hit back). **Unverified guesses to check in play:** that the sector
display lists a rival's planets by name, the prompt a hostile planet shows on landing, and whether a landed ship needs the Atomic
Detonator "Z" to destroy a planet (it does not take one over; capturing a planet is not attempted). Watch the `rival-fight`
journal lines and the `Assaulted the planet ...` entries, whose last server lines show what the game really said.

**Planet Scanner (Hardware Emporium `F`, "Install Planet Scanner (Y/N)?"):** it shows a planet's creator, owner and military
defenses from the sector, before landing, and the manual lists it for planet invasions. A planet assault needs it: a war ship
without one travels to StarDock for it first, and the assault answers the scanner's "abort the landing?" question with yes when
the defenders it shows are too strong. The scanner also helps every planet role (colonizers, the CEO, yard roles), so every
ship buys it at StarDock once it has 150,000 credits to spare and no hull order waiting (50,000 for a war ship). It is
remembered per ship, so a restart costs one more visit at which the Emporium says the ship already has it. The snapshot has no
planet-scanner field yet (`ShipInfoParser` reads `PlanetScanner`; passing it into the snapshot would replace the memory).

### Adding a corp

A corp is a harness batch whose members play under one team id. Add an entry to `corps.json` with `name`, `teamId`, `baseProfile`,
`members`, `corpName` and `shipPrefix` and without `batch`, then create the characters:

```powershell
.\Corp.ps1 create -Corp <name>
```

It stages a build, opens the corp's console, lets each member log in and create its character, and writes the batch id into
`corps.json`. Add `-DryRun` first to see what it would do. Create one corp at a time.

Use a team id no earlier game used (`corp-a`, `corp-b`, `corp-x` and `corp-y` are taken): state files, the bus and the journal are kept per team id.
Before the first run, check that the server answers on the new host and port, and that the game letter in the base profile
matches. Do not restart the game server while the corp plays without a backup of its player data: a reset removes every
character, and the agents stop on login ("Login blocked: existing character not recognized") rather than create new ones.

The batch id also appears in `harness status`.

## Harness corp commands

The launcher calls these, and you can run them directly. They are part of `LLMSurvivingProxyAgent.Harness`.

```text
corp-status --batch <id> [--team-id <team>] [--agents 02,03] [--format text|json]
corp-reset  --batch <id> [--agents 02,03] [--force true]
corp-hold   --team-id <team> [--minutes 3]
resume      [--batch <id>] [--team-id <team>] [--agents 02,03] ...
```

- `corp-status`: one row per member. The `json` format is what the launcher reads.
- `corp-reset`: sets episodes back to Paused. Members the harness shows as Running are skipped unless you pass
  `--force true`. Only force it when that member's MTC is closed. The launcher checks this first.
- `corp-hold`: posts `maintenance` on the corp channel, which is what the agents act on. Before this command existed,
  you had to insert the row by hand.
- `resume --agents`: resumes only those members. Others stay as they are, so two harnesses can run different members
  of one batch.
- `resume --team-id`: runs members with the TeamCorporation goal, so a fully upgraded member doesn't end its episode
  at login.

## Troubleshooting

| You see | Cause and fix |
| --- | --- |
| A member stays in `message replay` for minutes | Normal after downtime: the game replays every deployed-fighter report while the member was offline, and restarts the replay on each new connection. The login allows up to 5,000 pauses. Wait for it. |
| `login retry ... exceeded its allowed pause count` | The staged build is older than the 5,000-pause fix. Run `start` without `-ReuseStaged` or `-NoBuild`. |
| `ended - Completed — The ship is fully upgraded` straight after login | The harness ran without `--team-id`. The launcher always passes it. If you started the harness by hand, add `--team-id`. |
| `ended - Error — Worker faulted: ... already ended` | The episode wasn't reset. `start` resets it; by hand, run `corp-reset --force true` once MTC is closed. |
| `ScriptsDirectory is '...'` warning | MTC was running when the launcher found the wrong value. Run `stop`, then `start`; the launcher fixes it while nothing is running. |
| `llama-server process(es) are running but this corp uses Ollama` | The llama.cpp servers hold GPU memory the Ollama models need. Close them if nothing else uses them: `Stop-Process -Name llama-server`. |
| Members can't connect after many restarts | Each login uses a TWGS node, and many restarts in a short time can use them all up. Restart the TWGS server, then `start`. Group code changes to restart less often. |
| A ship was destroyed after a restart | A ship left offline in deep space stays where it is. `stop` posts the hold and waits so no hunter is mid-jump. Use a longer `-HoldSeconds` when the Soyuz is hunting. |
| `The harness keeps running for the members still playing` | You stopped some members. The harness finishes once its other members end; to end everything, run `stop` with no `-Members`. |

## Files

| Path | Contents |
| --- | --- |
| `Corp.ps1`, `Corp.bat`, `corps.json` | The launcher and its configuration (repository root). |
| `LLMControlCenter\bin\Corp\<corp>-<time>\` | Staged MTC build, with the harness in `harness\`. |
| `LLMControlCenter\bin\Corp\_tools\harness\` | Harness copy for `status` and other commands before the first staged build. |
| `%LOCALAPPDATA%\LLMSurvivingProxyAgent\corp\` | Harness logs (`harness-<corp>-<time>.log`, `.err.log`) and build logs. |
| `%LOCALAPPDATA%\LLMSurvivingProxyAgent\activity\activity-<UTC date>.log` | Every agent's activity. The watch, `status` and `logs` read it. Times are UTC. |
| `%LOCALAPPDATA%\LLMSurvivingProxyAgent\trajectories.db` | Harness batches and episodes, trajectory episodes, LLM calls. |
| `%LOCALAPPDATA%\LLMSurvivingProxyAgent\games\<team id>\` | What the corp learned about its game: `feedback\` (including developer feedback) and `catalog\` (ship specs). |
| `%LOCALAPPDATA%\LLMSurvivingProxyAgent\agents.db` | Agents, the corp channel (`agent_team_messages`) and live member status (`agent_team_status`). |
| `LLMControlCenter\games\<profile> - <agent>\agent\events-<date>.jsonl` | Each member's raw game events. |
