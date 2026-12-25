// 0.6.2 (GST-3, GST-5): the admins' Requests and Reports pages (requests-reports.js) and their places in the app:
// sidebar entries with counts, addresses, search words, live topics. Approve, decline with a note, reopen, why approve
// is unavailable; a report with its reporters and notes as text, confirm with the chosen fix, dismiss with a reply.
// No browser needed.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=file=>fs.readFileSync(path.join(root,file),'utf8');
const script=read('requests-reports.js'),index=read('index.html');

class Node{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.children=[];this.attributes={};this.listeners={};this.text='';this.id='';this.hidden=false;this._value='';this.disabled=false;this.checked=false;this.focused=0;
    const classes=()=>new Set(String(this.attributes.class||'').split(/\s+/).filter(Boolean));
    this.classList={contains:name=>classes().has(name),toggle:(name,on)=>{const set=classes();if(on)set.add(name);else set.delete(name);this.attributes.class=[...set].join(' ');}};}
  // A select without a chosen value shows its first option, as in a browser.
  get value(){return this._value===''&&this.tagName==='SELECT'&&this.children[0]?this.children[0].value:this._value;}
  set value(value){this._value=String(value);}
  setAttribute(key,value){this.attributes[key]=String(value);if(key==='id')this.id=String(value);if(key==='value')this._value=String(value);}
  getAttribute(key){return key in this.attributes?this.attributes[key]:null;}
  append(...items){for(const item of items)this.children.push(item instanceof Node?item:Object.assign(new Node('#text'),{text:String(item)}));}
  replaceChildren(...items){this.children=[];this.text='';this.append(...items);}
  get textContent(){return this.text+this.children.map(child=>child.textContent).join('');}
  set textContent(value){this.children=[];this.text=String(value);}
  set innerHTML(value){throw new Error('markup is never set from data');}
  addEventListener(name,handler){(this.listeners[name]||=[]).push(handler);}
  async emit(name){for(const handler of this.listeners[name]||[])await handler({type:name,target:this,preventDefault(){}});}
  focus(){this.focused++;}
  all(test,out=[]){if(test(this))out.push(this);for(const child of this.children)child.all(test,out);return out;}
  find(test){return this.all(test)[0]||null;}
}
const byText=(node,tag,label)=>node.find(item=>item.tagName===tag&&item.textContent===label);
const HOSTILE='<img src=x onerror=alert(1)>';
const failure=(status,message)=>Object.assign(new Error(message),{status_code:status});

function adminPage(server,{confirmAnswer=true}={}){
  const body=new Node('body'),calls=[],toasts=[],confirms=[],counts={},subs=[],opened=[];
  for(const id of ['requests','reports','requestsBody','requestsRefresh','reportsBody','reportsRefresh']){const node=new Node('div');node.setAttribute('id',id);body.append(node);}
  const context={console,JSON,Date,Math,Number,String,Object,Array,Promise,Error,Set,encodeURIComponent,Node,
    setTimeout(){throw new Error('the pages plan no timers');},setInterval(){throw new Error('the pages do not poll');},
    document:{getElementById:id=>body.find(node=>node.id===id),createElement:tag=>new Node(tag)},
    api:async(url,options={})=>{
      const method=options.method||'GET',sent=options.body===undefined?undefined:JSON.parse(options.body);
      calls.push([method,url,sent]);
      assert.equal(options.noMutationRefresh,true,'these calls do not trigger the catalogue refresh');
      return server(method,url,sent);
    },
    toast:message=>toasts.push(message),confirm:message=>{confirms.push(message);return confirmAnswer;},
    switchTab:async tab=>{opened.push(['tab',tab]);},openInlineEntry:async(kind,id)=>{opened.push([kind,id]);},
    AutoSourcarrReimagined:{navCount:(name,value)=>{counts[name]=value;}},
    AutoSourcarrLive:{subscribe:options=>{subs.push(options);return {unsubscribe(){}};},userEditing:()=>false}};
  context.globalThis=context;context.window=context;vm.createContext(context);
  vm.runInContext(script,context,{filename:'requests-reports.js'});
  return {context,body,calls,toasts,confirms,counts,subs,opened,$:id=>body.find(node=>node.id===id),
    show:id=>{for(const name of ['requests','reports'])body.find(node=>node.id===name).classList.toggle('active',name===id);}};
}
const settle=async()=>{for(let i=0;i<20;i++)await new Promise(resolve=>setImmediate(resolve));};

(async()=>{
  /* ---------- Requests ---------- */
  {
    let rules={enabled:true,limit:20,days:7,limits:{},auto_approve:['sam'],auto_approve_unlimited:true,import_ready:true};
    const rows=[
      {id:1,title:HOSTILE,status:'pending',origin:'backup',created_at:1800000000,source_name:'Alpha',author:'Someone',description:'A <b>bold</b> description',auto_approved:false,import_id:'',progress:'',entry_id:null,
        requesters:[{identity:'guest:i1',name:'Sam',requested_at:1800000000},{identity:'authelia:kim',name:'<b>Kim</b>',requested_at:1800000100}]},
      {id:2,title:'Berserk',status:'pending',requesters:[{identity:'guest:i1',name:'Sam',requested_at:1800000000}]},
      {id:3,title:'Monster',status:'approved',import_id:'imp-1',progress:'waiting for an admin under Imports',requesters:[{identity:'guest:i1',name:'Sam',requested_at:1800000000}]},
    ];
    let approveAnswer=body=>({approved:body.ids.length,import_id:'imp-2',task_id:'t1',ids:body.ids,not_pending:[]});
    const page=adminPage((method,url,body)=>{
      if(method==='GET'&&url==='/api/v1/requests')return {requests:rows.filter(row=>row.status==='pending'||row.status==='approved'),counts:{pending:rows.filter(r=>r.status==='pending').length,approved:1,completed:1,declined:1},rules,status:'open'};
      if(url==='/api/v1/requests/list')return {requests:body.status==='declined'?[{id:8,title:'Old',status:'declined',note:HOSTILE,decided_by:'owner',decided_at:1800000500,requesters:[{name:'Sam',identity:'guest:i1',requested_at:1800000000}]}]
        :body.status==='completed'?[{id:9,title:'Pluto',status:'completed',entry_id:44,completed_at:1800000600,requesters:[]}]:[],counts:{pending:2,approved:1,completed:1,declined:1},has_more:false};
      if(url==='/api/v1/requests/approve')return approveAnswer(body);
      if(url==='/api/v1/requests/decline'){rows.find(row=>row.id===body.ids[0]).status='declined';return {declined:1,ids:body.ids,not_open:[]};}
      if(url==='/api/v1/requests/reopen')return {reopened:1,ids:body.ids,not_reopened:[]};
      if(url.startsWith('/api/v1/reports'))return {items:[],open:4,archived:0,next_cursor:null,has_more:false};
      throw new Error('unexpected '+method+' '+url);
    });
    await settle();
    // The sidebar counts are read once when the app opens (no timer), and follow the live topics afterwards.
    assert.deepEqual(page.calls,[['POST','/api/v1/requests/list',{status:'pending',limit:1,offset:0}],['GET','/api/v1/reports?state=open&limit=1',undefined]]);
    assert.deepEqual(JSON.parse(JSON.stringify(page.counts)),{requests:2,reports:4});
    assert.deepEqual(page.subs.map(sub=>[sub.name,sub.topics.join()]),[['guest-requests','requests'],['guest-reports','reports'],['guest-counts','requests,reports']]);
    page.show('requests');
    assert.equal(page.subs[0].when(),true);assert.equal(page.subs[1].when(),false);assert.equal(page.subs[2].when(),false,'the open page keeps its own count');

    await page.context.loadGuestRequestsPage();
    const box=page.$('requestsBody');
    let text=box.textContent;
    for(const part of ['Waiting (2)','Approved (1)','Finished (1)','Declined (1)',HOSTILE,'By Someone','from Alpha','A <b>bold</b> description','Asked by: Sam (','<b>Kim</b>','Rules in force: 20 titles in 7 days per guest; no approval needed for sam'])assert.ok(text.includes(part),part);
    assert.equal(box.all(node=>node.getAttribute('data-request')!==null).length,2,'the waiting view lists the waiting requests');
    // Approve one: the ids go to the import in the admin's name; the result is said in words.
    await byText(box.find(node=>node.getAttribute('data-request')==='2'),'BUTTON','Approve').emit('click');await settle();
    assert.deepEqual(page.calls.find(call=>call[1]==='/api/v1/requests/approve'),['POST','/api/v1/requests/approve',{ids:[2]}]);
    assert.match(page.$('requestsBody').textContent,/1 request was approved and handed to the import/);
    // Approve all shown asks first.
    await byText(page.$('requestsBody'),'BUTTON','Approve all 2 shown').emit('click');await settle();
    assert.match(page.confirms.at(-1),/Approve these 2 requests/);
    assert.deepEqual(page.calls.filter(call=>call[1]==='/api/v1/requests/approve').at(-1)[2],{ids:[1,2]});
    // 503: the import cannot start. Nothing was approved, and the page says why.
    approveAnswer=()=>{throw failure(503,'The import cannot start: MAIN_SUWAYOMI_URL is not set.');};
    await byText(page.$('requestsBody').find(node=>node.getAttribute('data-request')==='1'),'BUTTON','Approve').emit('click');await settle();
    assert.match(page.$('requestsBody').find(node=>node.getAttribute('data-testid')==='requests-notice').textContent,/^Nothing was approved: The import cannot start: MAIN_SUWAYOMI_URL is not set\.$/);
    approveAnswer=()=>{throw failure(409,'None of these requests is waiting for approval any more (somebody decided them already).');};
    await byText(page.$('requestsBody').find(node=>node.getAttribute('data-request')==='1'),'BUTTON','Approve').emit('click');await settle();
    assert.match(page.$('requestsBody').textContent,/somebody decided them already/);
    // The server says beforehand that approving cannot work: the button is off with the reason, declining still works.
    rules={...rules,import_ready:false};
    await page.$('requestsRefresh').emit('click');await settle();
    assert.match(page.$('requestsBody').find(node=>node.getAttribute('data-testid')==='requests-import-unavailable').textContent,/Approving is not available: no main library is connected/);
    const approveOff=byText(page.$('requestsBody').find(node=>node.getAttribute('data-request')==='1'),'BUTTON','Approve');
    assert.equal(approveOff.disabled,true);assert.match(approveOff.getAttribute('title'),/import cannot start/);
    assert.equal(byText(page.$('requestsBody'),'BUTTON','Approve all 2 shown'),null);
    // Decline with a note: asked in the card, sent with the ids; "Keep it" sends nothing.
    await byText(page.$('requestsBody').find(node=>node.getAttribute('data-request')==='1'),'BUTTON','Decline…').emit('click');
    assert.equal(page.$('requestDeclineNote').getAttribute('maxlength'),'500');assert.equal(page.$('requestDeclineNote').focused,1);
    assert.equal(page.subs[0].busy(),true,'a live update waits while a decision is being written');
    await byText(page.$('requestsBody'),'BUTTON','Keep it').emit('click');
    assert.equal(page.$('requestDeclineNote'),null);assert.equal(page.calls.filter(call=>call[1]==='/api/v1/requests/decline').length,0);
    await byText(page.$('requestsBody').find(node=>node.getAttribute('data-request')==='1'),'BUTTON','Decline…').emit('click');
    page.$('requestDeclineNote').value='  not in English  ';
    await byText(page.$('requestsBody'),'BUTTON','Decline request').emit('click');await settle();
    assert.deepEqual(page.calls.find(call=>call[1]==='/api/v1/requests/decline'),['POST','/api/v1/requests/decline',{ids:[1],note:'not in English'}]);
    assert.match(page.$('requestsBody').textContent,/Declined\. The same guests are not queued for this title again/);
    assert.equal(page.$('requestsBody').all(node=>node.getAttribute('data-request')!==null).length,1);
    assert.equal(page.counts.requests,1,'the sidebar count follows');
    // Approved: progress, the way to the import, and it can still be declined. Finished: the entry. Declined: note as text, reopen.
    const chip=view=>page.$('requestsBody').find(node=>node.getAttribute('data-view')===view);
    await chip('approved').emit('click');await settle();
    text=page.$('requestsBody').textContent;
    assert.ok(text.includes('Import: waiting for an admin under Imports'));
    assert.equal(page.$('requestsBody').find(node=>node.tagName==='A').getAttribute('href'),'#/imports');
    assert.ok(byText(page.$('requestsBody'),'BUTTON','Decline…'));assert.equal(byText(page.$('requestsBody'),'BUTTON','Approve'),null);
    await chip('completed').emit('click');await settle();
    assert.deepEqual(page.calls.at(-1),['POST','/api/v1/requests/list',{status:'completed',limit:50,offset:0}]);
    await byText(page.$('requestsBody'),'BUTTON','Open entry').emit('click');await settle();
    assert.deepEqual(page.opened,[['tab','matrix'],['matrix',44]]);
    await chip('declined').emit('click');await settle();
    text=page.$('requestsBody').textContent;
    assert.ok(text.includes('Declined by owner')&&text.includes('Note: '+HOSTILE));
    await byText(page.$('requestsBody'),'BUTTON','Reopen').emit('click');await settle();
    assert.deepEqual(page.calls.find(call=>call[1]==='/api/v1/requests/reopen'),['POST','/api/v1/requests/reopen',{ids:[8]}]);
    assert.match(page.$('requestsBody').textContent,/The request is waiting again/);
    assert.equal(page.$('requestsBody').all(node=>node.html).length,0);
  }
  {
    // The list cannot be read: said on the page, nothing thrown.
    const page=adminPage(()=>{throw failure(503,'Requests are not available.');});
    await settle();await page.context.loadGuestRequestsPage();
    assert.match(page.$('requestsBody').textContent,/Unable to load the requests: Requests are not available\./);
    assert.deepEqual(JSON.parse(JSON.stringify(page.counts)),{},'no count is shown when it cannot be read');
  }

  /* ---------- Reports ---------- */
  {
    const open=[
      {id:5,kind:'chapter',status:'pending',target:'ok',entry:{id:7,title:'Berserk'},chapter:{id:71,label:'Chapter 1'},reporters:12,reporter_names:['Sam','<i>Kim</i>'],created:1800000000,updated:1800000100,declined_before:1,finished:null},
      {id:6,kind:'entry',status:'pending',target:'ok',entry:{id:8,title:HOSTILE},chapter:null,reporters:1,reporter_names:['Pat'],created:1800000000,declined_before:0,finished:null},
      {id:7,kind:'chapter',status:'pending',target:'gone',entry:{id:9,title:'Gone'},chapter:{id:1,label:'Chapter 9'},reporters:1,reporter_names:['Pat'],created:1800000000,declined_before:0,finished:null},
    ];
    const sent=[];let confirmAnswer=()=>({id:5,status:'fixed'});
    const page=adminPage((method,url,body)=>{
      if(url==='/api/v1/requests/list')return {requests:[],counts:{pending:0}};
      if(url.startsWith('/api/v1/reports?state=open'))return {items:open.slice(),open:open.length,archived:1,next_cursor:null,has_more:false};
      if(url.startsWith('/api/v1/reports?state=archive'))return {items:[{id:2,kind:'chapter',status:'declined',target:'archived',entry:{id:7,title:'Berserk'},chapter:{id:70,label:'Chapter 0'},reporters:1,reporter_names:['Sam'],created:1800000000,declined_before:0,
        finished:{at:1800000900,by:'owner',outcome:'declined',reply:HOSTILE}}],open:open.length,archived:1,next_cursor:null,has_more:false};
      if(method==='GET'&&url==='/api/v1/reports/5')return {...open.find(item=>item.id===5),reports:[{identity:'guest:i1',name:'Sam',note:HOSTILE,sent:1800000000},{identity:'authelia:kim',name:'<i>Kim</i>',note:'',sent:1800000100}],
        records:[{source_id:'1',source_manga_id:11,source_name:'Alpha',title:'Berserk',match_type:'auto',locked:false},{source_id:'2',source_manga_id:22,source_name:'Beta',title:'Berserk Gaiden',match_type:'manual',locked:true}],
        candidates:[{id:501,source_id:'1',source_name:'Alpha',name:'Ch. 1',scanlator:'Team',active:true,rejected:false,served:true},{id:502,source_id:'2',source_name:'Beta',name:'Ch. 1',scanlator:'',active:true,rejected:false,served:false},
          {id:503,source_id:'3',source_name:'Gamma',name:'Ch. 1',scanlator:'',active:false,rejected:true,served:false}]};
      if(method==='GET'&&url==='/api/v1/reports/6')return {...open.find(item=>item.id===6),reports:[{identity:'authelia:pat',name:'Pat',note:'two works in one',sent:1800000000}],
        records:[{source_id:'1',source_manga_id:31,source_name:'Alpha',title:'A',locked:false},{source_id:'2',source_manga_id:32,source_name:'Beta',title:'B',locked:false},{source_id:'3',source_manga_id:33,source_name:'Gamma',title:'C',locked:false}]};
      if(method==='GET'&&url==='/api/v1/reports/7')return {...open.find(item=>item.id===7),reports:[{identity:'authelia:pat',name:'Pat',note:'',sent:1800000000}]};
      if(method==='POST'){sent.push([url,body]);const answer=url.endsWith('/confirm')?confirmAnswer():{status:'declined'};const id=Number(url.split('/')[4]);const at=open.findIndex(item=>item.id===id);if(at>=0)open.splice(at,1);return answer;}
      throw new Error('unexpected '+method+' '+url);
    });
    await settle();page.show('reports');
    await page.context.loadGuestReportsPage();
    const box=()=>page.$('reportsBody'),card=id=>box().find(node=>node.getAttribute('data-report')===String(id));
    let text=box().textContent;
    for(const part of ['Open (3)','Archive (1)','Chapter 1 of Berserk','12 guests reported it: Sam, <i>Kim</i> and 10 more','Reported before and dismissed 1 time','Entry: '+HOSTILE,'Its chapter no longer exists'])assert.ok(text.includes(part),part);
    assert.equal(page.counts.reports,3);
    assert.equal(byText(card(7),'BUTTON','Open entry'),null,'a target that is gone has no entry to open');
    await byText(card(5),'BUTTON','Open entry').emit('click');await settle();
    assert.deepEqual(page.opened,[['tab','matrix'],['matrix',7]],'the entry is one click away');

    // Review a chapter report: every reporter with the note as text, and the two fixes.
    await byText(card(5),'BUTTON','Review').emit('click');await settle();
    text=card(5).textContent;
    for(const part of ['guest:i1',HOSTILE,'<i>Kim</i>','No note.','Reject one source copy of the chapter','Split source records off into a new entry','Alpha · Ch. 1 · Team · served now','Beta · Berserk Gaiden · locked match'])assert.ok(text.includes(part),part);
    assert.equal(page.$('reportCandidate').children.length,2,'a copy that is rejected already is not offered');
    assert.equal(page.$('reportRecords').hidden,true);assert.equal(page.$('reportCandidate').hidden,false);
    assert.equal(page.subs[1].busy(),true,'a live update waits while a report is being reviewed');
    // Confirm asks first; declining the question changes nothing.
    page.context.confirm=message=>{page.confirms.push(message);return false;};
    await byText(card(5),'BUTTON','Confirm and make this fix').emit('click');await settle();
    assert.equal(sent.length,0);assert.match(page.confirms.at(-1),/Reject the copy from Alpha for this chapter\? The change is made in your name and written to the decision log\./);
    page.context.confirm=message=>{page.confirms.push(message);return true;};
    page.$('reportCandidate').value='502';page.$('reportReply').value='  fixed, thanks  ';
    await byText(card(5),'BUTTON','Confirm and make this fix').emit('click');await settle();
    assert.deepEqual(sent.at(-1),['/api/v1/reports/5/confirm',{fix:'reject-chapter-source',candidate_id:502,reply:'fixed, thanks'}]);
    assert.match(box().find(node=>node.getAttribute('data-testid')==='reports-notice').textContent,/Fixed\. The report moved to the archive/);
    assert.equal(card(5),null);assert.equal(page.counts.reports,2);

    // An entry report: split the chosen source records; all of them or none is refused before anything is sent.
    await byText(card(6),'BUTTON','Review').emit('click');await settle();
    assert.equal(page.$('reportCandidate'),null);assert.equal(page.$('reportFix').children.length,1);assert.equal(page.$('reportRecords').hidden,false);
    const ticks=page.$('reportRecords').all(node=>node.tagName==='INPUT');
    assert.equal(ticks.length,3);
    await byText(card(6),'BUTTON','Confirm and make this fix').emit('click');await settle();
    assert.match(page.toasts.at(-1),/Tick the source records to split off/);
    for(const tick of ticks)tick.checked=true;
    await byText(card(6),'BUTTON','Confirm and make this fix').emit('click');await settle();
    assert.match(page.toasts.at(-1),/At least one source record must stay/);assert.equal(sent.length,1);
    ticks[0].checked=false;
    // The server refuses (handled meanwhile): said in the card, the report stays.
    confirmAnswer=()=>{throw failure(409,'This report was handled already.');};
    await byText(card(6),'BUTTON','Confirm and make this fix').emit('click');await settle();
    assert.deepEqual(sent.at(-1),['/api/v1/reports/6/confirm',{fix:'split-entry',records:[{source_id:'2',source_manga_id:32},{source_id:'3',source_manga_id:33}]}]);
    assert.match(page.confirms.at(-1),/Split 2 source records off into a new entry\?/);
    assert.match(card(6).textContent,/Not done: This report was handled already\./);
    // Dismiss with a reply: the two outcomes.
    page.$('reportReply').value='looks right to me';
    await byText(card(6),'BUTTON','Dismiss: nothing is wrong').emit('click');await settle();
    assert.deepEqual(sent.at(-1),['/api/v1/reports/6/dismiss',{outcome:'declined',reply:'looks right to me'}]);
    assert.match(box().textContent,/Dismissed\. Nothing in the library was changed/);
    // A target that is gone: only dismiss.
    await byText(card(7),'BUTTON','Review').emit('click');await settle();
    assert.match(card(7).textContent,/The chapter no longer exists\. The report can only be dismissed/);
    assert.equal(byText(card(7),'BUTTON','Confirm and make this fix'),null);assert.equal(page.$('reportFix'),null);
    await byText(card(7),'BUTTON','Dismiss: fixed another way').emit('click');await settle();
    assert.deepEqual(sent.at(-1),['/api/v1/reports/7/dismiss',{outcome:'fixed'}]);
    assert.match(box().textContent,/No open reports\./);assert.equal(page.counts.reports,0);
    // Archive: who closed it, how, and the reply as text.
    await box().find(node=>node.getAttribute('data-view')==='archive').emit('click');await settle();
    text=box().textContent;
    for(const part of ['Chapter 0 of Berserk','Dismissed: nothing wrong','Closed by owner','Reply: '+HOSTILE])assert.ok(text.includes(part),part);
    assert.equal(byText(box(),'BUTTON','Review'),null,'a finished report is not decided again');
  }

  /* ---------- their places in the app ---------- */
  assert.ok(!/innerHTML|insertAdjacentHTML|outerHTML/.test(script),'requests-reports.js never builds markup from data');
  assert.ok(!/setInterval|setTimeout/.test(script),'no polling');
  const nav=index.slice(index.indexOf('data-nav-group="activity"'),index.indexOf('data-route="/sources"'));
  assert.match(nav,/<button type="button" data-tab="requests" data-route="\/requests" class="riChildNav">.*?<span>Requests<\/span><span class="taskNavBadge riNavWarn" hidden id="requestsNavBadge"/);
  assert.match(nav,/<button type="button" data-tab="reports" data-route="\/reports" class="riChildNav">.*?<span>Reports<\/span><span class="taskNavBadge riNavWarn" hidden id="reportsNavBadge"/);
  for(const id of ['requests','reports']){
    assert.match(index,new RegExp('<section class="tab" id="'+id+'">'));assert.ok(index.includes('id="'+id+'Body"')&&index.includes('id="'+id+'Refresh"'));
  }
  assert.ok(index.indexOf('/static/requests-reports.js?v=')>index.indexOf('/static/reimagined.js?v='),'loaded after the shell (navCount) and app.js (api)');
  assert.ok(!/\son(click|change|submit|input)=/.test(index.slice(index.indexOf('<section class="tab" id="requests">'),index.indexOf('<section class="tab manualGroupsTab'))),'no inline handlers in the two pages');
  const core=require(path.join(root,'reimagined-core.js'));
  assert.deepEqual(core.parseRoute('#/requests'),{tab:'requests'});assert.deepEqual(core.parseRoute('#/reports'),{tab:'reports'});
  const shell=read('reimagined.js');
  assert.match(shell,/requests:'\/requests',reports:'\/reports'/);
  assert.match(shell,/requests:\['requestsNavBadge'\],reports:\['reportsNavBadge'\]/);
  assert.match(shell,/\{label:'Requests',group:'Activity',icon:'plus',route:'\/requests',words:'[^']*approve decline reopen[^']*guest_requests guest_request_limit guest_request_limit_days guest_request_limits guest_request_auto_approve guest_request_auto_approve_unlimited'\}/);
  assert.match(shell,/\{label:'Reports',group:'Activity',icon:'alert',route:'\/reports',words:'[^']*marked incorrect[^']*guest_reports_per_day'\}/);
  assert.match(read('navigation-state.js'),/const TABS = new Set\(\[[^\]]*'requests','reports'\]\)/);
  const app=read('app.js');
  assert.ok(app.includes("if(tab==='requests')await window.loadGuestRequestsPage?.();")&&app.includes("if(tab==='reports')await window.loadGuestReportsPage?.();"));
  // The live client only listens to topics it knows.
  assert.match(read('live-events.js'),/const KNOWN_TOPICS=\[[^\]]*'requests','reports'\]/);
  // The Guests panel and the join page say what a guest can do now.
  assert.match(read('guests.js'),/Activity → Requests and Activity → Reports/);
  assert.match(read('guest-join.html'),/ask for titles and mark mistakes/);
  console.log('ui_v062_requests_reports: ok');
})().catch(error=>{console.error(error);process.exit(1);});
