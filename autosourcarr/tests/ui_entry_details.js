// The shared text rules (plain text from Markdown, distinct titles, tag labels, plurals) and the browser-history
// rules of the details view, run from the shipped app.js.
const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(process.argv[2]||__dirname+'/../app/static/app.js','utf8');
function extract(start,end){
  const a=source.indexOf(start),b=source.indexOf(end,a);
  assert(a>=0&&b>a,`Production markers missing: ${start} -> ${end}`);
  return source.slice(a,b);
}
function fakeHistory(){
  const entries=[null];let index=0;
  return {
    get state(){return entries[index];},get length(){return entries.length;},
    pushState(state){entries.splice(index+1);entries.push(JSON.parse(JSON.stringify(state)));index=entries.length-1;},
    replaceState(state){entries[index]=JSON.parse(JSON.stringify(state));},
    back(){if(index>0)index--;this.backs=(this.backs||0)+1;},forward(){if(index<entries.length-1)index++;},
  };
}
const context={history:fakeHistory(),console};context.globalThis=context;vm.createContext(context);
vm.runInContext(extract('// Shared text rules','// End of shared text rules.')+extract('const ENTRY_DETAIL_KINDS=','function entryDetailTabsHtml(')
  +';Object.assign(globalThis,{plainText,plural,distinctTitles,otherTitles,tagLabel,tagRole,entryHistory,entryCloseIsBack,entryBackButton});',context);
const {plainText,plural,distinctTitles,otherTitles,tagLabel,tagRole,entryHistory,entryCloseIsBack,entryBackButton}=context;
const plain=value=>JSON.parse(JSON.stringify(value));

// Markdown becomes plain text: no marks, no link addresses, no rules.
assert.equal(plainText('**Bold** and *soft* and __under__ and ~~gone~~ `code`'),'Bold and soft and under and gone code');
assert.equal(plainText('See [the site](https://example.invalid/a?b=1) now'),'See the site now');
assert.equal(plainText('One\n\n___\n**Additional Links:**\n- [Official](https://example.invalid)\n* Raw'),'One\n\nAdditional Links:\n• Official\n• Raw');
assert.equal(plainText('# Heading\n> quoted<br>line\n\n\n\nend'),'Heading\nquoted\nline\n\nend');
assert.equal(plainText('snake_case_name stays, 2 * 3 stays'),'snake_case_name stays, 2 * 3 stays');
assert.equal(plainText(null),'');assert.equal(plainText(undefined),'');assert.equal(plainText(12),'12');
// The result is text for esc()/textContent, never markup: tags are not turned into anything and are not trusted.
const hostile=plainText('<img src=x onerror=alert(1)> [x](javascript:alert(1))');
assert(hostile.includes('<img')&&!hostile.includes('javascript:'),'HTML-like text stays literal text for the escaper; link targets are dropped');

// Plurals.
assert.equal(plural(1,'source'),'1 source');assert.equal(plural(2,'source'),'2 sources');assert.equal(plural(0,'source'),'0 sources');
assert.equal(plural(1,'source family','source families'),'1 source family');assert.equal(plural(3,'source family','source families'),'3 source families');
assert.equal(plural(undefined,'match','matches'),'0 matches');

// Each distinct title once, whatever its case or spacing; only "main" and "manual" are labelled.
const rows=[{title:'Alpha',title_type:'matched-alias'},{title:' alpha ',title_type:'description-alias'},{title:'Beta',title_type:'manual'},
  {title:'BETA',title_type:'source'},{title:'Main  Title',title_type:'source'},{title:'',title_type:'source'},{title:'Gamma',title_type:'native'}];
assert.deepEqual(plain(distinctTitles(rows,'Main Title')).map(row=>[row.title,row.label]),[['Main Title','main'],['Beta','manual'],['Alpha',''],['Gamma','']]);
assert.deepEqual(plain(otherTitles(rows,'Main Title')),['Beta','Alpha','Gamma']);
assert.deepEqual(plain(otherTitles(['One','one','Two'],'ONE')),['Two']);
assert.deepEqual(plain(distinctTitles(null,'')),[]);

// Tags: ordinary tags lose their prefix, role tags keep a readable one.
assert.equal(tagLabel({namespace:'tag',name:'Action'}),'Action');assert.equal(tagLabel({namespace:'general',name:'Mystery'}),'Mystery');
assert.equal(tagLabel({namespace:'artist',name:'Mothman'}),'Artist: Mothman');assert.equal(tagRole({namespace:'author',name:'X'}),'author');
assert(!tagLabel({namespace:'tag',name:'Action'}).includes('tag:'));

// History: opening from the list adds one entry; another entry opened from inside the details replaces it.
const trusted={type:'click',isTrusted:true};
assert.equal(entryHistory.current(),null);assert.equal(entryCloseIsBack('browse',7,trusted),false,'Details this history entry does not own close directly');
entryHistory.opened('browse',7);
assert.equal(context.history.length,2);assert.deepEqual(plain(context.history.state.entryDetails),{kind:'browse',id:7,tab:'overview'});
assert(entryHistory.owns('browse',7)&&entryHistory.owns('browse','7')&&!entryHistory.owns('matrix',7)&&!entryHistory.owns('browse',8));
entryHistory.setTab('browse',7,'titles');assert.equal(entryHistory.tab('browse',7),'titles');assert.equal(context.history.length,2,'A tab change does not add history');
entryHistory.setTab('browse',8,'history');assert.equal(entryHistory.tab('browse',7),'titles','Another entry cannot change this one');
entryHistory.opened('browse',8);
assert.equal(context.history.length,2,'Switching entry inside details replaces');assert.deepEqual(plain(context.history.state.entryDetails),{kind:'browse',id:8,tab:'overview'});
// Closing by "Back to results"/Escape is a real history step back; a popstate that arrived here is not answered with another.
assert.equal(entryCloseIsBack('browse',8,{type:'popstate'}),false);assert.equal(context.history.backs||0,0);
assert.equal(entryCloseIsBack('browse',8,trusted),true);assert.equal(context.history.backs,1);assert.equal(entryHistory.current(),null,'Back lands on the list entry');
// Forward returns to the details entry, with its tab.
entryHistory.setTab('browse',8,'sources');context.history.forward();
assert.deepEqual(plain(entryHistory.current()),{kind:'browse',id:8,tab:'overview'});
entryHistory.setTab('browse',8,'sources');context.history.back();context.history.forward();assert.equal(entryHistory.tab('browse',8),'sources');
// A page change (hashchange) already moved the history: nothing more is stepped back.
const backs=context.history.backs;assert.equal(entryCloseIsBack('browse',8,{type:'hashchange',isTrusted:true}),true);assert.equal(context.history.backs,backs);
// Forgetting keeps the other state of the entry and removes only the details.
context.history.replaceState({other:1,entryDetails:{kind:'subbed',id:3,tab:'chapters'}});
entryHistory.forget('browse');assert(entryHistory.owns('subbed',3),'Another view\'s details are left alone');
entryHistory.forget('subbed');assert.deepEqual(plain(context.history.state),{other:1});
// Damaged state is ignored rather than trusted.
for(const bad of [{kind:'evil',id:1,tab:'overview'},{kind:'browse',id:'1'},{kind:'browse',id:-1},{kind:'browse',id:1.5},'text']){
  context.history.replaceState({entryDetails:bad});assert.equal(entryHistory.current(),null);
}
context.history.replaceState({entryDetails:{kind:'matrix',id:4,tab:'<img>'}});assert.equal(entryHistory.tab('matrix',4),'overview','An unknown tab falls back to Overview');
assert(entryBackButton('browse').includes('closeBrowseEntry(event)')&&entryBackButton('subbed').includes("closeInlineEntry('subbed',event)"));
console.log('entry details text and history rules passed');
