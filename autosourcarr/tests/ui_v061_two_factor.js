// 0.6.1 (AUTH-7, AUTH-9): two-factor sign-in in the page. Settings -> Security: set-up (password, QR code and key,
// first code, recovery codes once), new recovery codes, switching off, the owner's view of the accounts and the
// ownership handover. Login page: the second step, a recovery code, the expired step. No browser needed.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=file=>fs.readFileSync(path.join(root,file),'utf8');
const plain=value=>JSON.parse(JSON.stringify(value));
const SECRET='JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP',URI='otpauth://totp/AutoSourcarr:anna?secret='+SECRET+'&issuer=AutoSourcarr';
const CODES=['AAAA-BBBB-CCCC-DDDD','EEEE-FFFF-GGGG-HHHH','IIII-JJJJ-KKKK-LLLL','MMMM-NNNN-OOOO-PPPP','QQQQ-RRRR-SSSS-TTTT','UUUU-VVVV-WWWW-XXXX','YYYY-ZZZZ-2222-3333','4444-5555-6666-7777'];

/* ---------- a small page stand-in ---------- */
class Node{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.children=[];this.parent=null;this.attributes={};this.listeners={};this.text='';this.html='';this.id='';this.className='';this.hidden=false;this.value='';this.dataset={};this.disabled=false;this.focused=0;}
  setAttribute(key,value){this.attributes[key]=String(value);if(key==='id')this.id=String(value);if(key==='value')this.value=String(value);if(key==='class')this.className=String(value);if(key==='hidden')this.hidden=true;}
  getAttribute(key){return key in this.attributes?this.attributes[key]:null;}
  hasAttribute(key){return key in this.attributes;}
  append(...items){for(const item of items){const node=item instanceof Node?item:Object.assign(new Node('#text'),{text:String(item)});node.parent=this;this.children.push(node);}}
  replaceChildren(...items){this.children=[];this.text='';this.html='';this.append(...items);}
  get textContent(){return this.text+this.children.map(child=>child.textContent).join('');}
  set textContent(value){this.children=[];this.html='';this.text=String(value);}
  get innerHTML(){return this.html;}
  set innerHTML(value){this.children=[];this.text='';this.html=String(value);}
  get options(){return this.children.filter(child=>child.tagName==='OPTION');}
  addEventListener(name,handler){(this.listeners[name]||=[]).push(handler);}
  async emit(name){for(const handler of this.listeners[name]||[])await handler({type:name,target:this,preventDefault(){}});if(name==='click'&&typeof this.onclick==='function')await this.onclick({});}
  focus(){this.focused++;Node.focused=this;}
  querySelectorAll(){return [];}
  all(test,out=[]){if(test(this))out.push(this);for(const child of this.children)child.all(test,out);return out;}
  find(test){return this.all(test)[0]||null;}
}
const byText=(node,tag,label)=>node.find(item=>item.tagName===tag&&item.textContent===label);
const settle=()=>new Promise(resolve=>setTimeout(resolve,0));

/* ---------- 1. Settings -> Security ---------- */
const IDS=['settingsSecurityPane','securityRefresh','securityShowToken','securityEventKind','securitySignOut','securityRegenerateToken','securitySetOwnPassword','securityOwnPasswordValue',
  'securityCreateKey','securityKeyKind','securityKeyName','securityNewKey','securityCreateUser','securityUserName','securityUserPassword','securityUserRole','securityWho','securityOwnPassword',
  'securityAdminToken','securityKeys','securityAccounts','securityEvents','securityTwoFactorNote','securityTwoFactor','securityOwnerTransfer'];
function securityPage(server){
  const body=new Node('body'),head=new Node('head'),calls=[],toasts=[],confirms=[],copied=[],drawn=[];
  for(const id of IDS){const node=new Node('div');node.setAttribute('id',id);body.append(node);}
  const section=(id,own)=>{const node=new Node('section');node.setAttribute('id',id);if(own)node.setAttribute('data-own-account','');body.append(node);return node;};
  const sections=[section('securityTwoFactorPanel',true),section('securityKeysPanel',false),section('securityAccountsPanel',false),section('securityOwnerTransferPanel',true)];
  const client=new Proxy({},{get:(_,name)=>async(...args)=>{calls.push([name,...args.filter(arg=>arg!==undefined)]);if(!server[name])throw new Error('unexpected call '+String(name));return server[name](...args);}});
  const context={console,setTimeout,clearTimeout,JSON,Date,Math,Number,String,Object,Array,Promise,Error,
    document:{head,readyState:'complete',getElementById:id=>body.find(node=>node.id===id),createElement:tag=>new Node(tag),
      querySelectorAll:selector=>selector==='#settingsSecurityPane > section'?sections:[],addEventListener(){}},
    navigator:{clipboard:{writeText:async text=>{copied.push(text);}}},
    location:{href:'/#/settings/security'},
    apiV1:()=>client,api:async()=>({items:[],kinds:[]}),toast:message=>toasts.push(message),confirm:message=>{confirms.push(message);return true;},
    localStorage:{getItem(){throw new Error('nothing is read from localStorage');},setItem(){throw new Error('nothing is written to localStorage');}},
    sessionStorage:{getItem(){throw new Error('nothing is read from sessionStorage');},setItem(){throw new Error('nothing is written to sessionStorage');}},
    qrcode:Object.assign(()=>{let value='';return {addData(text){value=text;},make(){drawn.push(value);},createSvgTag:()=>'<svg></svg>'};},{stringToBytesFuncs:{'UTF-8':()=>[]}})};
  context.globalThis=context;context.window=context;vm.createContext(context);
  vm.runInContext(read('accounts.js'),context,{filename:'accounts.js'});
  return {context,body,head,calls,toasts,confirms,copied,drawn,sections,$:id=>body.find(node=>node.id===id)};
}

(async()=>{
  {
    // A guest signed in on the login page: only the part about their own account, and the whole set-up.
    const status={available:true,reason:null,enabled:false,pending:false,recovery_codes_left:0,recovery_codes_total:8,since:null};
    const server={getMe:()=>({user:'anna',role:'guest',via:'session'}),getTwoFactor:()=>({...status}),
      beginTwoFactor:body=>{if(body.password!=='anna-password')throw new Error('The password is wrong.');status.pending=true;return {secret:SECRET,uri:URI,account:'anna'};},
      confirmTwoFactor:body=>{if(body.code!=='123456')throw new Error('That code is not right.');status.enabled=true;status.pending=false;status.recovery_codes_left=8;status.since=1800000000;return {enabled:true,recovery_codes:CODES};},
      regenerateRecoveryCodes:()=>({recovery_codes:CODES.map(code=>code.split('').reverse().join(''))}),
      disableTwoFactor:body=>{if(body.code!=='AAAA-BBBB-CCCC-DDDD')throw new Error('The password or the code is wrong.');status.enabled=false;status.recovery_codes_left=0;return {enabled:false};},
      getOwnerTransfer:()=>({available:true,reason:null,pending:null})};
    const p=securityPage(server),box=p.$('securityTwoFactor'),note=p.$('securityTwoFactorNote');
    await p.context.loadSecurityPane(true);
    assert.deepEqual(p.sections.map(node=>[node.id,node.hidden]),[['securityTwoFactorPanel',false],['securityKeysPanel',true],['securityAccountsPanel',true],['securityOwnerTransferPanel',true]],'a guest sees only their own two-factor part');
    assert(!p.calls.some(call=>call[0]==='getKeys'||call[0]==='getAccounts'),'a guest loads no keys or accounts');
    assert(box.textContent.startsWith('Off.'));assert(box.textContent.includes('authenticator app'));
    // The password comes first; without one nothing is asked of the server.
    const start=byText(box,'BUTTON','Set up two-factor sign-in');
    const passwordInput=box.find(node=>node.id==='securityTwoFactorPassword');
    assert.equal(passwordInput.getAttribute('type'),'password');assert.equal(passwordInput.getAttribute('autocomplete'),'current-password');
    await start.emit('click');
    assert(!p.calls.some(call=>call[0]==='beginTwoFactor'));assert.equal(note.textContent,'Enter your password first.');
    passwordInput.value='wrong';await start.emit('click');
    assert.equal(note.textContent,'The password is wrong.');assert.equal(p.toasts.at(-1),'The password is wrong.');assert.equal(start.disabled,false,'the button works again after an error');
    passwordInput.value='anna-password';await start.emit('click');
    assert.deepEqual(plain(p.calls.at(-1)),['beginTwoFactor',{password:'anna-password'}]);
    // The key as a QR code (the otpauth address) and as text in groups of four; only the drawing is HTML.
    assert.deepEqual(plain(p.drawn),[URI]);
    const art=box.find(node=>node.className==='twoFactorQr');
    assert.equal(art.getAttribute('role'),'img');assert(art.getAttribute('aria-label').includes('QR code'));assert.equal(art.innerHTML,'<svg></svg>');
    assert.equal(box.all(node=>node.html&&node!==art).length,0,'only the QR drawing is set as HTML');
    assert.equal(box.find(node=>node.getAttribute('data-testid')==='two-factor-secret').textContent,'JBSW Y3DP EHPK 3PXP JBSW Y3DP EHPK 3PXP');
    await byText(box,'BUTTON','Copy key').emit('click');assert.deepEqual(p.copied,[SECRET]);
    // The code field: the number pad on a phone, and the code can be filled in by it.
    const code=box.find(node=>node.id==='securityTwoFactorCode');
    assert.equal(code.getAttribute('autocomplete'),'one-time-code');assert.equal(code.getAttribute('inputmode'),'numeric');
    assert.equal(code.parent.tagName,'LABEL','the field has a visible label');assert(code.parent.textContent.includes('Code'));
    // A refresh in the middle keeps the set-up on screen (the key is shown only once).
    await p.context.loadSecurityPane(true);
    assert(p.$('securityTwoFactor').find(node=>node.getAttribute('data-testid')==='two-factor-secret'),'still in the set-up after a refresh');
    const again=p.$('securityTwoFactor').find(node=>node.id==='securityTwoFactorCode');
    again.value='000000';await byText(box,'BUTTON','Switch on').emit('click');
    assert.equal(note.textContent,'That code is not right.');assert(box.find(node=>node.id==='securityTwoFactorCode'),'a wrong code stays in the set-up');
    box.find(node=>node.id==='securityTwoFactorCode').value='123456';await byText(box,'BUTTON','Switch on').emit('click');
    // The recovery codes, once.
    const codes=box.find(node=>node.getAttribute('data-testid')==='two-factor-recovery-codes');
    assert.equal(codes.textContent,CODES.join('\n'));assert(box.textContent.includes('shown only now'));assert(note.textContent.includes('Save your recovery codes'));
    assert(!box.textContent.includes(SECRET)&&!box.textContent.includes('JBSW Y3DP'),'the key is gone from the page');
    await byText(box,'BUTTON','Copy codes').emit('click');assert.equal(p.copied.at(-1),CODES.join('\n'));
    await byText(box,'BUTTON','I have saved them').emit('click');
    assert(!box.textContent.includes('AAAA-BBBB'),'the codes are not shown again');
    assert(box.find(node=>node.getAttribute('data-testid')==='two-factor-state').textContent.includes('8 of 8 recovery codes are unused'));
    // New recovery codes: password and a code from the app.
    box.find(node=>node.id==='securityTwoFactorPassword').value='anna-password';box.find(node=>node.id==='securityTwoFactorCode').value='654321';
    await byText(box,'BUTTON','New recovery codes').emit('click');
    assert.deepEqual(plain(p.calls.filter(call=>call[0]==='regenerateRecoveryCodes')),[['regenerateRecoveryCodes',{password:'anna-password',code:'654321'}]]);
    assert(box.textContent.includes('The old recovery codes no longer work.'));assert(box.textContent.includes('DDDD-CCCC-BBBB-AAAA'));
    await byText(box,'BUTTON','I have saved them').emit('click');
    // Switching off asks first, and takes a recovery code in place of the app's code.
    box.find(node=>node.id==='securityTwoFactorPassword').value='anna-password';box.find(node=>node.id==='securityTwoFactorRecovery').value=' AAAA-BBBB-CCCC-DDDD ';
    await byText(box,'BUTTON','Switch off').emit('click');
    assert(p.confirms.at(-1).includes('Switch two-factor sign-in off?'));
    assert.deepEqual(plain(p.calls.filter(call=>call[0]==='disableTwoFactor')),[['disableTwoFactor',{password:'anna-password',code:'AAAA-BBBB-CCCC-DDDD'}]]);
    assert(box.textContent.startsWith('Off.'));assert.equal(note.textContent,'Two-factor sign-in is off.');
    assert.equal(p.head.children.length,1,'the style is added once');
    const live=read('index.html').match(/<p[^>]*id="securityTwoFactorNote"[^>]*>/)[0];
    assert(live.includes('role="status"')&&live.includes('aria-live="polite"'),'messages are announced');
  }
  {
    // Signed in another way: the reason instead of a form.
    for(const reason of ['The browser sign-in window (AUTH_METHOD=basic) cannot ask for a code. Two-factor sign-in needs the login page (AUTH_METHOD=forms).','You signed in through your sign-in portal. Two-factor sign-in is set up there; AutoSourcarr does not add a second one.']){
      const p=securityPage({getMe:()=>({user:'anna',role:'guest',via:'basic'}),getTwoFactor:()=>({available:false,reason,enabled:false}),getOwnerTransfer:()=>({available:true,pending:null})});
      await p.context.loadSecurityPane(true);
      assert.equal(p.$('securityTwoFactor').textContent,reason);assert.equal(p.$('securityTwoFactor').all(node=>node.tagName==='BUTTON'||node.tagName==='INPUT').length,0);
    }
  }
  {
    // The owner: who uses two-factor, the reset for another account, and the handover.
    const accounts=[{id:'o1',name:'olga',role:'owner',source:'local',created:1,has_password:true,two_factor:true},{id:'a1',name:'<b>bert</b>',role:'admin',source:'local',created:2,has_password:true,two_factor:true},
      {id:'a2',name:'carl',role:'admin',source:'local',created:3,has_password:true,two_factor:false},{id:'g1',name:'dana',role:'guest',source:'local',created:4,has_password:true,two_factor:false}];
    let pending=null;
    const server={getMe:()=>({user:'olga',role:'owner',via:'session'}),getTwoFactor:()=>({available:true,enabled:true,recovery_codes_left:2,recovery_codes_total:8,since:1800000000}),
      getKeys:()=>({admin_token:'asa_x',keys:[]}),getAccounts:()=>({items:accounts}),getOwnerTransfer:()=>({available:true,reason:null,pending}),
      startOwnerTransfer:body=>{pending={from:'olga',to:'carl',yours_to_confirm:false,expires_in_seconds:900};return {started:true};},cancelOwnerTransfer:()=>{pending=null;return {cancelled:true};}};
    const p=securityPage(server);
    await p.context.loadSecurityPane(true);
    assert(p.sections.every(node=>!node.hidden),'the owner sees every part');
    assert(p.$('securityTwoFactor').textContent.includes('2 of 8 recovery codes are unused. Make new ones soon'));
    const table=p.$('securityAccounts').innerHTML;
    assert(table.includes('<th>Two-factor</th>'));assert.equal((table.match(/<td>On<\/td>/g)||[]).length,2);assert.equal((table.match(/<td>Off<\/td>/g)||[]).length,2);
    assert.equal((table.match(/data-reset-two-factor=/g)||[]).length,1,'a reset only for another account that has it on');
    assert(table.includes('data-reset-two-factor="a1"')&&!table.includes('data-reset-two-factor="o1"'),'never for the owner');
    assert(!table.includes('<b>bert</b>')&&table.includes('&lt;b&gt;bert&lt;/b&gt;'),'names are escaped');
    // Handover: admins with a password only; password and, with two-factor on, a code; asked first.
    const box=p.$('securityOwnerTransfer'),select=box.find(node=>node.id==='securityTransferTarget');
    assert.deepEqual(select.options.map(option=>[option.getAttribute('value'),option.textContent]),[['a1','<b>bert</b>'],['a2','carl']]);
    assert.equal(box.find(node=>node.id==='securityTransferCode').getAttribute('autocomplete'),'one-time-code');
    select.value='a2';box.find(node=>node.id==='securityTransferPassword').value='olga-password';box.find(node=>node.id==='securityTransferCode').value='111222';
    await byText(box,'BUTTON','Start handover').emit('click');
    assert(p.confirms.at(-1).includes('Hand ownership of this AutoSourcarr to carl?'));
    assert.deepEqual(plain(p.calls.filter(call=>call[0]==='startOwnerTransfer')),[['startOwnerTransfer',{account_id:'a2',password:'olga-password',code:'111222'}]]);
    assert(box.textContent.includes('Waiting for carl to confirm'));assert(box.textContent.includes('15 minutes'));
    await byText(box,'BUTTON','Withdraw').emit('click');
    assert(byText(box,'BUTTON','Start handover'),'back to the start after withdrawing');
  }
  {
    // The chosen admin confirms and is sent to the login page; another admin sees nothing.
    let pending={from:'olga',to:'carl',yours_to_confirm:true,expires_in_seconds:540};
    const server={getMe:()=>({user:'carl',role:'admin',via:'session'}),getTwoFactor:()=>({available:true,enabled:false,recovery_codes_left:0,recovery_codes_total:8}),
      getKeys:()=>({keys:[]}),getOwnerTransfer:()=>({available:true,pending}),confirmOwnerTransfer:body=>{if(body.password!=='carl-password')throw new Error('The password is wrong.');return {transferred:true};}};
    const p=securityPage(server);
    await p.context.loadSecurityPane(true);
    const panel=p.sections[3],box=p.$('securityOwnerTransfer');
    assert.equal(panel.hidden,false);assert(box.textContent.includes('olga wants to make you the owner'));assert(box.textContent.includes('9 minutes'));
    assert.equal(box.find(node=>node.id==='securityTransferCode'),null,'no code field without two-factor');
    box.find(node=>node.id==='securityTransferPassword').value='nope';await byText(box,'BUTTON','Become owner').emit('click');
    assert.equal(p.toasts.at(-1),'The password is wrong.');assert.equal(p.context.location.href,'/#/settings/security');
    box.find(node=>node.id==='securityTransferPassword').value='carl-password';await byText(box,'BUTTON','Become owner').emit('click');
    assert.deepEqual(plain(p.calls.at(-1)),['confirmOwnerTransfer',{password:'carl-password',code:''}]);assert.equal(p.context.location.href,'/login');
    pending=null;
    const other=securityPage(server);await other.context.loadSecurityPane(true);
    assert.equal(other.sections[3].hidden,true,'nothing to confirm: the part is hidden for an admin');
    // External sign-in: the owner reads why there is no handover.
    const external=securityPage({getMe:()=>({user:'boss',role:'owner',via:'external'}),getTwoFactor:()=>({available:false,reason:'You signed in through your sign-in portal.'}),getKeys:()=>({keys:[]}),getAccounts:()=>({items:[]}),
      getOwnerTransfer:()=>({available:false,reason:'With external sign-in the owner is the account named in AUTH_OWNER_EXTERNAL_USER.',pending:null})});
    await external.context.loadSecurityPane(true);
    assert.equal(external.$('securityOwnerTransfer').textContent,'With external sign-in the owner is the account named in AUTH_OWNER_EXTERNAL_USER.');
    assert.equal(external.$('securityOwnerTransfer').all(node=>node.tagName==='BUTTON').length,0);
  }

  /* ---------- 2. the login page ---------- */
  const html=read('login.html'),script=html.match(/<script>([\s\S]*?)<\/script>/)[1];
  function loginPage(answers,status={method:'forms',signed_in:false,setup_required:false,fallback:false,owner_recovery:false}){
    const body=new Node('body'),requests=[],went=[];
    for(const [,tag,attributes] of html.matchAll(/<(\w+)([^>]*\sid="[^"]+"[^>]*)>/g)){
      const node=new Node(tag);for(const [,key,value] of attributes.matchAll(/([\w-]+)(?:="([^"]*)")?/g))node.setAttribute(key,value??'');
      if(tag==='p'&&node.id==='loginIntro')node.text='Sign in to continue.';
      body.append(node);
    }
    const context={console,setTimeout,URL,URLSearchParams,JSON,Object,Error,Number,
      document:{getElementById:id=>body.find(node=>node.id===id)},
      location:{search:'?next=%2Fmanga',origin:'https://manga.example.org',replace:address=>went.push(address)},
      fetch:async(address,options={})=>{
        if(address==='/api/v1/auth/status')return {ok:true,status:200,json:async()=>status};
        const sent=JSON.parse(options.body);requests.push([address,sent]);
        const answer=answers.shift();
        return {ok:answer.status===200,status:answer.status,json:async()=>answer.body};
      }};
    context.globalThis=context;vm.createContext(context);vm.runInContext(script,context,{filename:'login.html'});
    return {body,requests,went,$:id=>body.find(node=>node.id===id)};
  }
  {
    // The code field as phones and password managers expect it, with a label; the recovery field is plain text.
    const code=html.match(/<input id="loginCode"[^>]*>/)[0];
    assert(code.includes('autocomplete="one-time-code"')&&code.includes('inputmode="numeric"'));
    assert(/<label id="loginCodeLabel">[^<]+<input id="loginCode"/.test(html),'the code field has a visible label');
    const recovery=html.match(/<input id="loginRecovery"[^>]*>/)[0];
    assert(!recovery.includes('inputmode="numeric"')&&recovery.includes('autocomplete="off"'),'a recovery code has letters');
    assert(html.includes('.loginCard [hidden]{display:none!important}'),'hidden parts stay hidden under the card layout');
    assert(/<p id="loginError"[^>]*role="alert"/.test(html));
  }
  {
    // Without two-factor nothing changes: one step, then on to the page asked for.
    const p=loginPage([{status:200,body:{user:'anna',role:'guest'}}]);await settle();
    p.$('loginName').value='anna';p.$('loginPassword').value='anna-password';await p.$('loginForm').emit('submit');
    assert.deepEqual(plain(p.went),['/manga']);assert.equal(p.$('loginCodeForm').hidden,true);assert.equal(p.$('loginOwnerRecovery').hidden,true);
  }
  {
    // With two-factor: the password does not sign in; a wrong code stays on step 2; the right one goes on.
    const p=loginPage([{status:200,body:{two_factor:true,challenge:'asc_one',expires_in_seconds:300}},
      {status:401,body:{detail:'That code is not right.'}},{status:200,body:{user:'anna',role:'guest',recovery_code_used:false}}]);await settle();
    p.$('loginName').value='anna';p.$('loginPassword').value='anna-password';await p.$('loginForm').emit('submit');
    assert.deepEqual(plain(p.went),[],'no page is opened after the password alone');
    assert.equal(p.$('loginForm').hidden,true);assert.equal(p.$('loginCodeForm').hidden,false);
    assert(p.$('loginIntro').textContent.startsWith('Step 2 of 2.'));assert.equal(Node.focused,p.$('loginCode'),'the code field has the focus');
    assert.equal(p.$('loginPassword').value,'','the password is not kept in the page');
    assert.equal(p.$('loginCodeLabel').hidden,false);assert.equal(p.$('loginRecoveryLabel').hidden,true);
    await p.$('loginCodeForm').emit('submit');
    assert.equal(p.$('loginError').textContent,'Enter the 6-digit code.');assert.equal(p.requests.length,1,'an empty code is not sent');
    p.$('loginCode').value=' 111 111 ';await p.$('loginCodeForm').emit('submit');
    assert.deepEqual(plain(p.requests[1]),['/api/v1/auth/login/two-factor',{challenge:'asc_one',code:'111 111'}]);
    assert.equal(p.$('loginError').textContent,'That code is not right.');assert.equal(p.$('loginCode').value,'');assert.equal(p.$('loginCodeForm').hidden,false);assert.deepEqual(plain(p.went),[]);
    p.$('loginCode').value='123456';await p.$('loginCodeForm').emit('submit');
    assert.deepEqual(plain(p.went),['/manga']);
  }
  {
    // A recovery code: its own field, and how many are left is said before going on.
    const p=loginPage([{status:200,body:{two_factor:true,challenge:'asc_two'}},{status:200,body:{user:'anna',role:'guest',recovery_code_used:true,recovery_codes_left:1}}]);await settle();
    p.$('loginName').value='anna';p.$('loginPassword').value='anna-password';await p.$('loginForm').emit('submit');
    await p.$('loginUseRecovery').emit('click');
    assert.equal(p.$('loginCodeLabel').hidden,true);assert.equal(p.$('loginRecoveryLabel').hidden,false);assert.equal(p.$('loginUseRecovery').getAttribute('aria-pressed'),'true');
    assert.equal(Node.focused,p.$('loginRecovery'));assert(p.$('loginIntro').textContent.includes('recovery codes'));
    p.$('loginRecovery').value='aaaa-bbbb-cccc-dddd';await p.$('loginCodeForm').emit('submit');
    assert.deepEqual(plain(p.requests[1]),['/api/v1/auth/login/two-factor',{challenge:'asc_two',code:'aaaa-bbbb-cccc-dddd'}]);
    assert.deepEqual(plain(p.went),[],'the note about the used code is shown first');
    assert.equal(p.$('loginDone').hidden,false);assert(p.$('loginDoneText').textContent.includes('1 is left'));assert.equal(p.$('loginContinue').getAttribute('href'),'/manga');assert.equal(Node.focused,p.$('loginContinue'));
    await p.$('loginUseRecovery').emit('click');assert.equal(p.$('loginUseRecovery').getAttribute('aria-pressed'),'false','and back to the app code');
  }
  {
    // The step is over (5 minutes or too many wrong codes): back to name and password, with the reason; "Start again" does the same.
    const p=loginPage([{status:200,body:{two_factor:true,challenge:'asc_three'}},{status:410,body:{detail:'This sign-in step is over (it lasts 5 minutes). Enter your name and password again.'}},
      {status:200,body:{two_factor:true,challenge:'asc_four'}}]);await settle();
    p.$('loginName').value='anna';p.$('loginPassword').value='anna-password';await p.$('loginForm').emit('submit');
    p.$('loginCode').value='123456';await p.$('loginCodeForm').emit('submit');
    assert.equal(p.$('loginForm').hidden,false);assert.equal(p.$('loginCodeForm').hidden,true);assert(p.$('loginError').textContent.includes('Enter your name and password again'));
    assert.equal(p.$('loginIntro').textContent,'Sign in to continue.');assert.equal(Node.focused,p.$('loginName'));
    p.$('loginPassword').value='anna-password';await p.$('loginForm').emit('submit');
    assert.equal(p.$('loginCodeForm').hidden,false);await p.$('loginCodeBack').emit('click');
    assert.equal(p.$('loginForm').hidden,false);assert.equal(p.$('loginError').textContent,'');
  }
  {
    // Owner recovery is offered only when the instance has backup recovery codes.
    const p=loginPage([{status:401,body:{detail:'That is not one of this instance\'s backup recovery codes.'}},{status:200,body:{recovered:true,user:'olga'}}],
      {method:'forms',signed_in:false,setup_required:false,fallback:false,owner_recovery:true});await settle();
    assert.equal(p.$('loginOwnerRecovery').hidden,false);
    await p.$('loginOwnerRecoveryForm').emit('submit');assert.equal(p.requests.length,0);assert(p.$('loginOwnerRecoveryNote').textContent.includes('Enter a backup recovery code'));
    p.$('loginOwnerRecoveryCode').value='nope';p.$('loginOwnerRecoveryPassword').value='new-password-1';await p.$('loginOwnerRecoveryForm').emit('submit');
    assert(p.$('loginOwnerRecoveryNote').textContent.includes('not one of'));
    p.$('loginOwnerRecoveryCode').value='backup-code';await p.$('loginOwnerRecoveryForm').emit('submit');
    assert.deepEqual(plain(p.requests[1]),['/api/v1/auth/owner-recovery',{recovery_code:'backup-code',password:'new-password-1'}]);
    assert(p.$('loginOwnerRecoveryNote').textContent.includes('Sign in above as olga'));assert.equal(p.$('loginName').value,'olga');assert.equal(p.$('loginOwnerRecoveryPassword').value,'');
    assert.deepEqual(plain(p.went),[],'recovery does not sign in by itself');
  }

  /* ---------- 3. found by the search box ---------- */
  const words=read('reimagined.js').match(/\{label:'Security'[^}]*\}/)[0];
  for(const word of ['two-factor','2fa','authenticator','recovery codes','owner transfer'])assert(words.includes(word),'Security is found by "'+word+'"');
  console.log('ui_v061_two_factor: ok');
})().catch(error=>{console.error(error);process.exit(1);});
