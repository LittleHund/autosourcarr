// 0.6.1 (MAT-7): the matching profile file panel — export download, the value-by-value preview, refusals, the confirm step and "Profile before import".
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');
const tick=()=>new Promise(resolve=>setImmediate(resolve));
const nodes=new Map(),calls=[],downloads=[];
class Node {
 constructor(id=''){this.id=id;this.value='';this.dataset={};this.events={};this.disabled=false;this.textContent='';this.hidden=false;this.options=[];this.html='';this.files=[];}
 addEventListener(name,fn){this.events[name]=fn;}setAttribute(key,value){this[key]=value;}focus(){}scrollIntoView(){}replaceChildren(){this.html='';}
 set innerHTML(value){this.html=value;}get innerHTML(){return this.html;}
 querySelector(){return null;}querySelectorAll(){return [];}
}
for(const id of ['matchingPoliciesPanel','matchingPolicyTarget','matchingPolicyForms','matchingPolicyStatus','matchingPolicyReload','duplicateCandidatesPanel','duplicateHistoryPanel','duplicatePossibleView','duplicateHistoryView','mergeHistoryCount','mergeHistoryPrevious','mergeHistoryNext','mergeHistoryList','mergeHistoryQuery','mergeHistorySearch',
 'matchingProfileFilePanel','matchingProfileExportForm','matchingProfileExportName','matchingProfileExportDescription','matchingProfileExport','matchingProfileExportStatus','matchingProfileFile','matchingProfileImportStatus','matchingProfilePreview','matchingProfileApply','matchingProfileBefore'])nodes.set(id,new Node(id));
nodes.get('matchingProfileApply').hidden=true;nodes.get('matchingProfileBefore').hidden=true;
const statement='Importing a profile file only changes the rules used for matching from now on. Existing matches, manual decisions, rejected matches and separate entries stay exactly as they are.';
const good={name:'Careful <rules>',description:'For friends',app_version:'0.6.1',exported_at:'2026-12-24T10:00:00Z',profile_format:3,file_sha256:'a'.repeat(64),refused:false,refusals:[],notes:['This file uses the older profile format 2 (AutoSourcarr 0.5.0). It was read and upgraded to format 3 in memory; the file itself is unchanged.'],
 profiles:[{label:'Titles only',direction_label:'',action:'change',note:'',values:[{value:'Kind',current:'Checks only',file:'Checks only',changed:false},{value:'Title check',current:'At least 97%',file:'At least 99%',changed:true}]},
  {label:'New <one>',direction_label:'',action:'add',note:'',values:[{value:'Title check',current:null,file:'At least 98%',changed:true}]}],
 rules:[{label:'Source A (en) · 1001',direction_label:'different sources',action:'add',note:'',values:[{value:'Automatic matching',current:'Inherited (no own rule)',file:'On',changed:true}]}],
 skipped:[{scope:'source',label:'Source Z (en) · 7777',direction:'external',direction_label:'different sources',reason:'This instance does not have this source. Install or sync it first, then import the file again.'}],
 counts:{profiles_added:1,profiles_changed:1,profiles_deleted:0,rules_added:1,rules_changed:0,rules_removed:0,unchanged:0,skipped:1},changes:3,can_apply:true,preview_token:'b'.repeat(64),statement};
const refused={...good,refused:true,refusals:['Profile “Loose”: the title check is 93%, below the 94% minimum. Automatic matching never goes below 94% title similarity.'],profiles:[],rules:[],skipped:[],can_apply:false,preview_token:null};
let nextPreview=good,applyError=null,pendingPreview=null;
const context={console,Number,String,Date,JSON,Promise,Blob,encodeURIComponent,document:{getElementById:id=>nodes.get(id)},esc:value=>String(value??'').replaceAll('&','&amp;').replaceAll('<','&lt;').replaceAll('>','&gt;').replaceAll('"','&quot;'),
 downloadBlob:(blob,name)=>downloads.push([blob,name]),
 api:async(path,options)=>{
  calls.push([path,options]);
  if(path==='/api/v1/matching-policies')return {revision:'r',groups:[],sources:[],rules:[],presets:[],preset_revision:'p'};
  if(path==='/api/v1/matching-profile-file/export')return {file_name:'AutoSourcarr-matching-profile-2026-12-24.json',profiles:2,rules:1,not_exported:[{label:'Local · -1',direction:'internal',reason:'This source has no portable id (a local source), so its rule only makes sense on this instance.'}],file:{format:'autosourcarr-match-profile',profile_format:3,profiles:[],rules:[]}};
  if(path==='/api/v1/matching-profile-file/preview'){if(pendingPreview)return pendingPreview;if(nextPreview instanceof Error)throw nextPreview;return structuredClone(nextPreview);}
  if(path.startsWith('/api/v1/matching-profile-file/apply?')){if(applyError)throw applyError;return {applied:true,name:good.name,statement,before_file:{format:'autosourcarr-match-profile',name:'Profile before import'},before_file_name:'AutoSourcarr-profile-before-import-20261224-100000.json'};}
  throw new Error('unexpected '+path);
 }};context.window=context;vm.createContext(context);vm.runInContext(fs.readFileSync(__dirname+'/../app/static/matching-review.js','utf8'),context);
const el=id=>nodes.get(id),choose=async file=>{el('matchingProfileFile').files=file?[file]:[];el('matchingProfileFile').events.change();await tick();};
(async()=>{
 assert.equal(calls.length,0,'Nothing is requested before the admin acts');
 // Export: the name and description go to the server; the answer is downloaded as readable JSON.
 el('matchingProfileExportName').value='Careful rules';el('matchingProfileExportDescription').value='For friends';
 el('matchingProfileExportForm').events.submit({preventDefault(){}});await tick();
 assert.deepEqual(JSON.parse(calls.at(-1)[1].body),{name:'Careful rules',description:'For friends'});
 assert.equal(downloads.length,1);assert.equal(downloads[0][1],'AutoSourcarr-matching-profile-2026-12-24.json');
 const text=await downloads[0][0].text();assert(text.includes('\n  "profile_format": 3'),'the file is indented, human-readable JSON');
 assert(el('matchingProfileExportStatus').textContent.includes('2 saved preset(s) and 1 rule(s)'));assert(el('matchingProfileExportStatus').textContent.includes('no portable id'),'rules left out of the file are named');

 // A file over 256 KiB is refused in the browser, without an upload.
 const before=calls.length;await choose({name:'big.json',size:256*1024+1});
 assert.equal(calls.length,before);assert(el('matchingProfileImportStatus').textContent.includes('larger than 256 KiB'));assert(el('matchingProfileApply').hidden);

 // Preview: the file itself is the request body; each value shows now and in the file; changed rows are marked; nothing is applied.
 const file={name:'shared rules.json',size:900};await choose(file);
 assert.equal(calls.at(-1)[0],'/api/v1/matching-profile-file/preview');assert.equal(calls.at(-1)[1].body,file);assert.equal(calls.at(-1)[1].method,'POST');
 const html=el('matchingProfilePreview').innerHTML;
 assert(html.includes('Careful &lt;rules&gt;')&&!html.includes('<rules>'),'file text is escaped');assert(html.includes('New &lt;one&gt;'));
 assert(html.includes('<tr class="changed"><td>Title check</td><td>At least 97%</td><td>At least 99%</td></tr>'),'a changed value shows current and file side by side');
 assert(html.includes('<tr><td>Kind</td><td>Checks only</td><td>Checks only</td></tr>'),'an unchanged value is not marked');
 assert(html.includes('Not here yet'),'a new preset has no current value');assert(html.includes('Source A (en) · 1001 · different sources'));
 assert(html.includes('Skipped, because this instance does not have them:')&&html.includes('Source Z (en) · 7777 (different sources): This instance does not have this source.'));
 assert(html.includes('1 new preset(s) · 1 changed preset(s) · 1 new rule(s) · 1 skipped'));assert(html.includes('older profile format 2'),'an upgraded file says so');
 assert(html.includes('Existing matches, manual decisions, rejected matches and separate entries stay exactly as they are.'));
 assert(!el('matchingProfileApply').hidden);assert(el('matchingProfileImportStatus').textContent.includes('Nothing has been changed yet'));
 assert(!calls.some(([path])=>path.includes('/apply')),'previewing never applies');

 // A refused file lists every reason and cannot be confirmed.
 nextPreview=refused;await choose({name:'loose.json',size:500});
 assert(el('matchingProfilePreview').innerHTML.includes('This file is refused. Nothing in it can be imported:'));assert(el('matchingProfilePreview').innerHTML.includes('below the 94% minimum'));
 assert(el('matchingProfileApply').hidden);assert(el('matchingProfileImportStatus').textContent.includes('refused'));
 el('matchingProfileApply').events.click();await tick();assert(!calls.some(([path])=>path.includes('/apply')),'a refused file cannot be applied');

 // A newer file: the server's text is shown as it is.
 nextPreview=new Error('Version mismatch: version 0.9.1 required');await choose({name:'newer.json',size:500});
 assert.equal(el('matchingProfileImportStatus').textContent,'Version mismatch: version 0.9.1 required Nothing was changed.');assert.equal(el('matchingProfilePreview').innerHTML,'');assert(el('matchingProfileApply').hidden);

 // A slow preview of an earlier file cannot replace the preview of the file chosen after it.
 let finish;pendingPreview=new Promise(resolve=>finish=resolve);el('matchingProfileFile').files=[{name:'slow.json',size:10}];el('matchingProfileFile').events.change();await tick();
 pendingPreview=null;nextPreview=good;await choose(file);finish(structuredClone(refused));await tick();
 assert(!el('matchingProfileApply').hidden,'the newer preview stays');assert(el('matchingProfilePreview').innerHTML.includes('Titles only'));

 // The rules changed after the preview: the server asks for a new preview and the old one is cleared.
 applyError=new Error('The file or the matching rules changed since the preview. Preview the file again; nothing was changed.');
 el('matchingProfileApply').events.click();await tick();
 assert(el('matchingProfileImportStatus').textContent.includes('Preview the file again'));assert(el('matchingProfileApply').hidden);assert(el('matchingProfileBefore').hidden);

 // Confirm: the same file with the preview token; then the profile before the import can be downloaded.
 applyError=null;await choose(file);const policyReads=calls.filter(([path])=>path==='/api/v1/matching-policies').length;
 el('matchingProfileApply').events.click();await tick();await tick();
 const apply=calls.find(([path])=>path.startsWith('/api/v1/matching-profile-file/apply?'));
 assert.equal(apply[0],'/api/v1/matching-profile-file/apply?preview_token='+'b'.repeat(64)+'&file_name=shared%20rules.json');assert.equal(apply[1].body,file);
 assert(el('matchingProfileImportStatus').textContent.includes('only changes the rules used for matching from now on'));assert(el('matchingProfileImportStatus').textContent.includes('Profile before import'));
 assert(el('matchingProfileApply').hidden);assert(!el('matchingProfileBefore').hidden);
 assert.equal(calls.filter(([path])=>path==='/api/v1/matching-policies').length,policyReads+1,'the rule editor reloads after an import');
 el('matchingProfileBefore').events.click();assert.equal(downloads.at(-1)[1],'AutoSourcarr-profile-before-import-20261224-100000.json');
 assert((await downloads.at(-1)[0].text()).includes('"name": "Profile before import"'));
 console.log('Matching profile file UI: export download, size limit, value-by-value preview, escaped file text, skipped list, refusals, version mismatch, stale-preview guards, token-bound confirm and profile-before-import download passed');
})().catch(e=>{console.error(e);process.exitCode=1;});
