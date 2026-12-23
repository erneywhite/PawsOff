# Запускать внутри тестовой ВМ от администратора: переносит tdata под охрану, включает постоянную охрану, запускает Telegram.
# Повторный запуск перенос пропускает: только обновляет охрану и проверяет.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if ((Get-CimInstance Win32_ComputerSystem).Model -notmatch 'VMware|Virtual') { throw 'Это не виртуальная машина' }
$root = 'C:\PawsGuard'; $bin = "$root\service"; $fsp = 'C:\Program Files (x86)\WinFsp'; $exe = "$bin\PawsGuardTg.exe"; $new = "$bin\new.exe"; $serve = 'PawsGuardTelegram'
New-Item -ItemType Directory -Force $bin, "$root\out" | Out-Null
Get-Process SafeProbe -ErrorAction SilentlyContinue | Stop-Process -Force   # прежний сейф
if (-not (Test-Path "$bin\winfsp-msil.dll")) { Copy-Item "$fsp\bin\winfsp-msil.dll" $bin }
& C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /nowarn:0649,0169,0675 /target:winexe /platform:x64 /main:Guard /out:$new "/r:$bin\winfsp-msil.dll" 'C:\PawsTestBin\GuardTest.cs' 'C:\PawsTestBin\GuardTelegram.cs' 'C:\PawsTestBin\Identity.cs' "$fsp\samples\passthrough-dotnet\Program.cs"
if ($LASTEXITCODE) { exit 1 }
# Пользователю только чтение: exe запускается от SYSTEM.
icacls $bin /inheritance:r /grant '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' /q | Out-Null
Remove-Item "$root\out\*.txt" -Exclude serve.txt
if (Test-Path "$root\out\serve.txt") { Move-Item "$root\out\serve.txt" "$root\out\serve.prev.log" -Force }
function Invoke-Once($mode, $file = $exe) {
    Register-ScheduledTask PawsGuardOnce -Force -User SYSTEM -RunLevel Highest -Action (New-ScheduledTaskAction -Execute $file -Argument $mode) | Out-Null
    Start-ScheduledTask PawsGuardOnce; $end = (Get-Date).AddSeconds(50)
    do { Start-Sleep -Milliseconds 300 } while ((Get-ScheduledTask PawsGuardOnce).State -eq 'Running' -and (Get-Date) -lt $end)
    Unregister-ScheduledTask PawsGuardOnce -Confirm:$false
}
function Show-Logs { Get-ChildItem "$root\out\*.txt" | Sort-Object LastWriteTime | ForEach-Object { "=== $($_.Name)"; Get-Content $_.FullName -Encoding UTF8 | Select-Object -First 12 } }
if (Get-ScheduledTask $serve -ErrorAction SilentlyContinue) {
    # Обновление охраны: Telegram закрываем просьбой, если не закрылся, ничего не трогаем.
    Invoke-Once 'tg-quit' $new
    if (Get-Process Telegram -ErrorAction SilentlyContinue) { throw 'Telegram не закрылся, охрана прежняя' }
    Stop-ScheduledTask $serve; Start-Sleep 1
}
Move-Item $new $exe -Force
if (-not (Get-ScheduledTask $serve -ErrorAction SilentlyContinue)) {
    Invoke-Once 'tg-install'
    if (Select-String "$root\out\install.txt" -Pattern 'EXCEPTION' -Quiet) { Show-Logs; exit 1 }
    $set = New-ScheduledTaskSettingsSet -ExecutionTimeLimit 0 -RestartCount 5 -RestartInterval (New-TimeSpan -Minutes 1) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
    Register-ScheduledTask $serve -User SYSTEM -RunLevel Highest -Settings $set -Trigger (New-ScheduledTaskTrigger -AtStartup) -Action (New-ScheduledTaskAction -Execute $exe -Argument 'tg-serve') | Out-Null
    Remove-Item "$([Environment]::GetFolderPath('Desktop'))\Telegram Safe.lnk" -ErrorAction SilentlyContinue
}
Start-ScheduledTask $serve; Start-Sleep 2
if (-not (Select-String "$root\out\serve.txt" -Pattern 'охрана включена: 0x0' -Encoding UTF8 -Quiet)) { Show-Logs; exit 1 }
Invoke-Once 'tg-check'
Show-Logs
"охрана: $((Get-ScheduledTask $serve).State)"
