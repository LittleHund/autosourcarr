// 0.6.1 app icon picker (app-icon.js): Settings -> Customization shows the icon sets as pictures (radio buttons),
// a choice is saved at once and the open page's icon addresses are swapped; APP_ICON is no text box any more.
const fs=require('node:fs'),path=require('node:path'),vm=require('node:vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=name=>fs.readFileSync(path.join(root,name),'utf8');
const html=read('index.html'),app=read('app.js');

// A small stand-in for the page: only what app-icon.js uses.
class Node{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.attributes={};this.children=[];this.listeners={};this.hidden=false;this.checked=false;this._text='';}
  setAttribute(name,value){this.attributes[name]=String(value);if(name==='id')this.id=String(value);if(name==='value')this.value=String(value);}
  getAttribute(name){return this.attributes[name]??null;}
  append(...nodes){this.children.push(...nodes);}
  replaceChildren(...nodes){this.children=[...nodes];}
  addEventListener(type,handler){this.listeners[type]=handler;}
  set textContent(value){this._text=String(value);this.children=[];}
  get textContent(){return this._text+this.children.map(child=>typeof child==='string'?child:child.textContent).join('');}
  walk(found=[]){for(const child of this.children)if(typeof child!=='string'){found.push(child);child.walk(found);}return found;}
}
function page(){
  const body=new Node('body'),ids={};
  for(const id of ['appIconPanel','appIconPicker','appIconNote','appIconStatus']){const node=new Node('div');node.setAttribute('id',id);ids[id]=node;body.append(node);}
  ids.appIconPanel.hidden=true;
  const head=[['link',{rel:'icon',href:'/app-icon/favicon.ico?v=classic'}],['link',{rel:'icon',href:'/app-icon/app-icon-32.png?v=classic'}],['link',{rel:'apple-touch-icon',href:'/app-icon/app-icon-192.png'}],['img',{class:'riAppIcon',src:'/app-icon/app-icon-64.png?v=classic'}]]
    .map(([tag,attributes])=>{const node=new Node(tag);for(const [name,value] of Object.entries(attributes))node.setAttribute(name,value);return node;});
  const document={createElement:tag=>new Node(tag),getElementById:id=>ids[id]||body.walk().find(node=>node.id===id)||null,
    querySelectorAll:selector=>selector.startsWith('link')?head:body.walk().filter(node=>node.tagName==='INPUT'&&node.attributes.name==='appIconSet')};
  return {document,ids,head,radios:()=>document.querySelectorAll('input[name=appIconSet]')};
}
function world({value='classic',overridden=false,admin=true,failSave=false}={}){
  const p=page(),sent=[],toasts=[],server={value,overridden,revision:1};
  const context={document:p.document,console,toast:text=>toasts.push(text),appIconSaved:result=>sent.push(['hook',result.revision]),
    apiV1:()=>({
      getSettings:async()=>{if(!admin)throw new Error('Forbidden');return {revision:'config-'+server.revision,groups:[{name:'Runtime',items:[{key:'APP_ICON',value:server.value,overridden_by_environment:server.overridden,saved_in_app:!server.overridden}]}]};},
      saveSettings:async body=>{sent.push(['PUT',body]);if(failSave)throw new Error('config.json changed');assert.equal(body.revision,'config-'+server.revision);server.value=body.values.APP_ICON;server.overridden=false;server.revision++;return {revision:'config-'+server.revision};}})};
  context.globalThis=context;vm.createContext(context);
  vm.runInContext(read('setup-steps.js'),context,{filename:'setup-steps.js'});
  vm.runInContext(read('app-icon.js'),context,{filename:'app-icon.js'});
  return {...p,context,icon:context.AutoSourcarrAppIcon,sent,toasts,server};
}

(async()=>{
  // The names, the pictures and the address form.
  const w=world({value:'gear10'}),A=w.icon;
  assert.deepEqual(JSON.parse(JSON.stringify(A.sets())),[['classic','Classic'],['gold','Gold gear'],['gear10','Blue gear']]);
  assert.equal(A.preview('classic'),'/static/icons/app-icon-64.png');assert.equal(A.preview('gold'),'/static/icons/gold/app-icon-64.png');assert.equal(A.preview('../x'),'/static/icons/app-icon-64.png');
  for(const [set] of A.sets())assert(fs.existsSync(path.join(root,A.preview(set).replace('/static/',''))),'picture of '+set);
  assert.equal(A.address('/app-icon/favicon.ico?v=classic','gold'),'/app-icon/favicon.ico?v=gold');
  assert.equal(A.address('/app-icon/app-icon-192.png','nope'),'/app-icon/app-icon-192.png?v=classic');

  // Hidden until the settings are read; then one radio button per set, the current one checked, each named by its text.
  assert.equal(w.ids.appIconPanel.hidden,true);
  await A.load();
  assert.equal(w.ids.appIconPanel.hidden,false);
  const choices=w.ids.appIconPicker.children;
  assert.deepEqual(choices.map(choice=>[choice.tagName,choice.attributes.for,choice.textContent]),[['LABEL','appIcon_classic','Classic'],['LABEL','appIcon_gold','Gold gear'],['LABEL','appIcon_gear10','Blue gear']]);
  for(const choice of choices){
    const [img,name]=choice.children,input=name.children[0];
    assert.equal(img.tagName,'IMG');assert.equal(img.attributes.alt,'','the picture is decoration; the name labels the radio button');
    assert.equal(img.attributes.src,A.preview(input.value));
    assert.equal(input.attributes.type,'radio');assert.equal(input.attributes.name,'appIconSet');assert.equal(input.id,choice.attributes.for);
  }
  assert.deepEqual(w.radios().map(input=>[input.value,input.checked]),[['classic',false],['gold',false],['gear10',true]]);
  assert.equal(w.ids.appIconNote.textContent,'Applies to everyone who uses this AutoSourcarr.');

  // Choosing saves that one setting against the newest revision and swaps every icon address of the open page.
  const gold=w.radios()[1];gold.checked=true;w.radios()[2].checked=false;
  gold.listeners.change();
  await new Promise(resolve=>setTimeout(resolve,10));
  assert.deepEqual(JSON.parse(JSON.stringify(w.sent)),[['PUT',{revision:'config-1',values:{APP_ICON:'gold'}}],['hook','config-2']]);
  assert.deepEqual(w.head.map(node=>node.attributes.href||node.attributes.src),['/app-icon/favicon.ico?v=gold','/app-icon/app-icon-32.png?v=gold','/app-icon/app-icon-192.png?v=gold','/app-icon/app-icon-64.png?v=gold']);
  assert.equal(w.ids.appIconStatus.textContent,'Saved: Gold gear.');
  assert.deepEqual(w.radios().map(input=>input.checked),[false,true,false]);
  // Choosing the saved one again sends nothing.
  await A.choose('gold');assert.equal(w.sent.length,2);
  // Two quick choices (arrow keys): both are saved in order, the last one stays.
  const first=A.choose('gear10');A.choose('classic');await first;
  assert.deepEqual(w.sent.filter(([kind])=>kind==='PUT').map(([,body])=>body.values.APP_ICON),['gold','gear10','classic']);
  assert.equal(w.server.value,'classic');assert.equal(w.head[0].attributes.href,'/app-icon/favicon.ico?v=classic');

  // Decided by the Compose variable: shown as the current choice with a note; a choice here is saved in the app and wins.
  const env=world({value:'gold',overridden:true});await env.icon.load();
  assert.deepEqual(env.radios().map(input=>input.checked),[false,true,false]);
  assert.equal(env.ids.appIconNote.textContent,'Set by the Compose variable APP_ICON. An icon you choose here is saved in this app and used instead.');
  await env.icon.choose('gear10');
  assert.equal(env.ids.appIconNote.textContent,'Applies to everyone who uses this AutoSourcarr.');

  // A failed save says so, keeps the page's icon and puts the mark back on the saved choice.
  const bad=world({value:'classic',failSave:true});await bad.icon.load();
  bad.radios()[1].checked=true;bad.radios()[0].checked=false;await bad.icon.choose('gold');
  assert.equal(bad.ids.appIconStatus.textContent,'Not saved: config.json changed.');assert.equal(bad.toasts.length,1);
  assert.deepEqual(bad.radios().map(input=>input.checked),[true,false,false]);assert.equal(bad.head[0].attributes.href,'/app-icon/favicon.ico?v=classic');

  // Not an admin: no picker.
  const guest=world({admin:false});await guest.icon.load();assert.equal(guest.ids.appIconPanel.hidden,true);assert.equal(guest.ids.appIconPicker.children.length,0);

  // The page: the panel is the first one in Customization (0.6.2; it was below the long theme panel) with an entry in the index above it, the script is loaded, and the settings form leaves APP_ICON out.
  const pane=html.slice(html.indexOf('id="settingsCustomizationPane"'),html.indexOf('id="settingsConfigurationPane"'));
  assert(pane.indexOf('data-customization-jump="icon"')<pane.indexOf('id="appIconPanel"')&&pane.indexOf('id="appIconPanel"')<pane.indexOf('data-customization-section="theme"'));
  for(const id of ['appIconPicker','appIconNote','appIconStatus'])assert(pane.includes(`id="${id}"`),id);
  assert(/<fieldset class="appIconPicker"><legend class="srOnly">App icon<\/legend>/.test(pane),'the group has a name');
  assert(/id="appIconStatus" role="status"/.test(pane));
  assert(html.includes('<script src="/static/app-icon.js?v='),'app-icon.js is loaded');
  assert(html.indexOf('/static/setup-steps.js')<html.indexOf('/static/app-icon.js'));
  const begin=app.indexOf('function settingsFromApi('),end=app.indexOf('function loadEnvSettings(',begin);
  const settingsFromApi=vm.runInNewContext('('+app.slice(begin,app.indexOf('\n// 0.6.1: the icon picker saved',begin))+')');
  const form=settingsFromApi({revision:'config-1',groups:[{name:'Runtime',items:[{key:'APP_ICON',label:'App icon',value:'gold'},{key:'LOG_LEVEL',label:'Log level',value:'info'}]}]});
  assert.deepEqual(form.files[0].groups[0].items.map(item=>item.key),['LOG_LEVEL']);
  assert(app.slice(begin,end).includes('function appIconSaved(result)'));
  assert(app.includes("globalThis.AutoSourcarrAppIcon?.load()"),'opening Customization loads the picker');
  // Every page asks for the icon through /app-icon/ (the server adds the chosen set to these addresses).
  for(const name of ['index.html','login.html','setup.html','source-webview.html']){
    const text=read(name);assert(text.includes('href="/app-icon/favicon.ico"'),name);assert(!/(?:href|src)="\/static\/icons\//.test(text),name+' names a fixed icon file');
  }
  const css=read('ui.css');for(const rule of ['.appIconChoice:has(input:checked)','.appIconChoice:has(input:focus-visible)','.appearanceSettingsPanel[hidden]'])assert(css.includes(rule),rule);
  console.log('ui_v061_app_icon ok');
})().catch(error=>{console.error(error);process.exit(1);});
