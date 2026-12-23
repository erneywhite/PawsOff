# Запускать внутри тестовой ВМ от администратора. Собирает SafeProbe, запускает его от SYSTEM и печатает отчёты.
param([string]$Level = '2100', [int]$NoChildren = 0)
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
if ((Get-CimInstance Win32_ComputerSystem).Model -notmatch 'VMware|Virtual') { throw 'Это не виртуальная машина' }
$bin = 'C:\PawsTestBin'; $exe = "$bin\SafeProbe.exe"
& C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /platform:x64 /out:$exe "$bin\SafeProbe.cs"
if ($LASTEXITCODE) { exit 1 }
$t = 'PawsTest'
Register-ScheduledTask -TaskName $t -Force -User SYSTEM -RunLevel Highest -Action (New-ScheduledTaskAction -Execute $exe -Argument "run $Level $NoChildren") | Out-Null
try {
    Remove-Item C:\PawsTest\out\run.txt -ErrorAction SilentlyContinue
    Start-ScheduledTask $t
    $end = (Get-Date).AddSeconds(75)
    while ((Get-Date) -lt $end -and -not ((Test-Path C:\PawsTest\out\run.txt) -and (Select-String -Path C:\PawsTest\out\run.txt -Pattern '^(DONE|EXCEPTION)' -Quiet))) { Start-Sleep -Milliseconds 500 }
} finally { Unregister-ScheduledTask $t -Confirm:$false }
Get-ChildItem C:\PawsTest\out\*.txt | Sort-Object LastWriteTime | ForEach-Object { "=== $($_.Name)"; Get-Content $_.FullName -Encoding UTF8 }
