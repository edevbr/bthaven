# Development guide

## Quick start

### Requirements

- **Windows (application, probes, integration tests):** Windows 11 build 22621 (22H2) or newer. Windows
  projects target `net10.0-windows10.0.26100.0` with `SupportedOSPlatformVersion` 10.0.22621.0 (the packaged
  app's `TargetPlatformMinVersion` is 10.0.17763.0); .NET SDK 10.0.400 or newer — a per-user install is enough
  (verified with 10.0.401); Windows SDK 10.0.26100 targeting pack, restored from NuGet; Windows App SDK 2.4.0
  runtime and WinUI 3 tooling to run `BTHaven.App` as a packaged (MSIX) app; a Bluetooth adapter reporting
  Classic and/or LE support. x64 is the configured solution platform. Enumeration works without a paired
  device; battery, A2DP and HFP evidence requires real hardware.
- **Cross-platform (core library and unit tests only):** any OS with the .NET 10 SDK. `src/BTHaven.Core` and
  `tests/BTHaven.Core.Tests` target plain `net10.0`; both were built and executed on Linux x64.

### 1. Build and test the cross-platform core (no Windows required)

```bash
# requires .NET SDK 10.0.400+; a per-user install works:
#   curl -sSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0 --install-dir "$HOME/.dotnet"
export PATH="$HOME/.dotnet:$PATH"

dotnet build src/BTHaven.Core/BTHaven.Core.csproj -c Release
dotnet test  tests/BTHaven.Core.Tests/BTHaven.Core.Tests.csproj -c Release
```

### 2. Build on Windows

```powershell
git clone https://github.com/edevbr/bthaven.git
cd bthaven
# add a per-user SDK to PATH if needed
$env:Path = "$env:USERPROFILE\.dotnet;$env:Path"
dotnet restore BTHaven.slnx --locked-mode
dotnet build BTHaven.slnx -c Release -p:Platform=x64 --no-restore
dotnet test tests/BTHaven.Core.Tests/BTHaven.Core.Tests.csproj -c Release --no-restore
dotnet test tests/BTHaven.IntegrationTests/BTHaven.IntegrationTests.csproj -c Release --no-restore `
  --filter "RequiresHardware!=Bluetooth&RequiresHardware!=Audio&RequiresHardware!=BluetoothAudio"
```

The same commands work from Git Bash with its shell syntax.

### 3. Run the WinUI app

After building, launch the existing output through the package-aware MSBuild target:

```powershell
dotnet msbuild src/BTHaven.App/BTHaven.App.csproj -t:Run -p:Platform=x64 -p:Configuration=Release -p:WinAppRunDetach=true
```

The target passes the build-output folder directly to `winapp.exe`, registers a development identity, and
launches through the AUMID. The first launch requires the Windows App Runtime `2.4.0` framework, main,
singleton and DDLM packages registered for the current user; their MSIX files are under the restored
`microsoft.windowsappsdk.runtime\2.4.0\tools\MSIX\win10-x64` NuGet directory.

### 4. Run the probes on Windows

Run each probe individually so its structured output can be inspected:

```text
dotnet run --project probes/01-device-enumeration -c Release -- --watch-seconds 5
dotnet run --project probes/02-battery -c Release
dotnet run --project probes/03-a2dp-sink -c Release -- --exercise-first --hold-seconds 15
dotnet run --project probes/04-phone-hfp -c Release
dotnet run --project probes/05-call-audio-routing -c Release
dotnet run --project probes/06-device-inspection -c Release
```

| Probe | What it observes | Arguments |
|---|---|---|
| `01-device-enumeration` | snapshot and `DeviceWatcher` observations for Bluetooth Classic and LE | `--watch-seconds <n>` — how long to keep the watcher open |
| `02-battery` | Windows battery reports, association properties, GATT `0x180F`/`0x2A19` | — |
| `03-a2dp-sink` | `AudioPlaybackConnection` discovery plus optional open/hold/close exercise | `--device-id <id>`, `--exercise-first` (first ID from `GetDeviceSelector()`), `--hold-seconds <n>` |
| `04-phone-hfp` | `PhoneLineTransportDevice` runtime, selector, access, registration, connect — discovery-only by default | `--request-access`, `--register`, `--connect` (opt-in; can change per-user Windows call integration state) |
| `05-call-audio-routing` | Core Audio / WASAPI render and capture endpoint and format inventory | — |
| `06-device-inspection` | detailed Windows device properties, GATT and RFCOMM observations | — |

```text
dotnet run --project probes/04-phone-hfp -c Release -- --request-access --register --connect
```

## Verification

- `tests/BTHaven.Core.Tests` — xUnit tests over the domain core: battery provider chain, battery state, battery
  history and alert policy, device model/projection/filtering/search, preference book, A2DP reconnect policy,
  session timeline, setup/health report and settings policy. Passes on Linux x64 (verified with .NET SDK
  10.0.401).
- `tests/BTHaven.IntegrationTests` — Windows service regression tests plus live `DeviceWatcher`, WASAPI and
  A2DP checks. Tests tagged `RequiresHardware` are excluded from CI, and the one that opens a real A2DP
  connection is also skipped unless `BTHAVEN_HARDWARE_TESTS=1` and `BTHAVEN_A2DP_TARGET=<device id>` are set.
- `probes/` — executable evidence for every restricted Windows path.

The Windows-targeted projects cannot be executed on Linux or macOS; with the .NET SDK on Linux they fail closed
(`NETSDK1100`), and `BTHaven.App` additionally needs the Windows-only XAML compiler. Compile-only success is not
runtime evidence: enumerating a device, opening A2DP or reading a battery percentage requires Windows and real
hardware. Run the hardware tests deliberately, on a machine with the hardware attached and with BTHaven closed
(a second process opening the same A2DP target can take the audio away from the app):

```powershell
$env:BTHAVEN_HARDWARE_TESTS = '1'
$env:BTHAVEN_A2DP_TARGET = '<device id>'
dotnet test tests/BTHaven.IntegrationTests -c Release
```

## CI/CD

[`.github/workflows/ci.yml`](../.github/workflows/ci.yml) (read by Gitea Actions; run status on the repository's
[Actions tab](https://github.com/edevbr/bthaven/actions)) has read-only `contents` permission. The
`core` job runs on **push to `main`**, **pull requests** and **manual dispatch**; the Windows job runs only on
manual dispatch, because the Gitea instance has Linux runners. It needs a Windows `act_runner` registered with
the label `windows-latest:host`. Until one exists, run the Windows build and tests locally before a push:

| Job | Runner | What it does |
|---|---|---|
| `core` | `ubuntu-latest` | Restores the core test project with `--locked-mode` and runs `BTHaven.Core.Tests` in Release — a real build-and-run, not compile-only |
| `build-and-test` | `windows-latest`, manual only (30 min timeout) | Restores `BTHaven.slnx` with `--locked-mode`, builds `Release`/`x64`, runs `BTHaven.Core.Tests` and the hardware-free subset of `BTHaven.IntegrationTests` (`HARDWARE_TRAIT_FILTER`), then runs `build/check-packaging-safety.ps1` (syntax-only check of the installer scripts; never installs packages nor touches certificate stores) |

Both jobs select the SDK through `global.json`. The `packages.lock.json` files pin the resolved dependency graph;
when a package reference changes, restore locally and commit the updated lock file with the change. The language
version, analysis level and lock-file restore are set once in [`Directory.Build.props`](../Directory.Build.props).

## Packaging and distribution

Signing uses a code-signing certificate in the local store; the private key never leaves it by default.

```powershell
# Creates a new non-exportable signing certificate in CurrentUser\My and prints its thumbprint.
# An existing certificate is reused only when asked for: .\build\make-cert.ps1 -Thumbprint '<thumbprint>'
.\build\make-cert.ps1

# Raise Identity Version in src\BTHaven.App\Package.appxmanifest first: Windows refuses a different build
# that reuses an installed version (0x80073CFB). Then publish the signed sideload MSIX.
.\build\package.ps1 -Thumbprint '<thumbprint>'

# Assemble a shareable folder (must be a NEW directory; nothing existing is overwritten).
.\build\copy-to-desktop.ps1 -PackagePath '<path-to-signed-package>.msix' -Destination '<new-folder>'

# Withdraw the trust of an old or leaked certificate (elevated PowerShell; asks before each removal).
.\build\remove-trust.ps1 -Thumbprint '<old thumbprint>'
```

The prepared folder contains the signed package, public `.cer`, installer and signed dependencies — never a PFX.
The end user runs `INSTALL.cmd`, which uses `-ExecutionPolicy Bypass` for that process only (a Group Policy
setting still wins). Only the certificate import elevates, running fixed code instead of a file from the shared
folder, with explicit full-thumbprint confirmation before trusting the publisher in
`LocalMachine\TrustedPeople`. `Root` is never modified. An untrusted
certificate result is not proof of package integrity: installation requires a valid signature matching the
expected signer after explicit trust, and dependencies require valid signatures.
`.\build\check-packaging-safety.ps1` parses the active scripts and rejects a distribution folder carrying
private-key material.

> [!WARNING]
> **Never share a PFX.** It holds the private key that allows signing packages as this publisher, and every
> machine that trusts the certificate would accept them. Earlier installers did ship one: create a new
> certificate and run `remove-trust.ps1` with the old thumbprint on every machine that used them.

## Privacy

Local logs under `%LOCALAPPDATA%\BTHaven\Logs` keep raw identifiers for troubleshooting. BTHaven has no
automated log or diagnostics upload path; users can still copy or share these files, so raw logs should not be
published.

<details>
<summary>What the log viewer and the diagnostics export contain</summary>

The log viewer opens redacted by default and can reveal raw identifiers for local troubleshooting; either way,
Copy puts only the redacted snapshot on the clipboard, and the redacted pseudonyms exist for that one view and
are not persisted. Device aliases, pins, favorites and search queries are local display state: they are never
logged, never exported and never replace the device id used for identity and correlation. Battery history and
alerts stay in memory, and the in-session timeline is never persisted or exported.

Diagnostics ZIPs replace identities with random per-export pseudonyms
(`redacted:<per-export token>:<sequence>`), shared across the JSON payload and log entries within that export.
Names and free-text errors are redacted; service, RFCOMM and protocol UUIDs and diagnostic metadata are
retained. The archive does include the live battery diagnostic snapshot (current percentage, charging state and
source) and the inspection battery observations, while the opt-in battery history, the alert state, the session
timeline, audio buffers, phone numbers and caller IDs are excluded — and the ZIP is written locally. Each
archive also contains `manifest.json`, which lists the entries, the privacy rules and how complete each section
is, without any raw identifier. This is pseudonymization, not full anonymity: timestamps, capabilities and other
retained metadata can still identify or correlate a device. Review an export before sharing it. See
[`docs/architecture.md`](architecture.md#diagnostics).
</details>

## Documentation

- [`docs/architecture.md`](architecture.md) — layer boundaries, contracts and audio paths
- [`docs/bluetooth-profiles.md`](bluetooth-profiles.md) — profile map with live evidence and official references
- [`docs/capabilities.md`](capabilities.md) — capability, packaging and permission classification
- [`docs/hfp-feasibility.md`](hfp-feasibility.md) — the call-audio gate, its current result and alternatives
- [`docs/limitations.md`](limitations.md) — known limitations and non-assumptions
- [`docs/probe-results.md`](probe-results.md) — the evidence ledger for the development machine
- [`probes/README.md`](../probes/README.md) — probe index

