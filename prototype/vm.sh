#!/bin/sh
# Копирует прототип в тестовую ВМ и запускает. Адрес: PAWS_VM=user@ip
set -e
cd "$(dirname "$0")"
O="-i $(cygpath -w ~/.ssh/pawsoff_vm) -o IdentitiesOnly=yes -o IdentityAgent=none -o BatchMode=yes -o ConnectTimeout=10"
W=/c/Windows/System32/OpenSSH
$W/scp.exe -q $O SafeProbe.cs TelegramTest.cs ClipTest.cs HandoffTest.cs run-in-vm.ps1 "$PAWS_VM:C:/PawsTestBin/"
timeout 110 $W/ssh.exe $O "$PAWS_VM" 'powershell -NoProfile -ExecutionPolicy Bypass -File C:\PawsTestBin\run-in-vm.ps1 '"$*"
