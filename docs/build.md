**English** · [Русский](build.ru.md) · [README](../README.md)

# Build and code

## Demo mode

Needs Windows 10 (2004 or later) or 11, x64, and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet run --project src/PawsOff.App -- --demo
```

The windows show invented events. No folders are guarded and no services are installed. Add `--wizard` to see the first-run setup.

## Build and test

```
dotnet build PawsOff.slnx
dotnet test PawsOff.slnx
```

The safe's item in the new Windows 11 menu is built separately, before the main build. It needs C++ Build Tools 2022 and the Windows SDK:

```
src\PawsOff.Menu\build.cmd dist\menu
```

`build-setup.ps1` puts everything into one file, `dist\setup\PawsoffSetup.exe`. It needs [winfsp-2.2.26323.msi](https://github.com/winfsp/winfsp/releases/tag/v2.2) in `dist\winfsp` and the menu item built as above. Without a real signing key the script only produces a test build, with the `-Releases` parameter (your own releases address). For a build of your own, put your own key into `src/PawsOff.Core/Updates/Release.cs`.

## Repository layout

| Path | Contents |
| --- | --- |
| `src/PawsOff.App` | the window, alerts and notifications (WPF) |
| `src/PawsOff.Core` | shared logic and the program catalog |
| `src/PawsOff.Guard` | the service that holds the guarded folders |
| `src/PawsOff.Service` | the main service: journal, program search, the window's launcher |
| `src/PawsOff.Protection` | the WinFsp volume, program checks, freezing, quarantine, decoys |
| `src/PawsOff.Ipc` | the pipes between the services and the window |
| `src/PawsOff.Hosting` | common code of the two services |
| `src/PawsOff.Setup` | the steps of install, update and uninstall |
| `src/PawsOff.Bootstrap` | the installer's C++ launcher and packer |
| `src/PawsOff.Menu` | the "Move to the safe" item in the new Windows 11 menu |
| `tests` | unit tests |
| `prototype` | early experiments with the guard |
| `design` | design mockups |

The name is written Pawsoff. In folders, services and the repository it is spelled `PawsOff`.
