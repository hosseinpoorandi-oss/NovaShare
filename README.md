# NovaShare — private LAN file sharing (v1)

C# WPF (.NET 8) · MVVM · SQLite · Windows 11 Fluent / glass UI · Persian (RTL) + English · Dark/Light

Devices on the same network talk directly over the **LAN**. When the other device is *not* visible on the LAN (e.g. it is at the university), NovaShare automatically uses the **internet route**: files/messages are sealed (AES-256-GCM) on the device and relayed through a small PHP API on your web hosting (`server/novashare`, see `server/novashare/SETUP-fa.md`). When both devices are on the same network again, the LAN route is used. The internet route is off by default (Settings).

## Projects
| Project | Purpose |
|---|---|
| `src/NovaShare.Core` | Models, SQLite repositories, auth (PBKDF2), permissions, file service, **LAN discovery + TLS transfer** |
| `src/NovaShare.App` | WPF UI (MVVM, CommunityToolkit.Mvvm), tray, autostart, previews, localization, themes |
| `tests/NovaShare.Tests` | xUnit tests (hashing, first-run admin, permissions, file naming) |

## How it works
* **Discovery:** each app broadcasts a UDP announcement (port 45454) every 4 s; peers appear in *Systems* and go offline after 15 s of silence.
* **Transfer:** direct TCP (port 45455) over TLS. Peers authenticate each other with a shared **Network key** (Settings) via HMAC challenge/response bound to the TLS certificate; files are SHA-256 verified. **Set the same Network key on all devices (change the default).**
* **Users:** first run creates the Administrator. Only the admin can create/edit/disable/delete users and reset passwords; there is no registration. Permissions: Upload / Download / Delete / Manage files (rename). Passwords: PBKDF2-SHA256, 210k iterations.
* **Each PC keeps its own user database;** transfers go device-to-device. The optional *Receiver username* decides who sees a file on the receiving PC.
* **Tray:** closing the window hides it; left-click the tray icon to open (login prompt if signed out). Autostart uses `HKCU\...\Run` with `--minimized`.
* **Preview:** images (WPF), audio/video (MediaElement), PDF (`Windows.Data.Pdf`) — no external software.

## Route selection
`TransportRegistry.For(device)`: LAN transport if the device was heard on the LAN in the last 15 s, otherwise the ONLINE transport if the server reported it online in the last 60 s. `OnlinePresence` (device list via the server) and `LanDiscoveryService` both feed `DeviceDirectory`. A different transport (e.g. a VPS relay or WebRTC) can be added by implementing `ITransferTransport` / `IDeviceDiscovery` and registering it in `App.xaml.cs`.

## Build
```
dotnet build NovaShare.sln -c Release
dotnet publish src/NovaShare.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o publish
iscc installer\NovaShare.iss      # optional installer (adds firewall rule)
```
GitHub Actions (`.github/workflows/build.yml`) does all of this on push and attaches the EXE + installer to `v*` tags.

## Customize
* Developer page data (skills, links, e-mail): `DeveloperInfo` in `ViewModels/ViewModels.cs`.
* Strings: `Localization/Strings.en.xaml` / `Strings.fa.xaml`.
