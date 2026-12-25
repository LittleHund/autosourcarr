// 0.6.2 navigation: a sidebar group's heading is a page and its list follows the page being shown; every Settings
// section is a sidebar page with its own address; the old addresses still open the right section; Backup & tools holds
// the four actions as cards; Customization starts with an index that leads to the app icon. No browser needed.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static');
const read=name=>fs.readFileSync(path.join(root,name),'utf8');
const html=read('index.html'),script=read('reimagined.js'),app=read('app.js'),workbench=read('workbench.js'),state=read('navigation-state.js');
const core=require(path.join(root,'reimagined-core.js'));
const nav=html.slice(html.indexOf('<nav class="appNav"'),html.indexOf('</nav>'));
const sections=['customization','configuration','services','browser','connections','notifications','security','tools'];

// 1. The Settings group: the heading opens Customization, the other seven sections are listed under it.
const group=nav.slice(nav.indexOf('data-nav-group="settings"'),nav.indexOf('data-nav-group="system"'));
assert(/<button type="button" data-tab="settings" data-route="\/settings" class="riNavGroupToggle" data-nav-parent="settings" data-nav-page="Customization"/.test(group),'Settings itself is the Customization page');
const children=[...group.matchAll(/<button type="button" data-tab="settings" data-route="([^"]+)" data-settings-subtab="([^"]+)" class="riChildNav">.*?<span>([^<]+)<\/span>/g)].map(m=>m.slice(1));
assert.deepEqual(children,[['/settings/configuration','configuration','Application settings'],['/settings/services','services','Services'],['/settings/browser','browser','Source browser'],
  ['/settings/connections','connections','Connections'],['/settings/notifications','notifications','Notifications'],['/settings/security','security','Security'],['/settings/tools','tools','Backup &amp; tools']]);
assert(/data-settings-subtab="connections"[^>]*>.*?id="connectionsNavBadge"/.test(group),'Connections keeps its count');

// 2. Addresses: every section has one; #/settings and the addresses from before 0.6.2 open the right section.
for(const [route,section] of children)assert.deepEqual(core.parseRoute('#'+route),{tab:'settings',section});
for(const old of ['/settings','/settings/appearance','/settings/customization'])assert.deepEqual(core.parseRoute('#'+old),{tab:'settings',section:'customization'},old);
assert.deepEqual(core.parseRoute('#/settings/configuration'),{tab:'settings',section:'configuration'});
assert.deepEqual(core.parseRoute('#/settings/connections'),{tab:'settings',section:'connections'});
assert.deepEqual(core.parseRoute('#/settings/notifications'),{tab:'settings',section:'notifications'},'the address push notifications open');
assert.deepEqual(core.parseRoute('#/settings/security'),{tab:'settings',section:'security'},'the address the two-factor page returns to');
assert.equal(core.parseRoute('#/settings/nowhere'),null);
// Each section's pane is marked, so the address shown follows the pane that is open.
for(const section of sections)assert.equal(html.split(`data-settings-pane="${section}"`).length,2,section+' has one pane');
assert(script.includes("document.querySelector('#settings .settingsSubpane.active')?.dataset.settingsPane||'customization'")&&script.includes("return section==='customization'?'/settings':'/settings/'+section;"));
assert(state.includes("['customization','tools','configuration','browser','services','connections','notifications','security']"),'a reload keeps the Backup & tools section');

// 3. The section switch (app.js) with a small page: one pane shown, the title names the section, unknown names fall
// back to Customization, and the sidebar mark is moved when Settings is the page being shown.
{
  const begin=app.indexOf('const SETTINGS_SECTIONS={'),end=app.indexOf("applyDensity(readLocalUiPreference('density')",begin);
  assert(begin>0&&end>begin);
  const panes=Object.fromEntries(['Customization','Tools','Configuration','Browser','Services','Connections','Notifications','Security'].map(name=>['settings'+name+'Pane',{hidden:true,classList:{on:false,toggle(_,value){this.on=value;}}}]));
  const ids={...panes,settingsHeading:{textContent:''},settingsIntro:{textContent:''}},actions={hidden:false},calls=[];
  let settingsActive=true;
  const context={document:{getElementById:id=>ids[id]||null,querySelectorAll:selector=>selector==='.settingsConfigAction'?[actions]:[],querySelector:selector=>selector==='#settings.active'&&settingsActive?{}:null},
    writeLocalUiPreference:(key,value)=>calls.push(['local',key,value]),queueUiPreferenceSave(){},uiPreferencesState:{loaded:false},ensureSettingsPane:async()=>{calls.push(['ensure']);},toast(){},
    loadSecurityPane:()=>calls.push(['security']),loadConnectionsPane:()=>calls.push(['connections']),loadNotificationsPane:()=>calls.push(['notifications']),
    AutoSourcarrReimagined:{navigated:()=>calls.push(['navigated'])}};
  context.globalThis=context;vm.createContext(context);vm.runInContext(app.slice(begin,end)+';globalThis.run=setSettingsSubtab;globalThis.names=SETTINGS_SECTIONS;',context);
  assert.deepEqual(Object.keys(context.names),sections);
  const shown=()=>Object.entries(panes).filter(([,pane])=>!pane.hidden).map(([id])=>id);
  context.run('tools');
  assert.deepEqual(shown(),['settingsToolsPane']);assert.equal(panes.settingsToolsPane.classList.on,true);assert.equal(ids.settingsHeading.textContent,'Backup & tools');
  assert.equal(actions.hidden,true,'Reload and Save belong to Application settings only');assert(calls.some(call=>call[0]==='navigated'),'the sidebar follows');
  context.run('configuration');assert.deepEqual(shown(),['settingsConfigurationPane']);assert.equal(actions.hidden,false);assert.equal(ids.settingsHeading.textContent,'Application settings');
  context.run('connections');assert.equal(ids.settingsHeading.textContent,'Connections');assert(calls.some(call=>call[0]==='connections'));
  context.run('no such section');assert.deepEqual(shown(),['settingsCustomizationPane']);assert.equal(ids.settingsHeading.textContent,'Customization');assert(ids.settingsIntro.textContent.includes('app icon'));
  calls.length=0;settingsActive=false;context.run('security');assert(!calls.some(call=>call[0]==='navigated'||call[0]==='ensure'),'nothing is synced or loaded while another page is shown');
}

// 4. The open group follows the page (reimagined.js syncNavGroups) with a small sidebar: exactly the group of the
// current entry is open, a single link such as Sources closes all, and aria-expanded says the same.
{
  const begin=script.indexOf('  function syncNavGroups() {'),end=script.indexOf('  function renderBreadcrumb(',begin);
  assert(begin>0&&end>begin);
  const make=name=>{const classes=new Set(),parent={attributes:{'aria-expanded':'false'},getAttribute(key){return this.attributes[key];},setAttribute(key,value){this.attributes[key]=value;}},list={hidden:true};
    return {dataset:{navGroup:name},classList:{contains:value=>classes.has(value),toggle:(value,on)=>on?classes.add(value):classes.delete(value)},parent,list,querySelector:selector=>selector==='[data-nav-parent]'?parent:list};};
  const all=['library','catalogue','activity','settings','system'].map(make);let current=null;
  const sync=vm.runInNewContext('('+script.slice(begin,end).trim()+')',{navGroups:()=>all,navGroupOf:button=>button?.group||'',document:{querySelector:()=>current}});
  const open=()=>all.filter(item=>!item.list.hidden).map(item=>item.dataset.navGroup);
  current={group:'settings'};sync();assert.deepEqual(open(),['settings']);assert.equal(all[3].parent.attributes['aria-expanded'],'true');assert(all[3].classList.contains('open'));
  current={group:'library'};sync();assert.deepEqual(open(),['library']);assert.equal(all[3].parent.attributes['aria-expanded'],'false');assert(!all[3].classList.contains('open'));
  current={group:''};sync();assert.deepEqual(open(),[],'Sources is in no group');
  current=null;sync();assert.deepEqual(open(),[]);
}
// The phone drawer stays open on the first tap of a closed group's heading, so its pages can be chosen.
assert(script.includes("keepSidebar:phone.matches&&button.hasAttribute('data-nav-parent')&&button.getAttribute('aria-expanded')!=='true'")&&script.includes('if(!keepSidebar)closeSidebar();'));
// A heading with counts of its own (Activity = Tasks) is part of its group's sum.
assert(/data-nav-parent="activity"[^>]*>.*?id="taskNavBadge".*?id="taskFailedNavBadge".*?data-nav-group-badge="activity"/.test(nav));
assert(script.includes("group.querySelectorAll('.taskNavBadge:not([data-nav-group-badge])')"));

// 5. Backup & tools: four cards, each a heading, one line and one button; the dialogs' own buttons are unchanged.
const tools=html.slice(html.indexOf('id="settingsToolsPane"'),html.indexOf('id="settingsConfigurationPane"'));
const cards=[...tools.matchAll(/<section class="statusPanel" aria-labelledby="(\w+)"><h3 id="\1">([^<]+)<\/h3><p class="muted">[^<]{20,}<\/p><button ([^>]*)>([^<]+)<\/button><\/section>/g)];
assert.deepEqual(cards.map(card=>card[2]),['Backup &amp; restore','Database sharing','Freshness &amp; performance','Setup']);
assert.deepEqual(cards.map(card=>(/data-instance-tool="([^"]+)"/.exec(card[3])||/id="([^"]+)"/.exec(card[3]))[1]),['backups','sharing','research','runSetup']);
for(const card of cards.slice(0,3))assert(card[3].includes('aria-haspopup="dialog"')&&card[3].includes('type="button"'));
assert.equal(cards[3][4],'Run setup again');assert.equal(html.split('id="runSetup"').length,2);
assert(!/\son[a-z]+="/.test(tools),'no inline event handlers');
const heading=html.slice(html.indexOf('<section class="tab settingsTab" id="settings">'),html.indexOf('id="settingsCustomizationPane"'));
assert(!/runSetup|data-instance-tool|settingsSubtab/.test(heading),'the page header holds no navigation any more');
assert(/<h2 id="settingsHeading">Customization<\/h2>\s*<p class="muted" id="settingsIntro">/.test(heading));
assert(!script.includes("toolbar.prepend(byId('runSetup'))"));
assert(read('setup.js').includes("setSettingsSubtab('configuration')"),'the repair AI shortcut opens Application settings, where its search box is');

// 6. Customization: the index comes first and has one entry per panel, the app icon first; the icon panel is the
// first panel. An entry whose panel is not offered (hidden) is hidden too.
const pane=html.slice(html.indexOf('id="settingsCustomizationPane"'),html.indexOf('id="settingsServicesPane"'));
const index=pane.slice(pane.indexOf('<nav class="settingsSectionIndex"'),pane.indexOf('</nav>'));
assert(pane.indexOf('<nav class="settingsSectionIndex" aria-label="On this page"')<pane.indexOf('data-customization-section='),'the index is above every panel');
const jumps=[...index.matchAll(/<button type="button" data-customization-jump="([^"]+)"( hidden)?>([^<]+)<\/button>/g)].map(m=>[m[1],m[3]]);
assert.deepEqual(jumps,[['icon','App icon'],['theme','Theme'],['install','Install as an app'],['covers','Covers'],['density','Density'],['identity','Identity']]);
assert.deepEqual([...pane.matchAll(/data-customization-section="([^"]+)"/g)].map(m=>m[1]),jumps.map(jump=>jump[0]),'one entry per panel, in the order of the page');
for(const key of ['icon','install'])assert(index.includes(`data-customization-jump="${key}" hidden`)&&new RegExp(`data-customization-section="${key}"[^>]* hidden=""`).test(pane),key+' starts hidden with its panel');
{
  const begin=workbench.indexOf('  const customizationPanel='),end=workbench.indexOf('  applyThumbnailSizes();',begin);
  assert(begin>0&&end>begin);
  const panels={icon:{hidden:true,open:false,scrolled:0,scrollIntoView(){this.scrolled++;},querySelector:()=>({focus(){panels.icon.focused=true;}})},theme:{hidden:false,open:true}};
  const buttons=['icon','theme','gone'].map(key=>({dataset:{customizationJump:key},hidden:false,addEventListener(_,handler){this.click=handler;}}));
  const observed=[];
  vm.runInNewContext(workbench.slice(begin,end),{document:{querySelector:selector=>panels[/"([^"]+)"/.exec(selector)[1]]||null,querySelectorAll:selector=>selector==='[data-customization-jump]'?buttons:Object.values(panels)},
    MutationObserver:class{constructor(callback){this.callback=callback;}observe(target){observed.push([target,this.callback]);}}});
  assert.deepEqual(buttons.map(button=>button.hidden),[true,false,true]);
  buttons[0].click();assert.equal(panels.icon.scrolled,0,'a hidden panel is not jumped to');
  panels.icon.hidden=false;observed.find(([target])=>target===panels.icon)[1]();assert.equal(buttons[0].hidden,false,'the entry appears with its panel');
  buttons[0].click();assert.equal(panels.icon.open,true);assert.equal(panels.icon.scrolled,1);assert.equal(panels.icon.focused,true);
}

// 7. Search: every section, the tools and the app icon are found and point at the right place.
const pagesIndex=script.slice(script.indexOf('const pageIndex=['),script.indexOf('let pageMatches'));
for(const [label,target] of [['Customization',"route:'/settings'"],['App icon',"route:'/settings',open:'appIconPanel'"],['Application settings',"route:'/settings/configuration'"],['Services',"route:'/settings/services'"],
  ['Source browser',"route:'/settings/browser'"],['Connections',"route:'/settings/connections'"],['Notifications',"route:'/settings/notifications'"],['Security',"route:'/settings/security'"],
  ['Backup & tools',"route:'/settings/tools'"],['Run setup again',"route:'/settings/tools',press:'runSetup'"],['Backup & restore',"tool:'backups'"],['Database sharing',"tool:'sharing'"],['Freshness & performance',"tool:'research'"]])
  assert(new RegExp(`\\{label:'${label}',group:'[^']+',icon:'[a-z]+',${target.replace(/[/']/g,m=>m==='/'?'\\/':"'")}`).test(pagesIndex),label+' → '+target);
assert(script.includes("navigate('/settings/configuration',{event}).then(()=>showSetting(page.setting))"),'a single setting still opens Application settings');
console.log('PASS 0.6.2 navigation: group headings are pages, Settings sections and addresses, Backup & tools cards, Customization index, search');
