import { fetchStats, type Stats } from './stats';

export const REPO = 'erneywhite/PawsOff';
export const GITHUB = `https://github.com/${REPO}`;
export const KOFI = 'https://ko-fi.com/erneywhite';
/** Имя установщика от версии не зависит, поэтому ссылка всегда ведёт на последний выпуск. */
export const SETUP = `${GITHUB}/releases/latest/download/PawsoffSetup.exe`;
/** До первого выпуска репозиторий закрыт: ссылки на GitHub открывались бы страницей 404. */
export const RELEASED = import.meta.env.RELEASED === 'true';

const nothing: Stats = { stars: null, downloads: null };
let once: Promise<Stats> | null = null;
/** Один запрос на все страницы. GitHub не ответил: цифры дорисует браузер. */
export const buildStats = () =>
  (once ??= RELEASED ? fetchStats(REPO, process.env.GITHUB_TOKEN).catch(() => nothing) : Promise.resolve(nothing));
