// 0.6.1 chapter access state (content_access / unlock_at from the chapter routes): the lock mark with its plain text in
// the chapter lists, and download counts that do not call a locked chapter missing.
'use strict';
const fs=require('node:fs'),path=require('node:path'),vm=require('node:vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=name=>fs.readFileSync(path.join(root,name),'utf8');
const core=require(path.join(root,'reimagined-core.js'));
const {chapterAccess,downloadSummary}=core;

// The helper: readable states have no mark; an absent field (older answer) is open; an unknown state counts as locked.
for(const row of [{},{content_access:'open'},{content_access:'unlocked'},null]){
  assert.deepEqual({...chapterAccess(row)},{locked:false,state:row?.content_access||'open',text:'',html:''});
}
const now=Date.UTC(2026,11,24),format=value=>'D'+value;
const locked=chapterAccess({content_access:'locked'},now,format);
assert.equal(locked.locked,true);assert.equal(locked.text,'Locked at the source');
assert.equal(locked.html,'<span class="tag lockedTag"><span aria-hidden="true">\u{1F512}</span> Locked at the source</span>');
const scheduled=chapterAccess({content_access:'scheduled',unlock_at:now+60000},now,format);
assert.equal(scheduled.state,'scheduled');assert.equal(scheduled.text,'Unlocks D'+(now+60000));
assert.ok(scheduled.html.includes('aria-hidden="true"')&&scheduled.html.includes('Unlocks D'),'the icon is decorative, the text is always there');
// A release time that has passed or is missing: no date is promised.
assert.equal(chapterAccess({content_access:'scheduled',unlock_at:now-1},now,format).text,'Locked at the source');
assert.equal(chapterAccess({content_access:'scheduled'},now,format).text,'Locked at the source');
assert.equal(chapterAccess({content_access:'paywalled'},now,format).state,'locked');
assert.ok(!chapterAccess({content_access:'scheduled',unlock_at:now+1},now,()=>'<b>"x"</b>').html.includes('<b>'),'the date text is escaped');

// Counts: locked chapters are chapters, but never "missing".
assert.equal(downloadSummary({downloaded:3,chapter_count:5,missing_downloads:1,locked_chapters:1}).text,'3 of 5 chapters as CBZ · 1 locked at the source');
assert.equal(downloadSummary({downloaded:5,chapter_count:5,missing_downloads:0}).text,'5 of 5 chapters as CBZ');
assert.equal(downloadSummary({downloaded:1,chapter_count:3,locked_chapters:2},' / ','').text,'1 / 3 · 2 locked at the source');
assert.equal(downloadSummary({downloaded:1,chapter_count:3,missing_downloads:0,locked_chapters:2}).missing,0);

// The entry detail's chapter list (app.js chapterListHtml) and the candidate rows use the mark.
const app=read('app.js');
const start=app.indexOf('function chapterLockHtml'),end=app.indexOf('function entryChapterSections');
assert.ok(start>0&&end>start,'chapter list functions found');
const sandbox={AutoSourcarrReimaginedCore:core,esc:value=>String(value??'').replace(/[&<>"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;'}[c]))};
sandbox.globalThis=sandbox;vm.createContext(sandbox);
vm.runInContext(app.slice(start,end)+';this.chapterListHtml=chapterListHtml;this.chapterLockHtml=chapterLockHtml;',sandbox);
const html=sandbox.chapterListHtml([
  {id:1,display_name:'Chapter 1',serving_source_name:'Alpha',candidate_count:2,content_access:'open'},
  {id:2,display_name:'Chapter 2',serving_source_name:'Alpha',candidate_count:1,content_access:'locked'},
  {id:3,display_name:'Chapter 3',serving_source_name:'Alpha',candidate_count:1,content_access:'scheduled',unlock_at:4102444800000},
  {id:4,display_name:'Chapter 4',serving_source_name:'Alpha',candidate_count:1},
],7,'catalog');
const rows=html.split('</button>').filter(Boolean);
assert.equal(rows.length,4,'locked chapters stay listed');
assert.ok(!rows[0].includes('lockedTag')&&!rows[3].includes('lockedTag'),'readable chapters have no mark');
assert.ok(rows[1].includes('Chapter 2 <span class="tag lockedTag">')&&rows[1].includes('Locked at the source'),rows[1]);
assert.ok(rows[2].includes('Unlocks '),rows[2]);
assert.ok(/\$\{served===c\.id\?[^}]*\}\$\{chapterLockHtml\(c\)\}/.test(app),'each source copy in the chapter detail shows its own lock');

// The other places that count or list chapters.
const manage=read('manage-entry.js'),library=read('library-controller.js'),controls=read('reimagined-controls.js'),index=read('index.html');
assert.ok(manage.includes("AutoSourcarrReimaginedCore.downloadSummary(o).text"),'Manage > overview counts locked chapters apart');
assert.ok(!manage.includes('${o.downloaded} of ${o.chapter_count} chapters as CBZ'),'the old count text is gone');
assert.ok(manage.includes('locked at the source ${r.locked===1?'),'"Queue missing downloads" says what it left out');
assert.ok(library.includes("downloadSummary(o,' / ','').text"),'the library table counts locked chapters apart');
assert.ok(controls.includes('(r.display_name||r.chapter_key)+lockText(r)')&&controls.includes("'not sampled')+lockText(r)"),'the serving-upgrade selects name locked chapters and copies');
assert.ok(index.includes('Chapters locked at the source are listed, but they are not missing downloads.'),'Wanted explains it');
assert.ok(index.indexOf('reimagined-core.js')<index.indexOf('library-controller.js')&&index.indexOf('reimagined-core.js')<index.indexOf('manage-entry.js'),'the helper loads first');
console.log('ui_v061_chapter_access: ok');
