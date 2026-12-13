#Requires -Version 5.1
<#
.SYNOPSIS
  Builds two TypeWhisper (Windows) plugins and installs them directly into the TypeWhisper
  profile's plugin index (installed.json + packages\<token>), with a backup of the previous
  state. The Windows builds have no "Install from file" UI, so the script does the install
  itself while TypeWhisper is closed; zip copies are kept in the out folder as fallback.
    1. Qwen3 ASR (Local) 1.2.4 - upstream plugin + Norwegian ("nb") in the language picker.
    2. Pianissimo NO (Local) 1.0.0 - KlangAI Pianissimo-no INT8 (ONNX Runtime, CC BY 4.0 model),
       Bokmål and Nynorsk, CPU only.

  Everything happens in %LOCALAPPDATA%\TypeWhisperNbMods except the plugin index update in
  the TypeWhisper profile (previous index + packages are backed up first).

  One-liner (PowerShell):
    powershell -ExecutionPolicy Bypass -Command "irm https://raw.githubusercontent.com/Olewol/typewhisper-nb-mods/main/Install-TypeWhisperNbMods.ps1 | iex"
#>
$ErrorActionPreference = "Stop"

$TwWinCommit = "a72ae6477b509914bd27707e3f88eeb9732f23f1"
$RepoUrl = "https://github.com/Olewol/typewhisper-nb-mods.git"
$WorkRoot = Join-Path $env:LOCALAPPDATA "TypeWhisperNbMods"
$TwWinDir = Join-Path $WorkRoot "typewhisper-win"
$OutDir = Join-Path $WorkRoot "out"

function Write-Step([string]$Message) { Write-Host "`n==> $Message" -ForegroundColor Cyan }
function Write-Ok([string]$Message) { Write-Host "    OK: $Message" -ForegroundColor Green }

function Invoke-Checked([string]$FilePath, [string[]]$Arguments, [string]$What) {
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$What failed with exit code $LASTEXITCODE." }
}

function Replace-Once([string]$Path, [string]$Old, [string]$New) {
    $text = [System.IO.File]::ReadAllText($Path, [System.Text.Encoding]::UTF8)
    $first = $text.IndexOf($Old, [System.StringComparison]::Ordinal)
    if ($first -lt 0) { throw "Patch target not found in $Path`nExpected: $Old" }
    if ($text.IndexOf($Old, $first + 1, [System.StringComparison]::Ordinal) -ge 0) {
        throw "Patch target occurs more than once in $Path`nExpected once: $Old"
    }
    [System.IO.File]::WriteAllText($Path, $text.Replace($Old, $New), (New-Object System.Text.UTF8Encoding($false)))
    Write-Ok "patched $(Split-Path $Path -Leaf): $Old"
}

Write-Host "TypeWhisper NB mods - builds Qwen3 Local (nb) + Pianissimo NO plugins." -ForegroundColor Yellow
New-Item -ItemType Directory -Force -Path $WorkRoot, $OutDir | Out-Null

# ---------------------------------------------------------------- 1. TypeWhisper host version
Write-Step "Finding your TypeWhisper version"
$hostVersion = $null
$twExe = $null
$running = Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like "TypeWhisper*" -and $_.Path }
if ($running) { $twExe = $running[0].Path }
if (-not $twExe) {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "TypeWhisper-WinUI"),
        (Join-Path $env:LOCALAPPDATA "TypeWhisper"),
        (Join-Path $env:ProgramFiles "TypeWhisper"),
        (Join-Path ${env:ProgramFiles(x86)} "TypeWhisper")
    ) | Where-Object { $_ -and (Test-Path $_) }
    foreach ($root in $candidates) {
        $found = Get-ChildItem $root -Recurse -Filter "TypeWhisper*.exe" -ErrorAction SilentlyContinue |
            Where-Object { $_.Name -notmatch "update|squirrel|setup" } | Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if ($found) { $twExe = $found.FullName; break }
    }
}
if ($twExe -and (Test-Path $twExe)) {
    $raw = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($twExe).ProductVersion
    if ($raw -match "^\d+\.\d+") { $hostVersion = $Matches[0] }
}
if (-not $hostVersion) { $hostVersion = "1.3.0"; Write-Host "    Could not detect host version; assuming 1.3.0 (plugin minimums unchanged)." }
else { Write-Ok "TypeWhisper host version $hostVersion ($twExe)" }
if ([version]$hostVersion -lt [version]"1.3.0") {
    Write-Host "    WARNING: host is older than 1.3.0. Plugin minimums will be lowered to $hostVersion;" -ForegroundColor Yellow
    Write-Host "    if a plugin fails to activate after install, reinstall the stock version from Discover plugins." -ForegroundColor Yellow
}

# ---------------------------------------------------------------- 2. Stop TypeWhisper (files are locked while it runs)
Write-Step "Stopping TypeWhisper if it is running"
$procs = Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like "TypeWhisper*" }
foreach ($proc in $procs) {
    Write-Host "    closing $($proc.ProcessName) (PID $($proc.Id))..."
    $proc.CloseMainWindow() | Out-Null
}
$found = $true
for ($i = 0; $i -lt 10 -and $found; $i++) {
    Start-Sleep -Milliseconds 500
    $found = (Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.ProcessName -like "TypeWhisper*" })
}
if ($found) {
    $found | Stop-Process -Force
    Write-Ok "TypeWhisper closed."
}
else { Write-Ok "TypeWhisper is not running." }

# ---------------------------------------------------------------- 3. git
Write-Step "Checking git"
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    if (Get-Command winget -ErrorAction SilentlyContinue) {
        Write-Host "    installing Git with winget..."
        winget install --id Git.Git -e --accept-package-agreements --accept-source-agreements | Out-Null
    }
    if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
        throw "git is missing. Install Git (https://git-scm.com) and run this script again."
    }
}
Write-Ok "git $($(& git --version))"

# ---------------------------------------------------------------- 4. .NET SDK 11
Write-Step "Checking .NET SDK 11"
function Test-Dotnet11 {
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if (-not $cmd) { return $null }
    $sdks = & $cmd.Source --list-sdks 2>$null
    $hit = $sdks | Where-Object { $_ -match "^11\." } | Select-Object -First 1
    if ($hit) { return $cmd.Source }
    return $null
}
$dotnet = Test-Dotnet11
if (-not $dotnet) {
    $installDir = Join-Path $env:LOCALAPPDATA ".dotnet-nbmods"
    Write-Host "    .NET 11 SDK not found - installing user-local to $installDir (no admin rights needed)..."
    $installer = Join-Path $WorkRoot "dotnet-install.ps1"
    Invoke-WebRequest -Uri "https://dot.net/v1/dotnet-install.ps1" -OutFile $installer -UseBasicParsing
    & powershell -ExecutionPolicy Bypass -File $installer -Channel 11.0 -InstallDir $installDir | Out-Null
    $dotnet = Join-Path $installDir "dotnet.exe"
    if (-not (Test-Path $dotnet)) { throw "dotnet-install did not produce $dotnet." }
    $env:PATH = "$installDir;$env:PATH"
}
Write-Ok "dotnet: $(& $dotnet --version)"

# ---------------------------------------------------------------- 5. This repo's plugin sources
Write-Step "Locating plugin sources"
$scriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { $null }
if ($scriptDir -and (Test-Path (Join-Path $scriptDir "plugins\TypeWhisper.Plugin.PianissimoLocal"))) {
    $sourceRoot = $scriptDir
    if (Test-Path (Join-Path $sourceRoot ".git")) {
        & git -C $sourceRoot pull --ff-only | Out-Null
        if ($LASTEXITCODE -eq 0) { Write-Ok "sources updated (git pull)." }
        else { Write-Host "    WARNING: git pull in $sourceRoot failed - using the local copy as-is." -ForegroundColor Yellow }
    }
}
else {
    $sourceRoot = Join-Path $WorkRoot "repo"
    $pulled = $false
    if (Test-Path (Join-Path $sourceRoot ".git")) {
        & git -C $sourceRoot pull --ff-only | Out-Null
        $pulled = ($LASTEXITCODE -eq 0)
        if (-not $pulled) {
            Write-Host "    git pull failed - recloning the NB mods repo fresh..."
            Remove-Item $sourceRoot -Recurse -Force
        }
    }
    if (-not $pulled) {
        Invoke-Checked git @("clone", "--quiet", $RepoUrl, $sourceRoot) "clone of typewhisper-nb-mods"
    }
    else { Write-Ok "sources updated (git pull)." }
}
# Guard against silently building stale sources (e.g. a failed pull):
$pianissimoCsproj = Join-Path $sourceRoot "plugins\TypeWhisper.Plugin.PianissimoLocal\TypeWhisper.Plugin.PianissimoLocal.csproj"
if (-not (Test-Path $pianissimoCsproj)) { throw "Pianissimo plugin sources not found under $sourceRoot." }
$csprojText = [System.IO.File]::ReadAllText($pianissimoCsproj, [System.Text.Encoding]::UTF8)
if ($csprojText -notmatch "missing from the build output") {
    throw "Plugin sources under $sourceRoot look stale (staging fix missing). Delete that folder and run this script again."
}
Write-Ok "sources: $sourceRoot"

# ---------------------------------------------------------------- 6. TypeWhisper source at the pinned commit (sparse)
Write-Step "Fetching TypeWhisper source (pinned commit)"
if (Test-Path (Join-Path $TwWinDir ".git")) {
    & git -C $TwWinDir fetch --quiet origin $TwWinCommit
    if ($LASTEXITCODE -ne 0) { throw "git fetch failed." }
}
else {
    Invoke-Checked git @("clone", "--quiet", "--filter=blob:none", "--no-checkout",
        "https://github.com/TypeWhisper/typewhisper-win.git", $TwWinDir) "clone of typewhisper-win"
}
& git -C $TwWinDir sparse-checkout init --cone | Out-Null
& git -C $TwWinDir sparse-checkout set plugins/TypeWhisper.Plugin.Qwen3Local src/TypeWhisper.PluginSDK eng | Out-Null
if ($LASTEXITCODE -ne 0) { throw "sparse-checkout failed." }
& git -C $TwWinDir checkout --quiet $TwWinCommit
if ($LASTEXITCODE -ne 0) { throw "checkout of $TwWinCommit failed." }
& git -C $TwWinDir reset --hard --quiet $TwWinCommit | Out-Null
Write-Ok "typewhisper-win @ $TwWinCommit"

# ---------------------------------------------------------------- 7. Overlay Pianissimo plugin + patch Qwen (add nb)
Write-Step "Applying patches"
$pianissimoDest = Join-Path $TwWinDir "plugins\TypeWhisper.Plugin.PianissimoLocal"
if (Test-Path $pianissimoDest) { Remove-Item $pianissimoDest -Recurse -Force }
Copy-Item (Join-Path $sourceRoot "plugins\TypeWhisper.Plugin.PianissimoLocal") $pianissimoDest -Recurse
Write-Ok "Pianissimo plugin copied into the build tree."

$qwenDir = Join-Path $TwWinDir "plugins\TypeWhisper.Plugin.Qwen3Local"
Replace-Once (Join-Path $qwenDir "Qwen3LocalPlugin.cs") '["da"] = "Danish",' '["da"] = "Danish", ["nb"] = "Norwegian",'
Replace-Once (Join-Path $qwenDir "Qwen3LocalPlugin.cs") 'PluginVersion => "1.2.3"' 'PluginVersion => "1.2.4"'
Replace-Once (Join-Path $qwenDir "TypeWhisper.Plugin.Qwen3Local.csproj") "<Version>1.2.3</Version>" "<Version>1.2.4</Version>"
Replace-Once (Join-Path $qwenDir "manifest.json") '"version": "1.2.3"' '"version": "1.2.4"'
$testsFile = Join-Path $qwenDir "Tests\LocalInferenceTests.cs"
if (Test-Path $testsFile) {
    Replace-Once $testsFile 'Version = "1.2.3"' 'Version = "1.2.4"'
}

# ---------------------------------------------------------------- 8. Build both packages
Write-Step "Building plugins (this can take a minute)"
Invoke-Checked $dotnet @("build", (Join-Path $qwenDir "portable.proj"), "-c", "Release") "Qwen3 Local build"
Invoke-Checked $dotnet @("build", (Join-Path $pianissimoDest "portable.proj"), "-c", "Release") "Pianissimo build"
Write-Ok "both plugins built."

# ---------------------------------------------------------------- 9. Host-version minimum, zips, direct install
Write-Step "Packaging and installing plugins"
$packages = @(
    @{ Id = "com.typewhisper.qwen3-local"; Zip = "TypeWhisper.Plugin.Qwen3Local-1.2.4-nb.zip" },
    @{ Id = "no.olewol.typewhisper.pianissimo-local"; Zip = "TypeWhisper.Plugin.PianissimoLocal-1.0.0.zip" }
)
$resolved = @()
foreach ($pkg in $packages) {
    $staged = Get-ChildItem (Join-Path $TwWinDir "plugins") -Recurse -Directory -Filter $pkg.Id -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -like "*portable-host*" } | Select-Object -First 1
    if (-not $staged) { throw "Staged package not found for $($pkg.Id)." }
    $manifestPath = Join-Path $staged.FullName "manifest.json"
    $manifest = [System.IO.File]::ReadAllText($manifestPath, [System.Text.Encoding]::UTF8)
    if ($manifest -match '"minHostVersion":\s*"([^"]+)"' -and [version]$Matches[1] -gt [version]$hostVersion) {
        $manifest = $manifest -replace '"minHostVersion":\s*"[^"]+"', ('"minHostVersion": "' + $hostVersion + '"')
        [System.IO.File]::WriteAllText($manifestPath, $manifest, (New-Object System.Text.UTF8Encoding($false)))
        Write-Ok "$($pkg.Id): minHostVersion lowered to $hostVersion"
    }
    $manifestObj = $manifest | ConvertFrom-Json
    $resolved += @{ Id = $pkg.Id; Version = $manifestObj.version; Staged = $staged.FullName }
    $zipPath = Join-Path $OutDir $pkg.Zip
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
    Compress-Archive -Path (Join-Path $staged.FullName "*") -DestinationPath $zipPath -CompressionLevel Optimal
    Write-Ok "$($pkg.Zip) ($([math]::Round((Get-Item $zipPath).Length / 1MB, 1)) MB) - kept as fallback artifact"
}

# Install directly into the TypeWhisper profile's plugin index
# (%LOCALAPPDATA%\TypeWhisper-WinUI\PluginPackages\installed.json + packages\<token>\).
# This mirrors exactly what the host's own installer writes; TypeWhisper is stopped (step 2),
# so nothing can overwrite the index while we edit it.
Write-Step "Installing into the TypeWhisper profile"
$pluginRoot = $null
if ($env:TW_PLUGINPACKAGES_ROOT -and (Test-Path $env:TW_PLUGINPACKAGES_ROOT)) {
    $pluginRoot = $env:TW_PLUGINPACKAGES_ROOT
}
else {
    $profileDirs = Get-ChildItem $env:LOCALAPPDATA -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -like "TypeWhisper*" }
    foreach ($dir in $profileDirs) {
        $candidate = Join-Path $dir.FullName "PluginPackages"
        if (Test-Path (Join-Path $candidate "installed.json")) { $pluginRoot = $candidate; break }
    }
    if (-not $pluginRoot) {
        foreach ($dir in $profileDirs) {
            $candidate = Join-Path $dir.FullName "PluginPackages"
            if (Test-Path $candidate) { $pluginRoot = $candidate; break }
        }
    }
    if (-not $pluginRoot) { $pluginRoot = Join-Path $env:LOCALAPPDATA "TypeWhisper-WinUI\PluginPackages" }
}
Write-Ok "plugin profile: $pluginRoot"
New-Item -ItemType Directory -Force -Path (Join-Path $pluginRoot "packages") | Out-Null

$indexPath = Join-Path $pluginRoot "installed.json"
if (Test-Path $indexPath) {
    $index = Get-Content $indexPath -Raw | ConvertFrom-Json
}
else {
    $index = [PSCustomObject]@{}
}

function Get-IndexEntry([object]$Idx, [string]$Id) {
    $prop = $Idx.PSObject.Properties[$Id]
    if ($prop) { return $prop.Value }
    return $null
}

# Backup current index + the two current package folders (rollback material)
$backupDir = Join-Path $WorkRoot ("backup-" + (Get-Date -Format "yyyyMMdd-HHmmss"))
New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
if (Test-Path $indexPath) { Copy-Item $indexPath (Join-Path $backupDir "installed.json") }
foreach ($pkg in $resolved) {
    $existing = Get-IndexEntry $index $pkg.Id
    if ($existing -and $existing.directory) {
        $oldDir = Join-Path $pluginRoot ("packages\" + $existing.directory)
        if (Test-Path $oldDir) {
            Copy-Item $oldDir (Join-Path $backupDir $pkg.Id) -Recurse
            Write-Ok "backed up current $($pkg.Id) package to $backupDir"
        }
    }
}

foreach ($pkg in $resolved) {
    $token = [guid]::NewGuid().ToString("N")
    $target = Join-Path $pluginRoot ("packages\" + $token)
    Copy-Item $pkg.Staged $target -Recurse
    $installedManifest = Get-Content (Join-Path $target "manifest.json") -Raw | ConvertFrom-Json
    if ($installedManifest.id -ne $pkg.Id -or $installedManifest.version -ne $pkg.Version) {
        throw "Installed manifest mismatch for $($pkg.Id) (id=$($installedManifest.id), version=$($installedManifest.version), expected $($pkg.Version)). Backup is in $backupDir."
    }
    $entry = Get-IndexEntry $index $pkg.Id
    if ($entry) {
        $entry.directory = $token
        $entry.version = $pkg.Version
        foreach ($pendingProp in @("pendingDirectory", "pendingVersion", "updateWarning")) {
            if ($entry.PSObject.Properties.Name -contains $pendingProp) {
                $entry.PSObject.Properties.Remove($pendingProp)
            }
        }
    }
    else {
        $entry = [PSCustomObject]@{ directory = $token; version = $pkg.Version }
        $index | Add-Member -NotePropertyName $pkg.Id -NotePropertyValue $entry
    }
    Write-Ok "installed $($pkg.Id) $($pkg.Version)"
}

$tmpIndex = Join-Path $pluginRoot "installed.json.tmp-nbmods"
[System.IO.File]::WriteAllText($tmpIndex, ($index | ConvertTo-Json -Depth 6), (New-Object System.Text.UTF8Encoding($false)))
Move-Item $tmpIndex $indexPath -Force
Write-Ok "plugin index updated (backup of the previous state: $backupDir)"

Write-Host "`nDone. Both plugins are installed into your TypeWhisper profile." -ForegroundColor Green
Write-Host @"

Next steps:
  1. Start TypeWhisper. In Settings > Plugins both plugins should now be listed:
       - "Qwen3 ASR (Local)" version 1.2.4
       - "Pianissimo NO (Local)" version 1.0.0
     Enable Pianissimo if its toggle is off.
  2. Pianissimo: Download model (~720 MB, once), then select it as provider.
     Dictation language: Norwegian Bokmål (nb) or Nynorsk (nn).
  3. Qwen3 ASR (Local): select "Rumble-2-Flash INT8"; dictation language now offers nb
     (Norwegian). Use Automatic for the Qwen base models.

Rollback: reinstall the stock plugin versions from Settings > Discover plugins,
or restore $backupDir (installed.json + package folders) while TypeWhisper is closed.
Fallback zips are in $OutDir.
"@
Start-Process explorer.exe $OutDir
