// Звёзды и загрузки с GitHub. Подсчёт общий для сборки (цифры сразу в HTML) и браузера.
// Те же правила в tools/refresh-stats.py, менять вместе.

export interface Stats {
  stars: number | null;
  downloads: number | null;
}
interface Release {
  draft?: boolean;
  assets?: { name: string; download_count: number }[];
}

/** Ниже этих чисел цифры не показываем: «0 загрузок» отпугивает сильнее, чем пустое место. */
export const STARS_MIN = 25;
export const DOWNLOADS_MIN = 100;

/**
 * Считается только установщик, без release.txt и подписи. Обновление качает тот же файл,
 * поэтому это загрузки, а не люди.
 */
export const countDownloads = (releases: Release[]) =>
  releases
    .filter((r) => !r.draft)
    .flatMap((r) => r.assets ?? [])
    .filter((a) => a.name === 'PawsoffSetup.exe')
    .reduce((sum, a) => sum + (a.download_count || 0), 0);

/** От свежего источника к старому: звёзды из первого, где они есть, загрузки наибольшие. */
export function mergeStats(...items: (Stats | null | undefined)[]): Stats {
  const known = items.filter((x): x is Stats => !!x);
  const counts = known.map((s) => s.downloads).filter((n): n is number => n !== null);
  return {
    stars: known.find((s) => s.stars !== null)?.stars ?? null,
    downloads: counts.length ? Math.max(...counts) : null,
  };
}

export async function fetchStats(repo: string, token?: string): Promise<Stats> {
  const headers: Record<string, string> = { Accept: 'application/vnd.github+json' };
  if (token) headers.Authorization = `Bearer ${token}`;
  const get = async (path: string) => {
    const r = await fetch(`https://api.github.com/repos/${repo}${path}`, { headers, signal: AbortSignal.timeout(8000) });
    if (!r.ok) throw new Error(`GitHub ${r.status}`);
    return r.json();
  };
  // shortcut: первые 100 выпусков, листать страницы, когда их станет больше
  const [info, releases] = await Promise.allSettled([get(''), get('/releases?per_page=100')]);
  return {
    stars: info.status === 'fulfilled' ? Number(info.value.stargazers_count) || 0 : null,
    downloads: releases.status === 'fulfilled' ? countDownloads(releases.value) : null,
  };
}
