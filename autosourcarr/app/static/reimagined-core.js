/* Presentation calculations. Unknown source/library observations stay unknown. */
(function (root, factory) {
  const core = factory();
  if (typeof module === 'object' && module.exports) module.exports = core;
  else root.AutoSourcarrReimaginedCore = core;
})(typeof globalThis === 'object' ? globalThis : this, function () {
  'use strict';
  const routes = {
    '/series':{tab:'subbed',scope:'all'}, '/series/monitored':{tab:'subbed',scope:'monitored'}, '/catalog':{tab:'subbed',scope:'catalog'}, '/add':{tab:'browse'},
    '/matching':{tab:'matrix'}, '/duplicates':{tab:'duplicates'},
    '/mixed':{tab:'mixed-entries'}, '/decisions':{tab:'manual-actions'},
    '/activity':{tab:'tasks',section:'general'}, '/activity/repairs':{tab:'tasks',section:'repairs'},
    '/imports':{tab:'imports'}, '/wanted':{tab:'subbed',scope:'missing_downloads'},
    '/wanted/sources':{tab:'subbed',scope:'source_gaps'}, '/wanted/verification':{tab:'subbed',scope:'verification'},
    '/unmatched':{tab:'subbed',scope:'unmatched'}, '/attention':{tab:'attention'},
    '/requests':{tab:'requests'}, '/reports':{tab:'reports'},
    '/sources':{tab:'sources'}, '/sources/health':{tab:'sources',section:'health'},
    '/sources/manage':{tab:'sources',section:'manage'}, '/sources/repositories':{tab:'sources',section:'repositories'},
    '/sources/ai':{tab:'sources',section:'maintenance'},
    // 0.6.2: every Settings section has an address. /settings is Customization (the Settings entry of the sidebar);
    // /settings/appearance and /settings/customization are other names for it.
    '/settings':{tab:'settings',section:'customization'}, '/settings/configuration':{tab:'settings',section:'configuration'},
    '/settings/appearance':{tab:'settings',section:'customization'}, '/settings/customization':{tab:'settings',section:'customization'},
    '/settings/services':{tab:'settings',section:'services'}, '/settings/browser':{tab:'settings',section:'browser'},
    '/settings/security':{tab:'settings',section:'security'}, '/settings/tools':{tab:'settings',section:'tools'},
    '/settings/connections':{tab:'settings',section:'connections'},
    '/settings/notifications':{tab:'settings',section:'notifications'},
    '/system':{tab:'about'}, '/statistics':{tab:'statistics'},
  };
  function parseRoute(hash) {
    const path = String(hash || '').replace(/^#/, '');
    return Object.hasOwn(routes, path) ? {...routes[path]} : null;
  }
  function count(value) {
    return value !== null && value !== undefined && value !== '' && Number.isFinite(Number(value)) && Number(value)>=0 ? Number(value) : null;
  }
  function chapterProgress(stats) {
    const downloaded=count(stats?.downloaded_chapter_count), total=count(stats?.chapter_count);
    return {downloaded,total,percent:total>0 && downloaded!==null ? Math.min(100,Math.round(downloaded/total*100)) : null,complete:total>0 && downloaded!==null && downloaded>=total};
  }
  // 0.6.1: the access state extensions report per chapter (content_access: open | unlocked | locked | scheduled;
  // unlock_at: epoch milliseconds of a scheduled chapter). A chapter no source can serve yet is listed with a lock
  // mark and its plain text; it is neither a missing download nor a source failure. An unknown value counts as locked.
  function chapterAccess(row, now=Date.now(), format=value=>new Date(value).toLocaleString()) {
    const state=String(row?.content_access||'open'), locked=state!=='open' && state!=='unlocked', at=Number(row?.unlock_at||0);
    const text=!locked ? '' : state==='scheduled' && at>now ? 'Unlocks '+format(at) : 'Locked at the source';
    const safe=text.replace(/[&<>"']/g, c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
    return {locked, state:locked ? (state==='scheduled' ? 'scheduled' : 'locked') : state, text,
      html:locked ? `<span class="tag lockedTag"><span aria-hidden="true">\u{1F512}</span> ${safe}</span>` : ''};
  }
  // "3 of 5 chapters as CBZ · 1 locked at the source": locked chapters count as chapters, never as missing downloads.
  function downloadSummary(observation, separator=' of ', suffix=' chapters as CBZ') {
    const o=observation||{}, locked=count(o.locked_chapters)||0;
    return {locked, missing:count(o.missing_downloads), text:`${o.downloaded}${separator}${o.chapter_count}${suffix}`+(locked ? ` · ${locked} locked at the source` : '')};
  }
  function summarizeHealth(health) {
    const catalog=health?.stats?.catalog||{}, library=health?.library||{};
    const entries=count(catalog.entries),matched=count(catalog.matched_entries);
    return {entries,matched,matchedPercent:entries>0 && matched!==null ? Math.min(100,Math.round(matched/entries*100)) : null,
      subscribed:library.ok===true?count(library.subbed_entries):null,
      downloaded:library.ok===true?count(library.downloaded_chapters):null,
      ownEntries:count(library.own_entries),ownDownloaded:count(library.own_downloaded_chapters),
      sources:count(health?.stats?.sources?.enabled_families),
      chapters:count(health?.stats?.chapters?.virtual_chapters),
      candidates:count(health?.stats?.chapters?.chapter_candidates),
      history:count(health?.stats?.chapters?.served_history),
      unmatched:count(catalog.unmatched_entries),duplicates:count(catalog.possible_duplicates)};
  }
  function previewController() {
    let generation=0,current=null;
    return {
      invalidate(){generation++;current=null;},
      current(){return current;},
      async preview(operation){
        const own=++generation;current=null;
        const value=await operation();
        if(own!==generation)return null;
        current=value;return value;
      }
    };
  }
  return {parseRoute, chapterProgress, chapterAccess, downloadSummary, summarizeHealth,previewController};
});
