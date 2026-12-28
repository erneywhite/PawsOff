// Проверка подсчёта: npm test (Node 22.18+ понимает TypeScript сам).
import assert from 'node:assert/strict';
import { countDownloads, mergeStats } from './stats.ts';

const setup = (n: number) => ({ name: 'PawsoffSetup.exe', download_count: n });
assert.equal(countDownloads([]), 0);
assert.equal(
  countDownloads([
    { assets: [setup(10), { name: 'release.txt', download_count: 900 }, { name: 'release.txt.sig', download_count: 900 }] },
    { assets: [setup(5)] },
    { draft: true, assets: [setup(1000)] },
    {},
  ]),
  15,
);

// GitHub не ответил: остаются сохранённые цифры, вниз загрузки не прыгают.
assert.deepEqual(mergeStats(null, { stars: 40, downloads: 2000 }, { stars: 10, downloads: 50 }), { stars: 40, downloads: 2000 });
assert.deepEqual(mergeStats({ stars: 38, downloads: null }, { stars: 40, downloads: 2000 }), { stars: 38, downloads: 2000 });
assert.deepEqual(mergeStats(null, undefined), { stars: null, downloads: null });
console.log('stats: ok');
