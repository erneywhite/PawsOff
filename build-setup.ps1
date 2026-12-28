# Собирает dist\setup\PawsoffSetup.exe. Нужны .NET 10 SDK, C++ Build Tools 2022, Windows SDK и dist\menu (src\PawsOff.Menu\build.cmd dist\menu).
# Рядом кладёт release.txt. Подписать: ssh-keygen -Y sign -f <ключ>.pub -n pawsoff-release release.txt, и выложить в выпуск v<версия> три файла: установщик, release.txt, release.txt.sig.
# -Releases: свой адрес выпусков, только для проверок.
param([string]$Releases)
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
# Пустое -p:Releases= затёрло бы адрес из проекта, поэтому без параметра не передаём ничего.
$address = @(if ($Releases) { "-p:Releases=$Releases" })
foreach ($part in @(@('Service', $files), @('Guard', "$files\Guard"), @('App', $files))) {
    dotnet publish "src\PawsOff.$($part[0])" -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -p:NuGetAudit=false -p:DebugType=none @address -o $part[1] --nologo -v q
    if ($LASTEXITCODE) { throw "PawsOff.$($part[0]) не собрался" }
}
$expected = if ($Releases) { $Releases } else { 'https://github.com/erneywhite/PawsOff/releases/' }
if (-not [Text.Encoding]::UTF8.GetString([IO.File]::ReadAllBytes("$files\PawsOff.App.dll")).Contains($expected)) { throw 'В программу не попал адрес выпусков' }
# Тестовому ключу верит только проверочная сборка (TEST_RELEASES).
$test = 'AAAAB3NzaC1yc2EAAAADAQABAAACAQDS87cpD0I49WU7'
foreach ($dll in Get-ChildItem $files -Recurse -Filter PawsOff.Core.dll) {
    if ([Text.Encoding]::Latin1.GetString([IO.File]::ReadAllBytes($dll)).Contains([Text.Encoding]::Latin1.GetString([Text.Encoding]::Unicode.GetBytes($test))) -ne [bool]$Releases) { throw "Тестовый ключ подписи: в $($dll.FullName) не то, что должно быть" }
}
New-Item -ItemType Directory "$files\WinFsp" | Out-Null
Copy-Item $msi "$files\WinFsp"
Copy-Item LICENSE $files

cmd /c "src\PawsOff.Bootstrap\build.cmd" $files "$out\PawsoffSetup.exe" $version
if ($LASTEXITCODE) { throw 'Установщик не собрался' }
$setup = Get-Item "$out\PawsoffSetup.exe"
$sum = (Get-FileHash $setup -Algorithm SHA256).Hash
[IO.File]::WriteAllText("$out\release.txt", "pawsoff 1`nversion $version`ndate $(Get-Date -Format 'yyyy-MM-dd')`nsize $($setup.Length)`nsha256 $sum`n")
$sum
