# Open Store

A Windows 11 desktop software marketplace and package manager built with .NET 10 and
WinUI 3. Open Store brings Microsoft Store, WinGet, GitHub Releases, Scoop and Chocolatey
into one Fluent window, and it can install, update and remove software for real — there
are no sample rows, simulated progress bars or hardcoded catalog entries.

```
Home · Discover · Applications · Updates · Installed · Downloads · Categories · Sources · Settings
```

## What it actually does

| Area | Behaviour |
| --- | --- |
| Search | Fans out to every enabled source in parallel and paints results as each source answers. A slow source cannot block the others; unreachable sources are reported separately from "no match". |
| Install | Resolves the package, picks the right installer for the host architecture, verifies it, then runs it silently when a documented switch exists or interactively when it does not. Cancellable, with a timeout and a clear error. |
| Updates | Compares installed versions against the source catalog, groups by app, and can update one app or all of them. Major updates are opt-in. |
| Inventory | Reads the real installed-application list from the registry and MSIX, extracts real icons, and shows per-app actions. |
| Sources | Every integration is a separate `IPackageSource`, so new sources (EXE/MSI/portable indexes) only need one class. |

## Install

Download `OpenStore-<version>-x64.msi` from the
[latest release](https://github.com/mjt28934/open-store/releases/latest) and run it.
Windows asks for administrator rights once, because the app installs for all users
into `C:\Program Files\Open Store` and adds a Start menu shortcut.

From a command prompt:

```powershell
# Interactive wizard
Start-Process msiexec.exe -ArgumentList "/i OpenStore-1.0.0-x64.msi" -Verb RunAs

# Silent install / uninstall
msiexec /i OpenStore-1.0.0-x64.msi /qn
msiexec /x OpenStore-1.0.0-x64.msi /qn
```

Uninstalling removes the program files, the shortcut and the **Settings > Apps** entry.
Your settings, downloads and logs in `%LOCALAPPDATA%\Open Store` are kept, so a
reinstall keeps your configuration. Delete that folder to reset the app completely.

> The downloadable MSI is not code-signed, so SmartScreen may warn the first time.
> Each release lists the installer's SHA256; compare it before running.

## Requirements

- Windows 11 (or Windows 10 1809+) x64.
- [.NET 10 SDK](https://dotnet.microsoft.com/download) to build.
- WinGet for the WinGet and Microsoft Store sources (ships with Windows 11).
- Chocolatey and/or Scoop only if you want to install from those sources. Browsing works without them; installing reports clearly when the CLI is missing.
- Visual Studio 2022/2026 with the Windows application packaging tools for MSIX builds
  (the Appx MSBuild tasks are located automatically when present).

## Build and run

```powershell
dotnet restore "Open Store.slnx"
dotnet build "Open Store.slnx" -c Debug
dotnet test tests\OpenStore.Core.Tests\OpenStore.Core.Tests.csproj
```

Run the unpackaged build:

```powershell
src\OpenStore.App\bin\Debug\net10.0-windows10.0.19041.0\win-x64\OpenStore.exe
```

The project defaults to `WindowsPackageType=None`, so a plain build always produces a
normal EXE. Debug output, logs and data live under `%LocalAppData%\Open Store`.

## Package as MSIX

```powershell
powershell -ExecutionPolicy Bypass -File tools\Pack.ps1
```

The script generates the tile images, creates a self-signed `CN=Open Store` development
certificate, trusts it for the current user, publishes the MSIX and signs it with
`signtool` from the Windows SDK. The package lands in
`src\OpenStore.App\bin\x64\Release\net10.0-windows10.0.19041.0\win-x64\AppPackages\`.

Installing a sideloaded package validates the whole certificate chain, so the certificate
also has to be trusted machine-wide. From an elevated prompt:

```powershell
certutil -addstore -f Root artifacts\devcert.cer
certutil -addstore -f TrustedPeople artifacts\devcert.cer
Add-AppxPackage -Path "<path to OpenStore.App_1.0.0.0_x64.msix>"
```

Alternatively enable Developer Mode (Settings → System → For developers) and register
the loose layout in `bin\...\win-x64\AppxManifest.xml`. For public distribution, sign with
a real code-signing certificate and change `Publisher` in `Package.appxmanifest` to match.

The unpackaged EXE stays available at the same time; packaging is opt-in on the command
line and does not change the default build.

## Portable / unpackaged release build

```powershell
dotnet publish src\OpenStore.App\OpenStore.App.csproj -c Release -r win-x64 -p:WindowsPackageType=None
```

`WindowsAppSDKSelfContained=true` bundles the Windows App SDK, so the output runs without
installing the Windows App Runtime. The .NET 10 desktop runtime is still required
(`SelfContained=false`); add `-p:SelfContained=true` for a fully standalone folder.

## Build the installer (MSI)

`tools\New-Installer.ps1` publishes a self-contained build, generates the WiX component
list from the published files, and produces a per-machine MSI with a Start menu shortcut
and an Add/Remove Programs entry.

```powershell
# One-time tool install
dotnet tool install --global wix --version 5.0.2
wix extension add -g WixToolset.UI.wixext/5.0.2

# Build artifacts\installer\OpenStore-<version>-x64.msi
powershell -NoProfile -ExecutionPolicy Bypass -File tools\New-Installer.ps1
```

The MSI is unsigned by default. To sign it with an Authenticode certificate:

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\New-Installer.ps1 `
    -PfxPath cert.pfx -PfxPassword <password>
```

Component GUIDs are derived from each file's install path, so upgrades replace the same
components instead of piling up duplicates. The `UpgradeCode` in
`installer\OpenStore.wxs` must never change, or upgrades become side-by-side installs.

### Publish a release

```powershell
gh auth login                                    # once
powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1            # build only
powershell -NoProfile -ExecutionPolicy Bypass -File tools\Release.ps1 -Publish   # tag + GitHub release
```

`tools\Release.ps1` runs the tests, builds the MSI, writes release notes with the
installer's SHA256, tags `v<version>`, and uploads the MSI. Pass `-CreateRepo` on the
very first release to create the GitHub repository. Bump `<Version>` in
`Directory.Build.props` before releasing a new build.

## Sources

| Source | Catalog | Install |
| --- | --- | --- |
| **WinGet** | Manifests via the jsDelivr CDN and the local `winget` index | `winget install --id … --source winget`, hash-checked by WinGet |
| **Microsoft Store** | `winget search --source msstore` / product ids | `winget install --source msstore` |
| **Chocolatey** | Public OData feed (no CLI needed) | `choco install -y`, requires the Chocolatey client |
| **Scoop** | Bucket indexes over HTTPS (no CLI needed) | `scoop install`, requires Scoop |
| **GitHub** | Releases API, optionally with a personal token | Assets go through the shared verified download/install pipeline |

Microsoft Store identifiers are 12-character product ids. GitHub asset installs are
restricted to a curated classification that rejects link-list repositories, and every
asset is downloaded by the shared `DownloadManager` and launched by `InstallerEngine` —
never by the source itself.

The GitHub source works anonymously at the API rate limit. Adding a token in
**Sources → GitHub** raises the limit; tokens are stored with DPAPI.

## Security model

- All network access is HTTPS. Downloads go to a managed cache and can be cancelled.
- Checksums are checked where the source publishes one (WinGet, Chocolatey, Scoop and
  GitHub release digests), and Authenticode signatures are verified with
  `WinVerifyTrust` before an EXE/MSI is started.
- Unsigned or untrusted binaries are never launched silently; the details page shows the
  publisher, signature state and the verification summary.
- Processes are started with argument lists (no shell string interpolation), a timeout,
  and a `CancellationToken`.
- Tokens never touch settings files: they are encrypted with DPAPI per user.
- Every operation is logged to `%LocalAppData%\Open Store\logs`.

## Data locations

| Path | Contents |
| --- | --- |
| `%LocalAppData%\Open Store\openstore.db` | Operation log and cached catalog entries (SQLite) |
| `%LocalAppData%\Open Store\settings.json` | User settings |
| `%LocalAppData%\Open Store\shelves.json` | Cached Home shelves (12-hour freshness, painted instantly) |
| `%LocalAppData%\Open Store\icons` | Cached package and installed-app icons |
| `%LocalAppData%\Open Store\logs` | Daily rolling logs |
| `%UserProfile%\Downloads\Open Store` | Default download directory (configurable) |

## Project layout

```
src/OpenStore.Core      Models, sources, catalog, installer engine, storage, security
src/OpenStore.App       WinUI 3 shell, pages, view models, controls, services
tests/OpenStore.Core.Tests  Parser, paging/merge and catalog regression tests
tools/OpenStore.Diagnostics CLI that exercises the Core services without the UI
tools/New-AppIcon.ps1   Regenerates assets/app.ico and assets/app.png
tools/New-MsixAssets.ps1  Renders the MSIX tile images
tools/Pack.ps1          Builds, signs and reports the MSIX
```

## Known limitations

- `winget --source msstore` is network-sensitive and occasionally fails with
  `0x80072EE2`; the UI reports the source as unreachable instead of showing an empty list.
- WinGet `show` is slow on a cold index (~40 s for a batch) and intermittently returns a
  transport error. Details requests retry once, and enrichment is skipped for shelves.
- Chocolatey and Scoop can be browsed without their clients, but installing requires the
  CLI to be installed and on `PATH`.
- Sideloaded MSIX packages need the signing certificate trusted machine-wide or Developer
  Mode enabled, as described above.
- In-app self-update is not built in yet. Updates are applied by installing a newer MSIX
  (`Add-AppxPackage` or an `.appinstaller` feed) over the current one.
