<div align="center">

<img src="assets/branding/bthaven-icon.svg" width="110" alt="BTHaven icon">

# BTHaven

**A native Windows 11 Bluetooth hub that only reports what it can prove — device inventory, battery with
provenance, A2DP media playback from a paired phone, and an evidence-gated investigation of HFP call audio.**

![License: MIT](https://img.shields.io/badge/license-MIT-16a34a)
![.NET](https://img.shields.io/badge/.NET-10.0-512bd4)
![Platform](https://img.shields.io/badge/platform-Windows%2011%20x64-0078d4)

[Features](#features) · [How it works](#how-it-works) · [Quick start](#quick-start) · [Status](#status-and-limitations) · [CI/CD](#cicd) · [Privacy](#privacy)

</div>

> [!NOTE]
> **Project status:** the WinUI 3 shell, structured local logs, diagnostics export, device enumeration,
> layered battery providers, the A2DP service, endpoint inventory, controlled A2DP reconnect, opt-in battery
> history/alerts, an in-session timeline and a setup/health report are implemented and build on Windows
> (last reviewed 2026-12-22). The dated probe ledger
> [`docs/probe-results.md`](docs/probe-results.md) is a **historical snapshot** from `2026-09-01` at commit
> `606606e`; it was not re-measured for later revisions.

> [!IMPORTANT]
> **Call audio is not working, and the app says so.** On the development machine the HFP transport is found
> but `RequestAccessAsync()` returns `DeniedBySystem` and `RegisterApp()` fails with `0x80070005`; the A2DP
> target opens with `Success` and field use reported sound only after closing and reopening the audio. Since
> 2026-12-22 the app opens the audio by itself when Windows connects the phone; that has automated tests but
> no field measurement yet. Battery is `unavailable`
> whenever no source exposes a trustworthy value — **no percentage is ever synthesized**. Positive Bluetooth
> media, battery and HFP results require real hardware.

## Features

| Area | What BTHaven does |
|---|---|
| **Device list** | Real-time list from `DeviceWatcher` events (no polling) with filters: all, connected, paired, Bluetooth LE, Bluetooth Classic, audio, smartphones, peripherals; `paired`, `present` and `connected` are kept as separate observations |
| **Device detail** | Connection state, transport, address, `ContainerId`, battery value and source, observed capabilities; detailed on-demand inspection (Windows properties, GATT, RFCOMM) |
| **Battery** | Provider chain showing source, confidence and observation time; `unavailable` when no source is trustworthy |
| **Media audio (A2DP)** | Official `AudioPlaybackConnection` path for the selected phone, Windows output endpoint selector with a warning when it is not the system default; BTHaven never pairs, connects or disconnects Bluetooth — it only opens or closes the A2DP audio of a device Windows already reports as connected |
| **Automatic phone audio** | On by default: the phone connects (from its own Bluetooth menu or from Windows) and the PC opens the audio by itself, trying right away and again after 2, 5 and 10 s. While the app runs (tray-only included) it keeps a started `AudioPlaybackConnection` for every paired A2DP source, because without one Windows offers the phone no media profile and the phone drops the link after 3-4 s. Each connection is opened once: audio closed by the user or the phone stays closed until the phone reconnects, and another device that is playing is never interrupted |
| **A2DP reconnect** | Capped backoff schedule (1, 2, 5, 10, 30, 60 s), per-device preference persisted locally, **off by default**; arms only after discovery confirms a connected, media-eligible target, follows the Windows link and waits 3 s on a disconnected-to-connected transition before opening from the PC |
| **Search, pins, aliases** | Local search over name, alias, id and address; pins and favorites in a deterministic pinned-first order; display-only alias that never replaces the real device id |
| **Battery history and alerts** | Opt-in; low-battery alert at 20% (re-arm at 25%), at most one *attempted* notification per device per hour in the current session; built only from real readings, kept in memory, excluded from exports |
| **Session timeline** | Bounded, in-memory timeline of device, battery and A2DP observations |
| **Activity tab** | Live feed of the same structured events written to the JSONL log: device connection/disconnection with connected duration, A2DP open/close/retry, battery and usage events, category filters, an "only this device" filter and a session summary (connections, disconnections, alerts, live events); ordered by event time, bounded in memory and clearing it never deletes log files |
| **Session summary on exit** | Shutdown writes an `App.Session.Ended` entry with uptime, connection counts, alerts and the A2DP state |
| **Diagnostics** | Truthful setup/health report (adapter, OS/runtime/package, render/capture endpoints, A2DP state; HFP shown as gated/not assessed until its explicit button runs), log viewer with redaction toggle, diagnostics ZIP export (schema 5) with a privacy/completeness `manifest.json` |
| **Phone calls** | A button that calls the real `PhoneLineTransportDevice` access/registration path and reports the actual system result |
| **Remote phone volume** | Capability reporting that leaves controls unavailable when Windows exposes no supported route |
| **Tray and settings** | Tray icon (open / diagnostics / exit); settings for close behaviour (hide to tray by default), audio started by the phone, start with Windows (tray only), shared log retention (20/40/100/200 files, 40 by default) and the battery-history opt-in; single-instance — a second launch activates the running instance instead of creating a second A2DP owner |

The application UI strings are currently Portuguese (pt-BR); repository documentation is English.

> [!WARNING]
> **Launch the app with package identity.** Do not start `BTHaven.App.exe` directly from `bin`: that bypasses
> package activation and can fail with `REGDB_E_CLASSNOTREG`. Use the packaged launch in
> [Run the WinUI app](#3-run-the-winui-app). Also close the app before rebuilding — the registered AppX layout
> keeps `AppX\BTHaven.App.exe` open.

## Why evidence-gated

BTHaven is deliberately conservative about what it claims. Anything that depends on restricted, undocumented
or profile-specific Windows behavior is preceded by a small executable **probe** that records real HRESULTs and
capability results instead of assumptions. The HFP (phone call) path is a hard architecture gate: the app calls
the real API, shows the real result, and never presents call audio as working before access, registration,
transport and a bidirectional call test actually pass. Probes fail closed — a missing device, denied access or
unsupported profile is printed as such and never converted into a fake success.

Everything is local-first: no account and no automated telemetry or diagnostics upload path.

## How it works

```mermaid
flowchart TB
    APP["BTHaven.App<br/>WinUI 3 · tray · settings · diagnostics"] --> CORE["BTHaven.Core<br/>Devices · Battery · Bluetooth · Audio · Calls · Contracts"]
    CORE --> WIN["BTHaven.Windows<br/>WinRT · DeviceWatcher · AudioPlaybackConnection · Core Audio/WASAPI"]
    CORE -.-> NAT["BTHaven.Native<br/>C++/WinRT/Win32/COM<br/>reserved, only when evidence requires it"]
    PROBES["probes/01…06<br/>executable evidence"] -.-> WIN
```

<details>
<summary>Seams, audio paths, battery chain and stack</summary>

The core defines the seams (`IBluetoothDeviceService`, `IBatteryService`, `IMediaAudioSink`, `IPhoneTransport`,
`ICallSession`, `IAudioEndpointService`, `IAudioRouter`, `IAudioProcessingPipeline`) without importing a single
WinRT or WinUI type, so domain logic stays testable on any OS. `BTHaven.Native` is a reserved, currently empty
boundary. Paired Classic and BLE endpoints that share a `System.Devices.Aep.ContainerId` are grouped into one
logical device while the source transport is preserved for diagnostics.

```text
phone (A2DP source) ──► Windows AudioPlaybackConnection ──► system render endpoint
phone (HFP AG)      ──► Windows call transport           (gated, currently denied)
PC microphone       ──► WASAPI capture                   (gated, currently denied)
```

Battery is resolved through a provider chain, and each provider is allowed to answer "no trustworthy value":

```text
Windows association properties  ──►  GATT Battery Service (0x180F / 0x2A19)  ──►  vendor provider (future, opt-in)
```

| Layer | Technology |
|---|---|
| Language | C# 14.0 (pinned in `Directory.Build.props`, nullable reference types enabled) |
| Runtime / SDK | .NET 10 (`net10.0` for the core, `net10.0-windows10.0.26100.0` for Windows code); SDK pinned in `global.json` (10.0.400, roll-forward latestFeature) |
| Desktop UI | WinUI 3 / Windows App SDK 2.4.0, packaged with MSIX tooling |
| Tray integration | `H.NotifyIcon.WinUI` 2.4.1 |
| Bluetooth / devices | `Windows.Devices.Bluetooth`, `Windows.Devices.Enumeration` (`DeviceWatcher`), GATT client |
| Audio | `Windows.Media.Audio.AudioPlaybackConnection` (A2DP sink), Core Audio / WASAPI via `NAudio.Wasapi` 2.2.1 |
| Calls (gated) | `Windows.ApplicationModel.Calls.PhoneLineTransportDevice` |
| Tests | xUnit 2.9.3 with `Microsoft.NET.Test.Sdk` 17.12.0 |
| Build | MSBuild via the .NET SDK; `BTHaven.slnx` solution file |
| Branding assets | SVG sources plus `tools/render_brand_assets.py` (Pillow) |

Full boundary description: [`docs/architecture.md`](docs/architecture.md).
</details>

<details>
<summary>Project layout</summary>

```text
src/
 ├── BTHaven.App/          # WinUI 3 shell: device list, audio, calls, tray, diagnostics
 ├── BTHaven.Core/         # UI-free domain models, contracts and services (net10.0)
 ├── BTHaven.Windows/      # WinRT, DeviceWatcher, AudioPlaybackConnection, WASAPI adapters
 └── BTHaven.Native/       # reserved native boundary (README only, no project yet)

tests/
 ├── BTHaven.Core.Tests/         # unit tests for the cross-platform core
 └── BTHaven.IntegrationTests/   # Windows service tests plus explicitly tagged hardware tests

probes/
 ├── Common/               # probe arguments, logging and device property snapshots
 ├── 01-device-enumeration/
 ├── 02-battery/
 ├── 03-a2dp-sink/
 ├── 04-phone-hfp/
 ├── 05-call-audio-routing/
 └── 06-device-inspection/

docs/                      # architecture, profiles, capabilities, HFP gate, limitations, probe ledger
build/                     # packaging and installer scripts
assets/branding/           # SVG marks and lockups
tools/render_brand_assets.py  # regenerates the packaged PNG assets from the SVG language
```
</details>

## Status and limitations

The A2DP and HFP results below come from the earlier live runs recorded in
[`docs/bluetooth-profiles.md`](docs/bluetooth-profiles.md) and [`docs/hfp-feasibility.md`](docs/hfp-feasibility.md);
the `2026-09-01` refresh in [`docs/probe-results.md`](docs/probe-results.md) re-ran discovery only (no A2DP open
and no HFP activation).

```text
DEVICE ENUMERATION: PASS    (paired Android phone observed; Classic endpoint connected)
BATTERY:            PARTIAL (Windows controller absent; association/GATT sources unavailable)
A2DP SINK:          PARTIAL (official target opened with Success; sound reported only after a manual reopen;
                             automatic open of 2026-12-22 not measured in the field yet)
HFP PHONE LINK:     BLOCKED (transport found, access DeniedBySystem, RegisterApp 0x80070005)
HFP CALL AUDIO:     BLOCKED (registration/connect and bidirectional call test not available)
```

Known limitations:

- A device can be paired but absent, or present but disconnected; the UI keeps those states separate on purpose.
- Battery is `unavailable` whenever no source exposes a trustworthy value, and no percentage is ever synthesized.
- **A2DP:** `OpenAsync()` returned `Success` for the paired phone, but that is transport evidence, not audible
  evidence. The public API routes to the Windows default render endpoint and exposes no arbitrary
  per-connection WASAPI endpoint selector. Timing the first sound after an automatic open, on a real phone, is
  still an open acceptance step.
- **HFP:** the runtime type and `CallsPhoneContract` v5 exist and a concrete Bluetooth transport is enumerated,
  but `RequestAccessAsync()` returns `DeniedBySystem` and `RegisterApp()` raises `UnauthorizedAccessException`
  (`HRESULT 0x80070005`). The restricted `phoneLineTransportManagement` capability is deliberately not declared
  in the normal manifest, so the app stays installable and the UI reports the real denial. Generic HFP
  Hands-Free Unit support for arbitrary phones is not proven.
- No AEC, noise suppression or AGC yet; the MVP prioritizes headsets over speakerphone.
- No vendor-specific battery hacks, no Phone Link reverse engineering, no HCI injection, no unsigned or virtual
  audio driver.
- No per-session peak meter and no loopback capture: the Windows capability/hardware probe needed to prove that
  path is unavailable in this environment, so the UI reports endpoint/default status only and states explicitly
  that it does not indicate signal activity or audibility. After each A2DP open an `AudioSignalProbe` logs the
  peak of the default render endpoint (`A2DP.Audio.FirstSignal` / `NoSignal`); it measures the whole endpoint
  mix, so another app's audio also counts, and it is a log entry only
  (see [`docs/limitations.md`](docs/limitations.md)).
- Probe results are machine- and device-dependent: a probe can prove an API path on one machine, not universal
  compatibility.
- Device identity: a Bluetooth address is accepted only as exactly 12 hexadecimal digits (optional `:` or `-`
  separators). A malformed address falls back to the endpoint identity, so unrelated devices sharing the same
  malformed value stay separate. Container IDs take precedence.

Raw probe and test output can contain device names, IDs, Bluetooth addresses, phone numbers and endpoint names.
Redact those values before publishing logs in a public issue.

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
# private repository: cloning asks for a login with access to it
git clone https://git.evandro.dev.br/evandro/bthaven.git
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

[`.github/workflows/ci.yml`](.github/workflows/ci.yml) (read by Gitea Actions; run status on the repository's
[Actions tab](https://git.evandro.dev.br/evandro/bthaven/actions)) has read-only `contents` permission. The
`core` job runs on **push to `main`**, **pull requests** and **manual dispatch**; the Windows job runs only on
manual dispatch, because the Gitea instance has Linux runners. It needs a Windows `act_runner` registered with
the label `windows-latest:host`. Until one exists, run the Windows build and tests locally before a push:

| Job | Runner | What it does |
|---|---|---|
| `core` | `ubuntu-latest` | Restores the core test project with `--locked-mode` and runs `BTHaven.Core.Tests` in Release — a real build-and-run, not compile-only |
| `build-and-test` | `windows-latest`, manual only (30 min timeout) | Restores `BTHaven.slnx` with `--locked-mode`, builds `Release`/`x64`, runs `BTHaven.Core.Tests` and the hardware-free subset of `BTHaven.IntegrationTests` (`HARDWARE_TRAIT_FILTER`), then runs `build/check-packaging-safety.ps1` (syntax-only check of the installer scripts; never installs packages nor touches certificate stores) |

Both jobs select the SDK through `global.json`. The `packages.lock.json` files pin the resolved dependency graph;
when a package reference changes, restore locally and commit the updated lock file with the change. The language
version, analysis level and lock-file restore are set once in [`Directory.Build.props`](Directory.Build.props).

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
[`docs/architecture.md`](docs/architecture.md#diagnostics).
</details>

## Documentation

- [`docs/architecture.md`](docs/architecture.md) — layer boundaries, contracts and audio paths
- [`docs/bluetooth-profiles.md`](docs/bluetooth-profiles.md) — profile map with live evidence and official references
- [`docs/capabilities.md`](docs/capabilities.md) — capability, packaging and permission classification
- [`docs/hfp-feasibility.md`](docs/hfp-feasibility.md) — the call-audio gate, its current result and alternatives
- [`docs/limitations.md`](docs/limitations.md) — known limitations and non-assumptions
- [`docs/probe-results.md`](docs/probe-results.md) — the evidence ledger for the development machine
- [`probes/README.md`](probes/README.md) — probe index

## Contributing

Contributions touching Windows Bluetooth roles, capabilities, audio transports, drivers or packaging should
include a reproducible probe or a public documentation citation. A green build is not evidence that a Bluetooth
profile is available at runtime.

## License and notices

MIT. See [`LICENSE`](LICENSE). Built on [WinUI 3 / Windows App SDK](https://learn.microsoft.com/windows/apps/windows-app-sdk/),
[H.NotifyIcon](https://github.com/HavenDV/H.NotifyIcon), [NAudio](https://github.com/naudio/NAudio) and
[xUnit](https://xunit.net/).
