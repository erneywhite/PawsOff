<img src="assets/icon.svg" width="72" alt="">

# Pawsoff

**English** · [Русский](README.ru.md)

Pawsoff is a free Windows 11 utility that guards the files people use to get into your accounts: Telegram and Discord sessions, browser profiles, OBS settings. When another program reaches into one of these folders, it is refused. If it looks suspicious, it is also frozen, and you get an alert and decide what happens to it.

> **The project is in development.** There is no installer and there are no releases. It is too early to run the guard on a computer you work on. To look around, use the [demo mode](#demo-mode), which runs on made-up data.

<img src="assets/readme/alert-en.png" width="620" alt="Alert: an unsigned program from Downloads went for Discord and was frozen">

## Why

Some malware steals no passwords at all. It copies the folder where a messenger or a browser keeps your sign-in, and whoever gets the copy is in your account, often without a code or password. Any program running under your Windows account can normally read that folder. With Pawsoff guarding it, only the program the folder belongs to gets in.

## What it does

- Refuses strangers access to guarded folders. A program without a signature, running from a folder where it could have been dropped without administrator rights, is frozen along with the programs it started.
- Shows an alert with the program's path, signature, who started it, which files it wanted and its network connections. You can **Terminate and quarantine** it, **Release without access** or **Keep frozen**.
- Keeps a journal of denials, and of attempts to stop or switch off the guard itself.
- Asks for a PIN before protection is turned off or a program is taken off guard. If you forget the PIN, there is a recovery key and an emergency command.
- Sets up decoys: fake folders of programs you don't have. Ordinary programs have nothing to read there. An unsigned program or a script that reads a file in one is frozen, and signed installed programs are simply refused. When you install the real program, its decoy goes away. A script or an unsigned tool that walks through all of `AppData`, such as a home-made backup, gets frozen too, so exclude the decoy folders there: Settings lists them. Decoys can be turned off with the PIN.

<img src="assets/readme/journal-en.png" width="820" alt="Journal: denials and the details of one of them">

The interface is in English and Russian. Once a day Pawsoff asks GitHub whether a new version is out. It sends nothing about you or your computer, and you can turn this off in the settings. It installs an update only when you press the button, and only if the author's signature matches.

The name is written Pawsoff. In folders, services and the repository it is spelled `PawsOff`.

## How it works

1. When you put a program under guard, its data folder moves to a place that ordinary accounts, administrators included, can't open directly.
2. A [WinFsp](https://github.com/winfsp/winfsp) volume serves those files, and the old path now leads to it. The program keeps starting from its usual shortcut.
3. Every time a file is opened, the guard checks who is asking: which executable it is, where it runs from and whose signature it carries. It also looks for foreign modules loaded into the guarded program.
4. The folders are held by a separate service, apart from the journal and the window. If the guard stops, the files stay closed to everyone until it is back.

## Supported programs

| Program | Notes |
| --- | --- |
| Telegram Desktop | including extra copies of its data found on your drives |
| Discord | the regular client, not Phoenix. Weaker protection: any program can swap its scripts without being noticed |
| Discord Phoenix | needs an extra start option. Pawsoff explains the change and asks before making it, and you sign in once more |
| Google Chrome, Microsoft Edge, Mozilla Firefox, Brave, Opera, Vivaldi | |
| Steam | both the login and the interface scripts are guarded: only Steam itself can change them. Does not work under guard with debugging of its built-in browser turned on |
| OBS Studio | a new unsigned plugin has to be confirmed with the PIN |

Other browsers built on Chromium or Firefox are recognized by how they are put together. Waterfox, LibreWolf and ungoogled-chromium have been tried. Such a browser needs a digital signature, or has to be installed in Program Files with User Account Control on.

The program list in the app also contains entries marked "coming soon", such as SSH keys and Signal. Pawsoff does not guard those yet.

## What it does not do

- It is not an antivirus. It does not scan the computer and does not block network traffic.
- It does not stop malware that has administrator rights and is built to get rid of Pawsoff.
- It guards only the folders of the programs listed above. Your other files stay as they were, but decoys add a few fake folders to `AppData`.
- It does not encrypt program folders, only closes them to others. Files in the safe are encrypted.
- It guards files on disk. It does not protect the memory of a running program.
- It trusts the guarded program. Checks on what runs inside that program can't catch everything.
- A quarantined file can't be restored yet.
- If the guard is restarted while a guarded program is open, that program has to be restarted too. Some programs close by themselves, others may not save new sign-ins and settings until then.
- A network sandbox that Chromium-based browsers can turn on does not work with WinFsp disk volumes yet, and site sign-ins may be lost. Pawsoff warns you when it sees this.

## Project status

Protection has been tested in a Windows 11 virtual machine. On Windows 10 22H2 only the basics have been checked: setup, Edge under guard, the safe and a restart. Signing in to real accounts under guard has not been checked for browsers, the regular Discord client or OBS. Updates of guarded programs are mostly untested.

## Emergency exit

If you forget the PIN or Pawsoff breaks, run this in a terminal as administrator, on the computer itself:

```
PawsOff.Service.exe --recover
```

The command asks for the recovery key, puts program data back where it was and turns off protection and autostart. It does not work over SSH or remote PowerShell.

## Demo mode

Needs Windows 11 x64 and the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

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

`build-setup.ps1` puts everything into one file, `dist\setup\PawsoffSetup.exe`. It needs [winfsp-2.2.26323.msi](https://github.com/winfsp/winfsp/releases/tag/v2.2) in `dist\winfsp` and the menu item built as above. Run over an older version, it asks for the PIN, updates Pawsoff and puts the old version back if something fails. It cannot remove Pawsoff yet.

The WinFsp volume, freezing and quarantine are checked separately in a virtual machine by `tests/PawsOff.VmProbe` (`run.ps1`). Do not run it on your own computer.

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
| `tests` | unit tests and the virtual machine probe |
| `prototype` | early experiments with the guard |
| `design` | design mockups |

## License

Copyright (C) 2026 Erney White. The code is released under the [GNU GPL version 3](LICENSE): you may use, change and share it, and a modified version you distribute has to be open under the same license.

Folders are locked with [WinFsp](https://github.com/winfsp/winfsp): WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, GPLv3.

The interface fonts in `src/PawsOff.App/Fonts` are built from Onest, Unbounded and IBM Plex Mono and renamed. They are under the SIL Open Font License 1.1, and the license texts are next to them.
