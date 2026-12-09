<#
.SYNOPSIS
    Builds the MSI and publishes a GitHub release.

.DESCRIPTION
    Runs tools/New-Installer.ps1, commits a version tag, creates a GitHub release and
    uploads the installer. Requires the GitHub CLI to be authenticated once:

        gh auth login

    Nothing is pushed until you pass -Publish; without it the script only builds and
    prints the release command it would run.

.EXAMPLE
    # Build the MSI only
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1

.EXAMPLE
    # Build, tag and publish v1.0.0 to GitHub
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1 -Publish

.EXAMPLE
    # First release: create the repository, then publish
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1 -CreateRepo -Publish
#>
[CmdletBinding()]
param(
    [string]$Version,
    [string]$Repo = 'mjt28934/open-store',
    [switch]$Publish,
    [switch]$CreateRepo,
    [switch]$SkipTests,
    # Upload the MSI as a pre-release (useful for a first look).
    [switch]$Prerelease
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

if (-not $Version) {
    $props = Join-Path $repoRoot 'Directory.Build.props'
    $match = Select-String -Path $props -Pattern '<Version>([^<]+)</Version>'
    $Version = if ($match) { $match.Matches[0].Groups[1].Value } else { '1.0.0' }
}
$tag = "v$Version"

Write-Host "Open Store release $tag" -ForegroundColor Cyan

# Native tools write to stderr freely, and $ErrorActionPreference = 'Stop' would turn a
# harmless non-zero exit (an as-yet-nonexistent repository) into a terminating error here.
function Test-GhCommand {
    param([string[]]$CommandArgs)
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & gh @CommandArgs *> $null
        return ($LASTEXITCODE -eq 0)
    }
    finally { $ErrorActionPreference = $previous }
}

# --- 1. sanity checks ----------------------------------------------------
if ($Publish) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw 'The GitHub CLI is required to publish. Install it from https://cli.github.com, then run: gh auth login'
    }
    if (-not (Test-GhCommand @('auth', 'status'))) {
        throw 'The GitHub CLI is not signed in. Run: gh auth login'
    }
    if (-not (Test-Path (Join-Path $repoRoot '.git'))) {
        throw 'This folder is not a git repository. Run: git init; git add .; git commit -m "Initial commit" (or pass -CreateRepo with the repository already initialised).'
    }
}

if (-not $SkipTests) {
    Write-Host '  running tests...'
    & dotnet test (Join-Path $repoRoot 'tests\OpenStore.Core.Tests\OpenStore.Core.Tests.csproj') -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed; release aborted.' }
}

# --- 2. build the installer ---------------------------------------------
& powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'New-Installer.ps1') -Version $Version
if ($LASTEXITCODE -ne 0) { throw 'The installer build failed.' }

$platform = 'x64'
$msiPath = Join-Path $repoRoot "artifacts\installer\OpenStore-$Version-$platform.msi"
if (-not (Test-Path $msiPath)) { throw "Expected installer not found: $msiPath" }
$sha256 = (Get-FileHash -Path $msiPath -Algorithm SHA256).Hash
$sizeMb = [math]::Round((Get-Item $msiPath).Length / 1MB, 1)

# --- 3. release notes ----------------------------------------------------
$notesPath = Join-Path $repoRoot "artifacts\installer\release-notes-$Version.md"
$notes = @"
## Open Store $Version

A Windows software marketplace for WinGet, Microsoft Store, GitHub Releases, Scoop and Chocolatey.

### Install

1. Download ``OpenStore-$Version-$platform.msi`` below.
2. Run it and approve the Windows administrator prompt.
3. Open **Open Store** from the Start menu.

The installer places the app in ``C:\Program Files\Open Store``, adds a Start menu
shortcut, and registers a normal uninstall entry in **Settings > Apps**. It is a
per-machine install, so Windows asks for administrator rights once.

### This build

- Installer: ``OpenStore-$Version-$platform.msi`` ($sizeMb MB, per-machine MSI)
- SHA256: ``$sha256``

### Requirements

- Windows 11, or Windows 10 1809 or newer, x64.
- WinGet for the WinGet and Microsoft Store sources (included with Windows 11).
- Chocolatey and Scoop are optional. Their catalogs are browsable without the CLI;
  installing from them needs the client.

### Notes

- The MSI is not code-signed, so Windows SmartScreen may warn on first run.
  Verify the SHA256 above before installing.
- Settings, downloads and logs live in ``%LOCALAPPDATA%\Open Store`` and are kept
  when you uninstall, so removing and reinstalling keeps your configuration.
"@
Set-Content -Path $notesPath -Value $notes -Encoding UTF8

# --- 4. repository / tag -------------------------------------------------
if ($CreateRepo) {
    Write-Host "  ensuring repository $Repo exists..."
    if (-not (Test-GhCommand @('repo', 'view', $Repo))) {
        & gh repo create $Repo --public --description "Windows software marketplace for WinGet, Microsoft Store, GitHub, Scoop and Chocolatey" --source . --remote origin --push
        if ($LASTEXITCODE -ne 0) { throw 'Could not create the repository.' }
    }
}

if ($Publish -and (Test-Path (Join-Path $repoRoot '.git'))) {
    # A repository created on github.com has no local remote yet; wire it up so the
    # tag push below works without extra manual steps.
    $remotes = & git remote
    if ($remotes -notcontains 'origin') {
        Write-Host "  adding remote origin -> https://github.com/$Repo.git"
        & git remote add origin "https://github.com/$Repo.git"
        if ($LASTEXITCODE -ne 0) { throw 'Could not add the origin remote.' }
    }
}

if (Test-Path (Join-Path $repoRoot '.git')) {
    $existing = & git tag --list $tag
    if ($existing) {
        Write-Host "  tag $tag already exists" -ForegroundColor Yellow
    }
    elseif ($Publish) {
        & git tag -a $tag -m "Open Store $Version"
        if ($LASTEXITCODE -ne 0) { throw "Could not create tag $tag." }
        & git push origin $tag
        if ($LASTEXITCODE -ne 0) { throw "Could not push tag $tag." }
    }
}

# --- 5. publish ----------------------------------------------------------
if (-not $Publish) {
    Write-Host ''
    Write-Host '  Built only. To publish this release, run:' -ForegroundColor Yellow
    Write-Host "    powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1 -Publish"
    Write-Host ''
    Write-Host '  Or create the release by hand:' -ForegroundColor DarkGray
    Write-Host "    gh release create $tag `"$msiPath`" --repo $Repo --title `"Open Store $Version`" --notes-file `"$notesPath`""
    return
}

Write-Host '  creating GitHub release...'
$ghArgs = @('release', 'create', $tag, $msiPath, '--repo', $Repo, '--title', "Open Store $Version", '--notes-file', $notesPath)
if ($Prerelease) { $ghArgs += '--prerelease' }
& gh @ghArgs
if ($LASTEXITCODE -ne 0) { throw 'gh release create failed.' }

$url = & gh release view $tag --repo $Repo --json url --jq '.url'
Write-Host ''
Write-Host "  Released: $url" -ForegroundColor Green
Write-Host "  MSI:      $msiPath"
Write-Host "  SHA256:   $sha256"
