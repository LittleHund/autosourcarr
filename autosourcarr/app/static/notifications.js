/* Settings > Notifications (0.6.1, SET-11). Each admin chooses per event which of the notification channels they want
   (the enabled Discord, webhook and email connections from Settings > Connections), sets quiet hours, sends a test
   message and sees the last sent and failed messages. Uses api('/api/v1/notifications…') from app.js. The server
   sends no secrets here; every text from it is escaped before it reaches innerHTML.
   The first part is plain logic without the page (also loaded by autosourcarr/tests/ui_v061_notifications.js). */
const AutoSourcarrNotifications = (() => {
  const typeLabels = { discord: 'Discord', webhook: 'Webhook', email: 'Email' };
  const typeLabel = type => Object.hasOwn(typeLabels, String(type)) ? typeLabels[type] : String(type || 'Channel');
  const statusLabels = { sent: 'Sent', retry: 'Failed, will retry', failed: 'Failed' };
  const statusLabel = status => Object.hasOwn(statusLabels, String(status)) ? statusLabels[status] : String(status || '');
  const validTime = value => /^([01]\d|2[0-3]):[0-5]\d$/.test(String(value || ''));

  /* One row per event kind, urgent ones first as the server lists them; on = the channel ids in force for this user. */
  function rows(data) {
    const channels = (data?.channels || []).map(channel => channel.id);
    return (data?.kinds || []).map(kind => {
      const saved = Object.hasOwn(data?.preferences?.kinds || {}, kind.id);
      const on = (data?.effective?.[kind.id] || []).filter(id => channels.includes(id));
      return { id: kind.id, title: kind.title, urgent: !!kind.urgent, description: kind.description || '', on, saved };
    });
  }

  /* The quiet-hours choice: "default" (the instance setting), "off" or "custom" with two times. */
  function quietState(data) {
    const saved = String(data?.preferences?.quiet_hours || '');
    const parts = saved.split('-');
    if (saved === 'off') return { mode: 'off', start: '22:00', end: '07:00' };
    if (parts.length === 2 && validTime(parts[0]) && validTime(parts[1])) return { mode: 'custom', start: parts[0], end: parts[1] };
    return { mode: 'default', start: '22:00', end: '07:00' };
  }
  function quietValue(mode, start, end) {
    if (mode === 'off') return { value: 'off' };
    if (mode !== 'custom') return { value: '' };
    if (!validTime(start) || !validTime(end)) return { error: 'Enter both times as hours and minutes, for example 22:00 and 07:00.' };
    if (start === end) return { error: 'The two times must differ.' };
    return { value: start + '-' + end };
  }

  /* What a save sends: every kind with its ticked channels (so an unticked urgent kind stays off), and the quiet hours.
     Channels the user ticked earlier that are switched off right now are kept, so they come back with the connection. */
  function collect(data, ticked, quiet) {
    const visible = (data?.channels || []).map(channel => channel.id);
    const kinds = {};
    for (const kind of data?.kinds || []) {
      const hidden = (data?.preferences?.kinds?.[kind.id] || []).filter(id => !visible.includes(id));
      kinds[kind.id] = [...(ticked[kind.id] || []).filter(id => visible.includes(id)), ...hidden];
    }
    return { kinds, quiet_hours: quiet };
  }

  function summary(data) {
    if (!data) return '';
    if (!data.enabled) return 'Notifications are switched off (NOTIFICATIONS_ENABLED under Application settings).';
    const count = (data.channels || []).length;
    if (!count) return 'No channel yet. Add a Discord, webhook or email connection under Connections, then choose here what it gets.';
    const minutes = Math.round((Number(data.group_seconds) || 300) / 60 * 10) / 10;
    const waiting = Number(data.status?.waiting) || 0, dropped = Number(data.status?.dropped) || 0;
    return `${count} channel${count === 1 ? '' : 's'}. Equal events within ${minutes} minute${minutes === 1 ? '' : 's'} become one message with a count; urgent ones are sent at once.` +
      (waiting ? ` ${waiting} waiting to be sent.` : '') + (dropped ? ` ${dropped} dropped because too many were waiting.` : '');
  }
  function quietNote(data) {
    const zone = `Times are in the server's time zone (${data?.time_zone || 'unknown'}; it is ${data?.server_time || '?'} there now).`;
    const inForce = String(data?.quiet_hours_in_force || '');
    return (inForce ? `Quiet from ${inForce.replace('-', ' to ')}: other messages wait and arrive together when it ends. ` : 'No quiet hours: messages are sent as they come. ') + zone;
  }
  const historyRow = row => ({
    when: row?.at || '', status: statusLabel(row?.status), failed: row?.status !== 'sent', title: String(row?.title || '') + (row?.test ? ' (test)' : ''),
    channel: `${row?.channel || ''} (${typeLabel(row?.type)})`, detail: row?.error ? String(row.error) : (Number(row?.attempts) > 1 ? `after ${row.attempts} attempts` : ''),
  });
  function testSummary(answer) {
    const results = answer?.results || [];
    if (!results.length) return 'There is no channel to send a test to. Add one under Connections.';
    return results.map(result => `${result.label}: ${result.ok ? 'sent' : 'failed (' + (result.message || 'no reason given') + ')'}`).join('; ');
  }
  return { typeLabel, statusLabel, validTime, rows, quietState, quietValue, collect, summary, quietNote, historyRow, testSummary };
})();
if (typeof module === 'object' && module.exports) module.exports = AutoSourcarrNotifications;

if (typeof document !== 'undefined') (() => {
  const logic = AutoSourcarrNotifications;
  const $ = id => document.getElementById(id);
  const text = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const request = (path, options = {}) => api('/api/v1/notifications' + path, { timeoutMs: 60000, noMutationRefresh: true, cache: 'no-store', ...options });
  const state = { data: null, loading: null };

  function render() {
    const data = state.data; if (!data) return;
    $('notificationsState').textContent = logic.summary(data);
    const channels = data.channels || [];
    $('notificationsTest').disabled = !data.enabled || !channels.length;
    const head = channels.map(channel => `<th scope="col">${text(channel.label)}<br><span class="muted">${text(logic.typeLabel(channel.type))}</span></th>`).join('');
    const body = logic.rows(data).map(row => `<tr><th scope="row">${text(row.title)}${row.urgent ? ' <span class="riTabBadge riNavWarn" title="Sent at once, also during quiet hours">urgent</span>' : ''}<br><span class="muted">${text(row.description)}</span></th>` +
      channels.map(channel => `<td><input type="checkbox" data-notify-kind="${text(row.id)}" data-notify-channel="${text(channel.id)}" aria-label="${text(row.title + ' on ' + channel.label)}"${row.on.includes(channel.id) ? ' checked' : ''}></td>`).join('') + '</tr>').join('');
    $('notificationsChoices').innerHTML = channels.length
      ? `<div class="riTableScroll"><table class="dataTable"><thead><tr><th scope="col">Event</th>${head}</tr></thead><tbody>${body}</tbody></table></div>`
      : '<p class="muted">Add a Discord, webhook or email connection under Connections first. Each one becomes a column here.</p>';
    const quiet = logic.quietState(data);
    $('notificationsQuietMode').value = quiet.mode; $('notificationsQuietStart').value = quiet.start; $('notificationsQuietEnd').value = quiet.end;
    $('notificationsQuietTimes').hidden = quiet.mode !== 'custom';
    $('notificationsQuietDefault').textContent = data.default_quiet_hours ? `The instance default is ${data.default_quiet_hours.replace('-', ' to ')}.` : 'The instance default is no quiet hours (NOTIFICATION_QUIET_HOURS).';
    $('notificationsQuietNote').textContent = logic.quietNote(data);
    const history = (data.history || []).map(logic.historyRow);
    $('notificationsHistory').innerHTML = history.length
      ? `<div class="riTableScroll"><table class="dataTable"><thead><tr><th scope="col">When</th><th scope="col">Result</th><th scope="col">Message</th><th scope="col">Channel</th><th scope="col">Detail</th></tr></thead><tbody>` +
        history.map(row => `<tr><td>${text(row.when ? new Date(row.when).toLocaleString() : '')}</td><td>${row.failed ? '<b>' + text(row.status) + '</b>' : text(row.status)}</td><td>${text(row.title)}</td><td>${text(row.channel)}</td><td>${text(row.detail)}</td></tr>`).join('') + '</tbody></table></div>'
      : '<p class="muted">Nothing was sent yet. Use "Send a test notification" to see that a channel works.</p>';
  }

  function ticked() {
    const result = {};
    $('notificationsChoices').querySelectorAll('input[data-notify-kind]').forEach(box => {
      (result[box.dataset.notifyKind] ||= []);
      if (box.checked) result[box.dataset.notifyKind].push(box.dataset.notifyChannel);
    });
    return result;
  }

  async function save() {
    const quiet = logic.quietValue($('notificationsQuietMode').value, $('notificationsQuietStart').value, $('notificationsQuietEnd').value);
    if (quiet.error) { toast(quiet.error); return; }
    $('notificationsSave').disabled = true;
    try {
      state.data = await request('/preferences', { method: 'PUT', body: JSON.stringify(logic.collect(state.data, ticked(), quiet.value)) });
      render(); toast('Your notification choices are saved.');
    } catch (error) { toast('Saving failed: ' + error.message); }
    finally { $('notificationsSave').disabled = false; }
  }

  async function sendTest() {
    const button = $('notificationsTest'), result = $('notificationsTestResult');
    button.disabled = true; result.hidden = false; result.textContent = 'Sending a test notification to every channel…';
    try {
      const answer = await request('/test', { method: 'POST', body: '{}' });
      result.textContent = logic.testSummary(answer);
      if (state.data && Array.isArray(answer.history)) { state.data.history = answer.history; render(); }
    } catch (error) { result.textContent = 'The test could not be sent: ' + error.message; }
    finally { button.disabled = !state.data?.enabled || !(state.data?.channels || []).length; }
  }

  async function loadNotificationsPane(force = false) {
    if (!$('settingsNotificationsPane')) return;
    if (state.loading && !force) return state.loading;
    const own = state.loading = (async () => {
      try { state.data = await request('', { suppressClientError: true }); render(); }
      catch (error) { $('notificationsState').textContent = 'Unable to load notifications: ' + error.message; }
      finally { if (state.loading === own) state.loading = null; }
    })();
    return own;
  }
  window.loadNotificationsPane = loadNotificationsPane;

  function bind() {
    if (!$('settingsNotificationsPane')) return;
    $('notificationsRefresh').onclick = () => loadNotificationsPane(true);
    $('notificationsSave').onclick = save;
    $('notificationsTest').onclick = sendTest;
    $('notificationsQuietMode').onchange = () => { $('notificationsQuietTimes').hidden = $('notificationsQuietMode').value !== 'custom'; };
    $('notificationsOpenConnections').onclick = () => { if (typeof setSettingsSubtab === 'function') setSettingsSubtab('connections'); };
    if (!$('settingsNotificationsPane').hidden) loadNotificationsPane();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bind); else bind();
})();
