// 0.6.1 Settings > Notifications (SET-11): the tab's logic (rows, defaults, quiet hours, what a save sends, history
// and test texts) and the page parts it needs: the tab, its pane, the route, the search entry and the Connections
// group of the three channel types. No browser needed.
const fs=require('fs'),path=require('path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static');
const logic=require(path.join(root,'notifications.js')),connections=require(path.join(root,'connections.js'));
const read=name=>fs.readFileSync(path.join(root,name),'utf8');
const html=read('index.html'),script=read('notifications.js'),app=read('app.js'),nav=read('reimagined.js'),core=read('reimagined-core.js'),state=read('navigation-state.js');

const kinds=[{id:'login-burst',title:'Many failed sign-ins',urgent:true,description:'d'},{id:'task-failed',title:'A task failed',urgent:false,description:'d'},{id:'update-available',title:'A new version is available',urgent:false,description:'d'}];
const channels=[{id:'c1',label:"Owner's Discord",type:'discord'},{id:'c2',label:'Home Assistant',type:'webhook'}];
const data={enabled:true,group_seconds:300,default_quiet_hours:'',time_zone:'Europe/Amsterdam',server_time:'12:00',kinds,channels,
  preferences:{kinds:{'task-failed':['c2','gone']},quiet_hours:''},effective:{'login-burst':['c1','c2'],'task-failed':['c2'],'update-available':[]},quiet_hours_in_force:'',
  status:{waiting:0,grouping:0,dropped:0},history:[]};

// 1. Rows: one per kind in the server's order; urgent kinds are on everywhere by default, the others off until chosen.
assert.deepEqual(logic.rows(data).map(r=>[r.id,r.urgent,r.on,r.saved]),[['login-burst',true,['c1','c2'],false],['task-failed',false,['c2'],true],['update-available',false,[],false]]);
assert.deepEqual(logic.rows({kinds,channels:[],effective:{'login-burst':['c1']}})[0].on,[],'a channel that is not listed is not shown as on');
assert.deepEqual(logic.rows(null),[]);

// 2. Quiet hours: instance default, off, or two different times.
assert.deepEqual(logic.quietState(data),{mode:'default',start:'22:00',end:'07:00'});
assert.deepEqual(logic.quietState({preferences:{quiet_hours:'off'}}).mode,'off');
assert.deepEqual(logic.quietState({preferences:{quiet_hours:'23:30-06:15'}}),{mode:'custom',start:'23:30',end:'06:15'});
assert.deepEqual(logic.quietState({preferences:{quiet_hours:'nonsense'}}).mode,'default');
assert.deepEqual(logic.quietValue('default','22:00','07:00'),{value:''});
assert.deepEqual(logic.quietValue('off','',''),{value:'off'});
assert.deepEqual(logic.quietValue('custom','22:00','07:00'),{value:'22:00-07:00'});
assert(logic.quietValue('custom','22:00','22:00').error&&logic.quietValue('custom','25:00','07:00').error&&logic.quietValue('custom','','07:00').error);
assert(logic.validTime('00:00')&&logic.validTime('23:59')&&!logic.validTime('24:00')&&!logic.validTime('7:00'));

// 3. A save names every kind (an unticked urgent kind stays off) and keeps a ticked channel that is switched off right now.
assert.deepEqual(logic.collect(data,{'login-burst':[],'task-failed':['c1'],'update-available':['c1','c2','made-up']},'22:00-07:00'),
  {kinds:{'login-burst':[],'task-failed':['c1','gone'],'update-available':['c1','c2']},quiet_hours:'22:00-07:00'});

// 4. Plain texts: the summary line, the quiet-hours note, a history row and the test answer.
assert.match(logic.summary(data),/^2 channels\. Equal events within 5 minutes become one message with a count; urgent ones are sent at once\.$/);
assert.match(logic.summary({...data,status:{waiting:3,dropped:2}}),/3 waiting to be sent\. 2 dropped because too many were waiting\.$/);
assert.match(logic.summary({...data,channels:[]}),/^No channel yet\. Add a Discord, webhook or email connection under Connections/);
assert.match(logic.summary({...data,enabled:false}),/switched off \(NOTIFICATIONS_ENABLED/);
assert.match(logic.quietNote(data),/^No quiet hours.*Europe\/Amsterdam; it is 12:00 there now/);
assert.match(logic.quietNote({...data,quiet_hours_in_force:'22:00-07:00'}),/^Quiet from 22:00 to 07:00: other messages wait and arrive together/);
assert.deepEqual(logic.historyRow({at:'2026-12-24T12:00:00Z',status:'retry',title:'A task failed',channel:"Owner's Discord",type:'discord',attempts:2,error:'Discord answered HTTP 500.',test:false}),
  {when:'2026-12-24T12:00:00Z',status:'Failed, will retry',failed:true,title:'A task failed',channel:"Owner's Discord (Discord)",detail:'Discord answered HTTP 500.'});
assert.deepEqual(logic.historyRow({status:'sent',title:'Test notification',channel:'Mail',type:'email',attempts:3,error:'',test:true}),
  {when:'',status:'Sent',failed:false,title:'Test notification (test)',channel:'Mail (Email)',detail:'after 3 attempts'});
assert.equal(logic.typeLabel('__proto__'),'__proto__');assert.equal(logic.statusLabel('constructor'),'constructor');
assert.equal(logic.testSummary({results:[{label:'A',ok:true},{label:'B',ok:false,message:'refused'}]}),'A: sent; B: failed (refused)');
assert.match(logic.testSummary({results:[]}),/no channel/);

// 5. The page: the tab between Connections and Security, its pane with every element the script uses, and the script tag.
const tabs=[...html.matchAll(/data-settings-subtab="([^"]+)"/g)].map(m=>m[1]);
assert.equal(tabs[tabs.indexOf('connections')+1],'notifications');
assert(html.includes('<div class="settingsSubpane" hidden id="settingsNotificationsPane" data-settings-pane="notifications">'),'the pane exists and starts hidden');
for(const id of new Set([...script.matchAll(/\$\('([A-Za-z]+)'\)/g)].map(m=>m[1])))assert(html.includes('id="'+id+'"'),'index.html has #'+id);
assert(/<script src="\/static\/notifications\.js\?v=(?:[a-z][a-z0-9]*-)?[0-9.]+"><\/script>/.test(html),'the script is loaded');
assert(html.indexOf('/static/notifications.js')>html.indexOf('/static/app.js'),'after app.js, which has api() and toast()');

// 6. Navigation: the tab is a known Settings section everywhere that lists them, has its own address and is in the search.
assert(app.includes("'connections','notifications','security'].includes(value)")&&app.includes("['notifications','settingsNotificationsPane']")&&app.includes("loadNotificationsPane(true)"),'app.js shows and loads the pane');
assert(state.includes("'connections','notifications','security']"),'a saved "notifications" tab is restored');
assert(core.includes("'/settings/notifications':{tab:'settings',section:'notifications'}"),'the route');
assert(nav.includes("'/settings/'+section")&&html.includes('data-route="/settings/notifications" data-settings-subtab="notifications"')&&nav.includes("{label:'Notifications',group:'Settings',icon:'settings',route:'/settings/notifications'"),'address and search entry');
assert(/label:'Connections'[^}]*discord webhook email/.test(nav),'the Connections search entry finds the three channel types');

// 7. Connections: the three channel types are one group "Notifications"; a later channel type is placed by its purpose.
for(const type of ['discord','webhook','email'])assert.equal(connections.groupOf({type}),'notifications');
assert.equal(connections.groupOf({type:'push',purpose:'Notifications: push to the installed app.'}),'notifications');
assert.equal(connections.groupLabel('notifications'),'Notifications');

// 8. Everything from the server is escaped before it reaches innerHTML, and no secret field is read or shown.
for(const line of script.split('\n').filter(line=>line.includes('innerHTML')))assert(!/\$\{(?!text\(|head|body|row\.failed|history|channels\.length)[^}]*\}/.test(line.replace(/\$\{text\([^`]*?\)\}/g,'')),'unescaped value in: '+line.trim().slice(0,120));
assert(!/webhook_url|password|signing_secret|header_value/.test(script),'the tab never touches a secret field');
console.log('ui_v061_notifications: ok');
