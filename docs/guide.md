**English** · [Русский](guide.ru.md) · [README](../README.md)

# Guide

- [How it works](#how-it-works)
- [Update and uninstall](#update-and-uninstall)
- [PIN and Windows Hello](#pin-and-windows-hello)
- [The safe](#the-safe)
- [Decoys](#decoys)
- [Quarantine](#quarantine)
- [Where your data is, and backups](#where-your-data-is-and-backups)
- [What it does not do](#what-it-does-not-do)
- [Project status](#project-status)
- [Emergency exit](#emergency-exit)

## How it works

1. When you put a program under guard, its data folder moves to a place that ordinary accounts, administrators included, can't open directly.
2. A [WinFsp](https://github.com/winfsp/winfsp) volume serves those files, and the old path now leads to it. The program keeps starting from its usual shortcut.
3. Every time a file is opened, the guard checks who is asking: which executable it is, where it runs from and whose signature it carries. It also looks for foreign modules loaded into the guarded program.
4. The folders are held by a separate service, apart from the journal and the window. If the guard stops, the files stay closed to everyone until it is back.

## Update and uninstall

Once a day Pawsoff asks GitHub whether a new version is out. It sends nothing about you or your computer, and you can turn this off in the settings. An update is installed when you press the button, if the author's signature matches, and asks for the PIN. If something goes wrong, the previous version comes back.

Uninstall Pawsoff from "Installed apps" in Windows. It asks for the PIN and puts the program folders back. If you have a safe, it asks whether to decrypt the files or leave them encrypted. You can keep or erase the settings, journal and quarantine. WinFsp is removed too if Pawsoff installed it and nothing else needs it.

You can check the program in its settings, under "Check the program". If something is broken, it downloads the installer and repairs it. If the window itself does not open, run the installer of the same version again. It compares the files, the services and WinFsp with its own copy, shows what is wrong and offers to repair or remove the program. Your settings, PIN and safe stay. If the service that checks the PIN does not start at all, the installer asks for the recovery key instead.

## PIN and Windows Hello

You set a PIN of 4 to 8 digits in the setup wizard. Pawsoff asks for it when you turn protection off, take a program off guard, open the safe, remove the decoys, restore a quarantined file or make a new recovery key.

If Windows Hello is set up in Windows, you can confirm with it instead: your face, finger or Windows PIN. Turn it on with the switch in the setup wizard or in the settings. Windows asks you to confirm twice at that point. Each Windows account has its own switch.

The PIN stays as a backup, and the confirmation window always has an "Enter the PIN" button. Turning Hello on, changing the PIN, creating the safe, updating and uninstalling take only the PIN. If Hello is reset or removed in Windows, Pawsoff turns it off on its side and asks for the PIN again.

The program never gets your face, fingerprint or Windows PIN. Windows only signs its request with a key kept on this computer, and the guard checks the signature.

## The safe

The safe is one encrypted folder for your own files. It opens with the PIN or Windows Hello for as long as you choose and shows up in Explorer, and the file menu has a "Move to the safe" item. The format is compatible with [Cryptomator](https://cryptomator.org), so it can open the files too if you have the recovery key, also after you reinstall Windows.

## Decoys

Decoys are fake folders of programs you don't have. Ordinary programs have nothing to read there. An unsigned program or a script that reads a file in one is frozen, and signed installed programs are simply refused. When you install the real program, its decoy goes away. A script or an unsigned tool that walks through all of `AppData`, such as a home-made backup, gets frozen too, so exclude the decoy folders there: Settings lists them. Decoys can be turned off with the PIN.

## Quarantine

The "Terminate and quarantine" button terminates a frozen program and moves its file to a folder ordinary programs can't get into. The Journal lists these files on its Quarantine tab.

If it was a mistake, you can restore the file with the PIN or Windows Hello. It goes back to where it was. If that folder is gone or can't be written to, Pawsoff asks you to pick another one. Pawsoff won't overwrite another file with the same name and won't run the restored one. The file is marked as downloaded from the internet, so Windows may ask before running it.

The "Stop freezing this file" switch applies only to this exact content: Pawsoff will freeze an updated version again. Such a program still can't reach guarded files. You can undo this on the same tab, without the PIN.

## Where your data is, and backups

When you put a program under guard, its data moves from your profile to `C:\ProgramData\PawsOff\vaults`, or, on other drives, to a `PawsOffVaults` folder in the root of the same drive. An ordinary backup of your user folder won't include it, even though it finishes with no visible error. Before moving to a new computer, or resetting or reinstalling Windows, take the programs off guard or uninstall Pawsoff, and the folders will go back. The folder with the safe's encrypted files can be copied as it is.

## What it does not do

- It is not an antivirus. It does not scan the computer and does not block network traffic.
- A program running under your Windows account can get into the memory of a Telegram or browser that is already running and read the files through it. Ordinary stealers copy folders, and Pawsoff stops those. It won't save you from malware written specifically against Pawsoff. This can't be fixed without Pawsoff having a driver of its own.
- It does not stop malware that has administrator rights and is built to get rid of Pawsoff.
- It guards only the folders of the [supported programs](../README.md#supported-programs). Your other files stay as they were, but decoys add a few fake folders to `AppData`.
- It does not encrypt program folders, only closes them to others. Files in the safe are encrypted.
- The safe's key is also stored on this computer, protected by the Windows system account. The safe protects your files from ordinary programs and from someone who only got the safe's folder (from a cloud, a USB stick, a backup). It does not protect them from a person or malware with administrator rights, or from a thief who takes a computer without BitLocker. Turn BitLocker on.
- It trusts the guarded program. Checks on what runs inside that program can't catch everything.
- If the guard is restarted while a guarded program is open, that program has to be restarted too. Some programs close by themselves, others may not save new sign-ins and settings until then.
- A network sandbox that Chromium-based browsers can turn on does not work with WinFsp disk volumes yet, and site sign-ins may be lost. Pawsoff warns you when it sees this.
- If the certificate of a program's publisher is revoked, Pawsoff learns about it only once Windows itself already knows.
- It works best under an administrator account with User Account Control (UAC) on. Under an account without administrator rights, the PIN is typed into a window with ordinary rights, and another program can spy on it. If you confirm with your face or finger through Windows Hello, there is nothing to type. With UAC off, every program of an administrator already has full rights, so protection is weaker.
- The PIN, the journal and the quarantine are shared by everyone who signs in to this computer.

## Project status

Install, update, uninstall and the safe have been tested in a Windows 10 22H2 virtual machine, program protection mostly on Windows 11. Signing in to a real account under guard has been checked for Telegram, Discord Phoenix and Steam, but not for browsers, the other Discord clients or OBS. Updates of guarded programs are mostly untested. Windows Hello has been tested with a Windows PIN, but not yet with a face or a fingerprint.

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
