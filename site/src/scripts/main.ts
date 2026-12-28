// Живое на странице: пальцы загораются по прокрутке, сейф, копирование, счётчики.
// Лапа на первом экране наливается чистым CSS и от скрипта не зависит.
import { gsap } from 'gsap';
import { ScrollTrigger } from 'gsap/ScrollTrigger';
import Lenis from 'lenis';
import { DOWNLOADS_MIN, STARS_MIN, fetchStats, mergeStats, type Stats } from '../lib/stats';
import 'lenis/dist/lenis.css';

gsap.registerPlugin(ScrollTrigger);
const $ = <T extends Element = HTMLElement>(sel: string, root: ParentNode = document) => root.querySelector<T>(sel);

// Анимации включаются и выключаются вместе с настройкой Windows, без перезагрузки страницы.
gsap.matchMedia().add('(prefers-reduced-motion: no-preference)', () => {
  // Отступ под шапку Lenis берёт из scroll-padding-top.
  const lenis = new Lenis({ anchors: true });
  const tick = (time: number) => lenis.raf(time * 1000);
  lenis.on('scroll', ScrollTrigger.update);
  gsap.ticker.add(tick);
  gsap.ticker.lagSmoothing(0);

  const scene = $('[data-catch]')!;
  const items = scene.querySelectorAll('li');
  const show = (step: number, done: boolean) => {
    if (scene.dataset.step !== String(step)) {
      scene.dataset.step = String(step);
      $('[data-n]', scene)!.textContent = String(step);
      items.forEach((li, i) => li.classList.toggle('on', i < step));
    }
    scene.toggleAttribute('data-done', done);
  };
  scene.classList.add('live');
  // Доли прокрутки: четыре пальца, потом итог и немного времени его прочитать.
  const st = ScrollTrigger.create({
    trigger: scene,
    start: 'top 72px',
    end: 'bottom bottom',
    onUpdate: ({ progress }) => show(Math.min(4, Math.floor(progress / 0.15)), progress > 0.72),
    onRefresh: ({ progress }) => show(Math.min(4, Math.floor(progress / 0.15)), progress > 0.72),
  });

  const toast = $('[data-toast]')!;
  toast.classList.add('hid');
  const seen = ScrollTrigger.create({ trigger: toast, start: 'top 80%', once: true, onEnter: () => toast.classList.remove('hid') });

  // Картинки и раскрытые ответы меняют высоту страницы.
  const size = new ResizeObserver(() => ScrollTrigger.refresh());
  size.observe($('main')!);

  return () => {
    size.disconnect();
    st.kill();
    seen.kill();
    gsap.ticker.remove(tick);
    lenis.destroy();
    scene.classList.remove('live');
    toast.classList.remove('hid');
    show(4, true);
  };
});

// ── Меню на телефоне ──
const menu = $<HTMLDetailsElement>('[data-menu]')!;
const shut = (focus = false) => {
  if (!menu.open) return;
  menu.open = false;
  if (focus) $('summary', menu)!.focus();
};
menu.addEventListener('click', (e) => (e.target as Element).closest('a') && shut());
document.addEventListener('click', (e) => menu.contains(e.target as Node) || shut());
document.addEventListener('keydown', (e) => e.key === 'Escape' && shut(true));

// ── Сейф: строка состояния та же, что в программе ──
const safe = $('[data-safe]')!;
const state = $('[data-state]', safe)!;
const close = $<HTMLButtonElement>('[data-close]', safe)!;
const radios = [...safe.querySelectorAll<HTMLInputElement>('input')];
let until = 0;
let timer = 0;
const setSafe = (v: string | null) => {
  clearInterval(timer);
  safe.classList.toggle('open', v !== null);
  safe.style.setProperty('--turn', v === null ? '0deg' : `${90 * (1 + radios.findIndex((r) => r.value === v))}deg`);
  close.disabled = v === null;
  if (v === null) {
    radios.forEach((r) => (r.checked = false));
    state.textContent = safe.dataset.closed!;
  } else if (v === 'lock') state.textContent = safe.dataset.lock!;
  else {
    until = Date.now() + Number(v) * 60000;
    const clock = new Intl.DateTimeFormat(document.documentElement.lang, { hour: '2-digit', minute: '2-digit' }).format(until);
    const draw = () => {
      const left = Math.ceil((until - Date.now()) / 60000);
      if (left <= 0) return setSafe(null);
      const text = safe.dataset.until!.replace('{t}', clock).replace('{m}', String(left));
      if (state.textContent !== text) state.textContent = text;
    };
    draw();
    timer = window.setInterval(draw, 5000);
  }
};
radios.forEach((r) => r.addEventListener('change', () => setSafe(r.value)));
close.addEventListener('click', () => {
  setSafe(null);
  radios[0].focus({ preventScroll: true });
});

// ── Копирование команды ──
document.querySelectorAll<HTMLButtonElement>('[data-copy]').forEach((b) => {
  const label = $('span', b)!;
  const text = label.textContent;
  let back = 0;
  b.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(b.dataset.copy!);
      label.textContent = b.dataset.ok!;
    } catch {
      label.textContent = b.dataset.fail!;
    }
    clearTimeout(back);
    back = window.setTimeout(() => (label.textContent = text), 2000);
  });
});

// ── Звёзды и загрузки: stats.json с нашего домена, если он старше 6 часов, то GitHub ──
const src = $('#stats');
if (src) {
  const { repo, stats: built } = JSON.parse(src.textContent!) as { repo: string; stats: Stats };
  const KEY = 'pawsoff-stats';
  const nf = new Intl.NumberFormat(document.documentElement.lang);
  const draw = (s: Stats) => {
    for (const [name, n, min] of [['stars', s.stars, STARS_MIN], ['downloads', s.downloads, DOWNLOADS_MIN]] as const) {
      const el = $(`[data-stat="${name}"]`);
      if (!el || n === null) continue;
      ($('b', el) ?? el).textContent = nf.format(n);
      el.hidden = n < min;
    }
  };
  let kept: Stats | null = null;
  try {
    kept = JSON.parse(localStorage.getItem(KEY) ?? 'null');
  } catch {}
  const file = await fetch('/stats.json', { cache: 'no-cache' })
    .then((r) => (r.ok ? (r.json() as Promise<Stats & { updated: number }>) : null))
    .catch(() => null);
  const fresh = file && Date.now() / 1000 - file.updated < 6 * 3600 ? null : await fetchStats(repo).catch(() => null);
  const best = mergeStats(fresh, file, kept, built);
  draw(best);
  try {
    localStorage.setItem(KEY, JSON.stringify(best));
  } catch {}
}
