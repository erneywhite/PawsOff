// Проверка подсчёта: npm test (Node 22.18+ понимает TypeScript сам).
import assert from 'node:assert/strict';
import { countDownloads, latestOf, mergeStats } from './stats.ts';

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
const old = { stars: 40, downloads: 2000, latest: '0.9.0' };
assert.deepEqual(mergeStats(null, old, { stars: 10, downloads: 50, latest: '0.2.0' }), old);
assert.deepEqual(mergeStats({ stars: 38, downloads: null, latest: '0.10.0' }, old), { stars: 38, downloads: 2000, latest: '0.10.0' });
assert.deepEqual(mergeStats(null, undefined), { stars: null, downloads: null, latest: null });
// Старый stats.json без версии её не стирает.
assert.equal(mergeStats({ stars: 1, downloads: 5 } as never, old).latest, '0.9.0');

assert.equal(latestOf([{ draft: true, tag_name: 'v0.4.0' }, { prerelease: true, tag_name: 'v0.3.0' }, { tag_name: 'v0.2.0' }, { tag_name: 'v0.1.0' }]), '0.2.0');
assert.equal(latestOf([{ tag_name: '' }]), null);
console.log('stats: ok');
