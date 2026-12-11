// Lector web de Koma: biblioteca, serie y lector vertical. El progreso se guarda en el PC (el mismo que usa
// el lector de escritorio) y «Seguir» abre donde se dejó, en el móvil o en el PC. Todo el texto se pone con textContent.
'use strict';
(() => {
  const app = document.getElementById('app');
  const store = {
    get(k, d) { try { return localStorage.getItem(k) ?? d; } catch { return d; } },
    set(k, v) { try { localStorage.setItem(k, v); } catch { /* sin almacenamiento */ } },
  };
  let cleanup = null;

  function h(tag, attrs, ...kids) {
    const el = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v === null || v === undefined || v === false) continue;
      if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
      else if (k === 'class') el.className = v;
      else el.setAttribute(k, v === true ? '' : String(v));
    }
    for (const kid of kids.flat()) {
      if (kid === null || kid === undefined || kid === false) continue;
      el.append(kid instanceof Node ? kid : document.createTextNode(String(kid)));
    }
    return el;
  }

  async function api(path) {
    const r = await fetch(path, { credentials: 'same-origin', headers: { Accept: 'application/json' } });
    if (r.status === 401) { location.href = '/login'; throw new Error('Sin sesión'); }
    if (!r.ok) throw new Error(r.status === 404 ? 'Ya no está en la biblioteca.' : 'Error ' + r.status);
    return r.json();
  }

  function saveProgress(chapter, page, pages, finished) {
    return fetch('/api/progress', {
      method: 'POST', credentials: 'same-origin', keepalive: true,
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ chapter, page, pages, finished }),
    }).catch(() => { /* sin conexión: se reintenta con el siguiente cambio */ });
  }

  function failed(e) {
    app.replaceChildren(h('main', {}, h('p', { class: 'empty' }, 'No se pudo cargar: ', e.message), h('p', { class: 'empty' }, h('a', { class: 'link', href: '#/' }, 'Volver a la biblioteca'))));
  }

  function route() {
    if (cleanup) { cleanup(); cleanup = null; }
    document.body.className = '';
    window.scrollTo(0, 0);
    const m = (location.hash || '#/').match(/^#\/(?:(s|r)\/(\d+))?/);
    const view = !m || !m[1] ? library() : m[1] === 's' ? series(+m[2]) : reader(+m[2]);
    view.catch(failed);
  }

  function logout() {
    return h('form', { method: 'post', action: '/logout' }, h('button', { class: 'icon-btn', type: 'submit', title: 'Cerrar sesión en este dispositivo' }, 'Salir'));
  }

  function card(href, id, title, sub, badge, accent, adult) {
    return h('a', { class: 'card', href },
      h('div', { class: 'cover' + (adult ? ' adult' : '') },
        h('img', { src: '/cover/' + id, alt: '', loading: 'lazy', decoding: 'async', onerror: (e) => { e.target.style.visibility = 'hidden'; } }),
        badge ? h('span', { class: 'badge' + (accent ? ' accent' : '') }, badge) : null),
      h('div', { class: 't' }, title),
      sub ? h('div', { class: 's' }, sub) : null);
  }

  // ------------------------------------------------------------------ biblioteca
  async function library() {
    let root = store.get('root', 'downloads');
    let q = '';
    const cont = h('section');
    const grid = h('section', {}, h('p', { class: 'loading' }, 'Cargando…'));
    const tab = (value, label) => h('button', { type: 'button', role: 'tab', 'aria-selected': root === value ? 'true' : 'false', onclick: (e) => {
      root = value; store.set('root', value);
      tabs.querySelectorAll('button').forEach(b => b.setAttribute('aria-selected', b === e.currentTarget ? 'true' : 'false'));
      load().catch(failed);
    } }, label);
    const tabs = h('div', { class: 'tabs', role: 'tablist' }, tab('downloads', 'Mis series'), tab('ready', 'Listas'));
    let timer = 0;
    const search = h('input', { class: 'search', type: 'search', placeholder: 'Buscar serie', 'aria-label': 'Buscar serie', oninput: (e) => {
      clearTimeout(timer); timer = setTimeout(() => { q = e.target.value.trim(); load().catch(failed); }, 300);
    } });
    app.replaceChildren(h('header', { class: 'top' }, h('h1', {}, 'Koma'), logout()), h('main', {}, tabs, search, cont, grid));

    api('/api/continue').then(d => {
      if (!d.items.length) return;
      cont.replaceChildren(h('h2', {}, 'Seguir leyendo'), h('div', { class: 'strip' }, d.items.map(i =>
        card('#/r/' + i.chapterId, i.seriesId, i.title, i.label, i.kind === 'resume' ? 'pág. ' + i.page : i.kind === 'next' ? 'Siguiente' : 'Empezar', true, i.adult))));
    }).catch(() => {});

    async function load() {
      const d = await api('/api/library?root=' + root + '&q=' + encodeURIComponent(q));
      cont.hidden = q.length > 0;
      grid.replaceChildren(
        h('h2', {}, q ? 'Resultados' : root === 'ready' ? 'Listas' : 'Mis series', ' · ', d.series.length),
        d.series.length === 0 ? h('p', { class: 'empty' }, q ? 'Ninguna serie coincide.' : 'No hay series con capítulos en el disco.')
          : h('div', { class: 'grid' }, d.series.map(s => card('#/s/' + s.id, s.id, s.title,
              s.lastRead ? 'Último: cap. ' + s.lastRead : s.chapters + (s.chapters === 1 ? ' capítulo' : ' capítulos'), null, false, s.adult))));
    }
    await load();
  }

  // ------------------------------------------------------------------ serie
  async function series(id) {
    const d = await api('/api/series/' + id);
    document.title = d.title + ' · Koma';
    let desc = store.get('order', 'asc') === 'desc';
    const list = h('ul', { class: 'list' });
    const draw = () => {
      const rows = desc ? [...d.chapters].reverse() : d.chapters;
      list.replaceChildren(...rows.map(c => {
        const pill = c.reading ? h('span', { class: 'pill reading' }, 'pág. ' + c.page + '/' + c.total)
          : c.finished ? h('span', { class: 'pill read' }, 'Leído') : null;
        return h('li', { class: c.finished && !c.reading ? 'done' : '' }, h('a', { href: '#/r/' + c.id },
          h('div', { class: 'l' }, h('b', {}, c.label), h('span', {}, [c.title, c.pages + (c.pages === 1 ? ' página' : ' páginas')].filter(Boolean).join(' · '))),
          pill));
      }));
    };
    draw();
    const order = h('button', { class: 'link', type: 'button', onclick: (e) => {
      desc = !desc; store.set('order', desc ? 'desc' : 'asc'); e.currentTarget.textContent = desc ? 'Más recientes primero' : 'Desde el principio'; draw();
    } }, desc ? 'Más recientes primero' : 'Desde el principio');
    const cont = d.continue;
    const label = !cont ? null : cont.kind === 'resume' ? 'Seguir · ' + cont.label + (cont.page > 1 ? ' · pág. ' + cont.page : '')
      : cont.kind === 'next' ? 'Siguiente · ' + cont.label : 'Empezar · ' + cont.label;
    const synopsis = d.synopsis ? h('p', { class: 'synopsis', onclick: (e) => e.currentTarget.classList.toggle('open') }, d.synopsis) : null;
    app.replaceChildren(
      h('header', { class: 'top' }, h('a', { class: 'icon-btn', href: '#/', 'aria-label': 'Volver a la biblioteca' }, '←'), h('h1', {}, d.title)),
      h('main', {},
        h('div', { class: 'series-head' },
          h('div', { class: 'cover' + (d.adult ? ' adult' : '') }, h('img', { src: '/cover/' + d.id, alt: '' })),
          h('div', {}, h('h2', { class: 'title' }, d.title), d.authors ? h('div', { class: 'muted' }, d.authors) : null,
            h('div', { class: 'muted' }, d.chapters.length + (d.chapters.length === 1 ? ' capítulo en el PC' : ' capítulos en el PC')),
            d.genres.length ? h('div', { class: 'genres' }, d.genres.map(g => h('span', {}, g))) : null)),
        synopsis,
        label ? h('a', { class: 'btn continue', href: '#/r/' + cont.chapterId }, '▶ ', label)
          : h('p', { class: 'muted' }, d.chapters.length ? 'Has leído todo lo que hay en el PC.' : 'No hay capítulos en el disco.'),
        h('div', { class: 'list-tools' }, h('h2', {}, 'Capítulos'), order),
        list));
  }

  // ------------------------------------------------------------------ lector vertical
  async function reader(id) {
    const c = await api('/api/chapter/' + id);
    document.title = c.series + ' · ' + c.label;
    document.body.className = 'reading';
    const width = Math.min(2400, Math.round(window.innerWidth * (window.devicePixelRatio || 1)));
    const missing = new Set(c.missing);
    const pos = h('span', { class: 'pos' }, '');
    const top = h('header', { class: 'top' },
      h('a', { class: 'icon-btn', href: c.seriesId ? '#/s/' + c.seriesId : '#/', 'aria-label': 'Volver a la serie' }, '←'),
      h('h1', {}, c.series + ' · ' + c.label), pos);
    const bar = h('div', { class: 'progress-bar', style: 'width:0' });
    const pages = [];
    for (let i = 0; i < c.count; i++) {
      const size = c.sizes[i];
      pages.push(missing.has(i) ? h('div', { class: 'missing', 'data-i': i }, 'Falta esta página')
        : h('img', { 'data-i': i, 'data-src': '/page/' + c.id + '/' + i + '?w=' + width, alt: 'Página ' + (i + 1),
            width: size ? size[0] : null, height: size ? size[1] : null, decoding: 'async',
            onload: (e) => e.target.classList.add('ok') }));
    }
    const end = h('section', { class: 'end' },
      h('p', {}, 'Fin de ' + c.label),
      h('div', { class: 'row' },
        c.next ? h('a', { class: 'btn', href: '#/r/' + c.next.id }, 'Siguiente: ' + c.next.label) : h('span', { class: 'muted' }, 'No hay más capítulos en el PC.'),
        h('a', { class: 'btn secondary', href: c.seriesId ? '#/s/' + c.seriesId : '#/' }, 'Volver a la serie')));
    app.replaceChildren(top, h('div', { class: 'pages', onclick: () => top.classList.toggle('hidden') }, pages), end, bar);

    // Carga perezosa: las páginas cercanas a la vista (las dimensiones ya reservan su sitio, no hay saltos).
    const load = new IntersectionObserver(entries => {
      for (const e of entries) if (e.isIntersecting && e.target.dataset.src) { e.target.src = e.target.dataset.src; delete e.target.dataset.src; load.unobserve(e.target); }
    }, { rootMargin: '150% 0px' });
    pages.forEach(p => { if (p.tagName === 'IMG') load.observe(p); });

    let current = Math.min(Math.max(c.start, 0), c.count - 1);
    let saved = c.saved ? c.saved.page : 0;
    let finished = false;
    let saveTimer = 0;
    const show = () => {
      pos.textContent = (current + 1) + ' / ' + c.count;
      bar.style.width = ((current + 1) / c.count * 100) + '%';
    };
    const save = (now) => {
      clearTimeout(saveTimer);
      const run = () => {
        const page = finished ? c.count : current + 1;
        if (page === saved && !finished) return;
        saved = page;
        saveProgress(c.id, page, c.count, finished);
      };
      if (now) run(); else saveTimer = setTimeout(run, 1200);
    };
    let lastY = window.scrollY, ticking = false;
    const onScroll = () => {
      if (ticking) return;
      ticking = true;
      requestAnimationFrame(() => {
        ticking = false;
        const y = window.scrollY;
        if (Math.abs(y - lastY) > 12) { top.classList.toggle('hidden', y > lastY && y > 80); lastY = y; }
        const line = window.innerHeight * 0.35;
        let idx = 0;
        for (let i = 0; i < pages.length; i++) { if (pages[i].getBoundingClientRect().top <= line) idx = i; else break; }
        if (end.getBoundingClientRect().top < window.innerHeight * 0.8) { idx = c.count - 1; if (!finished) { finished = true; current = idx; show(); save(true); return; } }
        if (idx !== current) { current = idx; show(); save(false); }
      });
    };
    const onHide = () => { if (document.visibilityState === 'hidden') save(true); };
    window.addEventListener('scroll', onScroll, { passive: true });
    document.addEventListener('visibilitychange', onHide);
    window.addEventListener('pagehide', onHide);
    cleanup = () => {
      save(true);
      load.disconnect();
      window.removeEventListener('scroll', onScroll);
      document.removeEventListener('visibilitychange', onHide);
      window.removeEventListener('pagehide', onHide);
    };

    show();
    // Abre donde se dejó (en el móvil o en el PC); la primera vez que se abre, ya cuenta como leído ahora.
    if (current > 0) {
      const target = pages[current];
      if (target.dataset.src) { target.src = target.dataset.src; delete target.dataset.src; }
      requestAnimationFrame(() => { window.scrollTo(0, target.getBoundingClientRect().top + window.scrollY - 56); lastY = window.scrollY; });
    }
    saved = -1;
    save(true);
  }

  window.addEventListener('hashchange', route);
  route();
})();
