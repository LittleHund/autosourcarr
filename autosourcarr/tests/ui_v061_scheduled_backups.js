'use strict';
// 0.6.1 (SET-10): Settings → Backup & restore shows the scheduled backups: the schedule settings (saved through the
// settings route, in use without a restart), "Next scheduled backup", "Last scheduled backup", the kind of every saved
// backup with a filter, and the note that only scheduled backups are pruned.
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const vm=require('node:vm');
const source=fs.readFileSync(path.join(__dirname,'../app/static/instance-tools.js'),'utf8');
const client=fs.readFileSync(path.join(__dirname,'../app/static/generated/api-client.js'),'utf8');
const settle=async()=>{for(let i=0;i<6;i++)await new Promise(resolve=>setImmediate(resolve));};
const id=letter=>letter.repeat(32);
const backup=(letter,kind,day)=>({id:id(letter),kind,created_at:'2026-12-'+day+'T02:00:00Z',bytes:2097152,entries:3,files:4,protected:false,schema_matches_build:true});
const items=[backup('a','scheduled','20'),backup('b','scheduled','19'),backup('c','manual','18'),backup('d','automatic','17'),backup('e','pre-restore','16')];
const schedule=extra=>({available:true,enabled:true,time:'03:00',weekday:'sunday',keep_daily:7,keep_weekly:4,keep_monthly:0,time_zone:'Europe/Amsterdam',problem:null,
  next_run_at:'2026-12-21T02:00:00.0000000Z',next_run_state:'scheduled',waiting:null,
  last:{at:'2026-12-20T02:00:05.0000000Z',status:'completed',message:'Scheduled backup created: 4 files, 2.0 MiB. Removed 1 older scheduled backup; 2 scheduled backups are kept.',backup_id:id('a')},
  last_success_at:'2026-12-20T02:00:05.0000000Z',kept:2,kept_bytes:4194304,...extra});

async function harness(listing,save){
  const nodes=new Map(),calls=[];let created=0;
  function node(key){
    if(!nodes.has(key))nodes.set(key,{id:key,open:false,disabled:false,textContent:'',innerHTML:'',value:'',checked:false,files:[],children:[],className:'',href:'',download:'',attributes:{},
      replaceChildren(...children){this.children=children;},append(...children){this.children.push(...children);},
      addEventListener(){},showModal(){this.open=true;},close(){this.open=false;},focus(){},click(){},
      style:{},hidden:false,isConnected:true,classList:{add(){},remove(){},toggle(){}},setAttribute(name,value){this.attributes[name]=String(value);},remove(){},querySelector(selector){return node(this.id+' '+selector);}});
    return nodes.get(key);
  }
  const nav=node('nav-tool');nav.dataset={instanceTool:'backups'};
  const document={activeElement:nav,body:{append(){}},getElementById:node,createElement:tag=>{const n=node('created-'+(created++));n.tag=tag;return n;},
    querySelectorAll:selector=>selector==='.appNav [data-instance-tool]'?[nav]:[],addEventListener(){}};
  const api=async(url,options={})=>{
    calls.push({url,method:options.method||'GET',body:options.body});
    if(url==='/api/v1/backups')return listing();
    if(url==='/api/v1/settings'&&(options.method||'GET')==='GET')return {revision:'rev-7',groups:[]};
    if(url==='/api/v1/settings'&&options.method==='PUT')return save(JSON.parse(options.body));
    throw Error('Unexpected request '+url);
  };
  const window={AutoSourcarrReimagined:{closeNavigation(){}}};
  const context=vm.createContext({window,document,api,AbortController,TextEncoder,URL,Blob,setTimeout,confirm:()=>true,
    esc:value=>String(value??'').replace(/&/g,'&amp;').replace(/</g,'&lt;'),matchMedia:()=>({matches:false})});
  vm.runInContext(client,context);vm.runInContext(source,context);
  nav.onclick({preventDefault(){},stopPropagation(){}});
  await settle();
  return {node,calls};
}
const fact=(html,label)=>{const match=new RegExp('<span>'+label+'</span><strong>([^<]*)</strong>').exec(html);assert.ok(match,label+' is shown: '+html);return match[1];};

(async()=>{
  // 1. Schedule on: next and last run, the settings in the form, the kinds with a filter, and the pruning note.
  {
    let state=schedule();const saved=[];
    const {node,calls}=await harness(()=>({items,kinds:['manual','scheduled','automatic','pre-restore'],schedule:state,limits:{manual:10,automatic_kept:3}}),
      body=>{saved.push(body);state=schedule({time:'04:30',keep_daily:14});return {revision:'rev-8',changed_keys:['BACKUP_SCHEDULE_TIME'],restart_required:true,message:'Saved to config.json.'};});
    const facts=node('riScheduleFacts').innerHTML;
    assert.equal(fact(facts,'Next scheduled backup'),new Date('2026-12-21T02:00:00Z').toLocaleString());
    const last=fact(facts,'Last scheduled backup');
    assert.ok(last.startsWith(new Date('2026-12-20T02:00:05Z').toLocaleString()+' · Completed · Scheduled backup created: 4 files'),last);
    assert.equal(fact(facts,'Scheduled backups kept now'),'2 · 4.0 MiB');
    const form=node('riScheduleForm').innerHTML;
    for(const text of ['Take a backup every day','Time of day (server time, Europe/Amsterdam)','Daily backups to keep','Weekly backups to keep','The weekly backup is the one taken on','Monthly backups to keep',
      'made once shortly after the start','It waits while a restore, a reset or another backup runs','skipped when the data folder is nearly full','BACKUP_SCHEDULE_'])
      assert.ok(form.includes(text),'The schedule form says: '+text);
    assert.ok(!form.includes('class="notice"'),'No problem notice for valid settings');
    assert.equal(node('riScheduleEnabled').checked,true);assert.equal(node('riScheduleTime').value,'03:00');
    assert.equal(node('riScheduleDaily').value,'7');assert.equal(node('riScheduleWeekly').value,'4');
    assert.equal(node('riScheduleWeekday').value,'sunday');assert.equal(node('riScheduleMonthly').value,'0');
    // The note that only scheduled backups are pruned sits with the list.
    assert.match(node('riInstanceBody').innerHTML,/Only scheduled backups are removed automatically.*Manual backups, automatic backups before an update and backups before a restore are never removed by the schedule/);

    // Every backup names its kind; the chips count them.
    const rows=()=>node('riBackupList').children.map(row=>row.innerHTML);
    assert.equal(rows().length,5);
    for(const [index,label] of [[0,'Scheduled'],[2,'Manual'],[3,'Automatic (before update)'],[4,'Before a restore']])assert.ok(rows()[index].includes(' · '+label+' · '),rows()[index]);
    const chips=()=>node('riBackupKinds').children;
    assert.deepEqual(chips().map(chip=>chip.textContent),['All (5)','Manual (1)','Scheduled (2)','Automatic (before update) (1)','Before a restore (1)']);
    assert.equal(chips()[0].className,'active');assert.equal(chips()[0].attributes['aria-pressed'],'true');
    // Filter: scheduled only, then back to all.
    await chips()[2].onclick();await settle();
    assert.equal(rows().length,2);assert.ok(rows().every(row=>row.includes(' · Scheduled · ')));
    assert.equal(chips()[2].className,'active');assert.equal(chips()[0].className,'');
    assert.match(node('riInstanceStatus').textContent,/^2 of 5 backups · .*scheduled: by the schedule$/);
    await chips()[0].onclick();await settle();
    assert.equal(rows().length,5);

    // Saving: refused in the browser with a plain message before anything is sent.
    const save=node('riScheduleActions').children[0];assert.equal(save.textContent,'Save schedule');
    node('riScheduleDaily').value='0';await save.onclick();await settle();
    assert.ok(!calls.some(call=>call.method==='PUT'),'Nothing is sent for an invalid number');
    assert.match(node('riInstanceStatus').textContent,/^Daily backups to keep: use a whole number from 1 to 365\./);
    node('riScheduleDaily').value='14';node('riScheduleTime').value='25:00';await save.onclick();await settle();
    assert.ok(!calls.some(call=>call.method==='PUT'));assert.match(node('riInstanceStatus').textContent,/^Time of day: use the 24-hour form HH:MM/);
    // Saved through the settings route with the current revision; the form shows the values now in use.
    node('riScheduleTime').value='04:30';node('riScheduleWeekday').value='monday';node('riScheduleMonthly').value='6';node('riScheduleEnabled').checked=true;
    await save.onclick();await settle();
    assert.deepEqual(saved,[{revision:'rev-7',values:{BACKUP_SCHEDULE_ENABLED:true,BACKUP_SCHEDULE_TIME:'04:30',BACKUP_SCHEDULE_KEEP_DAILY:14,BACKUP_SCHEDULE_KEEP_WEEKLY:4,
      BACKUP_SCHEDULE_WEEKDAY:'monday',BACKUP_SCHEDULE_KEEP_MONTHLY:6}}]);
    assert.equal(node('riInstanceStatus').textContent,'Schedule saved. It is in use now; no restart is needed.');
    assert.equal(node('riScheduleTime').value,'04:30');assert.equal(node('riScheduleDaily').value,'14');
    assert.ok(calls.every(call=>call.url.startsWith('/api/v1/')));
  }
  // 2. Off, never run: plain words; no filter chip is missing a kind that has no backup yet.
  {
    const {node}=await harness(()=>({items:[],kinds:['manual','scheduled','automatic','pre-restore'],
      schedule:schedule({enabled:false,next_run_at:null,next_run_state:'off',last:null,last_success_at:null,kept:0,kept_bytes:0}),limits:{manual:10,automatic_kept:3}}));
    assert.equal(fact(node('riScheduleFacts').innerHTML,'Next scheduled backup'),'Off');
    assert.equal(fact(node('riScheduleFacts').innerHTML,'Last scheduled backup'),'None yet');
    assert.equal(node('riScheduleEnabled').checked,false);
    assert.deepEqual(node('riBackupKinds').children.map(chip=>chip.textContent),['All (0)','Manual (0)','Scheduled (0)','Automatic (before update) (0)','Before a restore (0)']);
    assert.equal(node('riBackupList').textContent,'No backups saved yet.');
  }
  // 3. Waiting (a restore is armed), a failed last run and an invalid Compose value are said in words.
  {
    const {node}=await harness(()=>({items:[items[2]],schedule:schedule({next_run_state:'waiting',waiting:'a restore is armed for the next start',
      problem:'The backup time (BACKUP_SCHEDULE_TIME) is not a time of day in the form HH:MM; 03:00 is used.',
      last:{at:'2026-12-20T02:00:05Z',status:'failed',message:'The scheduled backup failed: disk error. The next try is 2026-12-21 03:00 (Europe/Amsterdam).'}}),limits:{manual:10,automatic_kept:3}}));
    assert.equal(fact(node('riScheduleFacts').innerHTML,'Next scheduled backup'),'Waiting: a restore is armed for the next start. It starts when that is over.');
    assert.match(fact(node('riScheduleFacts').innerHTML,'Last scheduled backup'),/ · Failed · The scheduled backup failed: disk error\. The next try is /);
    assert.match(node('riScheduleForm').innerHTML,/A schedule setting is not valid.*03:00 is used/);
    // Without the server's list of kinds the filter still offers all four; a filter with no match says so.
    const chips=node('riBackupKinds').children;
    assert.deepEqual(chips.map(chip=>chip.textContent),['All (1)','Manual (1)','Scheduled (0)','Automatic (before update) (0)','Before a restore (0)']);
    await chips[2].onclick();await settle();
    assert.equal(node('riBackupList').textContent,'No scheduled backups saved.');
  }
  // 4. Due and running states; safe mode (no schedule in the answer) keeps the rest of the tool working.
  {
    const due=await harness(()=>({items:[],schedule:schedule({next_run_state:'due'}),limits:{manual:10,automatic_kept:3}}));
    assert.equal(fact(due.node('riScheduleFacts').innerHTML,'Next scheduled backup'),'Due now; it starts within a few minutes');
    const running=await harness(()=>({items:[],schedule:schedule({next_run_state:'running'}),limits:{manual:10,automatic_kept:3}}));
    assert.equal(fact(running.node('riScheduleFacts').innerHTML,'Next scheduled backup'),'Running now (see Tasks)');
    const safe=await harness(()=>({items:[items[3]],schedule:{available:false},limits:{manual:10,automatic_kept:3}}));
    assert.match(safe.node('riScheduleForm').innerHTML,/Scheduled backups are not available now/);
    assert.equal(safe.node('riBackupList').children.length,1);
    const old=await harness(()=>({items:[items[3]],limits:{manual:10,automatic_kept:3}}));
    assert.match(old.node('riScheduleForm').innerHTML,/Scheduled backups are not available now/);
  }
  console.log('Scheduled backups UI: schedule settings saved through /api/v1/settings, next and last run, kind filter, pruning note, waiting/failed/off/safe-mode states');
})().catch(error=>{console.error(error);process.exitCode=1;});
