// 0.6.0 navigation: sidebar groups, their order and labels, the routes they keep, the Settings tool tabs,
// the count badges and the page list the search box offers. Reads the shipped files; no browser needed.
const fs=require('fs'),path=require('path'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static');
const html=fs.readFileSync(path.join(root,'index.html'),'utf8'),script=fs.readFileSync(path.join(root,'reimagined.js'),'utf8');
const css=fs.readFileSync(path.join(root,'reimagined.css'),'utf8');
const core=require(path.join(root,'reimagined-core.js'));

const nav=html.slice(html.indexOf('<nav class="appNav"'),html.indexOf('</nav>'));
assert(nav.length>0,'the sidebar navigation is present');
const label=button=>(/<span>([^<]*)<\/span>/.exec(button)||[])[1];
const attr=(button,name)=>(new RegExp(name+'="([^"]*)"').exec(button)||[])[1];

// 1. Groups in the approved order, each a button that says whether it is open and which list it controls.
const groups=[...nav.matchAll(/<div class="riNavGroup" data-nav-group="([^"]+)">\s*(<button[^>]*>.*?<\/button>)\s*<div class="riNavGroupItems" id="([^"]+)"[^>]*hidden>([\s\S]*?)<\/div>\s*<\/div>/g)];
assert.deepEqual(groups.map(g=>g[1]),['library','catalogue','activity','system']);
assert.deepEqual(groups.map(g=>label(g[2])),['Library','Catalogue','Activity','System']);
const pages={};
for(const [,key,toggle,listId,items] of groups){
  assert.equal(attr(toggle,'data-nav-toggle'),key);
  assert.equal(attr(toggle,'aria-expanded'),'false',key+': closed until the script opens the right group');
  assert.equal(attr(toggle,'aria-controls'),listId,key+': the heading names the list it opens');
  assert(/<svg class="riIcon"/.test(toggle),key+': the group has an icon');
  assert(toggle.includes(`data-nav-group-badge="${key}" hidden`),key+': the group badge starts hidden');
  pages[key]=[...items.matchAll(/<button[^>]*>.*?<\/button>/g)].map(m=>m[0]);
}
assert.deepEqual(pages.library.map(label),['Manga','Add new','Wanted','Import']);
assert.deepEqual(pages.catalogue.map(label),['Match matrix','Duplicates','Mixed entries','Saved decisions','Identity review']);
assert.deepEqual(pages.activity.map(label),['Tasks','History','Download queue','Source repairs','Needs attention','Requests','Reports']);
assert.deepEqual(pages.system.map(label),['Status','Statistics']);

// 2. Routes and tools are the ones the app had before; only grouping, labels and order changed.
assert.deepEqual(pages.library.map(b=>attr(b,'data-route')),['/series','/add','/wanted','/imports']);
assert.deepEqual(pages.catalogue.map(b=>attr(b,'data-route')||'tool:'+attr(b,'data-instance-tool')),['/matching','/duplicates','/mixed','/decisions','tool:identities']);
assert.deepEqual(pages.activity.map(b=>attr(b,'data-route')||'tool:'+attr(b,'data-instance-tool')),['/activity','tool:history','tool:queue','/activity/repairs','/attention','/requests','/reports']);
assert.deepEqual(pages.system.map(b=>attr(b,'data-route')),['/system','/statistics']);
const routes=[...nav.matchAll(/data-route="([^"]+)"/g)].map(m=>m[1]);
assert.equal(new Set(routes).size,routes.length,'every sidebar address is listed once');
for(const route of routes){const parsed=core.parseRoute('#'+route);assert(parsed,route+' is a known address');assert(nav.includes(`data-tab="${parsed.tab}" data-route="${route}"`),route+' keeps its page');}
// Sources and Settings are single links between Activity and System.
const top=nav.slice(nav.indexOf('data-nav-group="activity"'),nav.indexOf('data-nav-group="system"'));
assert(top.indexOf('data-route="/sources"')>0&&top.indexOf('data-route="/sources"')<top.indexOf('data-route="/settings"'));
assert(!/data-route="\/settings\/|data-instance-tool="(backups|sharing|research)"/.test(nav),'Settings sub-pages are not sidebar entries');

// 3. Settings sub-pages are tabs inside Settings; the three tools open from there.
const settings=html.slice(html.indexOf('<section class="tab settingsTab" id="settings">'),html.indexOf('id="settingsCustomizationPane"'));
assert.deepEqual([...settings.matchAll(/data-settings-subtab="([^"]+)"/g)].map(m=>m[1]),['customization','configuration','services','browser','connections','notifications','security']);
assert.deepEqual([...settings.matchAll(/class="settingsToolTab" data-instance-tool="([^"]+)"/g)].map(m=>m[1]),['backups','sharing','research']);

// 4. Badges: the ids the loaders fill, warning tone where the owner is needed, and no badge text for zero.
for(const id of ['taskNavBadge','taskFailedNavBadge','attentionNavBadge','duplicatesNavBadge','mixedNavBadge','updateNavBadge'])assert(new RegExp(`<span class="taskNavBadge[^"]*" hidden id="${id}"`).test(nav),id+' starts hidden');
for(const id of ['taskFailedNavBadge','attentionNavBadge'])assert(new RegExp(`class="taskNavBadge riNavWarn" hidden id="${id}"`).test(nav),id+' is a warning count');
assert(!/class="taskNavBadge riNavWarn" hidden id="taskNavBadge"/.test(nav),'running tasks are a neutral count');
assert(script.includes("badge.hidden=count<=0"),'a count of zero hides the badge');
assert(fs.readFileSync(path.join(root,'app.js'),'utf8').includes("navCount?.('tasksFailed'"),'failed tasks reach the sidebar');
assert(fs.readFileSync(path.join(root,'mixed-entries.js'),'utf8').includes("navCount?.('mixed'"),'mixed entries reach the sidebar');
assert(!/setInterval|setTimeout\([^)]*navCount/.test(script.slice(script.indexOf('const navBadgeIds'),script.indexOf('function closeSidebar'))),'badges add no polling of their own');

// 5. The search box offers pages and settings: every address in its list exists, every tool has a button.
const index=script.slice(script.indexOf('const pageIndex=['),script.indexOf('let pageMatches'));
const listed=[...index.matchAll(/\{label:'([^']+)',group:'([^']+)',icon:'([^']+)',(route|settings|tool):'([^']+)'/g)];
assert(listed.length>=28,'the page list covers pages and settings tabs');
for(const [,name,,iconName,kind,value] of listed){
  assert(html.includes(`<symbol id="ri-${iconName}"`),name+': icon exists');
  if(kind==='route')assert(core.parseRoute('#'+value),name+': '+value+' is a known address');
  if(kind==='settings')assert(settings.includes(`data-settings-subtab="${value}"`),name+': Settings tab exists');
  if(kind==='tool')assert(html.includes(`data-instance-tool="${value}"`),name+': tool button exists');
}
for(const name of [...pages.library,...pages.catalogue,...pages.activity,...pages.system].map(label))assert(listed.some(row=>row[1]===name),name+' can be found by search');
assert(html.includes('id="riCommandPages"')&&html.indexOf('id="riCommandPages"')<html.indexOf('id="riCommandResults"'),'pages are listed above the manga results');

// 6. Layout contract for the version line: the list scrolls, the foot keeps its own row.
assert(/\.riSidebar\{[^}]*display:flex;flex-direction:column;overflow:hidden\}/.test(css),'the sidebar is a column that does not scroll as a whole');
assert(/html\[data-ui=reimagined\] \.appNav\{[^}]*flex:1 1 auto;min-height:0;[^}]*overflow-y:auto/.test(css),'the navigation list scrolls on its own');
assert(/\.riSidebarFoot\{[^}]*flex:none/.test(css),'the version line is never squeezed or covered');
// New rules of the restyle take their colours from the theme variables only.
const layer=css.slice(css.indexOf('/* ===== 0.6.0 restyle'),css.indexOf('@media(max-width:1199px)')),sidebar=css.slice(css.indexOf('/* 0.6.0 sidebar'),css.indexOf('@media(prefers-reduced-motion:reduce){html[data-ui=reimagined] .appNav'));
assert(layer.length>1000&&sidebar.length>1000);
for(const [name,block] of [['restyle',layer],['sidebar',sidebar]])assert(!/#[0-9a-fA-F]{3,8}\b|rgba?\(/.test(block.replace(/\/\*[\s\S]*?\*\//g,'')),name+': no hard-coded colours');
// 0.6.1 (sweep 24): pages and words that were missing, and single settings from the settings view the server sends.
for(const word of ['icon','anilist','mangabaka','bangumi','libretranslate','reader key','gateway'])assert(index.includes(word),'search words: '+word);
for(const name of ['Reader setup','Run setup again','Needs a match','Monitored','Saved catalog','Evidence & bulk review'])assert(index.includes("label:'"+name+"'"),'search page: '+name);
assert(script.includes("api('/api/v1/settings',quiet)")&&script.includes('settingIndex=settingEntries(view)')&&script.includes('showSetting(page.setting)'),'single settings come from the settings view and open their field');
assert(script.includes("api('/api/v1/connections',quiet)")&&script.includes("page.connections?' '+providerWords:''"),'connection type names come from the server');
console.log('PASS 0.6.0 navigation: groups, routes, Settings tabs, badges, search page list and sidebar layout');
