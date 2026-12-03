<p align="center"><img src="assets/logo-256.png" alt="AireCast" width="128"></p>

<h1 align="center">AireCast</h1>

<p align="center"><a href="README.md">Español</a> · <b>English</b></p>

Mirror your computer or phone screen to AirPlay TVs and receivers, with audio, or use the TV as a second monitor. It runs on Windows, Linux and Android, and is available in English, Spanish and Chinese.

Tested on Windows 11, Fedora and Linux Mint, with Apple TV 3, Apple TV 4K and Roku.

<p align="center">
  <img src="assets/screenshots/main-en.png" alt="Main screen" width="30%">
  <img src="assets/screenshots/settings-en.png" alt="Settings" width="30%">
  <img src="assets/screenshots/sharing-en.png" alt="Sharing in dark mode" width="30%">
</p>

## Features

- **Mirror or extend:** copy your screen to the TV, or use it as another monitor. You can switch modes while sharing.
- **Live settings:** resolution, fps, network and GPU apply without disconnecting.
- **GPU encoding** (VAAPI, NVENC, AMF, Quick Sync) when available, with x264 as a fallback.
- **Automatic reconnection** if the Wi-Fi or the TV drops.
- **One-tap sharing:** remembers your last TV and can start sharing as soon as the app opens.
- **Encrypted pairings** stored with the system keychain.
- **Works with AirPlay 1 and 2 receivers:** with a PIN, without one, or with a password.

## Install

Download the installer for your system from [Releases](../../releases/latest):

| System | File |
|---|---|
| Windows | `AireCast-<version>-Setup.exe` |
| Fedora | `airecast-<version>.x86_64.rpm` |
| Ubuntu, Mint, Debian | `airecast_<version>_amd64.deb` |
| Other Linux distributions | `AireCast-<version>-x86_64.AppImage` |
| Android 10 or later | `AireCast-<version>.apk` |

If no devices show up, check your [firewall](docs/TECNICO.md#cortafuegos) (technical docs in Spanish).

## Use

1. Open AireCast and choose your TV. If it asks for a PIN, enter the one it shows.
2. Tap **Share screen**.

**Settings** (the gear) holds resolution, frames per second, network, GPU, language and **Share on open**, which starts sharing to your last TV as soon as it finds it. On a computer there's also a shortcut that shares to your last TV: on Linux, right-click the AireCast icon (**Share to last TV**); on Windows, it's in the Start menu.

**Extend** uses the TV as a second monitor:
- **Linux:** works out of the box with Wayland (GNOME or KDE).
- **Windows:** needs a third-party [virtual monitor driver](docs/TECNICO.md#pantalla-ampliada); the app offers to install it.

**GPU on Linux:** you need the system `ffmpeg` and your graphics card's VAAPI driver, because the bundled FFmpeg can't reach the GPU. On Fedora with AMD graphics, that driver is `mesa-va-drivers-freeworld` from RPM Fusion. Without them, AireCast encodes on the CPU.

## Develop

You need the .NET 10 SDK. From `core/`:

```bash
dotnet test                        # tests
dotnet run --project AireCast.App  # desktop app
```

The Android app isn't part of the main solution, because it needs the Android workload and JDK 17:

```bash
dotnet workload install android
dotnet build AireCast.Android -c Release -t:Install \
    -p:AndroidSdkDirectory=$HOME/Android/Sdk -p:JavaSdkDirectory=<path to JDK 17>
```

More details in [docs/TECNICO.md](docs/TECNICO.md) (in Spanish). The previous version, built with Electron and Python, is on the `legacy` branch.

## License

AireCast is released under the [GPL-3.0-or-later](LICENSE). Credits and third-party licenses are in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

AireCast isn't affiliated with Apple Inc. AirPlay and Apple TV are trademarks of Apple Inc.
