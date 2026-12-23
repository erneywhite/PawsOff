# Запускать внутри тестовой ВМ от администратора. Собирает SafeProbe, запускает его от SYSTEM и печатает отчёты.
# Аргументы: run <уровень hex> <0|1 запрет дочерних процессов> либо clip, telegram, telegram-matrix, telegram-hold (ручная проверка с аккаунтом).
param([Parameter(ValueFromRemainingArguments)][string[]]$Mode = @('run', '3100', '0'))
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if ((Get-CimInstance Win32_ComputerSystem).Model -notmatch 'VMware|Virtual') { throw 'Это не виртуальная машина' }
$bin = 'C:\PawsTestBin'; Get-Process SafeProbe -ErrorAction SilentlyContinue | Stop-Process -Force; $exe = "$bin\SafeProbe.exe"
& C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:x64 /out:$exe /r:System.Drawing.dll /r:System.Windows.Forms.dll "$bin\SafeProbe.cs" "$bin\TelegramTest.cs" "$bin\ClipTest.cs" "$bin\HandoffTest.cs"
if ($LASTEXITCODE) { exit 1 }
$t = 'PawsTest'
Register-ScheduledTask -TaskName $t -Force -User SYSTEM -RunLevel Highest -Action (New-ScheduledTaskAction -Execute $exe -Argument ($Mode -join ' ')) | Out-Null
try {
    Remove-Item C:\PawsTest\out\run.txt -ErrorAction SilentlyContinue
    Start-ScheduledTask $t
    $end = (Get-Date).AddSeconds(75)
    while ((Get-Date) -lt $end -and -not ((Test-Path C:\PawsTest\out\run.txt) -and (Select-String -Path C:\PawsTest\out\run.txt -Pattern '^(DONE|EXCEPTION)' -Quiet))) { Start-Sleep -Milliseconds 500 }
} finally { Unregister-ScheduledTask $t -Confirm:$false }
if ($Mode[0] -eq 'telegram-hold') {
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut("$([Environment]::GetFolderPath('Desktop'))\Telegram Safe.lnk")
    $lnk.TargetPath = $exe; $lnk.Arguments = 'start'; $lnk.IconLocation = "$env:APPDATA\Telegram Desktop\Telegram.exe,0"; $lnk.Save()
}
Get-ChildItem C:\PawsTest\out\*.txt | Sort-Object LastWriteTime | ForEach-Object { "=== $($_.Name)"; Get-Content $_.FullName -Encoding UTF8 }
