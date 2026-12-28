<#
.SYNOPSIS
  Runs the LLM request dashboard: an exporter, Prometheus and Grafana, as plain Windows processes on loopback.

.DESCRIPTION
  install  Downloads the pinned Prometheus and Grafana releases, checks their SHA-256 and unpacks them into runtime\.
  start    Starts whatever is not running yet and waits until all three answer.
  stop     Stops the processes this script started. The recorded history stays in runtime\data.
  status   Shows what is answering.

.EXAMPLE
  .\Monitoring.ps1 install; .\Monitoring.ps1 start
#>
param(
    [ValidateSet("install", "start", "stop", "status")] [string] $Action = "status",
    [string] $Retention = "30d"
)

$ErrorActionPreference = "Stop"
$Runtime = Join-Path $PSScriptRoot "runtime"
$Data = Join-Path $Runtime "data"
$Logs = Join-Path $Runtime "logs"

$Packages = @(
    @{
        Name   = "prometheus"
        Url    = "https://github.com/prometheus/prometheus/releases/download/v3.17.0/prometheus-3.17.0.windows-amd64.zip"
        Sha256 = "855e5b8faef5b332da9ee49dd18cb14eaa8e215cdccf0a7e54c3f24cec39f3d9"
    },
    @{
        Name   = "grafana"
        Url    = "https://dl.grafana.com/grafana/release/13.4.1/grafana_13.4.1_50820429376_windows_amd64.zip"
        Sha256 = "044ba2ec9ec8c8edaafe900b33350ab72fcfa4fc134e7b2f7acd03efa3533854"
    }
)

function Find-Exe([string] $Package, [string] $Exe) {
    $folder = Join-Path $Runtime $Package
    if (-not (Test-Path $folder)) { return $null }
    Get-ChildItem $folder -Recurse -Filter $Exe -File | Select-Object -First 1 -ExpandProperty FullName
}

function Get-Services {
    $prometheus = Find-Exe "prometheus" "prometheus.exe"
    $grafana = Find-Exe "grafana" "grafana.exe"
    $python = Get-Command python -ErrorAction SilentlyContinue
    @(
        @{
            Name = "exporter"; Health = "http://127.0.0.1:9471/health"; Exe = $python.Source; Folder = $PSScriptRoot
            Arguments = @("-B", "`"$PSScriptRoot\llm_exporter.py`"")
        },
        @{
            Name = "prometheus"; Health = "http://127.0.0.1:9090/-/ready"; Exe = $prometheus; Folder = $Runtime
            Arguments = @("--config.file=`"$PSScriptRoot\prometheus.yml`"", "--storage.tsdb.path=`"$Data\prometheus`"",
                "--storage.tsdb.retention.time=$Retention", "--web.listen-address=127.0.0.1:9090")
        },
        @{
            Name = "grafana"; Health = "http://127.0.0.1:3000/api/health"; Exe = $grafana
            Folder = $(if ($grafana) { Split-Path (Split-Path $grafana) } else { $Runtime })
            Arguments = @("server", "--config=`"$PSScriptRoot\grafana\grafana.ini`"")
        }
    )
}

function Test-Up([string] $Url) {
    try { (Invoke-WebRequest -UseBasicParsing -TimeoutSec 3 $Url).StatusCode -eq 200 } catch { $false }
}

function Get-Started($Service) {
    # The process this script started, or nothing if it ended and Windows gave its id to something else.
    $file = Join-Path $Runtime "$($Service.Name).pid"
    if (-not (Test-Path $file)) { return $null }
    $id, $ticks = (Get-Content $file -Raw).Trim() -split " "
    $process = Get-Process -Id $id -ErrorAction SilentlyContinue
    if ($process -and "$($process.StartTime.Ticks)" -eq $ticks) { $process }
}

function Install-Packages {
    New-Item -ItemType Directory -Force $Runtime | Out-Null
    foreach ($package in $Packages) {
        $target = Join-Path $Runtime $package.Name
        if (Test-Path $target) { Write-Host "$($package.Name) is already installed."; continue }
        $zip = Join-Path $Runtime "$($package.Name).zip"
        Write-Host "Downloading $($package.Url)"
        & curl.exe --fail --location --silent --show-error --output $zip $package.Url
        if ($LASTEXITCODE -ne 0) { throw "Download of $($package.Name) failed." }
        $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
        if ($hash -ne $package.Sha256) { Remove-Item $zip; throw "$($package.Name) has the wrong checksum: $hash" }
        $partial = "$target.partial"
        if (Test-Path $partial) { Remove-Item $partial -Recurse -Force }
        New-Item -ItemType Directory $partial | Out-Null
        & "$env:SystemRoot\System32\tar.exe" -xf $zip -C $partial
        if ($LASTEXITCODE -ne 0) { throw "Unpacking $($package.Name) failed." }
        Move-Item $partial $target
        Remove-Item $zip
        Write-Host "$($package.Name) installed."
    }
}

function Start-Services {
    $services = Get-Services
    foreach ($service in $services) {
        if (-not $service.Exe) { throw "$($service.Name) is missing. Run: .\Monitoring.ps1 install (the exporter needs python on PATH)" }
    }
    New-Item -ItemType Directory -Force $Data, $Logs, "$Data\grafana" | Out-Null
    $env:TWBOT_DASHBOARDS = Join-Path $PSScriptRoot "grafana\dashboards"
    $env:GF_PATHS_DATA = Join-Path $Data "grafana"
    $env:GF_PATHS_LOGS = $Logs
    $env:GF_PATHS_PROVISIONING = Join-Path $PSScriptRoot "grafana\provisioning"
    foreach ($service in $services) {
        if ((Get-Started $service) -or (Test-Up $service.Health)) { Write-Host "$($service.Name) is already running."; continue }
        $process = Start-Process -FilePath $service.Exe -ArgumentList $service.Arguments -WorkingDirectory $service.Folder `
            -WindowStyle Hidden -PassThru -RedirectStandardOutput "$Logs\$($service.Name).out.log" `
            -RedirectStandardError "$Logs\$($service.Name).err.log"
        Set-Content (Join-Path $Runtime "$($service.Name).pid") "$($process.Id) $($process.StartTime.Ticks)"
    }
    $deadline = (Get-Date).AddSeconds(90)
    foreach ($service in $services) {
        while (-not (Test-Up $service.Health)) {
            if ((Get-Date) -gt $deadline) { throw "$($service.Name) did not start; see $Logs" }
            Start-Sleep -Milliseconds 500
        }
        Write-Host "$($service.Name) is up."
    }
    Write-Host "Dashboard: http://localhost:3000/d/twbot-llm"
}

function Stop-Services {
    foreach ($service in Get-Services) {
        $process = Get-Started $service
        if ($process) { Stop-Process -InputObject $process -Force; Write-Host "$($service.Name) stopped." }
        else { Write-Host "$($service.Name) was not started by this script." }
        Remove-Item (Join-Path $Runtime "$($service.Name).pid") -ErrorAction SilentlyContinue
    }
}

switch ($Action) {
    "install" { Install-Packages }
    "start" { Start-Services }
    "stop" { Stop-Services }
    "status" {
        foreach ($service in Get-Services) {
            $state = if (Test-Up $service.Health) { "up" } elseif ($service.Exe) { "stopped" } else { "not installed" }
            Write-Host ("{0,-11} {1}" -f $service.Name, $state)
        }
    }
}
