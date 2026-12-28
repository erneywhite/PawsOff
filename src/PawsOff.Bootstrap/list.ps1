# Список хешей для проверки программы в настройках (SetupCheck.Listed). Пишется последним: в папке должны быть уже все файлы.
param([Parameter(Mandatory)][string]$Folder)
$ErrorActionPreference = 'Stop'
$list = Join-Path $Folder 'files.sha256'
Remove-Item $list -ErrorAction Ignore
$root = (Resolve-Path $Folder).Path.TrimEnd('\') + '\'
$lines = @(Get-ChildItem $root -Recurse -File | Sort-Object FullName | ForEach-Object { "$((Get-FileHash $_.FullName -Algorithm SHA256).Hash)  $($_.FullName.Substring($root.Length))" })
[IO.File]::WriteAllLines($list, [string[]]($lines + 'end'))
