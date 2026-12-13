#Requires -Version 5.1
<#
.SYNOPSIS
  Starts the Anarlog bridge: a tiny localhost proxy that translates Anarlog's
  Deepgram-compatible Custom STT calls into TypeWhisper Windows HTTP API calls,
  so Anarlog transcribes locally with the model loaded in TypeWhisper
  (Pianissimo NO or Qwen3 ASR incl. Rumble-2-Flash).

  Prerequisites (once):
    - Pianissimo (default) runs locally inside the bridge - TypeWhisper is NOT needed
      for it (first meeting downloads the ~720 MB model into the bridge folder).
    - Only for the rumble-2-flash model: TypeWhisper running with the Qwen3/Rumble model
      downloaded/loaded and the HTTP API enabled (Settings > Advanced > API server >
      Enable HTTP API, port 8978 default; the bridge reads api-discovery.json itself).
    - Optional: ffmpeg on PATH (winget install Gyan.FFmpeg) to split stereo
      meeting audio (mic + other side) into two channels.

  Anarlog setup (once):
    Settings > Transcription > Configure Providers > Custom
      Base URL:        http://localhost:8731/v1
      API key:         (leave empty)
      Model being used: pianissimo-no      (Pianissimo Bokmål/Nynorsk)
                        rumble-2-flash     (Qwen3/Rumble; language from Anarlog settings)
    The model name in Anarlog selects the engine - no bridge restart needed to switch.

  Usage:  .\Start-AnarlogBridge.ps1 [-Model pianissimo|rumble] [-Port 8731]
  Stop:   Ctrl+C in this window.
#>
param(
    [ValidateSet("pianissimo", "rumble")][string]$Model = "pianissimo",
    [ValidateSet("auto", "local", "typewhisper")][string]$Backend = "auto",
    [int]$Port = 8731,
    [ValidateRange(5, 120)][int]$LiveInterval = 20
)
$ErrorActionPreference = "Stop"

$WorkRoot = Join-Path $env:LOCALAPPDATA "TypeWhisperNbMods"
$RepoUrl = "https://github.com/Olewol/typewhisper-nb-mods.git"
$OutDir = Join-Path $WorkRoot "anarlog-bridge-out"

function Write-Step([string]$Message) { Write-Host "`n==> $Message" -ForegroundColor Cyan }
function Write-Ok([string]$Message) { Write-Host "    OK: $Message" -ForegroundColor Green }

Write-Host "Anarlog bridge (TypeWhisper -> Deepgram-shaped endpoint for Anarlog Custom STT)" -ForegroundColor Yellow
New-Item -ItemType Directory -Force -Path $WorkRoot | Out-Null

# ---------------------------------------------------------------
Write-Step "Finding .NET SDK 11"
$dotnet = $null
$cmd = Get-Command dotnet -ErrorAction SilentlyContinue
if ($cmd) {
    $hit = & $cmd.Source --list-sdks 2>$null | Where-Object { $_ -match "^11\." } | Select-Object -First 1
    if ($hit) { $dotnet = $cmd.Source }
}
if (-not $dotnet) {
    $candidate = Join-Path $env:LOCALAPPDATA ".dotnet-nbmods\dotnet.exe"
    if (Test-Path $candidate) { $dotnet = $candidate }
}
if (-not $dotnet) {
    $installDir = Join-Path $env:LOCALAPPDATA ".dotnet-nbmods"
    Write-Host "    .NET 11 SDK not found - installing user-local to $installDir ..."
    $installer = Join-Path $WorkRoot "dotnet-install.ps1"
    Invoke-WebRequest -Uri "https://dot.net/v1/dotnet-install.ps1" -OutFile $installer -UseBasicParsing
    & powershell -ExecutionPolicy Bypass -File $installer -Channel 11.0 -InstallDir $installDir | Out-Null
    $dotnet = Join-Path $installDir "dotnet.exe"
    if (-not (Test-Path $dotnet)) { throw "dotnet-install did not produce $dotnet." }
    $env:PATH = "$installDir;$env:PATH"
}
Write-Ok "dotnet: $(& $dotnet --version)"

# ---------------------------------------------------------------
Write-Step "Locating bridge sources"
$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { $null }
if ($scriptDir -and (Test-Path (Join-Path $scriptDir "bridge\AnarlogBridge\AnarlogBridge.csproj"))) {
    $sourceRoot = $scriptDir
    if (Test-Path (Join-Path $sourceRoot ".git")) {
        & git -C $sourceRoot pull --ff-only | Out-Null
        if ($LASTEXITCODE -eq 0) { Write-Ok "sources updated (git pull)." }
    }
}
else {
    $sourceRoot = Join-Path $WorkRoot "repo"
    $pulled = $false
    if (Test-Path (Join-Path $sourceRoot ".git")) {
        & git -C $sourceRoot pull --ff-only | Out-Null
        $pulled = ($LASTEXITCODE -eq 0)
        if (-not $pulled) {
            Write-Host "    git pull failed - recloning fresh..."
            Remove-Item $sourceRoot -Recurse -Force
        }
    }
    if (-not $pulled) {
        & git clone --quiet $RepoUrl $sourceRoot
        if ($LASTEXITCODE -ne 0) { throw "clone of typewhisper-nb-mods failed." }
    }
    else { Write-Ok "sources updated (git pull)." }
}
$bridgeProject = Join-Path $sourceRoot "bridge\AnarlogBridge\AnarlogBridge.csproj"
if (-not (Test-Path $bridgeProject)) { throw "Bridge project not found under $sourceRoot." }
Write-Ok "sources: $sourceRoot"

# ---------------------------------------------------------------
Write-Step "Checking TypeWhisper HTTP API"
$discoveryPath = $null
$knownPaths = @(
    (Join-Path $env:LOCALAPPDATA "TypeWhisper-WinUI\api-discovery.json"),
    (Join-Path $env:LOCALAPPDATA "TypeWhisper\api-discovery.json")
)
foreach ($known in $knownPaths) {
    if (Test-Path $known) { $discoveryPath = $known; break }
}
if (-not $discoveryPath) {
    $found = Get-ChildItem $env:LOCALAPPDATA -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like "TypeWhisper*" } |
        ForEach-Object { Get-ChildItem $_.FullName -Recurse -Filter "api-discovery.json" -ErrorAction SilentlyContinue } |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($found) { $discoveryPath = $found.FullName }
}
if (-not $discoveryPath) {
    Write-Host "    WARNING: no api-discovery.json found. Enable the API once in TypeWhisper:" -ForegroundColor Yellow
    Write-Host "      Settings > Advanced > API server > Enable HTTP API" -ForegroundColor Yellow
    Write-Host "    The bridge keeps running and picks the API up automatically once enabled." -ForegroundColor Yellow
}
else {
    try {
        $discovery = Get-Content $discoveryPath -Raw | ConvertFrom-Json
        $headers = @{}
        if ($discovery.token) { $headers["Authorization"] = "Bearer $($discovery.token)" }
        $status = Invoke-RestMethod -Uri "http://$($discovery.host):$($discovery.port)/v1/status" -Headers $headers -TimeoutSec 5
        Write-Ok "TypeWhisper API reachable at $($discovery.host):$($discovery.port) - $($status | ConvertTo-Json -Compress)"
    }
    catch {
        Write-Host "    WARNING: TypeWhisper API not reachable yet ($($_.Exception.Message))." -ForegroundColor Yellow
        Write-Host "    Start TypeWhisper, enable Settings > Advanced > API server > Enable HTTP API," -ForegroundColor Yellow
        Write-Host "    and make sure Pianissimo/Rumble model is downloaded and loaded." -ForegroundColor Yellow
    }
}

if (-not (Get-Command ffmpeg -ErrorAction SilentlyContinue)) {
    Write-Host "    Note: ffmpeg not on PATH - stereo meetings will be transcribed as one mixed channel." -ForegroundColor Yellow
    Write-Host "    Optional: winget install Gyan.FFmpeg" -ForegroundColor Yellow
}

# ---------------------------------------------------------------
Write-Step "Building bridge"
& $dotnet build $bridgeProject -c Release -o $OutDir --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Bridge build failed." }
Write-Ok "built: $(Join-Path $OutDir 'AnarlogBridge.dll')"

$env:ANARLOG_BRIDGE_PORT = "$Port"
$env:ANARLOG_BRIDGE_DEFAULT = $Model
$env:ANARLOG_BRIDGE_LIVE_INTERVAL = "$LiveInterval"
if ($Backend -ne "auto") { $env:ANARLOG_BRIDGE_BACKEND = $Backend }

Write-Host @"

In Anarlog (Settings > Transcription > Custom):
  Base URL:         http://localhost:$Port/v1
  API key:          (leave empty)
  Model being used: pianissimo-no   (or: rumble-2-flash)
Default model of this run: $Model; backend: $Backend
  - pianissimo-no runs LOCALLY in this bridge (TypeWhisper not needed;
    first use downloads the ~720 MB model once). Dictation in TypeWhisper
    can run at the same time.
  - rumble-2-flash goes through the TypeWhisper API (TypeWhisper must run
    with the Qwen3/Rumble model loaded and the HTTP API enabled).

Leave this window open while using Anarlog; Ctrl+C stops the bridge.
Live meetings are pseudo-live: text appears in blocks every ~$LiveInterval seconds
during the meeting (batch-quality segments, word timings approximate). If your
Anarlog build instead waits for the after-recording batch call, that works too.
No speaker labels (stereo still arrives as two channels when ffmpeg is present).
"@ -ForegroundColor Green

& $dotnet (Join-Path $OutDir "AnarlogBridge.dll")
