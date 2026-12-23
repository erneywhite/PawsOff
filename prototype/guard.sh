#!/bin/sh
# Копирует прототип охраняемой папки в тестовую ВМ и запускает. Адрес: PAWS_VM=user@ip
# Без аргументов: тест на своих файлах. guard-telegram: настоящий Telegram.
set -e
cd "$(dirname "$0")"
O="-i $(cygpath -w ~/.ssh/pawsoff_vm) -o IdentitiesOnly=yes -o IdentityAgent=none -o BatchMode=yes -o ConnectTimeout=10"
W=/c/Windows/System32/OpenSSH
$W/scp.exe -q $O GuardTest.cs GuardTelegram.cs Identity.cs GuardService.cs GuardModules.cs guard-in-vm.ps1 guard-telegram.ps1 "$PAWS_VM:C:/PawsTestBin/"
timeout 100 $W/ssh.exe $O "$PAWS_VM" 'powershell -NoProfile -ExecutionPolicy Bypass -File C:\PawsTestBin\'"${1:-guard-in-vm}.ps1 $2"
