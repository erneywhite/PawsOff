# Собирает dist\setup\PawsoffSetup.exe. Нужны .NET 10 SDK, C++ Build Tools 2022, Windows SDK и dist\menu (src\PawsOff.Menu\build.cmd dist\menu).
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$out = "$PSScriptRoot\dist\setup"; $files = "$out\files"
$msi = "$PSScriptRoot\dist\winfsp\winfsp-2.2.26323.msi"
$hash = '36CE01F9EEDBBE6842B7FB4BEDC79D7D4F71983E8ACEB6877B46A07B331C7E19'
$version = ([xml](Get-Content Directory.Build.props)).Project.PropertyGroup.Version

if (-not (Test-Path $msi) -or (Get-FileHash $msi -Algorithm SHA256).Hash -ne $hash) {
    throw "Положи в dist\winfsp файл winfsp-2.2.26323.msi с https://github.com/winfsp/winfsp/releases/tag/v2.2"
}
if (-not (Test-Path dist\menu\PawsOff.msix)) { throw 'Сначала собери меню: src\PawsOff.Menu\build.cmd dist\menu' }

if (Test-Path $files) { Remove-Item $files -Recurse -Force }
# Окно последним: у службы своя заглушка WindowsBase.dll, с ней окно не запустится.
foreach ($part in @(@('Service', $files), @('Guard', "$files\Guard"), @('App', $files))) {
    dotnet publish "src\PawsOff.$($part[0])" -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -p:NuGetAudit=false -p:DebugType=none -o $part[1] --nologo -v q
    if ($LASTEXITCODE) { throw "PawsOff.$($part[0]) не собрался" }
}
New-Item -ItemType Directory "$files\WinFsp" | Out-Null
Copy-Item $msi "$files\WinFsp"
Copy-Item LICENSE $files

cmd /c "src\PawsOff.Bootstrap\build.cmd" $files "$out\PawsoffSetup.exe" $version
if ($LASTEXITCODE) { throw 'Установщик не собрался' }
Get-FileHash "$out\PawsoffSetup.exe" -Algorithm SHA256 | ForEach-Object Hash
