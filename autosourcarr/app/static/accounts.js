/* Settings > Security (0.5.0 phase 5): who is signed in, admin token, keys, accounts (owner) and the security log.
   Everything goes through the generated /api/v1 client (apiV1 from app.js). */
(() => {
  const $ = id => document.getElementById(id);
  const text = value => String(value ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
  const when = seconds => seconds ? new Date(seconds * 1000).toLocaleString() : 'never';
  const client = () => apiV1({ timeoutMs: 8000, noMutationRefresh: true, cache: 'no-store' });
  const state = { token: '', shown: false, me: null, loading: null, accounts: [] };

  function renderToken() {
    $('securityAdminToken').textContent = state.token ? (state.shown ? state.token : state.token.slice(0, 8) + '…') : 'not available';
    $('securityShowToken').textContent = state.shown ? 'Hide' : 'Show';
    $('securityRegenerateToken').hidden = state.me?.role !== 'owner';
  }

  function renderKeys(keys) {
    const live = keys.filter(key => !key.revoked);
    $('securityKeys').innerHTML = live.length ? '<table class="dataTable"><thead><tr><th>Name</th><th>Kind</th><th>Rights</th><th>Starts with</th><th>Last used</th><th></th></tr></thead><tbody>' +
      live.map(key => `<tr><td>${text(key.name)}</td><td>${text(key.kind)}</td><td>${text(key.role)}</td><td><code>${text(key.prefix)}…</code></td><td>${text(when(key.last_used))}</td><td><button type="button" class="dangerAction" data-revoke="${text(key.id)}">Revoke</button></td></tr>`).join('') +
      '</tbody></table>' : 'No keys yet.';
    $('securityKeys').querySelectorAll('[data-revoke]').forEach(button => button.onclick = async () => {
      if (!window.confirm('Revoke this key? Devices or scripts using it stop working at once.')) return;
      try { await client().revokeKey(button.dataset.revoke); await loadSecurityPane(true); } catch (error) { toast(error.message); }
    });
  }

  function renderAccounts(items) {
    // 0.6.1 (AUTH-7): who uses two-factor sign-in, and the owner's reset for somebody who lost their phone and codes.
    state.accounts = items;
    const twoFactor = account => !account.has_password ? 'Sign-in portal' : account.two_factor ? 'On' : 'Off';
    $('securityAccounts').innerHTML = '<table class="dataTable"><thead><tr><th>Name</th><th>Role</th><th>Sign-in</th><th>Two-factor</th><th>Created</th><th></th></tr></thead><tbody>' +
      items.map(account => `<tr><td>${text(account.name)}</td><td>${text(account.role)}</td><td>${text(account.source)}</td><td>${text(twoFactor(account))}</td><td>${text(when(account.created))}</td><td>${account.role === 'owner' ? '' : `${account.two_factor ? `<button type="button" data-reset-two-factor="${text(account.id)}" data-name="${text(account.name)}">Reset two-factor</button> ` : ''}<button type="button" class="dangerAction" data-remove="${text(account.id)}">Remove</button>`}</td></tr>`).join('') + '</tbody></table>';
    $('securityAccounts').querySelectorAll('[data-reset-two-factor]').forEach(button => button.onclick = async () => {
      if (!window.confirm(`Switch two-factor sign-in off for ${button.dataset.name}? Do this when they lost their phone and their recovery codes. They sign in with their password alone and are signed out everywhere; they can set two-factor up again. The security log records it.`)) return;
      try { await client().resetAccountTwoFactor(button.dataset.resetTwoFactor); toast('Two-factor sign-in is off for ' + button.dataset.name + '.'); await loadSecurityPane(true); } catch (error) { toast(error.message); }
    });
    $('securityAccounts').querySelectorAll('[data-remove]').forEach(button => button.onclick = async () => {
      if (!window.confirm('Remove this account? It is signed out everywhere.')) return;
      try { await client().deleteAccount(button.dataset.remove); await loadSecurityPane(true); } catch (error) { toast(error.message); }
    });
  }

  async function loadEvents() {
    const kind = $('securityEventKind').value;
    try {
      const data = await api('/api/v1/security/events?limit=200' + (kind ? '&kind=' + encodeURIComponent(kind) : ''), { timeoutMs: 8000, noMutationRefresh: true, cache: 'no-store' });
      const select = $('securityEventKind');
      if (select.options.length <= 1) for (const item of data.kinds || []) select.append(new Option(item, item));
      const items = data.items || [];
      $('securityEvents').innerHTML = items.length ? '<table class="dataTable"><thead><tr><th>Time</th><th>Event</th><th>Who</th><th>Address</th><th>Detail</th></tr></thead><tbody>' +
        items.map(row => `<tr><td>${text(new Date(row.at).toLocaleString())}</td><td>${text(row.kind)}</td><td>${text(row.user)}</td><td>${text(row.address)}</td><td>${text(row.detail)}</td></tr>`).join('') + '</tbody></table>' : 'No events.';
    } catch (error) { $('securityEvents').textContent = 'Unable to load the security log: ' + error.message; }
  }

  async function loadSecurityPane(force = false) {
    if (state.loading && !force) return state.loading;
    state.loading = (async () => {
      try {
        state.me = await client().getMe();
        $('securityWho').textContent = `Signed in as ${state.me.user || 'unknown'} (${state.me.role}, ${state.me.via}).`;
        $('securitySignOut').hidden = !['session', 'guest'].includes(state.me.via); // 0.6.2: a guest device can be forgotten here too
        $('securityOwnPassword').hidden = !state.me.can_set_password;
        const admin = ['owner', 'admin'].includes(state.me.role) || state.me.via === 'admin-token';
        // 0.6.1: a section about the signed-in person's own account (two-factor sign-in) is for every role, guests too.
        for (const panel of document.querySelectorAll('#settingsSecurityPane > section')) panel.hidden = !admin && !panel.hasAttribute('data-own-account');
        await loadTwoFactor();
        if (!admin) { await loadOwnerTransfer(); return; }
        const keys = await client().getKeys();
        state.token = keys.admin_token || '';
        renderToken(); renderKeys(keys.keys || []);
        await window.loadGuestsPanel?.(); // 0.6.2: guest invites and guest devices (guests.js)
        $('securityAccountsPanel').hidden = state.me.role !== 'owner';
        if (state.me.role === 'owner') renderAccounts((await client().getAccounts()).items || []);
        await loadOwnerTransfer();
        await loadEvents();
      } catch (error) { $('securityWho').textContent = 'Unable to load security settings: ' + error.message; }
      finally { state.loading = null; }
    })();
    return state.loading;
  }
  window.loadSecurityPane = loadSecurityPane;

  // 0.6.1: a new reader key gets the same two cards as the first-boot setup (reader-connect.js): a code and a link that
  // add the extension to Mihon, and a code and a link that fill in the address and this key. Shown once, like the key.
  async function showReaderCodes(note, secret) {
    let box = $('securityNewKeyCodes');
    if (!box) { box = document.createElement('div'); box.id = 'securityNewKeyCodes'; box.setAttribute('data-testid', 'security-new-key-codes'); note.after(box); }
    box.replaceChildren();
    if (!secret || !window.AutoSourcarrReaderConnect) return;
    const warning = document.createElement('p'); warning.className = 'notice';
    warning.textContent = 'Shown once: scan these codes with the phone, or open their links on the phone itself, before you leave or reload this page.';
    box.append(warning);
    let setup = null;
    try { setup = await client().getReaderExtensionSetup(); }
    catch (error) {
      const failed = document.createElement('p'); failed.className = 'muted';
      failed.textContent = 'The codes for Mihon could not be loaded: ' + error.message + ' Paste the key under Status → Reader setup to get them.';
      box.append(failed);
    }
    window.AutoSourcarrReaderConnect.mount(box, { setup, key: secret, warnings: true });
  }


  /* ---------- 0.6.1 (AUTH-7): two-factor sign-in for the signed-in account ----------
     Off -> password -> the key as a QR code and as text -> the first code switches it on -> 8 recovery codes, shown once.
     The key and the codes live only in this closure until the next step; nothing is stored in the browser. */
  const tf = { status: null, setup: null, codes: null, codesTitle: '' };
  let styled = false;
  function el(tag, props = {}, children = []) {
    const node = document.createElement(tag);
    for (const [key, value] of Object.entries(props)) { if (key === 'text') node.textContent = value; else node.setAttribute(key, value); }
    for (const child of children) if (child) node.append(child);
    return node;
  }
  const labelled = (label, props) => { const input = el('input', props); return { input, label: el('label', {}, [label, input]) }; };
  // The field for a code from the app: phones offer the number pad and can fill the code in.
  const codeField = (id, label = 'Code from the app') => labelled(label, { id, autocomplete: 'one-time-code', inputmode: 'numeric', pattern: '[0-9 ]*', maxlength: '7', size: '8', spellcheck: 'false' });
  const passwordField = id => labelled('Your password', { id, type: 'password', autocomplete: 'current-password', maxlength: '1024' });
  const say = message => { const note = $('securityTwoFactorNote'); if (note) note.textContent = message || ''; };
  const grouped = secret => String(secret || '').replace(/(.{4})/g, '$1 ').trim();
  function button(label, handler, cls = '') {
    const node = el('button', cls ? { type: 'button', class: cls, text: label } : { type: 'button', text: label });
    node.addEventListener('click', async () => {
      node.disabled = true;
      try { await handler(); } catch (error) { say(error.message); toast(error.message); } finally { node.disabled = false; }
    });
    return node;
  }
  function drawQr(value) {
    const art = el('div', { class: 'twoFactorQr', role: 'img', 'aria-label': 'QR code for your authenticator app. The same key is written below it.' });
    try {
      if (typeof globalThis.qrcode !== 'function') throw new Error('the code drawer is missing');
      globalThis.qrcode.stringToBytes = globalThis.qrcode.stringToBytesFuncs['UTF-8'];
      const code = globalThis.qrcode(0, 'M'); code.addData(value); code.make();
      // The drawing comes from the QR library (shapes only); every text here is set as text.
      art.innerHTML = code.createSvgTag({ cellSize: 4, margin: 4, scalable: true });
    } catch (problem) { art.textContent = 'The QR code could not be drawn (' + problem.message + '). Type the key below into the app instead.'; }
    return art;
  }
  function twoFactorView() {
    const s = tf.status;
    if (!s) return [el('p', { class: 'muted', text: 'Loading…' })];
    if (tf.codes) {
      return [
        el('p', { class: 'notice', text: tf.codesTitle + ' These ' + tf.codes.length + ' recovery codes are shown only now. Each one signs you in once when you do not have your phone. Keep them somewhere safe, not only on that phone.' }),
        el('pre', { 'data-testid': 'two-factor-recovery-codes', tabindex: '0', 'aria-label': 'Your recovery codes', text: tf.codes.join('\n') }),
        el('div', { class: 'toolbar wrap' }, [
          button('Copy codes', async () => { await navigator.clipboard.writeText(tf.codes.join('\n')); say('Copied. Paste them somewhere safe.'); }),
          button('I have saved them', async () => { tf.codes = null; say(''); await loadTwoFactor(); }, 'goodAction')]),
      ];
    }
    if (!s.available) return [el('p', { class: 'muted', text: s.reason || 'Two-factor sign-in cannot be used with this sign-in.' })];
    if (tf.setup) {
      const code = codeField('securityTwoFactorCode', 'Code');
      return [
        el('p', { text: '1. Open your authenticator app, add an account and scan this code. Or type the key below into the app (time-based, 6 digits, 30 seconds).' }),
        drawQr(tf.setup.uri),
        el('p', {}, ['Key: ', el('code', { 'data-testid': 'two-factor-secret', text: grouped(tf.setup.secret) }), ' ',
          button('Copy key', async () => { await navigator.clipboard.writeText(tf.setup.secret); say('Key copied.'); })]),
        el('p', { text: '2. Enter the 6 digits the app shows now. Two-factor sign-in is off until you do; the key is shown only here.' }),
        el('div', { class: 'toolbar wrap' }, [code.label,
          button('Switch on', async () => {
            const answer = await client().confirmTwoFactor({ code: code.input.value });
            tf.setup = null; tf.codes = answer.recovery_codes || []; tf.codesTitle = 'Two-factor sign-in is on.';
            say('Two-factor sign-in is on. Save your recovery codes now.'); await loadTwoFactor();
          }, 'goodAction'),
          button('Cancel', async () => { tf.setup = null; say('Nothing was changed.'); renderTwoFactor(); })]),
      ];
    }
    if (!s.enabled) {
      const password = passwordField('securityTwoFactorPassword');
      return [
        el('p', { class: 'muted', text: 'Off. When it is on, the login page asks for your password and then for a 6-digit code from an authenticator app on your phone (for example Aegis, 2FAS, Google Authenticator, or a password manager that makes such codes). Keys for scripts and reader devices are not affected.' }),
        el('div', { class: 'toolbar wrap' }, [password.label,
          button('Set up two-factor sign-in', async () => {
            if (!password.input.value) throw new Error('Enter your password first.');
            tf.setup = await client().beginTwoFactor({ password: password.input.value });
            say('Scan the code with your authenticator app, then enter the 6 digits it shows.'); renderTwoFactor();
          }, 'goodAction')]),
      ];
    }
    const password = passwordField('securityTwoFactorPassword'), code = codeField('securityTwoFactorCode');
    const recovery = labelled('Recovery code', { id: 'securityTwoFactorRecovery', autocomplete: 'off', autocapitalize: 'characters', spellcheck: 'false', maxlength: '32' });
    const left = Number(s.recovery_codes_left || 0), total = Number(s.recovery_codes_total || 8);
    return [
      el('p', { 'data-testid': 'two-factor-state', text: 'On' + (s.since ? ' since ' + when(s.since) : '') + '. ' + left + ' of ' + total + ' recovery codes are unused.'
        + (left <= 2 ? ' Make new ones soon: without your phone and without a recovery code only the owner can let you in again.' : '') }),
      el('div', { class: 'toolbar wrap' }, [password.label, code.label,
        button('New recovery codes', async () => {
          const answer = await client().regenerateRecoveryCodes({ password: password.input.value, code: code.input.value });
          tf.codes = answer.recovery_codes || []; tf.codesTitle = 'The old recovery codes no longer work.';
          say('New recovery codes made. Save them now.'); await loadTwoFactor();
        }),
        button('Switch off', async () => {
          const given = recovery.input.value.trim() || code.input.value;
          if (!window.confirm('Switch two-factor sign-in off? Your password alone then signs you in, and your recovery codes stop working.')) return;
          await client().disableTwoFactor({ password: password.input.value, code: given });
          say('Two-factor sign-in is off.'); await loadTwoFactor();
        }, 'dangerAction')]),
      el('details', {}, [el('summary', { text: 'No phone at hand? Switch off with a recovery code' }),
        el('div', { class: 'toolbar wrap' }, [recovery.label, el('span', { class: 'muted', text: 'Enter your password above and one recovery code here, then choose Switch off.' })])]),
    ];
  }
  function renderTwoFactor() {
    const box = $('securityTwoFactor');
    if (!box) return;
    if (!styled) {
      styled = true;
      const style = el('style', { text: '.twoFactorQr{width:210px;max-width:100%;margin:8px 0}.twoFactorQr svg{display:block;width:100%;height:auto;background:#fff;border-radius:6px}' });
      document.head.append(style);
    }
    box.replaceChildren(...twoFactorView());
  }
  async function loadTwoFactor() {
    if (!$('securityTwoFactor')) return;
    try { tf.status = await client().getTwoFactor(); }
    catch (error) { tf.status = { available: false, reason: 'Unable to load two-factor sign-in: ' + error.message }; }
    renderTwoFactor();
  }

  /* ---------- 0.6.1 (AUTH-9): handing ownership to an admin ----------
     The owner starts it (password, and code with two-factor); the chosen admin confirms here within 15 minutes. */
  const transfer = { status: null };
  function transferView() {
    const t = transfer.status, me = state.me || {}, pending = t?.pending || null;
    const withCode = !!tf.status?.enabled;
    if (!t) return [];
    if (me.role === 'owner' && !t.available) return [el('p', { class: 'muted', text: t.reason || 'Not available with this sign-in.' })];
    if (pending && pending.yours_to_confirm) {
      const password = passwordField('securityTransferPassword'), code = codeField('securityTransferCode');
      return [
        el('p', { class: 'notice', text: pending.from + ' wants to make you the owner of this AutoSourcarr. The owner manages accounts and the sign-in settings; ' + pending.from + ' becomes an admin. Every account is signed out on every device when you confirm, and the automatic admin token is replaced (scripts that use it need the new one from Settings → Keys). About ' + Math.max(1, Math.ceil(Number(pending.expires_in_seconds || 0) / 60)) + ' minutes are left.' }),
        el('div', { class: 'toolbar wrap' }, [password.label, withCode ? code.label : null,
          button('Become owner', async () => {
            await client().confirmOwnerTransfer({ password: password.input.value, code: withCode ? code.input.value : '' });
            toast('You are the owner now. Sign in again. The automatic admin token was replaced: scripts that use it need the new one from Settings → Keys.'); location.href = '/login';
          }, 'goodAction'),
          button('Decline', async () => { await client().cancelOwnerTransfer(); toast('Declined. Nothing was changed.'); await loadOwnerTransfer(); })]),
      ];
    }
    if (me.role !== 'owner') return [];
    if (pending) {
      return [
        el('p', { class: 'notice', text: 'Waiting for ' + pending.to + ' to confirm. They sign in as ' + pending.to + ', open Settings → Security and confirm with their password within about ' + Math.max(1, Math.ceil(Number(pending.expires_in_seconds || 0) / 60)) + ' minutes. Nothing changes before that.' }),
        el('div', { class: 'toolbar wrap' }, [
          button('Check again', loadOwnerTransfer),
          button('Withdraw', async () => { await client().cancelOwnerTransfer(); toast('Withdrawn. Nothing was changed.'); await loadOwnerTransfer(); })]),
      ];
    }
    const admins = state.accounts.filter(account => account.role === 'admin' && account.has_password);
    const intro = el('p', { class: 'muted', text: 'Makes one of the admins the owner. You become an admin. They confirm with their own password within 15 minutes; then every account is signed out on every device. The automatic admin token is replaced at that moment (scripts that use it need the new one, which only the new owner can read); API keys keep working. The security log records both steps.' });
    if (!admins.length) return [intro, el('p', { class: 'muted', text: 'There is no admin account with a password yet. Add one under Accounts first.' })];
    const select = el('select', { id: 'securityTransferTarget' }, admins.map(account => el('option', { value: account.id, text: account.name })));
    const password = passwordField('securityTransferPassword'), code = codeField('securityTransferCode');
    return [intro,
      el('div', { class: 'toolbar wrap' }, [el('label', {}, ['New owner', select]), password.label, withCode ? code.label : null,
        button('Start handover', async () => {
          const target = admins.find(account => account.id === select.value) || admins[0];
          if (!window.confirm('Hand ownership of this AutoSourcarr to ' + target.name + '? It happens when they confirm. You then become an admin and only they can hand it back.')) return;
          await client().startOwnerTransfer({ account_id: target.id, password: password.input.value, code: withCode ? code.input.value : '' });
          toast('Started. ' + target.name + ' has 15 minutes to confirm.'); await loadOwnerTransfer();
        }, 'dangerAction')]),
    ];
  }
  async function loadOwnerTransfer() {
    const panel = $('securityOwnerTransferPanel'), box = $('securityOwnerTransfer');
    if (!panel || !box) return;
    // Only an account that signed in with its password can take part (not a key or the admin token).
    if (!['session', 'basic', 'external'].includes(state.me?.via) || !['owner', 'admin'].includes(state.me?.role)) { panel.hidden = true; return; }
    try { transfer.status = await client().getOwnerTransfer(); }
    catch (error) { transfer.status = { available: false, reason: 'Unable to load: ' + error.message, pending: null }; }
    const view = transferView();
    panel.hidden = view.length === 0;
    box.replaceChildren(...view);
  }

  function bind() {
    if (!$('settingsSecurityPane')) return;
    $('securityRefresh').onclick = () => loadSecurityPane(true);
    $('securityShowToken').onclick = () => { state.shown = !state.shown; renderToken(); };
    $('securityEventKind').onchange = loadEvents;
    $('securitySignOut').onclick = async () => { try { await globalThis.AutoSourcarrInstall?.signOutDevice?.(); await client().logout(); } finally { location.href = '/login'; } }; // 0.6.1: this device's push ends with the sign-out
    $('securityRegenerateToken').onclick = async () => {
      if (!window.confirm('Replace the admin token? Scripts using the old token stop working at once.')) return;
      try { state.token = (await client().regenerateAdminToken()).admin_token || ''; state.shown = true; renderToken(); } catch (error) { toast(error.message); }
    };
    // 0.6.0 (AUTH_FALLBACK_METHOD=forms): the owner, signed in through the sign-in portal, sets the login-page password.
    $('securitySetOwnPassword').onclick = async () => {
      const password = $('securityOwnPasswordValue').value;
      if (!password) { toast('Enter the new password.'); return; }
      try {
        await client().changePassword({ password });
        $('securityOwnPasswordValue').value = ''; toast('Password saved. Use it with your name on the login page at the direct address.');
      } catch (error) { toast(error.message); }
    };
    $('securityCreateKey').onclick = async () => {
      const [kind, role] = $('securityKeyKind').value.split(':');
      const name = $('securityKeyName').value.trim();
      if (!name) { toast('Give the key a name, for example the device it is for.'); return; }
      try {
        const key = await client().createKey({ name, kind, role: role || (kind === 'reader' ? 'reader' : 'admin') });
        const note = $('securityNewKey'); note.hidden = false;
        note.innerHTML = `Key <b>${text(key.name)}</b> created. Copy it now; it is not shown again: <code>${text(key.secret)}</code>`;
        await showReaderCodes(note, kind === 'reader' ? String(key.secret || '') : '');
        $('securityKeyName').value = ''; await loadSecurityPane(true);
      } catch (error) { toast(error.message); }
    };
    $('securityCreateUser').onclick = async () => {
      const username = $('securityUserName').value.trim(), password = $('securityUserPassword').value;
      try {
        await client().createAccount({ username, password, role: $('securityUserRole').value });
        $('securityUserName').value = ''; $('securityUserPassword').value = ''; await loadSecurityPane(true);
      } catch (error) { toast(error.message); }
    };
  }
  if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', bind); else bind();
})();
