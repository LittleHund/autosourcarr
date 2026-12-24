// 0.6.1 connecting Mihon without typing: the shared cards of reader-connect.js (what each QR code holds, the links to
// tap on the phone itself, the key only in a URL fragment, nothing without a key), Status -> Reader setup using them,
// and Settings -> Security showing them right after a reader key is created. No browser needed.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=file=>fs.readFileSync(path.join(root,file),'utf8');
const plain=value=>JSON.parse(JSON.stringify(value));
const KEY='asr_'+'0123456789abcdef'.repeat(4);
const setup=(more={})=>({address:'https://manga.example.org',repository_url:'https://manga.example.org/api/reader/repo/index.min.json',
  mihon_link:'mihon://extension-store?url=https%3A%2F%2Fmanga.example.org%2Fapi%2Freader%2Frepo%2Findex.min.json',
  tachiyomi_link:'tachiyomi://add-repo?url=https%3A%2F%2Fmanga.example.org%2Fapi%2Freader%2Frepo%2Findex.min.json',
  add_page_url:'https://manga.example.org/api/reader/repo/add',connect_page_url:'https://manga.example.org/api/reader/repo/connect',
  slots:[1,2].map(slot=>({slot,source_name:slot===1?'AutoSourcarr':'AutoSourcarr (2)',source_id:String(slot),address:'https://manga.example.org',
    settings_text:`Server ${slot} address: https://manga.example.org\nServer ${slot} reader key: `})),
  extension:{available:true,version_name:'1.4.6001',slots:2,signed_for_release:true},warnings:[],...more});

/* ---------- 1. the plain model ---------- */
{
  const C=require(path.join(root,'reader-connect.js'));
  const data=C.model(setup(),2,KEY);
  assert.deepEqual(data.cards.map(card=>card.key),['add','connect']);assert.equal(data.slot,2);assert.deepEqual(data.notes,[]);
  const [add,connect]=data.cards;
  // Code 1 holds the https address of the "Add to Mihon" page (a phone camera opens that), not the app link.
  assert.equal(add.qr,'https://manga.example.org/api/reader/repo/add');
  assert.deepEqual(add.links.map(link=>[link.text,link.href]),[['Open on this phone',add.qr],['Open in Mihon',setup().mihon_link],['Older Mihon or a fork',setup().tachiyomi_link]]);
  assert.equal(add.copy,setup().repository_url);assert(add.note.includes('Browse → Extensions'));
  // Code 2 holds the "Connect Mihon" page; slot, address and key are in the fragment only.
  const address=new URL(connect.qr);
  assert.equal(address.origin+address.pathname,'https://manga.example.org/api/reader/repo/connect');
  assert.equal(address.search,'','nothing in the query: a query reaches the server and its logs');
  assert.deepEqual(plain([...new URLSearchParams(address.hash.slice(1))]),[['s','2'],['a','https://manga.example.org'],['k',KEY]]);
  assert.deepEqual(connect.links,[{href:connect.qr,text:'Connect on this phone'}]);assert.equal(connect.copy,connect.qr);
  assert.equal(connect.manual,'Server 2 address: https://manga.example.org\nServer 2 reader key: '+KEY);
  assert(connect.note.includes('AutoSourcarr (2)'));
  assert.equal(C.connectAddress(setup(),setup().slots[0],' '+KEY+' '),'https://manga.example.org/api/reader/repo/connect#s=1&a=https%3A%2F%2Fmanga.example.org&k='+KEY);
  // Characters that would end the fragment or a value are encoded.
  const odd=new URL(C.connectAddress(setup({address:'https://manga.example.org/sub path'}),{slot:3,address:'https://manga.example.org/sub path'},'a&b=c#d+e'));
  assert.deepEqual(plain([...new URLSearchParams(odd.hash.slice(1))]),[['s','3'],['a','https://manga.example.org/sub path'],['k','a&b=c#d+e']]);
  // An unknown slot falls back to the first one.
  assert.equal(C.model(setup(),9,KEY).slot,1);

  // Without a key nothing is drawn or linked for the second card: only how to get one.
  const bare=C.model(setup(),1,'  ');
  assert.equal(bare.cards[1].qr,'');assert.deepEqual(bare.cards[1].links,[]);assert.equal(bare.cards[1].copy,'');assert.equal(bare.cards[1].manual,'');
  assert(bare.cards[1].note.includes('Settings → Security'));assert.equal(bare.cards[0].qr,add.qr,'the first card needs no key');
  assert.equal(C.model(setup(),1,'',{noKeyNote:'Paste one above.'}).cards[1].note,'Paste one above.');
  assert(!JSON.stringify(bare).includes('asr_'));
  // Without the public address there are no codes; a key that was just created is still shown, as text.
  const offline=setup({address:'',repository_url:'',mihon_link:'',tachiyomi_link:'',add_page_url:'',connect_page_url:'',warnings:['Set AUTOSOURCARR_PUBLIC_URL to the address phones use to reach this server.']});
  for(const slot of offline.slots){slot.address='';}
  const noAddress=C.model(offline,1,KEY,{warnings:true});
  assert.deepEqual(noAddress.cards.map(card=>[card.key,card.title,card.qr]),[['connect','Your reader key','']]);assert(noAddress.cards[0].manual.endsWith(KEY));
  assert.equal(noAddress.notes.length,2);assert(noAddress.notes[0].includes('AUTOSOURCARR_PUBLIC_URL'));
  assert.equal(C.model(offline,1,KEY,{addressHint:'Go back.'}).notes[0],'Go back.');
  // No setup answer at all (it could not be loaded): the key alone.
  assert.deepEqual(C.model(null,1,KEY).cards.map(card=>[card.title,card.manual,card.qr]),[['Your reader key',KEY,'']]);assert.deepEqual(C.model(null,1,KEY).notes,[]);
  // Only web addresses and the two app links become links.
  const hostile=C.model(setup({add_page_url:'javascript:alert(1)',mihon_link:'javascript:alert(2)',tachiyomi_link:'data:text/html,x',connect_page_url:'javascript:alert(3)'}),1,KEY);
  assert(!JSON.stringify(hostile).includes('javascript:')&&!JSON.stringify(hostile).includes('data:text'));
  const halfHostile=C.model(setup({mihon_link:'javascript:alert(2)'}),1,KEY);
  assert.deepEqual(halfHostile.cards[0].links.map(link=>link.text),['Open on this phone','Older Mihon or a fork']);
}

/* ---------- a small page stand-in ---------- */
class Node{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.children=[];this.parent=null;this.attributes={};this.listeners={};this.text='';this.html='';this.id='';this.className='';this.hidden=false;this.value='';this.dataset={};this.open=false;}
  setAttribute(key,value){this.attributes[key]=String(value);if(key==='id')this.id=String(value);if(key==='value')this.value=String(value);if(key==='class')this.className=String(value);}
  getAttribute(key){return key in this.attributes?this.attributes[key]:null;}
  append(...items){for(const item of items){const node=item instanceof Node?item:Object.assign(new Node('#text'),{text:String(item)});node.parent=this;this.children.push(node);}}
  after(node){node.parent=this.parent;const list=this.parent.children;list.splice(list.indexOf(this)+1,0,node);}
  replaceChildren(...items){this.children=[];this.text='';this.html='';this.append(...items);}
  get textContent(){return this.text+this.children.map(child=>child.textContent).join('');}
  set textContent(value){this.children=[];this.html='';this.text=String(value);}
  get innerHTML(){return this.html;}
  set innerHTML(value){this.children=[];this.text='';this.html=String(value);}
  get options(){return this.children.filter(child=>child.tagName==='OPTION');}
  addEventListener(name,handler){(this.listeners[name]||=[]).push(handler);}
  async emit(name){for(const handler of this.listeners[name]||[])await handler({type:name,target:this});}
  querySelectorAll(){return [];}
  all(test,out=[]){if(test(this))out.push(this);for(const child of this.children)child.all(test,out);return out;}
  find(test){return this.all(test)[0]||null;}
}
function pageContext(ids,more={}){
  const body=new Node('body'),head=new Node('head'),ready=[],drawn=[];
  for(const id of ids){const node=new Node(/Slot$|Kind$/.test(id)?'select':'div');node.setAttribute('id',id);body.append(node);}
  const context={console,setTimeout,clearTimeout,URL,URLSearchParams,JSON,Date,
    document:{head,readyState:'complete',getElementById:id=>body.find(node=>node.id===id),createElement:tag=>new Node(tag),createTextNode:text=>Object.assign(new Node('#text'),{text:String(text)}),
      querySelectorAll:()=>[],addEventListener:(name,handler)=>{if(name==='DOMContentLoaded')ready.push(handler);}},
    navigator:{clipboard:{writeText:async()=>{}}},
    localStorage:{getItem(){throw new Error('nothing is read from localStorage');},setItem(){throw new Error('nothing is written to localStorage');}},
    sessionStorage:{getItem(){throw new Error('nothing is read from sessionStorage');},setItem(){throw new Error('nothing is written to sessionStorage');}},
    qrcode:Object.assign(()=>{let value='';return {addData(text){value=text;},make(){drawn.push(value);},createSvgTag:()=>'<svg></svg>'};},{stringToBytesFuncs:{'UTF-8':()=>[]}}),
    ...more};
  context.globalThis=context;context.window=context;vm.createContext(context);
  return {context,body,head,ready,drawn,$:id=>body.find(node=>node.id===id),run:file=>vm.runInContext(read(file),context,{filename:file})};
}
const anchors=node=>node.all(item=>item.tagName==='A').map(item=>[item.textContent,item.getAttribute('href')]);
const settle=()=>new Promise(resolve=>setTimeout(resolve,0));

/* ---------- 2. drawing: text stays text, the slot choice redraws ---------- */
(async()=>{
  {
    const p=pageContext(['target']);p.run('reader-connect.js');
    const C=p.context.AutoSourcarrReaderConnect,named=setup();named.slots[0].source_name='<img src=x onerror=alert(1)>';
    C.mount(p.$('target'),{setup:named,key:KEY,warnings:true});
    const target=p.$('target');
    assert.equal(target.all(node=>node.html&&node.html!=='<svg></svg>').length,0,'only the QR drawing is set as HTML');
    assert(target.textContent.includes('<img src=x onerror=alert(1)>'),'a name is shown as text');
    assert.deepEqual(plain(p.drawn),['https://manga.example.org/api/reader/repo/add','https://manga.example.org/api/reader/repo/connect#s=1&a=https%3A%2F%2Fmanga.example.org&k='+KEY]);
    assert.deepEqual(plain(anchors(target).map(link=>link[0])),['Open on this phone','Open in Mihon','Older Mihon or a fork','Connect on this phone']);
    assert.equal(target.all(node=>node.getAttribute('data-testid')==='reader-connect-add').length,1);assert.equal(target.all(node=>node.getAttribute('data-testid')==='reader-connect-connect').length,1);
    assert.equal(target.all(node=>node.tagName==='BUTTON').map(node=>node.textContent).join('|'),'Copy repository address|Copy link');
    assert.equal(p.head.children.length,1,'the style is added once');
    // Another server slot: the second code and link change, the first stay.
    const select=target.find(node=>node.getAttribute('data-testid')==='reader-connect-slot');
    assert.equal(select.options.length,2);select.value='2';await select.emit('change');
    assert.equal(anchors(target)[3][1],'https://manga.example.org/api/reader/repo/connect#s=2&a=https%3A%2F%2Fmanga.example.org&k='+KEY);
    assert.equal(anchors(target).length,4,'the cards are replaced, not added to');assert.equal(p.head.children.length,1);
    // One slot: no choice to make.
    const single=pageContext(['target']);single.run('reader-connect.js');
    single.context.AutoSourcarrReaderConnect.mount(single.$('target'),{setup:setup({slots:[setup().slots[0]]}),key:''});
    assert.equal(single.$('target').all(node=>node.tagName==='SELECT').length,0);
    assert.deepEqual(plain(single.drawn),['https://manga.example.org/api/reader/repo/add'],'without a key only the first code is drawn');
    assert.deepEqual(plain(anchors(single.$('target')).map(link=>link[0])),['Open on this phone','Open in Mihon','Older Mihon or a fork']);
  }

  /* ---------- 3. Status -> Reader setup ---------- */
  {
    const requests=[];
    const p=pageContext(['readerSetupPanel','readerSetupSlot','readerSetupKey','readerSetupRefresh','readerSetupCodes','readerSetupStatus'],
      {api:async(address,options)=>{requests.push(address);return setup();},downloadBlob(){}});
    p.context.document.readyState='loading';
    p.run('reader-connect.js');p.run('reader-setup.js');
    for(const handler of p.ready)handler();
    await p.context.loadReaderSetup();
    assert.equal(p.$('readerSetupSlot').options.length,2);assert(p.$('readerSetupStatus').textContent.includes('Reader extension 1.4.6001'));
    // No key pasted: the first code and its links, and for the second only how to get one.
    assert.deepEqual(plain(p.drawn),['https://manga.example.org/api/reader/repo/add']);
    assert(p.$('readerSetupCodes').textContent.includes('Paste a reader key above'));
    assert.deepEqual(plain(anchors(p.$('readerSetupCodes')).map(link=>link[0])),['Open on this phone','Open in Mihon','Older Mihon or a fork']);
    // A pasted key and slot 2.
    p.$('readerSetupKey').value=KEY;p.$('readerSetupSlot').value='2';await p.$('readerSetupSlot').emit('change');
    assert.equal(anchors(p.$('readerSetupCodes'))[3][1],'https://manga.example.org/api/reader/repo/connect#s=2&a=https%3A%2F%2Fmanga.example.org&k='+KEY);
    assert.equal(p.drawn.at(-1),anchors(p.$('readerSetupCodes'))[3][1]);
    assert.deepEqual(requests,['/api/v1/reader-extension/setup'],'the key is never sent');
    const html=read('index.html'),script=read('reader-setup.js');
    for(const id of ['readerSetupPanel','readerSetupSlot','readerSetupKey','readerSetupRefresh','readerSetupCodes','readerSetupStatus'])assert(html.includes(`id="${id}"`),id);
    assert(html.indexOf('/static/reader-connect.js')>html.indexOf('qrcode-generator')&&html.indexOf('/static/reader-connect.js')<html.indexOf('/static/reader-setup.js'));
    assert(!/innerHTML/.test(script),'reader-setup.js draws through the shared cards');
  }

  /* ---------- 4. Settings -> Security: a new reader key gets both cards ---------- */
  {
    const ids=['settingsSecurityPane','securityRefresh','securityShowToken','securityEventKind','securitySignOut','securityRegenerateToken','securitySetOwnPassword','securityOwnPasswordValue','securityOwnPassword',
      'securityCreateKey','securityKeyKind','securityKeyName','securityNewKey','securityCreateUser','securityUserName','securityUserPassword','securityUserRole','securityAdminToken','securityKeys','securityAccounts',
      'securityAccountsPanel','securityEvents','securityWho'];
    const calls=[],toasts=[];let setupAnswer=()=>setup();
    const client={getMe:async()=>({user:'owner',role:'owner',via:'session'}),getKeys:async()=>({admin_token:'asa_x',keys:[]}),getAccounts:async()=>({items:[]}),
      createKey:async body=>{calls.push(['createKey',body]);return {id:'k1',name:body.name,kind:body.kind,secret:body.kind==='reader'?KEY:'ass_script'};},
      getReaderExtensionSetup:async()=>{calls.push(['setup']);return setupAnswer();}};
    const p=pageContext(ids,{apiV1:()=>client,api:async address=>{calls.push(['api',address]);return {kinds:[],items:[]};},toast:message=>toasts.push(message),Option:function(){return new Node('option');},
      location:{href:''},confirm:()=>true});
    p.run('reader-connect.js');p.run('accounts.js');
    assert.equal(p.$('securityNewKeyCodes'),null);
    p.$('securityKeyKind').value='reader';p.$('securityKeyName').value='Pixel';
    await p.$('securityCreateKey').onclick();
    assert.deepEqual(toasts,[]);assert.deepEqual(plain(calls[0]),['createKey',{name:'Pixel',kind:'reader',role:'reader'}]);
    assert(p.$('securityNewKey').innerHTML.includes(KEY)&&!p.$('securityNewKey').hidden,'the key itself is still shown');
    const box=p.$('securityNewKeyCodes');
    assert(box&&box.getAttribute('data-testid')==='security-new-key-codes');
    assert.equal(p.body.children.indexOf(box),p.body.children.indexOf(p.$('securityNewKey'))+1,'the cards follow the new-key note');
    assert(box.textContent.includes('Shown once'));
    assert.deepEqual(plain(anchors(box)),[['Open on this phone','https://manga.example.org/api/reader/repo/add'],['Open in Mihon',setup().mihon_link],['Older Mihon or a fork',setup().tachiyomi_link],
      ['Connect on this phone','https://manga.example.org/api/reader/repo/connect#s=1&a=https%3A%2F%2Fmanga.example.org&k='+KEY]]);
    assert.deepEqual(plain(p.drawn),['https://manga.example.org/api/reader/repo/add','https://manga.example.org/api/reader/repo/connect#s=1&a=https%3A%2F%2Fmanga.example.org&k='+KEY]);
    assert(calls.filter(call=>call[0]==='api').every(call=>!call[1].includes('asr_')),'the key is in no request address');
    // A script key gets no cards, and the earlier ones are taken away.
    p.$('securityKeyKind').value='script:guest';p.$('securityKeyName').value='backup';
    await p.$('securityCreateKey').onclick();
    assert.equal(p.$('securityNewKeyCodes').children.length,0);assert(p.$('securityNewKey').innerHTML.includes('ass_script'));
    assert.equal(calls.filter(call=>call[0]==='setup').length,1,'the setup is only read for a reader key');
    // The setup cannot be loaded: the key is still shown as text, with where to get the codes later.
    setupAnswer=()=>{throw new Error('offline');};
    p.$('securityKeyKind').value='reader';p.$('securityKeyName').value='Tablet';
    await p.$('securityCreateKey').onclick();
    const failed=p.$('securityNewKeyCodes');
    assert(failed.textContent.includes('could not be loaded: offline')&&failed.textContent.includes('Your reader key')&&failed.textContent.includes(KEY));
    assert.deepEqual(anchors(failed),[]);
    assert.equal(p.body.all(node=>node.id==='securityNewKeyCodes').length,1,'one box, reused');
    const html=read('index.html');
    assert(html.includes('id="securityNewKey"')&&html.includes('/static/accounts.js')&&html.includes('/static/reader-connect.js'));
  }
  await settle();
  console.log('PASS 0.6.1 reader connect: card contents, fragment-only key, links for the phone itself, Reader setup and Security after a new reader key');
})().catch(error=>{console.error(error);process.exit(1);});
