[English](build.md) · **Русский** · [README](../README.ru.md)

# Сборка и код

## Демо-режим

Нужны Windows 10 (2004 и новее) или 11, x64, и [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0).

```
dotnet run --project src/PawsOff.App -- --demo
```

В окнах будут выдуманные события. Никакие папки не берутся под охрану, службы не ставятся. С параметром `--wizard` откроется мастер первого запуска.

## Сборка и тесты

```
dotnet build PawsOff.slnx
dotnet test PawsOff.slnx
```

Пункт «Убрать в сейф» для нового меню Windows 11 собирается отдельно, до основной сборки. Нужны C++ Build Tools 2022 и Windows SDK:

```
src\PawsOff.Menu\build.cmd dist\menu
```

`build-setup.ps1` собирает всё в один файл `dist\setup\PawsoffSetup.exe`. Ему нужны [winfsp-2.2.26323.msi](https://github.com/winfsp/winfsp/releases/tag/v2.2) в папке `dist\winfsp` и собранный пункт меню. Без настоящего ключа подписи скрипт собирает только проверочную сборку, с параметром `-Releases` (свой адрес выпусков). Для своей сборки впиши свой ключ в `src/PawsOff.Core/Updates/Release.cs`.

## Что где лежит

| Путь | Что там |
| --- | --- |
| `src/PawsOff.App` | окно, алерты и уведомления (WPF) |
| `src/PawsOff.Core` | общая логика и каталог программ |
| `src/PawsOff.Guard` | служба, которая держит охраняемые папки |
| `src/PawsOff.Service` | основная служба: журнал, поиск программ, запуск окна |
| `src/PawsOff.Protection` | том WinFsp, проверка программ, заморозка, карантин, приманки |
| `src/PawsOff.Ipc` | каналы между службами и окном |
| `src/PawsOff.Hosting` | общий код двух служб |
| `src/PawsOff.Setup` | шаги установки, обновления и удаления |
| `src/PawsOff.Bootstrap` | пускач установщика и упаковщик на C++ |
| `src/PawsOff.Menu` | пункт «Убрать в сейф» в новом меню Windows 11 |
| `tests` | тесты |
| `prototype` | ранние опыты с охраной |
| `design` | макеты оформления |

Название пишется Pawsoff. Папки, службы и репозиторий называются `PawsOff`.
