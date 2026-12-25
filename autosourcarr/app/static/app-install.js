/* AutoSourcarr as an installed app (0.6.1, UI-15) and the browser side of web push (SET-11).
   - Settings > Customization > "Install as an app": an Install button where the browser offers one (Chrome, Edge,
     Samsung Internet), the two steps for iPhone and iPad (which have no such button), and the check that the page is
     open over HTTPS. All of it is hidden when the app already runs installed.
   - The service worker (/service-worker.js) is registered only when it is needed: when the app runs installed, when
     this browser already has it, or when push is switched on for this device. It keeps no copy of any page or data.
   - The push helpers (subscribe, the current subscription, unsubscribe) are used by notifications.js.
   The first part is plain logic without the page (also loaded by autosourcarr/tests/ui_v061_install_push.js).
   Depends on api and toast (app.js) only at call time. */
(function(global){
  'use strict';
  const WORKER='/service-worker.js';

  /* Which kind of device this is, from the User-Agent. An iPad says "Macintosh" and is told apart by its touch screen. */
  function platform(userAgent,maxTouchPoints){
    const ua=String(userAgent||''),touch=Number(maxTouchPoints)||0;
    const ios=/iPhone|iPad|iPod/.test(ua)||(/Macintosh/.test(ua)&&touch>1);
    return {ios,android:/Android/.test(ua),safari:ios&&!/CriOS|FxiOS|EdgiOS|OPiOS/.test(ua)};
  }
  /* Running from the home screen (no browser bar): the display mode, or the older flag of iPhone and iPad. */
  function isStandalone(win){
    try{
      if(win?.navigator?.standalone===true)return true;
      return ['standalone','fullscreen','minimal-ui'].some(mode=>win?.matchMedia?.(`(display-mode: ${mode})`)?.matches===true);
    }catch(_){return false;}
  }
  const loopbackHost=host=>/^(localhost|127(\.\d+){3}|\[?::1\]?)$/i.test(String(host||''))||/\.localhost$/i.test(String(host||''));

  /* UI-15: can this be installed, can push work? Two facts in plain words: the page that is open (the browser only
     allows both on https, or on the computer itself), and the public address AutoSourcarr is told it has.
     input: {secure, protocol, host, publicAddress}; publicAddress '' or a loopback address counts as not set. */
  function httpsCheck(input){
    const secure=input?.secure===true,protocol=String(input?.protocol||''),host=String(input?.host||'');
    const lines=[];
    let page=true;
    if(input&&'secure' in input){
      page=secure;
      if(secure)lines.push({ok:true,text:protocol==='https:'?'This page is open over HTTPS: the browser allows installing and push notifications here.'
        :'This page is open on this computer itself, which the browser treats as secure. A phone needs the https address.'});
      else lines.push({ok:false,text:`This page is open at http://${host}, which is not a secure address: the browser offers neither installing nor push notifications here. Open AutoSourcarr at its https address.`});
    }
    const raw=String(input?.publicAddress||'').trim();
    let parsed=null;try{parsed=raw?new URL(raw):null;}catch(_){parsed=null;}
    const set=!!parsed&&['http:','https:'].includes(parsed.protocol)&&!loopbackHost(parsed.hostname);
    const https=set&&parsed.protocol==='https:';
    if(!set)lines.push({ok:false,text:'No public address is set (AUTOSOURCARR_PUBLIC_URL). Installing the app on a phone and push notifications need the https address you open AutoSourcarr at.'});
    else if(!https)lines.push({ok:false,text:`The public address ${parsed.origin} uses http. Phones only install an app and allow push notifications from an https address: put AutoSourcarr behind a reverse proxy with a certificate and enter the https address.`});
    else lines.push({ok:true,text:`The public address ${parsed.origin} uses https: installing the app and push notifications can work there.`});
    return {ok:page&&https,page,publicSet:set,publicHttps:https,lines};
  }

  /* What the Install panel shows. input: {standalone, secure, prompt (the browser offered to install), ios, safari, android} */
  function installView(input){
    if(input?.standalone)return {mode:'installed',hidden:true,text:'AutoSourcarr runs as an installed app on this device.',steps:[]};
    if(!input?.secure)return {mode:'insecure',hidden:false,text:'Installing needs HTTPS. Open AutoSourcarr at its https address, then come back here.',steps:[]};
    if(input?.prompt)return {mode:'prompt',hidden:false,text:'Add AutoSourcarr to this device: it opens full-screen with its own icon, like an app. No app store and no extra service.',steps:[]};
    if(input?.ios)return {mode:'ios',hidden:false,text:'On iPhone and iPad you add the app yourself, in two steps:',
      steps:[input.safari?'Tap the Share button (the square with an arrow) in Safari\'s toolbar.':'Tap the Share button (the square with an arrow) of your browser.','Choose "Add to Home Screen", then "Add".']};
    return {mode:'manual',hidden:false,text:'This browser did not offer to install (it may already be installed, or the browser has no install button).',
      steps:[input?.android?'Open the browser menu (⋮) and choose "Install app" or "Add to Home screen".':'In Chrome or Edge: the install icon at the right end of the address bar, or the menu, "Install AutoSourcarr". In Safari on a Mac: File, "Add to Dock". Firefox on a computer cannot install web apps.']};
  }

  /* What "This device" on the Notifications tab says and offers.
     input: {enabled, keyProblem, secure, host, worker, push, notification (the three browser features), permission,
     ios, standalone, subscribed (this browser is one of the user's devices)} */
  function pushView(input){
    const view=(state,text,extra)=>({state,text,canEnable:false,canDisable:false,...extra});
    if(!input?.enabled)return view('off','Push notifications are switched off for this AutoSourcarr (PUSH_ENABLED under Application settings).');
    if(!input.secure)return view('insecure',`Needs HTTPS: this page is open at http://${input.host||'this address'}, and browsers only allow push notifications on an https address.`);
    if(input.ios&&!input.standalone)return view('ios-install','On iPhone and iPad, install the app first: tap Share, then "Add to Home Screen", open AutoSourcarr from the home screen and enable notifications there. (iOS only allows push for installed web apps, from iOS 16.4.)');
    if(!input.worker||!input.push||!input.notification)return view('unsupported',input.ios?'This iPhone or iPad does not support push for web apps. It needs iOS or iPadOS 16.4 or newer.':'Push notifications are not supported in this browser.');
    if(input.keyProblem)return view('error',String(input.keyProblem));
    if(input.permission==='denied')return view('blocked','Notifications are blocked for AutoSourcarr in the browser settings. Allow them there (the icon next to the address, or the notification settings of the installed app), then press Refresh.',{canDisable:!!input.subscribed});
    if(input.subscribed&&input.permission==='granted')return view('on','This device gets your notifications.',{canDisable:true});
    return view('ready','This device does not get notifications yet.',{canEnable:true});
  }

  /* The public key as the browser wants it (bytes), from the base64url text the server sends. */
  function keyBytes(text){
    const clean=String(text||'').replace(/-/g,'+').replace(/_/g,'/'),padded=clean+'='.repeat((4-clean.length%4)%4);
    const raw=global.atob(padded),bytes=new Uint8Array(raw.length);
    for(let i=0;i<raw.length;i++)bytes[i]=raw.charCodeAt(i);
    return bytes;
  }
  function sameKey(buffer,text){
    if(!buffer)return false;
    const have=new Uint8Array(buffer);let want;try{want=keyBytes(text);}catch(_){return false;}
    return have.length===want.length&&have.every((value,index)=>value===want[index]);
  }
  /* Only a path of this app: "/#/activity". Anything else opens the start page. */
  function appPath(value){
    const path=typeof value==='string'?value:'';
    // A browser drops tabs and line breaks from an address ("/<tab>/host" would become "//host"): refused, and the
    // result must still be on one origin after the browser's own parsing.
    if(!path.startsWith('/')||path.startsWith('//')||path.includes('\\')||path.length>512||/[\u0000-\u0020\u007f]/.test(path))return '/';
    try{const base='https://app.invalid',url=new URL(path,base);return url.origin===base?url.pathname+url.search+url.hash:'/';}catch(_){return '/';}
  }
  /* What to do with a push subscription this browser still has, when the app starts. The note kept with it is
     "<profile>:<device id>:<day>": who enabled it here (an opaque tag from the server), which device, when last told.
     - "foreign": enabled by someone else in this browser, or nobody knows by whom: it is ended here, the user who is
       signed in now does not inherit it;
     - "removed": the server no longer has the device (signed out, revoked by the owner, new password): ended here too,
       so it shows as "not enabled" and can be enabled again;
     - "fresh": told today; "send": tell the server what the browser has now (once a day, or the address changed). */
  function syncDecision(last,profile,id,day,listed){
    const parts=String(last||'').split(':');
    if(!profile||parts.length!==3||parts[0]!==profile)return 'foreign';
    if(!(listed||[]).includes(parts[1]))return 'removed';
    return parts[1]===id&&parts[2]===day?'fresh':'send';
  }
  /* The id the server gives a device: the first 16 hex digits of the SHA-256 of its push address. */
  async function deviceId(endpoint){
    const digest=await global.crypto.subtle.digest('SHA-256',new TextEncoder().encode(String(endpoint)));
    return [...new Uint8Array(digest)].map(value=>value.toString(16).padStart(2,'0')).join('').slice(0,16);
  }

  const logic={WORKER,platform,isStandalone,httpsCheck,installView,pushView,keyBytes,sameKey,appPath,deviceId,loopbackHost,syncDecision};
  if(typeof module==='object'&&module.exports){module.exports=logic;if(typeof document==='undefined')return;}

  /* ---- the page ---- */
  const nav=global.navigator||{},doc=global.document;
  const $=id=>doc?.getElementById(id);
  const here=()=>platform(nav.userAgent,nav.maxTouchPoints);
  const supported=()=>({worker:'serviceWorker' in nav,push:'PushManager' in global,notification:'Notification' in global});
  const state={prompt:null,installed:false};

  async function registration(){
    if(!('serviceWorker' in nav)||!global.isSecureContext)return null;
    try{return await nav.serviceWorker.getRegistration('/')||null;}catch(_){return null;}
  }
  /* updateViaCache "none": the worker script and anything it imports are always asked from the server. */
  async function registerWorker(){
    if(!('serviceWorker' in nav)||!global.isSecureContext)throw new Error('This browser cannot run the notification worker here.');
    const found=await nav.serviceWorker.register(WORKER,{scope:'/',updateViaCache:'none'});
    await nav.serviceWorker.ready;
    return found;
  }
  /* PUSH_ENABLED was switched off: the worker goes (the server also hands out a worker that removes itself). */
  async function removeWorker(){
    const found=await registration();
    if(found)try{await found.unregister();}catch(_){/* gone already */}
  }
  async function currentSubscription(){
    const found=await registration();
    if(!found?.pushManager)return null;
    try{return await found.pushManager.getSubscription();}catch(_){return null;}
  }
  /* Subscribes this browser with the server's public key. A subscription made for another key (the keys were
     replaced) cannot be used any more: it is dropped and made anew. The permission must already be granted. */
  async function subscribe(publicKey){
    const found=await registerWorker();
    let subscription=await found.pushManager.getSubscription();
    if(subscription&&!sameKey(subscription.options?.applicationServerKey,publicKey)){try{await subscription.unsubscribe();}catch(_){/* replaced below */}subscription=null;}
    subscription||=await found.pushManager.subscribe({userVisibleOnly:true,applicationServerKey:keyBytes(publicKey)});
    return subscription;
  }
  async function unsubscribe(){
    const subscription=await currentSubscription();
    if(!subscription)return null;
    const endpoint=subscription.endpoint;
    try{await subscription.unsubscribe();}catch(_){/* the server entry is removed anyway */}
    return endpoint;
  }
  const SYNCED='autosourcarr.push.synced',today=()=>new Date().toISOString().slice(0,10);
  const readSynced=()=>{try{return global.localStorage?.getItem(SYNCED)||'';}catch(_){return '';}};
  const writeSynced=value=>{try{if(value)global.localStorage?.setItem(SYNCED,value);else global.localStorage?.removeItem(SYNCED);}catch(_){/* private mode */}};
  /* Called when this browser was enabled for the signed-in user (profile: the tag in the push overview). */
  function markSynced(profile,id){if(profile&&id)writeSynced(`${profile}:${id}:${today()}`);}
  const quiet={noMutationRefresh:true,suppressClientError:true,timeoutMs:15000};
  /* A browser may replace a subscription on its own (new address, same permission). Once a day, and whenever the
     address changed, an enabled device tells the server what it has now, so it keeps receiving. A subscription that
     another user of this browser enabled, or that the server no longer has, is ended instead. Quiet on failure. */
  async function refreshSubscription(){
    try{
      if(!global.isSecureContext||typeof global.api!=='function')return;
      const subscription=await currentSubscription();
      if(!subscription)return;
      const overview=await global.api('/api/v1/push',{...quiet,cache:'no-store'});
      if(overview?.enabled===false){await removeWorker();return;}
      const profile=String(overview?.profile||'');if(!profile)return;
      const id=await deviceId(subscription.endpoint),last=readSynced();
      const decision=syncDecision(last,profile,id,today(),(overview.devices||[]).map(device=>device.id));
      if(decision==='fresh')return;
      if(decision!=='send'){try{await subscription.unsubscribe();}catch(_){/* gone already */}writeSynced('');return;}
      let current=subscription;
      if(overview.public_key&&!sameKey(subscription.options?.applicationServerKey,overview.public_key))current=await subscribe(overview.public_key);
      await global.api('/api/v1/push/subscriptions',{...quiet,method:'POST',body:JSON.stringify(current.toJSON())});
      const now=await deviceId(current.endpoint),before=last.split(':')[1];
      if(before&&before!==now)await global.api('/api/v1/push/subscriptions/'+encodeURIComponent(before),{...quiet,method:'DELETE'}).catch(()=>{});
      markSynced(profile,now);
    }catch(_){/* not an admin, offline, or push switched off: nothing to keep in step */}
  }
  /* Before signing out: this browser stops receiving and the server forgets the device, so a shared computer does
     not keep showing the notifications of whoever signed out. Never stops the sign-out itself. */
  async function signOutDevice(){
    try{
      const subscription=await currentSubscription();
      writeSynced('');
      if(!subscription)return;
      const id=await deviceId(subscription.endpoint);
      try{await subscription.unsubscribe();}catch(_){/* the server entry is removed anyway */}
      if(typeof global.api==='function')await global.api('/api/v1/push/subscriptions/'+encodeURIComponent(id),{...quiet,method:'DELETE',timeoutMs:5000}).catch(()=>{});
    }catch(_){/* signing out goes on */}
  }

  function render(){
    const panel=$('appInstallPanel');if(!panel)return;
    const device=here(),view=installView({standalone:isStandalone(global)||state.installed,secure:global.isSecureContext===true,prompt:!!state.prompt,...device});
    panel.hidden=view.hidden;
    if(view.hidden)return;
    $('appInstallState').textContent=view.text;
    const button=$('appInstallButton');button.hidden=view.mode!=='prompt';
    const steps=$('appInstallSteps');steps.hidden=!view.steps.length;
    steps.replaceChildren(...view.steps.map(text=>{const item=doc.createElement('li');item.textContent=text;return item;}));
    // The public address is known to admins only (the push overview); without it the page's own state is still said.
    const check=httpsCheck({secure:global.isSecureContext===true,protocol:global.location?.protocol,host:global.location?.host,publicAddress:state.publicAddress||''});
    const list=$('appInstallCheck');
    list.replaceChildren(...check.lines.filter((line,index)=>index===0||state.publicKnown).map(line=>{
      const item=doc.createElement('li');item.textContent=(line.ok?'✓ ':'✗ ')+line.text;return item;}));
  }
  async function install(){
    const prompt=state.prompt;if(!prompt)return;
    state.prompt=null;
    try{prompt.prompt();const choice=await prompt.userChoice;if(choice?.outcome==='accepted')state.installed=true;}
    catch(error){global.toast?.('The browser did not install the app: '+(error?.message||'unknown reason'));}
    render();
  }
  /* The install panel also says what the server knows about its public address; only admins can read that. */
  async function loadPublicAddress(){
    if(state.publicKnown||typeof global.api!=='function')return;
    try{
      const data=await global.api('/api/v1/push',{noMutationRefresh:true,suppressClientError:true,cache:'no-store',timeoutMs:15000});
      state.publicAddress=String(data?.install?.public_address||'');state.publicKnown=true;render();
    }catch(_){/* a guest: the page's own state is enough */}
  }
  function openFromNotification(url){
    const path=appPath(url),hash=path.indexOf('#');
    if(hash>=0&&path.slice(0,hash)===(global.location.pathname||'/'))global.location.hash=path.slice(hash);
    else global.location.assign(path);
  }

  global.AutoSourcarrInstall={...logic,supported,here,registration,registerWorker,removeWorker,currentSubscription,subscribe,unsubscribe,refreshSubscription,markSynced,signOutDevice,render,loadPublicAddress};
  if(!doc)return;
  // Chrome, Edge and Samsung Internet announce that the app can be installed; the offer is kept for the button.
  global.addEventListener?.('beforeinstallprompt',event=>{event.preventDefault();state.prompt=event;render();});
  global.addEventListener?.('appinstalled',()=>{state.prompt=null;state.installed=true;render();});
  if('serviceWorker' in nav)nav.serviceWorker.addEventListener?.('message',event=>{if(event.data?.type==='autosourcarr-open')openFromNotification(event.data.url);});
  function bind(){
    const button=$('appInstallButton');if(button)button.onclick=install;
    // The bar of the installed app and of a phone's browser takes the colour of the app's own top bar (light or dark).
    try{
      const chrome=global.getComputedStyle?.(doc.documentElement).getPropertyValue('--chrome').trim(),meta=doc.querySelector('meta[name=theme-color]');
      if(meta&&/^#[0-9a-f]{6}$/i.test(chrome||''))meta.setAttribute('content',chrome);
    }catch(_){/* the page keeps the default colour */}
    const panel=$('appInstallPanel');
    if(panel){
      render();
      // The public address is asked for once, when the panel is first on screen (not at every start of the app).
      if(typeof global.IntersectionObserver==='function'){
        const seen=new global.IntersectionObserver(entries=>{if(entries.some(entry=>entry.isIntersecting)){seen.disconnect();loadPublicAddress();}});
        seen.observe(panel);
      }else panel.addEventListener('toggle',()=>{if(panel.open)loadPublicAddress();});
    }
    // Only the app page takes part (it has the panel): the setup and login pages load this file for its checks alone.
    if(!panel||!global.isSecureContext||!('serviceWorker' in nav))return;
    global.setTimeout?.(async()=>{
      // Keeps an existing worker current, and gives the installed app its "not reachable" notice.
      try{if(isStandalone(global)||await registration())await registerWorker();}catch(_){/* push switched off, or the browser refused */}
      refreshSubscription();
    },4000);
  }
  if(doc.readyState==='loading')doc.addEventListener('DOMContentLoaded',bind);else bind();
})(typeof globalThis==='object'?globalThis:this);
