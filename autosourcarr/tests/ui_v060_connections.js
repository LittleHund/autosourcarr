// 0.6.0 Connections page: grouping of types, on/off metadata providers, the chooser's Add/Edit offer, the warning
// count for the badges, test answers, the values a save sends, and the page parts the script needs. No browser needed.
const fs=require('fs'),path=require('path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static');
const logic=require(path.join(root,'connections.js'));
const html=fs.readFileSync(path.join(root,'index.html'),'utf8'),script=fs.readFileSync(path.join(root,'connections.js'),'utf8');
const nav=fs.readFileSync(path.join(root,'reimagined.js'),'utf8'),app=fs.readFileSync(path.join(root,'app.js'),'utf8');

const field=(key,kind,required=false)=>({key,label:key.toUpperCase(),kind,required,default:null,help:''});
const type=(name,fields=[],multiple=false,purpose='')=>({type:name,label:name,purpose,multiple,fields});
const types=[type('anilist'),type('mangabaka'),type('komf',[field('url','url',true)]),type('flaresolverr',[field('url','url',true)],true),type('byparr',[field('url','url',true)],true),
  type('suwayomi',[field('url','url',true),field('password','secret')]),type('libretranslate',[field('url','url',true),field('api_key','secret')],true),type('malwarebazaar',[field('auth_key','secret',true)]),
  type('deepl',[field('key','secret',true)],false,'Translates titles.'),type('newthing',[field('url','url')],true,'Does something new.')];
const saved=(id,name,more={})=>({id,type:name,label:id,enabled:true,source:'config',editable:true,type_known:true,values:{},last_test:null,...more});
const data={revision:'r1',types,connections:[saved('ani','anilist',{last_test:{ok:false,at:'2026-12-20T10:00:00Z',message:'down'}}),saved('suwa','suwayomi'),
  saved('solver1','flaresolverr',{last_test:{ok:false,at:'2026-12-20T10:00:00Z',message:'refused'}}),saved('solver2','byparr',{enabled:false,last_test:{ok:false,at:'x',message:'off'}}),
  saved('old','gone',{type_known:false}),saved('fs','flaresolverr',{source:'settings',editable:false,last_test:{ok:true,at:'x',message:'fine'}})]};

// 1. Groups: known types by name, unknown ones by their words, and a fallback.
assert.deepEqual(logic.groups.map(g=>g.label),['Metadata providers','Solvers','Your Suwayomi','Translation','Security checks','Notifications','Other services']);
assert.deepEqual(types.map(logic.groupOf),['metadata','metadata','metadata','solvers','solvers','suwayomi','translation','security','translation','other']);
for(const name of ['anilist','mangadex','mangaupdates','myanimelist','kitsu','mangabaka','bangumi'])assert(logic.isSimple(type(name)),name+' is an on/off provider');
assert(!logic.isSimple(types[2]),'a metadata service with values gets the dialog');
assert(!logic.isSimple(type('newthing')),'an unknown type without fields is not treated as a metadata provider');
assert.equal(logic.groupOf({type:'__proto__'}),'other');
assert.equal(logic.groupLabel('nonsense'),'Other services');

// 2. Providers are on/off cards (saved or not); every other saved connection is a card, unknown types included.
assert.deepEqual(logic.providers(data).map(p=>[p.type.type,p.connection?.id??null,p.enabled]),[['anilist','ani',true],['mangabaka',null,false]]);
assert.deepEqual(logic.cards(data).map(c=>[c.connection.id,c.type?.type??null]),[['suwa','suwayomi'],['solver1','flaresolverr'],['solver2','byparr'],['old',null],['fs','flaresolverr']]);

// 3. The chooser: grouped, without the on/off providers; a single-connection type that exists is "Edit".
const chooser=logic.chooser(data);
assert.deepEqual(chooser.map(g=>g.key),['metadata','solvers','suwayomi','translation','security','other']);
const offer=Object.fromEntries(chooser.flatMap(g=>g.items).map(item=>[item.type.type,[item.action,item.id]]));
assert.deepEqual(offer,{komf:['add',null],flaresolverr:['add',null],byparr:['add',null],suwayomi:['edit','suwa'],libretranslate:['add',null],malwarebazaar:['add',null],deepl:['add',null],newthing:['add',null]});
assert.deepEqual(logic.chooser({types:[types[5]],connections:[saved('env','suwayomi',{source:'settings',editable:false})]})[0].items[0].action,'add','a connection that comes from Settings does not block adding one');
assert.deepEqual(logic.chooser({types:[types[0]],connections:[]}),[],'a group with only on/off providers is left out');

// 4. Badge: enabled connections whose last test failed. Off, passed and never tested do not count.
assert.equal(logic.warningCount(data),2);
assert.equal(logic.warningCount({connections:[]}),0);assert.equal(logic.warningCount(null),0);

// 5. Test answers: verdict with the time taken, the server's message, the other details as rows.
assert.deepEqual(logic.testSummary({ok:true,message:'AniList answered.',details:{latency_ms:182.4,rate_limit_remaining:29}}),{ok:true,verdict:'Passed in 182 ms',message:'AniList answered.',rows:[['rate limit remaining','29']]});
assert.equal(logic.testSummary({ok:false,message:'Connection refused',details:{latency_ms:2500,error_type:'HttpRequestException'}}).verdict,'Failed in 2.5 s');
assert.deepEqual(logic.testSummary({ok:false,message:'No answer',details:null}),{ok:false,verdict:'Failed',message:'No answer',rows:[]});
assert.equal(logic.latencyText({latency_ms:'abc'}),'');

// 6. Values: secrets are never read back. An empty secret keeps the saved one on a change and is left out on add.
const typed=[{key:'url',kind:'url',value:' http://x '},{key:'password',kind:'secret',value:''},{key:'flag',kind:'boolean',value:'false'},{key:'note',kind:'text',value:''}];
assert.deepEqual(logic.collect(typed,false),{url:'http://x',flag:false});
assert.deepEqual(logic.collect(typed,true),{url:'http://x',password:{set:true},flag:false,note:null});
assert.deepEqual(logic.collect([{key:'password',kind:'secret',value:' p w '}],true),{password:' p w '},'a typed secret is sent as typed');
assert.deepEqual(logic.missing(types[7],[{key:'auth_key',kind:'secret',value:''}],null),['AUTH_KEY']);
assert.deepEqual(logic.missing(types[7],[{key:'auth_key',kind:'secret',value:''}],{auth_key:{set:true}}),[],'a saved secret counts as filled');
assert.deepEqual(logic.missing(types[5],[{key:'url',kind:'url',value:'http://s'},{key:'password',kind:'secret',value:''}],null),[]);
assert(!/value="\$\{text\(value[^}]*\}"\/>`;\s*\} else if \(field\.kind === 'boolean'/.test(script)&&/type="password" autocomplete="new-password" maxlength="4096" placeholder="\$\{saved \? 'saved' : ''\}"\/>/.test(script),'a secret input never gets a value');

// 7. The page: route and tab stay, the parts the script fills exist once, dialogs are labelled.
const pane=html.slice(html.indexOf('id="settingsConnectionsPane"'),html.indexOf('id="settingsSecurityPane"'));
assert(pane.length>0&&html.includes('data-settings-subtab="connections"')&&nav.includes("'/settings/'+section")&&html.includes('data-route="/settings/connections" data-settings-subtab="connections"'));
for(const id of ['connectionsState','connectionsRefresh','connectionsList','connectionProvidersPanel','connectionProviders'])assert.equal(pane.split(`id="${id}"`).length,2,id);
for(const id of ['connectionTypeDialog','connectionTypeList','connectionTypeClose','connectionDialog','connectionFormTitle','connectionAddPurpose','connectionAddForm','connectionAddResult','connectionAddTest','connectionAddSave','connectionEditCancel','connectionDelete','connectionDeleteConfirm','connectionDeleteText','connectionDeleteKeep','connectionDeleteYes'])
  assert.equal(html.split(`id="${id}"`).length,2,id+' exists once');
for(const id of [...script.matchAll(/\$\('([A-Za-z]+)'\)/g)].map(m=>m[1]))assert(html.includes(`id="${id}"`)||script.includes(`id="${id}"`),id+' is used by the script and exists');
assert(/<dialog id="connectionTypeDialog"[^>]*aria-labelledby="connectionTypeTitle"/.test(html)&&/<dialog id="connectionDialog"[^>]*aria-labelledby="connectionFormTitle"/.test(html));
assert(/id="connectionDeleteConfirm" role="alert"/.test(html),'deleting asks first, inside the dialog');
assert(/data-testid="connection-card"/.test(script)&&/data-testid="connection-provider"/.test(script)&&/data-testid="connection-add"/.test(script)&&pane.includes('data-testid="connections-grid"'));
// The MangaBaka credit its terms ask for, opened safely.
assert(script.includes('type.type === \'mangabaka\' ? \'<p class="connectionCredit"><a href="https://mangabaka.org" target="_blank" rel="noopener noreferrer">Data from MangaBaka</a></p>\''));
// Text from the server is escaped wherever it is written as HTML (lines that set textContent need no escaping).
for(const line of script.split('\n').filter(line=>!/\.textContent = /.test(line)&&/\$\{(item|type|connection|field|editing|kind|last|queued|group)\b[^}]*\}/.test(line)))
  for(const [,expression] of line.matchAll(/\$\{([^{}]*)\}/g))if(/^(item|type|connection|field|editing|kind|last|queued|group)[.?]/.test(expression)&&!/\?\s*['`]|\|\| *'|import_id|task_id/.test(expression))
    assert.fail('unescaped value in connections.js: ${'+expression+'}');

// 8. Badges: failed tests reach the Connections entry of the sidebar (0.6.2: its Settings group sums it while closed);
// identity reviews and mixed entries are fed at start.
assert(/data-settings-subtab="connections" class="riChildNav">.*?<span>Connections<\/span><span class="taskNavBadge riNavWarn" hidden id="connectionsNavBadge"/.test(html.slice(html.indexOf('data-nav-group="settings"'),html.indexOf('data-nav-group="system"'))),'the Connections entry has the warning count');
assert(html.includes('data-nav-group-badge="settings" hidden')&&!html.includes('connectionsTabBadge'));
assert(/data-instance-tool="identities" class="riChildNav">.*?<span>Identity review<\/span><span class="taskNavBadge riNavWarn" hidden id="identityNavBadge"/.test(html));
assert(nav.includes("connections:['connectionsNavBadge']")&&nav.includes("identities:['identityNavBadge']"));
assert(script.includes("navCount?.('connections', logic.warningCount(state.data))"));
assert(nav.includes("navCount('identities',catalogue.identity_reviews_open)")&&nav.includes("navCount('mixed',catalogue.mixed_entries_needs_review)"),'both counts come from the health snapshot that is already polled');
const boot=app.slice(app.indexOf('async function bootstrapAutoSourcarr'));
assert(/health\(\);\s*(\/\/[^\n]*\n\s*)?if\(typeof loadConnectionsPane==='function'\)loadConnectionsPane\(\);/.test(boot),'the connection list is read once at start');
assert(!/setInterval|setTimeout/.test(script),'no polling');
console.log('PASS 0.6.0 connections: groups, provider cards, chooser, badges, test answers, saved values and page parts');
