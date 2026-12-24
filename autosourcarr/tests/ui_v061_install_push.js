// 0.6.1 installed app (UI-15) and web push in the browser (SET-11 part 2): the logic of app-install.js (device kind,
// the HTTPS check, what the Install panel and "This device" say in every state), the Install panel driven with a small
// stand-in page, the service worker run with a stand-in browser (push, tap, page load, no stored copies), and the page
// parts (manifest link, panels, script order, search words, the setup step). No browser and no phone needed.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static');
const read=name=>fs.readFileSync(path.join(root,name),'utf8');
const L=require(path.join(root,'app-install.js')),N=require(path.join(root,'notifications.js'));
const html=read('index.html'),setupHtml=read('setup.html'),setupPage=read('setup-page.js'),worker=read('service-worker.js'),installSource=read('app-install.js'),notifications=read('notifications.js');
const UA={
  android:'Mozilla/5.0 (Linux; Android 16; Pixel 9) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Mobile Safari/537.36',
  iphone:'Mozilla/5.0 (iPhone; CPU iPhone OS 19_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.2 Mobile/15E148 Safari/604.1',
  iphoneChrome:'Mozilla/5.0 (iPhone; CPU iPhone OS 19_2 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) CriOS/143.0 Mobile/15E148 Safari/604.1',
  ipad:'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/19.2 Safari/605.1.15',
  windows:'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/143.0.0.0 Safari/537.36',
};

// 1. Device kind. An iPad says "Macintosh" and is known by its touch screen; a Mac has none.
assert.deepEqual(L.platform(UA.android,5),{ios:false,android:true,safari:false});
assert.deepEqual(L.platform(UA.iphone,5),{ios:true,android:false,safari:true});
assert.deepEqual(L.platform(UA.iphoneChrome,5),{ios:true,android:false,safari:false});
assert.deepEqual(L.platform(UA.ipad,5),{ios:true,android:false,safari:true});
assert.deepEqual(L.platform(UA.ipad,0),{ios:false,android:false,safari:false});
assert.deepEqual(L.platform(UA.windows,0),{ios:false,android:false,safari:false});
assert.equal(L.isStandalone({matchMedia:q=>({matches:q==='(display-mode: standalone)'})}),true);
assert.equal(L.isStandalone({navigator:{standalone:true}}),true,'the older flag of iPhone and iPad');
assert.equal(L.isStandalone({matchMedia:()=>({matches:false}),navigator:{}}),false);
assert.equal(L.isStandalone({matchMedia(){throw new Error('no');}}),false);

// 2. The HTTPS check (UI-15): the open page, and the public address, each in plain words.
let check=L.httpsCheck({secure:false,protocol:'http:',host:'192.168.1.10:8282',publicAddress:''});
assert.deepEqual([check.ok,check.page,check.publicSet,check.publicHttps],[false,false,false,false]);
assert.match(check.lines[0].text,/^This page is open at http:\/\/192\.168\.1\.10:8282, which is not a secure address/);
assert.match(check.lines[1].text,/^No public address is set \(AUTOSOURCARR_PUBLIC_URL\)/);
check=L.httpsCheck({secure:true,protocol:'https:',host:'manga.example.org',publicAddress:'http://manga.example.org'});
assert.deepEqual([check.ok,check.page,check.publicSet,check.publicHttps],[false,true,true,false]);
assert.match(check.lines[1].text,/^The public address http:\/\/manga\.example\.org uses http\. Phones only install an app and allow push notifications from an https address/);
check=L.httpsCheck({secure:true,protocol:'https:',host:'manga.example.org',publicAddress:'https://manga.example.org/app'});
assert.deepEqual([check.ok,check.lines.map(line=>line.ok)],[true,[true,true]]);
assert.match(check.lines[0].text,/^This page is open over HTTPS/);assert.match(check.lines[1].text,/^The public address https:\/\/manga\.example\.org uses https/);
// On the computer itself the browser is content, but a phone is not: the built-in default address counts as not set.
check=L.httpsCheck({secure:true,protocol:'http:',host:'localhost:8282',publicAddress:'http://127.0.0.1:8282'});
assert.deepEqual([check.ok,check.page,check.publicSet],[false,true,false]);assert.match(check.lines[0].text,/on this computer itself/);
for(const bad of ['nonsense','ftp://x.example.org','https://localhost','http://[::1]:8282'])assert.equal(L.httpsCheck({publicAddress:bad}).publicHttps,false,bad);
assert.equal(L.httpsCheck({publicAddress:'https://manga.example.org'}).lines.length,1,'without a page (the server side) only the address is judged');

// 3. The Install panel: hidden when installed; a button where the browser offers one; two steps on iPhone and iPad.
assert.deepEqual(L.installView({standalone:true,secure:true,prompt:true}),{mode:'installed',hidden:true,text:'AutoSourcarr runs as an installed app on this device.',steps:[]});
assert.equal(L.installView({secure:false,prompt:false,ios:true}).mode,'insecure');
assert.match(L.installView({secure:false}).text,/^Installing needs HTTPS/);
assert.equal(L.installView({secure:true,prompt:true,android:true}).mode,'prompt');
let view=L.installView({secure:true,prompt:false,ios:true,safari:true});
assert.equal(view.mode,'ios');assert.equal(view.steps.length,2);assert.match(view.steps[0],/Share button.*Safari/);assert.match(view.steps[1],/^Choose "Add to Home Screen"/);
assert.match(L.installView({secure:true,ios:true,safari:false}).steps[0],/Share button.*of your browser/);
assert.equal(L.installView({secure:true,android:true}).mode,'manual');assert.match(L.installView({secure:true,android:true}).steps[0],/browser menu/);
assert.match(L.installView({secure:true}).steps[0],/Chrome or Edge/);

// 4. "This device": every state has its own plain sentence, and only "ready" offers Enable.
const base={enabled:true,keyProblem:'',secure:true,host:'manga.example.org',worker:true,push:true,notification:true,permission:'default',ios:false,standalone:false,subscribed:false};
const states=[
  [{...base,enabled:false},'off',/switched off for this AutoSourcarr \(PUSH_ENABLED/],
  [{...base,secure:false,host:'192.168.1.10:8282'},'insecure',/^Needs HTTPS: this page is open at http:\/\/192\.168\.1\.10:8282/],
  [{...base,ios:true,push:false,notification:false},'ios-install',/^On iPhone and iPad, install the app first: tap Share, then "Add to Home Screen"/],
  [{...base,ios:true,standalone:true,push:false},'unsupported',/needs iOS or iPadOS 16\.4 or newer/],
  [{...base,push:false},'unsupported',/^Push notifications are not supported in this browser\.$/],
  [{...base,worker:false},'unsupported',/not supported in this browser/],
  [{...base,keyProblem:'The push keys could not be read or made.'},'error',/^The push keys could not be read or made\.$/],
  [{...base,permission:'denied'},'blocked',/^Notifications are blocked for AutoSourcarr in the browser settings/],
  [{...base,permission:'granted',subscribed:true},'on',/^This device gets your notifications\.$/],
  [{...base},'ready',/does not get notifications yet/],
  [{...base,permission:'granted',subscribed:false},'ready',/does not get notifications yet/],
  [{...base,ios:true,standalone:true},'ready',/does not get notifications yet/],
];
for(const [input,state,text] of states){const got=L.pushView(input);assert.equal(got.state,state,JSON.stringify(input));assert.match(got.text,text);assert.equal(got.canEnable,state==='ready',state);}
assert.equal(L.pushView({...base,permission:'granted',subscribed:true}).canDisable,true);
assert.equal(L.pushView({...base,permission:'denied',subscribed:true}).canDisable,true,'a blocked device can still be taken off the list');
assert.equal(L.pushView({...base,secure:false,ios:true}).state,'insecure','HTTPS is said first');
assert.equal(L.pushView(null).state,'off');

// 5. Small helpers: the key as bytes, "same key", app paths only.
globalThis.atob??=text=>Buffer.from(text,'base64').toString('binary');
const key=Buffer.from(Array.from({length:65},(_,index)=>index===0?4:index));
const keyText=key.toString('base64url');
assert.deepEqual([...L.keyBytes(keyText)],[...key]);
assert.equal(L.sameKey(key.buffer.slice(key.byteOffset,key.byteOffset+key.length),keyText),true);
assert.equal(L.sameKey(Buffer.alloc(65).buffer,keyText),false);assert.equal(L.sameKey(null,keyText),false);
for(const [given,want] of [['/#/activity','/#/activity'],['/','/'],['//evil.example.org','/'],['https://evil.example.org/','/'],['/\\evil','/'],[null,'/'],['javascript:alert(1)','/']])assert.equal(L.appPath(given),want);
// 0.6.1 (audit p11b): a browser drops tabs and line breaks from an address, so "/<tab>/host" would open another site.
for(const given of ['/\t/evil.example.org','/\n/evil.example.org','/\r\n/evil.example.org/x','/ /evil.example.org','/\u0000','/#/activity\t','/x\u007f'])assert.equal(L.appPath(given),'/',JSON.stringify(given));
for(const given of ['/#/sources/health','/?a=1#/system','/app/page'])assert.equal(L.appPath(given),given);
{ // the service worker has the same rule (it is a separate file: it cannot load this one)
  const listeners={},opened=[];
  const self={addEventListener(type,handler){listeners[type]=handler;},skipWaiting(){},location:{origin:'https://manga.example.org'},clients:{claim:async()=>{},matchAll:async()=>[],openWindow:async url=>{opened.push(url);}},registration:{showNotification:async()=>{}}};
  vm.runInNewContext(worker,{self,URL,Response:class{},fetch:async()=>{}});
  const taps=['/\t/evil.example.org','/\n/evil.example.org','//evil.example.org','https://evil.example.org/','/\\evil.example.org','/#/activity'];
  (async()=>{for(const url of taps){let waited;listeners.notificationclick({notification:{close(){},data:{url}},waitUntil(promise){waited=promise;}});await waited;}
    assert.deepEqual(opened,['/','/','/','/','/','/#/activity'],'a tap only opens a page of this app');})();
}
// Whose subscription is it? The note is "<profile>:<device>:<day>"; only the same profile's device that the server still has is kept in step.
assert.equal(L.syncDecision('p1:aaaa:2026-12-25','p1','aaaa','2026-12-25',['aaaa']),'fresh');
assert.equal(L.syncDecision('p1:aaaa:2026-12-24','p1','aaaa','2026-12-25',['aaaa']),'send','once a day');
assert.equal(L.syncDecision('p1:aaaa:2026-12-25','p1','bbbb','2026-12-25',['aaaa']),'send','the browser replaced its address');
assert.equal(L.syncDecision('p1:aaaa:2026-12-25','p2','aaaa','2026-12-25',['aaaa']),'foreign','another user signed in on this browser does not inherit it');
assert.equal(L.syncDecision('','p1','aaaa','2026-12-25',['aaaa']),'foreign','nobody knows who enabled it');
assert.equal(L.syncDecision('aaaa:2026-12-25','p1','aaaa','2026-12-25',['aaaa']),'foreign','a note without a profile');
assert.equal(L.syncDecision('p1:aaaa:2026-12-25','','aaaa','2026-12-25',['aaaa']),'foreign');
assert.equal(L.syncDecision('p1:aaaa:2026-12-25','p1','aaaa','2026-12-25',[]),'removed','signed out, revoked or a new password: not enabled again on its own');
assert.equal(L.syncDecision('p1:aaaa:2026-12-25','p1','aaaa','2026-12-25',null),'removed');
// Sign-out ends push on this device first; the browser side keeps who enabled it.
assert.match(read('accounts.js'),/securitySignOut'\)\.onclick = async \(\) => \{ try \{ await globalThis\.AutoSourcarrInstall\?\.signOutDevice\?\.\(\); await client\(\)\.logout\(\); \} finally/);
assert.match(installSource,/async function signOutDevice\(\)\{[\s\S]*?unsubscribe\(\)[\s\S]*?method:'DELETE'/);
assert.match(installSource,/if\(decision!=='send'\)\{try\{await subscription\.unsubscribe\(\);\}/);
assert.match(notifications,/install\(\)\.markSynced\?\.\(state\.push\.profile, state\.pushDevice\)/);
// The owner's list of every user's devices: user and device name, a ref to revoke, nothing else.
assert.deepEqual(N.allPushDevices({devices:[{ref:'abc-1',user:'ada',name:'Chrome on Android',created:'2026-12-24T12:00:00Z',last_sent:'2026-12-24T13:00:00Z',receiving:true},{ref:'def-2',user:'eve',name:'Safari on iPhone',created:'',last_sent:'2026-12-01T00:00:00Z',receiving:false},{ref:'ghi-3'}]}).map(row=>[row.ref,row.user,row.name,row.status,row.sent]),
  [['abc-1','ada','Chrome on Android','Last sent ','2026-12-24T13:00:00Z'],['def-2','eve','Safari on iPhone','Not receiving: this user is not an admin now',''],['ghi-3','Unknown user','Device','Nothing sent yet','']]);
assert.deepEqual(N.allPushDevices(null),[]);
assert.match(notifications,/if \(!state\.pushOwner\) \{ box\.hidden = true; return; \}/);assert(html.includes('id="pushAllDevices" data-testid="notification-push-all-devices" hidden'));
(async()=>{
  assert.equal(await L.deviceId('https://fcm.googleapis.com/fcm/send/phone-a'),require('crypto').createHash('sha256').update('https://fcm.googleapis.com/fcm/send/phone-a').digest('hex').slice(0,16),'the same id the server gives');

  // 6. The Notifications tab: the column of all push devices, the device list, the test answer, the summary.
  assert.deepEqual(N.channelHead({id:'push',label:'Push (Chrome on Android)',type:'push'}),{label:'Push',note:'Your devices'});
  assert.deepEqual(N.channelHead({id:'c1',label:"Owner's Discord",type:'discord'}),{label:"Owner's Discord",note:'Discord'});
  assert.equal(N.typeLabel('push'),'Push');
  const push={enabled:true,devices:[{id:'aaaa',name:'Chrome on Android',created:'2026-12-24T12:00:00Z',last_sent:'2026-12-24T13:00:00Z',last_error:''},{id:'bbbb',name:'Safari on iPhone',created:'2026-12-20T12:00:00Z',last_sent:null,last_error:'The push service refused (HTTP 403).'},{id:'cccc',name:'Firefox on Windows',created:'',last_sent:null,last_error:''}]};
  assert.deepEqual(N.pushDevices(push,'bbbb').map(row=>[row.name,row.here,row.status,row.sent]),
    [['Chrome on Android',false,'Last sent ','2026-12-24T13:00:00Z'],['Safari on iPhone',true,'Last problem: The push service refused (HTTP 403).',''],['Firefox on Windows',false,'Nothing sent yet','']]);
  assert.deepEqual(N.pushDevices(null,'x'),[]);assert.equal(N.pushDevices(push,'').some(row=>row.here),false);
  assert.equal(N.pushTestSummary({results:[]}),'None of your devices is enabled yet.');
  assert.match(N.pushTestSummary({results:[{label:'Push (Chrome on Android)',ok:true},{label:'Push (Safari on iPhone)',ok:false,message:'refused'}]}),/^1 of 2 devices accepted the test\. It should appear within a few seconds.* Push \(Safari on iPhone\): refused$/);
  assert.match(N.pushTestSummary({results:[{label:'Push (x)',ok:false,message:'no answer'}]}),/^0 of 1 device accepted the test\. Push \(x\): no answer$/);
  assert.match(N.summary({enabled:true,channels:[]}),/or enable notifications on this device below/);

  // 7. The Install panel on a stand-in page: Android offers a button, iPhone shows two steps, an installed app shows nothing.
  class Node{constructor(tag){this.tagName=tag;this.children=[];this.hidden=false;this.textContent='';this.attributes={};this.listeners={};this.open=true;}
    replaceChildren(...items){this.children=items;}setAttribute(name,value){this.attributes[name]=value;}addEventListener(type,handler){this.listeners[type]=handler;}}
  function page({userAgent=UA.android,touch=5,secure=true,standalone=false,protocol='https:',host='manga.example.org'}={}){
    const ids={};for(const id of ['appInstallPanel','appInstallState','appInstallButton','appInstallSteps','appInstallCheck'])ids[id]=new Node('div');
    ids.appInstallPanel.hidden=true;ids.appInstallButton.hidden=true;
    const meta=new Node('meta'),events={},registered=[];
    const context={console,URL,TextEncoder,atob:globalThis.atob,crypto:require('crypto').webcrypto,isSecureContext:secure,location:{protocol,host,pathname:'/',hash:'',assign(url){this.assigned=url;}},
      navigator:{userAgent,maxTouchPoints:touch,standalone:standalone&&/iPhone/.test(userAgent)?true:undefined,serviceWorker:{addEventListener(type,handler){events['sw:'+type]=handler;},getRegistration:async()=>null,register:async url=>{registered.push(url);return {};},ready:Promise.resolve({})}},
      matchMedia:query=>({matches:standalone&&query==='(display-mode: standalone)'}),getComputedStyle:()=>({getPropertyValue:()=>' #E4E8EF '}),
      addEventListener(type,handler){events[type]=handler;},setTimeout(){},toast(){},
      document:{readyState:'complete',getElementById:id=>ids[id]||null,createElement:tag=>new Node(tag),querySelector:selector=>selector==='meta[name=theme-color]'?meta:null,documentElement:{},addEventListener(){}}};
    context.globalThis=context;vm.createContext(context);vm.runInContext(installSource,context,{filename:'app-install.js'});
    return {ids,events,meta,context,registered};
  }
  let p=page();
  assert.equal(p.ids.appInstallPanel.hidden,false);assert.equal(p.ids.appInstallButton.hidden,true,'no button until the browser offers to install');
  assert.equal(p.meta.attributes.content,'#E4E8EF','the bar takes the colour of the theme in use');
  let prompted=0,prevented=0;
  p.events.beforeinstallprompt({preventDefault(){prevented++;},prompt(){prompted++;},userChoice:Promise.resolve({outcome:'accepted'})});
  assert.equal(prevented,1);assert.equal(p.ids.appInstallButton.hidden,false,'the Install button appears with the browser\'s offer');
  assert.match(p.ids.appInstallState.textContent,/^Add AutoSourcarr to this device/);
  assert.match(p.ids.appInstallCheck.children[0].textContent,/^✓ This page is open over HTTPS/);
  assert.equal(p.ids.appInstallCheck.children.length,1,'the public address is shown once an admin\'s answer has it');
  await p.ids.appInstallButton.onclick();
  assert.equal(prompted,1);assert.equal(p.ids.appInstallPanel.hidden,true,'installed: the panel goes away');
  p=page({userAgent:UA.iphone});
  assert.equal(p.ids.appInstallButton.hidden,true);assert.equal(p.ids.appInstallSteps.hidden,false);
  assert.deepEqual(p.ids.appInstallSteps.children.map(item=>item.textContent),['Tap the Share button (the square with an arrow) in Safari\'s toolbar.','Choose "Add to Home Screen", then "Add".']);
  p=page({userAgent:UA.iphone,standalone:true});assert.equal(p.ids.appInstallPanel.hidden,true,'running from the home screen: nothing to install');
  p=page({standalone:true});assert.equal(p.ids.appInstallPanel.hidden,true);
  p=page({secure:false,protocol:'http:',host:'192.168.1.10:8282'});
  assert.match(p.ids.appInstallState.textContent,/^Installing needs HTTPS/);assert.match(p.ids.appInstallCheck.children[0].textContent,/^✗ This page is open at http:\/\/192\.168\.1\.10:8282/);
  // A tap on a notification tells the open page which of its own pages to show.
  p=page();p.events['sw:message']({data:{type:'autosourcarr-open',url:'/#/activity'}});assert.equal(p.context.location.hash,'#/activity');
  p.events['sw:message']({data:{type:'autosourcarr-open',url:'https://evil.example.org/'}});assert.equal(p.context.location.assigned,'/');
  p.events['sw:message']({data:{type:'something-else',url:'/#/x'}});assert.equal(p.context.location.hash,'#/activity');
  assert.equal(p.registered.length,0,'the worker is not registered just by opening the app');

  // 8. The service worker with a stand-in browser.
  for(const forbidden of ['caches','cache.put','cache.add','indexedDB','/api/','importScripts','localStorage'])assert(!worker.includes(forbidden),'the worker must not use '+forbidden);
  function runWorker({windows=[],online=true}={}){
    const listeners={},shown=[],opened=[],fetched=[];let skipped=0,claimed=0;
    class FakeResponse{constructor(body,init){this.body=body;this.status=init?.status||200;this.headers=init?.headers||{};}}
    const self={addEventListener(type,handler){listeners[type]=handler;},skipWaiting(){skipped++;},location:{origin:'https://manga.example.org'},
      clients:{claim:async()=>{claimed++;},matchAll:async()=>windows,openWindow:async url=>{opened.push(url);}},registration:{showNotification:async(title,options)=>{shown.push({title,options});}}};
    vm.runInNewContext(worker,{self,URL,Response:FakeResponse,fetch:async request=>{fetched.push(request);if(!online)throw new TypeError('Failed to fetch');return new FakeResponse('page',{status:200});}});
    const fire=async(type,event)=>{let waited=null,answered=null;listeners[type]({...event,waitUntil(promise){waited=promise;},respondWith(promise){answered=promise;}});await waited;return answered?await answered:null;};
    return {listeners,shown,opened,fetched,fire,counts:()=>({skipped,claimed})};
  }
  let w=runWorker();
  assert.deepEqual(Object.keys(w.listeners).sort(),['activate','fetch','install','notificationclick','push']);
  await w.fire('install',{});await w.fire('activate',{});assert.deepEqual(w.counts(),{skipped:1,claimed:1},'a new worker takes over at once');
  // Only page loads pass through; scripts, pictures and every data request are left to the browser.
  for(const request of [{mode:'cors',method:'GET',url:'/x/data'},{mode:'no-cors',method:'GET'},{mode:'same-origin',method:'POST'},{mode:'navigate',method:'POST'}])
    assert.equal(await w.fire('fetch',{request}),null,JSON.stringify(request));
  assert.equal(w.fetched.length,0);
  const pageRequest={mode:'navigate',method:'GET'};
  assert.equal((await w.fire('fetch',{request:pageRequest})).body,'page');assert.equal(w.fetched[0],pageRequest,'the server\'s own answer, from the network');
  w=runWorker({online:false});
  const offline=await w.fire('fetch',{request:pageRequest});
  assert.equal(offline.status,503);assert.equal(offline.headers['Cache-Control'],'no-store');assert.match(offline.body,/AutoSourcarr is not reachable/);assert(!/<script/i.test(offline.body));
  // A push: what the server sent is shown; a message that cannot be read still shows something.
  w=runWorker();
  await w.fire('push',{data:{json:()=>({title:'A task failed',body:'Open AutoSourcarr for details.',url:'/#/activity',tag:'task-failed',urgent:false})}});
  assert.deepEqual(JSON.parse(JSON.stringify(w.shown[0])),{title:'A task failed',options:{body:'Open AutoSourcarr for details.',icon:'/app-icon/app-icon-192.png',data:{url:'/#/activity'},requireInteraction:false,tag:'task-failed',renotify:true}});
  await w.fire('push',{data:{json(){throw new Error('not JSON');}}});await w.fire('push',{data:null});
  await w.fire('push',{data:{json:()=>({title:7,body:'',url:'https://evil.example.org/',urgent:true})}});
  assert.deepEqual(w.shown.slice(1).map(item=>[item.title,item.options.body,item.options.data.url,item.options.requireInteraction]),
    [['AutoSourcarr','Open AutoSourcarr for details.','/',false],['AutoSourcarr','Open AutoSourcarr for details.','/',false],['AutoSourcarr','Open AutoSourcarr for details.','/',true]]);
  // A tap: an open window of the app is brought forward and told the page; without one a new window opens.
  const posted=[];let focused=0,closed=0;
  const own={url:'https://manga.example.org/#/series',focus:async()=>{focused++;},postMessage:message=>posted.push(message)},foreign={url:'https://other.example.org/',focus:async()=>{throw new Error('not ours');},postMessage(){throw new Error('not ours');}};
  w=runWorker({windows:[foreign,own]});
  await w.fire('notificationclick',{notification:{close(){closed++;},data:{url:'/#/activity'}}});
  assert.deepEqual([closed,focused,JSON.parse(JSON.stringify(posted)),w.opened],[1,1,[{type:'autosourcarr-open',url:'/#/activity'}],[]]);
  w=runWorker({windows:[foreign]});
  await w.fire('notificationclick',{notification:{close(){},data:{url:'//evil.example.org'}}});assert.deepEqual(w.opened,['/']);
  await w.fire('notificationclick',{notification:{close(){},data:null}});assert.deepEqual(w.opened,['/','/']);

  // 9. Page parts.
  assert(html.includes('<link rel="manifest" href="/manifest.webmanifest" crossorigin="use-credentials"/>'),'the manifest is fetched with the sign-in (no proxy bypass)');
  assert(html.includes('<meta name="theme-color" content="#12161D"/>'));
  const pane=html.slice(html.indexOf('id="settingsCustomizationPane"'));
  assert(pane.indexOf('id="appIconPanel"')<pane.indexOf('id="appInstallPanel"')&&pane.indexOf('id="appInstallPanel"')<pane.indexOf('data-customization-section="covers"'),'the Install panel follows the icon');
  assert(/<details[^>]*data-customization-section="install"[^>]*hidden=""[^>]*id="appInstallPanel"/.test(html),'hidden until the script knows the device');
  for(const id of ['appInstallState','appInstallButton','appInstallSteps','appInstallCheck','notificationsPushPanel','pushState','pushEnable','pushDisable','pushTest','pushHideDetails','pushResult','pushDevices'])assert(html.includes(`id="${id}"`),id);
  const pushPanel=html.slice(html.indexOf('id="notificationsPushPanel"'),html.indexOf('id="notificationsQuietTitle"'));
  assert(pushPanel.includes('>This device <span class="riTabBadge riNavWarn">New</span>')&&/please report/.test(pushPanel),'labelled new, with the request to report problems');
  assert(/<input id="pushHideDetails" type="checkbox" checked\/><span>Hide details on the lock screen<\/span>/.test(pushPanel),'details are hidden until switched off');
  assert(html.indexOf('id="settingsNotificationsPane"')<html.indexOf('id="notificationsPushPanel"')&&html.indexOf('id="notificationsPushPanel"')<html.indexOf('id="settingsSecurityPane"'));
  const order=name=>html.indexOf(`/static/${name}?v=`);
  assert(order('app.js')>0&&order('app.js')<order('app-install.js')&&order('app-install.js')<order('notifications.js'),'app-install.js loads after app.js and before the Notifications tab');
  assert(!html.includes('service-worker.js'),'the worker is registered by script, never loaded as a page script (it is not in the bundle)');
  assert(installSource.includes("register(WORKER,{scope:'/',updateViaCache:'none'})")&&L.WORKER==='/service-worker.js');
  assert(/Notification\.requestPermission\(\)[\s\S]{0,200}return pushBusy/.test(notifications),'the permission is asked straight from the click');
  assert(setupHtml.indexOf('/static/app-install.js')>0&&setupHtml.indexOf('/static/app-install.js')<setupHtml.indexOf('/static/setup-page.js'),'the setup page has the HTTPS check');
  assert(setupPage.includes("'data-testid':'setup-https-check'")&&setupPage.includes('install.httpsCheck({secure:globalThis.isSecureContext===true'));
  const search=read('reimagined.js');
  assert(/label:'Customization'[^}]*install app home screen/.test(search)&&/label:'Notifications'[^}]*push this device/.test(search),'search finds Install and push');
  assert(read('app-icon.js').includes('link[rel=manifest]'),'a changed icon reaches the manifest link without a reload');
  assert.deepEqual([...require(path.join(root,'setup-steps.js')).ICON_FILES??globalThis.AutoSourcarrSetupSteps.ICON_FILES].slice(-2),['app-icon-512.png','app-icon-maskable-512.png']);
  console.log('ui_v061_install_push: ok');
})().catch(error=>{console.error(error);process.exit(1);});
