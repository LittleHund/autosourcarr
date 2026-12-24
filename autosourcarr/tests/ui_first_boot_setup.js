// 0.6.0 first-boot setup. Part 1: the step rules of setup-steps.js (order, which steps can be skipped, the
// "already set" state, the main button, the summary, the notice after an update). Part 2: setup-page.js driven through
// a whole first run and a second run on a small stand-in for the page, with every request answered by the test.
const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
const staticDir=__dirname+'/../app/static/';
const read=name=>fs.readFileSync(staticDir+name,'utf8');
const tick=()=>new Promise(resolve=>setImmediate(resolve));
const settle=async()=>{for(let i=0;i<8;i++)await tick();};

/* ---------- part 1: the rules ---------- */
const rules={URL};vm.createContext(rules);vm.runInContext(read('setup-steps.js'),rules);
// 0.6.1: what GET /api/v1/connections answers for the types: the seven metadata providers (each with an optional
// address and token), and others that are not providers to switch here (Komf needs an address, the rest are other groups).
const providerFields=[{key:'base_url',label:'Base URL',kind:'url',required:false},{key:'api_token',label:'API token (optional)',kind:'secret',required:false}];
const TYPES=[['anilist','AniList'],['mangaupdates','MangaUpdates'],['mangadex','MangaDex'],['myanimelist','MyAnimeList (Jikan)'],['kitsu','Kitsu'],['mangabaka','MangaBaka'],['bangumi','Bangumi']]
  .map(([type,label])=>({type,label,purpose:`Looks up ${label} titles to identify catalogue entries.`,multiple:false,fields:providerFields}))
  .concat([{type:'komf',label:'Komf',purpose:'Metadata from your Komf server.',multiple:false,fields:[{key:'url',label:'Address',kind:'url',required:true}]},
    {type:'flaresolverr',label:'FlareSolverr',purpose:'Solves Cloudflare challenges.',multiple:true,fields:[{key:'url',label:'Address',kind:'url',required:true}]},
    {type:'suwayomi',label:'Suwayomi',purpose:'Your main Suwayomi.',multiple:false,fields:[{key:'url',label:'Address',kind:'url',required:true}]}]);
const ON_BY_DEFAULT=['anilist','mangaupdates','mangadex'];
// As the server lists them: a provider that is on by default has a connection "default-<type>" until one is saved.
const listed=saved=>[...ON_BY_DEFAULT.filter(type=>!saved.some(item=>item.type===type)).map(type=>({id:'default-'+type,type,label:TYPES.find(item=>item.type===type).label,enabled:true,editable:true,source:'default',values:{}})),...saved];
const groupOf=require(staticDir+'connections.js').groupOf;
const S=rules.AutoSourcarrSetupSteps;
const plain=value=>JSON.parse(JSON.stringify(value));
function rulesTests(){
  assert.deepEqual(plain(S.STEPS.map(step=>step.key)),['welcome','owner','reach','sources','reader','library','metadata','icon','finish']);
  assert.deepEqual(plain(S.STEPS.map(step=>step.title)),['Welcome','Owner account','How you reach the app','Sources','Reader app','Your library','Metadata providers','App icon','Finish']);
  // Every step has one main button named after what it does.
  assert.deepEqual(plain(S.STEPS.map(step=>step.action)),['Start setup','Create account','Save address','Add sources','Create reader key','Connect Suwayomi','Save providers','Use this icon','Open AutoSourcarr']);
  assert.throws(()=>{S.STEPS[0].key='x';S.STEPS.push({});});

  const fresh={auth:{method:'forms',setup_required:true,signed_in:false}};
  const signed={auth:{method:'forms',setup_required:false,signed_in:true,user:'ada',role:'owner'},settings:{},repositories:[],installed:0,readerKeys:0,suwayomi:null,imports:0,providers:{}};
  // Skipping: never Welcome, Owner account or Finish; nothing can be skipped while the owner is missing.
  assert.deepEqual(plain(S.STEPS.filter(step=>S.canSkip(step.key,signed)).map(step=>step.key)),['reach','sources','reader','library','metadata','icon']);
  assert.deepEqual(plain(S.STEPS.filter(step=>S.canSkip(step.key,fresh)).map(step=>step.key)),[]);
  assert.equal(S.canSkip('owner',signed),false);assert.equal(S.canSkip('nothing',signed),false);
  // Without an owner, or signed out, nothing behind the owner step opens.
  assert.equal(S.lastReachable(fresh),1);assert.equal(S.lastReachable({auth:{setup_required:false,signed_in:false}}),1);assert.equal(S.lastReachable(signed),8);

  // "Already set": nothing on a new instance.
  for(const step of S.STEPS)if(step.key!=='owner')assert.equal(S.already(step.key,signed).done,false,step.key);
  assert.equal(S.already('owner',fresh).done,false);assert.equal(S.already('reach',null).done,false);
  // The owner: forms, the browser window, and the sign-in portal each say where the account comes from.
  assert.match(S.already('owner',signed).line,/owner account already exists\. You are signed in as ada \(owner\)\./);
  // External sign-in (0.6.0): who the owner is and that it comes from AUTH_OWNER_EXTERNAL_USER; never a password.
  const external=extra=>({auth:{method:'external',setup_required:false,signed_in:true,user:'ada',role:'owner',owner:'ada',owner_bound:true,...extra}});
  assert.equal(S.already('owner',external()).line,'You are signed in as ada (owner). AUTH_OWNER_EXTERNAL_USER names you as the owner. Your sign-in portal checks who you are (AUTH_METHOD is external), so AutoSourcarr keeps no password.');
  assert.match(S.already('owner',external({user:'bob',role:'admin'})).line,/^You are signed in as bob \(admin\)\. The owner is ada, the account named in AUTH_OWNER_EXTERNAL_USER\./);
  assert.match(S.already('owner',external({user:'kim',role:'guest',owner:null})).line,/The owner is the account named in AUTH_OWNER_EXTERNAL_USER\./);
  // An older server that does not say whether an owner is bound still counts as done.
  assert.equal(S.already('owner',{auth:{method:'external',signed_in:true,user:'ada',role:'owner'}}).done,true);
  // No owner bound yet: not done, nothing to create, and the summary says what to set instead of "Skipped".
  const unbound=external({user:'bob',role:'admin',owner:null,owner_bound:false});
  assert.equal(S.ownerUnbound(unbound),true);assert.equal(S.ownerUnbound(external()),false);assert.equal(S.ownerUnbound({auth:{method:'forms',signed_in:true,owner_bound:false}}),false);
  assert.equal(S.already('owner',unbound).done,false);assert.equal(S.mainLabel('owner',unbound,{}),'Continue');assert.equal(S.canSkip('owner',unbound),false);
  assert.equal(S.lastReachable(unbound),8,'the other steps stay reachable for the admin');
  const missing=plain(S.summary({},unbound))[0];
  assert.equal(missing.status,'missing');assert.match(missing.text,/No owner is bound yet\. Set the environment variable AUTH_OWNER_EXTERNAL_USER .* then restart AutoSourcarr\./);
  // An admin who is not the owner reads who the owner is, with forms and basic sign-in too.
  assert.equal(S.already('owner',{auth:{method:'forms',signed_in:true,user:'bob',role:'admin',owner:'ada'}}).line,'The owner account is ada. You are signed in as bob (admin).');
  assert.match(S.already('owner',{auth:{method:'basic',signed_in:true,user:'bob',role:'admin',owner:'ada'}}).line,/^You are signed in as bob \(admin\)\. The owner account is ada\. The browser's sign-in window/);
  assert.match(S.already('owner',{auth:{method:'basic',signed_in:true,user:'ada',role:'owner'}}).line,/browser's sign-in window .*AUTH_METHOD is basic/);
  // A value from an environment variable counts as done and names the variable.
  // The built-in default address is nobody's choice: not "already set" until it is saved or set by a variable.
  assert.equal(S.already('reach',{...signed,settings:{AUTOSOURCARR_PUBLIC_URL:{value:'http://127.0.0.1:8282',environment:false,saved:false}}}).done,false);
  assert.equal(S.mainLabel('reach',{...signed,settings:{AUTOSOURCARR_PUBLIC_URL:{value:'http://127.0.0.1:8282',environment:false,saved:false}}},{}),'Save address');
  const env={...signed,settings:{AUTOSOURCARR_PUBLIC_URL:{value:'https://manga.example.org',environment:true},APP_ICON:{value:'gold',environment:true,saved:false},AUTOSOURCARR_READER_API_TOKEN:{set:true,environment:true}}};
  assert.equal(S.already('reach',env).line,'Already set: https://manga.example.org. It is set by the environment variable AUTOSOURCARR_PUBLIC_URL.');
  assert.equal(S.already('icon',env).line,'Already set: Gold gear. It is set by the environment variable APP_ICON.');
  assert.equal(S.already('reader',env).line,'Already set: a reader key is saved. It is set by the environment variable AUTOSOURCARR_READER_API_TOKEN.');
  assert.equal(S.already('reach',{...signed,settings:{AUTOSOURCARR_PUBLIC_URL:{value:'http://nas:8282',environment:false,saved:true}}}).line,'Already set: http://nas:8282.');
  // The default icon that nobody chose is not "already set"; a saved choice is.
  assert.equal(S.already('icon',{...signed,settings:{APP_ICON:{value:'classic',environment:false,saved:false}}}).done,false);
  assert.equal(S.already('icon',{...signed,settings:{APP_ICON:{value:'classic',environment:false,saved:true}}}).line,'Already set: Classic.');
  // Sources need a repository and at least one installed extension.
  assert.equal(S.already('sources',{...signed,repositories:['https://x/index.min.json'],installed:0}).done,false);
  assert.equal(S.already('sources',{...signed,repositories:['a','b'],installed:1}).line,'Already set: 2 repositories and 1 installed extension.');
  assert.equal(S.already('reader',{...signed,readerKeys:2}).line,'Already set: 2 reader keys. Create another one for each extra phone.');
  assert.match(S.already('library',{...signed,suwayomi:{url:'http://suwayomi:4567',environment:true}}).line,/main Suwayomi is connected \(http:\/\/suwayomi:4567\)\. It is set by the environment variable MAIN_SUWAYOMI_URL\./);
  assert.equal(S.already('library',{...signed,imports:1}).line,'Already set: 1 backup import on this instance.');
  // 0.6.1: the provider list is the server's: every metadata provider type, with its label, purpose and real state.
  assert.equal(S.PROVIDERS,undefined,'no fixed provider list');
  const offered=S.providers({types:TYPES,connections:listed([{id:'kitsu-1',type:'kitsu',enabled:true,editable:true,source:'saved',values:{}},{id:'bangumi-1',type:'bangumi',enabled:false,editable:false,source:'settings',values:{}}])},groupOf);
  assert.deepEqual(plain(offered.map(item=>[item.type,item.label,item.enabled,item.chosen,item.locked])),[['anilist','AniList',true,false,false],['mangaupdates','MangaUpdates',true,false,false],['mangadex','MangaDex',true,false,false],
    ['myanimelist','MyAnimeList (Jikan)',false,false,false],['kitsu','Kitsu',true,true,false],['mangabaka','MangaBaka',false,false,false],['bangumi','Bangumi',false,true,true]]);
  assert.equal(offered[0].connection.id,'default-anilist');assert.equal(offered[3].connection,null);assert.match(offered[5].purpose,/MangaBaka/);
  // A provider type the page has never heard of is offered too, placed by what the server says about it.
  assert.deepEqual(plain(S.providers({types:[{type:'newsite',label:'New Site',purpose:'Looks up New Site titles to identify catalogue entries.',fields:[]}],connections:[]},groupOf).map(item=>item.label)),['New Site']);
  assert.deepEqual(plain(S.providers(null,groupOf)),[]);assert.deepEqual(plain(S.providers({types:TYPES},null)),[]);
  // "Already set": the providers that are only on by default are nobody's choice; a saved switch is.
  assert.equal(S.already('metadata',{...signed,providers:S.providers({types:TYPES,connections:listed([])},groupOf)}).done,false);
  assert.equal(S.already('metadata',{...signed,providers:offered}).line,'Already set: AniList, MangaUpdates, MangaDex, Kitsu are on.');
  const allOff=S.providers({types:TYPES,connections:ON_BY_DEFAULT.map(type=>({id:type+'-1',type,enabled:false,editable:true,source:'saved',values:{}}))},groupOf);
  assert.equal(S.already('metadata',{...signed,providers:allOff}).line,'Already set: every provider is off.');
  assert.equal(S.already('metadata',{...signed,providers:allOff.map(item=>item.type==='anilist'?{...item,enabled:true}:item)}).line,'Already set: AniList is on.');
  // The icon sets follow the server's allowed values; a set without a name here shows under its own.
  assert.deepEqual(plain(S.iconSets(['gold','classic','neon'])),[['gold','Gold gear'],['classic','Classic'],['neon','neon']]);assert.equal(S.iconSets([]),S.ICON_SETS);assert.equal(S.iconSets(undefined),S.ICON_SETS);
  assert.equal(S.already('icon',{...signed,settings:{APP_ICON:{value:'neon',saved:true,choices:['classic','neon']}}}).line,'Already set: neon.');
  // The proxy secret: 32 letters and digits from the browser's random source; bytes that would favour a character are skipped.
  let asked=0;const source={getRandomValues(bytes){asked++;for(let i=0;i<bytes.length;i++)bytes[i]=i%2?255:(i*7+asked)%248;return bytes;}};
  const secret=S.randomSecret(source);
  assert.match(secret,/^[A-Za-z0-9]{32}$/);assert(asked>=1);assert(new Set(secret).size>8,'not one repeated character');
  assert.equal(S.randomSecret(null),'');assert.equal(S.randomSecret({}),'');
  assert.equal(S.proxySecretLine('abc'),'proxy_set_header X-AutoSourcarr-Proxy-Secret "abc";');

  // The main button: named after the action; "Continue" when the step is already done or was just done; the action again after an edit.
  assert.equal(S.mainLabel('reach',signed,{}),'Save address');
  assert.equal(S.mainLabel('reach',env,{}),'Continue');
  assert.equal(S.mainLabel('reach',env,{dirty:true}),'Save address');
  assert.equal(S.mainLabel('reader',signed,{acted:true}),'Continue');
  assert.equal(S.mainLabel('reader',signed,{acted:true,dirty:true}),'Create reader key');
  assert.equal(S.mainLabel('welcome',env,{}),'Start setup');assert.equal(S.mainLabel('finish',env,{acted:true}),'Open AutoSourcarr');

  assert.deepEqual(plain(S.progress(0)),{text:'Step 1 of 9',percent:11});assert.deepEqual(plain(S.progress(8)),{text:'Step 9 of 9',percent:100});
  assert.equal(S.progress(99).text,'Step 9 of 9');

  // The summary: a line per step between Welcome and Finish: done here, already set, or Skipped.
  const summary=plain(S.summary({owner:{status:'done',text:'Owner account ada created.'},icon:{status:'done',text:'App icon: Gold gear.'}},{...signed,readerKeys:1}));
  assert.deepEqual(summary.map(item=>item.key),['owner','reach','sources','reader','library','metadata','icon']);
  assert.deepEqual(summary.map(item=>item.status),['done','skipped','skipped','already','skipped','skipped','done']);
  assert.equal(summary[0].text,'Owner account ada created.');assert.match(summary[1].text,/^Skipped\./);assert.match(summary[3].text,/^Already set: 1 reader key\./);
  assert.equal(plain(S.summary(null,signed))[0].status,'already');

  // The notice after an update.
  const changes=[{revision:1,notes:['First.',' Second. ']},{revision:2,notes:['Third.','',7]},null];
  assert.deepEqual(plain(S.changeNotes(changes)),['First.','Second.','Third.']);assert.deepEqual(plain(S.changeNotes(undefined)),[]);
  assert.equal(S.decide({fresh:true,ask:true,changes}),'setup');assert.equal(S.decide({fresh:false,ask:true,changes}),'ask');
  assert.equal(S.decide({fresh:false,ask:true,changes:[]}),'none');assert.equal(S.decide({fresh:false,ask:false,changes}),'none');
  assert.equal(S.decide({completed:true}),'none');assert.equal(S.decide(null),'none');

  assert.equal(S.validPassword('',''),'Enter a password.');assert.equal(S.validPassword('short','short'),'Use at least 8 characters.');
  assert.equal(S.validPassword('long-enough','long-enougH'),'The two passwords are not the same.');assert.equal(S.validPassword('long-enough','long-enough'),'');
  assert.equal(S.addressProblem(''),'');assert.equal(S.addressProblem('https://manga.example.org/'),'');
  assert.match(S.addressProblem('manga.example.org'),/starts with http/);assert.match(S.addressProblem('ftp://x'),/must start with http/);assert.match(S.addressProblem('https://me:pw@x'),/Leave the user name and password out/);
  assert(S.isKeiyoushi(S.KEIYOUSHI)&&S.isKeiyoushi('https://raw.githubusercontent.com/keiyoushi/extensions/repo/index.min.json')&&!S.isKeiyoushi('https://evil.example/keiyoushi/extensions/'));
  assert(S.loopback('127.0.0.1')&&S.loopback('::1')&&!S.loopback('172.18.0.3'));

  // Suggested extensions (0.6.0): by package name, in the fixed order, only what the list has, at most eight.
  const pkg=name=>'eu.kanade.tachiyomi.extension.'+name,ext=(name,extra={})=>({pkgName:pkg(name),name,...extra});
  const list=[ext('zz.unknown'),ext('all.webtoons'),ext('en.comickfan'),ext('all.comicklive'),ext('all.mangadex'),null,{name:'no package'}];
  assert.deepEqual(plain(S.suggested(list).map(item=>item.name)),['all.mangadex','all.comicklive','all.webtoons'],'a moved package counts once, missing ones are left out');
  assert.deepEqual(plain(S.suggested([])),[]);assert.deepEqual(plain(S.suggested(null)),[]);
  assert.equal(S.suggested(S.SUGGESTED.flat().map(name=>({pkgName:name,name}))).length,8);
  for(const name of S.SUGGESTED.flat())assert.match(name,/^eu\.kanade\.tachiyomi\.extension\.[a-z]+\.[a-z0-9]+$/);
  // Adult: the index's content warning. index.pb marks it with 2 or 3, the older index.min.json with any value but 0.
  const pb={storeIndexUrl:S.KEIYOUSHI},old={storeIndexUrl:'https://x.example/index.min.json'};
  assert.deepEqual([0,1,2,3,'3'].map(contentWarning=>S.adult({...pb,contentWarning})),[false,false,true,true,true]);
  assert.deepEqual([0,1,'0'].map(contentWarning=>S.adult({...old,contentWarning})),[false,true,false]);
  assert.deepEqual(['SAFE','safe','NSFW','MIXED','',null,undefined,true,false].map(contentWarning=>S.adult({contentWarning})),[false,false,true,true,false,false,false,true,false]);
  assert.equal(S.adult(null),false);
}

/* ---------- part 2: the page ---------- */
class FakeNode{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.children=[];this.parent=null;this.attributes={};this.listeners={};this.style={};this.hidden=false;this.disabled=false;this.value='';this.checked=false;this.text='';this.id='';this.type='';this.name='';this.focused=0;}
  setAttribute(key,value){
    this.attributes[key]=String(value);
    if(key==='id')this.id=String(value);else if(key==='value')this.value=String(value);else if(key==='type')this.type=String(value);else if(key==='name')this.name=String(value);
    else if(key==='checked')this.checked=true;else if(key==='disabled')this.disabled=true;else if(key==='hidden')this.hidden=true;
  }
  getAttribute(key){return key in this.attributes?this.attributes[key]:null;}
  append(...items){for(const item of items){const node=item instanceof FakeNode?item:Object.assign(new FakeNode('#text'),{text:String(item)});node.parent=this;this.children.push(node);}}
  replaceChildren(...items){this.children=[];this.text='';this.append(...items);}
  get textContent(){return this.text+this.children.map(child=>child.textContent).join('');}
  set textContent(value){this.children=[];this.text=String(value);}
  set innerHTML(value){this.children=[];this.text='';this.html=String(value);}
  get isConnected(){let node=this;while(node.parent)node=node.parent;return node.tagName==='BODY';}
  addEventListener(name,handler){(this.listeners[name]||=[]).push(handler);}
  dispatchEvent(event){event.target||=this;return this.emit(event.type,event);}
  async emit(name,event={}){
    event.type=name;event.target||=this;event.preventDefault||=()=>{};
    for(let node=this;node;node=node.parent)for(const handler of node.listeners[name]||[])await handler(event);
  }
  focus(){this.focused++;FakeNode.active=this;}
  contains(other){for(let node=other;node;node=node.parent)if(node===this)return true;return false;}
  find(test){if(test(this))return this;for(const child of this.children){const found=child.find(test);if(found)return found;}return null;}
  all(test,out=[]){if(test(this))out.push(this);for(const child of this.children)child.all(test,out);return out;}
}
const STATIC_IDS=['setupBrandIcon','setupProgressText','setupBar','setupBarFill','setupSteps','setupLeave','setupIcon','setupTitle','setupLead','setupForm','setupCard','setupError','setupBack','setupSkip','setupNext'];
function page(routes,options={}){
  const body=new FakeNode('body'),requests=[],session=new Map(Object.entries(options.session||{}));
  for(const id of STATIC_IDS){const node=new FakeNode(id==='setupForm'?'form':'div');node.setAttribute('id',id);body.append(node);}
  // As in setup.html: the card and the buttons are inside the form.
  const form=body.find(node=>node.id==='setupForm');
  for(const id of ['setupCard','setupError','setupBack','setupSkip','setupNext']){const node=body.find(item=>item.id===id);body.children.splice(body.children.indexOf(node),1);form.append(node);}
  const location={hash:options.hash||'',assigned:'',assign(url){this.assigned=url;},reload(){}};
  const context={console,setTimeout,clearTimeout,AbortController,URL,Date,Math,JSON,
    Event:class{constructor(type,init){this.type=type;Object.assign(this,init);}},
    document:{title:'',getElementById:id=>body.find(node=>node.id===id),createElement:tag=>new FakeNode(tag),createTextNode:text=>Object.assign(new FakeNode('#text'),{text:String(text)}),
      querySelector:selector=>{const name=/input\[name=(\w+)\]:checked/.exec(selector)?.[1];return name?body.find(node=>node.name===name&&node.checked):null;},querySelectorAll:()=>[]},
    scrollTo(){},location,navigator:{clipboard:{writeText:async()=>{}}},crypto:options.noRandom?{randomUUID:()=>'11111111-2222-4333-8444-555555555555'}:{randomUUID:()=>'11111111-2222-4333-8444-555555555555',getRandomValues:bytes=>{const made=require('crypto').randomBytes(bytes.length);for(let i=0;i<bytes.length;i++)bytes[i]=made[i];return bytes;}},
    sessionStorage:{getItem:key=>session.has(key)?session.get(key):null,setItem:(key,value)=>session.set(key,String(value)),removeItem:key=>session.delete(key)},
    localStorage:{getItem:()=>null,setItem(){throw new Error('setup must not write to localStorage');}},
    qrcode:Object.assign(()=>({addData(){},make(){},createSvgTag:()=>'<svg></svg>'}),{stringToBytesFuncs:{'UTF-8':()=>[]}}),
    fetch:async(path,init)=>{
      const method=init.method||'GET',request={method,path,body:init.body?JSON.parse(init.body):undefined,headers:init.headers};requests.push(request);
      const route=routes[`${method} ${path}`]??(path.startsWith('/api/v1/connections/')?routes[`${method} /api/v1/connections/*`]:undefined);
      const answer=typeof route==='function'?route(request):route;
      if(answer===undefined)return {ok:false,status:404,text:async()=>JSON.stringify({detail:`No route in the test for ${method} ${path}`})};
      if(answer instanceof Error)throw answer;
      const status=answer?.__status||200;
      return {ok:status<400,status,text:async()=>JSON.stringify(answer)};
    }};
  context.globalThis=context;context.window=context;vm.createContext(context);
  for(const file of ['generated/api-client.js','reader-connect.js','connections.js','setup-steps.js','setup-page.js'])vm.runInContext(read(file),context,{filename:file});
  const $=id=>body.find(node=>node.id===id);
  const api={body,requests,session,location,$,
    text:id=>$(id)?.textContent||'',card:()=>$('setupCard').textContent,
    next:async()=>{await $('setupForm').emit('submit');await settle();},
    click:async id=>{await $(id).emit('click');await settle();},
    type:async(id,value)=>{const node=$(id);assert(node,'no field '+id);node.value=value;await node.emit('input');},
    tick:async(id,on)=>{const node=$(id);assert(node,'no box '+id);node.checked=on;await node.emit('change');},
    button:label=>body.find(node=>node.tagName==='BUTTON'&&node.textContent===label),
    sent:(method,path)=>requests.filter(request=>request.method===method&&request.path===path),
    state:()=>({title:api.text('setupTitle'),next:api.text('setupNext'),skip:!$('setupSkip').hidden,back:!$('setupBack').hidden,progress:api.text('setupProgressText')})};
  return api;
}
const settingItem=(key,value,extra={})=>({key,value,secret:false,is_set:!!value,overridden_by_environment:false,saved_in_app:false,...extra});
function instance(overrides={}){
  // A new forms instance: no owner, nothing set; the test answers change as the setup acts.
  const world={owner:false,signedIn:false,completed:false,instance:'inst-A',forwarded:false,hostKnows:false,conflicts:0,settings:{AUTOSOURCARR_PUBLIC_URL:settingItem('AUTOSOURCARR_PUBLIC_URL','http://127.0.0.1:8282'),AUTH_TRUSTED_PROXIES:settingItem('AUTH_TRUSTED_PROXIES',''),APP_ICON:settingItem('APP_ICON','classic'),
    AUTOSOURCARR_READER_API_TOKEN:{...settingItem('AUTOSOURCARR_READER_API_TOKEN',''),secret:true},MAIN_SUWAYOMI_URL:settingItem('MAIN_SUWAYOMI_URL','')},
    repositories:[],keys:[],connections:[],extensions:[{pkgName:'eu.kanade.tachiyomi.extension.all.mangadex',name:'MangaDex',lang:'all',isInstalled:false},{pkgName:'x.comick',name:'Comick',lang:'en',isInstalled:false}],revision:1,...overrides};
  const routes={
    'GET /api/v1/auth/status':()=>({method:'forms',setup_required:!world.owner,setup_code_required:!world.owner,signed_in:world.signedIn,user:world.signedIn?'ada':'',role:world.signedIn?'owner':'none',notice:null,owner:world.signedIn&&world.owner?'ada':null,owner_bound:null,...(typeof world.auth==='function'?world.auth():world.auth||{})}),
    'POST /api/v1/auth/setup':request=>{if(request.body.setup_code!=='4711')return {__status:400,detail:'The setup code is not right.'};world.owner=true;world.signedIn=true;return {ok:true};},
    'GET /api/v1/setup':()=>({completed:world.completed,revision:'config-'+world.revision,fields:[],setup_revision:1,completed_revision:world.completed?(world.completedRevision??1):null,changes:world.completed?(world.changes||[]):[{revision:1,notes:['Setup is now a full page.']}],fresh:!world.completed,ask:false,forwarded:world.forwarded,remote_address:world.forwarded?'172.18.0.3':null,instance_id:world.instance,can_restart:false}),
    'GET /api/v1/settings':()=>({revision:'config-'+world.revision,groups:[{name:'All',items:Object.values(world.settings)}]}),
    'PUT /api/v1/settings':request=>{
      if(world.failSettings){const error=world.failSettings;world.failSettings=null;return error;}
      // As the server: a save must name the current revision, and anything that writes config.json moves it on.
      if(world.conflicts>0){world.conflicts--;world.revision++;return {__status:409,detail:'Settings changed elsewhere. Reload before saving; your changes were not applied.'};}
      if(request.body.revision!=='config-'+world.revision)return {__status:409,detail:'Settings changed elsewhere. Reload before saving; your changes were not applied.'};
      if(world.settingsRole&&world.settingsRole!=='owner'&&Object.keys(request.body.values).some(key=>key.startsWith('AUTH_')))return {__status:403,detail:'Only the owner can change it. Nothing was saved.'};
      // A secret is never sent back: only that one is set.
      for(const [key,value] of Object.entries(request.body.values)){world.settings[key]={...world.settings[key],value:world.settings[key]?.secret?null:value,is_set:!!value,saved_in_app:true,overridden_by_environment:false};}
      world.revision_before_last=world.revision;world.revision++;return {revision:'config-'+world.revision,restart_required:true,changed_keys:Object.keys(request.body.values)};
    },
    'GET /api/v1/source-repositories':()=>({revision:'repo-1',repositories:world.repositories.map(url=>({url,name:'Repository'}))}),
    'POST /api/v1/source-repositories/preview':request=>({url:request.body.url,name:'Keiyoushi',format:'index.pb',extension_count:2}),
    'POST /api/v1/source-repositories':request=>{world.repositories.push(request.body.url);return {revision:'repo-2',restart_required:true,repositories:world.repositories.map(url=>({url}))};},
    // The sources engine lists extensions only after it was told about the repositories.
    'GET /api/v1/source-extensions':()=>({extensions:world.hostKnows?world.extensions:[]}),
    'GET /api/v1/source-extensions?refresh=true':()=>({extensions:world.hostKnows?world.extensions:[]}),
    'POST /api/v1/source-browser/restart':()=>{world.hostKnows=true;return {__status:202,queued:true};},
    'POST /api/v1/source-extensions/eu.kanade.tachiyomi.extension.all.mangadex/action':()=>{world.extensions[0].isInstalled=true;return {extension:world.extensions[0]};},
    'GET /api/v1/keys':()=>({keys:world.keys}),
    'POST /api/v1/keys':request=>{const key={id:'k1',name:request.body.name,kind:request.body.kind,revoked:false};world.keys.push(key);return {...key,secret:'reader-secret-123'};},
    'GET /api/v1/reader-extension/setup':()=>({repository_url:'https://manga.example.org/api/reader/repo/index.min.json',mihon_link:'mihon://extension-store?url=x',tachiyomi_link:'tachiyomi://add-repo?url=x',address:'https://manga.example.org',add_page_url:'https://manga.example.org/api/reader/repo/add',connect_page_url:'https://manga.example.org/api/reader/repo/connect',slots:[{slot:1,source_name:'AutoSourcarr (1)',address:'https://manga.example.org',settings_text:'Address: https://manga.example.org\nKey: '}],warnings:[]}),
    'GET /api/v1/connections':()=>({revision:'conn-'+world.connections.length,types:TYPES,connections:listed(world.connections)}),
    'POST /api/v1/connections':request=>{
      if(request.body.revision!=='conn-'+world.connections.length)return {__status:409,detail:'The connections changed elsewhere.'};
      const connection={id:request.body.type+'-1',type:request.body.type,enabled:request.body.enabled!==false,editable:true,source:'saved',values:request.body.values||{}};world.connections.push(connection);world.revision++;return {revision:'conn-'+world.connections.length,connection,notice:''};},
    // As the server: a change of "default-<type>" saves that provider as a connection of its own.
    'PUT /api/v1/connections/*':request=>{
      if(request.body.revision!=='conn-'+world.connections.length)return {__status:409,detail:'The connections changed elsewhere.'};
      const id=decodeURIComponent(request.path.split('/').pop()),saved=world.connections.find(item=>item.id===id);
      if(saved)saved.enabled=request.body.enabled;
      else if(id.startsWith('default-')&&ON_BY_DEFAULT.includes(id.slice(8)))world.connections.push({id:id.slice(8)+'-1',type:id.slice(8),enabled:request.body.enabled,editable:true,source:'saved',values:{}});
      else return {__status:404,detail:'No such connection.'};
      return {revision:'conn-'+world.connections.length,notice:''};},
    'GET /api/v1/imports':()=>({runs:[]}),
    'POST /api/v1/setup/finish':request=>{if(world.failFinish){world.failFinish=false;return {__status:409,detail:'Settings changed elsewhere.'};}if(world.finishDown){world.finishDown=false;return {__status:500,detail:'The disk is full.'};}world.completed=true;world.completedRevision=1;return {completed:true,changed:[],restart_required:false,transaction:request.body.transaction};}
  };
  return {world,routes};
}

async function firstRun(){
  const {world,routes}=instance();
  const p=page(routes);await settle();
  // Welcome: what will happen and the list of steps; no Back, no Skip.
  assert.deepEqual(p.state(),{title:'Welcome',next:'Start setup',skip:false,back:false,progress:'Step 1 of 9'});
  for(const step of S.STEPS.slice(1))assert(p.card().includes(step.title),step.title);
  assert.equal(p.$('setupTitle').focused,1,'focus moves to the step title');
  assert.equal(p.sent('GET','/api/v1/settings').length,0,'nothing behind sign-in is asked for before an owner exists');
  await p.next();
  // Owner account: cannot be skipped while the owner is missing; the setup code is asked because /auth/status says so.
  assert.deepEqual(p.state(),{title:'Owner account',next:'Create account',skip:false,back:true,progress:'Step 2 of 9'});
  assert.equal(p.$('setupTitle').focused,2);
  assert(p.$('setupOwnerCode'),'the setup code field shows when the server asks for a code');
  assert.equal(p.$('setupOwnerPassword').type,'password');
  await p.next();assert.equal(p.text('setupError'),'Enter a name for the owner account.');assert.equal(p.state().title,'Owner account');
  await p.type('setupOwnerName','ada');await p.type('setupOwnerPassword','short');await p.type('setupOwnerConfirm','short');await p.next();
  assert.equal(p.text('setupError'),'Use at least 8 characters.');assert.equal(p.sent('POST','/api/v1/auth/setup').length,0);
  await p.type('setupOwnerPassword','correct horse');await p.type('setupOwnerConfirm','correct horse');await p.type('setupOwnerCode','0000');await p.next();
  // A refused request says what happened and what to do, and the buttons work again.
  assert.match(p.text('setupError'),/The setup code is not right\. Try again\./);assert.equal(p.$('setupNext').disabled,false);assert.equal(p.state().title,'Owner account');
  await p.type('setupOwnerCode','4711');await p.next();
  assert.deepEqual(p.sent('POST','/api/v1/auth/setup')[1].body,{username:'ada',password:'correct horse',setup_code:'4711'});
  // How you reach the app: skippable now. The built-in default address is not shown as set: the field is empty.
  assert.deepEqual(p.state(),{title:'How you reach the app',next:'Save address',skip:true,back:true,progress:'Step 3 of 9'});
  assert.equal(p.$('setupPublicUrl').value,'');assert.equal(p.$('setupPublicUrl').getAttribute('placeholder'),'https://manga.example.org');
  assert(!p.card().includes('Already set')&&!p.card().includes('127.0.0.1'));
  assert(p.card().includes('AUTOSOURCARR_PUBLIC_URL')&&p.card().includes('AUTH_TRUSTED_PROXIES')&&p.card().includes('takes effect after AutoSourcarr restarts'));
  // No address is offered to trust with one click, and none is shown for a direct request.
  assert.equal(p.button('Use this address'),null);assert(!p.card().includes('172.18.0.3'));
  assert(p.card().includes('the app believes the user name this address sends')&&p.card().includes('never a whole network'));
  // 0.6.0: the gateway keyword is offered with its warning, and only typed in when asked.
  assert(p.card().includes('the word gateway stands for')&&p.card().includes('they could send the identity header themselves'));
  assert.equal(p.$('setupProxies').value,'');assert.equal(p.$('setupProxies').disabled,false,'the owner may set the trusted proxy');
  // 0.6.1: the options for external sign-in are not offered on an instance that signs in with its own login page.
  assert(!p.card().includes('More for external sign-in'));for(const id of ['setupFallback','setupLocalNetworks','setupSecretGenerate'])assert.equal(p.$(id),null,id);
  await p.next();assert.equal(p.text('setupError'),'Enter the public address, or skip this step.');
  await p.type('setupPublicUrl','manga.example.org');await p.next();assert.match(p.text('setupError'),/starts with http/);
  await p.type('setupPublicUrl','https://manga.example.org');await p.type('setupProxies','172.18.0.3');
  // A failed save keeps the step, explains, and never leaves the buttons disabled.
  world.failSettings={__status:500,detail:'The disk is full.'};await p.next();
  assert.equal(p.text('setupError'),'The disk is full. Try again, or skip this step and do it later in Settings.');
  assert.equal(p.state().title,'How you reach the app');for(const id of ['setupBack','setupSkip','setupNext'])assert.equal(p.$(id).disabled,false,id);
  await p.next();
  assert.deepEqual(p.sent('PUT','/api/v1/settings').at(-1).body,{revision:'config-1',values:{AUTOSOURCARR_PUBLIC_URL:'https://manga.example.org',AUTH_TRUSTED_PROXIES:'172.18.0.3'}});
  // Sources: the default repository is ticked; adding it shows the extension list in the same step.
  assert.deepEqual(p.state(),{title:'Sources',next:'Add sources',skip:true,back:true,progress:'Step 4 of 9'});
  assert.equal(p.$('setupKeiyoushi').checked,true);
  await p.next();
  assert.deepEqual(p.sent('POST','/api/v1/source-repositories/preview')[0].body,{url:S.KEIYOUSHI});
  assert.deepEqual(p.sent('POST','/api/v1/source-repositories')[0].body,{url:S.KEIYOUSHI,revision:'repo-1'});
  assert.deepEqual(p.state(),{title:'Sources',next:'Continue',skip:true,back:true,progress:'Step 4 of 9'});
  // The new repository is applied to the sources engine, and only then does the list have extensions.
  assert.equal(p.sent('POST','/api/v1/source-browser/restart').length,1);
  assert(p.requests.findIndex(r=>r.path==='/api/v1/source-browser/restart')>p.requests.findIndex(r=>r.method==='POST'&&r.path==='/api/v1/source-repositories'));
  assert(!p.card().includes('No extensions were found'));
  assert.equal(p.$('setupKeiyoushi').disabled,true);assert(p.card().includes('MangaDex')&&p.card().includes('Comick'));
  // The well-known source is offered first, under "Suggested"; the rest follows in the searchable list.
  assert.deepEqual(names(p,'Suggested extensions'),['MangaDex']);assert.deepEqual(names(p,'Extensions'),['Comick']);
  assert.equal(p.text('setupExtensionSearch'),'');assert.equal(testid(p,'setup-extension-count').textContent,'1 shown.');
  // The list is searchable, and a search is not something to save.
  await p.type('setupExtensionSearch','dex');assert(p.card().includes('MangaDex')&&!p.card().includes('Comick'));assert.equal(p.state().next,'Continue');
  await p.body.find(node=>node.tagName==='BUTTON'&&node.getAttribute('aria-label')==='Install MangaDex').emit('click');await settle();
  assert.deepEqual(p.sent('POST','/api/v1/source-extensions/eu.kanade.tachiyomi.extension.all.mangadex/action')[0].body,{action:'install'});
  await p.next();
  // Reader app: a named key, then the codes; the key is never stored in the browser.
  assert.deepEqual(p.state(),{title:'Reader app',next:'Create reader key',skip:true,back:true,progress:'Step 5 of 9'});
  await p.type('setupReaderName','Pixel');await p.next();
  assert.deepEqual(p.sent('POST','/api/v1/keys')[0].body,{name:'Pixel',kind:'reader',role:'reader'});
  assert(p.card().includes('reader-secret-123')&&p.card().includes('1. Add AutoSourcarr to Mihon')&&p.card().includes('2. Address and key'));
  // 0.6.1: every code has a link to tap on the phone itself; the key only travels in the fragment of the connect page.
  {
    const links=p.$('setupReaderCodes').all(node=>node.tagName==='A').map(node=>[node.textContent,node.getAttribute('href')]);
    assert.deepEqual(plain(links),[['Open on this phone','https://manga.example.org/api/reader/repo/add'],['Open in Mihon','mihon://extension-store?url=x'],['Older Mihon or a fork','tachiyomi://add-repo?url=x'],
      ['Connect on this phone','https://manga.example.org/api/reader/repo/connect#s=1&a=https%3A%2F%2Fmanga.example.org&k=reader-secret-123']]);
    assert(p.requests.every(request=>!request.path.includes('reader-secret-123')),'the key is in no request address');
  }
  assert.equal(p.state().next,'Continue');
  assert(![...p.session.values()].some(value=>value.includes('reader-secret-123')||value.includes('correct horse')),'no key or password in sessionStorage');
  await p.next();
  // Your library: both ways are optional; skipped here.
  assert.deepEqual(p.state(),{title:'Your library',next:'Connect Suwayomi',skip:true,back:true,progress:'Step 6 of 9'});
  assert(p.card().includes('Both ways are optional'));
  await p.next();assert.match(p.text('setupError'),/Enter your Suwayomi address, tick the backup import, or skip this step\./);
  await p.click('setupSkip');
  // Metadata providers (0.6.1): every provider of the server's answer, each with its real state: on a new instance
  // the ones that are on by default are ticked and the others are not. Nothing here counts as "already set" yet.
  assert.deepEqual(p.state(),{title:'Metadata providers',next:'Save providers',skip:true,back:true,progress:'Step 7 of 9'});
  {
    const rows=testid(p,'setup-providers').children;
    assert.deepEqual(rows.map(row=>[row.getAttribute('data-provider'),row.children[1].children[0].textContent,row.children[0].checked]),[['anilist','AniList',true],['mangaupdates','MangaUpdates',true],['mangadex','MangaDex',true],
      ['myanimelist','MyAnimeList (Jikan)',false],['kitsu','Kitsu',false],['mangabaka','MangaBaka',false],['bangumi','Bangumi',false]]);
    assert(!p.card().includes('Komf')&&!p.card().includes('FlareSolverr')&&!p.card().includes('Suwayomi'),'only the providers that are switched without typing');
    assert(p.card().includes('Looks up Kitsu titles to identify catalogue entries.'),'the purpose is the server\'s text');
    assert(!/\b(three|seven|four)\b/i.test(p.card()),'no count words');assert(!testid(p,'setup-already'));
    // MangaBaka's credit link, as on Settings → Connections, and on no other provider.
    const credits=testid(p,'setup-providers').all(node=>node.tagName==='A').map(node=>[node.textContent,node.getAttribute('href'),node.getAttribute('rel'),node.parent.parent.getAttribute('for')]);
    assert.deepEqual(credits,[['Data from MangaBaka','https://mangabaka.org','noopener noreferrer','setupProvider_mangabaka']]);
  }
  // The step list: a skipped step has its own mark (a dash, drawn dashed), not its number, and its button says so.
  const marks=p.$('setupSteps').all(node=>node.getAttribute('class')==='setupStepMark').map(node=>[node.getAttribute('data-state'),node.textContent,node.getAttribute('aria-hidden')]);
  assert.deepEqual(marks,[['done','✓','true'],['done','✓','true'],['done','✓','true'],['done','✓','true'],['done','✓','true'],['skipped','–','true'],['current','7','true'],['open','8','true'],['open','9','true']]);
  assert.deepEqual(p.$('setupSteps').all(node=>node.tagName==='BUTTON').map(node=>node.getAttribute('aria-label')).slice(4),['Go back to Reader app (done)','Go back to Your library (skipped)']);
  // Switched as on Settings → Connections: a listed provider (also one that is only on by default) is changed, one
  // without a connection is added; what was not touched sends nothing. Each save names the newest revision.
  await p.tick('setupProvider_mangaupdates',false);await p.tick('setupProvider_mangabaka',true);await p.next();
  assert.deepEqual(p.requests.filter(request=>request.method!=='GET'&&request.path.startsWith('/api/v1/connections')).map(request=>[request.method,request.path,request.body]),[
    ['PUT','/api/v1/connections/default-mangaupdates',{revision:'conn-0',enabled:false}],
    ['POST','/api/v1/connections',{revision:'conn-1',type:'mangabaka',enabled:true,values:{}}]]);
  // App icon: a small preview of each set.
  assert.deepEqual(p.state(),{title:'App icon',next:'Use this icon',skip:true,back:true,progress:'Step 8 of 9'});
  const previews=p.body.all(node=>node.tagName==='IMG'&&node.parent?.getAttribute('class')==='setupIconChoice').map(node=>node.getAttribute('src'));
  assert.deepEqual(previews,['/static/icons/app-icon-64.png','/static/icons/gold/app-icon-64.png','/static/icons/gear10/app-icon-64.png']);
  // The three icons are radio buttons of one group.
  const radios=p.body.all(node=>node.tagName==='INPUT'&&node.type==='radio');
  assert.deepEqual(radios.map(node=>[node.name,node.value,node.checked]),[['setupIconSet','classic',true],['setupIconSet','gold',false],['setupIconSet','gear10',false]]);
  assert.equal(radios[0].parent.parent.parent.tagName,'FIELDSET');
  // The metadata step saved since this page read the settings: the icon save reads the current revision first.
  // Another tab saving in between is a conflict: the setup reads again and tries once more, without an error.
  world.conflicts=1;const before=p.sent('PUT','/api/v1/settings').length;
  p.$('setupIcon_classic').checked=false;await p.tick('setupIcon_gold',true);await p.next();
  assert.equal(p.sent('PUT','/api/v1/settings').length,before+2);assert.equal(p.text('setupError'),'');
  assert.deepEqual(p.sent('PUT','/api/v1/settings').at(-1).body,{revision:'config-'+world.revision_before_last,values:{APP_ICON:'gold'}});
  // Finish: reaching it completes setup; one line per step with what was done or a Skipped mark.
  assert.deepEqual(p.state(),{title:'Finish',next:'Open AutoSourcarr',skip:false,back:true,progress:'Step 9 of 9'});
  assert.equal(p.sent('POST','/api/v1/setup/finish').length,1);
  assert.deepEqual(p.sent('POST','/api/v1/setup/finish')[0].body,{revision:'config-'+world.revision,transaction:'11111111-2222-4333-8444-555555555555',changes:{}});
  const lines=p.body.all(node=>node.tagName==='LI'&&node.getAttribute('data-step')).map(node=>[node.getAttribute('data-step'),node.getAttribute('data-status')]);
  assert.deepEqual(lines,[['owner','done'],['reach','done'],['sources','done'],['reader','done'],['library','skipped'],['metadata','done'],['icon','done']]);
  const card=p.card();
  for(const expected of ['Owner account ada created.','Public address: https://manga.example.org. Trusted proxy: 172.18.0.3. Restart AutoSourcarr to apply it.','1 repository added, 1 extension installed.','Reader key "Pixel" created.','Your library · Skipped','On: AniList, MangaDex, MangaBaka. Off: MangaUpdates, MyAnimeList (Jikan), Kitsu, Bangumi.','App icon: Gold gear.','Some changes take effect after AutoSourcarr restarts.','Setup is finished.'])
    assert(card.includes(expected),expected+'\n'+card);
  await p.next();
  assert.equal(p.location.assigned,'/');assert.equal(p.sent('POST','/api/v1/setup/finish').length,1);
  assert.equal(p.session.get('autosourcarr.setup.complete'),'1');assert(!p.session.has('autosourcarr.setup.progress'));
  // Earlier steps are buttons in the step list (clicking goes back); the current and later ones are not.
  return world;
}

async function secondRun(){
  // "Run setup again" on an instance where everything is set, some of it by environment variable.
  const {world,routes}=instance({owner:true,signedIn:true,completed:true,completedRevision:0,changes:[{revision:1,notes:['New step: choose the app icon.']}],
    repositories:[S.KEIYOUSHI],keys:[{id:'k',name:'Pixel',kind:'reader',revoked:false},{id:'old',name:'Old',kind:'reader',revoked:true}],
    connections:[{id:'anilist-1',type:'anilist',enabled:true,editable:true,source:'saved',values:{}},{id:'suwayomi',type:'suwayomi',enabled:true,editable:false,source:'settings',values:{url:'http://suwayomi:4567'}}]});
  world.settings.AUTOSOURCARR_PUBLIC_URL=settingItem('AUTOSOURCARR_PUBLIC_URL','https://manga.example.org',{overridden_by_environment:true});
  world.settings.APP_ICON=settingItem('APP_ICON','gear10',{overridden_by_environment:true});
  world.settings.MAIN_SUWAYOMI_URL=settingItem('MAIN_SUWAYOMI_URL','http://suwayomi:4567',{overridden_by_environment:true});
  world.extensions[0].isInstalled=true;world.hostKnows=true;world.forwarded=true;
  const p=page(routes);await settle();
  // Welcome says what changed since the setup this instance completed, and leaving is offered.
  assert(p.card().includes('What changed in setup')&&p.card().includes('New step: choose the app icon.'));assert.equal(p.$('setupLeave').hidden,false);
  await p.next();
  assert.deepEqual(p.state(),{title:'Owner account',next:'Continue',skip:false,back:true,progress:'Step 2 of 9'});
  assert(p.card().includes('The owner account already exists. You are signed in as ada (owner).'));
  await p.next();
  // Set by an environment variable: shown as done, not asked again, and continuing saves nothing.
  assert.equal(p.state().next,'Continue');
  assert(p.card().includes('Already set: https://manga.example.org. It is set by the environment variable AUTOSOURCARR_PUBLIC_URL.'));
  // Behind a proxy the address the request came from is shown as information, never as a button.
  assert.match(p.body.find(node=>node.getAttribute('data-testid')==='setup-remote').textContent,/through a proxy, from 172\.18\.0\.3\. Check in your proxy's settings/);
  assert.equal(p.button('Use this address'),null);
  await p.next();assert.equal(p.sent('PUT','/api/v1/settings').length,0);
  assert.deepEqual(p.state(),{title:'Sources',next:'Continue',skip:true,back:true,progress:'Step 4 of 9'});
  assert(p.card().includes('Already set: 1 repository and 1 installed extension.'));assert.equal(p.$('setupKeiyoushi').disabled,true);
  await p.next();assert.equal(p.sent('POST','/api/v1/source-repositories').length,0);assert.equal(p.sent('POST','/api/v1/source-browser/restart').length,0);
  assert(p.card().includes('Already set: 1 reader key.'));assert.equal(p.state().next,'Continue');
  // Editing a done step brings the action back.
  await p.type('setupReaderName','Tablet');assert.equal(p.state().next,'Create reader key');
  await p.click('setupBack');assert.equal(p.state().title,'Sources');await p.next();await p.next();
  assert.equal(p.sent('POST','/api/v1/keys').length,0);
  assert.deepEqual(p.state(),{title:'Your library',next:'Continue',skip:true,back:true,progress:'Step 6 of 9'});
  assert(p.card().includes('It is set by the environment variable MAIN_SUWAYOMI_URL.'));assert.equal(p.$('setupSuwayomiUrl'),null);
  // The backup import can still be chosen: it opens after setup.
  await p.tick('setupImportAfter',true);await p.next();
  assert.equal(p.state().title,'Metadata providers');assert.equal(p.$('setupProvider_anilist').checked,true);assert.equal(p.$('setupProvider_mangadex').checked,true);assert.equal(p.$('setupProvider_kitsu').checked,false);
  assert.equal(testid(p,'setup-already').textContent,'Already set: AniList, MangaUpdates, MangaDex are on.');
  await p.tick('setupProvider_anilist',false);await p.next();
  assert.deepEqual(p.sent('PUT','/api/v1/connections/anilist-1')[0].body,{revision:'conn-2',enabled:false});assert.equal(p.sent('POST','/api/v1/connections').length,0);
  assert(p.card().includes('Already set: Blue gear. It is set by the environment variable APP_ICON.'));
  // The step list: earlier steps are buttons that go back.
  const stepButtons=p.$('setupSteps').all(node=>node.tagName==='BUTTON');
  assert.equal(stepButtons.length,7);assert.equal(stepButtons[2].getAttribute('aria-label'),'Go back to Address (done)');
  assert.equal(p.$('setupSteps').find(node=>node.getAttribute('aria-current')==='step').textContent,'8App icon');
  await stepButtons[2].emit('click');assert.equal(p.state().title,'How you reach the app');
  await p.session.set('autosourcarr.setup.progress',JSON.stringify({instance:'inst-A',position:7,results:{library:{status:'done',text:'The backup import opens when you finish setup.'}},after:'imports',restart:false}));
  // A reload continues where the setup was. A revision conflict at Finish is retried once without bothering the owner;
  // any other failure says so, and "Open AutoSourcarr" tries again.
  world.failFinish=true;
  let again=page(routes,{session:Object.fromEntries(p.session)});await settle();
  assert.equal(again.state().title,'App icon');await again.next();
  assert.equal(again.state().title,'Finish');assert.equal(again.text('setupFinishStatus'),'Setup is finished.');assert.equal(again.sent('POST','/api/v1/setup/finish').length,2);
  world.finishDown=true;
  again=page(routes,{session:Object.fromEntries(p.session)});await settle();await again.next();
  assert.match(again.text('setupFinishStatus'),/could not be marked as finished yet: The disk is full\./);
  assert(again.card().includes('The backup import opens next.'));
  await again.next();
  assert.equal(again.sent('POST','/api/v1/setup/finish').length,2);assert.equal(again.location.assigned,'/');assert.equal(again.session.get('autosourcarr.setup.after'),'imports');
}

async function conflictsAndProgress(){
  // A conflict that does not go away is reported after exactly one retry, and the buttons work again.
  const {world,routes}=instance({owner:true,signedIn:true,completed:true});
  const progress=position=>({'autosourcarr.setup.progress':JSON.stringify({instance:'inst-A',position,results:{},after:'',restart:false})});
  let p=page(routes,{session:progress(7)});await settle();
  assert.equal(p.state().title,'App icon','progress of this instance is resumed');
  world.conflicts=2;await p.tick('setupIcon_gold',true);await p.next();
  assert.equal(p.sent('PUT','/api/v1/settings').length,2);assert.match(p.text('setupError'),/kept changing somewhere else .* nothing was saved\. Close other AutoSourcarr tabs, then save again\./);
  assert.equal(p.state().title,'App icon');assert.equal(p.$('setupNext').disabled,false);
  await p.next();assert.equal(p.state().title,'Finish');
  // Progress the browser kept for another instance on the same address is dropped.
  world.instance='inst-B';
  p=page(routes,{session:progress(7)});await settle();
  assert.equal(p.state().title,'Welcome');assert(!p.session.has('autosourcarr.setup.progress'));
  // So is any progress when the instance is new and has no owner, even with a matching id.
  const fresh=instance();
  p=page(fresh.routes,{session:progress(1)});await settle();
  assert.equal(p.state().title,'Welcome');assert(!p.session.has('autosourcarr.setup.progress'));
  // Nothing is kept before sign-in (there is no instance to key it by); after the owner is created it is keyed.
  await p.next();assert(!p.session.has('autosourcarr.setup.progress'));
  await p.type('setupOwnerName','ada');await p.type('setupOwnerPassword','correct horse');await p.type('setupOwnerConfirm','correct horse');await p.type('setupOwnerCode','4711');await p.next();
  assert.equal(JSON.parse(p.session.get('autosourcarr.setup.progress')).instance,'inst-A');
  // A list that stays empty after the restart says so and offers to try again (no endless wait is tested here).
}

async function signedOut(){
  // An owner exists but nobody is signed in: the setup stops at the owner step and sends you to sign in.
  const {routes}=instance({owner:true,signedIn:false});
  const p=page(routes,{hash:'#reader'});await settle();
  assert.equal(p.state().title,'Owner account','a link to a later step never gets past the owner step');
  assert.equal(p.state().next,'Sign in');assert.equal(p.state().skip,false);
  await p.next();assert.equal(p.location.assigned,'/login?next=%2Fsetup');
  // Signed in, /setup#reader opens that step.
  const {routes:open}=instance({owner:true,signedIn:true,completed:true});
  const q=page(open,{hash:'#reader'});await settle();assert.equal(q.state().title,'Reader app');
}

const names=(p,label)=>p.body.find(node=>node.getAttribute('aria-label')===label)?.children.map(item=>item.children[0].children[0].textContent)||[];
const testid=(p,id)=>p.body.find(node=>node.getAttribute('data-testid')===id);

async function sourcesList(){
  // The real list has about 1,700 extensions and opens, by the alphabet, with adult sources.
  const pkg=name=>'eu.kanade.tachiyomi.extension.'+name,pb=S.KEIYOUSHI;
  const extensions=[
    {pkgName:'x.adult',name:'18+ Site',lang:'en',isInstalled:false,contentWarning:3,storeIndexUrl:pb},
    {pkgName:'x.legacy',name:'Legacy Adult',lang:'en',isInstalled:false,contentWarning:1,storeIndexUrl:'https://other.example/index.min.json'},
    {pkgName:'x.mine',name:'Mine Adult',lang:'en',isInstalled:true,contentWarning:3,storeIndexUrl:pb},
    {pkgName:'x.zebra',name:'Zebra Scans',lang:'fr',isInstalled:false,contentWarning:1,storeIndexUrl:pb},
    {pkgName:pkg('en.weebcentral'),name:'Weeb Central',lang:'en',isInstalled:false,contentWarning:1,storeIndexUrl:pb},
    {pkgName:pkg('all.comicklive'),name:'Comick Live',lang:'all',isInstalled:false,contentWarning:0,storeIndexUrl:pb},
    // A suggested source stays offered whatever the index says about it.
    {pkgName:pkg('all.mangadex'),name:'MangaDex',lang:'all',isInstalled:false,contentWarning:2,storeIndexUrl:pb}];
  const {routes}=instance({owner:true,signedIn:true,completed:true,repositories:[S.KEIYOUSHI],hostKnows:true,extensions});
  const p=page(routes,{hash:'#sources'});await settle();
  assert.deepEqual(p.state(),{title:'Sources',next:'Continue',skip:true,back:true,progress:'Step 4 of 9'});
  assert.equal(testid(p,'setup-suggested').hidden,false);
  assert.deepEqual(names(p,'Suggested extensions'),['MangaDex','Comick Live','Weeb Central'],'suggested first, in the fixed order, only those in the list');
  // Below: installed first, then by name; adult sources are left out and counted.
  assert.deepEqual(names(p,'Extensions'),['Mine Adult','Zebra Scans']);
  assert.equal(testid(p,'setup-extension-count').textContent,'2 shown. 2 adult sources are hidden.');
  assert.equal(p.$('setupShowAdult').checked,false);assert(p.card().includes('Show adult sources'));
  // Ticking the box shows them, and is a filter, not something to save: the main button stays.
  await p.tick('setupShowAdult',true);
  assert.deepEqual(names(p,'Extensions'),['Mine Adult','18+ Site','Legacy Adult','Zebra Scans']);
  assert.equal(testid(p,'setup-extension-count').textContent,'4 shown.');assert.equal(p.state().next,'Continue');
  await p.tick('setupShowAdult',false);
  // Searching by name or language looks through everything and hides the suggestions; adult matches are counted.
  await p.type('setupExtensionSearch','adult');
  assert.equal(testid(p,'setup-suggested').hidden,true);assert.deepEqual(names(p,'Suggested extensions'),[]);
  assert.deepEqual(names(p,'Extensions'),['Mine Adult']);assert.equal(testid(p,'setup-extension-count').textContent,'1 shown. 1 adult source is hidden.');
  await p.type('setupExtensionSearch','legacy');
  assert.deepEqual(names(p,'Extensions'),[]);assert.equal(testid(p,'setup-extension-count').textContent,'No extension matches that search. 1 adult source is hidden.');
  await p.type('setupExtensionSearch','fr');assert.deepEqual(names(p,'Extensions'),['Zebra Scans']);
  await p.type('setupExtensionSearch','dex');assert.deepEqual(names(p,'Extensions'),['MangaDex']);
  await p.type('setupExtensionSearch','');
  assert.deepEqual(names(p,'Suggested extensions'),['MangaDex','Comick Live','Weeb Central']);assert.equal(p.state().next,'Continue');
  // A list without any of the well-known sources has no "Suggested" part.
  const bare=instance({owner:true,signedIn:true,completed:true,repositories:[S.KEIYOUSHI],hostKnows:true,extensions:[extensions[3]]});
  const q=page(bare.routes,{hash:'#sources'});await settle();
  assert.equal(testid(q,'setup-suggested').hidden,true);assert.deepEqual(names(q,'Extensions'),['Zebra Scans']);
}

async function externalAndBasic(){
  const noForm=p=>{for(const id of ['setupOwnerName','setupOwnerPassword','setupOwnerConfirm','setupOwnerCode'])assert.equal(p.$(id),null,id);};
  // External sign-in (Authelia), signed in as an admin, no owner bound: the step says what to set and never asks for a password.
  const status={method:'external',setup_required:false,setup_code_required:false,signed_in:true,user:'bob',role:'admin',owner:null,owner_bound:false};
  let {routes}=instance({auth:status});
  let p=page(routes);await settle();await p.next();
  assert.deepEqual(p.state(),{title:'Owner account',next:'Continue',skip:false,back:true,progress:'Step 2 of 9'});
  noForm(p);
  const note=testid(p,'setup-owner-unbound').textContent;
  assert.match(note,/No owner is bound yet\. You are signed in as bob \(admin\)/);
  assert.match(note,/Set the environment variable AUTH_OWNER_EXTERNAL_USER to the owner's user name at your sign-in portal \(for example AUTH_OWNER_EXTERNAL_USER=bob\), then restart AutoSourcarr\./);
  assert(!p.card().includes('Create the owner account'));
  await p.next();
  assert.equal(p.state().title,'How you reach the app');assert.equal(p.sent('POST','/api/v1/auth/setup').length,0);
  assert.equal(p.$('setupSteps').all(node=>node.tagName==='BUTTON')[1].getAttribute('aria-label'),'Go back to Owner account (not set)');
  for(let i=0;i<6;i++)await p.click('setupSkip');
  assert.equal(p.state().title,'Finish');
  const owner=p.body.find(node=>node.tagName==='LI'&&node.getAttribute('data-step')==='owner');
  assert.equal(owner.getAttribute('data-status'),'missing');assert.match(owner.textContent,/Owner account · Not set.*AUTH_OWNER_EXTERNAL_USER/);
  // The owner, bound: who it is and where that comes from.
  ({routes}=instance({completed:true,auth:{...status,user:'ada',role:'owner',owner:'ada',owner_bound:true}}));
  p=page(routes,{hash:'#owner'});await settle();
  assert.equal(p.state().next,'Continue');noForm(p);
  assert.equal(testid(p,'setup-already').textContent,'You are signed in as ada (owner). AUTH_OWNER_EXTERNAL_USER names you as the owner. Your sign-in portal checks who you are (AUTH_METHOD is external), so AutoSourcarr keeps no password.');
  // An admin beside the owner reads the owner's name.
  ({routes}=instance({completed:true,auth:{...status,owner:'ada',owner_bound:true}}));
  p=page(routes,{hash:'#owner'});await settle();
  assert.match(testid(p,'setup-already').textContent,/You are signed in as bob \(admin\)\. The owner is ada, the account named in AUTH_OWNER_EXTERNAL_USER\./);noForm(p);
  // Not signed in (opened past the portal, or the proxy is not trusted yet): the server's reason, where the owner comes from, no form.
  let signed=false;
  ({routes}=instance({auth:()=>signed?{...status,owner_bound:true,owner:'ada'}:{...status,signed_in:false,user:'',role:'none',owner_bound:null,notice:'External sign-in trusts no proxy yet: set AUTH_TRUSTED_PROXIES.'}}));
  p=page(routes,{hash:'#reader'});await settle();
  assert.deepEqual(p.state(),{title:'Owner account',next:'Check again',skip:false,back:true,progress:'Step 2 of 9'});noForm(p);
  assert(p.card().includes('set AUTH_TRUSTED_PROXIES')&&p.card().includes('The owner is the account named in the environment variable AUTH_OWNER_EXTERNAL_USER')&&p.card().includes('restart AutoSourcarr'));
  await p.next();assert.equal(p.text('setupError'),'Still not signed in. Sign in first, then check again.');assert.equal(p.location.assigned,'');
  signed=true;await p.next();
  assert.equal(p.text('setupError'),'');assert.match(testid(p,'setup-already').textContent,/The owner is ada/);assert.equal(p.state().next,'Continue');

  // Basic sign-in, first start: the account is created here (the browser's window needs one), then the browser asks for it.
  const basic=instance({auth:{method:'basic'}});
  p=page(basic.routes);await settle();await p.next();
  assert.equal(p.state().next,'Create account');assert(p.card().includes('Your browser will then ask for this name and password.'));
  await p.type('setupOwnerName','ada');await p.type('setupOwnerPassword','correct horse');await p.type('setupOwnerConfirm','correct horse');await p.type('setupOwnerCode','4711');await p.next();
  assert.equal(p.sent('POST','/api/v1/auth/setup').length,1);assert.equal(p.location.assigned,'/');
  // Basic, signed in: who you are, that the browser's window asks, and no form.
  p=page(instance({owner:true,signedIn:true,completed:true,auth:{method:'basic'}}).routes,{hash:'#owner'});await settle();
  assert.equal(testid(p,'setup-already').textContent,"You are signed in as ada (owner). The browser's sign-in window asks for the account (AUTH_METHOD is basic).");noForm(p);assert.equal(p.state().next,'Continue');
  // Basic, an owner exists but the browser has not signed in: no form, a way to sign in.
  p=page(instance({owner:true,signedIn:false,auth:{method:'basic'}}).routes);await settle();await p.next();
  assert.equal(p.state().next,'Check again');noForm(p);assert(p.card().includes('sign in in the browser window that appears'));
}

function revisionText(){
  // What an owner of the old wizard reads after the update: plain sentences that name what is new.
  const file=JSON.parse(fs.readFileSync(__dirname+'/../../src/AutoSourcarr.Core/Settings/setup-revisions.json','utf8'));
  assert.deepEqual(file.revisions.map(item=>item.revision),file.revisions.map((_,index)=>index+1));
  const notes=S.changeNotes(file.revisions);
  for(const item of file.revisions)assert(item.notes.length>=4&&item.notes.length<=8,'a short list per version');
  for(const note of notes){assert.match(note,/^[A-Z].*\.$/,note);assert(note.length<=180,note);assert(!/[<>{}`_]|\/api\/|\brevision\b/i.test(note),'no code words: '+note);}
  const all=notes.join(' ');
  for(const subject of ['full page','How you reach the app','App icon','Metadata providers','Sources and Reader app steps no longer need a main Suwayomi','stays as it is'])assert(all.includes(subject),subject);
  // 0.6.1: revision 2 says what the setup gained since 0.6.0, so an owner who finished it then gets the notice with these lines.
  assert.deepEqual(file.revisions.map(item=>[item.revision,item.version]),[[1,'0.6.0'],[2,'0.6.1']]);
  const second=file.revisions[1].notes.join(' ');
  for(const subject of ['MyAnimeList, Kitsu, MangaBaka and Bangumi','stay off until you switch them on','proxy secret','login page at the direct address','scanning a code or tapping a link','after you confirm','Settings → Customization'])assert(second.includes(subject),subject);
  assert(!/\ball (three|seven)\b/i.test(all));
  return file.revisions;
}

async function signInOptions(){
  // 0.6.1: external sign-in, the owner: the options added after the step was built, all off until chosen.
  const external={method:'external',setup_required:false,setup_code_required:false,signed_in:true,user:'ada',role:'owner',owner:'ada',owner_bound:true};
  const settings=world=>{
    world.settings.AUTOSOURCARR_PUBLIC_URL=settingItem('AUTOSOURCARR_PUBLIC_URL','https://manga.example.org',{saved_in_app:true});
    world.settings.AUTH_TRUSTED_PROXIES=settingItem('AUTH_TRUSTED_PROXIES','gateway',{saved_in_app:true});
    world.settings.AUTH_METHOD=settingItem('AUTH_METHOD','external',{overridden_by_environment:true,choices:[{value:'forms',label:'forms'},{value:'basic',label:'basic'},{value:'external',label:'external'}]});
    world.settings.AUTH_PROXY_SECRET={...settingItem('AUTH_PROXY_SECRET',null),secret:true};
    world.settings.AUTH_FALLBACK_METHOD=settingItem('AUTH_FALLBACK_METHOD','none',{choices:[{value:'none',label:'Off'},{value:'forms',label:'Login page'}]});
    world.settings.AUTH_LOCAL_NETWORKS=settingItem('AUTH_LOCAL_NETWORKS','');
  };
  const everywhere=(p,secret)=>p.body.all(node=>String(node.text).includes(secret)||String(node.value).includes(secret)||Object.values(node.attributes).some(value=>value.includes(secret)));
  let {world,routes}=instance({owner:true,signedIn:true,completed:true,auth:external});settings(world);
  let p=page(routes,{hash:'#reach'});await settle();
  assert.deepEqual(p.state(),{title:'How you reach the app',next:'Continue',skip:true,back:true,progress:'Step 3 of 9'});
  assert(p.card().includes('More for external sign-in (optional)'));
  assert.equal(p.$('setupFallback').checked,false);assert.equal(p.$('setupLocalNetworks').value,'');assert.equal(p.$('setupSecretBox').hidden,true);assert.equal(testid(p,'setup-secret-saved'),null);
  // Each option says in a sentence what it does and when you want it, and names its environment variable.
  for(const text of ['you sign in there with a local account and password','while the sign-in portal is down','reachable from more than your home network','A secret header that only your reverse proxy sends','when you trust the word gateway or a whole network','AUTH_FALLBACK_METHOD','AUTH_LOCAL_NETWORKS','AUTH_PROXY_SECRET'])assert(p.card().includes(text),text);
  assert(!p.card().includes('proxy_set_header'),'no line before a secret is generated');
  // Generate: 32 random letters and digits, shown once with the exact line and the order to do things in.
  await p.click('setupSecretGenerate');
  const line=p.text('setupSecretLine'),secret=/^proxy_set_header X-AutoSourcarr-Proxy-Secret "([A-Za-z0-9]{32})";$/.exec(line)?.[1];
  assert(secret,line);assert.equal(p.$('setupSecretBox').hidden,false);assert.equal(p.state().next,'Save address');
  for(const text of ['Paste the line below into your proxy first','Advanced tab','nobody can sign in through it','This is the only time the secret is shown'])assert(p.card().includes(text),text);
  assert.equal(p.$('setupSecretSent').checked,false);
  // Not saved while the box that says the proxy sends the line is not ticked.
  await p.next();
  assert.match(p.text('setupError'),/The new proxy secret is not saved yet\. Paste the line into your proxy first/);assert.equal(p.sent('PUT','/api/v1/settings').length,0);assert.equal(p.state().title,'How you reach the app');
  // A second press makes another secret; the first one is gone.
  await p.click('setupSecretGenerate');
  const second=/"([A-Za-z0-9]{32})"/.exec(p.text('setupSecretLine'))[1];
  assert.notEqual(second,secret);assert.equal(everywhere(p,secret).length,0);
  await p.tick('setupFallback',true);await p.type('setupLocalNetworks','192.168.1.0/24');await p.tick('setupSecretSent',true);await p.next();
  assert.deepEqual(p.sent('PUT','/api/v1/settings').at(-1).body.values,{AUTH_FALLBACK_METHOD:'forms',AUTH_LOCAL_NETWORKS:'192.168.1.0/24',AUTH_PROXY_SECRET:second});
  assert.equal(p.state().title,'Sources');
  // Saved: the secret is on no page any more, in no storage and in no request address; going back shows only that one is saved.
  assert.equal(everywhere(p,second).length,0);assert(![...p.session.values()].some(value=>value.includes(second)));assert(p.requests.every(request=>!request.path.includes(second)));
  await p.click('setupBack');
  assert.equal(p.state().title,'How you reach the app');assert.equal(everywhere(p,second).length,0);assert(!p.card().includes('proxy_set_header'));
  assert.match(testid(p,'setup-secret-saved').textContent,/^A proxy secret is saved\. It is never shown again\./);assert.equal(p.$('setupSecretBox').hidden,true);
  assert.equal(p.text('setupSecretGenerate'),'Generate a new secret');assert.equal(p.$('setupFallback').checked,true);assert.equal(p.$('setupLocalNetworks').value,'192.168.1.0/24');
  // Nothing touched: continuing saves nothing. A discarded secret is not saved either.
  const before=p.sent('PUT','/api/v1/settings').length;
  await p.click('setupSecretGenerate');const third=/"([A-Za-z0-9]{32})"/.exec(p.text('setupSecretLine'))[1];
  await p.button('Discard this secret').emit('click');await settle();
  assert.equal(p.$('setupSecretBox').hidden,true);assert.equal(everywhere(p,third).length,0);
  await p.next();assert.equal(p.sent('PUT','/api/v1/settings').length,before);assert.equal(p.state().title,'Sources');
  for(let i=0;i<5;i++)await p.click('setupSkip');
  assert.equal(p.state().title,'Finish');
  assert(p.card().includes('Login page at the direct address: on. Networks that get the login page: 192.168.1.0/24. Proxy secret saved.'),p.card());assert.equal(everywhere(p,second).length,0);
  // Switching the login page off again is saved as "none".
  ({world,routes}=instance({owner:true,signedIn:true,completed:true,auth:external}));settings(world);world.settings.AUTH_FALLBACK_METHOD.value='forms';world.settings.AUTH_PROXY_SECRET.is_set=true;world.settings.AUTH_PROXY_SECRET.overridden_by_environment=true;
  p=page(routes,{hash:'#reach'});await settle();
  assert.equal(p.$('setupFallback').checked,true);assert.match(testid(p,'setup-secret-saved').textContent,/set by the environment variable AUTH_PROXY_SECRET/);
  await p.tick('setupFallback',false);await p.next();
  assert.deepEqual(p.sent('PUT','/api/v1/settings').at(-1).body.values,{AUTH_FALLBACK_METHOD:'none'});
  // An admin who is not the owner cannot save sign-in settings: the step says so and where they are set, and offers
  // no field that would be refused. The public address can still be saved.
  ({world,routes}=instance({owner:true,signedIn:true,completed:true,settingsRole:'admin',auth:{...external,user:'bob',role:'admin'}}));settings(world);
  p=page(routes,{hash:'#reach'});await settle();
  assert.equal(p.$('setupProxies').disabled,true);assert.equal(p.button('Use gateway'),null);
  assert.match(testid(p,'setup-owner-only').textContent,/Only the owner can change who is trusted to sign people in; you are signed in as bob \(admin\)\..*Settings → Application settings \(group Security\).*AUTH_TRUSTED_PROXIES/);
  assert.match(testid(p,'setup-signin-elsewhere').textContent,/by the owner only: under Settings → Application settings \(group Security\), or with the environment variables AUTH_PROXY_SECRET, AUTH_FALLBACK_METHOD and AUTH_LOCAL_NETWORKS\./);
  for(const id of ['setupFallback','setupLocalNetworks','setupSecretGenerate','setupSecretBox'])assert.equal(p.$(id),null,id);
  await p.type('setupPublicUrl','https://read.example.org');await p.next();
  assert.deepEqual(p.sent('PUT','/api/v1/settings').at(-1).body.values,{AUTOSOURCARR_PUBLIC_URL:'https://read.example.org'});assert.equal(p.text('setupError'),'');
  // A browser without a random source gets no weak secret: it is told where to set one by hand.
  ({world,routes}=instance({owner:true,signedIn:true,completed:true,auth:external}));settings(world);
  p=page(routes,{hash:'#reach',noRandom:true});await settle();
  await p.click('setupSecretGenerate');
  assert.match(p.text('setupError'),/This browser cannot make a random value/);assert.equal(p.$('setupSecretBox').hidden,true);
}

async function iconsFromServer(){
  // 0.6.1: the icon step offers the sets the server allows for APP_ICON, with the names Settings → Customization uses.
  const {world,routes}=instance({owner:true,signedIn:true,completed:true});
  world.settings.APP_ICON=settingItem('APP_ICON','gold',{saved_in_app:true,choices:['classic','gold','gear10','neon'].map(value=>({value,label:value}))});
  const p=page(routes,{hash:'#icon'});await settle();
  const radios=p.body.all(node=>node.tagName==='INPUT'&&node.type==='radio');
  assert.deepEqual(radios.map(node=>[node.value,node.checked,node.parent.textContent]),[['classic',false,'Classic'],['gold',true,'Gold gear'],['gear10',false,'Blue gear'],['neon',false,'neon']]);
  assert.equal(p.body.find(node=>node.tagName==='LEGEND').textContent,'App icon');
  assert(p.body.find(node=>node.tagName==='IMG'&&node.getAttribute('src')==='/static/icons/neon/app-icon-64.png'));
  assert(p.card().includes('Applies to everyone who uses this AutoSourcarr.')&&p.card().includes('Settings → Customization'));
  // The same names as the picker under Settings → Customization, which reads them from setup-steps.js.
  const appIcon=read('app-icon.js');assert(appIcon.includes("global.AutoSourcarrSetupSteps?.ICON_SETS||FALLBACK"));
  for(const [set,name] of S.ICON_SETS)assert(appIcon.includes(`['${set}','${name}']`),name);
}

async function afterUpdate(){
  // An instance that finished the 0.5.x wizard (revision 0) and chose "Go through setup": the real notes are listed,
  // and what it already has is marked as set, with nothing asked again or saved by walking through.
  const {world,routes}=instance({owner:true,signedIn:true,completed:true,completedRevision:0,changes:revisionText(),repositories:[S.KEIYOUSHI],hostKnows:true,
    keys:[{id:'k',name:'Pixel',kind:'reader',revoked:false}],connections:[{id:'anilist-1',type:'anilist',enabled:true,editable:true,source:'saved',values:{}}]});
  world.extensions[0].isInstalled=true;
  world.settings.AUTOSOURCARR_PUBLIC_URL=settingItem('AUTOSOURCARR_PUBLIC_URL','https://manga.example.org',{saved_in_app:true});
  const p=page(routes);await settle();
  assert(p.card().includes('What changed in setup')&&p.card().includes('New step “App icon”')&&p.card().includes('What you set up before stays as it is.'));
  await p.next();
  const seen=[];
  for(let i=0;i<7;i++){seen.push([p.state().title,p.state().next,!!testid(p,'setup-already')]);await p.next();}
  assert.deepEqual(seen,[['Owner account','Continue',true],['How you reach the app','Continue',true],['Sources','Continue',true],['Reader app','Continue',true],
    ['Your library','Connect Suwayomi',false],['Your library','Connect Suwayomi',false],['Your library','Connect Suwayomi',false]]);
  await p.click('setupSkip');assert.equal(p.state().next,'Continue');await p.next();
  assert.deepEqual(p.state(),{title:'App icon',next:'Use this icon',skip:true,back:true,progress:'Step 8 of 9'});
  await p.click('setupSkip');
  assert.equal(p.state().title,'Finish');
  for(const path of ['/api/v1/settings','/api/v1/connections/anilist-1'])assert.equal(p.sent('PUT',path).length,0,path);
  for(const path of ['/api/v1/keys','/api/v1/connections','/api/v1/source-repositories','/api/v1/auth/setup'])assert.equal(p.sent('POST',path).length,0,path);
  assert.deepEqual(p.body.all(node=>node.tagName==='LI'&&node.getAttribute('data-step')).map(node=>node.getAttribute('data-status')),['already','already','already','already','skipped','already','skipped']);
}

function files(){
  const html=read('setup.html'),script=read('setup-page.js'),login=read('login.html'),css=read('setup-page.css');
  assert(css.includes('.setupStepMark[data-state=skipped]{border-style:dashed'),'the skipped mark is drawn dashed');
  for(const id of STATIC_IDS)assert(html.includes(`id="${id}"`),'setup.html lacks #'+id);
  assert(/<h1 id="setupTitle" tabindex="-1"/.test(html),'the step title can take focus');
  assert(/<button id="setupNext"[^>]*type="submit"/.test(html)&&/<button id="setupBack"[^>]*type="button"/.test(html)&&/<button id="setupSkip"[^>]*type="button"/.test(html));
  // 0.6.1: connections.js (the Connections page's grouping of connection types) is loaded for the provider step.
  assert(html.indexOf('/static/connections.js')>0&&html.indexOf('/static/connections.js')<html.indexOf('setup-page.js'));
  for(const text of [script,read('setup-steps.js')])assert(!/'anilist'|'mangaupdates'|'myanimelist'|'kitsu'|'bangumi'|all three|all seven/i.test(text),'no fixed provider list in the setup scripts');
  // The reader step says what happens in Mihon: it asks before it saves.
  assert(script.includes('Mihon shows the server and saves after you confirm.')&&!/fills in the address/.test(script));
  assert(html.indexOf('setup-steps.js')<html.indexOf('setup-page.js')&&html.includes('/static/generated/api-client.js')&&html.includes('qrcode-generator')&&html.indexOf('reader-connect.js')>0&&html.indexOf('reader-connect.js')<html.indexOf('setup-page.js'));
  // No inline handlers, no page-built HTML from data, nothing kept in localStorage.
  for(const [name,text] of [['setup.html',html],['index.html',read('index.html').slice(read('index.html').indexOf('id="setupNotice"'),read('index.html').indexOf('id="riSearchDialog"'))]])assert(!/\son[a-z]+\s*=/.test(text),name+' has an inline handler');
  // 0.6.1: the codes are drawn by reader-connect.js; the QR drawing there is the only HTML either script sets.
  const connect=read('reader-connect.js');
  assert.equal((script.match(/innerHTML/g)||[]).length,0,'the setup page sets no HTML');
  assert.equal((connect.match(/innerHTML/g)||[]).length,1,'only the QR drawing is set as HTML');assert(connect.includes('art.innerHTML=qr(item.qr)'));
  assert(!/localStorage|sessionStorage|document\.write|eval\(|fetch\(|XMLHttpRequest/.test(connect),'the cards keep nothing and send nothing');
  assert(!/localStorage\.setItem|document\.write|eval\(/.test(script));
  assert(!/sessionStorage\.setItem\([^)]*(secret|password)/i.test(script));
  // At phone width the step list collapses to the progress line.
  assert(/@media \(max-width:720px\)\{[\s\S]*\.setupSteps\{display:none\}/.test(css));
  // The app icon follows the setting on every page; the login page sends a first start to the setup.
  for(const [name,text] of [['setup.html',html],['login.html',login],['index.html',read('index.html')],['source-webview.html',read('source-webview.html')]]){
    assert(text.includes('href="/app-icon/favicon.ico"'),name+' favicon');assert(!/(?:href|src)="\/static\/icons\//.test(text),name+' still names a fixed icon file');
  }
  assert(login.includes("if (status.setup_required) { location.replace('/setup'); return; }")&&!login.includes('/api/v1/auth/setup'));
  for(const [set] of S.ICON_SETS)for(const file of S.ICON_FILES)assert(fs.existsSync(staticDir+'icons/'+(set==='classic'?'':set+'/')+file),set+'/'+file);
}

(async()=>{
  rulesTests();
  files();
  await firstRun();
  await secondRun();
  await conflictsAndProgress();
  await signedOut();
  await sourcesList();
  await externalAndBasic();
  await afterUpdate();
  await signInOptions();
  await iconsFromServer();
  console.log('PASS first-boot setup: step order, skipping, already-set state, summary, a first run, a second run and the signed-out case');
})().catch(error=>{console.error(error);process.exitCode=1;});
