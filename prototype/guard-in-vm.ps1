# Запускать внутри тестовой ВМ от администратора. Собирает прототип охраняемой папки и запускает его от SYSTEM.
param([string]$mode = 'run')   # run: папка и подпись, strangers: чужие DLL и заморозка
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if ((Get-CimInstance Win32_ComputerSystem).Model -notmatch 'VMware|Virtual') { throw 'Это не виртуальная машина' }
$root = 'C:\PawsGuard'; $fsp = 'C:\Program Files (x86)\WinFsp'; $exe = "$root\PawsGuard.exe"; $t = 'PawsGuard'
New-Item -ItemType Directory -Force "$root\out" | Out-Null
Copy-Item "$fsp\bin\winfsp-msil.dll" $root -Force
& C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /nowarn:0649,0169 /platform:x64 /main:Guard /out:$exe "/r:$root\winfsp-msil.dll" /r:System.ServiceProcess.dll 'C:\PawsTestBin\GuardTest.cs' 'C:\PawsTestBin\GuardTelegram.cs' 'C:\PawsTestBin\Identity.cs' 'C:\PawsTestBin\GuardService.cs' 'C:\PawsTestBin\GuardModules.cs' "$fsp\samples\passthrough-dotnet\Program.cs"
if ($LASTEXITCODE) { exit 1 }
'public class E {}' | Set-Content "$root\evil.cs"; & C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:library "/out:$root\evil.dll" "$root\evil.cs"
$log = "$root\out\run.txt"; Remove-Item "$root\out\*.txt" -Exclude serve.txt
Register-ScheduledTask -TaskName $t -Force -User SYSTEM -RunLevel Highest -Action (New-ScheduledTaskAction -Execute $exe -Argument $mode) | Out-Null
try {
    Start-ScheduledTask $t; $end = (Get-Date).AddSeconds(70)
    while ((Get-Date) -lt $end -and -not ((Test-Path $log) -and (Select-String -Path $log -Pattern '^(DONE|EXCEPTION)' -Quiet))) { Start-Sleep -Milliseconds 300 }
} finally { Unregister-ScheduledTask $t -Confirm:$false }
Get-ChildItem "$root\out\*.txt" -Exclude serve.txt, ticks-* | Sort-Object LastWriteTime | ForEach-Object { "=== $($_.Name)"; Get-Content $_.FullName -Encoding UTF8 }
