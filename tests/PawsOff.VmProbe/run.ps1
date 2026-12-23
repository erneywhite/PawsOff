# Проверка новой службы в тестовой ВМ. Запускать от SYSTEM: папки охраны закрыты даже от администратора.
# Рядом лежат app\ и probe\ из dotnet publish. Настоящий Telegram и его служба PawsOffTest не затрагиваются.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$src = $PSScriptRoot; $bin = "$env:ProgramFiles\PawsOff"; $data = "$env:ProgramData\PawsOff"; $work = 'C:\PawsGuard\vm'; $out = "$work\out.txt"
$view = "$work\view"; $good = "$env:ProgramFiles\PawsOffProbe\good.exe"; $bad = "$work\stranger.exe"
function Say($text) { Add-Content $out $text -Encoding UTF8 }
trap { Say "СБОЙ: $_ $($_.InvocationInfo.PositionMessage)"; Say 'ВСЁ'; break }

if ((Get-CimInstance Win32_ComputerSystem).Model -notmatch 'VMware|Virtual') { throw 'Это не виртуальная машина' }
$user = (Get-CimInstance Win32_ComputerSystem).UserName; $sid = (New-Object Security.Principal.NTAccount $user).Translate([Security.Principal.SecurityIdentifier]).Value
Get-Process stranger, good -ErrorAction SilentlyContinue | Stop-Process -Force
if (Get-Service PawsOff -ErrorAction SilentlyContinue) { Stop-Service PawsOff }
if (Test-Path $view) { cmd /c rmdir $view }
Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue; New-Item -ItemType Directory -Force $work, $bin, (Split-Path $good) | Out-Null
Copy-Item "$src\app\*" $bin -Recurse -Force; Copy-Item "$src\probe\PawsOff.VmProbe.exe" $good -Force; Copy-Item $good $bad

# Данные: пустая папка службы и 40 файлов с меткой.
$private = New-Object Security.AccessControl.DirectorySecurity; $private.SetSecurityDescriptorSddlForm('O:SYG:SYD:P(A;OICI;FA;;;SY)')
foreach ($d in $data, "$data\vaults", "$data\vaults\probe") { if (-not (Test-Path $d)) { [IO.Directory]::CreateDirectory($d, $private) | Out-Null } }
Remove-Item "$data\vaults\probe\*" -Recurse -Force; Remove-Item "$data\service.log" -ErrorAction SilentlyContinue
0..39 | ForEach-Object { [IO.File]::WriteAllText("$data\vaults\probe\f$_.txt", 'PAWS-TEST-SECRET') }
@{ Settings = @{ SilentDeny = @('explorer.exe') }; Vaults = @(@{ Id = 'probe'; Name = 'Проверка'; Kind = 'Other'; RealPath = "$data\vaults\probe"; ViewPath = $view; Exe = $good; AllowUnsigned = $true; UserSid = $sid }) } |
    ConvertTo-Json -Depth 5 | ForEach-Object { [IO.File]::WriteAllText("$data\guard.json", $_) }

if (-not (Get-Service PawsOff -ErrorAction SilentlyContinue)) {
    $driver = (Get-ChildItem HKLM:\SYSTEM\CurrentControlSet\Services | Where-Object { $_.PSChildName -match '^WinFsp(\+|$)' -and $_.GetValue('Type') -eq 2 }).PSChildName
    New-Service PawsOff -BinaryPathName "`"$bin\PawsOff.Service.exe`"" -StartupType Manual -DependsOn $driver -DisplayName 'Paws Off' | Out-Null
}
$w = [Diagnostics.Stopwatch]::StartNew(); Start-Service PawsOff; Say "служба запущена за $($w.ElapsedMilliseconds) мс, ссылка на месте: $([bool]((Get-Item $view -Force).Attributes -band 1024))"

# Программа обычного пользователя на его рабочем столе.
function Launch($exe, $arguments, $level = 'Limited') {
    $name = 'PawsProbe' + [guid]::NewGuid().ToString('N').Substring(0, 6)
    Register-ScheduledTask $name -Principal (New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel $level) -Action (New-ScheduledTaskAction -Execute $exe -Argument $arguments) | Out-Null
    Start-ScheduledTask $name; Start-Sleep -Milliseconds 300; Unregister-ScheduledTask $name -Confirm:$false
}
function Wait-End($file, $seconds) { $end = (Get-Date).AddSeconds($seconds); while ((Get-Date) -lt $end) { if ((Test-Path $file) -and (Select-String $file -Pattern 'КОНЕЦ' -Encoding UTF8 -Quiet)) { return }; Start-Sleep -Milliseconds 200 }; Say "не дождался $file" }
function Show($title, $file) { Say "=== $title"; if (Test-Path $file) { Get-Content $file -Encoding UTF8 | ForEach-Object { Say $_ } } else { Say 'нет файла' } }
function Size($file) { if (Test-Path $file) { (Get-Item $file).Length } else { 0 } }

Launch $good "good $view $work\good.txt"; Wait-End "$work\good.txt" 40; Show 'своя программа' "$work\good.txt"

# Канал пускает только PawsOff.App.exe из папки службы: на время проверки там стоит пробник.
Move-Item "$bin\PawsOff.App.exe" "$bin\app.keep" -Force; Copy-Item $good "$bin\PawsOff.App.exe"
foreach ($decision in 'ReleaseWithoutAccess', 'Quarantine') {
    if (-not (Test-Path $bad)) { Copy-Item $good $bad }
    $c = "$work\client-$decision.txt"; $s = "$work\stranger-$decision.txt"
    Launch "$bin\PawsOff.App.exe" "client $decision $c 9"; Start-Sleep 1
    Launch $bad "stranger $view $s"; Start-Sleep 2
    $a = (Size "$s.self"), (Size "$s.child"); Start-Sleep 1; $b = (Size "$s.self"), (Size "$s.child")
    Say "заморозка: программа $($a[0]) -> $($b[0]), потомок $($a[1]) -> $($b[1]), отчёта ещё нет: $(-not (Test-Path $s))"
    Wait-End $c 12; Show $decision $c; Show 'посторонняя' $s
    Say "после решения: программа $(Size "$s.self"), потомок $(Size "$s.child"), процессов $(@(Get-Process stranger -ErrorAction SilentlyContinue).Count), файл на месте: $(Test-Path $bad)"
    Get-Process stranger -ErrorAction SilentlyContinue | Stop-Process -Force
}
Remove-Item "$bin\PawsOff.App.exe"; Move-Item "$bin\app.keep" "$bin\PawsOff.App.exe"
Say "карантин: $((Get-ChildItem "$data\quarantine" | ForEach-Object { "$($_.Extension) $($_.Length)" }) -join ', ')"

# Упавшая служба: данные закрыты, после запуска всё возвращается.
Stop-Process -Name PawsOff.Service -Force; Start-Sleep 1
$open = try { [IO.File]::ReadAllText("$view\f1.txt") } catch { 'закрыто' }; Say "служба убита, чтение: $open"
Start-Service PawsOff; Launch $good "good $view $work\good2.txt"; Wait-End "$work\good2.txt" 30
Say "после запуска ошибок у своей программы: $(@(Select-String "$work\good2.txt" -Pattern 'НЕТ' -Encoding UTF8 -CaseSensitive).Count)"
Stop-Service PawsOff; Say "служба остановлена: $((Get-Service PawsOff).Status)"
Show 'журнал службы' "$data\service.log"
Say 'ВСЁ'
