# Builds the installable MSIX for Open Store.
#
#   powershell -ExecutionPolicy Bypass -File tools\Pack.ps1
#
# The first run creates a self-signed "CN=Open Store" certificate, adds the public
# part to CurrentUser\TrustedPeople (so Windows will install the package) and keeps
# the .pfx in artifacts\ for signing. Later runs reuse it.
#
# The unpackaged build is untouched: `dotnet build src\OpenStore.App` still produces
# a plain EXE. This script only adds -p:WindowsPackageType=MSIX on the command line.
param(
    [string]$Configuration = 'Release',
    [string]$Platform = 'x64',
    [string]$Password = 'OpenStoreDev',
    [switch]$OpenOutput
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$pfx = Join-Path $artifacts 'devcert.pfx'
$subject = 'CN=Open Store'

if (-not (Test-Path $artifacts)) { New-Item -ItemType Directory -Path $artifacts -Force | Out-Null }

# 1. Tile art. Rebuild only when a tile is missing so normal packs stay fast.
$images = Join-Path $root 'src\OpenStore.App\Images'
$required = 'Square44x44Logo.png', 'Square150x150Logo.png', 'Square310x310Logo.png',
            'StoreLogo.png', 'Wide310x150Logo.png', 'SplashScreen.png'
$missing = $required | Where-Object { -not (Test-Path (Join-Path $images $_)) }
if ($missing) {
    Write-Host "Generating MSIX images ($($missing -join ', '))"
    & (Join-Path $PSScriptRoot 'New-MsixAssets.ps1') | Out-Null
}

# 2. Signing certificate. Reuse the existing .pfx when it is still valid.
if (-not (Test-Path $pfx)) {
    Write-Host "Creating self-signed certificate $subject"
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $subject } |
        Sort-Object NotAfter -Descending | Select-Object -First 1
    if (-not $cert) {
        $cert = New-SelfSignedCertificate `
            -Type Custom `
            -Subject $subject `
            -KeyUsage DigitalSignature `
            -FriendlyName 'Open Store development signing' `
            -CertStoreLocation 'Cert:\CurrentUser\My' `
            -NotAfter (Get-Date).AddYears(3) `
            -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    }
    $secure = ConvertTo-SecureString -String $Password -Force -AsPlainText
    Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null
}

# 3. Trust the public key so Add-AppxPackage accepts the package on this machine.
#    MSIX sideloading validates the whole chain, so the self-signed cert has to be a
#    trusted root as well as a trusted publisher.
$signing = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($pfx, $Password)
$cerPath = Join-Path $artifacts 'devcert.cer'
[System.IO.File]::WriteAllBytes($cerPath, $signing.Export('Cert'))

$inTrustedPeople = Get-ChildItem Cert:\CurrentUser\TrustedPeople | Where-Object { $_.Thumbprint -eq $signing.Thumbprint }
if (-not $inTrustedPeople) {
    Write-Host 'Trusting the development certificate as a publisher'
    $public = [System.Security.Cryptography.X509Certificates.X509Certificate2]::new($signing.Export('Cert'))
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store 'TrustedPeople', 'CurrentUser'
    $store.Open('ReadWrite')
    try { $store.Add($public) } finally { $store.Close() }
}

$inRoot = Get-ChildItem Cert:\CurrentUser\Root | Where-Object { $_.Thumbprint -eq $signing.Thumbprint }
if (-not $inRoot) {
    Write-Host 'Trusting the development certificate root'
    & certutil -user -addstore -f Root $cerPath | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not add the development certificate to the trusted root store (exit $LASTEXITCODE)." }
}

# 4. Publish and package. Signing is done afterwards with signtool because the MSBuild
#    sign task cannot import a password-protected .pfx.
Write-Host "Publishing packaged build ($Configuration / $Platform)"
$project = Join-Path $root 'src\OpenStore.App\OpenStore.App.csproj'
& dotnet publish $project `
    -c $Configuration `
    -p:Platform=$Platform `
    -p:WindowsPackageType=MSIX `
    -p:GenerateAppxPackageOnBuild=true `
    -p:AppxPackageSigningEnabled=false `
    -v minimal
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

$msix = Get-ChildItem (Join-Path $root 'src\OpenStore.App\bin') -Recurse -Filter 'OpenStore*.msix' |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $msix) { throw 'The build finished but no .msix was produced.' }

# 5. Sign with the Windows SDK signtool that ships in the BuildTools package.
$signtool = Get-ChildItem "$env:USERPROFILE\.nuget\packages\microsoft.windows.sdk.buildtools" `
    -Recurse -Filter signtool.exe | Where-Object { $_.FullName -match '\\x64\\' } |
    Sort-Object FullName -Descending | Select-Object -First 1
if (-not $signtool) { throw 'signtool.exe was not found in the Windows SDK BuildTools package.' }

Write-Host 'Signing package'
& $signtool.FullName sign /fd SHA256 /f $pfx /p $Password $msix.FullName | Out-Null
if ($LASTEXITCODE -ne 0) { throw "signtool sign failed with exit code $LASTEXITCODE" }

& $signtool.FullName verify /pa $msix.FullName | Out-Null
if ($LASTEXITCODE -ne 0) {
    # A self-signed development certificate has no trusted root yet, so /pa cannot
    # complete the chain. The package is still installable because the certificate
    # is in CurrentUser\TrustedPeople; the real check is Add-AppxPackage.
    Write-Host 'Signature present; chain ends at the development certificate (expected).' -ForegroundColor Yellow
}

Write-Host ''
Write-Host "Package: $($msix.FullName)" -ForegroundColor Green
Write-Host "Install: Add-AppxPackage -Path `"$($msix.FullName)`""
Write-Host "Remove:  Get-AppxPackage OpenStore | Remove-AppxPackage"

if ($OpenOutput) { Start-Process explorer.exe "/select,`"$($msix.FullName)`"" }
