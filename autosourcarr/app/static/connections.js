/* Settings > Connections (0.5.0 phase 7, CON-1; 0.6.0: cards and dialogs in the style of Sonarr's Settings > Connect).
   One place to add, test and switch every external service. Uses api('/api/v1/connections…') from app.js.
   Secret values never come back from the server: a saved secret shows as a "saved" placeholder and is kept
   unless a new value is typed. Every text from the server is escaped before it reaches innerHTML.
   The first part is plain logic without the page (also loaded by autosourcarr/tests/ui_v060_connections.js). */
const AutoSourcarrConnections = (() => {
  const groups = [
    { key: 'metadata', label: 'Metadata providers' }, { key: 'solvers', label: 'Solvers' }, { key: 'suwayomi', label: 'Your Suwayomi' },
    { key: 'translation', label: 'Translation' }, { key: 'security', label: 'Security checks' }, { key: 'notifications', label: 'Notifications' },
    { key: 'other', label: 'Other services' },
  ];
  const known = {
    anilist: 'metadata', mangadex: 'metadata', mangaupdates: 'metadata', myanimelist: 'metadata', kitsu: 'metadata', mangabaka: 'metadata', bangumi: 'metadata', komf: 'metadata',
    flaresolverr: 'solvers', byparr: 'solvers', suwayomi: 'suwayomi', libretranslate: 'translation', malwarebazaar: 'security',
    discord: 'notifications', webhook: 'notifications', email: 'notifications',
  };
  /* The server sends no group; a type this file does not know yet is placed by its name and purpose, else under "Other services". */
  function groupOf(type) {
    const name = String(type?.type || '').toLowerCase();
    if (Object.hasOwn(known, name)) return known[name];
    const words = name + ' ' + String(type?.label || '').toLowerCase() + ' ' + String(type?.purpose || '').toLowerCase();
    if (/^notifications:|notification/.test(String(type?.purpose || '').toLowerCase())) return 'notifications';
    if (/translat/.test(words)) return 'translation';
    if (/malware|virus|security check/.test(words)) return 'security';
    if (/solver|cloudflare|captcha|challenge/.test(words)) return 'solvers';
    if (/suwayomi/.test(words)) return 'suwayomi';
    if (/metadata|identify (catalogue entries|series)/.test(words)) return 'metadata';
    return 'other';
  }
  const groupLabel = key => (groups.find(group => group.key === key) || groups[groups.length - 1]).label;
  /* A metadata provider that needs no values is a plain on/off card; everything else gets a dialog built from its fields. */
  const isSimple = type => !!type && groupOf(type) === 'metadata' && !(type.fields || []).length;
  const fromSettings = connection => connection?.source === 'settings';

  function providers(data) {
    const connections = data?.connections || [];
    return (data?.types || []).filter(isSimple).map(type => {
      const connection = connections.find(item => item.type === type.type) || null;
      return { type, connection, enabled: !!connection?.enabled, lastTest: connection?.last_test || null };
    });
  }
  /* Saved connections shown as cards: everything that is not one of the on/off providers above (unknown types included). */
  function cards(data) {
    const types = data?.types || [];
    return (data?.connections || []).filter(item => !isSimple(types.find(type => type.type === item.type)))
      .map(connection => ({ connection, type: types.find(type => type.type === connection.type) || null }));
  }
  /* The "Add connection" chooser: types by group; a type that allows one connection and already has one is offered as Edit. */
  function chooser(data) {
    const connections = data?.connections || [];
    return groups.map(group => ({
      ...group,
      items: (data?.types || []).filter(type => !isSimple(type) && groupOf(type) === group.key).map(type => {
        const existing = type.multiple ? null : connections.find(item => item.type === type.type && !fromSettings(item)) || null;
        return { type, action: existing ? 'edit' : 'add', id: existing ? existing.id : null };
      }),
    })).filter(group => group.items.length);
  }
  /* The sidebar and tab badge: enabled connections whose last test failed. */
  const warningCount = data => (data?.connections || []).filter(item => item.enabled && item.last_test && item.last_test.ok === false).length;

  function latencyText(details) {
    const value = Number(details?.latency_ms);
    if (!Number.isFinite(value) || value < 0) return '';
    return value >= 1000 ? (value / 1000).toFixed(1) + ' s' : Math.round(value) + ' ms';
  }
  /* What a test answered: verdict with the time it took, the server's message, and the other details as label/value rows. */
  function testSummary(result) {
    const latency = latencyText(result?.details);
    const rows = Object.entries(result?.details && typeof result.details === 'object' ? result.details : {}).filter(([key]) => key !== 'latency_ms')
      .map(([key, value]) => [key.replace(/_/g, ' '), typeof value === 'string' ? value : JSON.stringify(value)]);
    return { ok: !!result?.ok, verdict: (result?.ok ? 'Passed' : 'Failed') + (latency ? ' in ' + latency : ''), message: String(result?.message ?? ''), rows };
  }
  /* Empty inputs are left out on add (field defaults apply); on a change an empty secret keeps the saved one ({set:true})
     and an emptied plain field is cleared (null). inputs: [{key, kind, value}]. */
  function collect(inputs, editing) {
    const values = {};
    for (const { key, kind, value } of inputs) {
      const raw = kind === 'secret' ? String(value ?? '') : String(value ?? '').trim();
      if (kind === 'secret') { if (raw) values[key] = raw; else if (editing) values[key] = { set: true }; continue; }
      if (!raw) { if (editing) values[key] = null; continue; }
      values[key] = kind === 'boolean' ? raw === 'true' : raw;
    }
    return values;
  }
  /* Required fields still empty; a saved secret counts as filled. */
  function missing(type, inputs, saved) {
    return (type?.fields || []).filter(field => {
      if (!field.required) return false;
      const input = inputs.find(item => item.key === field.key);
      if (String(input?.value ?? '').trim()) return false;
      return !(field.kind === 'secret' && saved?.[field.key] && typeof saved[field.key] === 'object' && saved[field.key].set);
    }).map(field => field.label);
  }
  return { groups, groupOf, groupLabel, isSimple, providers, cards, chooser, warningCount, latencyText, testSummary, collect, missing };
})();
if (typeof module === 'object' && module.exports) module.exports = AutoSourcarrConnections;

if (typeof document !== 'undefined') (() => {
  const logic = AutoSourcarrConnections;
  const $ = id => document.getElementById(id);
  const text = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const icon = name => `<svg class="riIcon" aria-hidden="true"><use href="#ri-${name}"/></svg>`;
  const when = iso => iso ? new Date(iso).toLocaleString() : 'never';
  const request = (path, options = {}) => api('/api/v1/connections' + path, { timeoutMs: 25000, noMutationRefresh: true, cache: 'no-store', ...options });
  const send = (path, method, body) => request(path, { method, body: JSON.stringify(body) });
  /* editing: id of the saved connection in the dialog; adding: type name of a new one; returnTo: what gets focus when a dialog closes. */
  const state = { data: null, editing: null, adding: null, loading: null, notice: '', returnTo: null, results: new Map() };
  const importNote = 'Create entries adds the stored library to the catalogue through the import pipeline; Imports shows the progress and any rows that need review.';

  /* Phase 9: after a plan is stored, "Create entries" runs it through the import pipeline (POST /api/v1/imports/suwayomi-plan). */
  function offerCreateEntries(output, plan) {
    if (plan && plan.status === 'imported') return;
    const button = document.createElement('button');
    button.type = 'button'; button.textContent = 'Create entries';
    const note = document.createElement('div'); note.className = 'muted';
    button.onclick = async () => {
      button.disabled = true; note.textContent = 'Queueing…';
      try {
        const queued = await api('/api/v1/imports/suwayomi-plan', { method: 'POST', body: '{}', timeoutMs: 25000 });
        note.textContent = `Creating entries as import ${queued.import_id || ''}${queued.task_id ? ` (task ${queued.task_id})` : ''}; see Imports.`;
      } catch (error) {
        note.textContent = 'Create entries failed: ' + error.message + (/not found|404/i.test(error.message) ? ' The library read may still be running; try again when its task finished.' : '');
        button.disabled = false;
      }
    };
    output.append(document.createElement('br'), button, note);
  }

  /* CON-5: a change answers with an exact notice of what happens next (source host restart, feed reconnect, rollback note). */
  function noticeFrom(answer) {
    state.notice = answer && typeof answer.notice === 'string' ? answer.notice : '';
    if (state.notice) toast(state.notice);
  }

  function planSummary(data) {
    const plan = data && data.plan;
    if (!plan) return 'Not imported yet.';
    const counts = plan.counts || {};
    return `Imported ${Number(counts.total) || 0} manga from ${Number(counts.sources) || 0} sources on ${when(plan.saved_at)} (${plan.status || 'stored'}).`;
  }

  const typeOf = name => (state.data?.types || []).find(type => type.type === name);
  const connectionOf = id => (state.data?.connections || []).find(item => item.id === id);
  const find = (root, attribute, value) => [...root.querySelectorAll('[' + attribute + ']')].find(node => node.getAttribute(attribute) === value);

  function resultHtml(result) {
    const summary = logic.testSummary(result);
    const rows = summary.rows.map(([key, value]) => `<li><b>${text(key)}</b>: ${text(value)}</li>`).join('');
    return `<b>${text(summary.verdict)}</b>${summary.message ? ': ' + text(summary.message) : ''}${rows ? `<ul class="connectionDetails">${rows}</ul>` : ''}`;
  }
  function showResult(target, result) {
    target.hidden = false; target.classList.toggle('connectionFailed', !result.ok);
    target.innerHTML = resultHtml(result);
  }

  /* Count of enabled connections whose last test failed, on the Connections entry of the sidebar (and its Settings group while closed). */
  function updateBadge() {
    globalThis.AutoSourcarrReimagined?.navCount?.('connections', logic.warningCount(state.data));
  }

  function lastTestHtml(last) {
    if (!last) return '<span class="muted">Not tested yet</span>';
    return `<span class="${last.ok ? 'connectionPassed' : 'connectionFailed'}">${last.ok ? 'Passed' : 'Failed'}</span> <span class="muted">${text(when(last.at))}</span>` +
      (last.message ? `<small class="muted">${text(last.message)}</small>` : '');
  }
  const failed = item => !!item && item.enabled && item.last_test && item.last_test.ok === false;
  const warnMark = item => failed(item) ? `<span class="connectionWarn" title="The last test failed">${icon('alert')}<span class="srOnly">The last test failed</span></span>` : '';
  const switchHtml = (attribute, value, label, on, disabled) =>
    `<label class="connectionSwitch"><input type="checkbox" role="switch" ${attribute}="${text(value)}" aria-label="Use ${text(label)}"${on ? ' checked' : ''}${disabled ? ' disabled' : ''}/><span>${on ? 'On' : 'Off'}</span></label>`;
  /* A test or import answer stays on its card across the redraw that follows it. */
  const keptResult = key => `<div class="notice connectionResult" data-result="${text(key)}" role="status"${state.results.has(key) ? '' : ' hidden'}>${state.results.get(key) || ''}</div>`;

  function cardHtml({ connection: item, type }) {
    const settings = item.source === 'settings';
    const actions = `<button type="button" data-test="${text(item.id)}"${item.type_known ? '' : ' disabled'}>Test</button>` +
      (item.type === 'suwayomi' && item.type_known ? `<button type="button" data-import="${text(item.id)}">Import library</button>` : '') +
      (item.editable ? `<button type="button" data-edit="${text(item.id)}" aria-label="Edit ${text(item.label)}">Edit</button>` : '');
    return `<article class="connectionCard${failed(item) ? ' connectionCardWarn' : ''}${item.enabled ? '' : ' connectionCardOff'}" data-connection="${text(item.id)}" data-testid="connection-card">` +
      `<div class="connectionCardHead"><h4>${text(item.label)}</h4>${warnMark(item)}${switchHtml('data-enable', item.id, item.label, item.enabled, !item.editable)}</div>` +
      `<p class="connectionCardType">${text(type?.label || item.type)} · ${text(logic.groupLabel(logic.groupOf(type || item)))}` +
      `${item.type_known ? '' : ' <small class="muted">(not available in this version)</small>'}</p>` +
      (settings ? '<p class="muted connectionCardNote">From Settings; change it under Settings → Application settings.</p>' : '') +
      (item.source === 'default' ? '<p class="muted connectionCardNote">On by default. Switch it off here if you do not want it asked.</p>' : '') +
      `<p class="connectionCardTest">Last test: ${lastTestHtml(item.last_test)}</p>` +
      `<div class="connectionCardActions">${actions}</div>${keptResult(item.id)}</article>`;
  }
  function providerHtml({ type, connection, enabled }) {
    const key = connection ? connection.id : 'type:' + type.type;
    /* MangaBaka's terms ask for a visible credit wherever its data is used. */
    const credit = type.type === 'mangabaka' ? '<p class="connectionCredit"><a href="https://mangabaka.org" target="_blank" rel="noopener noreferrer">Data from MangaBaka</a></p>' : '';
    return `<article class="connectionCard connectionProvider${failed(connection) ? ' connectionCardWarn' : ''}${enabled ? '' : ' connectionCardOff'}" data-provider="${text(type.type)}" data-testid="connection-provider">` +
      `<div class="connectionCardHead"><h4>${text(connection?.label || type.label)}</h4>${warnMark(connection)}${switchHtml('data-provider-enable', type.type, type.label, enabled, !!connection && !connection.editable)}</div>` +
      `<p class="muted connectionCardNote">${text(type.purpose)}</p>${credit}` +
      `<p class="connectionCardTest">Last test: ${lastTestHtml(connection?.last_test)}</p>` +
      `<div class="connectionCardActions"><button type="button" data-provider-test="${text(type.type)}" aria-label="Test ${text(type.label)}">Test</button></div>${keptResult(key)}</article>`;
  }

  function render() {
    const list = $('connectionsList'), providerList = $('connectionProviders');
    list.classList.remove('muted');
    list.innerHTML = logic.cards(state.data).map(cardHtml).join('') +
      `<button type="button" class="connectionCard connectionAddCard" id="connectionAddOpen" data-testid="connection-add">${icon('plus')}<span>Add connection</span></button>`;
    const simple = logic.providers(state.data);
    $('connectionProvidersPanel').hidden = !simple.length;
    providerList.innerHTML = simple.map(providerHtml).join('');
    updateBadge();
  }

  async function reload() { await loadConnectionsPane(true); }
  function setLastTest(id, last) {
    const item = connectionOf(id);
    if (item && last) item.last_test = last;
  }
  async function runTest(key, button, call, id) {
    const output = () => find($('settingsConnectionsPane'), 'data-result', key);
    button.disabled = true; state.results.set(key, 'Testing…');
    output().hidden = false; output().textContent = 'Testing…';
    let html;
    try {
      const result = await call();
      if (id) setLastTest(id, result.last_test);
      html = resultHtml(result);
    } catch (error) { html = 'Test failed: ' + text(error.message); }
    state.results.set(key, html);
    /* The redraw shows the new "last test" line and the warning mark; the answer itself stays on the card. */
    if (state.data) render();
    (key.startsWith('type:') ? find($('connectionProviders'), 'data-provider-test', key.slice(5)) : find($('settingsConnectionsPane'), 'data-test', key))?.focus({ preventScroll: true });
  }

  /* CON-3 one-time import of the main Suwayomi library: shows the stored plan, and queues a (re)read as a task. */
  async function importLibrary(button) {
    const id = button.dataset.import, output = find($('connectionsList'), 'data-result', id), path = '/' + encodeURIComponent(id) + '/import';
    button.disabled = true; output.hidden = false; output.textContent = 'Reading the stored import…';
    try {
      const current = await request(path);
      let force = false;
      if (current.plan) {
        if (!window.confirm(planSummary(current) + ' Read the library again and replace the stored import?')) {
          output.innerHTML = `${text(planSummary(current))}<br/><small class="muted">${text(importNote)}</small>`;
          offerCreateEntries(output, current.plan);
          return;
        }
        force = true;
      }
      const queued = await send(path, 'POST', { force });
      output.innerHTML = `Import queued as task ${text(queued.task_id)} (see Tasks). ${text(planSummary(current))}<br/><small class="muted">${text(importNote)}</small>`;
      offerCreateEntries(output, null);
    } catch (error) { output.textContent = 'Import failed: ' + error.message; }
    finally { button.disabled = false; }
  }

  async function toggle(box, id, body) {
    box.disabled = true;
    try { noticeFrom(id ? await send('/' + encodeURIComponent(id), 'PUT', body) : await send('', 'POST', body)); }
    catch (error) { toast(error.message); }
    await reload();
  }

  /* ---- chooser of types ---- */
  function openChooser() {
    state.returnTo = { add: true };
    const groups = logic.chooser(state.data);
    $('connectionTypeList').innerHTML = groups.length ? groups.map(group => `<section aria-labelledby="connectionGroup_${text(group.key)}"><h3 id="connectionGroup_${text(group.key)}">${text(group.label)}</h3><div class="connectionTypeGrid">` +
      group.items.map(({ type, action, id }) => `<button type="button" class="connectionTypeChoice" data-choose="${text(type.type)}"${id ? ` data-existing="${text(id)}"` : ''}>` +
        `<strong>${text(type.label)}</strong><span class="connectionTypeAction">${action === 'edit' ? 'Edit' : 'Add'}</span><small>${text(type.purpose)}${action === 'edit' ? ' Already added; this type allows one connection.' : ''}</small></button>`).join('') +
      '</div></section>').join('') : '<p class="muted">No connection types are available.</p>';
    $('connectionTypeDialog').showModal();
    ($('connectionTypeList').querySelector('button') || $('connectionTypeClose')).focus();
  }

  /* ---- add / edit dialog ---- */
  function fieldInput(field, value) {
    const id = 'connectionField_' + field.key;
    const required = field.required ? ' <span aria-hidden="true">*</span>' : '';
    const help = field.help ? `<small class="muted" id="${text(id)}_help">${text(field.help)}</small>` : '';
    const attributes = `id="${text(id)}" data-field="${text(field.key)}" data-kind="${text(field.kind)}"${field.help ? ` aria-describedby="${text(id)}_help"` : ''}${field.required ? ' aria-required="true"' : ''}`;
    let input;
    if (field.kind === 'secret') {
      const saved = value && typeof value === 'object' && value.set;
      input = `<input ${attributes} type="password" autocomplete="new-password" maxlength="4096" placeholder="${saved ? 'saved' : ''}"/>`;
    } else if (field.kind === 'boolean') {
      const current = value == null ? '' : String(value);
      input = `<select ${attributes}><option value=""${current === '' ? ' selected' : ''}>Default${field.default ? ' (' + text(field.default) + ')' : ''}</option>` +
        `<option value="true"${current === 'true' ? ' selected' : ''}>On</option><option value="false"${current === 'false' ? ' selected' : ''}>Off</option></select>`;
    } else {
      const type = field.kind === 'integer' ? 'type="number" step="1"' : field.kind === 'url' ? 'type="url"' : 'type="text"';
      const placeholder = field.default ? text(field.default) : field.kind === 'url' ? 'https://…' : '';
      input = `<input ${attributes} ${type} maxlength="4096" placeholder="${placeholder}" value="${text(value ?? '')}"/>`;
    }
    return `<label for="${text(id)}"><span>${text(field.label)}${required}</span>${input}${help}</label>`;
  }
  const inputs = () => [...$('connectionAddForm').querySelectorAll('[data-field]')].map(input => ({ key: input.dataset.field, kind: input.dataset.kind, value: input.value }));
  const collect = () => logic.collect(inputs(), !!state.editing);
  const dialogType = () => typeOf(state.editing ? connectionOf(state.editing)?.type : state.adding);

  function confirmDelete(on) {
    $('connectionDeleteConfirm').hidden = !on;
    $('connectionDialogActions').hidden = on;
    if (on) $('connectionDeleteKeep').focus();
  }
  function openDialog({ id = null, type = null }) {
    const editing = id ? connectionOf(id) : null;
    if (id && !editing) return;
    state.editing = editing ? editing.id : null; state.adding = editing ? null : type;
    const kind = dialogType(), values = editing?.values || {};
    $('connectionFormTitle').textContent = editing ? `Edit ${editing.label}` : `Add ${kind?.label || 'a connection'}`;
    $('connectionAddSave').textContent = editing ? 'Save' : 'Add connection';
    $('connectionAddPurpose').textContent = kind ? kind.purpose : 'This connection type is not available in this version. It can only be deleted.';
    $('connectionAddSave').disabled = $('connectionAddTest').disabled = !kind;
    $('connectionDelete').hidden = !editing || editing.source === 'default'; /* 0.6.1: an on-by-default provider has nothing saved to delete */
    $('connectionDeleteText').textContent = editing ? `Delete the connection "${editing.label}"? Features that use it stop working until you add it again.` : '';
    $('connectionAddResult').hidden = true; confirmDelete(false);
    $('connectionAddForm').innerHTML = kind ? `<label for="connectionLabel">Name<input id="connectionLabel" maxlength="100" placeholder="${text(kind.label)}" value="${text(editing?.label ?? '')}"/></label>` +
      (kind.fields || []).map(field => fieldInput(field, values[field.key])).join('') +
      ((kind.fields || []).some(field => field.kind === 'secret') ? '<p class="muted connectionSecretNote">Secrets are stored encrypted and never shown again. Leave a saved secret empty to keep it.</p>' : '') : '';
    if ($('connectionTypeDialog').open) $('connectionTypeDialog').close();
    if (!$('connectionDialog').open) $('connectionDialog').showModal();
    ($('connectionAddForm').querySelector('input,select') || $('connectionEditCancel')).focus();
  }
  function say(message, bad = true) {
    const target = $('connectionAddResult');
    target.hidden = false; target.classList.toggle('connectionFailed', bad); target.textContent = message;
  }
  async function testForm() {
    const target = $('connectionAddResult'), button = $('connectionAddTest');
    target.hidden = false; target.classList.remove('connectionFailed'); target.textContent = 'Testing…'; button.disabled = true;
    try {
      const body = { type: dialogType().type, values: collect() };
      if (state.editing) body.id = state.editing;
      const result = await send('/test', 'POST', body);
      showResult(target, result);
    } catch (error) { say('Test failed: ' + error.message); }
    finally { button.disabled = false; }
  }
  async function saveForm() {
    const kind = dialogType();
    if (!kind || $('connectionAddSave').disabled) return;
    const empty = logic.missing(kind, inputs(), state.editing ? connectionOf(state.editing)?.values : null);
    if (empty.length) {
      say('Fill in: ' + empty.join(', ') + '.');
      find($('connectionAddForm'), 'data-field', kind.fields.find(field => field.label === empty[0]).key)?.focus();
      return;
    }
    const label = $('connectionLabel')?.value.trim() || null, button = $('connectionAddSave');
    button.disabled = true;
    try {
      const answer = state.editing
        ? await send('/' + encodeURIComponent(state.editing), 'PUT', { revision: state.data.revision, label, values: collect() })
        : await send('', 'POST', { revision: state.data.revision, type: kind.type, label, values: collect() });
      if (state.editing) state.returnTo = { edit: state.editing }; else state.returnTo = answer?.connection?.id ? { edit: answer.connection.id } : { add: true };
      toast('Connection saved.');
      noticeFrom(answer);
      await reload();
      closeDialog();
    } catch (error) {
      /* 409: somebody else changed the list; the next save uses the fresh revision and the typed values stay in the form. */
      if (error.status_code === 409) { await reload(); say(error.message + ' The list was reloaded; save again to apply your change.'); }
      else say(error.message);
    } finally { button.disabled = false; }
  }
  async function deleteCurrent() {
    const id = state.editing, button = $('connectionDeleteYes');
    if (!id) return;
    button.disabled = true;
    try {
      noticeFrom(await request('/' + encodeURIComponent(id) + '?revision=' + encodeURIComponent(state.data.revision), { method: 'DELETE' }));
      state.results.delete(id); state.returnTo = { add: true };
      toast('Connection deleted.');
      await reload();
      closeDialog();
    } catch (error) {
      confirmDelete(false); say(error.message);
      if (error.status_code === 409) await reload();
    } finally { button.disabled = false; }
  }
  /* Focus goes back to the card that opened the dialog (the cards were redrawn, so it is looked up again). It is moved right
     after closing: the browser sends a dialog's close event with the next frame, which a tab in the background never gets. */
  function closeDialog() { if ($('connectionDialog').open) $('connectionDialog').close(); restoreFocus(); }
  function restoreFocus() {
    if ($('connectionDialog').open || $('connectionTypeDialog').open) return;
    const target = state.returnTo;
    state.editing = state.adding = state.returnTo = null;
    if (!target) return;
    ((target.edit && find($('connectionsList'), 'data-edit', target.edit)) || $('connectionAddOpen'))?.focus({ preventScroll: true });
  }

  async function loadConnectionsPane(force = false) {
    if (!$('settingsConnectionsPane')) return;
    if (state.loading && !force) return state.loading;
    const own = state.loading = (async () => {
      try {
        /* The start-up read feeds the sidebar badge; a guest without access gets no error entry for it. */
        const data = await request('', { suppressClientError: true });
        if (state.loading && state.loading !== own) return;
        state.data = data;
        render();
        $('connectionsState').textContent = 'Add, test and switch external services. Secrets are stored encrypted and never shown again.' +
          (state.notice ? ' Last change: ' + state.notice : '');
      } catch (error) { $('connectionsState').textContent = 'Unable to load connections: ' + error.message; }
      finally { if (state.loading === own) state.loading = null; }
    })();
    return own;
  }
  window.loadConnectionsPane = loadConnectionsPane;

  function bind() {
    const pane = $('settingsConnectionsPane');
    if (!pane) return;
    $('connectionsRefresh').onclick = () => { state.results.clear(); reload(); };
    pane.addEventListener('click', event => {
      const button = event.target.closest('button');
      if (!button || !state.data) return;
      if (button.id === 'connectionAddOpen') openChooser();
      else if (button.dataset.edit) { state.returnTo = { edit: button.dataset.edit }; openDialog({ id: button.dataset.edit }); }
      else if (button.dataset.test) { const id = button.dataset.test; runTest(id, button, () => send('/' + encodeURIComponent(id) + '/test', 'POST', {}), id); }
      else if (button.dataset.import) importLibrary(button);
      else if (button.dataset.providerTest) {
        const type = button.dataset.providerTest, saved = state.data.connections.find(item => item.type === type);
        runTest(saved ? saved.id : 'type:' + type, button, () => saved ? send('/' + encodeURIComponent(saved.id) + '/test', 'POST', {}) : send('/test', 'POST', { type, values: {} }), saved?.id);
      }
    });
    pane.addEventListener('change', event => {
      const box = event.target;
      if (!state.data || !box.matches?.('input[type=checkbox]')) return;
      if (box.dataset.enable) toggle(box, box.dataset.enable, { revision: state.data.revision, enabled: box.checked });
      else if (box.dataset.providerEnable) {
        const type = box.dataset.providerEnable, saved = state.data.connections.find(item => item.type === type);
        /* A provider that was never switched on has no saved connection yet: switching it on creates one. */
        if (saved) toggle(box, saved.id, { revision: state.data.revision, enabled: box.checked });
        else if (box.checked) toggle(box, null, { revision: state.data.revision, type, enabled: true, values: {} });
      }
    });
    $('connectionTypeList').addEventListener('click', event => {
      const choice = event.target.closest('[data-choose]');
      if (!choice) return;
      if (choice.dataset.existing) { state.returnTo = { edit: choice.dataset.existing }; openDialog({ id: choice.dataset.existing }); }
      else openDialog({ type: choice.dataset.choose });
    });
    $('connectionTypeClose').onclick = () => { $('connectionTypeDialog').close(); restoreFocus(); };
    $('connectionAddForm').addEventListener('submit', event => { event.preventDefault(); saveForm(); });
    $('connectionAddTest').onclick = testForm;
    $('connectionAddSave').onclick = saveForm;
    $('connectionEditCancel').onclick = $('connectionDialogClose').onclick = closeDialog;
    $('connectionDelete').onclick = () => confirmDelete(true);
    $('connectionDeleteKeep').onclick = () => { confirmDelete(false); $('connectionDelete').focus(); };
    $('connectionDeleteYes').onclick = deleteCurrent;
    /* Closed with Escape. */
    for (const id of ['connectionDialog', 'connectionTypeDialog']) $(id).addEventListener('close', restoreFocus);
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bind); else bind();
})();
