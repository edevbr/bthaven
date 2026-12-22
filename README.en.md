<div align="center">

<img src="assets/branding/bthaven-icon.svg" width="112" alt="BTHaven icon">

# BTHaven

### Turn your PC into your phone's speaker

Connect over Bluetooth, press play, hear it in your PC headset.<br>
Native to Windows 11. No account, no cloud, no phone app.

[![CI](https://github.com/edevbr/bthaven/actions/workflows/ci.yml/badge.svg)](https://github.com/edevbr/bthaven/actions/workflows/ci.yml)
![Windows 11](https://img.shields.io/badge/Windows%2011-x64-0078d4?logo=windows11&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10-512bd4?logo=dotnet&logoColor=white)
![WinUI 3](https://img.shields.io/badge/WinUI-3-0b6e99)
![C#](https://img.shields.io/badge/C%23-14-239120)
[![License](https://img.shields.io/badge/license-MIT%20Anti--Claude-16a34a)](LICENSE)
![Último commit](https://img.shields.io/github/last-commit/edevbr/bthaven)
![Estrelas](https://img.shields.io/github/stars/edevbr/bthaven?style=flat)

[Português](README.md) | **English**

### [⬇️ Download for Windows](https://github.com/edevbr/bthaven/releases/latest)

<img src="docs/images/visao-geral.png" alt="BTHaven main screen with the phone connected and media audio active" width="900">

</div>

> [!NOTE]
> The app UI is currently in Brazilian Portuguese.

## Features

- 🎧 **Automatic audio:** the phone connects and sound starts, no clicks.
- 🔁 **Reconnect:** optional per device, with capped backoff.
- 📱 **Live device list:** paired, present and connected, with search, aliases and pins.
- 🔋 **Honest battery:** shows the source of each reading and never invents a number.
- 🧾 **Activity feed and diagnostics:** every connection and audio open, plus a pseudonymized ZIP export.
- 🔒 **Local only:** no telemetry, no upload path.

## Quick start

Requires Windows 11 (22621+), a Bluetooth adapter and the .NET 10 SDK.

```powershell
git clone https://github.com/edevbr/bthaven.git
cd bthaven
.\build\make-cert.ps1
.\build\package.ps1 -Thumbprint '<thumbprint>'
.\build\copy-to-desktop.ps1 -PackagePath '<path to .msix>' -Destination "$HOME\Desktop\BTHaven"
```

Run `INSTALL.cmd` from the new folder, pair the phone in Windows settings, open BTHaven and tap the PC in the phone's Bluetooth menu.

## How it works

BTHaven keeps a started `AudioPlaybackConnection` for each paired phone and calls `OpenAsync` **on that same object** when Windows reports the phone connected. Recreating it tears the transport down; only listening produces no sound.

## Limitations

Call audio (HFP) is blocked by Windows for regular apps. Many phones do not report their battery level. Audio goes to the default Windows output. Tested with a Galaxy S26 Ultra.

## Documentation

[Development guide](docs/development.md), [architecture](docs/architecture.md), [limitations](docs/limitations.md), [HFP feasibility](docs/hfp-feasibility.md).

## License

[MIT with an Anti-Claude restriction](LICENSE). Anthropic and the Claude models receive no rights. Because of that clause it is not an OSI open source license.
