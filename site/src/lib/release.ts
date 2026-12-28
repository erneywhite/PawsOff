import { execFileSync } from 'node:child_process';
import { fetchStats, latestOf, mergeStats, type Stats } from './stats';

export const REPO = 'erneywhite/PawsOff';
export const GITHUB = `https://github.com/${REPO}`;
export const KOFI = 'https://ko-fi.com/erneywhite';
/** Имя установщика от версии не зависит, поэтому ссылка всегда ведёт на последний выпуск. */
export const SETUP = `${GITHUB}/releases/latest/download/PawsoffSetup.exe`;
/** До первого выпуска репозиторий закрыт: ссылки на GitHub открывались бы страницей 404. */
export const RELEASED = import.meta.env.RELEASED === 'true';

/** Версия по последнему тегу. В Directory.Build.props бывает версия, которая ещё не вышла. */
const tagged = (): Stats => {
  let tags: string[] = [];
  try {
    tags = execFileSync('git', ['tag', '--list', 'v*', '--sort=-v:refname'], { encoding: 'utf8' }).split('\n');
  } catch {} // сборка без git: версию дорисует браузер
  return { stars: null, downloads: null, latest: latestOf(tags.map((tag_name) => ({ tag_name }))) };
};
let once: Promise<Stats> | null = null;
/** Один запрос на все страницы. GitHub не ответил: цифры дорисует браузер. */
export const buildStats = () =>
  (once ??= RELEASED ? fetchStats(REPO, process.env.GITHUB_TOKEN).catch(() => null).then((s) => mergeStats(s, tagged())) : Promise.resolve(mergeStats()));
