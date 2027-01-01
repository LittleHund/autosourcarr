/* 0.6.2 (GST-1, GST-3, GST-5, GST-8): the guest pages (guest.html). A guest device by invite, a guest account and a
 * guest of the sign-in portal all get this page instead of the admin pages.
 *
 * What it may call is the list GUEST_ROUTES below and nothing else: every request goes through call(), which refuses
 * any other address before it is sent. So a guest's browser never asks for settings, tasks, events, preferences or any
 * other admin read (those answer 403 for a guest), and nothing here polls: a status changes on screen when the guest
 * opens the page or chooses Refresh. There is no live stream for guests.
 *
 * Every text that comes from the server (titles, notes, replies, names) is set as text, never as markup. Nothing is
 * stored in the browser except the light/dark choice the admin pages use as well.
 */
(() => {
  'use strict';
  const root = document.documentElement;
  // The same light/dark choice the admin pages keep (theme.js); read here so the page does not flash.
  const COLOR_KEY = 'autosourcarr.colorMode';
  function storedMode() { try { const value = localStorage.getItem(COLOR_KEY); return value === 'light' || value === 'dark' ? value : ''; } catch (_) { return ''; } }
  function systemMode() { try { return matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark'; } catch (_) { return 'dark'; } }
  function applyMode(mode) {
    root.setAttribute('data-color-mode', mode); root.setAttribute('data-ri-light', String(mode === 'light'));
    if (root.style) root.style.colorScheme = mode;
  }
  applyMode(storedMode() || systemMode());
  try { const theme = localStorage.getItem('autosourcarr.theme'); if (theme && /^[a-z0-9-]{1,40}$/.test(theme)) root.setAttribute('data-theme', theme); } catch (_) {}

  const GUEST_ROUTES = [
    ['GET', /^\/api\/v1\/auth\/me$/],
    ['POST', /^\/api\/v1\/auth\/logout$/],
    ['GET', /^\/api\/v1\/guest\/catalogue\/entries\?[a-z0-9=&%._~+-]*$/i],
    ['GET', /^\/api\/v1\/entries\/[0-9]{1,18}(\/chapters)?$/],
    ['GET', /^\/api\/v1\/guest\/requests$/],
    ['POST', /^\/api\/v1\/guest\/requests(\/mihon-backup)?$/],
    ['POST', /^\/api\/v1\/guest\/reports$/],
    ['GET', /^\/api\/v1\/guest\/mine\?[a-z0-9=&%._~+-]*$/i],
  ];
  const PAGE = 48, NOTE_LENGTH = 500, MAX_TITLES = 50, MAX_BACKUP_BYTES = 16 * 1024 * 1024, CHAPTER_STEP = 100;
  const $ = id => document.getElementById(id);

  function el(tag, props = {}, children = []) {
    const node = document.createElement(tag);
    for (const [key, value] of Object.entries(props)) {
      if (value === null || value === undefined || value === false) continue;
      if (key === 'text') node.textContent = String(value); else node.setAttribute(key, value === true ? '' : String(value));
    }
    for (const child of children) if (child !== null && child !== undefined && child !== false) node.append(child);
    return node;
  }
  const fill = (node, ...children) => { if (node) node.replaceChildren(...children.filter(child => child !== null && child !== undefined && child !== false)); };
  const when = seconds => { const n = Number(seconds); if (!(n > 0)) return ''; return new Date(n > 1e11 ? n : n * 1000).toLocaleString(); };
  const day = value => { const n = Number(value); if (!(n > 0)) return ''; return new Date(n > 1e11 ? n : n * 1000).toLocaleDateString(); };
  const plural = (count, one, many) => count + ' ' + (count === 1 ? one : many);
  // The same text rules as the admin pages (plainText and distinctTitles in app.js; this page loads no admin script).
  // A summary's Markdown becomes plain text (links keep their name, rules and emphasis marks go); it is still set as
  // text. Each distinct name is listed once: case and spacing do not make a new one.
  function plainText(value) {
    let s = String(value ?? '').replace(/\r\n?/g, '\n').replace(/<br\s*\/?>/gi, '\n');
    s = s.replace(/!?\[([^\]\n]*)\]\(\s*<?([^)\s>]*)>?(?:\s+"[^"\n]*")?\s*\)/g, (_, name, url) => name.trim() || url);
    s = s.replace(/^[ \t]*(?:[-*_][ \t]*){3,}$/gm, '').replace(/^[ \t]*#{1,6}[ \t]+/gm, '').replace(/^[ \t]*>[ \t]?/gm, '').replace(/^([ \t]*)[*+-][ \t]+/gm, '$1• ');
    for (let pass = 0; pass < 2; pass++) s = s.replace(/(\*\*|__|~~)(?=\S)([^\n]*?\S)\1/g, '$2').replace(/(^|[^\w*])\*(?=[^\s*])([^*\n]*?[^\s*])\*(?!\w)/g, '$1$2').replace(/(^|[^\w_])_(?=[^\s_])([^_\n]*?[^\s_])_(?!\w)/g, '$1$2');
    s = s.replace(/`([^`\n]+)`/g, '$1').replace(/\\([\\`*_{}\[\]()#+.!>~-])/g, '$1');
    return s.replace(/[ \t]+$/gm, '').replace(/\n{3,}/g, '\n\n').trim();
  }
  const titleKey = value => String(value ?? '').normalize('NFKC').toLowerCase().replace(/\s+/g, ' ').trim();
  function otherTitles(rows, mainTitle) {
    const seen = new Set([titleKey(mainTitle)]), names = [];
    for (const row of Array.isArray(rows) ? rows : []) {
      const name = row && typeof row.title === 'string' ? row.title.replace(/\s+/g, ' ').trim() : '', key = titleKey(name);
      if (key && !seen.has(key)) { seen.add(key); names.push(name); }
    }
    return names;
  }
  let toastTimer = null;
  function toast(message) {
    const box = $('toast'); if (!box) return;
    box.textContent = message; if (box.style) box.style.display = 'block';
    clearTimeout(toastTimer); toastTimer = setTimeout(() => { if (box.style) box.style.display = 'none'; }, 4000);
  }

  // ---- requests ---------------------------------------------------------------------------------------------------
  async function call(method, path, body, upload) {
    if (!GUEST_ROUTES.some(([verb, pattern]) => verb === method && pattern.test(path))) throw new Error('This page does not call ' + method + ' ' + path + '.');
    const options = { method, credentials: 'same-origin', cache: 'no-store', headers: { Accept: 'application/json' } };
    if (upload) { options.body = upload.body; Object.assign(options.headers, upload.headers); }
    else if (body !== undefined) { options.headers['Content-Type'] = 'application/json'; options.body = JSON.stringify(body); }
    let response;
    try { response = await fetch(path, options); }
    catch (_) { throw Object.assign(new Error('AutoSourcarr is not answering. Check the connection and try again.'), { status: 0 }); }
    let data = null; try { data = await response.json(); } catch (_) { data = null; }
    if (!response.ok) {
      const detail = data && typeof data.detail === 'string' ? data.detail : '';
      const retry = Number(response.headers && response.headers.get ? response.headers.get('Retry-After') : 0) || 0;
      throw Object.assign(new Error(detail || 'The request failed (HTTP ' + response.status + ').'), { status: response.status, retryAfter: retry, said: detail !== '', login: data && typeof data.login === 'string' ? data.login : '' });
    }
    return data && typeof data === 'object' ? data : {};
  }
  const query = values => Object.entries(values).filter(([, value]) => value !== '' && value !== null && value !== undefined && value !== false)
    .map(([key, value]) => encodeURIComponent(key) + '=' + encodeURIComponent(String(value))).join('&');

  const state = {
    me: null, route: '', generation: 0, ended: false,
    catalogue: { search: '', cursor: '', previous: [], next: null, page: 1, loaded: false },
    entry: { id: 0, shown: CHAPTER_STEP, entry: null, chapters: null },
    request: { loaded: false, allowance: null, busy: false },
    mine: { archived: false, sections: {}, limits: null, read: 0, requestsFallback: false },
    report: { target: null, busy: false, opener: null },
  };

  /* A read that is not ready yet ("preparing", 503 with Retry-After) or over a limit (429) is a calm waiting state with
     a Retry button; it is tried again by itself a few times while the guest stays on the page. Anything else is said
     once, with Retry. A guest access that ended (401, or 403 on a guest route) ends the pages. */
  function showState(box, error, retry, generation, attempt = 0) {
    if (!box) return;
    if (!error) { fill(box); box.removeAttribute('data-state'); return; }
    if (error.status === 401 || error.status === 403) { accessEnded(error); return; }
    const waiting = error.status === 503 || error.status === 429;
    box.setAttribute('data-state', waiting ? 'waiting' : 'error');
    const text = error.status === 503 ? (error.said ? error.message.replace(/\s*Retry shortly\.?$/i, '') : 'AutoSourcarr is preparing this page.') + (attempt < 3 ? ' It is tried again in a moment.' : ' Choose Retry to try again.')
      : error.status === 429 ? 'That was a lot of requests. Wait a moment, then try again.' : error.message;
    const button = el('button', { type: 'button', text: 'Retry' });
    button.addEventListener('click', () => retry(0));
    fill(box, el('p', { text }), button);
    if (waiting && attempt < 3) {
      const delay = Math.min(15, Math.max(2, error.retryAfter || 2)) * 1000;
      setTimeout(() => { if (generation === state.generation && !state.ended) retry(attempt + 1); }, delay);
    }
  }
  function loading(box, text = 'Loading…') { if (box) { box.setAttribute('data-state', 'loading'); fill(box, el('p', { class: 'muted', text })); } }

  // ---- shell ------------------------------------------------------------------------------------------------------
  const PAGES = { '/catalogue': 'guestCatalogue', '/entry': 'guestEntry', '/request': 'guestRequest', '/mine': 'guestMine', '/device': 'guestDevice' };
  const TITLES = { '/catalogue': 'Catalogue', '/entry': 'Entry', '/request': 'Request a title', '/mine': 'My requests and reports', '/device': 'This device' };
  function parseRoute(hash) {
    const path = String(hash || '').replace(/^#/, '');
    const entry = /^\/entry\/([0-9]{1,18})$/.exec(path);
    if (entry) return { page: '/entry', id: Number(entry[1]) };
    return Object.prototype.hasOwnProperty.call(PAGES, path) && path !== '/entry' ? { page: path } : { page: '/catalogue' };
  }
  function showSection(id) {
    for (const name of ['guestStart', ...Object.values(PAGES)]) { const section = $(name); if (section) section.classList.toggle('active', name === id); }
  }
  function markNavigation(page) {
    const current = page === '/entry' ? '/catalogue' : page;
    for (const button of document.querySelectorAll('[data-guest-route]')) {
      const on = button.getAttribute('data-guest-route') === current;
      button.classList.toggle('active', on);
      if (on) button.setAttribute('aria-current', 'page'); else button.removeAttribute('aria-current');
    }
  }
  const phone = () => { try { return matchMedia('(max-width: 767px)').matches; } catch (_) { return false; } };
  function setSidebar(open) {
    const sidebar = $('riSidebar'), toggle = $('riMenuToggle'), scrim = $('riSidebarScrim');
    root.classList.toggle('riSidebarOpen', open);
    if (toggle) { toggle.setAttribute('aria-expanded', String(open)); toggle.setAttribute('aria-label', open ? 'Close navigation' : 'Open navigation'); }
    if (scrim) scrim.hidden = !open;
    // Off screen on a phone: its buttons must not take keyboard focus.
    if (sidebar) sidebar.inert = phone() && !open;
  }
  function go(path) { if (location.hash === '#' + path) route(); else location.hash = '#' + path; }

  function route() {
    if (!state.me || state.ended) return;
    const target = parseRoute(location.hash);
    state.generation++; state.route = target.page;
    setSidebar(false);
    showSection(PAGES[target.page]); markNavigation(target.page);
    document.title = TITLES[target.page] + ' · AutoSourcarr';
    if (target.page === '/catalogue') { if (!state.catalogue.loaded) loadCatalogue(); }
    else if (target.page === '/entry') openEntry(target.id);
    else if (target.page === '/request') loadAllowance();
    else if (target.page === '/mine') loadMine();
    else if (target.page === '/device') renderDevice();
    try { scrollTo(0, 0); } catch (_) {}
  }

  function blocked(text, actions) {
    state.ended = true; state.generation++;
    showSection('guestStart');
    for (const button of document.querySelectorAll('[data-guest-route]')) button.disabled = true;
    const who = $('guestWho'); if (who) who.hidden = true;
    $('guestStartText').textContent = text;
    fill($('guestStartActions'), ...actions);
  }
  const linkButton = (label, href, cls = 'guestButton') => el('a', { class: cls, href, text: label });
  function accessEnded(error) {
    if (state.ended) return;
    const login = error && error.login && error.login.startsWith('/') && !error.login.startsWith('//') ? error.login : '/login';
    blocked(error && error.status === 403 ? 'Guest access on this device has ended, or this page is not open to guests any more. Ask an admin for a new invite, or sign in with an account.'
      : 'This device is no longer signed in as a guest. Ask an admin for a new invite link, or sign in with an account.', [linkButton('Sign in', login, 'guestButton goodAction')]);
  }

  // ---- catalogue --------------------------------------------------------------------------------------------------
  function card(item) {
    const id = Number(item.id);
    const cover = el('span', { class: 'guestCover' }, [typeof item.cover_url === 'string' && /^\/api\/v1\/covers\/[0-9]+$/.test(item.cover_url)
      ? el('img', { src: item.cover_url + '?size=thumb', alt: '', loading: 'lazy', decoding: 'async' }) : null]);
    const sources = Array.isArray(item.sources) ? item.sources.filter(name => typeof name === 'string') : [];
    return el('a', { class: 'guestCard', href: '#/entry/' + id, 'data-entry': id }, [cover,
      el('span', { class: 'guestCardBody' }, [el('strong', { text: item.preferred_title || 'Untitled' }),
        el('small', { class: 'muted', text: [item.status_label, sources.length ? plural(sources.length, 'source', 'sources') : ''].filter(Boolean).join(' · ') })])]);
  }
  async function loadCatalogue(attempt = 0) {
    const view = state.catalogue, generation = state.generation, box = $('guestCatalogueState');
    if (!attempt) loading(box);
    try {
      const data = await call('GET', '/api/v1/guest/catalogue/entries?' + query({ limit: PAGE, cursor: view.search ? '' : view.cursor, search: view.search }));
      if (generation !== state.generation) return;
      const items = Array.isArray(data.items) ? data.items : [];
      view.loaded = true; view.next = !view.search && data.has_more && typeof data.next_cursor === 'string' ? data.next_cursor : null;
      showState(box, null);
      fill($('guestCatalogueGrid'), ...items.map(card));
      if (!items.length) fill(box, el('p', { class: 'emptyTaskState', text: view.search ? 'No title matches "' + view.search + '". You can ask for it under Request a title.' : 'The catalogue is empty.' }));
      $('guestCataloguePage').textContent = view.search ? plural(items.length, 'match', 'matches') : 'Page ' + view.page;
      $('guestCataloguePrevious').disabled = view.search !== '' || view.previous.length === 0;
      $('guestCatalogueNext').disabled = view.next === null;
      $('guestCatalogueClear').hidden = view.search === '';
    } catch (error) {
      if (generation !== state.generation) return;
      view.loaded = false;
      showState(box, error, loadCatalogue, generation, attempt);
    }
  }
  function wireCatalogue() {
    $('guestCatalogueForm').addEventListener('submit', event => {
      event.preventDefault();
      Object.assign(state.catalogue, { search: $('guestCatalogueSearch').value.trim().slice(0, 200), cursor: '', previous: [], page: 1 });
      state.generation++; loadCatalogue();
    });
    $('guestCatalogueClear').addEventListener('click', () => {
      $('guestCatalogueSearch').value = '';
      Object.assign(state.catalogue, { search: '', cursor: '', previous: [], page: 1 }); state.generation++; loadCatalogue();
    });
    $('guestCatalogueNext').addEventListener('click', () => {
      const view = state.catalogue; if (view.next === null) return;
      view.previous.push(view.cursor); view.cursor = view.next; view.page++; state.generation++; loadCatalogue();
    });
    $('guestCataloguePrevious').addEventListener('click', () => {
      const view = state.catalogue; if (!view.previous.length) return;
      view.cursor = view.previous.pop(); view.page = Math.max(1, view.page - 1); state.generation++; loadCatalogue();
    });
    $('guestCatalogueRefresh').addEventListener('click', () => { state.generation++; loadCatalogue(); });
  }

  // ---- entry ------------------------------------------------------------------------------------------------------
  const webLink = value => typeof value === 'string' && /^https?:\/\/[^\s<>"']+$/i.test(value) ? value : '';
  function reportButton(target, label = 'Mark as incorrect') {
    const button = el('button', { type: 'button', class: 'guestReportButton', text: label, 'data-report': target.chapter_id ? 'chapter' : 'entry' });
    button.addEventListener('click', () => openReport(target, button));
    return button;
  }
  function chapterLabel(chapter) {
    const name = typeof chapter.display_name === 'string' ? chapter.display_name.trim() : '';
    return name || (chapter.chapter_number !== null && chapter.chapter_number !== undefined ? 'Chapter ' + chapter.chapter_number : 'Chapter');
  }
  function renderChapters() {
    const view = state.entry, chapters = view.chapters || [], title = view.entry ? view.entry.preferred_title || 'this entry' : 'this entry';
    const list = el('ul', { class: 'guestChapters' }, chapters.slice(0, view.shown).map(chapter => {
      const locked = chapter.content_access && chapter.content_access !== 'open' && chapter.content_access !== 'unlocked';
      const label = chapterLabel(chapter);
      return el('li', {}, [el('span', { class: 'guestChapterText' }, [el('strong', { text: label }),
        el('small', { class: 'muted', text: [day(chapter.upload_date), chapter.serving_source_name, locked ? 'locked at the source' : ''].filter(Boolean).join(' · ') })]),
        reportButton({ chapter_id: Number(chapter.id), label: label + ' of ' + title })]);
    }));
    const parts = [el('h3', { text: 'Chapters (' + chapters.length + ')' })];
    if (!chapters.length) parts.push(el('p', { class: 'muted', text: 'No chapters are known yet.' })); else parts.push(list);
    if (chapters.length > view.shown) {
      const more = el('button', { type: 'button', text: 'Show ' + Math.min(CHAPTER_STEP, chapters.length - view.shown) + ' more chapters' });
      more.addEventListener('click', () => { view.shown += CHAPTER_STEP; renderChapters(); });
      parts.push(more);
    }
    fill($('guestEntryChapters'), ...parts);
  }
  function renderEntry() {
    const entry = state.entry.entry; if (!entry) return;
    const title = entry.preferred_title || 'Untitled';
    $('guestEntryTitle').textContent = title;
    $('guestEntrySubtitle').textContent = [entry.status_label, [entry.author, entry.artist].filter((name, index, all) => name && all.indexOf(name) === index).join(', ')].filter(Boolean).join(' · ');
    document.title = title + ' · AutoSourcarr';
    const genre = Array.isArray(entry.genre) ? entry.genre.filter(item => typeof item === 'string').join(', ') : typeof entry.genre === 'string' ? entry.genre : '';
    const names = otherTitles(entry.titles, title).slice(0, 20), description = plainText(entry.description);
    const records = [...(Array.isArray(entry.matches) ? entry.matches : []), ...(Array.isArray(entry.source_variants) ? entry.source_variants : [])];
    const sources = records.length ? el('ul', { class: 'guestSources' }, records.map(record => {
      const link = webLink(record.real_url);
      return el('li', {}, [el('span', {}, [el('strong', { text: record.source_name || 'Source' }),
        el('small', { class: 'muted', text: [record.source_lang, record.source_title, Number(record.chapter_count) > 0 ? plural(Number(record.chapter_count), 'chapter', 'chapters') : ''].filter(Boolean).join(' · ') })]),
        link ? el('a', { class: 'guestButton', href: link, target: '_blank', rel: 'noopener noreferrer', text: 'Open at the source' }) : null]);
    })) : el('p', { class: 'muted', text: 'No source has this title yet.' });
    fill($('guestEntryBody'),
      el('div', { class: 'guestEntryTop' }, [
        el('span', { class: 'guestCover guestEntryCover' }, [typeof entry.cover_url === 'string' && /^\/api\/v1\/covers\/[0-9]+$/.test(entry.cover_url) ? el('img', { src: entry.cover_url + '?size=large', alt: '' }) : null]),
        el('div', { class: 'guestEntryInfo' }, [
          genre ? el('p', { class: 'muted', text: genre }) : null,
          description ? el('p', { class: 'guestDescription', text: description }) : null,
          names.length ? el('p', { class: 'muted', text: 'Also known as: ' + names.join(' · ') }) : null,
          el('div', { class: 'toolbar wrap' }, [reportButton({ entry_id: Number(entry.id), label: title }, 'Mark this entry as incorrect')])])]),
      el('div', { class: 'statusPanel' }, [el('h3', { text: 'Sources (' + records.length + ')' }), sources]),
      el('div', { class: 'statusPanel', id: 'guestEntryChapters' }));
    renderChapters();
  }
  async function openEntry(id, attempt = 0) {
    const view = state.entry, generation = state.generation, box = $('guestEntryState');
    if (!attempt) {
      if (view.id !== id) { Object.assign(view, { id, shown: CHAPTER_STEP, entry: null, chapters: null }); fill($('guestEntryBody')); $('guestEntryTitle').textContent = 'Entry'; $('guestEntrySubtitle').textContent = ''; }
      loading(box);
    }
    try {
      const [entry, chapters] = await Promise.all([call('GET', '/api/v1/entries/' + id), call('GET', '/api/v1/entries/' + id + '/chapters')]);
      if (generation !== state.generation) return;
      view.entry = entry; view.chapters = Array.isArray(chapters.items) ? chapters.items : [];
      showState(box, null); renderEntry();
    } catch (error) {
      if (generation !== state.generation) return;
      if (error.status === 404) { box.setAttribute('data-state', 'error'); fill(box, el('p', { text: 'This entry no longer exists. It may have been merged into another one.' }), linkButton('Back to the catalogue', '#/catalogue')); return; }
      showState(box, error, tries => openEntry(id, tries), generation, attempt);
    }
  }

  // ---- report -----------------------------------------------------------------------------------------------------
  function countNote() { $('guestReportCount').textContent = $('guestReportNote').value.length + ' of ' + NOTE_LENGTH + ' characters'; }
  function openReport(target, opener) {
    const dialog = $('guestReportDialog');
    Object.assign(state.report, { target, opener, busy: false });
    $('guestReportTarget').textContent = (target.chapter_id ? 'Chapter: ' : 'Entry: ') + target.label;
    $('guestReportNote').value = ''; $('guestReportStatus').textContent = ''; $('guestReportSend').disabled = false; $('guestReportSend').hidden = false; countNote();
    if (typeof dialog.showModal === 'function') { if (!dialog.open) dialog.showModal(); } else dialog.setAttribute('open', '');
    $('guestReportNote').focus();
  }
  function closeReport() {
    const dialog = $('guestReportDialog');
    if (typeof dialog.close === 'function') { if (dialog.open) dialog.close(); } else dialog.removeAttribute('open');
    const opener = state.report.opener; state.report.target = null; state.report.opener = null;
    if (opener && opener.focus) opener.focus();
  }
  async function sendReport(event) {
    event.preventDefault();
    const report = state.report, status = $('guestReportStatus'); if (!report.target || report.busy) return;
    const note = $('guestReportNote').value.trim();
    if (note.length > NOTE_LENGTH) { status.textContent = 'The note is too long: at most ' + NOTE_LENGTH + ' characters.'; return; }
    const body = report.target.chapter_id ? { chapter_id: report.target.chapter_id } : { entry_id: report.target.entry_id };
    if (note) body.note = note;
    report.busy = true; $('guestReportSend').disabled = true; status.textContent = 'Sending…';
    try {
      const answer = await call('POST', '/api/v1/guest/reports', body);
      status.textContent = answer.already_reported_by_you ? 'You reported this before and it is still waiting. Your note was updated.'
        : 'Sent. An admin will look at it; follow it under My requests and reports.';
      $('guestReportSend').hidden = true; state.mine.read = 0;
      toast(status.textContent);
    } catch (error) {
      if (error.status === 401) { closeReport(); accessEnded(error); return; }
      status.textContent = error.status === 409 ? 'Reports are switched off on this server.'
        : error.status === 404 ? 'This no longer exists; it may have been fixed already. Refresh the page.' : error.message;
      $('guestReportSend').disabled = false;
    } finally { report.busy = false; }
  }
  function wireReport() {
    $('guestReportForm').addEventListener('submit', sendReport);
    $('guestReportClose').addEventListener('click', closeReport);
    $('guestReportNote').addEventListener('input', countNote);
    $('guestReportDialog').addEventListener('cancel', event => { event.preventDefault(); closeReport(); });
  }

  // ---- request ----------------------------------------------------------------------------------------------------
  function allowanceText(allowance) {
    if (!allowance) return '';
    if (allowance.enabled === false) return 'Requests are switched off on this server.';
    const auto = allowance.auto_approve ? ' Your requests need no approval; each title is still only added when the import accepts it.' : '';
    if (allowance.unlimited || !(Number(allowance.limit) > 0)) return 'You have no request limit.' + auto;
    const left = Math.max(0, Number(allowance.remaining ?? Number(allowance.limit) - Number(allowance.used || 0)));
    return 'You can ask for ' + plural(left, 'more title', 'more titles') + ' (' + allowance.limit + ' in ' + plural(Number(allowance.days) || 0, 'day', 'days') + ', ' + (Number(allowance.used) || 0) + ' used).' + auto;
  }
  function renderAllowance() {
    const allowance = state.request.allowance, note = $('guestAllowance');
    note.textContent = allowanceText(allowance); note.hidden = !allowance;
    $('guestRequestForms').hidden = !allowance || allowance.enabled === false;
  }
  async function loadAllowance(attempt = 0) {
    const generation = state.generation, box = $('guestRequestState');
    if (!attempt && !state.request.loaded) loading(box);
    try {
      const data = await call('GET', '/api/v1/guest/requests');
      if (generation !== state.generation) return;
      state.request.loaded = true; state.request.allowance = data.allowance || { enabled: true, unlimited: true };
      showState(box, null); renderAllowance();
    } catch (error) {
      if (generation !== state.generation) return;
      showState(box, error, loadAllowance, generation, attempt);
    }
  }
  const OUTCOMES = {
    requested: ['Requested', 'pending'], joined: ['Requested (others asked for it too)', 'pending'], already: ['You asked for this before', 'approved'],
    available: ['Already in the library', 'completed'], declined: ['Declined before', 'declined'], 'over-limit': ['Over your limit, not requested', 'declined'],
    'queue-full': ['The request list is full, not requested', 'declined'], invalid: ['Not a usable title', 'declined'],
  };
  const badge = (text, tone) => el('span', { class: 'guestBadge', 'data-tone': tone, text });
  function renderOutcome(answer) {
    const titles = Array.isArray(answer.titles) ? answer.titles : [], counts = answer.counts && typeof answer.counts === 'object' ? answer.counts : {};
    const total = Object.values(counts).reduce((sum, value) => sum + (Number(value) || 0), 0);
    const asked = (Number(counts.requested) || 0) + (Number(counts.joined) || 0);
    const summary = plural(asked, 'title was requested', 'titles were requested') + (total > asked ? ', ' + (total - asked) + ' not (see below)' : '') + '.'
      + (Number(answer.auto_approved) > 0 ? ' ' + plural(Number(answer.auto_approved), 'request was', 'requests were') + ' approved at once.' : '');
    fill($('guestRequestResult'), el('div', { class: 'statusPanel' }, [el('h3', { text: 'Result' }), el('p', { text: summary }),
      el('ul', { class: 'guestList' }, titles.map(row => {
        const [label, tone] = OUTCOMES[row.result] || [String(row.result || 'Unknown'), 'pending'];
        return el('li', {}, [el('span', { class: 'guestItemText' }, [el('strong', { text: row.title || '' }), row.note ? el('small', { class: 'muted', text: 'Admin note: ' + row.note }) : null]), badge(label, tone)]);
      })),
      total > titles.length ? el('p', { class: 'muted', text: 'The first ' + titles.length + ' of ' + total + ' titles are listed.' }) : null,
      linkButton('See my requests', '#/mine')]));
    if (answer.limit && typeof answer.limit === 'object') {
      state.request.allowance = Object.assign({}, state.request.allowance, answer.limit, { enabled: true });
      renderAllowance();
    }
    state.mine.read = 0;
  }
  async function submitRequest(send, button) {
    if (state.request.busy) return;
    state.request.busy = true; button.disabled = true;
    fill($('guestRequestResult'), el('p', { class: 'muted', text: 'Sending…' }));
    try { renderOutcome(await send()); return true; }
    catch (error) {
      if (error.status === 401) { accessEnded(error); return false; }
      const text = error.status === 409 ? 'Requests are switched off on this server.' : error.status === 413 ? 'The file is larger than 16 MiB.' : error.message;
      fill($('guestRequestResult'), el('p', { class: 'notice', role: 'alert', text }));
      return false;
    } finally { state.request.busy = false; button.disabled = false; }
  }
  function wireRequest() {
    $('guestTitleForm').addEventListener('submit', async event => {
      event.preventDefault();
      const field = $('guestTitles'), titles = [...new Set(field.value.split(/\r?\n/).map(line => line.trim().slice(0, 300)).filter(Boolean))];
      if (!titles.length) { fill($('guestRequestResult'), el('p', { class: 'notice', role: 'alert', text: 'Type at least one title.' })); field.focus(); return; }
      if (titles.length > MAX_TITLES) { fill($('guestRequestResult'), el('p', { class: 'notice', role: 'alert', text: 'That is ' + titles.length + ' titles; send at most ' + MAX_TITLES + ' at a time, or send a backup file.' })); return; }
      if (await submitRequest(() => call('POST', '/api/v1/guest/requests', { titles }), $('guestTitlesSend'))) field.value = '';
    });
    $('guestBackupForm').addEventListener('submit', async event => {
      event.preventDefault();
      const input = $('guestBackupFile'), file = input.files && input.files[0];
      if (!file) { fill($('guestRequestResult'), el('p', { class: 'notice', role: 'alert', text: 'Choose a .tachibk or .proto.gz backup file first.' })); return; }
      if (file.size > MAX_BACKUP_BYTES) { fill($('guestRequestResult'), el('p', { class: 'notice', role: 'alert', text: 'The file is larger than 16 MiB.' })); return; }
      const upload = { body: file, headers: { 'Content-Type': 'application/octet-stream', 'X-Filename-Utf8': encodeURIComponent(String(file.name || 'backup.tachibk')) } };
      if (await submitRequest(() => call('POST', '/api/v1/guest/requests/mihon-backup', undefined, upload), $('guestBackupSend'))) input.value = '';
    });
  }

  // ---- my requests and reports ------------------------------------------------------------------------------------
  const STATUS = { pending: ['Waiting for an admin', 'pending'], approved: ['Approved, being added', 'approved'], completed: ['In the library', 'completed'], fixed: ['Fixed', 'completed'], declined: ['Declined', 'declined'] };
  const SECTION_TITLES = { requests: 'Requests', reports: 'Reports' };
  const finishedStatus = status => status === 'completed' || status === 'declined' || status === 'fixed';
  function mineItem(item) {
    const [label, tone] = STATUS[item.status] || [String(item.status || 'Unknown'), 'pending'];
    const entry = item.entry && typeof item.entry === 'object' ? item.entry : null;
    const entryId = Number(entry ? entry.id : item.entry_id) || 0;
    const report = item.type === 'report' || (!item.type && entry);
    const name = report ? (item.chapter && item.chapter.label ? item.chapter.label + ' of ' : '') + (entry && entry.title ? entry.title : 'an entry') : String(item.title || (entry && entry.title) || 'Untitled');
    const lines = [];
    lines.push((report ? 'Reported ' : 'Asked ') + (when(item.sent) || '') + (finishedStatus(item.status) && item.finished ? ' · finished ' + when(item.finished) : ''));
    if (report && item.note) lines.push('Your note: ' + item.note);
    if (!report && item.status === 'approved' && item.progress) lines.push(String(item.progress));
    if (Number(item.other_requesters) > 0) lines.push(plural(Number(item.other_requesters), 'other guest asked', 'other guests asked') + ' for it too.');
    const reply = report ? item.reply : (item.reply || item.note);
    if (reply && (report || item.status === 'declined')) lines.push('Admin: ' + reply);
    return el('li', { 'data-item': (item.type || (report ? 'report' : 'request')) + ':' + item.id }, [el('span', { class: 'guestItemText' }, [
      entryId > 0 && (report || item.status === 'completed') ? el('a', { href: '#/entry/' + entryId }, [el('strong', { text: name })]) : el('strong', { text: name }),
      ...lines.map(text => el('small', { class: 'muted', text }))]), badge(label, tone)]);
  }
  function renderMine() {
    const view = state.mine, parts = [];
    for (const name of ['requests', 'reports', ...Object.keys(view.sections).filter(key => key !== 'requests' && key !== 'reports')]) {
      const section = view.sections[name]; if (!section) continue;
      const items = section.items || [];
      const more = section.has_more && section.next_cursor && !section.local ? el('button', { type: 'button', text: 'Show more', 'data-more': name }) : null;
      if (more) more.addEventListener('click', () => loadMoreMine(name, more));
      parts.push(el('div', { class: 'statusPanel', 'data-section': name }, [el('h3', { text: (SECTION_TITLES[name] || name) + ' (' + items.length + (section.has_more ? '+' : '') + ')' }),
        items.length ? el('ul', { class: 'guestList' }, items.map(mineItem))
          : el('p', { class: 'muted', text: view.archived ? 'Nothing finished yet.' : name === 'requests' ? 'No open requests. Ask for a title under Request a title.' : 'No open reports. Mark a chapter or an entry as incorrect on its page.' }), more]));
    }
    const limits = view.limits;
    if (limits && Number(limits.reports_per_day) > 0) parts.push(el('p', { class: 'muted', text: 'Reports in the last 24 hours: ' + (Number(limits.reports_sent_today) || 0) + ' of ' + limits.reports_per_day + '.' }));
    parts.push(el('p', { class: 'muted', id: 'guestMineRead', text: 'Read ' + new Date(view.read).toLocaleTimeString() + '. Choose Refresh to read it again.' }));
    fill($('guestMineBody'), ...parts);
  }
  // Until the server's list has a "requests" section, the guest's own request list stands in for it.
  async function requestsSection(archived) {
    const data = await call('GET', '/api/v1/guest/requests');
    const items = (Array.isArray(data.requests) ? data.requests : []).filter(row => finishedStatus(row.status) === archived)
      .map(row => Object.assign({}, row, { type: 'request', sent: row.requested_at, finished: row.finished_at }));
    return { items, next_cursor: null, has_more: false, local: true };
  }
  async function loadMine(attempt = 0) {
    const view = state.mine, generation = state.generation, box = $('guestMineState'), archived = view.archived;
    if (!attempt) loading(box);
    try {
      const data = await call('GET', '/api/v1/guest/mine?' + query({ archived: archived ? 'true' : 'false' }));
      const sections = data.sections && typeof data.sections === 'object' ? Object.assign({}, data.sections) : {};
      if (!sections.requests) sections.requests = await requestsSection(archived);
      if (generation !== state.generation || archived !== view.archived) return;
      for (const section of Object.values(sections)) section.items = Array.isArray(section.items) ? section.items : [];
      view.sections = sections; view.limits = data.limits || null; view.read = Date.now();
      showState(box, null); renderMine();
    } catch (error) {
      if (generation !== state.generation) return;
      showState(box, error, loadMine, generation, attempt);
    }
  }
  async function loadMoreMine(name, button) {
    const view = state.mine, section = view.sections[name], generation = state.generation; if (!section || !section.next_cursor) return;
    button.disabled = true;
    try {
      const data = await call('GET', '/api/v1/guest/mine?' + query({ archived: view.archived ? 'true' : 'false', only: name, cursor: section.next_cursor }));
      if (generation !== state.generation) return;
      const next = data.sections && data.sections[name] ? data.sections[name] : { items: [] };
      section.items = section.items.concat(Array.isArray(next.items) ? next.items : []); section.next_cursor = next.next_cursor || null; section.has_more = !!next.has_more;
      renderMine();
    } catch (error) {
      if (error.status === 401 || error.status === 403) { accessEnded(error); return; }
      button.disabled = false; toast(error.message);
    }
  }
  function wireMine() {
    for (const button of document.querySelectorAll('[data-guest-mine]')) button.addEventListener('click', () => {
      state.mine.archived = button.getAttribute('data-guest-mine') === 'archive';
      for (const other of document.querySelectorAll('[data-guest-mine]')) { const on = other === button; other.classList.toggle('active', on); other.setAttribute('aria-pressed', String(on)); }
      state.generation++; fill($('guestMineBody')); loadMine();
    });
    $('guestMineRefresh').addEventListener('click', () => { state.generation++; loadMine(); });
  }

  // ---- this device ------------------------------------------------------------------------------------------------
  function renderDevice() {
    const me = state.me, name = me.user || 'guest', actions = [], note = $('guestDeviceNote');
    const signOut = label => {
      const button = el('button', { type: 'button', class: 'dangerAction', id: 'guestSignOut', text: label });
      button.addEventListener('click', async () => {
        button.disabled = true; note.textContent = '';
        try { await call('POST', '/api/v1/auth/logout'); location.href = '/login'; }
        catch (error) { button.disabled = false; note.textContent = 'Signing out did not work: ' + error.message; }
      });
      return button;
    };
    if (me.via === 'guest') {
      $('guestDeviceWho').textContent = 'This device is a guest (' + name + ').';
      $('guestDeviceText').textContent = 'It was added with an invite link. You can look at the catalogue, ask for titles and mark mistakes. It stays a guest while it is used; an admin can remove it at any time.';
      actions.push(linkButton('Sign in with an account', '/login', 'guestButton goodAction'), signOut('Forget this device'));
    } else if (me.via === 'external') {
      $('guestDeviceWho').textContent = 'Signed in through your sign-in portal as ' + name + ' (guest).';
      $('guestDeviceText').textContent = 'Your sign-in portal decides who you are here. Sign out at the portal to end it.';
    } else {
      $('guestDeviceWho').textContent = 'Signed in as ' + name + ' (guest account).';
      $('guestDeviceText').textContent = 'You can look at the catalogue, ask for titles and mark mistakes. Signing out ends this account on all its devices.';
      actions.push(signOut('Sign out'));
    }
    fill($('guestDeviceActions'), ...actions);
  }

  // ---- start ------------------------------------------------------------------------------------------------------
  function wireShell() {
    for (const button of document.querySelectorAll('[data-guest-route]')) button.addEventListener('click', () => go(button.getAttribute('data-guest-route')));
    $('riMenuToggle').addEventListener('click', () => setSidebar(!root.classList.contains('riSidebarOpen')));
    $('riSidebarScrim').addEventListener('click', () => setSidebar(false));
    document.addEventListener('keydown', event => { if (event.key === 'Escape' && root.classList.contains('riSidebarOpen')) { setSidebar(false); $('riMenuToggle').focus(); } });
    $('guestThemeToggle').addEventListener('click', () => {
      const mode = root.getAttribute('data-color-mode') === 'light' ? 'dark' : 'light';
      applyMode(mode); try { localStorage.setItem(COLOR_KEY, mode); } catch (_) {}
    });
    $('guestEntryRefresh').addEventListener('click', () => { if (state.entry.id) { state.generation++; openEntry(state.entry.id); } });
    addEventListener('hashchange', route);
    try { matchMedia('(max-width: 767px)').addEventListener('change', () => setSidebar(false)); } catch (_) {}
    setSidebar(false);
  }
  async function start() {
    wireShell(); wireCatalogue(); wireReport(); wireRequest(); wireMine();
    let me;
    try { me = await call('GET', '/api/v1/auth/me'); }
    catch (error) {
      if (error.status === 401 || error.status === 403) { accessEnded(Object.assign(error, { status: 401 })); return; }
      const retry = el('button', { type: 'button', text: 'Retry' });
      retry.addEventListener('click', () => location.reload());
      $('guestStartText').textContent = error.message; fill($('guestStartActions'), retry); return;
    }
    if (me.role !== 'guest') {
      // Somebody who is not a guest opened this file by its address: nothing else is asked of the server.
      blocked(me.role && me.role !== 'none' ? 'These are the pages for guests. You are signed in as ' + (me.user || 'an account') + ' (' + me.role + ').' : 'These are the pages for guests. Sign in first.',
        [linkButton(me.role && me.role !== 'none' ? 'Open AutoSourcarr' : 'Sign in', me.role && me.role !== 'none' ? '/' : '/login', 'guestButton goodAction')]);
      return;
    }
    state.me = me;
    const who = $('guestWho'); who.textContent = 'Guest · ' + (me.user || 'guest'); who.setAttribute('title', 'This device is a guest (' + (me.user || 'guest') + ')');
    route();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start); else start();
})();
