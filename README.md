<img src="assets/icon.svg" width="72" alt="">

# Pawsoff

**English** · [Русский](README.ru.md)

Pawsoff is a free utility for Windows 10 and 11 that guards the files people use to get into your accounts: Telegram and Discord sessions, browser profiles, OBS settings. When another program reaches into one of these folders, it is refused. If it looks suspicious, it is also frozen, and you get an alert and decide what happens to it.

> This is the first release, and it has been tested mostly in virtual machines. You need Windows 11, or Windows 10 version 2004 or later, x64. [How to install](#install). To see the windows without installing, use the [demo mode](#demo-mode), which runs on made-up data.

<img src="assets/readme/alert-en.png" width="620" alt="Alert: an unsigned program from Downloads went for Discord and was frozen">

## Why

Some malware steals no passwords at all. It copies the folder where a messenger or a browser keeps your sign-in, and whoever gets the copy is in your account, often without a code or password. Any program running under your Windows account can normally read that folder. With Pawsoff guarding it, the only program that can open the folder is the one it belongs to. This does not protect the memory of a running program; see [What it does not do](#what-it-does-not-do).

## What it does

- Refuses strangers access to guarded folders. A program without a signature, running from a folder where it could have been dropped without administrator rights, is frozen along with the programs it started.
- Shows an alert with the program's path, signature, who started it, which files it wanted and its network connections. You can **Terminate and quarantine** it, **Release without access** or **Keep frozen**.
- Gives you a safe: one encrypted folder for your own files. It opens with the PIN for as long as you choose and shows up in Explorer, and the file menu has a "Move to the safe" item. The format is compatible with [Cryptomator](https://cryptomator.org), so it can open the files too if you have the recovery key, also after you reinstall Windows.
- Keeps a journal of denials, and of attempts to stop or switch off the guard itself.
- Asks for a PIN before protection is turned off or a program is taken off guard. If you forget the PIN, there is a recovery key and an emergency command.
- Sets up decoys: fake folders of programs you don't have. Ordinary programs have nothing to read there. An unsigned program or a script that reads a file in one is frozen, and signed installed programs are simply refused. When you install the real program, its decoy goes away. A script or an unsigned tool that walks through all of `AppData`, such as a home-made backup, gets frozen too, so exclude the decoy folders there: Settings lists them. Decoys can be turned off with the PIN.

<img src="assets/readme/journal-en.png" width="820" alt="Journal: denials and the details of one of them">

The interface is in English and Russian.

The name is written Pawsoff. In folders, services and the repository it is spelled `PawsOff`.

## Install

Download `PawsoffSetup.exe` from the [releases page](https://github.com/erneywhite/PawsOff/releases) and run it. You need administrator rights. The installer has no paid certificate, so SmartScreen may show a warning. The `release.txt` file next to the installer holds its SHA-256, and you can compare it:

```
Get-FileHash .\PawsoffSetup.exe
```

Pawsoff is installed to `C:\Program Files\PawsOff`. You can't pick another folder: nobody can drop a file into this one without administrator rights. The [WinFsp](https://github.com/winfsp/winfsp) driver is installed along with it and has its own entry in the Windows list of programs. Don't uninstall it while Pawsoff is installed, or the guarded folders won't open.

After installing, a setup wizard helps you pick the programs, set a PIN and save the recovery key.

## Update and uninstall

Once a day Pawsoff asks GitHub whether a new version is out. It sends nothing about you or your computer, and you can turn this off in the settings. An update is installed when you press the button, if the author's signature matches, and asks for the PIN. If something goes wrong, the previous version comes back.

Uninstall Pawsoff from "Installed apps" in Windows. It asks for the PIN and puts the program folders back. If you have a safe, it asks whether to decrypt the files or leave them encrypted. You can keep or erase the settings, journal and quarantine. WinFsp is removed too if Pawsoff installed it and nothing else needs it.

You can check the program in its settings, under "Check the program". If something is broken, it downloads the installer and repairs it. If the window itself does not open, run the installer of the same version again. It compares the files, the services and WinFsp with its own copy, shows what is wrong and offers to repair or remove the program. Your settings, PIN and safe stay. If the service that checks the PIN does not start at all, the installer asks for the recovery key instead.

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
- A program running under your Windows account can get into the memory of a Telegram or browser that is already running and read the files through it. Ordinary stealers copy folders, and Pawsoff stops those. It won't save you from malware written specifically against Pawsoff. This can't be fixed without Pawsoff having a driver of its own.
- It does not stop malware that has administrator rights and is built to get rid of Pawsoff.
- It guards only the folders of the programs listed above. Your other files stay as they were, but decoys add a few fake folders to `AppData`.
- It does not encrypt program folders, only closes them to others. Files in the safe are encrypted.
- The safe's key is also stored on this computer, protected by the Windows system account. The safe protects your files from ordinary programs and from someone who only got the safe's folder (from a cloud, a USB stick, a backup). It does not protect them from a person or malware with administrator rights, or from a thief who takes a computer without BitLocker. Turn BitLocker on.
- It trusts the guarded program. Checks on what runs inside that program can't catch everything.
- A quarantined file can't be restored yet.
- If the guard is restarted while a guarded program is open, that program has to be restarted too. Some programs close by themselves, others may not save new sign-ins and settings until then.
- A network sandbox that Chromium-based browsers can turn on does not work with WinFsp disk volumes yet, and site sign-ins may be lost. Pawsoff warns you when it sees this.
- If the certificate of a program's publisher is revoked, Pawsoff learns about it only once Windows itself already knows.
- It works best under an administrator account with User Account Control (UAC) on. Under an account without administrator rights, the PIN is typed into a window with ordinary rights, and another program can spy on it. With UAC off, every program of an administrator already has full rights, so protection is weaker.
- The PIN and the journal are shared by everyone who signs in to this computer.

## Where your data is, and backups

When you put a program under guard, its data moves from your profile to `C:\ProgramData\PawsOff\vaults`, or, on other drives, to a `PawsOffVaults` folder in the root of the same drive. An ordinary backup of your user folder won't include it, even though it finishes with no visible error. Before moving to a new computer, or resetting or reinstalling Windows, take the programs off guard or uninstall Pawsoff, and the folders will go back. The folder with the safe's encrypted files can be copied as it is.

## Project status

Install, update, uninstall and the safe have been tested in a Windows 10 22H2 virtual machine, program protection mostly on Windows 11. Signing in to a real account under guard has been checked for Telegram, Discord Phoenix and Steam, but not for browsers, the regular Discord client or OBS. Updates of guarded programs are mostly untested.

## Emergency exit

If you forget the PIN or Pawsoff breaks, open a terminal as administrator on the computer itself and run:

```
cmd /c "C:\Program Files\PawsOff\PawsOff.Service.exe" --recover
```

The command asks for the recovery key, puts program data back where it was and turns off protection and autostart. It does not work over SSH or remote PowerShell.

If the command does not help either, you can take the data out by hand. Restart Windows in safe mode, where Pawsoff does not run, and open PowerShell as administrator:

```
robocopy C:\ProgramData\PawsOff\vaults "$env:USERPROFILE\PawsoffBack" /e /b /xj
```

The command only copies, the originals stay where they are. `PawsoffBack` will contain folders named after the programs, such as `edge` or `telegram`. Where the program folder used to be (for Edge it is `%LocalAppData%\Microsoft\Edge\User Data`) there is now a link. Rename the link, then move the copied folder to its place and give it the old name. If the program kept its data on another disk, replace the first path with `D:\PawsOffVaults`, using your drive letter.

If you lose both the PIN and the recovery key, there is no ordinary way to turn off protection, and the files in the safe can't be recovered after Windows breaks. So keep the key somewhere other than this computer.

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

## License

Copyright (C) 2026 Erney White. The code is released under the [GNU GPL version 3](LICENSE): you may use, change and share it, and a modified version you distribute has to be open under the same license.

Folders are locked with [WinFsp](https://github.com/winfsp/winfsp): WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, GPLv3.

The interface fonts in `src/PawsOff.App/Fonts` are built from Onest, Unbounded and IBM Plex Mono and renamed. They are under the SIL Open Font License 1.1, and the license texts are next to them.
