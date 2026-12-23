<img src="assets/icon.svg" width="72" alt="">

# Paws Off

Утилита для Windows 11: не даёт посторонним программам читать сессии Telegram, Discord и браузеров и показывает, кто пытался.

Программа в разработке, ставить её пока рано.

- `prototype/`: охрана на [WinFsp](https://github.com/winfsp/winfsp), проверена в виртуалке на настоящем Telegram.
- `src/`: служба, канал и приложение WPF. Охрана внутри пока подставная, посмотреть окна можно так: `dotnet run --project src/PawsOff.App -- --demo`.
- `design/`: макеты оформления, открыть `design/index.html`.

WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.

Автор: Erney White.
