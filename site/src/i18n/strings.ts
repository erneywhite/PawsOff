// Все тексты сайта. Программа говорит о себе «я», к человеку на «ты» и без рода.
// Факты берутся из README.ru.md и README.md: чего там нет, того нет и здесь.

const ru = {
  htmlLang: 'ru',
  title: 'Pawsoff: сторож для входов в Telegram, Discord и браузеры',
  description:
    'Бесплатная программа для Windows 10 и 11. Не даёт посторонним программам читать файлы, по которым входят в Telegram, Discord, браузеры, OBS и Steam. Подозрительных замораживает.',
  skip: 'Перейти к содержанию',
  menu: 'Меню',
  nav: [
    ['#catch', 'Как ловлю'],
    ['#programs', 'Кого сторожу'],
    ['#safe', 'Сейф'],
    ['#limits', 'Чего не умею'],
  ],
  lang: { href: '/', short: 'EN', label: 'English version', code: 'en' },
  stars: 'Звёзды на GitHub',

  get: {
    soon: 'Скоро для Windows',
    now: 'Скачать для Windows',
    short: 'Скачать',
    downloads: 'Загрузок',
    req: 'Бесплатно. Windows 11 или Windows 10 версии 2004 и новее, x64.',
  },
  hero: {
    title: 'Посторожу входы в\u00a0твои аккаунты',
    lead: 'Не дам посторонним программам читать файлы, по которым входят в Telegram, Discord, браузеры, OBS и Steam.',
    more: 'Посмотреть, как ловлю',
  },
  why: {
    title: 'Вору не нужен твой пароль, ему хватит папки',
    body: [
      'Часть вирусов не подбирает пароли, а копирует папку, где мессенджер или браузер хранит вход. С такой копией можно войти в твой аккаунт, часто без кода и пароля.',
    ],
    path: ['C:\\Users\\demo\\AppData\\Roaming\\', 'discord'],
    who: 'Кто откроет эту папку',
    before: ['Без меня', 'Любая программа, запущенная под твоей учётной записью'],
    after: ['Со мной', 'Только та, чей это вход'],
  },
  catch: {
    title: ['crack_setup.exe', 'лез в\u00a0Discord'],
    of: 'из 5',
    signsLabel: 'признаков кражи',
    signs: ['Без подписи', 'Только что появился', 'Из Загрузок или Temp', 'Полез за ключом входа', 'Запущен скриптом'],
    unlit: 'не сошлось',
    done: 'Доступ закрыт, программа заморожена',
    note: 'Событие выдумано. Каждый горящий палец показывает, что мне не понравилось.',
  },
  decide: {
    title: 'Я заморозил, решаешь ты',
    lead: 'Замораживаю программу без подписи, если она запущена из папки, куда её могли положить без прав администратора. Всё, что она запустила, замораживаю вместе с ней.',
    shot: 'Алерт Pawsoff: crack_setup.exe из Загрузок, без подписи, хотел прочитать файлы Discord. Три кнопки с решениями.',
    options: [
      ['Завершить и в карантин', 'Завершу программу и всё, что она запустила, а её файл уберу в карантин. Вернуть его оттуда пока нельзя.'],
      ['Отпустить без доступа', 'Программа продолжит работать, но охраняемые файлы не откроет. Всё остальное ей доступно.'],
      ['Оставить замороженной', 'Решить можно позже, в журнале.'],
    ],
    toastTitle: 'Остальным просто отказываю',
    toastBody: 'Если чужая программа не похожа на вора, она получает отказ и работает дальше. Приходит короткое уведомление, решать ничего не нужно.',
    toast: {
      title: 'Не пустил в Telegram',
      exe: 'synctool.exe',
      note: 'Доступ закрыт, решать ничего не нужно.',
    },
  },
  programs: {
    title: 'Кого сторожу',
    names: ['Telegram', 'Discord', 'Discord Phoenix', 'Chrome', 'Edge', 'Firefox', 'Brave', 'Opera', 'Vivaldi', 'Steam', 'OBS Studio'],
    notes: [
      ['Telegram', 'Вместе с лишними копиями данных, если найду их на дисках.'],
      ['Discord', 'Защищён слабее остальных: его скрипты может подменить любая программа, и я этого не замечу.'],
      ['Discord Phoenix', 'Нужен дополнительный параметр запуска. Объясню, что поменяю, и спрошу согласие. В аккаунт придётся войти ещё раз.'],
      ['Steam', 'Охраняю и вход, и скрипты интерфейса: менять их может только сам Steam.'],
      ['OBS Studio', 'Новый плагин без подписи нужно подтвердить PIN.'],
      ['Другие браузеры', 'На основе Chromium и Firefox узнаю по устройству. Проверены Waterfox, LibreWolf и ungoogled-chromium.'],
    ],
    how: 'Программы запускаются теми же ярлыками, что и раньше.',
  },
  safe: {
    title: 'Сейф для твоих файлов',
    lead: 'Одна зашифрованная папка. Открывается по PIN или через Windows Hello на выбранное время и видна в Проводнике, а в меню файла есть пункт «Убрать в сейф».',
    pick: 'На сколько открыть',
    times: ['15 мин', '1 час', 'До блокировки'],
    closed: 'закрыт',
    until: 'открыт до {t}, ещё {m} мин',
    lock: 'открыт до блокировки экрана',
    close: 'Закрыть',
    name: 'Сейф',
    compat: ['Формат совместим с ', 'Cryptomator', '. С ключом восстановления файлы откроет и он, в том числе после переустановки Windows.'],
    warn: 'Ключ сейфа хранится и на этом компьютере. От человека или вируса с правами администратора сейф не защитит, и от вора, который унёс компьютер без BitLocker, тоже. Включи BitLocker.',
  },
  journal: {
    title: 'Каждый отказ пишу в журнал',
    shot: 'Журнал Pawsoff: три отказа и подробности одного из них. События выдуманы.',
    facts: [
      ['Приманки', 'Расставляю поддельные папки программ, которых у тебя нет. Обычным программам читать в них нечего. Программу без подписи или скрипт, которые прочитали там файл, замораживаю. Самодельный бэкап, который обходит AppData целиком, тоже замёрзнет, поэтому исключи в нём эти папки.'],
      ['PIN или Windows Hello', 'Спрашиваю PIN, когда кто-то хочет выключить охрану или снять с неё программу. Если включить Windows Hello, хватит лица, пальца или PIN от Windows, а мой PIN останется запасным. Попытки завершить меня силой тоже попадают в журнал.'],
    ],
  },
  limits: {
    title: 'Чего не умею',
    lead: 'Полной защиты не обещаю. Обычные воры копируют папки, и их я останавливаю. Остального обещать не могу.',
    main: [
      ['Я не антивирус', 'Компьютер не проверяю и сеть не блокирую.'],
      ['Память запущенных программ не закрываю', 'Вирус может залезть в уже работающий Telegram или браузер и прочитать файлы через него. От вируса, написанного специально против меня, не спасу.'],
      ['Вирус с правами администратора не остановлю', 'Если он целенаправленно меня убирает, то своего добьётся.'],
      ['Сторожу только программы из списка', 'Их папки не шифрую, только закрываю от чужих. Шифруются файлы в сейфе.'],
    ],
    moreTitle: 'Ещё ограничения',
    more: [
      'Охраняемой программе я доверяю. Проверки того, что работает внутри неё, ловят не всё.',
      'Если меня перезапустили при открытой охраняемой программе, её тоже придётся перезапустить. До этого она может не сохранять новые входы и настройки.',
      'Сетевая песочница, которую могут включить браузеры на Chromium, пока не работает с дисковыми томами WinFsp: входы на сайты могут пропадать. Если замечу это, предупрежу.',
      'Steam с включённой отладкой встроенного браузера под охраной не работает.',
      'Если сертификат издателя программы отозвали, я узнаю об этом только после самой Windows.',
      'Лучше всего работаю под учётной записью администратора с включённым контролем учётных записей (UAC). Без прав администратора PIN может подсмотреть другая программа, а при выключенном UAC защита слабее.',
      'PIN и журнал общие для всех, кто входит в этот компьютер.',
    ],
  },
  install: {
    title: 'Как поставить',
    steps: [
      ['Запусти PawsoffSetup.exe', 'Нужны права администратора. Платного сертификата у установщика нет, поэтому SmartScreen может показать предупреждение.'],
      ['Сверь файл, если хочешь', 'SHA-256 записан в файле release.txt рядом с установщиком. Свой посчитает эта команда в PowerShell:'],
      ['Пройди настройку', 'Помогу выбрать программы, задать PIN, включить Windows Hello и сохранить ключ восстановления. Храни его не на этом компьютере.'],
    ],
    cmd: 'Get-FileHash .\\PawsoffSetup.exe',
    copy: 'Скопировать',
    copied: 'Скопировано',
    copyFail: 'Не вышло, выдели текст',
  },
  faq: {
    title: 'Вопросы',
    items: [
      ['На чём тебя проверяли?', 'Установку, обновление, удаление и сейф в виртуальной машине с Windows 10 22H2, охрану программ в основном на Windows 11. Вход в настоящий аккаунт под охраной проверен для Telegram, Discord Phoenix и Steam, а для браузеров, обычного Discord и OBS нет. Обновления охраняемых программ по большей части не проверялись.'],
      ['Что делать, если PIN забыт?', 'Есть аварийная команда. Она спросит ключ восстановления, вернёт данные программ на прежние места и выключит охрану. Если потеряны и PIN, и ключ, обычным способом охрану не снять, а файлы сейфа после поломки Windows не вернуть.'],
      ['Попадут ли данные программ в бэкап?', 'В обычный бэкап папки пользователя не попадут, хотя он пройдёт без видимой ошибки: пока программа под охраной, её данные лежат в другом месте. Перед переездом на новый компьютер или переустановкой Windows сними охрану или удали меня, и папки вернутся. Папку с зашифрованными файлами сейфа можно копировать как есть.'],
      ['Как ты обновляешься?', 'Раз в день спрашиваю у GitHub, вышла ли новая версия. О тебе и компьютере при этом ничего не сообщаю, проверку можно выключить. Обновление ставится по кнопке, если сошлась подпись автора, и просит PIN.'],
      ['Как тебя удалить?', 'Через «Установленные приложения» Windows. Спрошу PIN и верну папки программ на место. Если есть сейф, спрошу, расшифровать файлы или оставить зашифрованными.'],
      ['Зачем вместе с тобой ставится WinFsp?', 'Это открытый драйвер, через него я закрываю папки. Пока я на компьютере, не удаляй его, иначе охраняемые папки не откроются. При удалении уберу и его, если ставил его я и другим программам он не нужен.'],
    ],
  },
  end: {
    soonTitle: 'Скоро для Windows',
    soonBody: 'Я почти готов, впереди первый выпуск. Перед ним откроется код под лицензией GPLv3.',
    nowTitle: 'Поставь сторожа',
    nowBody: 'Бесплатно, код открыт под лицензией GPLv3. Это первый выпуск, проверяли его в основном в виртуальных машинах.',
    coffee: 'Угостить автора кофе',
    source: 'Код на GitHub',
  },
  foot: {
    author: 'Автор',
    license: 'Лицензия GPLv3',
    winfsp: 'Папки закрываются с помощью WinFsp: WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.',
  },
};

export type Strings = typeof ru;

const en: Strings = {
  htmlLang: 'en',
  title: 'Pawsoff: a guard for your Telegram, Discord and browser logins',
  description:
    'A free program for Windows 10 and 11. It keeps other programs from reading the files that sign you in to Telegram, Discord, browsers, OBS and Steam, and freezes the suspicious ones.',
  skip: 'Skip to content',
  menu: 'Menu',
  nav: [
    ['#catch', 'How it works'],
    ['#programs', 'What I guard'],
    ['#safe', 'Safe'],
    ['#limits', 'What I can’t do'],
  ],
  lang: { href: '/ru/', short: 'RU', label: 'Русская версия', code: 'ru' },
  stars: 'GitHub stars',

  get: {
    soon: 'Coming soon for Windows',
    now: 'Download for Windows',
    short: 'Download',
    downloads: 'Downloads',
    req: 'Free. Windows 11, or Windows 10 version 2004 or later, x64.',
  },
  hero: {
    title: 'I’ll guard the way into your accounts',
    lead: 'I’ll keep other programs from reading the files that sign you in to Telegram, Discord, browsers, OBS and Steam.',
    more: 'See how I catch them',
  },
  why: {
    title: 'A thief doesn’t need your password, a folder is enough',
    body: [
      'Some malware steals no passwords at all. It copies the folder where a messenger or a browser keeps your sign-in, and whoever gets the copy is in your account, often without a code or password.',
    ],
    path: ['C:\\Users\\demo\\AppData\\Roaming\\', 'discord'],
    who: 'Who can open this folder',
    before: ['Without me', 'Any program running under your Windows account'],
    after: ['With me', 'Only the program it belongs to'],
  },
  catch: {
    title: ['crack_setup.exe', 'went for Discord'],
    of: 'of 5',
    signsLabel: 'signs of theft',
    signs: ['Not signed', 'Just appeared', 'From Downloads or Temp', 'Went for the login key', 'Started by a script'],
    unlit: 'no match',
    done: 'Access denied, program frozen',
    note: 'The event is made up. Each glowing finger shows something that looks suspicious to me.',
  },
  decide: {
    title: 'I froze it, you decide',
    lead: 'I freeze a program that isn’t signed and runs from a folder where it could have been dropped without administrator rights. Everything it started is frozen with it.',
    shot: 'Pawsoff alert: crack_setup.exe from Downloads, not signed, wanted to read Discord files. Three buttons to decide.',
    options: [
      ['Terminate and quarantine', 'I close the program and everything it started, and move its file to quarantine. It can’t be restored from there yet.'],
      ['Release without access', 'The program keeps running but can’t open guarded files. It can reach everything else.'],
      ['Keep frozen', 'You can decide later, in the journal.'],
    ],
    toastTitle: 'Others are simply refused',
    toastBody: 'If a stranger doesn’t look like a thief, it is refused and keeps running. You get a short notification and have nothing to decide.',
    toast: {
      title: 'Kept out of Telegram',
      exe: 'synctool.exe',
      note: 'Access denied, nothing for you to decide.',
    },
  },
  programs: {
    title: 'What I guard',
    names: ['Telegram', 'Discord', 'Discord Phoenix', 'Chrome', 'Edge', 'Firefox', 'Brave', 'Opera', 'Vivaldi', 'Steam', 'OBS Studio'],
    notes: [
      ['Telegram', 'Including extra copies of its data, if I find them on your drives.'],
      ['Discord', 'Protected less than the others: any program can swap its scripts, and I won’t notice.'],
      ['Discord Phoenix', 'Needs an extra start option. I explain the change and ask first. You will have to sign in once more.'],
      ['Steam', 'I guard both the login and the interface scripts: only Steam itself can change them.'],
      ['OBS Studio', 'A new unsigned plugin has to be confirmed with the PIN.'],
      ['Other browsers', 'I recognize the ones built on Chromium or Firefox by how they are put together. Waterfox, LibreWolf and ungoogled-chromium have been tried.'],
    ],
    how: 'Your programs keep starting from their usual shortcuts.',
  },
  safe: {
    title: 'A safe for your files',
    lead: 'One encrypted folder. It opens with the PIN or Windows Hello for as long as you choose and shows up in Explorer, and the file menu has a “Move to the safe” item.',
    pick: 'Keep it open for',
    times: ['15 min', '1 hour', 'Until screen lock'],
    closed: 'locked',
    until: 'open until {t}, {m} min left',
    lock: 'open until the screen locks',
    close: 'Lock',
    name: 'Safe',
    compat: ['The format is compatible with ', 'Cryptomator', '. With the recovery key it can open the files too, also after you reinstall Windows.'],
    warn: 'The safe’s key is also stored on this computer. The safe won’t protect your files from a person or malware with administrator rights, or from a thief who takes a computer without BitLocker. Turn BitLocker on.',
  },
  journal: {
    title: 'Every denial goes in the journal',
    shot: 'Pawsoff journal: three denials and the details of one of them. The events are made up.',
    facts: [
      ['Decoys', 'I set up fake folders of programs you don’t have. Ordinary programs have nothing to read there. An unsigned program or a script that reads a file in one gets frozen. So does a home-made backup that walks through all of AppData, so exclude these folders in it.'],
      ['PIN or Windows Hello', 'I ask for the PIN when someone wants to turn protection off or take a program off guard. With Windows Hello on, your face, finger or Windows PIN is enough, and my PIN stays as a backup. Attempts to kill me are logged too.'],
    ],
  },
  limits: {
    title: 'What I can’t do',
    lead: 'I don’t promise complete protection. Ordinary stealers copy folders, and those I stop. The rest I can’t promise.',
    main: [
      ['I’m not an antivirus', 'I don’t scan the computer or block network traffic.'],
      ['I don’t cover the memory of running programs', 'Malware can get into a Telegram or browser that is already running and read the files through it. I won’t save you from malware written specifically against me.'],
      ['I won’t stop malware with administrator rights', 'If it is built to get rid of me, it will manage that.'],
      ['I guard only the programs on the list', 'I don’t encrypt their folders, only close them to others. Files in the safe are encrypted.'],
    ],
    moreTitle: 'More limits',
    more: [
      'I trust the guarded program. Checks on what runs inside it can’t catch everything.',
      'If I’m restarted while a guarded program is open, that program has to be restarted too. Until then it may not save new sign-ins and settings.',
      'A network sandbox that Chromium-based browsers can turn on does not work with WinFsp disk volumes yet, and site sign-ins may be lost. I warn you when I see this.',
      'Steam does not work under guard with debugging of its built-in browser turned on.',
      'If the certificate of a program’s publisher is revoked, I learn about it only after Windows does.',
      'I work best under an administrator account with User Account Control (UAC) on. Without administrator rights another program can spy on the PIN, and with UAC off protection is weaker.',
      'The PIN and the journal are shared by everyone who signs in to this computer.',
    ],
  },
  install: {
    title: 'How to install',
    steps: [
      ['Run PawsoffSetup.exe', 'You need administrator rights. The installer has no paid certificate, so SmartScreen may show a warning.'],
      ['Check the file if you like', 'Its SHA-256 is in the release.txt file next to the installer. This PowerShell command shows yours:'],
      ['Go through the setup', 'I help you pick the programs, set a PIN, turn on Windows Hello and save the recovery key. Keep the key somewhere other than this computer.'],
    ],
    cmd: 'Get-FileHash .\\PawsoffSetup.exe',
    copy: 'Copy',
    copied: 'Copied',
    copyFail: 'Failed, select the text',
  },
  faq: {
    title: 'Questions',
    items: [
      ['What have you been tested on?', 'Install, update, uninstall and the safe in a Windows 10 22H2 virtual machine, program protection mostly on Windows 11. Signing in to a real account under guard has been checked for Telegram, Discord Phoenix and Steam, but not for browsers, the regular Discord client or OBS. Updates of guarded programs are mostly untested.'],
      ['What if I forget the PIN?', 'There is an emergency command. It asks for the recovery key, puts program data back where it was and turns protection off. If you lose both the PIN and the key, there is no ordinary way to turn protection off, and the files in the safe can’t be recovered after Windows breaks.'],
      ['Will my backup include the program data?', 'An ordinary backup of your user folder won’t, even though it finishes with no visible error: while a program is guarded, its data lives elsewhere. Before moving to a new computer or reinstalling Windows, take the programs off guard or uninstall me, and the folders go back. The folder with the safe’s encrypted files can be copied as it is.'],
      ['How do you update?', 'Once a day I ask GitHub whether a new version is out. That tells GitHub nothing about you or your computer, and you can turn it off. An update is installed when you press the button, if the author’s signature matches, and asks for the PIN.'],
      ['How do I uninstall you?', 'From “Installed apps” in Windows. I ask for the PIN and put the program folders back. If you have a safe, I ask whether to decrypt the files or leave them encrypted.'],
      ['Why does WinFsp come with you?', 'It is an open-source driver that I use to lock folders. Don’t uninstall it while I’m here, or the guarded folders won’t open. When you uninstall me, I remove it too, if I installed it and nothing else needs it.'],
    ],
  },
  end: {
    soonTitle: 'Coming soon for Windows',
    soonBody: 'I’m almost ready, the first release is next. The code will be opened under GPLv3 before it.',
    nowTitle: 'Put a guard on it',
    nowBody: 'Free, with the code open under GPLv3. This is the first release, tested mostly in virtual machines.',
    coffee: 'Buy the author a coffee',
    source: 'Code on GitHub',
  },
  foot: {
    author: 'Made by',
    license: 'GPLv3 license',
    winfsp: 'Folders are locked with WinFsp: WinFsp - Windows File System Proxy, Copyright (C) Bill Zissimopoulos.',
  },
};

export type Lang = 'ru' | 'en';
export const strings: Record<Lang, Strings> = { ru, en };
