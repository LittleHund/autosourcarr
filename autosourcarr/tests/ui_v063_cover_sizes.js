// 0.6.3: lists ask for the small copy of a cover, the details view for the large one, and a cover that already
// loaded is not downloaded again when the server says "the cover is ready". Run from the shipped app.js.
const fs=require('fs'),vm=require('vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(process.argv[2]||__dirname+'/../app/static/app.js','utf8');
function extract(start,end){
  const a=source.indexOf(start),b=source.indexOf(end,a);
  assert(a>=0&&b>a,`Production markers missing: ${start} -> ${end}`);
  return source.slice(a,b);
}
function image(src,loaded){return {src,complete:loaded,naturalWidth:loaded?400:0,getAttribute(name){return name==='src'?this.src:null;}};}
let images=[];
const context={console,coverRenderNonce:7,entryCoverRevisions:new Map(),sourceCoverRevisions:new Map(),saveCoverRevisions(){},
  document:{querySelectorAll(){return images;}}};
context.globalThis=context;vm.createContext(context);
vm.runInContext(extract('function coverSizeQuery(','function noteEntryThumbnail(')
  +';Object.assign(globalThis,{entryCoverUrl,sourceCoverUrl,smallCoverUrl,coverSizeOf,refreshEntryCoverImages});',context);
const {entryCoverUrl,sourceCoverUrl,smallCoverUrl,coverSizeOf,refreshEntryCoverImages}=context;

// Lists get the small copy by default; the details view asks for the large one; 'original' adds nothing.
assert.equal(entryCoverUrl(5),'/api/v1/covers/5?v=7&size=thumb');
assert.equal(entryCoverUrl(5,9,'large'),'/api/v1/covers/5?v=9&size=large');
assert.equal(entryCoverUrl(5,9,'original'),'/api/v1/covers/5?v=9');
assert.equal(entryCoverUrl(5,9,'<script>'),'/api/v1/covers/5?v=9');
assert.equal(sourceCoverUrl(70),'/api/v1/source-covers/70?v=7&size=thumb');
// Only a plain cover address from the server is rewritten.
assert.equal(smallCoverUrl('/api/v1/covers/12'),'/api/v1/covers/12?size=thumb');
assert.equal(smallCoverUrl('/api/v1/source-covers/3'),'/api/v1/source-covers/3?size=thumb');
for(const other of ['https://example.org/a.jpg','/api/v1/covers/12?v=1','/api/v1/covers/x','',null,undefined])assert.equal(smallCoverUrl(other),String(other||''));

// "Ready now" leaves a loaded image alone and changes nothing when every image is loaded.
images=[image('/api/v1/covers/5?v=7&size=thumb',true)];
refreshEntryCoverImages(5,null,{onlyMissing:true});
assert.equal(images[0].src,'/api/v1/covers/5?v=7&size=thumb');assert.equal(context.entryCoverRevisions.has(5),false);
// An image with nothing to show is asked again, in the size it had.
images=[image('/api/v1/covers/5?v=7&size=thumb',true),image('/api/v1/covers/5?v=7&size=large',false)];
refreshEntryCoverImages(5,null,{onlyMissing:true});
assert.equal(images[0].src,'/api/v1/covers/5?v=7&size=thumb');
assert.match(images[1].src,/^\/api\/v1\/covers\/5\?v=\d+&live=\d+&size=large$/);
// A cover that really changed reloads every image and keeps each size.
images=[image('/api/v1/covers/5?v=7&size=thumb',true),image('/api/v1/covers/5?v=7',true)];
refreshEntryCoverImages(5);
assert.match(images[0].src,/&live=\d+&size=thumb$/);assert.match(images[1].src,/&live=\d+$/);
assert.equal(coverSizeOf(images[1]),'original');
console.log('ui_v063_cover_sizes: ok');
