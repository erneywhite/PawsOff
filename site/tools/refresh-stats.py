#!/usr/bin/env python3
"""Обновляет stats.json сайта: звёзды на GitHub, загрузки установщика и версию выпуска.

Запускается по расписанию на сервере (Cron в панели), раз в час:

    python3 refresh-stats.py /путь/к/корню/сайта/stats.json

Сайт сначала читает этот файл со своего домена, поэтому посетители не упираются
в лимит GitHub API (60 запросов в час).

Правила те же, что в src/lib/stats.ts. Загрузки не уменьшаются. Если GitHub не ответил
совсем, прошлый файл остаётся как есть.

Только стандартная библиотека Python 3.8+. GITHUB_TOKEN в окружении необязателен.
Проверка правил без сети: python3 refresh-stats.py --self-test
"""
import json
import os
import re
import sys
import tempfile
import time
import urllib.request

REPO = 'erneywhite/PawsOff'
SETUP = 'PawsoffSetup.exe'


def count_downloads(releases):
    return sum(
        int(a.get('download_count') or 0)
        for r in releases if not r.get('draft')
        for a in r.get('assets') or [] if a.get('name') == SETUP
    )


def latest_of(releases):
    for r in releases:
        if not r.get('draft') and not r.get('prerelease') and r.get('tag_name'):
            v = re.sub('^v', '', r['tag_name'])
            return v if re.fullmatch(r'\d+\.\d+\.\d+', v) else None
    return None


def merge(new, old):
    """Звёзды и версия из свежего ответа, загрузки наибольшие из известных."""
    old = old or {}
    counts = [x['downloads'] for x in (new, old) if x.get('downloads') is not None]
    return {
        'stars': new['stars'] if new.get('stars') is not None else old.get('stars'),
        'downloads': max(counts) if counts else None,
        'latest': new.get('latest') or old.get('latest'),
    }


def get(path, token):
    req = urllib.request.Request(
        f'https://api.github.com/repos/{REPO}{path}',
        headers={'Accept': 'application/vnd.github+json', 'User-Agent': 'pawsoff-site-stats'},
    )
    if token:
        req.add_header('Authorization', f'Bearer {token}')
    with urllib.request.urlopen(req, timeout=20) as r:
        return json.load(r)


def fetch(token):
    new, errors = {'stars': None, 'downloads': None, 'latest': None}, []
    try:
        new['stars'] = int(get('', token).get('stargazers_count') or 0)
    except Exception as e:  # noqa: BLE001 — любая ошибка сети или ответа
        errors.append(f'repo: {e}')
    try:
        releases = get('/releases?per_page=100', token)
        new['downloads'] = count_downloads(releases)
        new['latest'] = latest_of(releases)
    except Exception as e:  # noqa: BLE001
        errors.append(f'releases: {e}')
    return new, errors


def write_atomic(path, data):
    folder = os.path.dirname(os.path.abspath(path))
    fd, tmp = tempfile.mkstemp(prefix='.stats-', dir=folder)
    with os.fdopen(fd, 'w', encoding='utf-8') as f:
        json.dump(data, f, ensure_ascii=False, separators=(',', ':'))
    os.chmod(tmp, 0o644)  # nginx читает файл от своего пользователя
    os.replace(tmp, path)


def self_test():
    rel = [
        {'assets': [{'name': SETUP, 'download_count': 10}, {'name': 'release.txt', 'download_count': 900}]},
        {'assets': [{'name': SETUP, 'download_count': 5}]},
        {'draft': True, 'assets': [{'name': SETUP, 'download_count': 1000}]},
        {},
    ]
    assert count_downloads(rel) == 15
    assert latest_of([{'draft': True, 'tag_name': 'v0.4.0'}, {'prerelease': True, 'tag_name': 'v0.3.0'}, {'tag_name': 'v0.2.0'}]) == '0.2.0'
    assert latest_of(rel) is None
    old = {'stars': 40, 'downloads': 2000, 'latest': '0.2.0'}
    assert merge({'stars': None, 'downloads': 15, 'latest': None}, old) == old
    assert merge({'stars': 3, 'downloads': None}, None) == {'stars': 3, 'downloads': None, 'latest': None}
    # Прошлый файл без версии: она появляется из свежего ответа.
    assert merge({'stars': 1, 'downloads': 7, 'latest': '0.2.0'}, {'stars': 0, 'downloads': 3})['latest'] == '0.2.0'
    print('refresh-stats: self-test ok')


def main(argv):
    if argv[1:] == ['--self-test']:
        self_test()
        return 0
    if len(argv) != 2:
        print(__doc__)
        return 2
    path = argv[1]
    try:
        with open(path, encoding='utf-8') as f:
            old = json.load(f)
    except (OSError, ValueError):
        old = None
    new, errors = fetch(os.environ.get('GITHUB_TOKEN'))
    for e in errors:
        print('GitHub:', e, file=sys.stderr)
    if new['stars'] is None and new['downloads'] is None:
        print('GitHub не ответил, прошлый stats.json оставлен как есть', file=sys.stderr)
        return 1
    data = merge(new, old)
    data['updated'] = int(time.time())
    write_atomic(path, data)
    print('stats.json:', json.dumps(data, ensure_ascii=False))
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
