# Architecture

BTHaven is split into a UI-free domain core, Windows adapters, and small executable probes. The boundary is intentional: the core must not depend on WinRT objects or WinUI types, and the UI must not become the place where Bluetooth policy is hidden.

```text
┌───────────────────────────────────────────────────────────┐
│ BTHaven.App                                               │
│ WinUI 3, tray, settings, diagnostics                      │
└───────────────────────┬───────────────────────────────────┘
                        │ interfaces / models
┌───────────────────────▼───────────────────────────────────┐
│ BTHaven.Core                                              │
│ Devices · Battery · Bluetooth · Audio · Calls · Contracts │
└───────────────┬─────────────────────────┬─────────────────┘
                │                         │
┌───────────────▼──────────────┐  ┌──────▼─────────────────┐
│ BTHaven.Windows              │  │ BTHaven.Native         │
│ WinRT · DeviceWatcher        │  │ C++/WinRT/Win32/COM     │
│ AudioPlaybackConnection      │  │ only when evidence      │
│ Core Audio / WASAPI          │  │ requires it             │
└──────────────────────────────┘  └────────────────────────┘
```

## Core contracts

The initial domain surface defines the seams needed by the requested product without importing Windows types:

- `IBluetoothDeviceService`
- `IBatteryService`
- `IMediaAudioSink`
- `IPhoneTransport`
- `ICallSession`
- `IAudioEndpointService`
- `IAudioRouter`
- `IAudioProcessingPipeline`

## Implemented Windows adapters

- `BluetoothDeviceManager` maintains paired Classic and BLE `DeviceWatcher` instances, groups endpoint observations by `ContainerId`, and keeps `paired`, `present`, and `connected` independent. Its default query is the connected filter; callers can request every supported filter. Both watchers are published and started under the same lock the disposal path uses, so a disposed manager never leaves a watcher enumerating; a start attempt that fails or a watcher that stops on its own, during the enumeration or long after it, releases the shared start task and stops what that attempt had already started. A later stop (Bluetooth service restart, adapter reset) also fails the current `WatchAsync`, so the supervisor subscribes again with new watchers; their first complete enumeration removes the endpoints that disappeared in between.
- `WindowsBatteryService` composes `WindowsDevicePropertiesBatteryProvider` and `GattBatteryProvider`. The GATT provider reads `0x180F` / `0x2A19` once per query, only over a Low Energy endpoint that is itself connected (a phone connected only over Classic is never queried, because that would make Windows open an LE link), and waits until 15 s after the device connected so the read does not compete with the audio connection. Service discovery tries the Windows cache first; the level itself is always read from the device. A newer query or a connection change cancels the one in flight.
- `A2dpSinkService` wraps `AudioPlaybackConnection` and exposes explicit `Starting`, `Started`, `Opening`, `Opened`, and `Failed` states. It does not claim success when `TryCreateFromId` returns `null` or `OpenAsync` reports failure. BTHaven never pairs, connects or disconnects Bluetooth; the service only opens or closes the A2DP audio of a device Windows already connected. Besides the current connection it keeps one started, unopened connection per listened target (`SetListeningTargetsAsync`): Windows enables the A2DP sink per remote device only while an app holds a started connection, so these listeners are what lets a paired phone connect from its own Bluetooth menu. Listening to every paired source (`AllowIncomingA2dpConnectionsV2`) is on by default and is what lets a phone stay connected at all: without a started connection Windows offers no media profile and the phone drops the link after 3-4 s (field log, 2026-10-22). The listener is passive, the phone decides when to connect; with the setting off, the only connection held is the one for the device whose media switch the user turned on, and it stays started after the phone closes the audio, so the phone can reopen it. A listener that the phone opens is promoted to the current connection and published as `Opened`; a user disconnect or a replaced connection leaves a fresh listener behind for every listened target. The public constructor passes `refreshDelay: null`, so the post-open refresh (a 3 s settle, then dispose and recreate/start/open for the same target without publishing intermediate states, the off/on cycle that restored audio in the field logs when the first open stayed silent) is disabled: dropping a freshly opened connection dropped the stream the phone was starting. The refresh path stays reachable through the internal constructor and the tests, pending a field measurement; if the first open stays silent, the fallback is switching the device off and on again.
- `AudioReceiverHost` (App, UI-free) owns "this PC is the phone's speaker". It starts before the device inventory, keeps a listener on every paired target, and refreshes them when `A2dpTargetWatcher` reports a new or removed audio target. When the inventory shows a listened device connected it asks `MediaConnectionCoordinator.OpenLinkedAsync` to open the audio: once per connection, at 0, 2, 5 and 10 s, never over a device that is already playing.
- `A2dpAutoReconnectService` is driven by the Windows link edge: `MediaConnectionCoordinator` feeds it the inventory `IsConnected` through `ReportWindowsConnection`. It never opens while Windows reports the device disconnected, because `OpenAsync` would make the PC call the phone. On a disconnected-to-connected transition it waits 3 s (`PhoneOpenGrace`) for the phone to reopen the audio itself and only then opens from the PC. Audio closed while the link stays up (the phone or the user switched "media audio" off) is not reopened until the next disconnect/connect. Without any link report the loop keeps its older behaviour, which only the older tests exercise.
- `AudioSignalProbe` runs after each `Opened`: it reads the peak of the default render endpoint (Core Audio `IAudioMeterInformation`) every 250 ms for up to 60 s and logs `A2DP.Audio.FirstSignal` (`msSinceOpened`) or `A2DP.Audio.NoSignal` (`windowMs`); a COM failure logs `A2DP.Audio.ProbeFailed` and never affects the audio. It measures the whole endpoint mix, so another app's audio also counts, and it is log-only: the UI makes no audibility claim. Any state other than `Opened` cancels the measurement.
- `AudioEndpointManager` enumerates active WASAPI render/capture endpoints and stable endpoint IDs. It is an inventory adapter; it does not change the Windows default endpoint or introduce a virtual driver.

## Device state model

`paired`, `present`, and `connected` are separate observations. A paired device can be absent. A present device can be disconnected. A connected device can expose a different set of profile endpoints than the base association endpoint.

`DeviceWatcher` events are the primary update mechanism. Aggressive polling is not used when Windows can publish an event. The page consumes the manager's channel through a supervisor, because the channel is unbounded and reads from a shared queue: two concurrent `WatchAsync` enumerators compete for events (each change is delivered to only one of them) instead of receiving a broadcast, so exactly one consumer is kept alive. A transient subscription failure now retries with the bounded `ReconnectBackoff` schedule instead of ending the reader, and each failure also asks for a full snapshot, since events Windows never published while the watcher was down (removals in particular) only exist in a fresh enumeration.

Capabilities are evidence, not guesses: `MediaAudio` is projected from the audio device categories Windows reports in `System.Devices.Aep.Category`, never from a device name, and `PhoneCalls` is never inferred because no public API result observed by this product proves a call profile.

Windows reports every applicable AEP category, and a paired smartphone commonly carries both an audio category and a phone category, sometimes on different endpoints of the same logical device. The category shown for a device is therefore chosen by evidence precedence instead of by the order inside the property: phone evidence wins, so that device stays in the smartphone filter and in the HFP gate. Precedence only orders categories that were observed; it never invents one, and it does not decide `MediaAudio`, which still comes from the audio categories themselves.

## Local preferences and settings

Display and policy preferences live in Core as pure types and are persisted by the shell, so the rules are testable without WinRT:

- `BluetoothDevicePreferenceBook` keeps pins, favorites, the per-device A2DP reconnect request and the display-only alias, keyed by the real device id and round-tripped through one compact string in `LocalSettings`. Aliases are trimmed and length-capped; neither the alias nor a search query is ever logged, and the book never enters the diagnostics export.
- `BluetoothDeviceSearch` matches the local query against name, alias, id, address and container id, and orders the list deterministically: pinned first, then connected, then the display name, then the real id.
- `BluetoothMediaReconnectPolicy` decides when a persisted reconnect request may arm the loop: it requires a connected, media-eligible device and a target the current discovery already confirmed, so a stored id alone never opens a connection. `BluetoothMediaEligibility` is the one eligibility rule shared by the row switch and that policy.
- `AppSettingsPolicy` owns the settings defaults and bounds: close behaviour defaults to hide-to-tray, diagnostic retention defaults to the existing 40 files with 20/40/100/200 offered (bounded to 10..500), and the battery history opt-in defaults to off.
- The battery alert rate limit (one attempted notification per device per hour) is session-scoped because the alert book is memory-only, and disabling the opt-in clears the detailed history and alert state without removing timeline entries already recorded. `BatteryHistoryBook`, `BatteryAlertPolicy`/`BatteryAlertBook` and `SessionTimeline` bound the session data: 7 days, 200 samples per device and 50 devices for the history (retention runs before deduplication, so a repeated reading still expires the window); 20% alert threshold with a 25% re-arm and at most one attempted notification per device per hour (delivery is unknowable, so an attempt counts even when the toast fails, and the tray failure is contained and logged); 500 entries for the timeline, which records deduplicated summarized real battery readings even while the history opt-in is off (keeping only the last value per device, and surviving the opt-in being switched off). All of it is in memory only and excluded from exports.
- `SetupHealthReportBuilder` turns observations into the setup/health report shown in Diagnostics. A missing value is never a success; the audio section reports render and capture independently (one direction failing keeps the other's count); the package identity is "unpackaged" only for the documented no-package-identity HRESULT (`0x80073D54`) and any other identity failure is a failure; and HFP is reported as two rows - passive enumeration and the explicit access/registration operation - so a discovery failure and an activation failure (or a returned denial) are never conflated, with the operation staying gated until an explicit result exists.

Close behaviour is read from `LocalSettings` when the window closes (not cached at startup), and the retention limit is a shared file inside the log directory (`retention.json`) that every writer re-reads at prune time, so an instance that was already running cannot prune with a stale value. The settings dialog writes that file through a unique temporary file followed by an atomic replace, all under the cross-process gate, and enforces it immediately in the current process. Preferences are capped at 200 devices on every write (the deterministic victim is the ordinally last key that is not the one being written), so the live book and the serialized book always hold the same entries.

## Audio boundaries

A2DP sink and HFP call audio are distinct paths:

```text
remote phone ── A2DP ──> Windows AudioPlaybackConnection ──> system render endpoint
remote phone ── HFP  ──> Windows call transport / audio endpoint (gate)
PC microphone ── WASAPI ──> HFP uplink (gate)
```

The A2DP path is documented by Microsoft as a supported remote-audio playback scenario. That does not prove that a desktop app can register a generic HFP Hands-Free Unit. HFP remains a separate feasibility question and an explicit gate.

The current Windows implementation intentionally stops at the public boundary: endpoint selection for `AudioPlaybackConnection` and generic phone HFP registration still require separate evidence. No UI state is allowed to turn those unresolved paths into a false-positive capability.

## Application lifecycle

The app is single-instance: a custom `Program.Main` (`DISABLE_XAML_GENERATED_MAIN`) registers the `AppInstance` key `BTHaven.Main`, and a second launch redirects its activation to the running process, which shows its window from the tray. Only one process therefore owns the A2DP listeners and the tray icon. The package declares a `windows.startupTask` (`BTHavenStartup`, enabled in the manifest); Windows honours it after the first manual launch, and a startup activation creates the main window without showing it, forces the tray icon and starts the page's discovery and listening explicitly, so the background start does not depend on the page's `Loaded` event. The settings dialog reflects and changes the startup task state through `StartupTask`; a state the user or policy disabled is reported, not overridden.

## Battery provider order

```text
Windows association properties
          │ if unavailable
          ▼
GATT Battery Service (0x180F / 0x2A19)
          │ if unavailable
          ▼
vendor provider (future, opt-in, never guessed)
```

Every provider returns `null`/`unavailable` when Windows or the device does not expose a trustworthy value.

## Diagnostics

Structured events use an event name, UTC timestamp, and typed fields. Raw identifiers are collected only for local troubleshooting and are not intended for public reports.

The logger also publishes each event to an in-process observer and can read the newest events back as structured entries. The Activity tab consumes both through a bounded, deduplicated feed (1,000 events, 300 displayed): it classifies connection/disconnection/audio/battery/usage events, renders readable Portuguese sentences and details, filters by category and by the selected device, and shows a session summary. Events are placed by timestamp, so history read from the file stays below the live events. While the tab is hidden nothing runs on the UI thread: new entries wait in a bounded queue and are applied in one batch when it opens. State and reason values are translated by `TechnicalText`; the log keeps the original values. The feed is a view only: clearing it, or opening it in another session, never changes or removes the JSONL files, and the redacted full-log viewer remains the path for raw/redacted text and copying.

The device manager logs `Bluetooth.Device.Connected` and `Bluetooth.Device.Disconnected` itself when the merged logical device changes connection state, including the duration observed in this process, instead of leaving the transition implicit in `Bluetooth.Device.Updated`. `App.Session.Ended` records uptime, live event/connection/disconnection/alert counts, devices observed and the final A2DP state. The post-open refresh is disabled in the public `A2dpSinkService` constructor; where the internal constructor enables it, a failed refresh is retried once after two seconds and only the final failure publishes `Failed`.

The log files under `%LOCALAPPDATA%\BTHaven\Logs` keep raw identifiers to correlate a local failure with a device. There is no automated upload path, but users can copy or share them; raw logs are not suitable for public reports.

Events are queued in memory and written in batches by a background writer, about every 250 ms. Errors, `Flush` and the logger's disposal (on process exit) write the queue to disk before returning, and every read writes it first. `Debug` and `Trace` events are recorded only when the environment variable `BTHAVEN_VERBOSE_LOG` is `1`.

One generation is written at a time: `bthaven-<yyyyMMdd>.jsonl` is the first generation of the day and `-01`, `-02`, ... are the rollovers that follow it (the `-HHmmssfff` fallback only appears after 99 rollovers). Choosing the file, appending and pruning run under a named mutex derived from the log directory, so several app instances sharing that directory cannot select the same rollover, interleave a line or delete the file another instance is appending to. The default retention is 40 files.

Retention keeps the newest files according to the shared `retention.json` in the log directory; an absent or unreadable value falls back to 40 files and any value is clamped to 10..500.

Readers order generations by the date and rollover sequence parsed from the file name instead of by path text: `bthaven-20260901-01.jsonl` sorts before `bthaven-20260901.jsonl` as text (`-` < `.`), which would present the beginning of the day as the "most recent" lines. `ReadRecent` walks generations from the newest one and stops as soon as the requested window is filled, so a 1,000 or 5,000 line read never opens the whole retained set. The log viewer reads on a worker thread and builds its dialog on the UI thread; the diagnostics export keeps its `ConfigureAwait(false)` continuations, so its 5,000 line read also stays off the UI thread.

Each archive carries `manifest.json` (schema 5): the entry list with byte/line counts, the privacy rules (export-scoped pseudonyms, no identity map, redacted names/addresses/free text, retained service UUIDs, the live battery diagnostic snapshot and the active endpoint inventory declared as included - current percentage, charging state and source plus the inspection battery observations, and the render/capture endpoint list - and the list of excluded data: raw identifiers, aliases/favorites/queries, the opt-in battery history, alert state and session timeline, audio content/buffers and metrics, phone numbers, with no automated upload path) and the completeness of each section with the sanitized error descriptors. Log truncation is computed by reading one line past the 5,000-line window, so the archive reports truncation only when the local history really had more. A section whose query failed reports unknown values (nulls plus `status: failed`) instead of negative facts, keeps any partial observation it already made (for example the HFP type presence when only the transport enumeration failed), and its failure is distinguishable from an observed empty inventory through `completeness.adapterStatus`/`hfpStatus` and the sanitized `errors` list. The completeness counts are included-record counts - what the archive contains - not observation counts, so a failed device or audio read shows zero records while the `errors` list is what identifies the failure; a partial inspection keeps the snapshots that succeeded and reports each failed inspection separately. It contains counts and operations only, never a raw identifier.

Each exported diagnostics ZIP uses random per-export pseudonyms (`redacted:<per-export token>:<sequence>`) consistently across device data and logs, without including the identity map. Names and free-text errors are redacted, while GATT, RFCOMM and protocol UUIDs and diagnostic metadata are retained. Audio buffers, phone numbers and caller IDs are not collected for the export. This is pseudonymization, not full anonymity: retained timestamps, capabilities and other metadata can still identify or correlate devices across exports. Review the archive before sharing it.

