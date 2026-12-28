<p align="center">
  <img src="assets/readme/banner-en.png" width="820" alt="Pawsoff guards the way into your accounts">
</p>

<p align="center">
  <b>English</b> · <a href="README.ru.md">Русский</a> · <a href="https://github.com/erneywhite/PawsOff/releases">Download</a> · <a href="docs/guide.md">Guide</a> · <a href="https://ko-fi.com/erneywhite">Ko-fi</a>
</p>

# Pawsoff

Pawsoff is a free utility for Windows 10 and 11 that guards the files people use to get into your accounts: Telegram and Discord sessions, browser profiles, OBS settings, the Steam login. When another program reaches into one of these folders, it is refused. If it looks suspicious, it is also frozen, and you get an alert and decide what happens to it.

> This is an early version, and it has been tested mostly in virtual machines. You need Windows 11, or Windows 10 version 2004 or later, x64.

<p align="center">
  <img src="assets/readme/alert-en.png" width="620" alt="Alert: an unsigned program from Downloads went for Discord and was frozen">
</p>

## Why

Some malware steals no passwords at all. It copies the folder where a messenger or a browser keeps your sign-in, and whoever gets the copy is in your account, often without a code or password. Any program running under your Windows account can normally read that folder. With Pawsoff guarding it, the only program that can open the folder is the one it belongs to. This does not protect the memory of a running program; see [What it does not do](#what-it-does-not-do).

## What it does

- Refuses strangers access to guarded folders. A program without a signature, running from a folder where it could have been dropped without administrator rights, is frozen along with the programs it started.
- Shows an alert with the program's path, signature, who started it, which files it wanted and its network connections. You can Terminate and quarantine it, Release without access or Keep frozen.
- Keeps your own files in a safe: an encrypted folder that opens with the PIN for as long as you choose. The format is compatible with [Cryptomator](https://cryptomator.org).
- Sets up [decoys](docs/guide.md#decoys): fake folders of programs you don't have. An unsigned program that reaches into one is frozen.
- Keeps a journal of denials, and of attempts to stop or switch off the guard itself.
- Asks for a PIN before protection is turned off or a program is taken off guard. You can confirm with [Windows Hello](docs/guide.md#pin-and-windows-hello) instead: your face, finger or Windows PIN. If you forget the PIN, there is a recovery key and an emergency command.

<p align="center">
  <img src="assets/readme/journal-en.png" width="820" alt="Journal: denials and the details of one of them">
</p>

The interface is in English and Russian.

## Supported programs

| Program | Notes |
| --- | --- |
| Telegram Desktop | including extra copies of its data found on your drives |
| Discord | the regular client, not Phoenix. Weaker protection: any program can swap its scripts without being noticed |
| Discord PTB, Discord Canary | same as the regular client, including the weak spot with scripts |
| Discord Phoenix | needs an extra start option. Pawsoff explains the change and asks before making it, and you sign in once more |
| Google Chrome, Microsoft Edge, Mozilla Firefox, Brave, Opera, Vivaldi | |
| Steam | both the login and the interface scripts are guarded: only Steam itself can change them. Does not work under guard with debugging of its built-in browser turned on |
| OBS Studio | a new unsigned plugin has to be confirmed with the PIN |

Other browsers built on Chromium or Firefox are recognized by how they are put together. Waterfox, LibreWolf and ungoogled-chromium have been tried. Such a browser needs a digital signature, or has to be installed in Program Files with User Account Control on.

The program list in the app also contains entries marked "coming soon", such as SSH keys and Signal. Pawsoff does not guard those yet.

## Install

Download `PawsoffSetup.exe` from the [releases page](https://github.com/erneywhite/PawsOff/releases) and run it. You need administrator rights. The installer has no paid certificate, so SmartScreen may show a warning. The `release.txt` file next to the installer holds its SHA-256, and you can compare it:

```
Get-FileHash .\PawsoffSetup.exe
```

Pawsoff is installed to `C:\Program Files\PawsOff`. You can't pick another folder: nobody can drop a file into this one without administrator rights. The [WinFsp](https://github.com/winfsp/winfsp) driver is installed along with it and has its own entry in the Windows list of programs. Don't uninstall it while Pawsoff is installed, or the guarded folders won't open.

After installing, a setup wizard helps you pick the programs, set a PIN, turn on Windows Hello and save the recovery key.

To see the windows without installing, use the [demo mode](docs/build.md#demo-mode), which runs on made-up data.

## What it does not do

The main things to know before you install:

- It is not an antivirus. It does not scan the computer and does not block network traffic.
- A program running under your Windows account can get into the memory of a Telegram or browser that is already running and read the files through it. Ordinary stealers copy folders, and Pawsoff stops those. It won't save you from malware written specifically against Pawsoff. This can't be fixed without Pawsoff having a driver of its own.
- It does not stop malware that has administrator rights and is built to get rid of Pawsoff.
- Data of guarded programs moves to `C:\ProgramData\PawsOff\vaults`, and an ordinary backup of your user folder won't include it. Before reinstalling Windows, [take the programs off guard](docs/guide.md#where-your-data-is-and-backups).
- If you lose both the PIN and the recovery key, there is no ordinary way to turn off protection. Keep the key somewhere other than this computer.

The rest is in the [full list](docs/guide.md#what-it-does-not-do).

## Emergency exit

If you forget the PIN or Pawsoff stops working, open a terminal as administrator on the computer itself:

```
cmd /c "C:\Program Files\PawsOff\PawsOff.Service.exe" --recover
```

The command asks for the recovery key and puts program data back where it was. If it does not help either, there is a [manual way](docs/guide.md#emergency-exit).

## More

- [Guide](docs/guide.md): how it works, updating and uninstalling, decoys, backups, emergency exit
- [Build and code](docs/build.md): demo mode, building, tests, repository layout

## License

Copyright (C) 2026 Erney White. The code is released under the [GNU GPL version 3](LICENSE): you may use, change and share it, and a modified version you distribute has to be open under the same license.

Folders are locked with [WinFsp](https://github.com/winfsp/winfsp): WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, GPLv3.

The interface fonts in `src/PawsOff.App/Fonts` are built from Onest, Unbounded and IBM Plex Mono and renamed. They are under the SIL Open Font License 1.1, and the license texts are next to them.
