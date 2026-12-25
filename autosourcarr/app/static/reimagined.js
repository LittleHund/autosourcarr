/* Sonarr v5-style workspace; existing controllers continue to own every mutation. */
(() => {
  'use strict';
  const core=window.AutoSourcarrReimaginedCore;
  const byId=id=>document.getElementById(id);
  const views=new Set(['posters','overview','table']);
  const local=(key,fallback)=>{try{return localStorage.getItem('autosourcarr.reimagined.'+key)||fallback;}catch(_){return fallback;}};
  const remember=(key,value)=>{try{localStorage.setItem('autosourcarr.reimagined.'+key,value);}catch(_){}};
  let libraryView=local('libraryView','posters'), browseView=local('browseView','posters');
  if(!views.has(libraryView))libraryView='posters';
  if(!views.has(browseView))browseView='posters';
  let navigating=false, searchGeneration=0,searchRequest=null,searchTimer=null,librarySignature='';
  let returnFocus=null,sidebarInert=null;
  const metric=value=>value===null||value===undefined?'—':Number(value).toLocaleString();
  const icon=name=>`<svg class="riIcon" aria-hidden="true"><use href="#ri-${name}"/></svg>`;
  const routePaths={subbed:'/series',browse:'/add',matrix:'/matching',duplicates:'/duplicates','mixed-entries':'/mixed','manual-actions':'/decisions',tasks:'/activity',imports:'/imports',sources:'/sources',attention:'/attention',requests:'/requests',reports:'/reports',settings:'/settings',about:'/system',statistics:'/statistics'};

  function activePath(tab) {
    if(tab==='subbed')return ({missing:'/wanted',missing_downloads:'/wanted',source_gaps:'/wanted/sources',verification:'/wanted/verification',unmatched:'/unmatched',monitored:'/series/monitored',catalog:'/catalog'}[workbenchState.libraryScope]||'/series');
    if(tab==='tasks'&&byId('tasksRepairsPanel').classList.contains('active'))return '/activity/repairs';
    // 0.6.0: Settings → Connections has its own address and menu item; without this the address fell back to #/settings.
    if(tab==='settings'&&byId('settingsConnectionsPane')?.classList.contains('active'))return '/settings/connections';
    if(tab==='settings'&&byId('settingsNotificationsPane')?.classList.contains('active'))return '/settings/notifications';
    return routePaths[tab]||'/series';
  }
  function syncNavigation(tab=document.querySelector('main > .tab.active')?.id||'subbed') {
    const path=activePath(tab);
    for(const button of document.querySelectorAll('.appNav [data-route]')) {
      // 0.6.0: Settings tabs have no sidebar entries of their own; every #/settings/... address marks Settings.
      const active=button.dataset.route===path||((path==='/unmatched'||path.startsWith('/wanted/'))&&button.dataset.route==='/wanted')||((path==='/catalog'||path.startsWith('/series/'))&&button.dataset.route==='/series')||(path.startsWith('/settings/')&&button.dataset.route==='/settings');
      button.classList.toggle('active',active);
      if(active)button.setAttribute('aria-current','page');else button.removeAttribute('aria-current');
    }
    syncNavGroups();
    const libraryHeading=byId('riLibraryHeading');
    if(libraryHeading)libraryHeading.firstChild.textContent=['missing','missing_downloads','source_gaps','verification'].includes(workbenchState.libraryScope)?'Wanted ':({unmatched:'Needs a match ',catalog:'Saved catalog ',monitored:'Monitored '}[workbenchState.libraryScope]||'Manga ');
    const subtitle=document.querySelector('#subbed .pageHeading p');
    if(subtitle)subtitle.textContent=['missing','missing_downloads','source_gaps','verification'].includes(workbenchState.libraryScope)?'Checked missing downloads, source gaps and observations needing verification.':workbenchState.libraryScope==='unmatched'?'Subscribed manga waiting for a source match.':'Your library, connected across sources.';
    renderBreadcrumb(tab);
    document.title=(tab==='subbed'?(libraryHeading?.firstChild.textContent||'Manga'):(document.querySelector('#'+tab+' .pageHeading h2')?.textContent||'AutoSourcarr')).trim()+' · AutoSourcarr';
    if(!navigating&&location.hash!=='#'+path)history.replaceState(null,'','#'+path);
  }
  async function navigate(path,{push=true,event=null}={}) {
    const route=core.parseRoute('#'+path);if(!route)return;
    if(searchRequest)searchRequest.abort();
    if(event?.isTrusted){
      if(['subbed','matrix'].includes(route.tab)&&activeInspector[route.tab]!==null)window.closeInlineEntry(route.tab,event);
      if(route.tab==='browse'&&browseInspectorIsOpen())window.closeBrowseEntry(event);
    }
    closeSidebar();
    if(push&&location.hash!=='#'+path)history.pushState(null,'','#'+path);
    navigating=true;
    try {
      if(route.tab==='subbed') {
        workbenchState.libraryScope=route.scope||'all';
        document.querySelectorAll('[data-library-scope]').forEach(button=>{const on=button.dataset.libraryScope===workbenchState.libraryScope;button.classList.toggle('active',on);button.setAttribute('aria-pressed',String(on));});
      }
      if(route.tab==='sources'&&route.section)setSourceSubtab(route.section);
      if(route.tab==='settings'&&route.section)setSettingsSubtab(route.section);
      const operation=route.tab==='tasks'&&route.section?window.openTasksSection(route.section):switchTab(route.tab);
      syncNavigation(route.tab);
      await operation;
    } finally {navigating=false;syncNavigation();}
  }

  // 0.6.0 sidebar groups: one group lists its pages at a time. The group of the page being shown opens by itself;
  // a group opened or closed by hand stays that way across a reload until another group's page is opened.
  const navGroups=()=>[...document.querySelectorAll('.appNav [data-nav-group]')];
  const navGroupOf=button=>button?.closest('[data-nav-group]')?.dataset.navGroup||'';
  const visibleNavButtons=()=>[...document.querySelectorAll('.appNav button')].filter(button=>!button.closest('[hidden]'));
  let openNavGroup='',routeNavGroup=null;
  function setNavGroup(name,{save=true}={}) {
    openNavGroup=navGroups().some(group=>group.dataset.navGroup===name)?name:'';
    for(const group of navGroups()) {
      const on=group.dataset.navGroup===openNavGroup;
      group.classList.toggle('open',on);
      group.querySelector('[data-nav-toggle]').setAttribute('aria-expanded',String(on));
      group.querySelector('.riNavGroupItems').hidden=!on;
    }
    if(save)remember('navGroup',JSON.stringify({open:openNavGroup,route:routeNavGroup||''}));
  }
  function syncNavGroups() {
    const current=navGroupOf(document.querySelector('.appNav [aria-current="page"]'));
    for(const group of navGroups())group.classList.toggle('hasCurrent',group.dataset.navGroup===current);
    if(current===routeNavGroup)return;
    const first=routeNavGroup===null;routeNavGroup=current;
    let saved=null;if(first){try{saved=JSON.parse(local('navGroup','null'));}catch(_){saved=null;}}
    if(saved&&typeof saved.open==='string'&&saved.route===current)setNavGroup(saved.open,{save:false});
    else if(current)setNavGroup(current);
    else setNavGroup(openNavGroup);
  }
  function renderBreadcrumb(tab) {
    const host=byId(tab)?.querySelector('.pageHeading > div');if(!host)return;
    const current=document.querySelector('.appNav [aria-current="page"]');
    const parts=[current?.closest('[data-nav-group]')?.querySelector('[data-nav-toggle] > span')?.textContent,current?.querySelector(':scope > span')?.textContent,
      byId(tab).querySelector(':is(.settingsSubtab,.sourceSubtab).active')?.firstChild?.textContent].map(part=>String(part||'').trim()).filter(Boolean);
    let crumb=host.querySelector(':scope > .riBreadcrumb');
    if(!crumb){crumb=document.createElement('div');crumb.className='riBreadcrumb';host.prepend(crumb);}
    const path=parts.join(' / ');if(crumb.dataset.path===path)return;
    crumb.dataset.path=path;crumb.replaceChildren();
    parts.forEach((part,index)=>{
      if(index){const slash=document.createElement('span');slash.className='riBreadcrumbSlash';slash.setAttribute('aria-hidden','true');slash.textContent='/';crumb.append(slash);}
      const item=document.createElement('span');item.textContent=part;if(index===parts.length-1)item.className='riBreadcrumbCurrent';crumb.append(item);
    });
  }
  // 0.6.0 count badges: a page's badge is filled by the code that already loads its data; the group badge is the sum of
  // its pages. Counts that need the owner (riNavWarn) win over neutral ones such as running tasks. Zero shows nothing.
  // A count can have two places: failed connection tests show on the Settings entry and on the Connections tab.
  const navBadgeIds={duplicates:['duplicatesNavBadge'],mixed:['mixedNavBadge'],tasksFailed:['taskFailedNavBadge'],identities:['identityNavBadge'],requests:['requestsNavBadge'],reports:['reportsNavBadge'],connections:['connectionsNavBadge','connectionsTabBadge']};
  function navCount(name,value) {
    const count=Math.max(0,Math.floor(Number(value)||0)),text=String(count);
    for(const id of navBadgeIds[name]||[]) {
      const badge=byId(id);if(!badge)continue;
      if(badge.textContent!==text)badge.textContent=text;
      if(badge.hidden!==(count<=0))badge.hidden=count<=0;
    }
  }
  function refreshNavGroupBadges() {
    for(const group of navGroups()) {
      const badge=group.querySelector('[data-nav-group-badge]');let neutral=0,warn=0;
      for(const item of group.querySelectorAll('.riNavGroupItems .taskNavBadge')) {
        if(item.hidden)continue;
        const count=Number(item.textContent)||0;if(item.classList.contains('riNavWarn'))warn+=count;else neutral+=count;
      }
      const count=warn||neutral,text=count>0?String(count):'',title=count<=0?'':warn?warn+' need your attention':neutral+' in progress or waiting';
      if(badge.textContent!==text)badge.textContent=text;
      if(badge.hidden!==(count<=0))badge.hidden=count<=0;
      if(badge.classList.contains('riNavWarn')!==(warn>0))badge.classList.toggle('riNavWarn',warn>0);
      if(badge.title!==title)badge.title=title;
    }
  }

  function closeSidebar({restoreFocus=true}={}) {
    byId('riSidebar').inert=matchMedia('(max-width: 767px)').matches;
    if(!document.documentElement.classList.contains('riSidebarOpen'))return;
    document.documentElement.classList.remove('riSidebarOpen');
    byId('riMenuToggle').setAttribute('aria-expanded','false');
    byId('riSidebarScrim').hidden=true;
    if(sidebarInert)for(const [element,value] of sidebarInert)element.inert=value;
    sidebarInert=null;
    if(restoreFocus)byId('riMenuToggle').focus();
  }
  function openSidebar() {
    byId('riSidebar').inert=false;
    document.documentElement.classList.add('riSidebarOpen');
    byId('riMenuToggle').setAttribute('aria-expanded','true');byId('riSidebarScrim').hidden=false;
    sidebarInert=new Map([byId('mainContent'),document.querySelector('.activityStrip')].map(element=>[element,element.inert]));
    for(const element of sidebarInert.keys())element.inert=true;
    // Focus moves into the drawer: the current page when its group is open, otherwise the first entry.
    const entries=visibleNavButtons();(entries.find(button=>button.getAttribute('aria-current')==='page')||entries[0])?.focus();
  }

  function progressHtml(stats) {
    const p=core.chapterProgress(stats);
    const text=`${metric(p.downloaded)} / ${metric(p.total)} chapters`;
    return `<div class="riProgress ${p.complete?'complete':''} ${p.percent===null?'unknown':''}" role="img" aria-label="${esc(text)}"><span style="width:${p.percent??0}%"></span></div><span class="riChapterCount">${esc(text)}</span>`;
  }
  function libraryCard(entry,d,byEntry) {
    const id=Number(entry.id),stats=subscriptionStatsFor(d,id),matches=byEntry.get(id)||[];
    const sourceNames=new Map((d.sources||[]).map(source=>[String(source.source_id),source.name||source.display_name]));
    const names=[...new Set(matches.map(match=>sourceNames.get(String(match.source_id))).filter(Boolean))];
    const status=entry.status_label||'Unknown';
    const statusTone=String(entry.status||status).toLowerCase().includes('ongoing')?'ongoing':String(status).toLowerCase().includes('finish')?'finished':'other';
    const description=String(entry.description||'No synopsis is available yet.');
    const title=entry.preferred_title||'Untitled';
    return `<article class="riPoster" data-entry-id="${id}"><button type="button" class="riPosterButton" data-library-entry="${id}" aria-label="Open ${esc(title)}"><span class="riPosterArtwork"><span class="riPosterFallback" aria-hidden="true">${esc(title)}</span><img src="${entryCoverUrl(id)}" data-entry-cover="${id}" alt="" loading="lazy" decoding="async"><span class="riPosterStatus ${statusTone}">${esc(status)}</span><span class="riPosterOpen">Open manga ${icon('arrow')}</span></span><span class="riPosterInfo"><strong class="riPosterTitle">${esc(title)}</strong><span class="riPosterMeta">${Number(entry.match_count||0)} source${Number(entry.match_count||0)===1?'':'s'}<span> · </span>${entry.manual_preferred_title?'Custom title':'Automatic title'}</span><span class="riPosterDescription">${esc(shortText(description,420))}</span><span class="riPosterSources">${esc(names.slice(0,4).join(' · ')||'No source match yet')}</span><span class="riPosterCoverage">${progressHtml(stats)}</span></span></button><div class="riPosterActions"><button type="button" data-manage-entry="${id}">Manage${entry.monitored?' · monitored':''}</button></div></article>`;
  }
  function renderLibrary(entries,d,byEntry) {
    byId('riLibraryHeadingCount').textContent=' / '+Number(d.total??entries.length).toLocaleString();
    const grid=byId('riLibraryGrid'),table=byId('subbedTable').closest('.tablewrap');
    grid.hidden=libraryView==='table';table.hidden=libraryView!=='table';
    grid.dataset.view=libraryView;
    if(libraryView==='table')return false;
    const filterState=['Search','Source','MinMatches','EntryMatches','TitleState','Status','PublicationStatus'].map(suffix=>byId('subbed'+suffix).value);
    const signature=JSON.stringify([libraryView,workbenchState.libraryScope,filterState,entries,Array.from(byEntry),d.subscription?.stats_by_entry,d.subscription?.ok]);
    if(signature===librarySignature)return true;
    librarySignature=signature;
    const focused=grid.contains(document.activeElement)?document.activeElement?.dataset.libraryEntry:null;
    if(!entries.length) {
      const filtered=workbenchState.libraryScope!=='all'||byId('subbedSearch').value.trim()||byId('subbedSource').value||['MinMatches','EntryMatches'].some(suffix=>byId('subbed'+suffix).value)||['TitleState','Status','PublicationStatus'].some(suffix=>byId('subbed'+suffix).value!=='any');
      const available=d.subscription?.ok===true;
      const title=!available?'Library snapshot unavailable':filtered?'No manga match these filters':'Your library starts here';
      const note=!available?'Check the connection details above and refresh to try again. Your saved decisions stay in place.':filtered?'Try another title, source or publication status. Unknown chapter coverage stays separate from confirmed gaps.':'Use Discover to find a work, then open Library & serving profile to add it. You can also import a reader backup.';
      const action=!available?'<button type="button" data-refresh-library>Refresh library</button>':filtered?'<button type="button" data-clear-library-filters>Clear filters</button>':'<button type="button" data-route="/imports">Import a library</button>';
      grid.innerHTML=`<div class="riEmpty">${icon(filtered?'search':'book')}<h3>${title}</h3><p>${note}</p>${action}</div>`;
    } else grid.innerHTML=entries.map(entry=>libraryCard(entry,d,byEntry)).join('');
    if(focused)grid.querySelector(`[data-library-entry="${Number(focused)}"]`)?.focus({preventScroll:true});
    return true;
  }
  function setView(kind,view) {
    if(!views.has(view))return;
    if(kind==='library'){libraryView=view;remember('libraryView',view);librarySignature='';if(subbedData)renderMatrix('subbed');}
    else{browseView=view;remember('browseView',view);byId('browseGrid').dataset.view=view;}
    for(const button of document.querySelectorAll(`[data-view-kind="${kind}"]`))button.setAttribute('aria-pressed',String(button.dataset.view===view));
    document.querySelector(`[data-view-label="${kind}"]`).textContent=view[0].toUpperCase()+view.slice(1);
    document.querySelectorAll('.riViewMenu').forEach(menu=>menu.open=false);
  }
  function viewMenu(kind) {
    const menu=document.createElement('details');menu.className='riViewMenu toolbarMenu';
    menu.innerHTML=`<summary>${icon('grid')}<span data-view-label="${kind}">Posters</span></summary><div class="menuContent" role="group" aria-label="${kind==='library'?'Library':'Discover'} view">${['posters','overview','table'].map(view=>`<button type="button" data-view-kind="${kind}" data-view="${view}" aria-pressed="${view===(kind==='library'?libraryView:browseView)}">${icon(view==='posters'?'grid':'list')}${view[0].toUpperCase()+view.slice(1)}</button>`).join('')}</div>`;
    return menu;
  }
  function createToolbars() {
    for(const tab of document.querySelectorAll('main > .tab')) {
      const heading=tab.querySelector(':scope > .pageHeading');if(!heading)continue;
      const actions=heading.querySelector(':scope > .statusActions');if(!actions)continue;
      const toolbar=document.createElement('div');toolbar.className='riPageToolbar';toolbar.setAttribute('aria-label',(heading.querySelector('h2')?.textContent||'Page')+' actions');
      // 0.6.0: the page's buttons sit in the page header, to the right of the breadcrumb and title.
      actions.classList.add('riPageActions');toolbar.append(actions);heading.append(toolbar);
      if(tab.id==='settings') {
        toolbar.prepend(byId('runSetup'));
        const intro=heading.querySelector(':scope > p');if(intro){intro.classList.add('riSettingsIntro');heading.after(intro);}
      }
      if(tab.id==='subbed') {
        const add=document.createElement('button');add.type='button';add.dataset.route='/add';add.className='riAddButton';add.innerHTML=icon('plus')+'Discover manga';actions.prepend(add);
        byId('loadSubbed').innerHTML=icon('refresh')+'Refresh & scan';
        const more=document.createElement('details');more.className='toolbarMenu riLibraryMaintenance';more.innerHTML='<summary>Search & repair</summary><div class="menuContent"></div>';
        more.querySelector('.menuContent').append(byId('searchAllSubbed'),byId('repairUnmatchedSubbed'));actions.append(more);
        const controls=document.createElement('div');controls.className='riToolbarRight';controls.append(viewMenu('library'));toolbar.append(controls);
      }
      if(tab.id==='browse') {const controls=document.createElement('div');controls.className='riToolbarRight';controls.append(viewMenu('browse'));toolbar.append(controls);}
    }
    for(const id of ['matrixSearch','subbedSearch']){byId(id).type='search';byId(id).placeholder='Filter manga…';}
    // Move existing filter controls; their values, listeners and safe-state IDs remain intact.
    for(const kind of ['matrix','subbed']) {
      const details=document.querySelector('#'+kind+' details.advancedFilters .menuContent');
      for(const suffix of ['MinMatches','EntryMatches'])details.append(byId(kind+suffix));
    }
    const size=document.querySelector('.browsePageSizeControl');
    size.classList.add('riInlinePageSize');
    byId('browseGrid').dataset.view=browseView;
  }

  function renderStatistics(health) {
    if(!health)return;
    // 0.6.0: the health snapshot the app already polls carries the duplicate groups still waiting for a decision.
    const catalogue=health.stats?.catalog||{};
    navCount('duplicates',catalogue.duplicate_snapshot_ready===false?0:(catalogue.duplicate_groups??catalogue.possible_duplicates));
    // The same snapshot counts the provider links marked "needs review" and the mixed entries still to review, so both
    // badges show from the start; an answer without the fields (older server, failed read) leaves the badges alone.
    if(typeof catalogue.identity_reviews_open==='number')navCount('identities',catalogue.identity_reviews_open);
    if(typeof catalogue.mixed_entries_needs_review==='number')navCount('mixed',catalogue.mixed_entries_needs_review);
    const values=core.summarizeHealth(health),root=byId('riStatisticsMetrics');if(!root)return;
    // 0.6.0: the app's own library counts come first; the main Suwayomi counts are added only when one is configured.
    const suwayomi=!!health.main_suwayomi?.configured||health.library?.ok===true;
    const cards=[['Manga in library',values.ownEntries,'Works in your AutoSourcarr library','book'],['Downloaded chapters',values.ownDownloaded,'Chapters saved by AutoSourcarr','import'],...(suwayomi?[['Main Suwayomi library',values.subscribed,'Current main Suwayomi snapshot','book'],['Main Suwayomi downloads',values.downloaded,'Reported by the main library','import']]:[]),['Catalog entries',values.entries,'Works discovered across sources','grid'],['Enabled sources',values.sources,'Source families available for discovery','source']];
    root.innerHTML=cards.map(([label,value,note,name])=>`<article class="riMetricCard">${icon(name)}<span>${esc(label)}</span><strong>${metric(value)}</strong><p>${esc(value===null?'Unavailable in the current snapshot':note)}</p></article>`).join('');
    byId('riStatisticsStatus').textContent=health.reimagined_preview?'Sample library statistics · local preview data':'Statistics from the current instance snapshot. Unavailable values remain unknown.';
    byId('riCoverageChart').innerHTML=`<div class="riCoverageNumber"><strong>${values.matchedPercent===null?'—':values.matchedPercent+'%'}</strong><span>of catalog entries matched</span></div><div class="riCoverageBar"><span style="width:${values.matchedPercent??0}%"></span></div><div class="riChartLegend"><span><i></i>Matched <strong>${metric(values.matched)}</strong></span><span>Unmatched <strong>${metric(values.unmatched)}</strong></span></div><button type="button" data-route="/matching">Review source coverage ${icon('arrow')}</button>`;
    const statuses=health.stats?.catalog?.publication_statuses||{};
    const total=Object.values(statuses).reduce((sum,n)=>sum+(Number(n)||0),0);
    byId('riPublicationChart').innerHTML=Object.entries(statuses).sort((a,b)=>b[1]-a[1]).map(([label,count])=>`<div class="riPublicationRow"><span>${esc(label)}</span><div><span style="width:${total?Number(count)/total*100:0}%"></span></div><strong>${metric(count)}</strong></div>`).join('')||'<p class="muted">No publication status observations yet.</p>';
    byId('riProvenanceMetrics').innerHTML=[['Visible chapters',values.chapters],['Source candidates',values.candidates],['Served history records',values.history]].map(([label,value])=>`<div><strong>${metric(value)}</strong><span>${esc(label)}</span></div>`).join('');
    if(health.reimagined_preview)byId('riPreviewBadge').hidden=false;
  }

  // 0.6.0: the search box also offers pages and settings tabs by name. A small fixed list is enough: route = an address
  // the app already has, settings = a Settings tab without an address of its own, tool = a window opened from a menu.
  // 0.6.1: open = a folded panel on that page to open and scroll to, press = a button to press there. Lists the server
  // knows are not repeated here: the Connections entry gets its words from the connection types (providerWords) and
  // every single setting comes from the settings view (settingEntries), so a new provider or setting is found at once.
  const pageIndex=[
    {label:'Manga',group:'Library',icon:'book',route:'/series',words:'series subscribed'},
    {label:'Add new',group:'Library',icon:'plus',route:'/add',words:'discover browse find manga'},
    {label:'Monitored',group:'Library',icon:'book',route:'/series/monitored',words:'followed watching'},
    {label:'Saved catalog',group:'Library',icon:'book',route:'/catalog',words:'catalogue all entries saved'},
    {label:'Needs a match',group:'Library',icon:'wanted',route:'/unmatched',words:'unmatched no source waiting'},
    {label:'Wanted',group:'Library',icon:'wanted',route:'/wanted',words:'missing chapters downloads gaps'},
    {label:'Source gaps',group:'Library · Wanted',icon:'wanted',route:'/wanted/sources',words:'wanted missing sources'},
    {label:'Verification needed',group:'Library · Wanted',icon:'wanted',route:'/wanted/verification',words:'wanted observations check'},
    {label:'Import',group:'Library',icon:'import',route:'/imports',words:'backup mihon tachiyomi library import'},
    {label:'Match matrix',group:'Catalogue',icon:'grid',route:'/matching',words:'matches sources coverage'},
    {label:'Duplicates',group:'Catalogue',icon:'copy',route:'/duplicates',words:'merge same work'},
    {label:'Mixed entries',group:'Catalogue',icon:'split',route:'/mixed',words:'split wrong records'},
    {label:'Saved decisions',group:'Catalogue',icon:'check',route:'/decisions',words:'manual matches titles tags rejected'},
    {label:'Identity review',group:'Catalogue',icon:'copy',tool:'identities',words:'provider links ids'},
    {label:'Evidence & bulk review',group:'Catalogue · Duplicates',icon:'copy',tool:'review',words:'duplicates evidence bulk decide'},
    {label:'Tasks',group:'Activity',icon:'activity',route:'/activity',words:'jobs running failed background'},
    {label:'History',group:'Activity',icon:'list',tool:'history',words:'log events'},
    {label:'Download queue',group:'Activity',icon:'import',tool:'queue',words:'downloads chapters'},
    {label:'Source repairs',group:'Activity',icon:'tool',route:'/activity/repairs',words:'repair broken source fix'},
    {label:'Needs attention',group:'Activity',icon:'alert',route:'/attention',words:'captcha cloudflare paused verification'},
    {label:'Requests',group:'Activity',icon:'plus',route:'/requests',words:'guest requests asked titles approve decline reopen waiting overseerr backup import request limit auto-approve guest_requests guest_request_limit guest_request_limit_days guest_request_limits guest_request_auto_approve guest_request_auto_approve_unlimited'},
    {label:'Reports',group:'Activity',icon:'alert',route:'/reports',words:'guest reports marked incorrect wrong chapter entry confirm fix reject source copy split dismiss reply archive guest_reports_per_day'},
    {label:'Sources',group:'Sources',icon:'source',route:'/sources',words:'installed extensions'},
    {label:'Matching rules',group:'Sources',icon:'source',route:'/sources',open:'matchingPoliciesPanel',words:'automatic matching presets profile file export import share thresholds title check'},
    {label:'Source health',group:'Sources',icon:'source',route:'/sources/health',words:'status errors'},
    {label:'Discover sources',group:'Sources',icon:'source',route:'/sources/manage',words:'install extensions updates'},
    {label:'Repositories',group:'Sources',icon:'source',route:'/sources/repositories',words:'extension repository repo'},
    {label:'Repair AI',group:'Sources',icon:'tool',route:'/sources/ai',words:'provider account login'},
    {label:'Customization',group:'Settings',icon:'settings',route:'/settings/appearance',words:'theme colours colors dark light appearance density accent icon app icon logo install app home screen phone tablet pwa add to home screen'},
    {label:'Application settings',group:'Settings',icon:'settings',route:'/settings/configuration',words:'configuration environment variables options'},
    {label:'Services',group:'Settings',icon:'settings',settings:'services',words:'internal services source engine webview repair runner translation provider titles'},
    {label:'Source browser',group:'Settings',icon:'settings',settings:'browser',words:'captcha cloudflare user agent cookies webview'},
    {label:'Connections',group:'Settings',icon:'source',route:'/settings/connections',connections:true,words:'suwayomi kavita solver metadata provider providers anilist mangadex mangaupdates myanimelist kitsu mangabaka bangumi flaresolverr byparr komf libretranslate translation malwarebazaar discord webhook email smtp mail notification channels'},
    {label:'Notifications',group:'Settings',icon:'settings',route:'/settings/notifications',words:'notify alerts discord webhook email mail smtp quiet hours urgent failed task update restore backup sign-in burst test notification history push this device phone lock screen devices'},
    {label:'Security',group:'Settings',icon:'settings',settings:'security',words:'keys admin token accounts users sign-in log password reader key device proxy two-factor 2fa authenticator app code recovery codes lost phone owner transfer hand over ownership guests guest access invite link qr code guest device revoke guest requests request limit auto-approve guest reports per day'},
    {label:'Run setup again',group:'Settings',icon:'settings',route:'/settings',press:'runSetup',words:'setup wizard first start owner address reader icon'},
    {label:'Backup & restore',group:'Settings',icon:'import',tool:'backups',words:'backups export restore scheduled schedule daily weekly monthly retention keep prune automatic nightly recovery codes secrets accounts keys encrypted move new machine server migrate lock unlock regenerate'},
    {label:'Database sharing',group:'Settings',icon:'copy',tool:'sharing',words:'share catalogue export'},
    {label:'Freshness & performance',group:'Settings',icon:'list',tool:'research',words:'refresh speed engine compatibility'},
    {label:'Status',group:'System',icon:'system',route:'/system',words:'system health version about logs diagnostic sign-in gateway proxy'},
    {label:'Reader setup',group:'System · Status',icon:'system',route:'/system',open:'readerSetupPanel',words:'reader qr code link mihon tachiyomi extension phone repository slot'},
    {label:'Statistics',group:'System',icon:'stats',route:'/statistics',words:'numbers counts charts'},
  ];
  let pageMatches=[],providerWords='',settingIndex=[],searchListsAsked=false;
  // Every setting of Settings > Application settings, by label and key, from the same view that page loads (/api/v1/settings).
  const settingEntries=view=>(view?.groups||[]).flatMap(group=>(group.items||[]).filter(item=>item&&item.key).map(item=>({label:item.label||item.key,group:'Setting · '+group.name,icon:'settings',setting:item.key,words:item.key+' '+String(item.key).replace(/_/g,' ')})));
  // Asked when the search box first opens; a guest (no access) or a failed read leaves the fixed list and is asked again next time.
  function loadSearchLists() {
    if(searchListsAsked)return;searchListsAsked=true;
    const quiet={timeoutMs:8000,suppressClientError:true,noMutationRefresh:true};
    Promise.all([
      api('/api/v1/settings',quiet).then(view=>{settingIndex=settingEntries(view);}),
      api('/api/v1/connections',quiet).then(data=>{providerWords=(data?.types||[]).map(type=>String(type.type||'')+' '+String(type.label||'')).join(' ');}),
    ]).then(()=>{if(byId('riSearchDialog')?.open)showPageResults(byId('riCommandQuery')?.value||'');}).catch(()=>{searchListsAsked=false;});
  }
  function showPageResults(query) {
    const words=String(query||'').toLowerCase().split(/\s+/).filter(Boolean),host=byId('riCommandPages');
    pageMatches=!words.length||String(query).trim().startsWith('asc1:')?[]:[...pageIndex,...settingIndex].filter(page=>{const text=(page.label+' '+page.group+' '+page.words+(page.connections?' '+providerWords:'')).toLowerCase();return words.every(word=>text.includes(word));}).slice(0,8);
    host.innerHTML=pageMatches.map((page,index)=>`<div role="listitem"><button type="button" data-search-page="${index}">${icon(page.icon)}<span><strong>${esc(page.label)}</strong><small>${esc(page.group===page.label?'Page':page.group)}</small></span>${icon('arrow')}</button></div>`).join('');
    host.hidden=!pageMatches.length;
  }
  function openSearchPage(button,event) {
    const page=pageMatches[Number(button.dataset.searchPage)];closeSearch();
    if(!page)return;
    if(page.setting)navigate('/settings/configuration',{event}).then(()=>showSetting(page.setting)).catch(error=>toast(error.message));
    else if(page.route)navigate(page.route,{event}).then(()=>{
      const panel=page.open&&byId(page.open);
      if(panel){panel.open=true;panel.scrollIntoView?.({block:'start'});panel.querySelector('summary')?.focus?.({preventScroll:true});}
      if(page.press)byId(page.press)?.click();
    }).catch(error=>toast(error.message));
    else if(page.settings)navigate('/settings',{event}).then(()=>{setSettingsSubtab(page.settings);syncNavigation();}).catch(error=>toast(error.message));
    else if(page.tool)document.querySelector(`.appNav [data-instance-tool="${page.tool}"],.settingsToolTab[data-instance-tool="${page.tool}"],[data-instance-tool="${page.tool}"]`)?.click();
  }
  // Opens Application settings at one setting: the filter is cleared, its group unfolded, the field scrolled to and focused.
  async function showSetting(key) {
    if(typeof loadEnvSettings==='function')await loadEnvSettings().catch(()=>{});
    const filter=byId('settingsSearch');if(filter&&filter.value){filter.value='';if(typeof filterSettings==='function')filterSettings();}
    const field=[...document.querySelectorAll('#settingsGroups [data-env-key]')].find(input=>input.dataset.envKey===key);
    if(!field){toast('This setting is not shown on the Application settings tab.');return;}
    const group=field.closest('details');if(group)group.open=true;
    field.closest('.settingsField')?.scrollIntoView?.({block:'center'});field.focus?.({preventScroll:true});
  }
  const searchButtons=()=>[...byId('riSearchDialog').querySelectorAll('.riCommandResults button')];
  const openSearchResult=(button,event)=>button.dataset.searchPage!==undefined?openSearchPage(button,event):openSearchEntry(button,event);

  function closeSearch() {searchGeneration++;clearTimeout(searchTimer);searchRequest?.abort();byId('riSearchDialog').close();returnFocus?.focus?.({preventScroll:true});}
  function openSearch() {
    closeSidebar({restoreFocus:false});returnFocus=document.activeElement;
    const dialog=byId('riSearchDialog');if(dialog.open)return;
    dialog.showModal();byId('riCommandQuery').value='';byId('riCommandQuery').focus();showPageResults('');loadSearchLists();
    showSearchResults((subbedData?.entries||browseState.items||[]).slice(0,8),'Your loaded titles');
  }
  function showSearchResults(items,status) {
    byId('riCommandResults').innerHTML=items.map(entry=>`<div role="listitem"><button type="button" data-search-entry="${Number(entry.id)}"><img src="${entryCoverUrl(Number(entry.id))}" alt="" loading="lazy"><span><strong>${esc(entry.preferred_title||'Untitled')}</strong><small>${Number(entry.match_count||0)} source matches · ${esc(entry.status_label||'Unknown')}</small></span>${icon('arrow')}</button></div>`).join('');
    byId('riCommandStatus').textContent=status||(items.length?items.length+' matching titles':pageMatches.length?'No saved manga match. Pages and settings with this name are listed above.':'No saved titles match. Try another name or use Add new to search your sources.');
  }
  async function searchCatalog() {
    const generation=++searchGeneration;searchRequest?.abort();
    const query=byId('riCommandQuery').value.trim();
    if(!query){showSearchResults((subbedData?.entries||[]).slice(0,8),'Your loaded titles');return;}
    const controller=new AbortController();searchRequest=controller;byId('riCommandStatus').textContent='Searching saved titles…';
    const portable=query.startsWith('asc1:');
    const url=portable?'/api/v1/portable-identities/resolve':'/api/v1/catalogue/entries?search='+encodeURIComponent(query)+'&limit=12';
    const options=portable?{method:'POST',body:JSON.stringify({reference:query}),noMutationRefresh:true}:{};
    try {const data=await api(url,{...options,signal:controller.signal,timeoutMs:8000,suppressClientError:true});if(generation===searchGeneration&&byId('riSearchDialog').open)showSearchResults(data.items||[],portable?(data.ambiguous?'This reference belongs to multiple saved entries. Review their editions before choosing.':data.items?.length?'Saved entry for this media ID':'This media ID has no saved association on this instance.'):'');}
    catch(error){if(generation===searchGeneration&&!controller.signal.aborted){showSearchResults([]);byId('riCommandStatus').textContent='Search unavailable: '+error.message;}}
    finally{if(searchRequest===controller)searchRequest=null;}
  }
  function openSearchEntry(button,event) {
    const id=Number(button.dataset.searchEntry);closeSearch();
    if(!Number.isSafeInteger(id)||id<=0)return;
    switchTab('browse',{load:false});window.openBrowseEntry(id,event);
  }

  function initialize() {
    createToolbars();applyTheme(readLocalUiPreference('theme')||'blue',readLocalUiPreference('customColor'));
    for(const button of document.querySelectorAll('.appNav [data-route]'))button.onclick=event=>navigate(button.dataset.route,{event}).catch(error=>toast(error.message));
    // The legacy handler gives every nav button a page switch; a group heading only opens or closes its list.
    for(const toggle of document.querySelectorAll('.appNav [data-nav-toggle]'))toggle.onclick=()=>setNavGroup(toggle.getAttribute('aria-expanded')==='true'?'':toggle.dataset.navToggle);
    new MutationObserver(refreshNavGroupBadges).observe(document.querySelector('.appNav'),{subtree:true,childList:true,characterData:true,attributes:true,attributeFilter:['hidden']});
    refreshNavGroupBadges();
    document.addEventListener('click',event=>{
      if(event.target.closest('[data-clear-library-filters]')){
        for(const suffix of ['Search','Source','MinMatches','EntryMatches'])byId('subbed'+suffix).value='';
        for(const suffix of ['TitleState','Status','PublicationStatus'])byId('subbed'+suffix).value='any';
        window.AutoSourcarrLibrary.load({reset:true}).catch(error=>toast(error.message));byId('subbedSearch').focus();return;
      }
      if(event.target.closest('[data-refresh-library]')){loadSubbed().catch(error=>toast(error.message));return;}
      const view=event.target.closest('[data-view-kind]');if(view){setView(view.dataset.viewKind,view.dataset.view);return;}
      const route=event.target.closest('[data-route]');if(route&&!route.closest('.appNav')){navigate(route.dataset.route,{event}).catch(error=>toast(error.message));return;}
      const entry=event.target.closest('[data-library-entry]');if(entry){window.openInlineEntry('subbed',Number(entry.dataset.libraryEntry),event);return;}
      const result=event.target.closest('[data-search-entry]');if(result){openSearchEntry(result,event);return;}
      const pageResult=event.target.closest('[data-search-page]');if(pageResult){openSearchPage(pageResult,event);return;}
      if(event.target.closest('[data-library-scope]')&&activeInspector.subbed!==null)window.closeInlineEntry('subbed',event);
      if(event.target.closest('[data-library-scope],[data-task-section],.settingsSubtab,.sourceSubtab'))queueMicrotask(()=>syncNavigation());
    });
    byId('riMenuToggle').onclick=()=>document.documentElement.classList.contains('riSidebarOpen')?closeSidebar():openSidebar();
    byId('riSidebarScrim').onclick=()=>closeSidebar();
    byId('riThemeToggle').onclick=()=>applyColorMode(document.documentElement.dataset.colorMode==='light'?'dark':'light',true);
    byId('riRefreshStatistics').onclick=()=>health().catch(error=>toast(error.message));
    byId('riSearchOpen').onclick=openSearch;
    byId('riSearchDialog').addEventListener('close',()=>{searchGeneration++;clearTimeout(searchTimer);searchRequest?.abort();});
    byId('riSearchDialog').addEventListener('click',event=>{if(event.target===byId('riSearchDialog')){const box=event.target.getBoundingClientRect();if(event.clientX<box.left||event.clientX>box.right||event.clientY<box.top||event.clientY>box.bottom)closeSearch();}});
    byId('riCommandQuery').addEventListener('input',()=>{
      ++searchGeneration;searchRequest?.abort();clearTimeout(searchTimer);
      // Invalidate actionable results synchronously, before the debounce or fetch.
      byId('riCommandResults').replaceChildren();showPageResults(byId('riCommandQuery').value);
      byId('riCommandStatus').textContent='Searching saved titles…';
      searchTimer=setTimeout(searchCatalog,180);
    });
    // Pages come first in the list, so Enter and the arrow keys run over pages and manga as one list.
    byId('riCommandQuery').addEventListener('keydown',event=>{if(event.key==='ArrowDown'){event.preventDefault();searchButtons()[0]?.focus();}else if(event.key==='Enter'){const first=searchButtons()[0];if(first){event.preventDefault();openSearchResult(first,event);}}});
    byId('riSearchDialog').addEventListener('keydown',event=>{if(!['ArrowDown','ArrowUp'].includes(event.key)||!event.target.closest('.riCommandResults'))return;event.preventDefault();const buttons=searchButtons(),index=buttons.indexOf(document.activeElement);if(event.key==='ArrowUp'&&index<=0)byId('riCommandQuery').focus();else buttons[Math.max(0,Math.min(buttons.length-1,index+(event.key==='ArrowDown'?1:-1)))]?.focus();});
    document.addEventListener('keydown',event=>{
      const typing=event.target.closest('input,textarea,select,[contenteditable="true"]');
      if(event.key==='/'&&!typing&&!event.altKey&&!event.ctrlKey&&!event.metaKey&&!document.querySelector('dialog[open],.modalBackdrop:not([hidden]),#errorPanel:not([hidden])')){event.preventDefault();openSearch();}
      if(document.documentElement.classList.contains('riSidebarOpen')){
        if(event.key==='Escape'){event.preventDefault();closeSidebar();}
        if(event.key==='Tab'){event.preventDefault();const buttons=[byId('riMenuToggle'),...visibleNavButtons()],index=buttons.indexOf(document.activeElement);buttons[(index+(event.shiftKey?-1:1)+buttons.length)%buttons.length].focus();}
      }
      if((event.key==='Enter'||event.key===' ')&&event.target.matches('#browseGrid .browseCard')){event.preventDefault();window.openBrowseEntry(Number(event.target.dataset.entryId),event);}
    });
    const annotateBrowse=()=>byId('browseGrid').querySelectorAll('.browseCard').forEach(card=>{if(card.hasAttribute('tabindex'))return;card.tabIndex=0;card.setAttribute('role','group');card.setAttribute('aria-label',card.querySelector('h3')?.textContent||'Manga');});
    new MutationObserver(annotateBrowse).observe(byId('browseGrid'),{childList:true});
    document.addEventListener('error',event=>{if(event.target.matches?.('.riPosterArtwork img'))event.target.classList.add('riCoverMissing');},true);
    const media=matchMedia('(max-width: 767px)');byId('riSidebar').inert=media.matches;
    media.addEventListener('change',()=>{if(!media.matches)closeSidebar({restoreFocus:false});else if(!document.documentElement.classList.contains('riSidebarOpen'))byId('riSidebar').inert=true;});
    const navigation=window.AutoSourcarrNavigation,originalInitialize=navigation.initialize;
    navigation.initialize=function(){
      let hadSaved=false;try{hadSaved=!!sessionStorage.getItem('autosourcarr.navigation.v1');}catch(_){}
      const restored=originalInitialize(),route=core.parseRoute(location.hash);
      if(route){if(route.scope){workbenchState.libraryScope=route.scope;document.querySelectorAll('[data-library-scope]').forEach(button=>{const on=button.dataset.libraryScope===route.scope;button.classList.toggle('active',on);button.setAttribute('aria-pressed',String(on));});}if(route.tab==='sources'&&route.section)setSourceSubtab(route.section,false);if(route.tab==='settings'&&route.section)setSettingsSubtab(route.section,false);return {...restored,tab:route.tab};}
      return hadSaved?restored:{...restored,tab:'subbed',needsSourceInventory:false};
    };
    window.addEventListener('hashchange',event=>{const path=location.hash.replace(/^#/,'');if(core.parseRoute(location.hash))navigate(path,{push:false,event}).catch(error=>toast(error.message));});
    new MutationObserver(()=>{if(!navigating&&byId('tasks').classList.contains('active'))syncNavigation('tasks');}).observe(byId('tasksRepairsPanel'),{attributes:true,attributeFilter:['class']});
    const firstRoute=core.parseRoute(location.hash);
    if(firstRoute?.tab==='tasks'&&firstRoute.section)document.querySelector(`[data-task-section="${firstRoute.section}"]`)?.click();
    setView('library',libraryView);setView('browse',browseView);
  }
  window.AutoSourcarrReimagined={navigated:syncNavigation,renderLibrary,renderStatistics,navigate,closeNavigation:closeSidebar,navCount};
  initialize();
})();
