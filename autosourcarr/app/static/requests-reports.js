/* 0.6.2 (GST-3, GST-5): the admins' Requests and Reports pages (Activity → Requests, Activity → Reports).
 *
 * Requests: what guests asked for. Waiting ones are approved (they go to the normal backup import as one run in the
 * admin's name) or declined with a note the guest reads; a decline can be taken back. Reports: what guests marked as
 * incorrect. An open one is confirmed with the fix the admin chooses (reject one source copy of the chapter, or split
 * source records off the entry: the two existing operations, each writing its own decision-log entry) or dismissed
 * with a reply. Nothing here changes the library by itself.
 *
 * Titles from a guest's file, names, notes and replies are guest text: every one is set as text, never as markup.
 * Requests go through api() from app.js. The lists follow the live topics "requests" and "reports"; nothing polls.
 */
(() => {
  'use strict';
  const $ = id => document.getElementById(id);
  const NOTE_LENGTH = 500, PAGE = 50;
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
  const when = seconds => Number(seconds) > 0 ? new Date(Number(seconds) * 1000).toLocaleString() : '';
  const plural = (count, one, many) => count + ' ' + (count === 1 ? one : many);
  const send = (path, body) => api(path, { method: 'POST', body: JSON.stringify(body), noMutationRefresh: true, suppressClientError: true, timeoutMs: 60000 });
  const read = path => api(path, { timeoutMs: 15000, noMutationRefresh: true, suppressClientError: true, cache: 'no-store' });
  const count = (name, value) => globalThis.AutoSourcarrReimagined?.navCount?.(name, value);
  const visible = id => !!$(id)?.classList?.contains('active');
  function button(label, handler, cls = '') {
    const node = el('button', { type: 'button', class: cls || null, text: label });
    node.addEventListener('click', async event => {
      node.disabled = true;
      try { await handler(node, event); } catch (error) { toast(error.message); } finally { node.disabled = false; }
    });
    return node;
  }
  function chips(label, choices, current, choose) {
    return el('div', { class: 'scopeChips', role: 'group', 'aria-label': label }, choices.map(([value, text]) => {
      const node = el('button', { type: 'button', class: value === current ? 'active' : null, 'aria-pressed': String(value === current), 'data-view': value, text });
      node.addEventListener('click', () => choose(value));
      return node;
    }));
  }
  const badge = (text, tone) => el('span', { class: 'guestBadge', 'data-tone': tone, text });
  function openEntry(id) {
    // The admin's own entry page (Match matrix), as Mixed entries opens it: with the click itself, which is what lets an entry open.
    return button('Open entry', async (_, event) => { await switchTab('matrix'); await window.openInlineEntry?.('matrix', Number(id), event); });
  }
  function noteField(id, label, placeholder) {
    const field = el('textarea', { id, rows: '2', maxlength: String(NOTE_LENGTH), placeholder, 'aria-label': label });
    return field;
  }

  // ---- Requests -----------------------------------------------------------------------------------------------------
  const requests = { view: 'pending', rows: [], counts: {}, rules: null, offset: 0, hasMore: false, error: '', notice: '', declining: null, generation: 0, loaded: false };
  const REQUEST_VIEWS = [['pending', 'Waiting'], ['approved', 'Approved'], ['completed', 'Finished'], ['declined', 'Declined']];
  const REQUEST_STATUS = { pending: ['Waiting', 'pending'], approved: ['Approved', 'approved'], completed: ['In the library', 'completed'], declined: ['Declined', 'declined'] };

  async function loadRequests({ more = false } = {}) {
    if (!$('requestsBody')) return;
    const state = requests, generation = ++state.generation, view = state.view;
    try {
      // The open list also carries the counts and the rules in force (import_ready: whether approving can work).
      const open = await read('/api/v1/requests');
      let rows, hasMore = false, offset = 0;
      if (view === 'pending' || view === 'approved') rows = (open.requests || []).filter(row => row.status === view);
      else {
        offset = more ? state.offset + PAGE : 0;
        const page = await send('/api/v1/requests/list', { status: view, limit: PAGE, offset });
        rows = more ? state.rows.concat(page.requests || []) : page.requests || []; hasMore = !!page.has_more;
      }
      if (generation !== state.generation) return;
      Object.assign(state, { rows, hasMore, offset, counts: open.counts || {}, rules: open.rules || null, error: '', loaded: true });
      count('requests', state.counts.pending);
    } catch (error) {
      if (generation !== state.generation) return;
      state.error = 'Unable to load the requests: ' + error.message;
    }
    renderRequests();
  }
  async function decide(path, body, done) {
    const state = requests;
    try {
      const answer = await send(path, body);
      state.notice = done(answer); state.declining = null;
    } catch (error) {
      // 503: the import cannot start (no main library connected), so nothing was approved. 409: somebody decided already.
      state.notice = error.status_code === 503 ? 'Nothing was approved: ' + error.message : error.status_code === 409 ? error.message : 'That did not work: ' + error.message;
    }
    await loadRequests();
  }
  const approve = ids => decide('/api/v1/requests/approve', { ids }, answer => plural(Number(answer.approved) || 0, 'request was', 'requests were') + ' approved and handed to the import'
    + ((answer.not_pending || []).length ? '; ' + answer.not_pending.length + ' were decided by somebody else meanwhile' : '') + '. Titles the import does not accept by itself wait under Library → Import.');
  function requestCard(row) {
    const state = requests, ready = state.rules?.import_ready !== false;
    const [label, tone] = REQUEST_STATUS[row.status] || [String(row.status), 'pending'];
    const who = (row.requesters || []).map(person => (person.name || person.identity || 'guest') + (when(person.requested_at) ? ' (' + when(person.requested_at) + ')' : '')).join(', ');
    const facts = [row.author ? 'By ' + row.author : '', row.source_name ? 'In the guest\'s backup from ' + row.source_name : '', row.auto_approved ? 'Approved automatically' : ''].filter(Boolean).join(' · ');
    const actions = [];
    if (row.status === 'pending') {
      const go = button('Approve', () => approve([row.id]), 'goodAction');
      if (!ready) { go.disabled = true; go.setAttribute('title', 'No main library is connected, so the import cannot start.'); go.setAttribute('data-unavailable', 'true'); }
      actions.push(go);
    }
    if (row.status === 'pending' || row.status === 'approved') actions.push(button('Decline…', () => { state.declining = row.id; renderRequests(); $('requestDeclineNote')?.focus(); }, 'dangerAction'));
    if (row.status === 'declined') actions.push(button('Reopen', () => decide('/api/v1/requests/reopen', { ids: [row.id] },
      answer => Number(answer.reopened) > 0 ? 'The request is waiting again.' : 'Not reopened: the same title has an open request meanwhile.')));
    if (row.status === 'completed' && Number(row.entry_id) > 0) actions.push(openEntry(row.entry_id));
    if (row.status === 'approved' && row.import_id) actions.push(el('a', { class: 'guestButton', href: '#/imports', text: 'Open Import' }));
    const decline = state.declining === row.id ? el('div', { class: 'guestDecision' }, [
      el('label', { for: 'requestDeclineNote', text: 'Reason the guest reads (optional)' }), noteField('requestDeclineNote', 'Reason the guest reads', 'For example: not available in English'),
      el('div', { class: 'toolbar wrap' }, [
        button('Decline request', () => decide('/api/v1/requests/decline', { ids: [row.id], note: ($('requestDeclineNote')?.value || '').trim().slice(0, NOTE_LENGTH) },
          answer => Number(answer.declined) > 0 ? 'Declined. The same guests are not queued for this title again.' : 'Not declined: the request was finished or decided meanwhile.'), 'dangerAction'),
        button('Keep it', () => { state.declining = null; renderRequests(); })])]) : null;
    return el('li', { class: 'guestAdminCard', 'data-request': row.id }, [
      el('div', { class: 'guestAdminHead' }, [el('strong', { text: row.title || 'Untitled' }), badge(label, tone)]),
      facts ? el('p', { class: 'muted', text: facts }) : null,
      // plainText (app.js): a provider summary's Markdown is shown as plain text.
      row.description ? el('p', { class: 'guestClamp', text: typeof plainText === 'function' ? plainText(row.description) : String(row.description) }) : null,
      el('p', { text: 'Asked by: ' + (who || 'nobody listed') }),
      row.status === 'approved' && row.progress ? el('p', { class: 'muted', text: 'Import: ' + row.progress }) : null,
      row.status === 'declined' ? el('p', { class: 'muted', text: 'Declined' + (row.decided_by ? ' by ' + row.decided_by : '') + (when(row.decided_at) ? ' on ' + when(row.decided_at) : '') + (row.note ? '. Note: ' + row.note : '') }) : null,
      row.status === 'completed' && when(row.completed_at) ? el('p', { class: 'muted', text: 'In the library since ' + when(row.completed_at) }) : null,
      actions.length ? el('div', { class: 'toolbar wrap' }, actions) : null, decline]);
  }
  function renderRequests() {
    const state = requests, box = $('requestsBody'); if (!box) return;
    const parts = [chips('Which requests', REQUEST_VIEWS.map(([value, text]) => [value, text + ' (' + (Number(state.counts[value]) || 0) + ')']), state.view, value => {
      Object.assign(state, { view: value, rows: [], offset: 0, declining: null, notice: '' }); renderRequests(); return loadRequests();
    })];
    if (state.rules && state.rules.import_ready === false) parts.push(el('p', { class: 'notice', 'data-testid': 'requests-import-unavailable',
      text: 'Approving is not available: no main library is connected (MAIN_SUWAYOMI_URL, or a Suwayomi connection under Settings → Connections), so the import cannot start. You can still decline.' }));
    if (state.rules && state.rules.enabled === false) parts.push(el('p', { class: 'muted', text: 'Guests cannot send new requests at the moment (GUEST_REQUESTS is off).' }));
    if (state.notice) parts.push(el('p', { class: 'notice', role: 'status', 'data-testid': 'requests-notice', text: state.notice }));
    if (state.error) parts.push(el('p', { class: 'notice', role: 'alert', text: state.error }));
    if (!state.loaded && !state.error) parts.push(el('p', { class: 'muted', text: 'Loading…' }));
    else if (!state.rows.length && !state.error) parts.push(el('p', { class: 'emptyTaskState', text: { pending: 'No request is waiting.', approved: 'No approved request is still being added.', completed: 'No finished requests yet.', declined: 'No declined requests.' }[state.view] }));
    else {
      const ready = state.rules?.import_ready !== false;
      if (state.view === 'pending' && state.rows.length > 1 && ready) parts.push(el('div', { class: 'toolbar wrap' }, [button('Approve all ' + state.rows.length + ' shown', async () => {
        if (!window.confirm('Approve these ' + state.rows.length + ' requests? They go to the import as one run in your name.')) return;
        await approve(state.rows.map(row => row.id));
      }, 'goodAction')]));
      parts.push(el('ul', { class: 'guestAdminList' }, state.rows.map(requestCard)));
      if (state.hasMore) parts.push(button('Show more', () => loadRequests({ more: true })));
    }
    if (state.rules) {
      const rules = state.rules;
      parts.push(el('p', { class: 'muted', text: 'Rules in force: ' + (Number(rules.limit) > 0 ? rules.limit + ' titles in ' + plural(Number(rules.days) || 0, 'day', 'days') + ' per guest' : 'no limit per guest')
        + ((rules.auto_approve || []).length ? '; no approval needed for ' + rules.auto_approve.join(', ') : '') + '. Change them under Settings → Application settings → Security.' }));
    }
    fill(box, ...parts);
  }

  // ---- Reports ------------------------------------------------------------------------------------------------------
  const reports = { view: 'open', items: [], open: 0, archived: 0, cursor: null, hasMore: false, error: '', notice: '', detail: null, detailError: '', generation: 0, loaded: false };
  const OUTCOME = { fixed: 'Fixed', 'already-fixed': 'Fixed another way', declined: 'Dismissed: nothing wrong' };

  async function loadReports({ more = false } = {}) {
    if (!$('reportsBody')) return;
    const state = reports, generation = ++state.generation;
    try {
      const page = await read('/api/v1/reports?state=' + (state.view === 'archive' ? 'archive' : 'open') + '&limit=' + PAGE + (more && state.cursor ? '&cursor=' + encodeURIComponent(state.cursor) : ''));
      if (generation !== state.generation) return;
      Object.assign(state, { items: more ? state.items.concat(page.items || []) : page.items || [], cursor: page.next_cursor || null, hasMore: !!page.has_more,
        open: Number(page.open) || 0, archived: Number(page.archived) || 0, error: '', loaded: true });
      if (state.detail && !state.items.some(item => item.id === state.detail.id)) state.detail = null;
      count('reports', state.open);
    } catch (error) {
      if (generation !== state.generation) return;
      state.error = 'Unable to load the reports: ' + error.message;
    }
    renderReports();
  }
  async function review(id) {
    const state = reports;
    state.detail = { id, loading: true }; state.detailError = ''; renderReports();
    try { const detail = await read('/api/v1/reports/' + encodeURIComponent(id)); if (state.detail?.id === id) state.detail = detail; }
    catch (error) { if (state.detail?.id === id) { state.detail = { id }; state.detailError = 'Unable to load this report: ' + error.message; } }
    renderReports();
    $('reportReply')?.focus();
  }
  async function finish(id, path, body, done) {
    const state = reports, reply = ($('reportReply')?.value || '').trim().slice(0, NOTE_LENGTH);
    if (reply) body.reply = reply;
    try { await send('/api/v1/reports/' + encodeURIComponent(id) + path, body); state.notice = done; state.detail = null; }
    catch (error) { state.detailError = error.status_code === 409 ? 'Not done: ' + error.message : 'That did not work: ' + error.message; renderReports(); return; }
    await loadReports();
  }
  function reviewPanel(item, detail) {
    const state = reports;
    if (detail.loading) return el('div', { class: 'guestDecision' }, [el('p', { class: 'muted', text: 'Loading the report…' })]);
    const parts = [];
    const sent = detail.reports || [];
    if (sent.length) parts.push(el('ul', { class: 'guestList' }, sent.map(person => el('li', {}, [el('span', { class: 'guestItemText' }, [
      el('strong', { text: person.name || person.identity || 'guest' }), el('small', { class: 'muted', text: [person.identity, when(person.sent)].filter(Boolean).join(' · ') }),
      person.note ? el('span', { class: 'guestNote', text: person.note }) : el('small', { class: 'muted', text: 'No note.' })])]))));
    const gone = detail.target === 'gone' || item.target === 'gone';
    const candidates = (detail.candidates || []).filter(candidate => !candidate.rejected), records = detail.records || [];
    let fix = null;
    if (!gone && (candidates.length || records.length > 1)) {
      const choices = [];
      if (candidates.length) choices.push(['reject-chapter-source', 'Reject one source copy of the chapter']);
      if (records.length > 1) choices.push(['split-entry', 'Split source records off into a new entry']);
      const kind = el('select', { id: 'reportFix', 'aria-label': 'Which fix' }, choices.map(([value, text]) => el('option', { value, text })));
      const copy = candidates.length ? el('select', { id: 'reportCandidate', 'aria-label': 'Source copy to reject' }, candidates.map(candidate => el('option', { value: candidate.id,
        text: [candidate.source_name, candidate.name, candidate.scanlator, candidate.served ? 'served now' : '', candidate.active ? '' : 'not active'].filter(Boolean).join(' · ') }))) : null;
      const boxes = [];
      const split = records.length > 1 ? el('fieldset', { id: 'reportRecords', class: 'guestRecords' }, [el('legend', { text: 'Source records to split off' }),
        ...records.map((record, index) => el('label', {}, [boxes[index] = el('input', { type: 'checkbox', 'data-record': index }),
          el('span', { text: [record.source_name, record.title, record.locked ? 'locked match' : ''].filter(Boolean).join(' · ') })]))]) : null;
      const sync = () => { if (copy) copy.hidden = kind.value !== 'reject-chapter-source'; if (split) split.hidden = kind.value !== 'split-entry'; };
      kind.value = choices[0][0]; kind.addEventListener('change', sync); sync();
      fix = el('div', { class: 'guestFix' }, [el('label', { for: 'reportFix', text: 'Fix to make' }), kind, copy, split,
        button('Confirm and make this fix', async () => {
          let body, question;
          if (kind.value === 'reject-chapter-source') {
            const candidate = candidates.find(row => String(row.id) === String(copy.value)); if (!candidate) throw new Error('Choose the source copy to reject.');
            body = { fix: 'reject-chapter-source', candidate_id: candidate.id }; question = 'Reject the copy from ' + (candidate.source_name || 'this source') + ' for this chapter?';
          } else {
            const chosen = records.filter((_, index) => boxes[index]?.checked);
            if (!chosen.length) throw new Error('Tick the source records to split off.');
            if (chosen.length === records.length) throw new Error('At least one source record must stay with the entry.');
            body = { fix: 'split-entry', records: chosen.map(record => ({ source_id: record.source_id, source_manga_id: record.source_manga_id })) };
            question = 'Split ' + plural(chosen.length, 'source record', 'source records') + ' off into a new entry?';
          }
          if (!window.confirm(question + ' The change is made in your name and written to the decision log.')) return;
          await finish(item.id, '/confirm', body, 'Fixed. The report moved to the archive.');
        }, 'goodAction')]);
    }
    else if (!gone && !state.detailError) parts.push(el('p', { class: 'muted', text: 'There is nothing to reject or split here (one source record, no other copy of the chapter). Fix it on the entry page, then dismiss the report as fixed another way.' }));
    if (gone) parts.push(el('p', { class: 'notice', text: 'The ' + (item.kind === 'chapter' ? 'chapter' : 'entry') + ' no longer exists. The report can only be dismissed.' }));
    if (state.detailError) parts.push(el('p', { class: 'notice', role: 'alert', text: state.detailError }));
    parts.push(el('label', { for: 'reportReply', text: 'Reply the guests read (optional)' }), noteField('reportReply', 'Reply the guests read', 'For example: fixed, thank you'));
    if (fix) parts.push(fix);
    parts.push(el('div', { class: 'toolbar wrap' }, [
      button('Dismiss: nothing is wrong', () => finish(item.id, '/dismiss', { outcome: 'declined' }, 'Dismissed. Nothing in the library was changed.')),
      button('Dismiss: fixed another way', () => finish(item.id, '/dismiss', { outcome: 'fixed' }, 'Closed as fixed. Nothing in the library was changed by this.')),
      button('Close', () => { state.detail = null; state.detailError = ''; renderReports(); })]));
    return el('div', { class: 'guestDecision', 'data-testid': 'report-review' }, parts);
  }
  function reportCard(item) {
    const state = reports, open = item.status === 'pending';
    const names = (item.reporter_names || []).join(', '), more = Number(item.reporters) - (item.reporter_names || []).length;
    const entryId = Number(item.entry?.id) || 0, reviewing = state.detail?.id === item.id;
    const finished = item.finished || null;
    const actions = [];
    if (entryId > 0 && item.target !== 'gone') actions.push(openEntry(entryId));
    if (open && !reviewing) actions.push(button('Review', () => review(item.id), 'goodAction'));
    return el('li', { class: 'guestAdminCard', 'data-report': item.id }, [
      el('div', { class: 'guestAdminHead' }, [
        el('strong', { text: (item.kind === 'chapter' ? (item.chapter?.label || 'A chapter') + ' of ' : 'Entry: ') + (item.entry?.title || 'an entry') }),
        badge(open ? 'Open' : OUTCOME[finished?.outcome] || (item.status === 'fixed' ? 'Fixed' : 'Dismissed'), open ? 'pending' : item.status === 'fixed' ? 'completed' : 'declined')]),
      el('p', { text: plural(Number(item.reporters) || 0, 'guest', 'guests') + ' reported it' + (names ? ': ' + names + (more > 0 ? ' and ' + more + ' more' : '') : '') + (when(item.created) ? ' · first on ' + when(item.created) : '') }),
      item.target === 'gone' ? el('p', { class: 'muted', text: 'Its ' + (item.kind === 'chapter' ? 'chapter' : 'entry') + ' no longer exists.' }) : null,
      Number(item.declined_before) > 0 ? el('p', { class: 'muted', text: 'Reported before and dismissed ' + plural(Number(item.declined_before), 'time', 'times') + '.' }) : null,
      finished ? el('p', { class: 'muted', text: 'Closed' + (finished.by ? ' by ' + finished.by : '') + (when(finished.at) ? ' on ' + when(finished.at) : '') + (finished.reply ? '. Reply: ' + finished.reply : '') }) : null,
      actions.length ? el('div', { class: 'toolbar wrap' }, actions) : null,
      reviewing ? reviewPanel(item, state.detail) : null]);
  }
  function renderReports() {
    const state = reports, box = $('reportsBody'); if (!box) return;
    const parts = [chips('Which reports', [['open', 'Open (' + state.open + ')'], ['archive', 'Archive (' + state.archived + ')']], state.view, value => {
      Object.assign(state, { view: value, items: [], cursor: null, detail: null, detailError: '', notice: '' }); renderReports(); return loadReports();
    })];
    if (state.notice) parts.push(el('p', { class: 'notice', role: 'status', 'data-testid': 'reports-notice', text: state.notice }));
    if (state.error) parts.push(el('p', { class: 'notice', role: 'alert', text: state.error }));
    if (!state.loaded && !state.error) parts.push(el('p', { class: 'muted', text: 'Loading…' }));
    else if (!state.items.length && !state.error) parts.push(el('p', { class: 'emptyTaskState', text: state.view === 'open' ? 'No open reports.' : 'No finished reports in the last 180 days.' }));
    else {
      parts.push(el('ul', { class: 'guestAdminList' }, state.items.map(reportCard)));
      if (state.hasMore) parts.push(button('Show more', () => loadReports({ more: true })));
    }
    fill(box, ...parts);
  }

  // ---- wiring -------------------------------------------------------------------------------------------------------
  // The sidebar counts: read once when the app opens, then only when the server says something changed.
  async function loadCounts() {
    try { count('requests', (await send('/api/v1/requests/list', { status: 'pending', limit: 1, offset: 0 })).counts?.pending); } catch (_) { /* no count is shown */ }
    try { count('reports', (await read('/api/v1/reports?state=open&limit=1')).open); } catch (_) { /* no count is shown */ }
  }
  $('requestsRefresh')?.addEventListener('click', () => { requests.notice = ''; loadRequests(); });
  $('reportsRefresh')?.addEventListener('click', () => { reports.notice = ''; loadReports(); });
  const live = globalThis.AutoSourcarrLive;
  live?.subscribe({ name: 'guest-requests', topics: ['requests'], delayMs: 500, when: () => visible('requests'), busy: () => requests.declining !== null || live.userEditing($('requestsBody')), refresh: () => loadRequests() });
  live?.subscribe({ name: 'guest-reports', topics: ['reports'], delayMs: 500, when: () => visible('reports'), busy: () => reports.detail !== null || live.userEditing($('reportsBody')), refresh: () => loadReports() });
  live?.subscribe({ name: 'guest-counts', topics: ['requests', 'reports'], delayMs: 2000, when: () => !visible('requests') && !visible('reports'), refresh: () => loadCounts() });
  window.loadGuestRequestsPage = () => loadRequests();
  window.loadGuestReportsPage = () => loadReports();
  window.loadGuestAdminCounts = loadCounts;
  loadCounts();
})();
