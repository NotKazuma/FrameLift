<p align="center"><img src="src/FrameLift/app.ico" width="96" alt="FrameLift logo"></p>

<h1 align="center">FrameLift</h1>

<p align="center"><b>Faster games on weaker PCs.</b><br>
Game Boost, per-game settings, frame generation, heat protection and full undo, in one Windows tray app.</p>

![Dashboard](docs/img/dashboard.png)

| Profiles | Tweaks |
|---|---|
| ![Profiles](docs/img/profiles.png) | ![Tweaks](docs/img/tweaks.png) |
| **Scaler** | **Performance** |
| ![Scaler](docs/img/scaler.png) | ![Performance](docs/img/performance.png) |

## What it does

| Page | What you get |
|---|---|
| **Dashboard (Game Boost)** | Starts by itself when a game goes fullscreen, or with one click. Performance power plan, higher game priority, quieter background apps, freed standby memory. Pick a specific app, or mark apps to always boost. Chat apps such as Discord and Teams are kept responsive. Everything goes back when the game ends. |
| **Games** | Finds your Steam, Epic and GOG games, reads their settings files (INI, CFG, XML, JSON and per-user registry values) and offers changes only for settings that actually exist. Some games have hand-written entries with options below what their menus allow. NVIDIA cards also get per-game driver profile tweaks. |
| **Scaler** *(experimental)* | Its own frame generation and upscaling: builds in-between frames, matched to your screen's refresh rate or x2 to x4, and can scale a smaller window up with sharpening. `Ctrl+Alt+F10` stops it. |
| **Performance** | An FPS test that switches Boost off and on while you play and says whether the difference is real or just normal variation, a before and after test for any setting, and a history of FPS, temperatures and throttling for each game. |
| **Profiles** | Light, Balanced, Heavy and Maximum bundles. You see every change before it is made. |
| **Health** | What is slowing the PC down, with one-click fixes where one exists. |
| **Memory** | A deeper RAM cleaner, what is using your memory, and advice when the page file is the problem. |
| **Cleanup** | Junk files across Windows, graphics, browsers, apps, Steam and developer tools, plus a big-file finder for every drive that sends to the Recycle Bin and refuses installed software. |
| **Tweaks, Startup apps** | Flip individual Windows tweaks, and turn startup apps off without uninstalling them. |
| **Heat protection** | While Boost is on, it cuts heat that makes no frames and holds the CPU near a target temperature (88 °C by default). It only ever lowers a limit, and puts everything back afterwards. |

## Safe by design

1. Every change is written to a journal (`%ProgramData%\FrameLift\journal.json`) **before** it is made, with what it was before.
2. Game files are backed up whole before the first edit, and undo restores the exact bytes.
3. **Undo all changes** puts things back. Single tweaks can be switched off one by one.
4. A watchdog (a second copy of the exe) waits for the app to exit, even if it crashes or is killed, and undoes whatever Game Boost left behind.
5. Protected system and anti-cheat processes are never touched. Games with online anti-cheat are only offered the safest setting changes.
6. It can create a Windows restore point before the first change.

Deleting junk files and cleaning RAM are not "changes" in this sense: cleaned junk does not come back.

## Requirements

- Windows 10 or 11, x64. The exe asks for administrator rights, because it changes power plans and services.
- The Scaler needs Windows 10 version 2004 or newer and a Direct3D 11 graphics card.
- CPU temperature comes from LibreHardwareMonitor. If the CPU shows `--`, try `winget install namazso.PawnIO`.
- FPS tests and the FPS readout use Intel's [PresentMon](https://github.com/GameTechDev/PresentMon). One button on the Performance page downloads and checks it.

## Install

1. Download **FrameLift-Setup** from [Releases](../../releases/latest) and run it.
2. Windows SmartScreen will warn, because the installer is not code-signed. Choose **More info**, then **Run anyway**.

It installs to `C:\Program Files\FrameLift`, adds a Start menu entry and can start FrameLift in the tray when you sign in. Uninstall it from Windows Settings like any other app; the uninstaller asks whether to undo your changes too. Settings in `%AppData%\FrameLift` are kept.

**Updates** arrive in the app. Once a day FrameLift asks GitHub whether a newer version exists, and the version button in the sidebar turns red when there is one. Nothing is downloaded until you press **Update**, and the installer only runs if it matches the checksum GitHub lists for it. You can turn the daily check off on the Updates page.

## Build from source

Needs the .NET 10 SDK.

```powershell
dotnet build
dotnet test           # a few tests use the GPU (or Windows' software renderer)
.\publish.ps1         # builds dist\FrameLift.exe and the installer (-ExeOnly skips the installer)
```

To release: raise `<Version>` in `FrameLift.csproj`, add a section to `CHANGELOG.md`, push, then push a matching tag such as `v0.3.1`. GitHub Actions tests it, builds the installer, tries it on a clean machine and publishes the release.

Layout: `src/FrameLift/Core` (journal, tweaks, boost, heat guard, game settings, health, cleanup), `src/FrameLift/Scaler` (capture, motion estimation, overlay), `src/FrameLift` (WPF window and tray), `installer` (Inno Setup script), `tests/FrameLift.Tests`.

## Known limits

- **Tested on one machine** (an i7-6700HQ / GTX 1060 laptop on Windows 10). Not yet tested on AMD, on desktops or on Windows 11.
- **The Scaler is new.** Its frame generation is checked by automated tests, but it has not been checked in real games yet. It works only on windowed or borderless games, adds about one frame of delay, needs spare GPU power and will show artifacts on fast motion. Mouse clicks land in the wrong place while upscaling.
- Scaler overlays and edited game files may be disliked by some anti-cheat systems. Use both with care in online games.
- **It does not cool your PC.** Heat protection prevents a throttle or shutdown; it cannot fix dust, dried thermal paste or a weak fan.
- GPU power and clock limits work only on NVIDIA cards that allow them. Many laptop GPUs refuse both, and FrameLift then skips them.
- The exe and installer are unsigned, so SmartScreen will warn. The hardware-monitor driver can be flagged by some antivirus tools.

## Related

FrameLift grew out of [ThermalGuard](https://github.com/NotKazuma/ThermalGuard) (temperatures and heat protection) and [StutterFix](https://github.com/NotKazuma/StutterFix) (priority and memory cleaning). Run one of them or FrameLift, not several at once.

## License

[MIT](LICENSE). Third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
