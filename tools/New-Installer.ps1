<#
.SYNOPSIS
    Builds the Open Store Windows installer (MSI).

.DESCRIPTION
    Publishes the app self-contained for the requested platform, generates the WiX
    component list from the published files, then builds a per-machine MSI with a
    Start Menu shortcut and an Add/Remove Programs entry.

    The generated file is deterministic: component GUIDs are derived from the file's
    path inside the install folder, so upgrades replace the same components instead
    of accumulating duplicates.

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\New-Installer.ps1

.EXAMPLE
    powershell -NoProfile -ExecutionPolicy Bypass -File tools\New-Installer.ps1 -Version 1.1.0
#>
[CmdletBinding()]
param(
    [string]$Version,
    [ValidateSet('x64', 'arm64')]
    [string]$Platform = 'x64',
    [string]$Configuration = 'Release',
    # Reuse an existing publish folder instead of running dotnet publish again.
    [switch]$SkipPublish,
    # Optional Authenticode certificate. Without one the MSI is unsigned.
    [string]$PfxPath,
    [string]$PfxPassword
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not $Version) {
    $props = Join-Path $repoRoot 'Directory.Build.props'
    $match = Select-String -Path $props -Pattern '<Version>([^<]+)</Version>'
    $Version = if ($match) { $match.Matches[0].Groups[1].Value } else { '1.0.0' }
}

# MSI product versions allow at most three numeric parts.
$numericVersion = ($Version -split '[-+]')[0]
if ($numericVersion -notmatch '^\d+(\.\d+){0,2}$') {
    throw "Version '$Version' cannot be used as an MSI product version. Use major.minor.build."
}

$publishDir = Join-Path $repoRoot "artifacts\publish\win-$Platform"
$installerDir = Join-Path $repoRoot 'artifacts\installer'
$outputName = "OpenStore-$numericVersion-$Platform.msi"
$outputPath = Join-Path $installerDir $outputName

Write-Host "Open Store installer $numericVersion ($Platform)" -ForegroundColor Cyan

# --- 1. publish -----------------------------------------------------------
if (-not $SkipPublish) {
    Write-Host '  publishing self-contained build...'
    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    $project = Join-Path $repoRoot 'src\OpenStore.App\OpenStore.App.csproj'
    & dotnet publish $project -c $Configuration -r "win-$Platform" --self-contained true `
        -p:WindowsPackageType=None -p:Platform=$Platform -o $publishDir -v quiet
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
}

if (-not (Test-Path (Join-Path $publishDir 'OpenStore.exe'))) {
    throw "OpenStore.exe was not found in $publishDir. Remove -SkipPublish and rebuild."
}

# --- 2. generate the component list --------------------------------------
Write-Host '  generating component list...'
New-Item -ItemType Directory -Force -Path $installerDir | Out-Null

function Get-StableGuid([string]$text) {
    $md5 = [System.Security.Cryptography.MD5]::Create()
    try {
        $bytes = $md5.ComputeHash([System.Text.Encoding]::UTF8.GetBytes($text.ToLowerInvariant()))
    }
    finally { $md5.Dispose() }
    return ([guid]::new([byte[]]$bytes)).ToString().ToUpperInvariant()
}

function Get-SafeId([string]$text, [string]$prefix) {
    $clean = ($text -replace '[^A-Za-z0-9_]', '_')
    if ($clean.Length -eq 0) { $clean = 'Root' }
    # MSI identifiers are limited to 72 characters, so long paths are truncated and
    # disambiguated with a hash. Without the hash, two long names can collide.
    if ($clean.Length -gt 48) {
        $hash = (Get-StableGuid $text).Replace('-', '').Substring(0, 8)
        $clean = $clean.Substring(0, 48) + '_' + $hash
    }
    return "${prefix}_$clean"
}

$rootPath = (Resolve-Path $publishDir).Path
$entries = Get-ChildItem $rootPath -Recurse -File | ForEach-Object {
    [pscustomobject]@{
        Relative = $_.FullName.Substring($rootPath.Length).TrimStart('\')
        FullName = $_.FullName
    }
}

# Build the directory tree so nested folders (localization, Assets) install in place.
$nodes = @{}
$nodes[''] = [pscustomobject]@{ Id = 'INSTALLFOLDER'; Name = ''; Children = [System.Collections.Generic.List[string]]::new(); Files = [System.Collections.Generic.List[object]]::new() }

foreach ($entry in $entries) {
    $segments = $entry.Relative -split '\\'
    $current = ''
    for ($i = 0; $i -lt $segments.Count - 1; $i++) {
        $parent = $current
        $current = if ($current) { "$current\$($segments[$i])" } else { $segments[$i] }
        if (-not $nodes.ContainsKey($current)) {
            $nodes[$current] = [pscustomobject]@{
                Id       = Get-SafeId ($current -replace '\\', '_') 'DIR'
                Name     = $segments[$i]
                Children = [System.Collections.Generic.List[string]]::new()
                Files    = [System.Collections.Generic.List[object]]::new()
            }
            $nodes[$parent].Children.Add($current)
        }
    }
    $nodes[$current].Files.Add($entry)
}

$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine('<!-- Generated by tools/New-Installer.ps1. Do not edit; rerun the script instead. -->')
[void]$sb.AppendLine('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
[void]$sb.AppendLine('  <Fragment>')
[void]$sb.AppendLine('    <StandardDirectory Id="ProgramFiles64Folder">')
[void]$sb.AppendLine('      <Directory Id="INSTALLFOLDER" Name="Open Store">')

function Write-DirectoryNode([string]$key, [int]$depth) {
    $node = $nodes[$key]
    $indent = ' ' * $depth
    [void]$sb.AppendLine("$indent<Directory Id=""$($node.Id)"" Name=""$($node.Name)"">")
    foreach ($child in ($node.Children | Sort-Object)) { Write-DirectoryNode $child ($depth + 2) }
    [void]$sb.AppendLine("$indent</Directory>")
}

$rootNode = $nodes['']
foreach ($child in ($rootNode.Children | Sort-Object)) { Write-DirectoryNode $child 8 }

[void]$sb.AppendLine('      </Directory>')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('    <StandardDirectory Id="ProgramMenuFolder">')
[void]$sb.AppendLine('      <Directory Id="ApplicationProgramsFolder" Name="Open Store" />')
[void]$sb.AppendLine('    </StandardDirectory>')
[void]$sb.AppendLine('  </Fragment>')
[void]$sb.AppendLine()
[void]$sb.AppendLine('  <Fragment>')
[void]$sb.AppendLine('    <ComponentGroup Id="AppFiles">')

$componentCount = 0
foreach ($key in ($nodes.Keys | Sort-Object)) {
    $node = $nodes[$key]
    if ($node.Files.Count -eq 0) { continue }
    $directoryId = $node.Id
    foreach ($file in ($node.Files | Sort-Object Relative)) {
        $componentId = Get-SafeId ($file.Relative -replace '\\', '_') 'CMP'
        $componentGuid = Get-StableGuid $file.Relative
        $escapedSource = [System.Security.SecurityElement]::Escape($file.FullName)
        $escapedName = [System.Security.SecurityElement]::Escape((Split-Path -Leaf $file.FullName))
        [void]$sb.AppendLine("      <Component Id=""$componentId"" Directory=""$directoryId"" Guid=""$componentGuid"">")
        [void]$sb.AppendLine("        <File Id=""$($componentId)_File"" Source=""$escapedSource"" Name=""$escapedName"" KeyPath=""yes"" />")
        [void]$sb.AppendLine('      </Component>')
        $componentCount++
    }
}

[void]$sb.AppendLine('    </ComponentGroup>')
[void]$sb.AppendLine('  </Fragment>')
[void]$sb.AppendLine('</Wix>')

$generatedPath = Join-Path $installerDir 'Generated.wxs'
Set-Content -Path $generatedPath -Value $sb.ToString() -Encoding UTF8
Write-Host "  $componentCount components from $($entries.Count) files" -ForegroundColor DarkGray

# --- 3. build the MSI ----------------------------------------------------
Write-Host '  building MSI...'
$env:PATH = "$env:USERPROFILE\.dotnet\tools;$env:PATH"
$wix = 'wix'
if (-not (Get-Command $wix -ErrorAction SilentlyContinue)) { throw 'The WiX toolset is not installed. Run: dotnet tool install --global wix --version 5.0.2' }

$iconPath = Join-Path $repoRoot 'assets\app.ico'
$licensePath = Join-Path $repoRoot 'installer\License.rtf'
$projectUrl = 'https://github.com/mjt28934/open-store'

& $wix build `
    (Join-Path $repoRoot 'installer\OpenStore.wxs') `
    $generatedPath `
    -ext WixToolset.UI.wixext `
    -arch "x64" `
    -d "Version=$numericVersion" `
    -d "IconPath=$iconPath" `
    -d "LicenseRtf=$licensePath" `
    -d "ProjectUrl=$projectUrl" `
    -o $outputPath
if ($LASTEXITCODE -ne 0) { throw "wix build failed with exit code $LASTEXITCODE." }

# --- 4. optional signing -------------------------------------------------
if ($PfxPath) {
    if (-not (Test-Path $PfxPath)) { throw "Certificate not found: $PfxPath" }
    Write-Host '  signing MSI...'
    $signtool = Get-ChildItem "$env:ProgramFiles(x86)\Windows Kits\10\bin" -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $signtool) { throw 'signtool.exe was not found. Install the Windows SDK or sign the MSI manually.' }
    & $signtool.FullName sign /fd SHA256 /f $PfxPath /p $PfxPassword /tr http://timestamp.digicert.com /td SHA256 $outputPath
    if ($LASTEXITCODE -ne 0) { throw "Signing failed with exit code $LASTEXITCODE." }
}

$hash = (Get-FileHash -Path $outputPath -Algorithm SHA256).Hash
$sizeMb = [math]::Round((Get-Item $outputPath).Length / 1MB, 1)

Write-Host ''
Write-Host "  MSI:    $outputPath" -ForegroundColor Green
Write-Host "  Size:   $sizeMb MB"
Write-Host "  SHA256: $hash"
Write-Host ''
Write-Host '  Install:   Start-Process msiexec.exe -ArgumentList "/i `"$outputPath`"" -Verb RunAs'
Write-Host '  Silent:    msiexec /i OpenStore.msi /qn'
Write-Host '  Uninstall: msiexec /x OpenStore.msi /qn'
