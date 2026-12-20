// 0.6.0: setup.js in the app only decides when the setup shows: a fresh install goes to the full-page setup (/setup),
// an update that changed the setup asks with a notice ("Go through setup" / "Not now"), "Run setup again" opens the page.
// The old modal wizard is gone; its step logic lives in setup-steps.js (ui_first_boot_setup.js tests it).
const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
const staticDir=__dirname+'/../app/static/';
const tick=()=>new Promise(resolve=>setImmediate(resolve));
function harness(setup,options={}){
  const nodes=new Map(),calls=[],store=new Map(Object.entries(options.session||{})),toasts=[];
  const node=id=>{
    if(!nodes.has(id))nodes.set(id,{id,hidden:id==='setupNotice',disabled:false,textContent:'',children:[],events:{},focused:false,
      addEventListener(name,handler){this.events[name]=handler;},replaceChildren(...items){this.children=items;},contains(){return false;},focus(){this.focused=true;}});
    return nodes.get(id);
  };
  for(const id of ['runSetup','setupNotice','setupNoticeChanges','setupNoticeError','setupNoticeGo','setupNoticeLater','mainContent'])node(id);
  const location={assigned:'',replaced:'',assign(url){this.assigned=url;},replace(url){this.replaced=url;}};
  const context={console,setTimeout:(handler)=>{handler();return 0;},
    document:{activeElement:null,querySelector:selector=>selector.startsWith('#')?nodes.get(selector.slice(1))||null:null,createElement:tag=>({tag,textContent:''})},
    sessionStorage:{getItem:key=>store.has(key)?store.get(key):null,setItem:(key,value)=>store.set(key,String(value)),removeItem:key=>store.delete(key)},
    location,toast:message=>toasts.push(message),switchTab:tab=>{calls.push(['tab',tab]);},
    settingsState:{dirty:false,saving:false},
    AutoSourcarrApi:{createClient:()=>({
      getSetup:async()=>{calls.push(['getSetup']);if(setup instanceof Error)throw setup;return setup;},
      dismissSetupNotice:async body=>{calls.push(['dismiss',body]);if(options.dismissError)throw options.dismissError;return {dismissed:true};}
    })},api:async()=>{throw new Error('setup.js must use the generated client');}};
  context.globalThis=context;vm.createContext(context);
  vm.runInContext(fs.readFileSync(staticDir+'setup-steps.js','utf8'),context);
  vm.runInContext(fs.readFileSync(staticDir+'setup.js','utf8'),context);
  return {context,nodes,calls,store,toasts,location};
}
const changed={fresh:false,ask:true,setup_revision:1,completed_revision:0,changes:[{revision:1,version:'0.6.0',notes:['Setup is now a full page.','New step: choose the app icon.']}]};
const finished={fresh:false,ask:false,setup_revision:1,completed_revision:1,changes:[]};
module.exports={harness,tick};
if(require.main===module)(async()=>{
  // A fresh install goes to the full-page setup and the app does not go on loading behind it.
  let h=harness({fresh:true,ask:false,setup_revision:1,completed_revision:null,changes:changed.changes});
  let boot=h.context.AutoSourcarrSetup.initialize(),settled=false;boot.then(()=>{settled=true;});
  await tick();await tick();
  assert.equal(h.location.replaced,'/setup');assert.equal(settled,false);assert(h.nodes.get('setupNotice').hidden);

  // After an update that changed the setup the app asks; it never opens the setup by itself.
  h=harness(changed);await h.context.AutoSourcarrSetup.initialize();
  const notice=h.nodes.get('setupNotice');
  assert.equal(notice.hidden,false);assert.equal(h.location.replaced,'');assert.equal(h.location.assigned,'');
  assert.deepEqual(h.nodes.get('setupNoticeChanges').children.map(item=>item.textContent),['Setup is now a full page.','New step: choose the app icon.']);
  // "Not now" is saved for this setup revision and hides the notice.
  await h.nodes.get('setupNoticeLater').events.click();
  assert.equal(JSON.stringify(h.calls.find(call=>call[0]==='dismiss')[1]),'{"revision":1}');assert.equal(notice.hidden,true);assert.equal(h.nodes.get('setupNoticeLater').disabled,false);

  // A failed save says what happened, keeps the notice and leaves the button usable.
  h=harness(changed,{dismissError:new Error('The server is busy.')});await h.context.AutoSourcarrSetup.initialize();
  await h.nodes.get('setupNoticeLater').events.click();
  assert.equal(h.nodes.get('setupNotice').hidden,false);assert.match(h.nodes.get('setupNoticeError').textContent,/could not be saved: The server is busy\. Try again/);
  assert.equal(h.nodes.get('setupNoticeLater').disabled,false);
  // "Go through setup" opens the page from its first step: an older progress note is dropped.
  h.store.set('autosourcarr.setup.progress','{"position":4}');
  h.nodes.get('setupNoticeGo').events.click();
  assert.equal(h.location.assigned,'/setup');assert(!h.store.has('autosourcarr.setup.progress'));

  // A finished setup shows nothing, and is remembered so the next load in this tab does not wait for the answer.
  h=harness(finished);const first=h.context.AutoSourcarrSetup.initialize();assert.equal(typeof first?.then,'function');await first;
  assert.equal(h.nodes.get('setupNotice').hidden,true);assert.equal(h.store.get('autosourcarr.setup.complete'),'1');
  h=harness(finished,{session:{'autosourcarr.setup.complete':'1'}});assert.equal(h.context.AutoSourcarrSetup.initialize(),undefined);await tick();
  assert.equal(h.calls.filter(call=>call[0]==='getSetup').length,1);
  // An old answer without the new fields (or a notice with nothing to say) never opens or asks.
  h=harness({completed:true});await h.context.AutoSourcarrSetup.initialize();assert.equal(h.nodes.get('setupNotice').hidden,true);assert.equal(h.location.replaced,'');
  h=harness({fresh:false,ask:true,setup_revision:1,changes:[]});await h.context.AutoSourcarrSetup.initialize();assert.equal(h.nodes.get('setupNotice').hidden,true);

  // A failed read (a guest, a signed-out visitor, a timeout) changes nothing: the app stays usable.
  h=harness(new Error('Your account (guest) cannot use this.'));await h.context.AutoSourcarrSetup.initialize();
  assert.equal(h.nodes.get('setupNotice').hidden,true);assert.equal(h.location.replaced,'');assert(!h.store.has('autosourcarr.setup.complete'));assert.equal(h.toasts.length,0);

  // 0.6.0: an instance that finished the old wizard (revision 0) reads every note of setup-revisions.json, one per line.
  const revisions=JSON.parse(fs.readFileSync(__dirname+'/../../src/AutoSourcarr.Core/Settings/setup-revisions.json','utf8')).revisions;
  h=harness({fresh:false,ask:true,setup_revision:revisions.length,completed_revision:0,changes:revisions});await h.context.AutoSourcarrSetup.initialize();
  assert.equal(h.nodes.get('setupNotice').hidden,false);
  assert.deepEqual(h.nodes.get('setupNoticeChanges').children.map(item=>item.textContent),revisions.flatMap(item=>item.notes));
  assert(h.nodes.get('setupNoticeChanges').children.length>=4);
  await h.nodes.get('setupNoticeLater').events.click();
  assert.equal(JSON.stringify(h.calls.find(call=>call[0]==='dismiss')[1]),JSON.stringify({revision:revisions.length}));
  // After "Not now" the server still lists the changes but no longer asks: the next load shows nothing.
  h=harness({fresh:false,ask:false,setup_revision:revisions.length,completed_revision:0,changes:revisions});await h.context.AutoSourcarrSetup.initialize();
  assert.equal(h.nodes.get('setupNotice').hidden,true);assert.equal(h.calls.filter(call=>call[0]==='dismiss').length,0);
  // A guest or reader gets HTTP 403 for the setup state (it is an admin route): no notice, no redirect, no message.
  h=harness(Object.assign(new Error('This account may not do that.'),{status:403}));await h.context.AutoSourcarrSetup.initialize();
  assert.equal(h.nodes.get('setupNotice').hidden,true);assert.equal(h.location.replaced,'');assert.equal(h.location.assigned,'');assert.equal(h.toasts.length,0);
  assert.equal(h.nodes.get('setupNoticeChanges').children.length,0);

  // "Run setup again" opens the setup page; unsaved settings are kept by asking first.
  h=harness(finished);await h.context.AutoSourcarrSetup.initialize();
  h.context.settingsState.dirty=true;h.nodes.get('runSetup').events.click();
  assert.equal(h.location.assigned,'');assert.equal(h.toasts.length,1);
  h.context.settingsState.dirty=false;h.nodes.get('runSetup').events.click();assert.equal(h.location.assigned,'/setup');
  // Shortcuts from other pages open one step; an unknown step opens the start.
  h=harness(finished);h.context.AutoSourcarrSetup.openReaders();assert.equal(h.location.assigned,'/setup#reader');
  h=harness(finished);h.context.AutoSourcarrSetup.open();assert.equal(h.location.assigned,'/setup');

  // The "Your library" step can ask for the backup import to open after setup, once.
  h=harness(finished,{session:{'autosourcarr.setup.after':'imports'}});await h.context.AutoSourcarrSetup.initialize();
  assert.deepEqual(h.calls.filter(call=>call[0]==='tab'),[['tab','imports']]);assert(!h.store.has('autosourcarr.setup.after'));

  // The page: the old modal is gone, the notice and the button are there, and nothing in the app still names the wizard.
  const index=fs.readFileSync(staticDir+'index.html','utf8'),source=fs.readFileSync(staticDir+'setup.js','utf8');
  assert(!index.includes('setupModal')&&!index.includes('setupShell'));
  for(const id of ['runSetup','setupNotice','setupNoticeChanges','setupNoticeGo','setupNoticeLater','setupNoticeError'])assert(index.includes(`id="${id}"`),id);
  assert(index.includes('Setup changed in this version')&&index.includes('>Go through setup<')&&index.includes('>Not now<'));
  assert(index.indexOf('/static/setup-steps.js')>0&&index.indexOf('/static/setup-steps.js')<index.indexOf('/static/setup.js'),'setup-steps.js loads before setup.js');
  assert(!/innerHTML|localStorage/.test(source),'the notice is built from text and stores nothing lasting');
  for(const file of ['app.js','workbench.js','internal-services.js','source-repairs.js','reimagined.js'])assert(!fs.readFileSync(staticDir+file,'utf8').includes('setupModal'),file);
  assert(!fs.readFileSync(staticDir+'style.css','utf8').includes('#setupModal'));
  console.log('PASS setup in the app: fresh install opens /setup, changed setup asks, Not now is saved, Run setup again');
})().catch(error=>{console.error(error);process.exitCode=1;});
