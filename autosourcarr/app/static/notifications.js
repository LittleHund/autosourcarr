/* Settings > Notifications (0.6.1, SET-11). Each admin chooses per event which of the notification channels they want
   (the enabled Discord, webhook and email connections from Settings > Connections), sets quiet hours, sends a test
   message and sees the last sent and failed messages. Uses api('/api/v1/notifications…') from app.js. The server
   sends no secrets here; every text from it is escaped before it reaches innerHTML.
   "This device" (web push, SET-11 part 2): enable or stop push on this browser or installed app, send a test, and the
   list of the user's own devices with Remove. The browser work (permission, subscription, service worker) is in
   app-install.js; the push routes are /api/v1/push…. A device shows up as the channel column "Push".
   The first part is plain logic without the page (also loaded by autosourcarr/tests/ui_v061_notifications.js). */
const AutoSourcarrNotifications = (() => {
  const typeLabels = { discord: 'Discord', webhook: 'Webhook', email: 'Email', push: 'Push' };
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
    if (!count) return 'No channel yet. Add a Discord, webhook or email connection under Connections, or enable notifications on this device below, then choose here what it gets.';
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
  /* The column of a channel: a connection by its own label; all of a user's push devices are one column. */
  const channelHead = channel => channel?.type === 'push' ? { label: 'Push', note: 'Your devices' } : { label: String(channel?.label || ''), note: typeLabel(channel?.type) };
  /* The user's push devices for the list; "here" marks the one this browser is. */
  function pushDevices(push, currentId) {
    return (push?.devices || []).map(device => ({
      id: String(device.id || ''), name: String(device.name || 'Device'), here: !!currentId && device.id === currentId, added: device.created || '',
      status: device.last_error ? 'Last problem: ' + device.last_error : device.last_sent ? 'Last sent ' : 'Nothing sent yet', sent: device.last_error ? '' : device.last_sent || '',
    }));
  }
  /* 0.6.1: every user's devices, for the owner only: who, which device, and whether it still receives. */
  function allPushDevices(answer) {
    return (answer?.devices || []).map(device => ({
      ref: String(device.ref || ''), user: String(device.user || 'Unknown user'), name: String(device.name || 'Device'), added: device.created || '',
      status: device.receiving === false ? 'Not receiving: this user is not an admin now' : device.last_sent ? 'Last sent ' : 'Nothing sent yet', sent: device.receiving === false ? '' : device.last_sent || '',
    }));
  }
  function pushTestSummary(answer) {
    const results = answer?.results || [];
    if (!results.length) return 'None of your devices is enabled yet.';
    const sent = results.filter(result => result.ok).length;
    return `${sent} of ${results.length} device${results.length === 1 ? '' : 's'} accepted the test.` + (sent ? ' It should appear within a few seconds; if it does not, check that notifications are allowed for the browser or app in the device settings.' : '') +
      results.filter(result => !result.ok).map(result => ` ${result.label}: ${result.message || 'failed'}`).join('');
  }
  return { typeLabel, statusLabel, validTime, rows, quietState, quietValue, collect, summary, quietNote, historyRow, testSummary, channelHead, pushDevices, allPushDevices, pushTestSummary };
})();
if (typeof module === 'object' && module.exports) module.exports = AutoSourcarrNotifications;

if (typeof document !== 'undefined') (() => {
  const logic = AutoSourcarrNotifications;
  const $ = id => document.getElementById(id);
  const text = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const request = (path, options = {}) => api('/api/v1/notifications' + path, { timeoutMs: 60000, noMutationRefresh: true, cache: 'no-store', ...options });
  const state = { data: null, loading: null, push: null, pushDevice: '', pushBusy: false };
  const pushRequest = (path, options = {}) => api('/api/v1/push' + path, { timeoutMs: 30000, noMutationRefresh: true, cache: 'no-store', ...options });
  const install = () => globalThis.AutoSourcarrInstall;

  function render() {
    const data = state.data; if (!data) return;
    $('notificationsState').textContent = logic.summary(data);
    const channels = data.channels || [];
    $('notificationsTest').disabled = !data.enabled || !channels.length;
    const head = channels.map(logic.channelHead).map(channel => `<th scope="col">${text(channel.label)}<br><span class="muted">${text(channel.note)}</span></th>`).join('');
    const body = logic.rows(data).map(row => `<tr><th scope="row">${text(row.title)}${row.urgent ? ' <span class="riTabBadge riNavWarn" title="Sent at once, also during quiet hours">urgent</span>' : ''}<br><span class="muted">${text(row.description)}</span></th>` +
      channels.map(channel => `<td><input type="checkbox" data-notify-kind="${text(row.id)}" data-notify-channel="${text(channel.id)}" aria-label="${text(row.title + ' on ' + logic.channelHead(channel).label)}"${row.on.includes(channel.id) ? ' checked' : ''}></td>`).join('') + '</tr>').join('');
    $('notificationsChoices').innerHTML = channels.length
      ? `<div class="riTableScroll"><table class="dataTable"><thead><tr><th scope="col">Event</th>${head}</tr></thead><tbody>${body}</tbody></table></div>`
      : '<p class="muted">Add a Discord, webhook or email connection under Connections first, or enable notifications on this device below. Each one becomes a column here.</p>';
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

  /* ---- This device (web push) ---- */
  function pushView() {
    const tools = install(), push = state.push;
    if (!tools) return { state: 'unsupported', text: 'Push notifications are not supported in this browser.', canEnable: false, canDisable: false };
    const features = tools.supported(), device = tools.here();
    return tools.pushView({
      enabled: !!push?.enabled, keyProblem: push?.key_problem || '', secure: globalThis.isSecureContext === true, host: location.host, ...features,
      permission: features.notification ? Notification.permission : 'default', ios: device.ios, standalone: tools.isStandalone(globalThis),
      subscribed: !!state.pushDevice && (push?.devices || []).some(item => item.id === state.pushDevice),
    });
  }
  function renderPush() {
    if (!$('notificationsPushPanel')) return;
    const push = state.push, view = pushView();
    $('pushState').textContent = push ? view.text : 'Checking this device…';
    $('pushState').dataset.state = push ? view.state : 'loading';
    $('pushEnable').hidden = !push || !view.canEnable; $('pushDisable').hidden = !push || !view.canDisable;
    $('pushEnable').disabled = $('pushDisable').disabled = state.pushBusy;
    const devices = logic.pushDevices(push, state.pushDevice);
    $('pushTest').disabled = state.pushBusy || !push?.enabled || !devices.length;
    $('pushHideDetails').checked = push ? push.hide_details !== false : true; $('pushHideDetails').disabled = !push?.enabled;
    $('pushDevices').innerHTML = devices.length
      ? `<div class="riTableScroll"><table class="dataTable"><thead><tr><th scope="col">Device</th><th scope="col">Added</th><th scope="col">Status</th><th scope="col"></th></tr></thead><tbody>` +
        devices.map(row => `<tr><td>${text(row.name)}${row.here ? ' <span class="muted">(this device)</span>' : ''}</td><td>${text(row.added ? new Date(row.added).toLocaleDateString() : '')}</td><td>${text(row.status + (row.sent ? new Date(row.sent).toLocaleString() : ''))}</td>` +
          `<td><button type="button" data-push-remove="${text(row.id)}" aria-label="${text('Remove ' + row.name)}">Remove</button></td></tr>`).join('') + '</tbody></table></div>'
      : (push?.enabled ? '<p class="muted">None of your devices gets push notifications yet.</p>' : '');
    renderAllDevices();
  }
  /* The owner's list of every user's devices (0.6.1): shown to the owner only, the server refuses anyone else. */
  function renderAllDevices() {
    const box = $('pushAllDevices');
    if (!box) return;
    if (!state.pushOwner) { box.hidden = true; return; }
    const rows = logic.allPushDevices(state.pushAll);
    box.hidden = false;
    box.innerHTML = '<h4>Devices of all users</h4><p class="muted">Only you, the owner, see this list. Revoke a device to stop its notifications; its user can enable it again while they are an admin.</p>' + (rows.length
      ? `<div class="riTableScroll"><table class="dataTable"><thead><tr><th scope="col">User</th><th scope="col">Device</th><th scope="col">Added</th><th scope="col">Status</th><th scope="col"></th></tr></thead><tbody>` +
        rows.map(row => `<tr><td>${text(row.user)}</td><td>${text(row.name)}</td><td>${text(row.added ? new Date(row.added).toLocaleDateString() : '')}</td><td>${text(row.status + (row.sent ? new Date(row.sent).toLocaleString() : ''))}</td>` +
          `<td><button type="button" data-push-revoke="${text(row.ref)}" aria-label="${text('Revoke ' + row.name + ' of ' + row.user)}">Revoke</button></td></tr>`).join('') + '</tbody></table></div>'
      : '<p class="muted">No user has a push device.</p>');
    box.onclick = event => { const ref = event.target?.closest?.('[data-push-revoke]')?.dataset.pushRevoke; if (ref) revokePushDevice(ref); };
  }
  async function loadAllDevices() {
    if (!state.pushOwner) return;
    try { state.pushAll = await pushRequest('/devices', { suppressClientError: true }); } catch (_) { state.pushAll = { devices: [] }; }
    renderAllDevices();
  }
  function revokePushDevice(ref) {
    return pushBusy(async () => {
      pushNote('');
      state.pushAll = await pushRequest('/devices/' + encodeURIComponent(ref), { method: 'DELETE' });
      toast('The device was revoked.');
      await loadPush(); await loadNotificationsPane(true, false);
    });
  }
  function pushNote(message) { const note = $('pushResult'); note.hidden = !message; note.textContent = message || ''; }
  async function loadPush() {
    if (!$('notificationsPushPanel')) return;
    try {
      state.push = await pushRequest('', { suppressClientError: true });
      state.pushOwner = state.push?.all_devices === true;
      const subscription = await install()?.currentSubscription?.();
      state.pushDevice = subscription ? await install().deviceId(subscription.endpoint) : '';
      // PUSH_ENABLED was switched off: this browser lets go of its worker and subscription too.
      if (state.push.enabled === false && subscription) { await install().unsubscribe(); await install().removeWorker(); state.pushDevice = ''; }
    } catch (error) { state.push = { enabled: false, devices: [], key_problem: '' }; $('pushState').textContent = 'Unable to load push: ' + error.message; return; }
    renderPush();
    loadAllDevices();
  }
  async function pushBusy(work) {
    if (state.pushBusy) return;
    state.pushBusy = true; renderPush();
    try { await work(); }
    catch (error) { pushNote(error?.name === 'NotAllowedError' ? 'The browser did not allow notifications. Allow them for AutoSourcarr in the browser or device settings and try again.' : 'That did not work: ' + (error?.message || 'unknown error')); }
    finally { state.pushBusy = false; renderPush(); }
  }
  /* The permission question must come straight from the click (Safari and iOS refuse it otherwise), so it is asked
     before anything else is awaited. */
  function enablePush() {
    const asked = typeof Notification === 'function' || typeof Notification === 'object' ? Notification.requestPermission() : Promise.resolve('denied');
    return pushBusy(async () => {
      pushNote('');
      // Older Safari answers through a callback and returns nothing: the permission itself is read then.
      if ((await asked || Notification.permission) !== 'granted') { pushNote('Notifications were not allowed. Nothing was changed.'); return; }
      const subscription = await install().subscribe(state.push.public_key);
      state.push = await pushRequest('/subscriptions', { method: 'POST', body: JSON.stringify(subscription.toJSON()) });
      state.pushDevice = state.push.device || await install().deviceId(subscription.endpoint);
      install().markSynced?.(state.push.profile, state.pushDevice); // who enabled this browser: another user here does not inherit it
      toast('This device now gets your notifications.');
      await loadNotificationsPane(true, false); // the column "Push" appears in the table above
    });
  }
  function disablePush() {
    return pushBusy(async () => {
      pushNote('');
      const id = state.pushDevice; await install().unsubscribe();
      if (id) state.push = await pushRequest('/subscriptions/' + encodeURIComponent(id), { method: 'DELETE' }).catch(() => state.push);
      state.pushDevice = '';
      await loadPush(); await loadNotificationsPane(true, false);
    });
  }
  function removePushDevice(id) {
    return pushBusy(async () => {
      pushNote('');
      if (id === state.pushDevice) { await install().unsubscribe(); state.pushDevice = ''; }
      state.push = await pushRequest('/subscriptions/' + encodeURIComponent(id), { method: 'DELETE' });
      await loadNotificationsPane(true, false);
    });
  }
  function testPush() {
    return pushBusy(async () => {
      pushNote('Sending a test to your devices…');
      const answer = await request('/test', { method: 'POST', body: JSON.stringify({ channel: state.push?.channel || 'push' }) });
      pushNote(logic.pushTestSummary(answer));
      if (state.data && Array.isArray(answer.history)) { state.data.history = answer.history; render(); }
      await loadPush();
    });
  }
  async function saveHideDetails() {
    const box = $('pushHideDetails');
    try { state.push = await pushRequest('/preferences', { method: 'PUT', body: JSON.stringify({ hide_details: box.checked }) }); toast(box.checked ? 'Notifications on your devices hide the details.' : 'Notifications on your devices show the message text.'); }
    catch (error) { toast('Saving failed: ' + error.message); }
    renderPush();
  }

  async function loadNotificationsPane(force = false, withPush = true) {
    if (!$('settingsNotificationsPane')) return;
    if (state.loading && !force) return state.loading;
    const own = state.loading = (async () => {
      if (withPush) loadPush();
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
    if ($('notificationsPushPanel')) {
      $('pushEnable').onclick = enablePush; $('pushDisable').onclick = disablePush; $('pushTest').onclick = testPush; $('pushHideDetails').onchange = saveHideDetails;
      $('pushDevices').onclick = event => { const id = event.target?.closest?.('[data-push-remove]')?.dataset.pushRemove; if (id) removePushDevice(id); };
    }
    if (!$('settingsNotificationsPane').hidden) loadNotificationsPane();
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bind); else bind();
})();
