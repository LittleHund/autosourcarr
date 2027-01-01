// 0.6.2 (GST-1, GST-3, GST-5, GST-8): the guest pages (guest.html + guest-app.js). A guest gets only guest pages and the
// page only ever calls routes a guest may use (no settings, tasks, events or preferences); the catalogue, the entry
// page, the report form, the request forms, "My requests and reports" and "This device". No browser needed: the
// elements are taken from the shipped guest.html, and every request is checked against what a guest may call.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=file=>fs.readFileSync(path.join(root,file),'utf8');
const html=read('guest.html'),script=read('guest-app.js');

class Node{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.children=[];this.attributes={};this.listeners={};this.text='';this.id='';this.hidden=false;this.value='';this.disabled=false;this.focused=0;this.style={};this.open=false;this.files=null;
    const classes=()=>new Set(String(this.attributes.class||'').split(/\s+/).filter(Boolean));
    this.classList={contains:name=>classes().has(name),toggle:(name,on)=>{const set=classes();const want=on===undefined?!set.has(name):!!on;if(want)set.add(name);else set.delete(name);this.attributes.class=[...set].join(' ');return want;}};}
  setAttribute(key,value){this.attributes[key]=String(value);if(key==='id')this.id=String(value);if(key==='value')this.value=String(value);if(key==='hidden')this.hidden=true;if(key==='disabled')this.disabled=true;if(key==='open')this.open=true;}
  removeAttribute(key){delete this.attributes[key];if(key==='open')this.open=false;}
  getAttribute(key){return key in this.attributes?this.attributes[key]:null;}
  append(...items){for(const item of items)this.children.push(item instanceof Node?item:Object.assign(new Node('#text'),{text:String(item)}));}
  replaceChildren(...items){this.children=[];this.text='';this.append(...items);}
  get textContent(){return this.text+this.children.map(child=>child.textContent).join('');}
  set textContent(value){this.children=[];this.text=String(value);}
  set innerHTML(value){throw new Error('markup is never set from data');}
  addEventListener(name,handler){(this.listeners[name]||=[]).push(handler);}
  async emit(name,extra={}){let prevented=false;for(const handler of this.listeners[name]||[])await handler({type:name,target:this,preventDefault(){prevented=true;},...extra});return prevented;}
  focus(){this.focused++;}
  showModal(){this.open=true;}close(){this.open=false;}
  all(test,out=[]){if(test(this))out.push(this);for(const child of this.children)child.all(test,out);return out;}
  find(test){return this.all(test)[0]||null;}
}
const byText=(node,tag,label)=>node.find(item=>item.tagName===tag&&item.textContent===label);

/* What a guest may call (AccessPolicy: GET of /auth/me, the guest read prefixes and /api/v1/guest/; the three guest
   writes; sign-out). Anything else would answer 403 for a guest device, so the page must never ask for it. */
const GUEST_MAY=[['GET',/^\/api\/v1\/auth\/me$/],['POST',/^\/api\/v1\/auth\/logout$/],['GET',/^\/api\/v1\/guest\/(catalogue\/entries|mine)\?/],['GET',/^\/api\/v1\/guest\/requests$/],
  ['GET',/^\/api\/v1\/entries\/\d+(\/chapters)?$/],['POST',/^\/api\/v1\/guest\/(requests|requests\/mihon-backup|reports)$/]];

function guestPage(respond,{hash='',me={user:'Sam',role:'guest',via:'guest',guest_identity:'guest:i1'}}={}){
  const body=new Node('body'),calls=[],timers=[],stored={};
  // Every element with an id, and every navigation button, as guest.html ships them.
  for(const match of html.matchAll(/<([a-z0-9]+)\b([^>]*)>/g)){
    const [,tag,attrs]=match;
    if(!/\b(id|data-guest-route|data-guest-mine)="/.test(attrs)||tag==='symbol'||tag==='html')continue;
    const node=new Node(tag);
    for(const [,key,value] of attrs.matchAll(/([a-z-]+)="([^"]*)"/g))node.setAttribute(key,value);
    if(/\shidden(\s|\/|$)/.test(attrs+' '))node.hidden=true;
    if(/\sdisabled(\s|\/|$)/.test(attrs+' '))node.disabled=true;
    body.append(node);
  }
  const rootNode=new Node('html');
  const context={console,JSON,Date,Math,Number,String,Object,Array,Promise,Error,Set,RegExp,encodeURIComponent,Node,
    setTimeout:(fn,ms)=>{timers.push({fn,ms});return timers.length;},clearTimeout(){},
    matchMedia:()=>({matches:false,addEventListener(){}}),
    localStorage:{getItem:key=>key in stored?stored[key]:null,setItem:(key,value)=>{assert.equal(key,'autosourcarr.colorMode','only the light/dark choice is stored');stored[key]=value;}},
    sessionStorage:{getItem(){throw new Error('no session storage');},setItem(){throw new Error('no session storage');}},
    location:{hash,href:'/',reload(){}},
    document:{documentElement:rootNode,readyState:'complete',title:'',getElementById:id=>body.find(node=>node.id===id),createElement:tag=>new Node(tag),
      querySelectorAll:selector=>{const name=/^\[([a-z-]+)\]$/.exec(selector)[1];return body.all(node=>name in node.attributes);},addEventListener(){}},
    fetch:async(url,options={})=>{
      const method=options.method||'GET';calls.push({method,url,options});
      assert.ok(GUEST_MAY.some(([verb,pattern])=>verb===method&&pattern.test(url)),'a guest page asked for something a guest may not call: '+method+' '+url);
      assert.equal(options.credentials,'same-origin');
      const answer=url==='/api/v1/auth/me'&&me?{status:200,body:me}:await respond(method,url,options);
      return {ok:answer.status<400,status:answer.status,headers:{get:name=>name==='Retry-After'?answer.retry||null:null},json:async()=>answer.body};
    },
    addEventListener:(name,handler)=>{(context.windowListeners[name]||=[]).push(handler);},windowListeners:{}};
  context.globalThis=context;context.window=context;vm.createContext(context);
  const page={context,body,calls,timers,rootNode,$:id=>body.find(node=>node.id===id),
    nav:()=>body.all(node=>'data-guest-route' in node.attributes),
    go:async target=>{context.location.hash='#'+target;for(const handler of context.windowListeners.hashchange||[])handler();await settle();},
    urls:()=>calls.map(call=>call.method+' '+call.url)};
  vm.runInContext(script,context,{filename:'guest-app.js'});
  return page;
}
const settle=async()=>{for(let i=0;i<30;i++)await new Promise(resolve=>setImmediate(resolve));};
const ok=body=>({status:200,body});
const HOSTILE='<img src=x onerror=alert(1)>';
const cards=n=>Array.from({length:n},(_,i)=>({id:i+1,preferred_title:i?'Title '+(i+1):HOSTILE,cover_url:'/api/v1/covers/'+(i+1),status_label:'Ongoing',sources:['Alpha']}));

(async()=>{
  /* ---------- the page as shipped ---------- */
  assert.ok(!/\son[a-z]+\s*=\s*["']/i.test(html),'guest.html has no inline event handlers');
  assert.deepEqual([...html.matchAll(/<script\b[^>]*src="([^"]+)"/g)].map(m=>m[1]),['/static/guest-app.js?v=0.6.3'],'the guest page loads one script: none of the admin scripts');
  assert.ok(!/<script(?![^>]*\bsrc=)/.test(html),'no inline script');
  assert.ok(!/innerHTML|insertAdjacentHTML|outerHTML|document\.write/.test(script),'guest-app.js never builds markup from data');
  assert.ok(!/ui-preferences|\/api\/v1\/(events|tasks|settings|attention|status|health|errors|keys|accounts|notifications|push)/.test(script),'no admin route is named in the guest script');
  assert.ok(!/setInterval/.test(script),'nothing polls');
  const navHtml=html.slice(html.indexOf('<nav class="appNav"'),html.indexOf('</nav>'));
  assert.deepEqual([...navHtml.matchAll(/data-guest-route="([^"]+)"[^>]*>.*?<span>([^<]+)<\/span>/g)].map(m=>[m[1],m[2]]),
    [['/catalogue','Catalogue'],['/request','Request a title'],['/mine','My requests and reports'],['/device','This device']]);
  assert.ok(!/data-tab=|data-route=|data-instance-tool=|data-nav-group=/.test(html),'none of the admin navigation is in the guest page');
  assert.match(navHtml,/id="guestNavCommunity" data-guest-nav-slot="votes quick-review find-and-merge" hidden/,'the place for votes, quick review and find-and-merge exists and shows nothing');
  assert.ok(!/reader-extension|readerSetup|Add to Mihon|data-testid="reader/i.test(html),'no reader-key or Mihon setup controls');
  assert.match(html,/an admin of this server makes a reader key for you/);
  assert.match(html,/id="guestReportNote"[^>]*maxlength="500"/);
  for(const id of ['riMenuToggle','riSidebar','riSidebarScrim','mainContent','toast'])assert.ok(html.includes('id="'+id+'"'),id+' keeps the shell\'s id so the shared styles apply');
  assert.match(html,/<html data-ui="reimagined"/);assert.match(html,/href="\/static\/ui\.css\?v=/);

  /* ---------- a guest device: catalogue, paging, search, "preparing" ---------- */
  {
    let preparing=1;
    const page=guestPage((method,url)=>{
      if(url.startsWith('/api/v1/guest/catalogue/entries?')){
        if(preparing-->0)return {status:503,retry:'2',body:{detail:'AutoSourcarr is preparing this page. Retry shortly.'}};
        const q=new URLSearchParams(url.split('?')[1]);
        if(q.get('search'))return ok({items:cards(1),next_cursor:null,has_more:false});
        return ok(q.get('cursor')?{items:cards(2),next_cursor:null,has_more:false}:{items:cards(3),next_cursor:'70',has_more:true});
      }
      throw new Error('unexpected '+url);
    });
    await settle();
    assert.deepEqual(page.urls(),['GET /api/v1/auth/me','GET /api/v1/guest/catalogue/entries?limit=48'],'a guest device start asks who it is and for the catalogue, nothing else');
    assert.equal(page.$('guestWho').textContent,'Guest · Sam');
    assert.ok(page.$('guestCatalogue').classList.contains('active')&&!page.$('guestStart').classList.contains('active'));
    assert.equal(page.nav().find(node=>node.getAttribute('aria-current')==='page').getAttribute('data-guest-route'),'/catalogue');
    // "Preparing" is a calm waiting state with Retry, not an error; it is tried again by a timer, a few times only.
    const stateBox=page.$('guestCatalogueState');
    assert.equal(stateBox.getAttribute('data-state'),'waiting');assert.match(stateBox.textContent,/preparing this page/);
    assert.equal(page.timers.filter(t=>t.ms===2000).length,1,'one retry is planned from Retry-After');
    await byText(stateBox,'BUTTON','Retry').emit('click');await settle();
    assert.equal(stateBox.getAttribute('data-state'),null);
    const grid=page.$('guestCatalogueGrid');
    assert.equal(grid.children.length,3);
    assert.ok(grid.textContent.includes(HOSTILE),'a title is shown as text');
    assert.equal(grid.children[1].getAttribute('href'),'#/entry/2');
    assert.equal(grid.find(node=>node.tagName==='IMG').getAttribute('src'),'/api/v1/covers/1?size=thumb');
    assert.equal(page.$('guestCatalogueNext').disabled,false);assert.equal(page.$('guestCataloguePrevious').disabled,true);
    await page.$('guestCatalogueNext').emit('click');await settle();
    assert.equal(page.calls.at(-1).url,'/api/v1/guest/catalogue/entries?limit=48&cursor=70');
    assert.equal(page.$('guestCataloguePage').textContent,'Page 2');assert.equal(page.$('guestCatalogueNext').disabled,true);
    await page.$('guestCataloguePrevious').emit('click');await settle();
    assert.equal(page.calls.at(-1).url,'/api/v1/guest/catalogue/entries?limit=48');
    page.$('guestCatalogueSearch').value='  one piece & more ';
    assert.equal(await page.$('guestCatalogueForm').emit('submit'),true,'the form does not reload the page');await settle();
    assert.equal(page.calls.at(-1).url,'/api/v1/guest/catalogue/entries?limit=48&search=one%20piece%20%26%20more');
    assert.equal(page.$('guestCataloguePage').textContent,'1 match');assert.equal(page.$('guestCatalogueClear').hidden,false);
    // The stale retry timer of the first try does nothing any more.
    const before=page.calls.length;for(const timer of page.timers)timer.fn();await settle();
    assert.equal(page.calls.length,before,'a retry of an older view is dropped');
    // Light/dark: the one thing kept in the browser.
    await page.$('guestThemeToggle').emit('click');
    assert.equal(page.rootNode.getAttribute('data-color-mode'),'light');
  }

  /* ---------- entry page and "Mark as incorrect" ---------- */
  {
    const sent=[];let reportAnswer={status:201,body:{id:5,status:'pending',kind:'chapter',already_reported_by_you:false}};
    const page=guestPage((method,url,options)=>{
      if(url==='/api/v1/entries/7')return ok({id:7,preferred_title:'Berserk',status_label:'Ongoing',author:'Miura',artist:'Miura',genre:'Action, Drama',description:HOSTILE,cover_url:'/api/v1/covers/7',
        titles:[{title:'Berserk'},{title:'ベルセルク'}],matches:[{source_id:'1',source_name:'Alpha',source_lang:'en',source_title:'Berserk',real_url:'https://alpha.example/title/7',chapter_count:2}],
        source_variants:[{source_id:'2',source_name:'Beta',source_title:'Berserk (colour)',real_url:'javascript:alert(1)'}],identities:[]});
      if(url==='/api/v1/entries/7/chapters')return ok({items:[{id:71,display_name:'Chapter 1',chapter_number:1,upload_date:1700000000000,serving_source_name:'Alpha',content_access:'open'},
        {id:72,display_name:'',chapter_number:2,serving_source_name:'Alpha',content_access:'locked'}]});
      if(url==='/api/v1/guest/reports'){sent.push(JSON.parse(options.body));return reportAnswer;}
      if(url==='/api/v1/entries/9'||url==='/api/v1/entries/9/chapters')return {status:404,body:{detail:'Entry not found'}};
      throw new Error('unexpected '+url);
    },{hash:'#/entry/7'});
    await settle();
    assert.deepEqual(page.urls(),['GET /api/v1/auth/me','GET /api/v1/entries/7','GET /api/v1/entries/7/chapters']);
    assert.equal(page.$('guestEntryTitle').textContent,'Berserk');assert.equal(page.$('guestEntrySubtitle').textContent,'Ongoing · Miura');
    const entry=page.$('guestEntryBody');
    assert.ok(entry.textContent.includes(HOSTILE),'the description is text');assert.match(entry.textContent,/Also known as: ベルセルク/);
    const links=entry.all(node=>node.tagName==='A'&&node.getAttribute('target')==='_blank');
    assert.deepEqual(links.map(link=>link.getAttribute('href')),['https://alpha.example/title/7'],'only a web address becomes a link');
    assert.equal(links[0].getAttribute('rel'),'noopener noreferrer');
    assert.match(entry.textContent,/Chapters \(2\)/);assert.match(entry.textContent,/Chapter 2/);assert.match(entry.textContent,/locked at the source/);
    // A chapter: the dialog names it, the note is counted, the report carries the chapter and the note.
    const buttons=entry.all(node=>node.tagName==='BUTTON'&&node.getAttribute('data-report')==='chapter');
    assert.equal(buttons.length,2);
    await buttons[0].emit('click');
    const dialog=page.$('guestReportDialog');
    assert.equal(dialog.open,true);assert.equal(page.$('guestReportTarget').textContent,'Chapter: Chapter 1 of Berserk');assert.equal(page.$('guestReportNote').focused,1);
    page.$('guestReportNote').value='  wrong series  ';await page.$('guestReportNote').emit('input');
    assert.equal(page.$('guestReportCount').textContent,'16 of 500 characters');
    await page.$('guestReportForm').emit('submit');await settle();
    assert.deepEqual(sent.at(-1),{chapter_id:71,note:'wrong series'});
    assert.match(page.$('guestReportStatus').textContent,/Sent\. An admin will look at it/);assert.equal(page.$('guestReportSend').hidden,true);
    await page.$('guestReportClose').emit('click');
    assert.equal(dialog.open,false);assert.equal(buttons[0].focused,1,'focus goes back to the button that opened the dialog');
    // The entry, without a note; reported before; a note that is too long is not sent; reports switched off.
    const whole=entry.find(node=>node.tagName==='BUTTON'&&node.getAttribute('data-report')==='entry');
    assert.equal(whole.textContent,'Mark this entry as incorrect');
    reportAnswer={status:200,body:{id:6,status:'pending',kind:'entry',already_reported_by_you:true}};
    await whole.emit('click');await page.$('guestReportForm').emit('submit');await settle();
    assert.deepEqual(sent.at(-1),{entry_id:7});assert.match(page.$('guestReportStatus').textContent,/reported this before/);
    await page.$('guestReportClose').emit('click');await whole.emit('click');
    page.$('guestReportNote').value='x'.repeat(501);const count=sent.length;
    await page.$('guestReportForm').emit('submit');await settle();
    assert.equal(sent.length,count);assert.match(page.$('guestReportStatus').textContent,/at most 500 characters/);
    page.$('guestReportNote').value='';reportAnswer={status:409,body:{detail:'Guest reports are switched off.'}};
    await page.$('guestReportForm').emit('submit');await settle();
    assert.match(page.$('guestReportStatus').textContent,/switched off on this server/);assert.equal(page.$('guestReportSend').disabled,false);
    reportAnswer={status:429,body:{detail:'You sent 20 reports in the last 24 hours.'}};
    await page.$('guestReportForm').emit('submit');await settle();
    assert.match(page.$('guestReportStatus').textContent,/20 reports in the last 24 hours/);
    await page.$('guestReportDialog').emit('cancel');assert.equal(dialog.open,false,'Escape closes the dialog');
    // An entry that is gone: said plainly, with the way back.
    await page.go('/entry/9');
    assert.match(page.$('guestEntryState').textContent,/no longer exists/);assert.equal(page.$('guestEntryBody').children.length,0);
  }

  /* ---------- Request a title ---------- */
  {
    const sent=[];let allowance={enabled:true,limit:20,days:7,used:18,remaining:2,unlimited:false,auto_approve:false};
    let answer=()=>({status:201,body:{counts:{requested:1,joined:1,already:1,available:1,declined:1,over_limit:1,queue_full:0,invalid:0},auto_approved:0,
      titles:[{title:HOSTILE,result:'requested',status:'pending'},{title:'B',result:'joined'},{title:'C',result:'already'},{title:'D',result:'available'},{title:'E',result:'declined',note:'not in English'},{title:'F',result:'over-limit'}],
      limit:{limit:20,days:7,used:20,unlimited:false,remaining:0}}});
    const page=guestPage((method,url,options)=>{
      if(method==='GET'&&url==='/api/v1/guest/requests')return ok({requests:[],allowance});
      if(method==='POST'){sent.push({url,options});return answer();}
      throw new Error('unexpected '+url);
    },{hash:'#/request'});
    await settle();
    assert.deepEqual(page.urls(),['GET /api/v1/auth/me','GET /api/v1/guest/requests']);
    assert.equal(page.$('guestAllowance').textContent,'You can ask for 2 more titles (20 in 7 days, 18 used).');
    assert.equal(page.$('guestRequestForms').hidden,false);
    // Nothing typed: nothing sent.
    await page.$('guestTitleForm').emit('submit');await settle();
    assert.equal(sent.length,0);assert.match(page.$('guestRequestResult').textContent,/Type at least one title/);
    page.$('guestTitles').value=' One Piece \n\nBerserk\r\nOne Piece\n';
    await page.$('guestTitleForm').emit('submit');await settle();
    assert.equal(sent[0].url,'/api/v1/guest/requests');assert.deepEqual(JSON.parse(sent[0].options.body),{titles:['One Piece','Berserk']});
    const result=page.$('guestRequestResult').textContent;
    assert.ok(result.includes(HOSTILE));
    for(const text of ['2 titles were requested, 4 not','Requested','others asked for it too','You asked for this before','Already in the library','Declined before','Admin note: not in English','Over your limit'])assert.ok(result.includes(text),text);
    assert.equal(page.$('guestAllowance').textContent,'You can ask for 0 more titles (20 in 7 days, 20 used).','the limit left follows the answer');
    assert.equal(page.$('guestTitles').value,'');
    page.$('guestTitles').value=Array.from({length:51},(_,i)=>'T'+i).join('\n');
    await page.$('guestTitleForm').emit('submit');await settle();
    assert.equal(sent.length,1);assert.match(page.$('guestRequestResult').textContent,/51 titles; send at most 50/);
    // A backup file: sent as it is with its name; too large or missing is said before anything is sent.
    await page.$('guestBackupForm').emit('submit');await settle();
    assert.equal(sent.length,1);assert.match(page.$('guestRequestResult').textContent,/Choose a \.tachibk/);
    page.$('guestBackupFile').files=[{name:'big.tachibk',size:16*1024*1024+1}];
    await page.$('guestBackupForm').emit('submit');await settle();
    assert.equal(sent.length,1);assert.match(page.$('guestRequestResult').textContent,/larger than 16 MiB/);
    const file={name:'Sam’s backup.tachibk',size:1234};page.$('guestBackupFile').files=[file];
    await page.$('guestBackupForm').emit('submit');await settle();
    assert.equal(sent[1].url,'/api/v1/guest/requests/mihon-backup');assert.equal(sent[1].options.body,file);
    assert.equal(sent[1].options.headers['X-Filename-Utf8'],encodeURIComponent('Sam’s backup.tachibk'));assert.equal(sent[1].options.headers['Content-Type'],'application/octet-stream');
    // Refusals are said in words; the form stays usable.
    page.$('guestTitles').value='X';answer=()=>({status:429,body:{detail:'Too many requests were sent from this guest; wait a few minutes.'}});
    await page.$('guestTitleForm').emit('submit');await settle();
    assert.match(page.$('guestRequestResult').textContent,/wait a few minutes/);assert.equal(page.$('guestTitlesSend').disabled,false);assert.equal(page.$('guestTitles').value,'X');
    // Switched off, no limit, auto-approve.
    allowance={enabled:false};await page.go('/device');await page.go('/request');
    assert.equal(page.$('guestAllowance').textContent,'Requests are switched off on this server.');assert.equal(page.$('guestRequestForms').hidden,true);
    allowance={enabled:true,limit:0,unlimited:true,remaining:null,auto_approve:true};await page.go('/device');await page.go('/request');
    assert.match(page.$('guestAllowance').textContent,/^You have no request limit\. Your requests need no approval/);assert.equal(page.$('guestRequestForms').hidden,false);
  }

  /* ---------- My requests and reports ---------- */
  {
    const report=(id,extra)=>Object.assign({type:'report',id,kind:'chapter',status:'pending',sent:1800000000,entry:{id:7,title:'Berserk'},chapter:{id:71,label:'Chapter 1'},note:'',finished:null,outcome:null,reply:''},extra);
    let withRequests=false;
    const page=guestPage((method,url)=>{
      if(url.startsWith('/api/v1/guest/mine?')){
        const q=new URLSearchParams(url.split('?')[1]),archived=q.get('archived')==='true';
        if(q.get('only')==='reports')return ok({archived,sections:{reports:{items:[report(3,{kind:'entry',chapter:null})],next_cursor:null,has_more:false}}});
        const sections={reports:archived?{items:[report(2,{status:'fixed',finished:1800000500,outcome:'fixed',reply:HOSTILE})],next_cursor:null,has_more:false}
          :{items:[report(1,{note:'my own note'})],next_cursor:'1',has_more:true}};
        if(withRequests)sections.requests={items:[{type:'request',id:9,status:'approved',sent:1800000100,title:'Vagabond',progress:'the import is searching'}],next_cursor:null,has_more:false};
        return ok({archived,name:'Sam',sections,limits:{reports_per_day:20,reports_sent_today:3,report_note_length:500}});
      }
      if(url==='/api/v1/guest/requests')return ok({allowance:{enabled:true},requests:[
        {id:1,title:'One Piece',status:'pending',requested_at:1800000000,other_requesters:2,note:'',progress:''},
        {id:2,title:'Monster',status:'declined',requested_at:1800000000,finished_at:1800000900,note:'not available',other_requesters:0},
        {id:3,title:'Pluto',status:'completed',requested_at:1800000000,finished_at:1800000900,entry_id:44,note:'',other_requesters:0}]});
      throw new Error('unexpected '+url);
    },{hash:'#/mine'});
    await settle();
    // Today the server's list has reports only: the guest's own request list stands in for the missing section.
    assert.deepEqual(page.urls(),['GET /api/v1/auth/me','GET /api/v1/guest/mine?archived=false','GET /api/v1/guest/requests']);
    const mine=page.$('guestMineBody');
    assert.deepEqual(mine.all(node=>'data-section' in node.attributes).map(node=>node.getAttribute('data-section')),['requests','reports']);
    let text=mine.textContent;
    for(const part of ['Requests (1)','One Piece','Waiting for an admin','2 other guests asked for it too','Reports (1+)','Chapter 1 of Berserk','Your note: my own note','Reports in the last 24 hours: 3 of 20','Choose Refresh'])assert.ok(text.includes(part),part);
    assert.ok(!text.includes('Monster')&&!text.includes('Pluto'),'finished requests are in the archive');
    await byText(mine,'BUTTON','Show more').emit('click');await settle();
    assert.equal(page.calls.at(-1).url,'/api/v1/guest/mine?archived=false&only=reports&cursor=1');
    assert.match(page.$('guestMineBody').textContent,/Reports \(2\)/);assert.match(page.$('guestMineBody').textContent,/Entry|Berserk/);
    // Archive: finished items with their badges and the admin's words as text.
    const [openChip,archiveChip]=page.body.all(node=>'data-guest-mine' in node.attributes);
    await archiveChip.emit('click');await settle();
    assert.equal(archiveChip.getAttribute('aria-pressed'),'true');assert.equal(openChip.getAttribute('aria-pressed'),'false');
    text=page.$('guestMineBody').textContent;
    for(const part of ['Monster','Declined','Admin: not available','Pluto','In the library','Fixed','Admin: '+HOSTILE])assert.ok(text.includes(part),part);
    assert.ok(!text.includes('One Piece'));
    assert.equal(page.$('guestMineBody').find(node=>node.tagName==='A'&&node.getAttribute('href')==='#/entry/44').textContent,'Pluto');
    assert.deepEqual(page.$('guestMineBody').all(node=>node.getAttribute('class')==='guestBadge').map(node=>node.getAttribute('data-tone')),['declined','completed','completed']);
    // When the server sends a "requests" section, it is used as it is and the stand-in is not asked.
    withRequests=true;const before=page.calls.length;
    await openChip.emit('click');await settle();
    assert.deepEqual(page.calls.slice(before).map(call=>call.url),['/api/v1/guest/mine?archived=false']);
    text=page.$('guestMineBody').textContent;
    for(const part of ['Vagabond','Approved, being added','the import is searching'])assert.ok(text.includes(part),part);
    // Refresh reads again; there is no stream and no timer for it.
    await page.$('guestMineRefresh').emit('click');await settle();
    assert.equal(page.calls.at(-1).url,'/api/v1/guest/mine?archived=false');assert.equal(page.timers.length,0,'no timer: a status is read again by the guest');
  }

  /* ---------- This device: a guest device, a guest account, a portal guest ---------- */
  {
    const page=guestPage((method,url)=>{if(method==='POST'&&url==='/api/v1/auth/logout')return ok({});throw new Error('unexpected '+url);},{hash:'#/device'});
    await settle();
    assert.deepEqual(page.urls(),['GET /api/v1/auth/me']);
    assert.equal(page.$('guestDeviceWho').textContent,'This device is a guest (Sam).');
    const actions=page.$('guestDeviceActions');
    assert.equal(byText(actions,'A','Sign in with an account').getAttribute('href'),'/login','a guest device can reach the login form');
    await byText(actions,'BUTTON','Forget this device').emit('click');await settle();
    assert.equal(page.calls.at(-1).method+' '+page.calls.at(-1).url,'POST /api/v1/auth/logout');assert.equal(page.context.location.href,'/login');

    const account=guestPage(()=>{throw new Error('nothing else');},{hash:'#/device',me:{user:'kim',role:'guest',via:'session',guest_identity:null}});
    await settle();
    assert.equal(account.$('guestDeviceWho').textContent,'Signed in as kim (guest account).');
    assert.ok(byText(account.$('guestDeviceActions'),'BUTTON','Sign out'));assert.equal(byText(account.$('guestDeviceActions'),'A','Sign in with an account'),null);
    const portal=guestPage(()=>{throw new Error('nothing else');},{hash:'#/device',me:{user:'pat',role:'guest',via:'external',guest_identity:null}});
    await settle();
    assert.match(portal.$('guestDeviceWho').textContent,/sign-in portal as pat \(guest\)/);assert.equal(portal.$('guestDeviceActions').children.length,0);
  }

  /* ---------- not a guest, and a guest whose access ended ---------- */
  {
    const admin=guestPage(()=>{throw new Error('nothing else is asked');},{me:{user:'owner',role:'owner',via:'session'}});
    await settle();
    assert.deepEqual(admin.urls(),['GET /api/v1/auth/me'],'somebody who is not a guest: one question, then nothing');
    assert.match(admin.$('guestStartText').textContent,/pages for guests\. You are signed in as owner \(owner\)/);
    assert.equal(byText(admin.$('guestStartActions'),'A','Open AutoSourcarr').getAttribute('href'),'/');
    assert.ok(admin.$('guestStart').classList.contains('active'));assert.ok(admin.nav().every(button=>button.disabled));
    await admin.go('/mine');assert.equal(admin.calls.length,1,'navigation does nothing for them');

    let ended=false;
    const guest=guestPage((method,url)=>ended?{status:401,body:{detail:'Sign-in required.',login:'/login'}}:ok({items:cards(1),next_cursor:null,has_more:false}));
    await settle();ended=true;
    await guest.go('/mine');
    assert.match(guest.$('guestStartText').textContent,/no longer signed in as a guest/);
    assert.equal(byText(guest.$('guestStartActions'),'A','Sign in').getAttribute('href'),'/login');
    const count=guest.calls.length;await guest.go('/request');
    assert.equal(guest.calls.length,count,'after the access ended nothing more is asked');
    // The server is not answering at the start: said plainly, with Retry, and nothing else is asked.
    const down=guestPage(()=>{throw new Error('offline');},{me:null});
    await settle();
    assert.deepEqual(down.urls(),['GET /api/v1/auth/me']);
    assert.match(down.$('guestStartText').textContent,/AutoSourcarr is not answering/);assert.ok(byText(down.$('guestStartActions'),'BUTTON','Retry'));
  }

  /* ---------- the guard itself: a route outside the list is refused before it is sent ---------- */
  const routes=script.slice(script.indexOf('const GUEST_ROUTES = ['),script.indexOf('];',script.indexOf('const GUEST_ROUTES = [')));
  assert.equal([...routes.matchAll(/\['(GET|POST)'/g)].length,8,'the list of routes the guest page may call');
  assert.match(script,/if \(!GUEST_ROUTES\.some\(\(\[verb, pattern\]\) => verb === method && pattern\.test\(path\)\)\) throw/);
  console.log('ui_v062_guest_shell: ok');
})().catch(error=>{console.error(error);process.exit(1);});
