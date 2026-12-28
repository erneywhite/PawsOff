// Живое на странице: пальцы загораются по прокрутке, сейф, копирование, счётчики.
// Лапа на первом экране наливается чистым CSS и от скрипта не зависит.
import { gsap } from 'gsap';
import { ScrollTrigger } from 'gsap/ScrollTrigger';
import Lenis from 'lenis';
import { DOWNLOADS_MIN, STARS_MIN, fetchStats, mergeStats, type Stats } from '../lib/stats';
import 'lenis/dist/lenis.css';

gsap.registerPlugin(ScrollTrigger);
const $ = <T extends Element = HTMLElement>(sel: string, root: ParentNode = document) => root.querySelector<T>(sel);

let lenis: Lenis | null = null;
const calm = matchMedia('(prefers-reduced-motion: reduce)');

// Анимации включаются и выключаются вместе с настройкой Windows, без перезагрузки страницы.
gsap.matchMedia().add('(prefers-reduced-motion: no-preference)', () => {
  // Отступ под шапку Lenis берёт из scroll-padding-top.
  const smooth = (lenis = new Lenis({ anchors: true }));
  const tick = (time: number) => smooth.raf(time * 1000);
  smooth.on('scroll', ScrollTrigger.update);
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

  // Картинки и раскрытые ответы меняют высоту страницы. Пересчёт один, когда высота устоялась.
  let settle = 0;
  const size = new ResizeObserver(() => {
    clearTimeout(settle);
    settle = window.setTimeout(() => ScrollTrigger.refresh(), 150);
  });
  size.observe($('main')!);

  return () => {
    size.disconnect();
    clearTimeout(settle);
    st.kill();
    seen.kill();
    gsap.ticker.remove(tick);
    smooth.destroy();
    lenis = null;
    scene.classList.remove('live');
    toast.classList.remove('hid');
    show(4, true);
  };
});

// ── Логотип прокручивает наверх, страница не перезагружается ──
$('[data-home]')!.addEventListener('click', (e) => {
  if (e.ctrlKey || e.metaKey || e.shiftKey || e.altKey) return; // открыть в новой вкладке
  e.preventDefault();
  history.replaceState(null, '', location.pathname);
  if (lenis) lenis.scrollTo(0, { duration: 0.9, easing: (x) => 1 - (1 - x) ** 4 });
  else window.scrollTo(0, 0);
});

// ── Вопросы и ограничения раскрываются плавно ──
document.querySelectorAll<HTMLDetailsElement>('.fold').forEach((fold) => {
  const body = $('.fold-body', fold)!;
  let anim: Animation | null = null;
  $('summary', fold)!.addEventListener('click', (e) => {
    if (calm.matches) return;
    e.preventDefault();
    const opening = !fold.open || fold.hasAttribute('data-closing');
    // Повторный клик на полпути разворачивает движение с той же высоты.
    const from = fold.open ? body.offsetHeight : 0;
    anim?.cancel();
    fold.open = true;
    fold.toggleAttribute('data-closing', !opening);
    const to = opening ? body.offsetHeight : 0;
    anim = body.animate(
      { height: [`${from}px`, `${to}px`], opacity: [from ? 1 : 0, to ? 1 : 0] },
      { duration: 280, easing: 'cubic-bezier(0.2, 0.8, 0.3, 1)', fill: 'forwards' },
    );
    anim.onfinish = () => {
      if (!opening) fold.open = false;
      fold.removeAttribute('data-closing');
      anim?.cancel();
      anim = null;
    };
  });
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

// ── Версия, звёзды и загрузки: stats.json с нашего домена, если он старше 6 часов
//    или в нём нет версии (на сервере старый скрипт), то GitHub ──
const src = $('#stats');
if (src) {
  const { repo, stats: built } = JSON.parse(src.textContent!) as { repo: string; stats: Stats };
  const KEY = 'pawsoff-stats';
  const nf = new Intl.NumberFormat(document.documentElement.lang);
  const draw = (s: Stats) => {
    const put = (name: string, text: string, hidden: boolean) =>
      document.querySelectorAll<HTMLElement>(`[data-stat="${name}"]`).forEach((el) => {
        $('b', el)!.textContent = text;
        el.hidden = hidden;
      });
    if (s.stars !== null) put('stars', nf.format(s.stars), s.stars < STARS_MIN);
    if (s.downloads !== null) put('downloads', nf.format(s.downloads), s.downloads < DOWNLOADS_MIN);
    if (s.latest) put('latest', s.latest, false);
  };
  let kept: Stats | null = null;
  try {
    kept = JSON.parse(localStorage.getItem(KEY) ?? 'null');
  } catch {}
  const file = await fetch('/stats.json', { cache: 'no-cache' })
    .then((r) => (r.ok ? (r.json() as Promise<Stats & { updated: number }>) : null))
    .catch(() => null);
  const fresh = file?.latest && Date.now() / 1000 - file.updated < 6 * 3600 ? null : await fetchStats(repo).catch(() => null);
  const best = mergeStats(fresh, file, kept, built);
  draw(best);
  try {
    localStorage.setItem(KEY, JSON.stringify(best));
  } catch {}
}
