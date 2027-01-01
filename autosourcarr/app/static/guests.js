/* Settings > Security > Guests (0.6.2, GST-1/GST-2; invite only): the admin makes an invite per person or device and
   gives its one-time link out as a link or QR code; lists and revokes invites and guest devices.
   Everything goes through the generated /api/v1 client (apiV1 from app.js). A link's code is shown once and lives only
   in this closure; nothing is stored in the browser. Every text is set as text (device names come from guests). */
(() => {
  const $ = id => document.getElementById(id);
  const client = () => apiV1({ timeoutMs: 8000, noMutationRefresh: true, cache: 'no-store' });
  const when = seconds => seconds ? new Date(seconds * 1000).toLocaleString() : 'never';
  const state = { data: null, fresh: null, base: '' };
  let styled = false;

  function el(tag, props = {}, children = []) {
    const node = document.createElement(tag);
    for (const [key, value] of Object.entries(props)) { if (key === 'text') node.textContent = value; else node.setAttribute(key, value); }
    for (const child of children) if (child) node.append(child);
    return node;
  }
  const say = message => { const note = $('securityGuestsNote'); if (note) note.textContent = message || ''; };
  function button(label, handler, cls = '') {
    const node = el('button', cls ? { type: 'button', class: cls, text: label } : { type: 'button', text: label });
    node.addEventListener('click', async () => {
      node.disabled = true;
      try { await handler(); } catch (error) { say(error.message); toast(error.message); } finally { node.disabled = false; }
    });
    return node;
  }
  function drawQr(value) {
    const art = el('div', { class: 'guestInviteQr', role: 'img', 'aria-label': 'QR code of the invite link. The same link is written next to it.' });
    try {
      if (typeof globalThis.qrcode !== 'function') throw new Error('the code drawer is missing');
      globalThis.qrcode.stringToBytes = globalThis.qrcode.stringToBytesFuncs['UTF-8'];
      const code = globalThis.qrcode(0, 'M'); code.addData(value); code.make();
      // The drawing comes from the QR library (shapes only); every text here is set as text.
      art.innerHTML = code.createSvgTag({ cellSize: 4, margin: 4, scalable: true });
    } catch (problem) { art.textContent = 'The QR code could not be drawn (' + problem.message + '). Send the link instead.'; }
    return art;
  }
  // The address a guest opens: the login page's address. Behind a sign-in portal that is the direct (LAN) address, not this one.
  const baseAddress = () => (state.base || location.origin).trim().replace(/\/+$/, '');
  const fullLink = () => state.fresh ? baseAddress() + state.fresh.path : '';

  function table(headers, rows) {
    return el('table', { class: 'dataTable' }, [
      el('thead', {}, [el('tr', {}, headers.map(text => el('th', { text })))]),
      el('tbody', {}, rows.map(cells => el('tr', {}, cells.map(cell => cell instanceof Node ? el('td', {}, [cell]) : el('td', { text: String(cell ?? '') })))))]);
  }

  function view() {
    const d = state.data;
    if (!d) return [el('p', { class: 'muted', text: 'Loading…' })];
    if (d.error) return [el('p', { class: 'muted', text: d.error })];
    const on = d.mode === 'invite', usable = d.invites_work !== 'none';
    const parts = [];
    parts.push(el('p', { 'data-testid': 'guests-mode', text: on
      ? 'Guest access is on (by invite). A guest device that is not used for ' + d.idle_days + ' days is removed and needs a new link.'
      : 'Guest access is off. The owner switches it on under Settings → Application settings → Security (GUEST_ACCESS = invite). Nobody can become a guest by themselves: there is no guest button on the login page.' }));
    if (d.sign_in === 'external') parts.push(el('p', { class: 'muted', text: 'Sign-in goes through your portal: its guests are the members of ' + (d.portal_guest_groups ? 'the group ' + d.portal_guest_groups : 'AUTH_GUEST_GROUPS (not set)')
      + ', named by the portal. ' + (usable ? 'An invite link works only at the address that shows the AutoSourcarr login page (the direct address, AUTH_FALLBACK_METHOD=forms); enter that address below.' : 'Invite links need the AutoSourcarr login page (AUTH_FALLBACK_METHOD=forms).') }));
    else if (!usable) parts.push(el('p', { class: 'muted', text: 'Invite links need the AutoSourcarr login page (AUTH_METHOD=forms). With the browser sign-in window (basic) there are no guest invites.' }));
    parts.push(el('p', { class: 'muted', text: 'Guests get their own pages: the catalogue, entries and chapter lists, a page to ask for titles and one for what they sent. What they ask for or mark as incorrect waits for you under Activity → Requests and Activity → Reports; they change nothing themselves, and a guest never gets a reader key for Mihon by themselves: make a reader key for them under Keys.' }));
    if (on && usable) {
      const label = el('input', { id: 'securityGuestLabel', maxlength: '64', placeholder: 'Who it is for: Sam, Sam’s tablet…' });
      const base = el('input', { id: 'securityGuestBase', maxlength: '300', value: baseAddress(), spellcheck: 'false', autocomplete: 'off' });
      // The link text follows while typing; the QR code is drawn again when the field is left.
      base.addEventListener('input', () => { state.base = base.value; const out = $('securityGuestLink'); if (out) out.textContent = fullLink(); });
      base.addEventListener('change', () => { if (state.fresh) render(); });
      parts.push(el('div', { class: 'toolbar wrap' }, [el('label', {}, ['For', label]), el('label', {}, ['Address guests open', base]),
        button('Make invite', async () => {
          const name = label.value.trim();
          if (!name) throw new Error('Say who the invite is for.');
          const made = await client().createGuestInvite({ label: name });
          state.fresh = { label: made.label, path: made.link.path, days: made.link.valid_days };
          say('Invite made for ' + made.label + '. Give them the link or the QR code now; it is not shown again.'); await load();
        }, 'goodAction')]));
    }
    if (state.fresh) {
      const link = fullLink();
      parts.push(el('div', { class: 'notice', 'data-testid': 'guest-invite-link' }, [
        el('p', { text: 'Link for ' + state.fresh.label + '. It works once, for ' + state.fresh.days + ' days, and is shown only now. The guest opens it on the device that should become a guest.' }),
        drawQr(link),
        el('p', {}, [el('code', { id: 'securityGuestLink', text: link })]),
        el('div', { class: 'toolbar wrap' }, [
          button('Copy link', async () => { await navigator.clipboard.writeText(fullLink()); say('Link copied.'); }),
          button('Done', async () => { state.fresh = null; say(''); render(); })])]));
    }
    const invites = d.invites || [], devices = d.devices || [];
    parts.push(el('h4', { text: 'Invites' }));
    parts.push(invites.length ? table(['For', 'Devices', 'Unused link', 'Made', ''], invites.map(invite => [
      invite.label, invite.devices + ' of ' + d.max_devices_per_invite, invite.link_pending ? 'until ' + when(invite.link_expires) : 'none', when(invite.created) + (invite.created_by ? ' by ' + invite.created_by : ''),
      el('span', {}, [
        on && usable ? button('New link', async () => {
          const made = await client().renewGuestInviteLink(invite.id);
          state.fresh = { label: invite.label, path: made.link.path, days: made.link.valid_days };
          say('New link for ' + invite.label + '. An older unused link of this invite no longer works.'); await load();
        }) : null, ' ',
        button('Revoke', async () => {
          if (!window.confirm('Revoke the invite for ' + invite.label + '? Its link and its ' + invite.devices + (Number(invite.devices) === 1 ? ' device stops' : ' devices stop') + ' working at once.')) return;
          await client().revokeGuestInvite(invite.id);
          if (state.fresh?.label === invite.label) state.fresh = null;
          say('Revoked.'); await load();
        }, 'dangerAction')])])) : el('p', { class: 'muted', text: 'No invites.' }));
    parts.push(el('h4', { text: 'Guest devices' }));
    parts.push(devices.length ? table(['Guest', 'Device', 'Added', 'Last used', 'Expires', ''], devices.map(device => [
      device.label, device.name, when(device.created), when(device.last_used), when(device.expires),
      button('Revoke', async () => {
        if (!window.confirm('Revoke this device of ' + device.label + '? It stops working at once; the invite and its other devices stay.')) return;
        await client().revokeGuestDevice(device.id); say('Revoked.'); await load();
      }, 'dangerAction')])) : el('p', { class: 'muted', text: 'No guest devices.' }));
    return parts;
  }

  function render() {
    const box = $('securityGuests');
    if (!box) return;
    if (!styled) {
      styled = true;
      document.head.append(el('style', { text: '.guestInviteQr{width:210px;max-width:100%;margin:8px 0}.guestInviteQr svg{display:block;width:100%;height:auto;background:#fff;border-radius:6px}#securityGuestLink{word-break:break-all}' }));
    }
    box.replaceChildren(...view());
  }

  async function load() {
    if (!$('securityGuests')) return;
    try { state.data = await client().getGuests(); }
    catch (error) { state.data = { error: 'Unable to load guest access: ' + error.message }; }
    render();
  }
  window.loadGuestsPanel = load;
})();
