<img src="assets/icon.svg" width="72" alt="">

# Pawsoff

Утилита для Windows 11: не даёт посторонним программам читать сессии Telegram, Discord и браузеров и показывает, кто пытался.

Программа в разработке, ставить её пока рано.

- `prototype/`: охрана на [WinFsp](https://github.com/winfsp/winfsp), проверена в виртуалке на настоящем Telegram.
- `src/`: служба с охраной, канал и приложение WPF. Посмотреть окна с выдуманными событиями: `dotnet run --project src/PawsOff.App -- --demo`.
- Аварийный выход, если забыт PIN или программа сломалась: в терминале от имени администратора `PawsOff.Service.exe --recover`, команда спросит ключ восстановления и вернёт папки программ на место.
- `src/PawsOff.App/Fonts/`: шрифты интерфейса, собранные из Onest, Unbounded и IBM Plex Mono под другими именами. Лицензия SIL OFL 1.1, тексты лежат рядом.
- `tests/PawsOff.VmProbe/`: проверка охраны в виртуальной машине (`run.ps1`), на своём компьютере не запускать.
- `design/`: макеты оформления, первый круг `design/index.html`, второй `design/compare-2.html`, третий `design/compare-3.html`, четвёртый `design/round-4.html`, итог `design/round-5.html`.

## Лицензия

Copyright (C) 2026 Erney White. Код распространяется по [GNU GPL версии 3](LICENSE): его можно использовать, менять и раздавать, но переделанную версию при раздаче тоже нужно открыть под этой лицензией.

Папки закрываются с помощью [WinFsp](https://github.com/winfsp/winfsp): WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos, GPLv3. Шрифты под SIL OFL 1.1.
