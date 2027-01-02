# Third-party notices

FrameLift is MIT licensed (see [LICENSE](LICENSE)). It depends on the following third-party software,
unmodified. Nothing below is vendored in this repository.

## LibreHardwareMonitorLib
- License: MPL-2.0
- Source: https://github.com/LibreHardwareMonitor/LibreHardwareMonitor
- Used as: a NuGet package reference (`LibreHardwareMonitorLib`, v0.9.6) to read CPU and GPU temperatures.
  Its source is not redistributed as part of this repository.

## PawnIO
- License: see https://github.com/namazso/PawnIO
- Not bundled. LibreHardwareMonitorLib can use it at runtime, as a driver the user installs separately
  (for example `winget install namazso.PawnIO`), to read CPU temperature sensors.

## .NET and System.ServiceProcess.ServiceController
- License: MIT
- Source: https://github.com/dotnet/runtime
- Used as: the .NET 10 runtime (the published exe is self-contained) and a NuGet package for starting and stopping Windows services.

## nvidia-smi
- Shipped with the NVIDIA driver; not bundled and not redistributed. FrameLift calls it, when present, to read
  the GPU temperature and to set the GPU power limit.

## Rajdhani (font)
- Source: https://github.com/google/fonts/tree/main/ofl/rajdhani
- License: SIL Open Font License 1.1 (Fonts\OFL.txt), copyright Indian Type Foundry.
- Used as: the interface font, bundled inside the app.

## Vortice.Windows (Vortice.Direct3D11, Vortice.DXGI, Vortice.D3DCompiler)
- License: MIT
- Source: https://github.com/amerkoleci/Vortice.Windows
- Used as: NuGet package references for the Scaler's Direct3D 11 code.

## PresentMon
- License: MIT
- Source: https://github.com/GameTechDev/PresentMon
- Not bundled. The Performance page can download it from Intel's GitHub page; FrameLift runs it to read a game's frame rate.
