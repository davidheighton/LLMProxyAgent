<#
.SYNOPSIS
  Starts, stops and watches a TradeWars corp (its MTC agents and the episode harness) from one place.

.DESCRIPTION
  Corp.ps1 does every step of a corp start in order. It checks the brains (Ollama, llama.cpp or LM Studio) and starts them if
  needed, builds MTC and the harness, stages the build in a fresh folder, checks the shared MTC config, puts the
  members' episodes back to Paused, starts the harness, and watches each member through the login message replay into
  the game. Stop posts a maintenance hold first, so no ship is mid-jump when its MTC closes.

  With no action it opens a menu. Corps are defined in corps.json beside this script. See docs\CORP_LAUNCHER.md.

.PARAMETER Action
  menu (default), start, stop, restart, status, logs, hold, brains, list.

.PARAMETER Corp
  Corp name from corps.json. Default: the file's defaultCorp.

.PARAMETER Members
  Only these members: ordinals or agent ids, e.g. -Members 02,04 or -Members learner-e109e0-03. Default: all.

.EXAMPLE
  .\Corp.ps1 start
  Starts every member of the default corp that is not already running, and watches them log in.

.EXAMPLE
  .\Corp.ps1 restart -Members 03 -NoBuild
  Holds, stops and restarts member 03 with the last staged build.

.EXAMPLE
  .\Corp.ps1 status
  Brains, harness, each member's process, episode state, live sector/credits/goal and last activity.
#>
[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [ValidateSet("menu", "start", "stop", "restart", "status", "logs", "hold", "callhome", "shutdown", "resume", "brains", "list", "create")]
    [string] $Action = "menu",
    [string] $Corp,
    [string[]] $Members,
    # start: skip the build and stage the existing LLMControlCenter\bin\Debug\net10.0 build.
    [switch] $NoBuild,
    # start: reuse the newest staged build as is (no build, no new staging folder).
    [switch] $ReuseStaged,
    # start: do not check or start the brains.
    [switch] $SkipBrains,
    # start: return as soon as the harness is launched instead of watching the logins.
    [switch] $NoWait,
    # start: open the harness in its own console window instead of logging to a file.
    [switch] $ShowHarness,
    # start: minutes to watch the logins. A day offline can mean a 6-7 minute message replay per member.
    [int] $WaitMinutes = 15,
    # stop: close MTC at once without the maintenance hold.
    [switch] $NoHold,
    # stop/hold: hold length posted to the corp (1-30). Default: the corp's holdMinutes.
    [int] $HoldMinutes = 0,
    # stop: seconds to wait after posting the hold before closing MTC. Default: the corp's holdSeconds.
    [int] $HoldSeconds = -1,
    # callhome/shutdown: minutes to wait for the members to dock at home before giving up.
    [int] $HomeMinutes = 25,
    # logs: lines to show; -Follow keeps streaming.
    [int] $Tail = 40,
    [switch] $Follow,
    # Show what would happen without changing anything.
    [switch] $DryRun,
    [string] $Config = (Join-Path $PSScriptRoot "corps.json")
)

$ErrorActionPreference = "Stop"
$script:BrainVariables = @()
$script:LmsLoadError = ""
Set-StrictMode -Version 2.0

$RepoRoot = $PSScriptRoot
$DataDir = Join-Path $env:LOCALAPPDATA "LLMSurvivingProxyAgent"
$ActivityDir = Join-Path $DataDir "activity"
$LauncherLogDir = Join-Path $DataDir "corp"
$MtcProject = Join-Path $RepoRoot "LLMControlCenter\LLMControlCenter.csproj"
$MtcBuildDir = Join-Path $RepoRoot "LLMControlCenter\bin\Debug\net10.0"
$HarnessProject = Join-Path $RepoRoot "LLMSurvivingProxyAgent\LLMSurvivingProxyAgent.Harness\LLMSurvivingProxyAgent.Harness.csproj"
$HarnessBuildDir = Join-Path $RepoRoot "LLMSurvivingProxyAgent\LLMSurvivingProxyAgent.Harness\bin\Debug\net10.0"
$StageRoot = Join-Path $RepoRoot "LLMControlCenter\bin\Corp"
$SharedConfig = Join-Path $RepoRoot "LLMControlCenter\config.twx"
$HarnessExeName = "LLMSurvivingProxyAgent.Harness.exe"

# ---------------------------------------------------------------------------------------------------------------------
# Output helpers
# ---------------------------------------------------------------------------------------------------------------------

function Write-Step([string] $Text) { Write-Host ""; Write-Host "== $Text" -ForegroundColor Cyan }
function Write-Ok([string] $Text) { Write-Host "   OK   $Text" -ForegroundColor Green }
function Write-Note([string] $Text) { Write-Host "   ..   $Text" }
function Write-Warn([string] $Text) { Write-Host "   !!   $Text" -ForegroundColor Yellow }
function Write-Fail([string] $Text) { Write-Host "   XX   $Text" -ForegroundColor Red }

function Invoke-Change([string] $What, [scriptblock] $Do) {
    if ($DryRun) { Write-Note "[dry run] would $What"; return $null }
    & $Do
}

# ---------------------------------------------------------------------------------------------------------------------
# Configuration
# ---------------------------------------------------------------------------------------------------------------------

function Expand([string] $Path) { if ($Path) { [Environment]::ExpandEnvironmentVariables($Path) } else { $Path } }

function Get-Property($Object, [string] $Name, $Default) {
    if ($null -ne $Object -and $Object.PSObject.Properties.Name -contains $Name -and $null -ne $Object.$Name) { return $Object.$Name }
    return $Default
}

# The config text with one corp's batch set, and everything else as written; $null when that corp's entry cannot be changed safely.
# Only the text of the entry itself is edited: an entry without a batch once took the next corp's.
function Set-CorpBatchText([string] $Text, [string] $Name, [string] $Batch) {
    $starts = New-Object System.Collections.Stack
    $inString = $false
    for ($i = 0; $i -lt $Text.Length; $i++) {
        $c = $Text[$i]
        if ($inString) {
            if ($c -eq '\') { $i++ } elseif ($c -eq '"') { $inString = $false }
            continue
        }
        if ($c -eq '"') { $inString = $true }
        elseif ($c -eq '{') { $starts.Push($i) }
        elseif ($c -eq '}' -and $starts.Count -gt 0) {
            $start = $starts.Pop()
            $entry = $Text.Substring($start, $i - $start + 1)
            try { $parsed = $entry | ConvertFrom-Json } catch { continue }
            if ((Get-Property $parsed "name" "") -ne $Name) { continue }
            $value = '"' + $Batch + '"'
            $batchField = [regex] '("batch"\s*:\s*)(?:"[^"]*"|null)'
            $nameField = [regex] '(?<line>(?<indent>[ \t]*)"name"\s*:\s*"(?:[^"\\]|\\.)*")'
            if ($batchField.IsMatch($entry)) { $changed = $batchField.Replace($entry, ('${1}' + $value), 1) }
            else {
                $newline = if ($Text.Contains("`r`n")) { "`r`n" } else { "`n" }
                $changed = $nameField.Replace($entry, ('${line},' + $newline + '${indent}"batch": ' + $value), 1)
            }
            $result = $Text.Substring(0, $start) + $changed + $Text.Substring($i + 1)
            # Checked before it is written: the right corp has the batch.
            try { $check = @(($result | ConvertFrom-Json).corps | Where-Object { $_.name -eq $Name }) } catch { return $null }
            if ($check.Count -eq 1 -and (Get-Property $check[0] "batch" "") -eq $Batch) { return $result }
            return $null
        }
    }
    return $null
}

function Read-CorpConfig {
    if (-not (Test-Path $Config)) { throw "Corp config not found: $Config (see docs\CORP_LAUNCHER.md)." }
    $file = Get-Content $Config -Raw | ConvertFrom-Json
    $name = if ($Corp) { $Corp } else { Get-Property $file "defaultCorp" $null }
    $entry = @($file.corps | Where-Object { $_.name -eq $name })
    if ($entry.Count -eq 0) {
        throw "Corp '$name' is not in $Config. Corps: $((@($file.corps) | ForEach-Object { $_.name }) -join ', ')."
    }
    [pscustomobject]@{
        File             = $file
        Name             = $entry[0].name
        Description      = Get-Property $entry[0] "description" ""
        Batch            = Get-Property $entry[0] "batch" ""
        BaseProfile      = Expand (Get-Property $entry[0] "baseProfile" "")
        MemberCount      = [int](Get-Property $entry[0] "members" 6)
        TeamId           = Get-Property $entry[0] "teamId" $entry[0].name
        Parallel         = [int](Get-Property $entry[0] "parallel" 5)
        Brains           = Get-Property $entry[0] "brains" "ollama"
        OllamaModels     = @(Get-Property $entry[0] "ollamaModels" @())
        LmStudioModels   = Get-Property $entry[0] "lmStudioModels" $null
        MemoryId         = Get-Property $entry[0] "memoryId" ""
        CorpName         = Get-Property $entry[0] "corpName" ""
        ShipPrefix       = Get-Property $entry[0] "shipPrefix" ""
        Playstyle        = Get-Property $entry[0] "playstyle" ""
        ScriptsDirectory = Expand (Get-Property $entry[0] "scriptsDirectory" "")
        HoldMinutes      = [int](Get-Property $entry[0] "holdMinutes" 3)
        HoldSeconds      = [int](Get-Property $entry[0] "holdSeconds" 90)
        KeepStaged       = [int](Get-Property $entry[0] "keepStagedBuilds" 3)
        # A run used to end after 10 hours: on 2026-12-25 both corps stopped by themselves within 17 minutes, four ships in open space.
        # The batch keeps the value, so every later start uses it. At most 20 days: the harness's timer holds no more than 24.
        WallClockMinutes = [Math]::Min([int](Get-Property $entry[0] "wallClockMinutes" 10080), 28800)
    }
}

# ---------------------------------------------------------------------------------------------------------------------
# Harness CLI
# ---------------------------------------------------------------------------------------------------------------------

function Get-HarnessExe {
    # The newest staged harness, else a private copy in Corp\_tools. Never the build output in bin\Debug: a harness
    # started by hand runs from there, which locks it against rebuilds and can leave it older than the launcher.
    $staged = Get-ChildItem $StageRoot -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '-\d{8}-\d{6}$' } |
        Sort-Object LastWriteTime -Descending |
        ForEach-Object { Join-Path $_.FullName "harness\$HarnessExeName" } |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($staged) { return $staged }
    $tool = Join-Path $StageRoot "_tools\harness\$HarnessExeName"
    if (-not (Test-Path $tool)) {
        Write-Note "Building the harness tools into $(Split-Path $tool) (first run only)..."
        New-Item -ItemType Directory -Force -Path $LauncherLogDir | Out-Null
        Invoke-Build $HarnessProject @("-o", (Split-Path $tool))
    }
    return $tool
}

function Invoke-Harness([string[]] $Arguments, [switch] $Quiet) {
    $exe = Get-HarnessExe
    Push-Location $RepoRoot
    try { $output = & $exe @Arguments 2>&1; $code = $LASTEXITCODE } finally { Pop-Location }
    if (-not $Quiet) { $output | ForEach-Object { Write-Host "   $_" } }
    [pscustomobject]@{ ExitCode = $code; Output = @($output | ForEach-Object { "$_" }) }
}

function Get-MemberStatus($CorpConfig) {
    $result = Invoke-Harness @("corp-status", "--batch", $CorpConfig.Batch, "--team-id", $CorpConfig.TeamId, "--format", "json") -Quiet
    if ($result.ExitCode -ne 0) { throw "corp-status failed: $($result.Output -join ' ')" }
    @(($result.Output -join "`n") | ConvertFrom-Json)
}

function Select-Members($AllMembers) {
    if (-not $Members -or $Members.Count -eq 0) { return @($AllMembers) }
    $tokens = @($Members | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $picked = @()
    foreach ($token in $tokens) {
        $match = @($AllMembers | Where-Object { $_.AgentId -eq $token -or $_.AgentId.EndsWith("-$token") -or "$($_.Ordinal)" -eq $token.TrimStart("0") })
        if ($match.Count -eq 0) { throw "No member matches '$token'. Members: $(($AllMembers | ForEach-Object { $_.AgentId }) -join ', ')." }
        $picked += $match
    }
    @($picked | Sort-Object Ordinal -Unique)
}

# ---------------------------------------------------------------------------------------------------------------------
# Processes
# ---------------------------------------------------------------------------------------------------------------------

function Get-MtcProcesses {
    @(Get-CimInstance Win32_Process -Filter "Name='MTC.exe'" -ErrorAction SilentlyContinue | ForEach-Object {
        $agent = if ($_.CommandLine -match '--agent-id\s+"?([^"\s]+)') { $Matches[1] } else { $null }
        [pscustomobject]@{ ProcessId = $_.ProcessId; AgentId = $agent; Path = $_.ExecutablePath; Started = $_.CreationDate }
    })
}

# The corp console: one MTC window that hosts every member's session docked in it. The harness hands it each member's launch.
# Everything a corp starts (its console, the harness and every member) inherits these, so two corps on one machine stay
# apart: each has its own console folder, and each names its corporation, ships and planets differently in the game.
function Set-CorpEnvironment($CorpConfig) {
    $env:LLMCONTROL_TEAM_ID = $CorpConfig.TeamId
    $env:LLMCONTROL_CORP_NAME = $CorpConfig.CorpName
    $env:LLMCONTROL_CORP_PREFIX = $CorpConfig.ShipPrefix
    # "evil" makes the members turn evil and steal (user, 2026-12-28); empty plays the good side.
    $env:LLMCONTROL_PLAYSTYLE = $CorpConfig.Playstyle
    $env:LLMCONTROL_TEAM_SIZE = $CorpConfig.MemberCount
}

function Start-CorpConsole([string] $MtcPath, [string] $TeamId = "") {
    $teamFolder = if ($TeamId) { ($TeamId -replace '[^A-Za-z0-9_-]', '_') } else { "" }
    $readyFile = Join-Path (Join-Path $env:LOCALAPPDATA "LLMSurvivingProxyAgent\console") (Join-Path $teamFolder "ready.json")
    if (Test-Path $readyFile) {
        try {
            $ready = Get-Content $readyFile -Raw | ConvertFrom-Json
            if (Get-Process -Id $ready.processId -ErrorAction SilentlyContinue) {
                # The console spawns every member's MTC from its own executable, so a console left open from an older build
                # would run the members on that build (observed 2026-12-05 14:45: the restart staged 144456 but the members ran
                # 130036's MTC.exe through the console still open from 13:01). Close it unless it runs this build.
                $running = (Get-CimInstance Win32_Process -Filter "ProcessId=$($ready.processId)" -ErrorAction SilentlyContinue).ExecutablePath
                if ($running -and ($running -ieq $MtcPath)) { Write-Ok "Corp console already open (pid $($ready.processId)) on this build."; return }
                Write-Note "Corp console pid $($ready.processId) runs $running, not ${MtcPath}: closing it so the members start on this build."
                Stop-Process -Id $ready.processId -Force -ErrorAction SilentlyContinue
                Start-Sleep -Seconds 2
            }
        } catch { }
    }
    Write-Step "Corp console"
    $launchedAt = (Get-Date).ToUniversalTime()
    # The console hosts the corp status page (/corp), which reads its team from this variable and otherwise shows the
    # previous game's corp-x (user, 2026-12-18: the page showed the last game's stats).
    if ($TeamId) { $env:LLMCONTROL_TEAM_ID = $TeamId }
    $null = Start-Process -FilePath $MtcPath -ArgumentList "--corp-console" -WorkingDirectory (Split-Path $MtcPath)
    # The console announces itself in ready.json: take the newest announcement that is still a running process. (The pid
    # Start-Process returns is not always the window's own process, so it is not matched exactly.)
    $deadline = (Get-Date).AddSeconds(60)
    while ((Get-Date) -lt $deadline) {
        if (Test-Path $readyFile) {
            try {
                $ready = Get-Content $readyFile -Raw | ConvertFrom-Json
                $announced = [DateTimeOffset]::Parse($ready.at).UtcDateTime
                if ($announced -ge $launchedAt.AddSeconds(-5) -and (Get-Process -Id $ready.processId -ErrorAction SilentlyContinue)) {
                    Write-Ok "Corp console open (pid $($ready.processId))."
                    return
                }
            } catch { }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "The corp console did not start within 60 seconds."
}

function Get-HarnessProcesses([string] $Batch) {
    @(Get-CimInstance Win32_Process -Filter "Name='$HarnessExeName'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -match [regex]::Escape($Batch) } |
        ForEach-Object { [pscustomobject]@{ ProcessId = $_.ProcessId; Path = $_.ExecutablePath; CommandLine = $_.CommandLine } })
}

# ---------------------------------------------------------------------------------------------------------------------
# Brains
# ---------------------------------------------------------------------------------------------------------------------

function Test-Url([string] $Url, [int] $TimeoutSeconds = 3) {
    try { (Invoke-WebRequest -UseBasicParsing -TimeoutSec $TimeoutSeconds $Url).StatusCode -eq 200 } catch { $false }
}

# One JSON answer of the lms command line; $null when it gives none.
function Invoke-LmsJson([string] $Exe, [string[]] $Arguments) {
    try { (& $Exe @Arguments --json 2>$null | Out-String).Trim() | ConvertFrom-Json } catch { $null }
}

function Get-LmsPath($CorpConfig) {
    $settings = Get-Property (Get-Property $CorpConfig.File "brains" $null) "lmstudio" $null
    Expand (Get-Property $settings "executable" "%USERPROFILE%\.lmstudio\bin\lms.exe")
}

# The three brains' LM Studio models with the context each needs: pilot prompts reach 10,000 tokens, strategic reviews 20,000.
function Get-LmStudioBrains($CorpConfig) {
    $models = $CorpConfig.LmStudioModels
    foreach ($brain in @(@("Pilot", 16384), @("Reactive", 16384), @("Strategic", 24576))) {
        $model = Get-Property $models $brain[0].ToLowerInvariant() ""
        if (-not $model) { throw "Corp '$($CorpConfig.Name)' uses LM Studio but lmStudioModels names no $($brain[0].ToLowerInvariant()) model." }
        [pscustomobject]@{ Brain = $brain[0]; Model = $model; Context = $brain[1] }
    }
}

# Starts LM Studio's server and loads the corp's models. Models are loaded here rather than on first use: LM Studio's own
# default is the model's full context, and 262,144 tokens of it took 7.7 GB for a 3.4 GB model (2026-12-28).
function Confirm-LmStudio($CorpConfig, [switch] $CheckOnly) {
    $settings = Get-Property (Get-Property $CorpConfig.File "brains" $null) "lmstudio" $null
    $brains = @(Get-LmStudioBrains $CorpConfig)
    $lms = Get-LmsPath $CorpConfig
    if (-not (Test-Path $lms)) { Write-Fail "LM Studio's lms.exe was not found at $lms. Open LM Studio or Bionic once, or set brains.lmstudio.executable."; return $false }

    $status = Invoke-LmsJson $lms @("server", "status")
    if (-not (Get-Property $status "running" $false)) {
        if ($CheckOnly) { Write-Fail "LM Studio's server is off."; return $false }
        $port = [int](Get-Property $settings "port" 1234)
        Invoke-Change "start LM Studio's server" { & $lms server start --port $port 2>&1 | Out-Null }
        if ($DryRun) { return $true }
        $status = Invoke-LmsJson $lms @("server", "status")
        if (-not (Get-Property $status "running" $false)) { Write-Fail "LM Studio's server did not start."; return $false }
    }
    $endpoint = "http://127.0.0.1:$($status.port)"
    if (-not (Test-Url "$endpoint/v1/models" 10)) { Write-Fail "LM Studio says it runs at $endpoint but does not answer there."; return $false }
    Write-Ok "LM Studio is answering at $endpoint."

    $have = @(Invoke-LmsJson $lms @("ls") | ForEach-Object { $_ } | ForEach-Object { $_.modelKey })
    $missing = @($brains | ForEach-Object { $_.Model } | Select-Object -Unique | Where-Object { $have -notcontains $_ })
    if ($missing.Count -gt 0) { Write-Fail "LM Studio models missing: $($missing -join ', '). It has: $($have -join ', ')."; return $false }

    # Models that Ollama keeps loaded take the GPU memory these need.
    $ollama = Get-Property (Get-Property $CorpConfig.File "brains" $null) "ollama" $null
    $ollamaEndpoint = (Get-Property $ollama "endpoint" "http://127.0.0.1:11434").TrimEnd("/")
    try {
        $held = @((Invoke-RestMethod "$ollamaEndpoint/api/ps" -TimeoutSec 3).models | Where-Object { $_.size_vram -gt 0 })
        if ($held.Count -gt 0) {
            Write-Warn ("Ollama holds {0:N1} GB of GPU memory with {1}. Free it with: ollama stop <model>" -f (($held | Measure-Object size_vram -Sum).Sum / 1GB), (($held | ForEach-Object { $_.name }) -join ", "))
        }
    } catch { }

    $loaded = @(Invoke-LmsJson $lms @("ps") | ForEach-Object { $_ })
    foreach ($group in ($brains | Group-Object Model)) {
        $model = $group.Name
        $context = ($group.Group | Measure-Object Context -Maximum).Maximum
        $roles = ($group.Group | ForEach-Object { $_.Brain.ToLowerInvariant() }) -join ", "
        $instance = $loaded | Where-Object { $_.identifier -eq $model } | Select-Object -First 1
        if ($instance) {
            if ($instance.contextLength -lt $context) {
                Write-Fail "$model is loaded with a context of $($instance.contextLength) tokens; $roles needs $context. Unload it (lms unload $model) and try again."
                return $false
            }
            if ($instance.contextLength -gt 2 * $context) {
                Write-Warn "$model is loaded with a context of $($instance.contextLength) tokens and needs $context; the rest is wasted GPU memory. To fix: lms unload $model, then start again."
            }
            Write-Ok "$model is loaded for $roles."
            continue
        }
        if ($CheckOnly) { Write-Fail "$model ($roles) is not loaded."; return $false }
        $arguments = @("load", $model, "--identifier", $model, "--context-length", $context,
            "--parallel", [int](Get-Property $settings "parallel" 4), "--gpu", (Get-Property $settings "gpu" "max"), "-y")
        Invoke-Change "load $model for $roles with a context of $context tokens" {
            $output = & $lms @arguments 2>&1 | Out-String
            $script:LmsLoadError = if ($LASTEXITCODE -ne 0) { $output.Trim() } else { "" }
        }
        if (-not $DryRun -and $script:LmsLoadError) { Write-Fail "LM Studio could not load ${model}: $script:LmsLoadError"; return $false }
        if (-not $DryRun) { Write-Ok "$model loaded for $roles with a context of $context tokens." }
    }
    return $true
}

# The members read their brains from these variables, which the console and the harness inherit. Ollama is the default and
# needs none; what an earlier corp of this launcher run left is cleared.
function Set-BrainEnvironment($CorpConfig) {
    foreach ($name in @($script:BrainVariables)) { if ($name) { Remove-Item "Env:$name" -ErrorAction SilentlyContinue } }
    $script:BrainVariables = @()
    if ($CorpConfig.Brains -ne "lmstudio") { return }
    $settings = Get-Property (Get-Property $CorpConfig.File "brains" $null) "lmstudio" $null
    $status = Invoke-LmsJson (Get-LmsPath $CorpConfig) @("server", "status")
    # The port it reports, not the one asked for: asked to start, it came up on 1235 with 1234 in its settings (2026-12-28).
    $port = Get-Property $status "port" (Get-Property $settings "port" 1234)
    foreach ($brain in Get-LmStudioBrains $CorpConfig) {
        foreach ($pair in @(@("Backend", "LmStudio"), @("Model", $brain.Model), @("Endpoint", "http://127.0.0.1:$port/"))) {
            $name = "Brains__$($brain.Brain)__$($pair[0])"
            Set-Item "Env:$name" $pair[1]
            $script:BrainVariables += $name
        }
        Write-Note "$($brain.Brain) brain: LM Studio $($brain.Model) on port $port"
    }
}

# The harness writes the pilot's model into every agent, Ollama's qwen3:0.6b unless told otherwise.
function Get-PilotModelArguments($CorpConfig) {
    if ($CorpConfig.Brains -ne "lmstudio") { return @() }
    @("--pilot-model", (Get-LmStudioBrains $CorpConfig | Where-Object { $_.Brain -eq "Pilot" }).Model)
}

function Confirm-Brains($CorpConfig, [switch] $CheckOnly) {
    Write-Step "Brains ($($CorpConfig.Brains))"
    if ($CorpConfig.Brains -eq "ollama") {
        $ollama = Get-Property (Get-Property $CorpConfig.File "brains" $null) "ollama" $null
        $endpoint = (Get-Property $ollama "endpoint" "http://127.0.0.1:11434").TrimEnd("/")
        # Loaded multi-corp hosts can take over three seconds to list tags even while inference succeeds.
        if (-not (Test-Url "$endpoint/api/tags" 10)) {
            if ($CheckOnly) { Write-Fail "Ollama is not answering at $endpoint."; return $false }
            $exe = Expand (Get-Property $ollama "executable" "ollama")
            Invoke-Change "start '$exe serve'" { Start-Process -FilePath $exe -ArgumentList "serve" -WindowStyle Hidden | Out-Null }
            if (-not $DryRun) {
                $deadline = (Get-Date).AddSeconds(60)
                while (-not (Test-Url "$endpoint/api/tags" 10)) {
                    if ((Get-Date) -gt $deadline) { Write-Fail "Ollama did not start at $endpoint."; return $false }
                    Start-Sleep -Seconds 2
                }
            }
        }
        Write-Ok "Ollama is answering at $endpoint."
        if (-not $DryRun -or (Test-Url "$endpoint/api/tags" 10)) {
            $have = @((Invoke-RestMethod "$endpoint/api/tags").models | ForEach-Object { $_.name })
            $missing = @($CorpConfig.OllamaModels | Where-Object { $have -notcontains $_ -and $have -notcontains "$($_):latest" })
            if ($missing.Count -gt 0) { Write-Fail "Ollama models missing: $($missing -join ', '). Pull them: ollama pull <model>"; return $false }
            if ($CorpConfig.OllamaModels.Count -gt 0) { Write-Ok "Models present: $($CorpConfig.OllamaModels -join ', ')." }
        }
        # Ollama runs its own llama-server workers from its install folder; only others compete for the GPU.
        $llama = Get-Process llama-server -ErrorAction SilentlyContinue | Where-Object { $_.Path -notlike "*\Ollama\*" }
        if ($llama) { Write-Warn "$(@($llama).Count) llama-server process(es) are running but this corp uses Ollama: they hold GPU memory Ollama could use." }
        return $true
    }

    if ($CorpConfig.Brains -eq "llamacpp") {
        $llama = Get-Property (Get-Property $CorpConfig.File "brains" $null) "llamacpp" $null
        if ($null -eq $llama) { throw "corps.json has no brains.llamacpp section." }
        $ports = @([int](Get-Property $llama "pilotPort" 8081), [int](Get-Property $llama "strategicPort" 8082))
        $down = @($ports | Where-Object { -not (Test-Url "http://127.0.0.1:$_/health") })
        if ($down.Count -eq 0) { Write-Ok "llama.cpp brains healthy on ports $($ports -join ', ')."; return $true }
        if ($CheckOnly) { Write-Fail "llama.cpp brains not answering on port(s) $($down -join ', ')."; return $false }
        $script = Join-Path $RepoRoot "tools\llamacpp\start-brains.ps1"
        $extra = Get-Property $llama "extraArgs" ""
        $arguments = @{
            PilotModel       = Expand (Get-Property $llama "pilotModel" "")
            StrategicModel   = Expand (Get-Property $llama "strategicModel" "")
            ServerPath       = Expand (Get-Property $llama "serverPath" "llama-server")
            PilotPort        = $ports[0]
            StrategicPort    = $ports[1]
            Parallel         = [int](Get-Property $llama "parallel" 2)
            PilotContext     = [int](Get-Property $llama "pilotContext" 8192)
            StrategicContext = [int](Get-Property $llama "strategicContext" 16384)
            PilotExtraArgs   = $extra
            StrategicExtraArgs = $extra
        }
        $draft = Expand (Get-Property $llama "strategicDraftModel" "")
        if ($draft) { $arguments.StrategicDraftModel = $draft }
        Invoke-Change "run tools\llamacpp\start-brains.ps1" { & $script @arguments }
        return $true
    }

    if ($CorpConfig.Brains -eq "lmstudio") { return Confirm-LmStudio $CorpConfig -CheckOnly:$CheckOnly }

    if ($CorpConfig.Brains -eq "none") { Write-Note "Brain check disabled for this corp."; return $true }
    throw "Unknown brains '$($CorpConfig.Brains)' for corp $($CorpConfig.Name): use ollama, llamacpp, lmstudio or none."
}

# ---------------------------------------------------------------------------------------------------------------------
# Build and staging
# ---------------------------------------------------------------------------------------------------------------------

function Invoke-Build([string] $Project, [string[]] $Extra) {
    $log = Join-Path $LauncherLogDir ("build-" + [IO.Path]::GetFileNameWithoutExtension($Project) + ".log")
    $output = & dotnet build $Project -nologo -v:minimal @Extra 2>&1
    $output | Set-Content $log
    $errors = @($output | Where-Object { "$_" -match ": error " } | Select-Object -Unique)
    if ($LASTEXITCODE -ne 0 -or $errors.Count -gt 0) {
        $errors | Select-Object -First 10 | ForEach-Object { Write-Fail "$_" }
        throw "Build of $([IO.Path]::GetFileName($Project)) failed; full log: $log"
    }
    Write-Ok "Built $([IO.Path]::GetFileName($Project))."
}

function New-StagedBuild($CorpConfig) {
    Write-Step "Build and stage"
    New-Item -ItemType Directory -Force -Path $LauncherLogDir, $StageRoot | Out-Null
    $stage = Join-Path $StageRoot ("{0}-{1:yyyyMMdd-HHmmss}" -f $CorpConfig.Name, (Get-Date))
    if ($DryRun) { Write-Note "[dry run] would build and stage into $stage"; return $stage }

    if (-not $NoBuild) {
        Invoke-Build $MtcProject @()
    } else {
        Write-Note "Skipping the build (-NoBuild): staging the existing $MtcBuildDir."
    }
    # A fresh, never-used folder: copying into an existing one nests the build and runs the old MTC.exe.
    if (Test-Path $stage) { throw "Staging folder already exists: $stage" }
    Copy-Item $MtcBuildDir $stage -Recurse
    # The harness builds straight into the stage, so a running harness never locks the build.
    if (-not $NoBuild) {
        Invoke-Build $HarnessProject @("-o", (Join-Path $stage "harness"))
    } else {
        Copy-Item (Split-Path (Get-HarnessExe)) (Join-Path $stage "harness") -Recurse
    }

    foreach ($file in @("MTC.exe", "LLMSurvivingProxyAgent.Runtime.dll")) {
        $source = Get-Item (Join-Path $MtcBuildDir $file)
        $copy = Get-Item (Join-Path $stage $file)
        if ($source.LastWriteTimeUtc -ne $copy.LastWriteTimeUtc -or $source.Length -ne $copy.Length) {
            throw "Staged $file does not match the build output; staging failed."
        }
    }
    $runtime = Get-Item (Join-Path $stage "LLMSurvivingProxyAgent.Runtime.dll")
    Write-Ok "Staged $stage (Runtime built $($runtime.LastWriteTime.ToString('yyyy-MM-dd HH:mm')))."
    return $stage
}

function Get-NewestStage($CorpConfig) {
    Get-ChildItem $StageRoot -Directory -Filter "$($CorpConfig.Name)-*" -ErrorAction SilentlyContinue |
        Where-Object { Test-Path (Join-Path $_.FullName "MTC.exe") } |
        Sort-Object Name -Descending | Select-Object -First 1 -ExpandProperty FullName
}

function Remove-OldStages($CorpConfig) {
    $inUse = @((Get-MtcProcesses) | ForEach-Object { $_.Path }) + @((Get-CimInstance Win32_Process -Filter "Name='$HarnessExeName'" -ErrorAction SilentlyContinue) | ForEach-Object { $_.ExecutablePath })
    $stages = @(Get-ChildItem $StageRoot -Directory -Filter "$($CorpConfig.Name)-*" -ErrorAction SilentlyContinue | Sort-Object Name -Descending)
    foreach ($old in ($stages | Select-Object -Skip $CorpConfig.KeepStaged)) {
        if (@($inUse | Where-Object { $_ -and $_.StartsWith($old.FullName, [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) { continue }
        Invoke-Change "remove old staged build $($old.Name)" {
            Remove-Item $old.FullName -Recurse -Force -ErrorAction SilentlyContinue
            Write-Note "Removed old staged build $($old.Name)."
        }
    }
}

# ---------------------------------------------------------------------------------------------------------------------
# Shared MTC config
# ---------------------------------------------------------------------------------------------------------------------

function Confirm-SharedConfig($CorpConfig) {
    Write-Step "Shared MTC config"
    if (-not $CorpConfig.ScriptsDirectory) { Write-Note "No scriptsDirectory set for this corp; not checked."; return }
    if (-not (Test-Path $SharedConfig)) { Write-Warn "$SharedConfig not found; MTC will create it."; return }
    $text = Get-Content $SharedConfig -Raw
    if ($text -match "<ScriptsDirectory>([^<]*)</ScriptsDirectory>" -and $Matches[1] -eq $CorpConfig.ScriptsDirectory) {
        Write-Ok "ScriptsDirectory is $($CorpConfig.ScriptsDirectory)."
        return
    }
    $current = if ($text -match "<ScriptsDirectory>([^<]*)</ScriptsDirectory>") { $Matches[1] } else { "(missing)" }
    if (@(Get-MtcProcesses).Count -gt 0) {
        Write-Warn "ScriptsDirectory is '$current', not '$($CorpConfig.ScriptsDirectory)'. MTC is running and would write its own value back: stop the corp, then start again to fix it."
        return
    }
    Invoke-Change "set ScriptsDirectory to $($CorpConfig.ScriptsDirectory)" {
        $fixed = $text -replace "<ScriptsDirectory>[^<]*</ScriptsDirectory>", "<ScriptsDirectory>$($CorpConfig.ScriptsDirectory)</ScriptsDirectory>"
        Set-Content -Path $SharedConfig -Value $fixed -NoNewline -Encoding UTF8
        Write-Ok "Fixed ScriptsDirectory: '$current' -> '$($CorpConfig.ScriptsDirectory)'."
    }
}

# ---------------------------------------------------------------------------------------------------------------------
# Activity log watching
# ---------------------------------------------------------------------------------------------------------------------

function Get-ActivityLogPath([datetime] $UtcDate) { Join-Path $ActivityDir ("activity-{0:yyyyMMdd}.log" -f $UtcDate) }

function Read-NewLines([string] $Path, [ref] $Offset) {
    if (-not (Test-Path $Path)) { return @() }
    $stream = [IO.File]::Open($Path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
    try {
        if ($Offset.Value -gt $stream.Length) { $Offset.Value = 0 }
        $null = $stream.Seek($Offset.Value, [IO.SeekOrigin]::Begin)
        $reader = New-Object IO.StreamReader($stream)
        $text = $reader.ReadToEnd()
        $Offset.Value = $stream.Position
    } finally { $stream.Dispose() }
    if (-not $text) { return @() }
    @($text -split "`r?`n" | Where-Object { $_ })
}

function Read-TailLines([string] $Path, [int] $Bytes = 4MB) {
    if (-not (Test-Path $Path)) { return @() }
    $length = (Get-Item $Path).Length
    $offset = [long][Math]::Max(0, $length - $Bytes)
    @(Read-NewLines $Path ([ref] $offset))
}

function Watch-Logins($CorpConfig, [string[]] $AgentIds, [hashtable] $Offsets) {
    Write-Step "Watching logins (up to $WaitMinutes min; Ctrl+C stops watching, not the corp)"
    Write-Note "After long downtime each member replays every offline message at login: expect several minutes of pauses."
    $state = @{}
    foreach ($agent in $AgentIds) { $state[$agent] = [pscustomobject]@{ Stage = "starting"; Pauses = 0; Blocks = 0; Detail = "" } }
    $deadline = (Get-Date).AddMinutes($WaitMinutes)
    $lastPrint = ""
    while ((Get-Date) -lt $deadline) {
        foreach ($path in @($Offsets.Keys)) {
            $offset = [long]$Offsets[$path]
            $lines = Read-NewLines $path ([ref] $offset)
            $Offsets[$path] = $offset
            foreach ($line in $lines) {
                if ($line -notmatch '\[(?<agent>[^\]]+)\]\s(?<text>.*)$') { continue }
                $agent = $Matches.agent; $text = $Matches.text
                if (-not $state.ContainsKey($agent)) { continue }
                $s = $state[$agent]
                if ($s.Stage -in @("in game", "ended")) { continue }
                if ($text -match "^Submitted Pause input") { $s.Pauses++; $s.Stage = "message replay" }
                elseif ($text -match "^Submitted (\w+) input") { if ($s.Stage -eq "starting") { $s.Stage = "logging in" } }
                elseif ($text -match "^Login blocked: (.*)") { $s.Blocks++; $s.Stage = "login retry"; $s.Detail = $Matches[1] }
                elseif ($text -match "^Episode ended: (.*)") { $s.Stage = "ended"; $s.Detail = $Matches[1] }
                elseif ($text -match "^Decision received \| action=(\S+)") { $s.Stage = "in game"; $s.Detail = "first action $($Matches[1])" }
            }
        }
        $summary = ($AgentIds | ForEach-Object {
            $s = $state[$_]
            $extra = if ($s.Stage -eq "message replay") { " ($($s.Pauses) pauses)" } elseif ($s.Stage -eq "login retry") { " (x$($s.Blocks): $($s.Detail))" } elseif ($s.Detail) { " - $($s.Detail)" } else { "" }
            "   {0,-20} {1}{2}" -f $_, $s.Stage, $extra
        }) -join "`n"
        if ($summary -ne $lastPrint) {
            Write-Host ("   [{0:HH:mm:ss}]" -f (Get-Date)) -ForegroundColor DarkGray
            Write-Host $summary
            $lastPrint = $summary
        }
        if (@($AgentIds | Where-Object { $state[$_].Stage -notin @("in game", "ended") }).Count -eq 0) { break }
        Start-Sleep -Seconds 5
        $today = Get-ActivityLogPath ([datetime]::UtcNow)
        if (-not $Offsets.ContainsKey($today)) { $Offsets[$today] = [long]0 }
    }

    $inGame = @($AgentIds | Where-Object { $state[$_].Stage -eq "in game" })
    $ended = @($AgentIds | Where-Object { $state[$_].Stage -eq "ended" })
    $waiting = @($AgentIds | Where-Object { $state[$_].Stage -notin @("in game", "ended") })
    Write-Host ""
    if ($inGame.Count) { Write-Ok "In game: $($inGame -join ', ')." }
    foreach ($agent in $ended) { Write-Fail "$agent ended: $($state[$agent].Detail)" }
    if ($waiting.Count) { Write-Warn "Still logging in after $WaitMinutes min: $($waiting -join ', '). Check again with: .\Corp.ps1 status" }
    return ($ended.Count -eq 0)
}

# ---------------------------------------------------------------------------------------------------------------------
# Actions
# ---------------------------------------------------------------------------------------------------------------------

# Creates a corp's batch: stages a build, opens the corp's own console window, and runs the harness `run` command so the
# members log in (and create their characters) docked in that console. The batch id the harness prints is written into
# corps.json, so `start`, `stop` and `status` work afterwards. The entry needs baseProfile and members, and no batch.
function New-Corp($CorpConfig) {
    Write-Host "Creating corp $($CorpConfig.Name): $($CorpConfig.Description)" -ForegroundColor White
    if ($CorpConfig.Batch) { throw "Corp '$($CorpConfig.Name)' already has batch $($CorpConfig.Batch); use start." }
    if (-not $CorpConfig.BaseProfile -or -not (Test-Path $CorpConfig.BaseProfile)) { throw "baseProfile is missing or not found: '$($CorpConfig.BaseProfile)'." }
    if (-not $SkipBrains) {
        if (-not (Confirm-Brains $CorpConfig)) { throw "The brains are not ready; fix them or pass -SkipBrains." }
    }
    Set-BrainEnvironment $CorpConfig
    $stage = if ($ReuseStaged) { Get-NewestStage $CorpConfig } else { New-StagedBuild $CorpConfig }
    if (-not $stage) { throw "No staged build to reuse for $($CorpConfig.Name)." }
    $mtc = Join-Path $stage "MTC.exe"
    $harness = Join-Path $stage "harness\$HarnessExeName"
    Confirm-SharedConfig $CorpConfig
    Invoke-Change "open the corp console" { Start-CorpConsole $mtc $CorpConfig.TeamId }

    Write-Step "Harness"
    $arguments = @("run", "--base-profile", "`"$($CorpConfig.BaseProfile)`"", "--episodes", $CorpConfig.MemberCount,
        "--parallel", [Math]::Min($CorpConfig.Parallel, $CorpConfig.MemberCount), "--wall-clock-minutes", $CorpConfig.WallClockMinutes,
        "--cleanup", "false", "--team-id", $CorpConfig.TeamId, "--console", "true", "--mtc", "`"$mtc`"")
    if ($CorpConfig.MemoryId) { $arguments += @("--memory-id", $CorpConfig.MemoryId) }
    $arguments += @(Get-PilotModelArguments $CorpConfig)
    $logBase = Join-Path $LauncherLogDir ("harness-{0}-{1:yyyyMMdd-HHmmss}" -f $CorpConfig.Name, (Get-Date))
    Write-Note "$harness $($arguments -join ' ')"
    if ($DryRun) { Write-Note "[dry run] would start the harness"; return }
    New-Item -ItemType Directory -Force -Path $LauncherLogDir | Out-Null
    $process = Start-Process -FilePath $harness -ArgumentList $arguments -WorkingDirectory $RepoRoot -PassThru `
        -WindowStyle Hidden -RedirectStandardOutput "$logBase.log" -RedirectStandardError "$logBase.err.log"
    Write-Ok "Harness started (pid $($process.Id)); log: $logBase.log"

    $batch = $null
    $deadline = (Get-Date).AddSeconds(90)
    while ((Get-Date) -lt $deadline -and -not $batch) {
        Start-Sleep -Seconds 2
        if (Test-Path "$logBase.log") {
            $found = Select-String -Path "$logBase.log" -Pattern 'Prepared (b\d{8}-\d{4}-[0-9a-f]+)-\d+:' | Select-Object -First 1
            if ($found) { $batch = $found.Matches[0].Groups[1].Value }
        }
    }
    if (-not $batch) { throw "The harness did not report a batch id within 90 seconds; see $logBase.log and $logBase.err.log." }
    Write-Ok "Batch $batch."

    # Record it: a targeted edit keeps the rest of corps.json as written.
    $text = Set-CorpBatchText (Get-Content $Config -Raw) $CorpConfig.Name $batch
    if (-not $text) { throw "Could not record the batch of '$($CorpConfig.Name)' in $Config; set it to $batch by hand." }
    [System.IO.File]::WriteAllText((Resolve-Path $Config).ProviderPath, $text)
    Write-Ok "Recorded the batch in $Config."
    if ($NoWait) { return }
    $updated = Read-CorpConfig
    $members = @(Get-MemberStatus $updated | ForEach-Object { $_.AgentId })
    $offsets = @{}
    foreach ($day in @([datetime]::UtcNow, [datetime]::UtcNow.AddDays(1))) {
        $path = Get-ActivityLogPath $day
        $offsets[$path] = if (Test-Path $path) { (Get-Item $path).Length } else { [long]0 }
    }
    $null = Watch-Logins $updated $members $offsets
}

function Start-Corp($CorpConfig) {
    Write-Host "Starting corp $($CorpConfig.Name): $($CorpConfig.Description)" -ForegroundColor White
    Write-Step "Members"
    $all = Get-MemberStatus $CorpConfig
    $selected = Select-Members $all
    $running = @(Get-MtcProcesses)
    $toStart = @()
    foreach ($member in $selected) {
        $process = @($running | Where-Object { $_.AgentId -eq $member.AgentId })
        if ($process.Count -gt 0) { Write-Note "$($member.AgentId) is already running (MTC pid $($process[0].ProcessId)); left alone." }
        else { $toStart += $member }
    }
    if ($toStart.Count -eq 0) { Write-Ok "Every selected member is already running."; return }
    Write-Ok "To start: $(($toStart | ForEach-Object { $_.AgentId }) -join ', ')."

    if (-not $SkipBrains) {
        if (-not (Confirm-Brains $CorpConfig)) { throw "The brains are not ready; fix them or pass -SkipBrains." }
    }
    Set-BrainEnvironment $CorpConfig

    if ($ReuseStaged) {
        $stage = Get-NewestStage $CorpConfig
        if (-not $stage) { throw "No staged build to reuse for $($CorpConfig.Name); run start without -ReuseStaged." }
        Write-Step "Build"; Write-Ok "Reusing staged build $stage."
    } else {
        $stage = New-StagedBuild $CorpConfig
    }
    $mtc = Join-Path $stage "MTC.exe"
    $harness = Join-Path $stage "harness\$HarnessExeName"
    if (-not $DryRun -and -not (Test-Path $harness)) { throw "The staged harness is missing: $harness" }

    Confirm-SharedConfig $CorpConfig

    Write-Step "Episodes"
    $agentList = ($toStart | ForEach-Object { $_.AgentId }) -join ","
    foreach ($member in $toStart) {
        Write-Note ("{0,-20} harness {1,-9} episode {2,-17} {3}" -f $member.AgentId, $member.HarnessState, "$($member.TrajectoryStatus)", "$($member.EndReason)")
    }
    Invoke-Change "reset episodes of $agentList to Paused" {
        # --force: none of these members has an MTC running (checked above), so a stale Running state is safe to reset.
        $reset = Invoke-Harness @("corp-reset", "--batch", $CorpConfig.Batch, "--agents", $agentList, "--force", "true")
        if ($reset.ExitCode -ne 0) { throw "corp-reset failed." }
    } | Out-Null

    Invoke-Change "open the corp console" { Start-CorpConsole $mtc $CorpConfig.TeamId }

    Write-Step "Harness"
    $arguments = @("resume", "--batch", $CorpConfig.Batch, "--team-id", $CorpConfig.TeamId, "--agents", $agentList,
        "--parallel", [Math]::Min($CorpConfig.Parallel, $toStart.Count), "--cleanup", "false", "--console", "true", "--mtc", "`"$mtc`"")
    if ($CorpConfig.MemoryId) { $arguments += @("--memory-id", $CorpConfig.MemoryId) }
    $arguments += @(Get-PilotModelArguments $CorpConfig)
    $logBase = Join-Path $LauncherLogDir ("harness-{0}-{1:yyyyMMdd-HHmmss}" -f $CorpConfig.Name, (Get-Date))
    Write-Note "$harness $($arguments -join ' ')"

    # Remember where the activity logs end now, so the watch only reads what this start produces.
    $offsets = @{}
    foreach ($day in @([datetime]::UtcNow, [datetime]::UtcNow.AddDays(1))) {
        $path = Get-ActivityLogPath $day
        $offsets[$path] = if (Test-Path $path) { (Get-Item $path).Length } else { [long]0 }
    }

    if ($DryRun) { Write-Note "[dry run] would start the harness"; return }
    New-Item -ItemType Directory -Force -Path $LauncherLogDir | Out-Null
    if ($ShowHarness) {
        $process = Start-Process -FilePath $harness -ArgumentList $arguments -WorkingDirectory $RepoRoot -PassThru
        Write-Ok "Harness started in its own window (pid $($process.Id))."
    } else {
        $process = Start-Process -FilePath $harness -ArgumentList $arguments -WorkingDirectory $RepoRoot -PassThru `
            -WindowStyle Hidden -RedirectStandardOutput "$logBase.log" -RedirectStandardError "$logBase.err.log"
        Write-Ok "Harness started (pid $($process.Id)); log: $logBase.log"
    }
    Remove-OldStages $CorpConfig

    if ($NoWait) { Write-Note "Not watching (-NoWait). Check with: .\Corp.ps1 status"; return }
    $ok = Watch-Logins $CorpConfig @($toStart | ForEach-Object { $_.AgentId }) $offsets
    if (-not $ok) { Write-Warn "Some members ended at once; see the reasons above and .\Corp.ps1 logs" }
}

function Stop-Corp($CorpConfig) {
    Write-Host "Stopping corp $($CorpConfig.Name)" -ForegroundColor White
    $all = Get-MemberStatus $CorpConfig
    $selected = Select-Members $all
    $ids = @($selected | ForEach-Object { $_.AgentId })
    $processes = @(Get-MtcProcesses | Where-Object { $ids -contains $_.AgentId })
    if ($processes.Count -eq 0) { Write-Ok "No selected member is running." }
    else {
        if (-not $NoHold) {
            Send-Hold $CorpConfig
            $seconds = if ($HoldSeconds -ge 0) { $HoldSeconds } else { $CorpConfig.HoldSeconds }
            if (-not $DryRun -and $seconds -gt 0) {
                Write-Note "Waiting $seconds s so any jump in progress lands before MTC closes (-HoldSeconds to change, -NoHold to skip)."
                for ($left = $seconds; $left -gt 0; $left -= 5) { Write-Progress -Activity "Maintenance hold" -Status "$left s" -PercentComplete (100 * ($seconds - $left) / $seconds); Start-Sleep -Seconds ([Math]::Min(5, $left)) }
                Write-Progress -Activity "Maintenance hold" -Completed
            }
        }
        # Docked members have no top-level window. Closing their console first
        # lets CorpConsoleHost restore those windows for CloseMainWindow().
        if (@($selected).Count -eq @($all).Count) {
            $teamFolder = $CorpConfig.TeamId -replace '[^A-Za-z0-9_-]', '_'
            $readyFile = Join-Path $DataDir "console\$teamFolder\ready.json"
            if (Test-Path -LiteralPath $readyFile) {
                $consoleId = [int](Get-Content -LiteralPath $readyFile -Raw | ConvertFrom-Json).processId
                $console = Get-CimInstance Win32_Process -Filter "Name='MTC.exe' AND ProcessId=$consoleId"
                if ($console -and $console.CommandLine -match '(?:^|\s)--corp-console(?:\s|$)' -and
                    $console.ExecutablePath -and $processes.Path -contains $console.ExecutablePath) {
                    Invoke-Change "undock $($CorpConfig.Name) members by closing console pid $consoleId" {
                        $hostProcess = Get-Process -Id $consoleId -ErrorAction SilentlyContinue
                        if ($hostProcess -and (!$hostProcess.CloseMainWindow() -or !$hostProcess.WaitForExit(15000))) {
                            Write-Warn "Console did not close normally; continuing with member shutdown."
                        }
                    } | Out-Null
                }
            }
        }
        Write-Step "Closing MTC"
        foreach ($process in $processes) {
            Invoke-Change "close MTC for $($process.AgentId) (pid $($process.ProcessId))" {
                $live = Get-Process -Id $process.ProcessId -ErrorAction SilentlyContinue
                if ($live) { $null = $live.CloseMainWindow() }
            } | Out-Null
        }
        if (-not $DryRun) {
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $deadline -and @($processes | Where-Object { Get-Process -Id $_.ProcessId -ErrorAction SilentlyContinue }).Count -gt 0) { Start-Sleep -Seconds 2 }
            foreach ($process in $processes) {
                if (Get-Process -Id $process.ProcessId -ErrorAction SilentlyContinue) {
                    Stop-Process -Id $process.ProcessId -Force
                    Write-Warn "$($process.AgentId) did not close in 30 s; killed."
                } else { Write-Ok "$($process.AgentId) closed." }
            }
        }
    }

    # A harness whose members are all gone exits by itself once it has recorded the results; give it a moment.
    $harnesses = @(Get-HarnessProcesses $CorpConfig.Batch)
    if ($harnesses.Count -gt 0) {
        $remaining = @(Get-MtcProcesses | Where-Object { $_.AgentId -and ($all | ForEach-Object { $_.AgentId }) -contains $_.AgentId })
        if ($remaining.Count -eq 0 -and -not $DryRun) {
            $deadline = (Get-Date).AddSeconds(60)
            while ((Get-Date) -lt $deadline -and @(Get-HarnessProcesses $CorpConfig.Batch).Count -gt 0) { Start-Sleep -Seconds 2 }
            foreach ($left in @(Get-HarnessProcesses $CorpConfig.Batch)) { Stop-Process -Id $left.ProcessId -Force; Write-Warn "Harness pid $($left.ProcessId) did not exit; killed." }
            Write-Ok "Harness finished."
        } elseif ($remaining.Count -gt 0) {
            Write-Note "The harness keeps running for the members still playing: $(($remaining | ForEach-Object { $_.AgentId }) -join ', ')."
        }
    }
}

function Send-Hold($CorpConfig) {
    Write-Step "Maintenance hold"
    $minutes = if ($HoldMinutes -gt 0) { $HoldMinutes } else { $CorpConfig.HoldMinutes }
    Invoke-Change "post a $minutes-minute maintenance hold to $($CorpConfig.TeamId)" {
        $hold = Invoke-Harness @("corp-hold", "--team-id", $CorpConfig.TeamId, "--minutes", "$minutes")
        if ($hold.ExitCode -ne 0) { throw "corp-hold failed." }
    } | Out-Null
}

function Send-CallHome($CorpConfig, [switch] $Quiet) {
    Write-Step "Call home"
    $all = Get-MemberStatus $CorpConfig
    $selected = Select-Members $all
    $ids = @($selected | ForEach-Object { $_.AgentId })
    $running = @(Get-MtcProcesses | Where-Object { $ids -contains $_.AgentId } | ForEach-Object { $_.AgentId } | Sort-Object -Unique)
    if ($running.Count -eq 0) { Write-Ok "No selected member is running; nothing to call home."; return $true }
    if ($DryRun) { Write-Note "[dry run] would call $($running -join ', ') home and wait up to $HomeMinutes min for them to dock."; return $true }
    $post = Invoke-Harness @("corp-callhome", "--team-id", $CorpConfig.TeamId)
    if ($post.ExitCode -ne 0) { throw "corp-callhome failed." }
    $callId = [long](($post.Output -join " ") -replace '.*#(\d+).*', '$1')
    Write-Note "Each member finishes the job in hand (a planet trade can take an hour), stops World Trade, flies home and docks."
    $deadline = (Get-Date).AddMinutes($HomeMinutes)
    $docked = @{}
    while ((Get-Date) -lt $deadline) {
        $result = Invoke-Harness @("corp-docked", "--team-id", $CorpConfig.TeamId, "--after", "$callId") -Quiet
        foreach ($line in $result.Output) { if ($line -match '^(?<a>[^|]+)\|(?<s>.*)$') { $docked[$Matches.a] = $Matches.s } }
        $waiting = @($running | Where-Object { -not $docked.ContainsKey($_) })
        Write-Progress -Activity "Calling members home" -Status "$($docked.Count) of $($running.Count) docked" -PercentComplete (100 * $docked.Count / $running.Count)
        if ($waiting.Count -eq 0) { break }
        Start-Sleep -Seconds 10
    }
    Write-Progress -Activity "Calling members home" -Completed
    foreach ($id in $running) {
        if ($docked.ContainsKey($id)) { Write-Ok "$id docked at sector $($docked[$id])." } else { Write-Warn "$id has not docked yet." }
    }
    $waiting = @($running | Where-Object { -not $docked.ContainsKey($_) })
    if ($waiting.Count -gt 0) { Write-Warn "Not everyone is home after $HomeMinutes min: $($waiting -join ', '). Run again with a longer -HomeMinutes, or check status." }
    return ($waiting.Count -eq 0)
}

function Send-Resume($CorpConfig) {
    Write-Step "Resume"
    Invoke-Change "post a resume to $($CorpConfig.TeamId)" {
        $post = Invoke-Harness @("corp-resume", "--team-id", $CorpConfig.TeamId)
        if ($post.ExitCode -ne 0) { throw "corp-resume failed." }
    } | Out-Null
}

# Whether the game server takes connections. On 2026-12-26 it was down for half an hour, and only "Disconnected" on every member showed it.
function Show-GameServer($CorpConfig) {
    if (-not $CorpConfig.BaseProfile -or -not (Test-Path $CorpConfig.BaseProfile)) { Write-Note "No baseProfile set; not checked."; return }
    $gameProfile = Get-Content $CorpConfig.BaseProfile -Raw | ConvertFrom-Json
    $client = [System.Net.Sockets.TcpClient]::new()
    try {
        if ($client.ConnectAsync($gameProfile.Host, [int]$gameProfile.Port).Wait(5000)) { Write-Ok "$($gameProfile.Host):$($gameProfile.Port) answers." }
        else { Write-Warn "$($gameProfile.Host):$($gameProfile.Port) does not answer: the game server is down or cannot be reached." }
    }
    catch { Write-Warn "$($gameProfile.Host):$($gameProfile.Port) refuses connections: the game server is down or cannot be reached." }
    finally { $client.Dispose() }
}

function Show-Status($CorpConfig) {
    Write-Host "Corp $($CorpConfig.Name): $($CorpConfig.Description)" -ForegroundColor White
    Write-Note "Batch $($CorpConfig.Batch), team $($CorpConfig.TeamId)"
    $null = Confirm-Brains $CorpConfig -CheckOnly

    Write-Step "Harness"
    $harnesses = @(Get-HarnessProcesses $CorpConfig.Batch)
    if ($harnesses.Count -eq 0) { Write-Note "No harness running for this batch." }
    foreach ($h in $harnesses) {
        $agents = if ($h.CommandLine -match '--agents\s+(\S+)') { $Matches[1] } else { "all due members" }
        Write-Ok "pid $($h.ProcessId): $agents  ($($h.Path))"
    }

    Write-Step "Game server"
    Show-GameServer $CorpConfig

    Write-Step "Members"
    $result = Invoke-Harness @("corp-status", "--batch", $CorpConfig.Batch, "--team-id", $CorpConfig.TeamId) -Quiet
    $result.Output | ForEach-Object { Write-Host "   $_" }

    Write-Step "Processes and last activity"
    $all = Get-MemberStatus $CorpConfig
    $mtc = @(Get-MtcProcesses)
    $tail = Read-TailLines (Get-ActivityLogPath ([datetime]::UtcNow))
    foreach ($member in $all) {
        $process = @($mtc | Where-Object { $_.AgentId -eq $member.AgentId })
        $where = if ($process.Count) { "MTC pid $($process[0].ProcessId) from $(Split-Path (Split-Path $process[0].Path) -Leaf)" } else { "not running" }
        $last = @($tail | Where-Object { $_ -match "\[$([regex]::Escape($member.AgentId))\]" } | Select-Object -Last 1)
        $color = if ($process.Count) { "Green" } else { "DarkGray" }
        Write-Host ("   {0,-20} {1}" -f $member.AgentId, $where) -ForegroundColor $color
        if ($last.Count) { Write-Host ("   {0,-20} {1}" -f "", ($last[0] -replace '\s+\[[^\]]+\]', '')) -ForegroundColor DarkGray }
    }
}

function Show-Logs($CorpConfig) {
    $all = Get-MemberStatus $CorpConfig
    $ids = @((Select-Members $all) | ForEach-Object { $_.AgentId })
    $pattern = ($ids | ForEach-Object { [regex]::Escape("[$_]") }) -join "|"
    $path = Get-ActivityLogPath ([datetime]::UtcNow)
    Write-Note "$path  (members: $($ids -join ', '))"
    Read-TailLines $path | Where-Object { $_ -match $pattern } | Select-Object -Last $Tail | ForEach-Object { Write-Host $_ }
    if (-not $Follow) { return }
    Write-Note "Following; Ctrl+C to stop."
    $offset = if (Test-Path $path) { (Get-Item $path).Length } else { [long]0 }
    while ($true) {
        Start-Sleep -Seconds 2
        $current = Get-ActivityLogPath ([datetime]::UtcNow)
        if ($current -ne $path) { $path = $current; $offset = [long]0 }
        Read-NewLines $path ([ref] $offset) | Where-Object { $_ -match $pattern } | ForEach-Object { Write-Host $_ }
    }
}

function Show-Corps {
    $file = Get-Content $Config -Raw | ConvertFrom-Json
    foreach ($entry in $file.corps) {
        $mark = if ($entry.name -eq (Get-Property $file "defaultCorp" $null)) { "*" } else { " " }
        Write-Host (" {0} {1,-12} batch {2}  team {3}  {4}" -f $mark, $entry.name, (Get-Property $entry "batch" "(not created)"), (Get-Property $entry "teamId" $entry.name), (Get-Property $entry "description" ""))
    }
    Write-Host "   (* = default; pick another with -Corp <name>)"
}

function Show-Menu($CorpConfig) {
    while ($true) {
        $runningIds = @(Get-MtcProcesses | Where-Object { $_.AgentId } | ForEach-Object { $_.AgentId })
        $all = @(Get-MemberStatus $CorpConfig)
        $up = @($all | Where-Object { $runningIds -contains $_.AgentId }).Count
        Write-Host ""
        Write-Host "Corp $($CorpConfig.Name) - $up of $($all.Count) members running" -ForegroundColor White
        Write-Host "  1  Start the corp (members not running)"
        Write-Host "  2  Start chosen members"
        Write-Host "  3  Stop the corp (hold, then close)"
        Write-Host "  4  Stop chosen members"
        Write-Host "  5  Restart the corp"
        Write-Host "  6  Status"
        Write-Host "  7  Follow the activity log"
        Write-Host "  8  Post a maintenance hold"
        Write-Host "  9  Check / start the brains"
        Write-Host "  C  Call everyone home (and wait until they dock)"
        Write-Host "  S  Shut down: call home, then close MTC"
        Write-Host "  R  Resume play after a call home"
        Write-Host "  Q  Quit"
        $choice = (Read-Host "Choose").Trim().ToUpperInvariant()
        try {
            switch ($choice) {
                "1" { $script:Members = $null; Start-Corp $CorpConfig }
                "2" { $script:Members = @((Read-Host "Members (e.g. 02,04)") -split ","); Start-Corp $CorpConfig }
                "3" { $script:Members = $null; Stop-Corp $CorpConfig }
                "4" { $script:Members = @((Read-Host "Members (e.g. 02,04)") -split ","); Stop-Corp $CorpConfig }
                "5" { $script:Members = $null; Stop-Corp $CorpConfig; Start-Corp $CorpConfig }
                "6" { Show-Status $CorpConfig }
                "7" { $script:Members = $null; $script:Follow = $true; Show-Logs $CorpConfig }
                "8" { Send-Hold $CorpConfig }
                "9" { $null = Confirm-Brains $CorpConfig }
                "C" { $null = Send-CallHome $CorpConfig }
                "S" { if (Send-CallHome $CorpConfig) { $script:NoHold = [switch]::new($true); Stop-Corp $CorpConfig } else { Write-Fail "Not everyone is home: the corp stays up." } }
                "R" { Send-Resume $CorpConfig }
                "Q" { return }
                default { Write-Warn "Unknown choice '$choice'." }
            }
        } catch {
            Write-Fail $_.Exception.Message
        }
    }
}

# ---------------------------------------------------------------------------------------------------------------------

try {
    if ($Action -eq "list") { Show-Corps; return }
    $corpConfig = Read-CorpConfig
    Set-CorpEnvironment $corpConfig
    switch ($Action) {
        "menu" { Show-Menu $corpConfig }
        "create" { New-Corp $corpConfig }
        "start" { Start-Corp $corpConfig }
        "stop" { Stop-Corp $corpConfig }
        "restart" { Stop-Corp $corpConfig; Start-Corp $corpConfig }
        "status" { Show-Status $corpConfig }
        "logs" { Show-Logs $corpConfig }
        "hold" { Send-Hold $corpConfig }
        "callhome" { if (-not (Send-CallHome $corpConfig)) { exit 1 } }
        "resume" { Send-Resume $corpConfig }
        "shutdown" {
            if (-not (Send-CallHome $corpConfig)) { Write-Fail "Not everyone is home: the corp stays up so no ship is left in space."; exit 1 }
            $script:NoHold = [switch]::new($true)
            Stop-Corp $corpConfig
        }
        "brains" { if (-not (Confirm-Brains $corpConfig)) { exit 1 } }
    }
} catch {
    Write-Fail $_.Exception.Message
    exit 1
}
