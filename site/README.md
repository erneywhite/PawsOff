# Сайт Pawsoff

Статический сайт на Astro. GSAP зажигает пальцы лапы по прокрутке, Lenis делает прокрутку плавной.
Английская версия лежит в корне, русская в `/ru/`, все тексты в `src/i18n/strings.ts`.
Факты в них взяты из README программы: если там что-то поменялось, поправь и здесь.

## Сборка

```sh
cd site
npm ci
cp .env.example .env    # и вписать адрес сайта в SITE_URL
npm run build           # результат в site/dist
```

Без `SITE_URL` сайт собирается, но без canonical и с пустым `sitemap.xml`. `npm run dev` запускает
сайт локально.

Снимки окон при сборке берутся из `assets/readme`, контуры лапы из `assets/icon.svg` переписаны
в `src/lib/paw.ts`, цвета из `Look.Dark.xaml` в `src/styles/site.css`.

Для рабочего сайта в `.env` нужна строка `RELEASED=true`. Без неё вместо кнопки скачивания стоит
надпись «Скоро для Windows», а ссылок на GitHub и счётчиков нет. Кнопка всегда ведёт на последний
`PawsoffSetup.exe`, поэтому после нового выпуска пересобирать сайт не нужно.

## Выкладка

Содержимое `site/dist` (не саму папку) кладут в корень сайта, хватает nginx. Имена файлов в `_astro/`
содержат хеш, их можно кешировать надолго. Страницы и счётчики браузер должен каждый раз сверять
с сервером, иначе после обновления старая страница попросит уже удалённые стили. HSTS повторён в каждом
блоке: nginx не передаёт заголовки сервера туда, где есть свой `add_header`.

```nginx
location ^~ /_astro/ {
    add_header Cache-Control "public, max-age=31536000, immutable";
    add_header Strict-Transport-Security "max-age=31536000";
}
location ~ \.html$ {
    add_header Cache-Control "no-cache";
    add_header Strict-Transport-Security "max-age=31536000";
}
location = /stats.json {
    add_header Cache-Control "no-cache";
    add_header Strict-Transport-Security "max-age=31536000";
}
```

## Версия, звёзды и загрузки

Считаются только загрузки `PawsoffSetup.exe`. Ноль не показывается, пороги в `src/lib/stats.ts`,
проверка `npm test`. Версия при сборке берётся из последнего тега `v*`. Цифры и версия попадают в HTML
при сборке и обновляются в браузере, поэтому после выпуска пересобирать сайт не нужно.

Чтобы посетители не упирались в лимит GitHub, на сервере раз в час запускают `tools/refresh-stats.py`
(нужен только Python 3.8+), сам скрипт кладут вне корня сайта:

```sh
python3 /путь/к/refresh-stats.py /путь/к/корню/сайта/stats.json
```

Если файла нет, он старше 6 часов или в нём нет версии, браузер спросит GitHub сам. При смене правил подсчёта менять
и `stats.ts`, и скрипт. Проверка скрипта: `python3 tools/refresh-stats.py --self-test`.
