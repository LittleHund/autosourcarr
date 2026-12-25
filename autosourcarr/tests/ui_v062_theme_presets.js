// 0.6.2 themes: ready-made themes (presets) with one accent each, the accent override, the Advanced choices,
// the migration of choices stored by 0.6.1 and older, the default of a new user, the picker markup and the
// first paint on every page. The contrast of every preset is held by ui_v050_theme_contrast.js as well; the
// short pass here keeps this file complete on its own.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=name=>fs.readFileSync(path.join(root,name),'utf8');
const themeSource=read('theme.js'),plain=value=>JSON.parse(JSON.stringify(value));
const t=require(path.join(root,'theme.js'));
const {THEME_PRESETS,THEME_PRESET_IDS,THEME_ACCENTS,THEME_TABLE}=t;
let passed=0;const test=(name,fn)=>{fn();passed++;console.log('ok - '+name);};

test('six to eight ready-made themes, plainly named, clearly different, each for dark and light',()=>{
  assert.deepEqual(THEME_PRESET_IDS,['slate','graphite','black','sepia','violet','forest','rose']);
  const roles=['bg','panel','panel2','chrome','control','control-hover','sidebar','toolbar','sidebar-active','line','control-border','text','muted'];
  for(const id of THEME_PRESET_IDS){
    const preset=THEME_PRESETS[id];assert.match(preset.name,/^[A-Z][a-z]+$/);assert(THEME_ACCENTS.includes(preset.accent),id+' has one of the six accents');
    for(const mode of ['dark','light'])for(const role of roles)assert.match(preset[mode][role]||'',/^#[0-9A-F]{6}$/,`${id} ${mode} defines ${role}`);
  }
  // No two themes share a page background or the pair (card surface, accent) in either mode.
  for(const mode of ['dark','light']){
    const looks=THEME_PRESET_IDS.map(id=>{const v=t.buildThemePalette({preset:id,mode}).vars;return {id,bg:v.bg,key:v.bg+v.sidebar+v.accent};});
    assert.equal(new Set(looks.map(x=>x.key)).size,looks.length,mode+': every theme looks different');
    if(mode==='dark')assert.equal(new Set(looks.map(x=>x.bg)).size,looks.length,'dark page backgrounds all differ');
  }
  assert.equal(THEME_PRESETS.black.dark.bg,'#000000','Black is true black for OLED screens');
});

test('every ready-made theme passes WCAG AA in dark and light, with its own and with every other accent',()=>{
  let pairs=0;
  for(const preset of THEME_PRESET_IDS)for(const mode of ['dark','light'])for(const theme of [undefined,...THEME_ACCENTS,'custom']){
    const built=t.buildThemePalette({preset,mode,theme});
    for(const r of t.themeContrastReport(built.vars)){pairs++;assert(r.ratio>=r.min-1e-9,`${preset}/${mode}/${theme||'own'}: ${r.role} on ${r.surface} = ${r.ratio.toFixed(2)} < ${r.min}`);}
    if(!theme){
      assert.equal(built.adjustments.length,0);
      assert.equal(built.vars.accent,THEME_TABLE.accents[THEME_PRESETS[preset].accent][mode].accent,`${preset} ${mode}: own accent unadjusted`);
      for(const [k,val] of Object.entries(THEME_PRESETS[preset][mode]))assert.equal(built.vars[k],val,`${preset} ${mode} ${k} unadjusted`);
    }
  }
  assert(pairs>10000);
});

test('the look is calm: colour is left to selections, main buttons, links and focus',()=>{
  for(const preset of THEME_PRESET_IDS)for(const mode of ['dark','light']){
    const v=t.buildThemePalette({preset,mode}).vars;
    assert.equal(v.card,v.panel,'cards are not tinted');assert.equal(v['card-border'],v.line,'cards have a neutral outline');
    assert.equal(v.heading,v.text,'headings are text-coloured');
    assert.equal(v.header,v.chrome,'the top bar is a neutral surface');assert.equal(v['header-text'],v.text);
    for(const k of ['accent-fill','focus','accent-text','progress'])assert.equal(v[k],v.accent);
    assert.notEqual(v['accent-soft'],v.panel,'the selected state stays visible');
  }
});

test('a new user gets the calm default',()=>{
  const choice=plain(t.resolveThemeChoice({}));
  assert.deepEqual({preset:choice.preset,theme:choice.theme,style:choice.style,cardFill:choice.cardFill,strength:choice.strength},{preset:'slate',theme:'blue',style:'neutral',cardFill:'neutral',strength:25});
  const dark=t.buildThemePalette({...choice,mode:'dark'}).vars;
  // The installed app's splash and status bar colours (AppIcons.cs) are the default theme's.
  assert.equal(dark.bg,'#1B1F26');assert.equal(dark.header,'#12161D');
  const app=read('app.js');
  assert(app.includes("themePreset:'slate',themeModel:3,themeStyle:'neutral',cardFill:'neutral'"),'a changed account starts from the calm default too');
  assert.equal(t.buildThemePalette({}).preset,'slate');assert.equal(t.buildThemePalette({cardFill:undefined}).vars.card,dark.panel);
});

test('choices stored by 0.6.1 and older migrate to the nearest theme and keep their accent',()=>{
  const map=[
    [{},'slate','blue'],
    [{theme:'rose'},'slate','rose'],
    [{themeStyle:'neutral',theme:'amber',cardFill:'accent'},'slate','amber'],
    [{themeStyle:'dual',theme:'cyan'},'slate','cyan'],
    [{themeStyle:'paper',theme:'emerald'},'slate','emerald'],
    [{themeStyle:'graphite'},'graphite','blue'],
    [{themeStyle:'graphite',theme:'violet'},'graphite','violet'],
    [{themeStyle:'tonal',theme:'blue'},'slate','blue'],
    [{themeStyle:'tonal',theme:'amber'},'sepia','amber'],
    [{themeStyle:'tonal',theme:'emerald'},'forest','emerald'],
    [{themeStyle:'aurora',theme:'violet'},'violet','violet'],
    [{themeStyle:'aurora',theme:'rose'},'rose','rose'],
    [{themeStyle:'aurora',theme:'cyan'},'slate','cyan'],
    [{themeStyle:'aurora',theme:'custom',customColor:'#12ab34'},'slate','custom'],
    [{themeStyle:'no-such-style',theme:'no-such-accent',cardFill:'??',accentStrength:'x',themePreset:'no-such-theme'},'slate','blue'],
  ];
  for(const [stored,preset,theme] of map){
    const choice=t.resolveThemeChoice(stored);
    assert.equal(choice.preset,preset,JSON.stringify(stored));assert.equal(choice.theme,theme,JSON.stringify(stored));
    // The old defaults (tinted cards, coloured placement) are not carried over: nobody chose them.
    assert.equal(choice.style,'neutral');assert.equal(choice.cardFill,'neutral');assert.equal(choice.migrated,true);
    for(const mode of ['dark','light'])for(const r of t.themeContrastReport(t.buildThemePalette({...choice,mode}).vars))assert(r.ratio>=r.min-1e-9);
  }
  // Custom colours, strength and the colour roles survive.
  const kept=t.resolveThemeChoice({theme:'custom',customColor:'#12ab34',accentStrength:'40',colorRolesVersion:2,secondaryColor:'#123456',tertiaryColor:'#654321'});
  assert.deepEqual(plain({custom:kept.custom,strength:kept.strength,secondary:kept.secondary,tertiary:kept.tertiary}),{custom:'#12AB34',strength:40,secondary:'#123456',tertiary:'#654321'});
  // A stored 0.6.2 choice is taken as it is.
  const now=t.resolveThemeChoice({themeModel:'3',themePreset:'black',theme:'rose',themeStyle:'tonal',cardFill:'accent'});
  assert.deepEqual(plain({preset:now.preset,theme:now.theme,style:now.style,cardFill:now.cardFill,migrated:now.migrated}),{preset:'black',theme:'rose',style:'tonal',cardFill:'accent',migrated:false});
  assert.equal(t.resolveThemeChoice({themeModel:3,themePreset:'forest'}).theme,'emerald','without a stored accent a theme uses its own');
  assert.equal(t.resolveThemeChoice({themeModel:3,themePreset:'graphite',themeStyle:'graphite'}).style,'neutral');
});

test('the accent row overrides the accent of a ready-made theme, surfaces stay',()=>{
  for(const mode of ['dark','light']){
    const own=t.buildThemePalette({preset:'sepia',mode}).vars,other=t.buildThemePalette({preset:'sepia',mode,theme:'cyan'}).vars;
    assert.notEqual(other.accent,own.accent);
    for(const k of ['bg','panel','sidebar','chrome','text','muted','line'])assert.equal(other[k],own[k]);
    assert(t.colorContrast(other.accent,THEME_TABLE.accents.cyan[mode].accent)<1.35,'the accent is the chosen hue, at most fitted for contrast');
    const custom=t.buildThemePalette({preset:'black',mode,theme:'custom',custom:mode==='dark'?'#7DB0FF':'#2460A8'});
    assert.equal(custom.vars.accent,mode==='dark'?'#7DB0FF':'#2460A8');assert.equal(custom.vars.bg,THEME_PRESETS.black[mode].bg);
  }
});

test('the Advanced choices still apply on top of a theme',()=>{
  const calm=t.buildThemePalette({preset:'forest',mode:'dark'}).vars;
  const tinted=t.buildThemePalette({preset:'forest',mode:'dark',cardFill:'accent',strength:40,secondary:'#EEB392'}).vars;
  assert.notEqual(tinted.card,calm.card,'card backgrounds: secondary colour');
  assert.notEqual(t.buildThemePalette({preset:'forest',mode:'dark',cardFill:'accent',strength:10,secondary:'#EEB392'}).vars.card,tinted.card,'colour strength');
  for(const style of ['tonal','dual','aurora']){
    const built=t.buildThemePalette({preset:'forest',mode:'dark',style,cardFill:'accent',tertiary:'#FF8800'}),v=built.vars;
    assert.equal(built.placement,style);assert.equal(v['card-border'],v['accent-border'],style+': accent outlines');
    assert.equal(v.heading,v.accent);assert.equal(v['header-text'],'#FFFFFF');assert.notEqual(v.header,calm.header,style+': coloured top bar');
  }
  assert.notEqual(t.buildThemePalette({preset:'forest',mode:'dark',style:'tonal'}).vars.panel,calm.panel);
  const dual=t.buildThemePalette({preset:'forest',mode:'dark',style:'dual',cardFill:'accent',tertiary:'#FF8800'}).vars;assert.notEqual(dual['evidence-card'],dual.card);
  for(const style of ['paper','graphite','neutral',undefined])assert.equal(t.buildThemePalette({style}).placement,'neutral');
});

// A small page: <html>, a theme-color meta, the picker's tiles and Advanced controls.
function page(stored={},{withApp=true,light=false}={}){
  const vars={},rootNode={dataset:{},style:{setProperty:(k,v)=>{vars[k]=v;},colorScheme:''}};
  const node=(dataset={})=>{const attrs={},classes=new Set(),listeners={};return {dataset,style:{vars:{},setProperty(k,v){this.vars[k]=v;}},tabIndex:0,value:'',hidden:false,textContent:'',title:'',classList:{toggle:(c,on)=>on?classes.add(c):classes.delete(c),has:c=>classes.has(c)},setAttribute:(k,v)=>{attrs[k]=String(v);},getAttribute:k=>attrs[k],addEventListener:(type,fn)=>{listeners[type]=fn;},emit:(type,event={})=>listeners[type]?.(event),focus(){doc.activeElement=this;},click(){this.emit('click');}};};
  const tiles=THEME_PRESET_IDS.map(id=>node({themePreset:id})),styles=['neutral','tonal','dual','aurora'].map(id=>node({themeStyle:id})),modes=['auto','dark','light'].map(id=>node({colorMode:id})),chips=[...THEME_ACCENTS,'custom'].map(id=>node({theme:id}));
  const single={'meta[name=theme-color]':node(),'#cardFill':node(),'#accentStrength':node(),'#accentStrengthValue':node(),'#themeContrastNote':node(),'#themePresetPicker':node(),'#colorModeDeviceNote':node()};
  const doc={documentElement:rootNode,activeElement:null,querySelector:s=>single[s]||null,querySelectorAll:s=>s.includes('themePresetChoice')?tiles:s.includes('styleChoice[data-theme-style]')?styles:s.includes('colorModeChoice')?modes:s==='.themeChoice'?chips:[]};
  const storage={...stored},saved={};
  const context={console,document:doc,localStorage:{getItem:k=>k in storage?storage[k]:null,setItem:(k,v)=>{storage[k]=String(v);},removeItem:k=>{delete storage[k];}},matchMedia:()=>({matches:light,addEventListener(){}})};
  if(withApp){
    const keys=t.THEME_LOCAL_KEYS;
    context.readLocalUiPreference=key=>keys[key] in storage?storage[keys[key]]:undefined;
    context.writeLocalUiPreference=(key,value)=>{if(value===null||value===undefined||value==='')delete storage[keys[key]];else storage[keys[key]]=String(value);};
    context.queueUiPreferenceSave=(key,value)=>{saved[key]=value;context.writeLocalUiPreference(key,value);};
    context.toast=()=>{};
  }
  vm.createContext(context);vm.runInContext(themeSource,context,{filename:'theme.js'});
  return {context,vars,rootNode,tiles,styles,modes,chips,single,storage,saved};
}

test('theme.js alone paints the stored theme before the page is drawn (no flash, pages without app.js)',()=>{
  const p=page({'autosourcarr.themeModel':'3','autosourcarr.themePreset':'black','autosourcarr.theme':'rose','autosourcarr.colorMode':'dark'},{withApp:false});
  assert.equal(p.vars['--bg'],'#000000');assert.equal(p.vars['--accent'],THEME_TABLE.accents.rose.dark.accent);
  assert.deepEqual(plain({...p.rootNode.dataset}),{colorMode:'dark',colorModePreference:'dark',theme:'rose',themePreset:'black',themeStyle:'neutral',riLight:'false',cardFill:'neutral'});
  assert.equal(p.single['meta[name=theme-color]'].getAttribute('content'),'#000000','the browser bar takes the colour of the top bar');
  assert.deepEqual(Object.keys(p.storage).length,4,'painting stores nothing');
  // A choice of 0.6.1 or older: migrated on the fly, in the device's mode.
  const old=page({'autosourcarr.themeStyle':'graphite','autosourcarr.theme':'amber','autosourcarr.cardFill':'accent'},{withApp:false,light:true});
  assert.equal(old.rootNode.dataset.themePreset,'graphite');assert.equal(old.rootNode.dataset.colorMode,'dark','the old Graphite style was dark');
  assert.equal(old.vars['--card'],old.vars['--panel']);assert.equal(old.vars['--accent'],THEME_TABLE.accents.amber.dark.accent);
  const paper=page({'autosourcarr.themeStyle':'paper'},{withApp:false});assert.equal(paper.rootNode.dataset.colorMode,'light');assert.equal(paper.vars['--bg'],THEME_PRESETS.slate.light.bg);
  const fresh=page({},{withApp:false,light:true});assert.equal(fresh.rootNode.dataset.themePreset,'slate');assert.equal(fresh.vars['--bg'],THEME_PRESETS.slate.light.bg);
});

test('picking a tile stores the theme with its accent and the calm Advanced defaults',()=>{
  const p=page({'autosourcarr.themeStyle':'tonal','autosourcarr.theme':'amber','autosourcarr.cardFill':'accent','autosourcarr.colorMode':'dark'});
  p.context.bindThemeControls();p.context.applyTheme('amber');
  assert.equal(p.rootNode.dataset.themePreset,'sepia','before any change the stored 0.6.1 choice shows as its nearest theme');
  assert.deepEqual(p.saved,{},'and nothing is saved until the user changes something');
  assert.equal(p.tiles[3].getAttribute('aria-checked'),'true');assert.equal(p.tiles[3].tabIndex,0);assert.equal(p.tiles[0].tabIndex,-1,'one tab stop for the radio group');
  for(const tile of p.tiles){assert.match(tile.style.vars['--t-bg'],/^#[0-9A-F]{6}$/);assert.equal(Object.keys(tile.style.vars).length,9);}
  assert.equal(p.tiles[2].style.vars['--t-bg'],'#000000','each tile is drawn with its own theme');
  p.tiles[5].click();
  assert.deepEqual(plain(p.saved),{themePreset:'forest',theme:'emerald',themeStyle:'neutral',cardFill:'neutral',themeModel:3});
  assert.equal(p.vars['--bg'],THEME_PRESETS.forest.dark.bg);assert.equal(p.vars['--accent'],THEME_TABLE.accents.emerald.dark.accent);
  assert.equal(p.tiles[5].getAttribute('aria-checked'),'true');assert.equal(p.tiles[3].getAttribute('aria-checked'),'false');
  assert.equal(p.chips[2].getAttribute('aria-checked'),'true','the Accent row shows the theme\'s accent');
  // Keyboard: arrows move and choose, wrapping; Home goes to the first.
  p.context.document.activeElement=p.tiles[5];let prevented=0;
  p.single['#themePresetPicker'].emit('keydown',{key:'ArrowRight',preventDefault:()=>prevented++});assert.equal(p.rootNode.dataset.themePreset,'rose');
  p.single['#themePresetPicker'].emit('keydown',{key:'ArrowRight',preventDefault:()=>prevented++});assert.equal(p.rootNode.dataset.themePreset,'slate');
  p.single['#themePresetPicker'].emit('keydown',{key:'ArrowLeft',preventDefault:()=>prevented++});assert.equal(p.rootNode.dataset.themePreset,'rose');
  p.single['#themePresetPicker'].emit('keydown',{key:'Home',preventDefault:()=>prevented++});assert.equal(p.rootNode.dataset.themePreset,'slate');
  p.single['#themePresetPicker'].emit('keydown',{key:'a',preventDefault:()=>prevented++});assert.equal(prevented,4);
  // The accent override: the theme stays, the chosen tile shows the accent in use.
  p.context.applyTheme('rose');assert.equal(p.rootNode.dataset.themePreset,'slate');assert.equal(p.vars['--accent'],THEME_TABLE.accents.rose.dark.accent);
  assert.equal(p.tiles[0].style.vars['--t-accent'],THEME_TABLE.accents.rose.dark.accent);assert.equal(p.tiles[1].style.vars['--t-accent'],THEME_TABLE.accents.cyan.dark.accent);
});

test('the first Advanced change after an upgrade builds on the migrated choice',()=>{
  const p=page({'autosourcarr.themeStyle':'graphite','autosourcarr.theme':'violet','autosourcarr.cardFill':'accent'});
  p.context.bindThemeControls();p.context.applyTheme('violet');
  assert.equal(p.vars['--card'],p.vars['--panel']);
  p.single['#cardFill'].emit('change',{target:{value:'accent'}});
  assert.deepEqual(plain(p.saved),{colorMode:'dark',themePreset:'graphite',themeStyle:'neutral',cardFill:'accent',themeModel:3},'the dark mode the old Graphite style implied is kept as a mode');
  assert.notEqual(p.vars['--card'],p.vars['--panel']);assert.equal(p.rootNode.dataset.themePreset,'graphite');assert.equal(p.rootNode.dataset.colorMode,'dark');
  p.styles[1].click();assert.equal(p.saved.themeStyle,'tonal');assert.equal(p.rootNode.dataset.themeStyle,'tonal');assert.equal(p.vars['--card-border'],p.vars['--accent-border']);
  assert.equal(p.styles[1].getAttribute('aria-checked'),'true');
  // A ready-made theme puts the Advanced choices back.
  p.tiles[0].click();assert.equal(p.vars['--card'],p.vars['--panel']);assert.equal(p.vars['--card-border'],p.vars['--line']);assert.equal(p.single['#cardFill'].value,'neutral');
});

test('theme.js and app.js keep the theme preferences under the same browser keys',()=>{
  const app=read('app.js'),block=app.match(/const UI_PREF_LOCAL_KEYS = \{([\s\S]*?)\};/)[1];
  const appKeys=Object.fromEntries([...block.matchAll(/^\s*([A-Za-z]+):'([^']+)'/gm)].map(m=>[m[1],m[2]]));
  for(const [key,value] of Object.entries(t.THEME_LOCAL_KEYS))assert.equal(appKeys[key],value,key);
  assert(app.includes("for(const key of ['themePreset','themeModel'])if(prefs[key]!==undefined)writeLocalUiPreference(key,prefs[key]);"),'the account\'s stored theme reaches this browser');
});

test('the Theme panel: tiles as a radio group, Mode, one Accent row, the rest behind a closed Advanced fold',()=>{
  const html=read('index.html'),start=html.indexOf('data-customization-section="theme"'),panel=html.slice(start,html.indexOf('data-customization-section="icon"',start));
  const group=panel.match(/<div aria-label="Ready-made theme" class="themePresetPicker"[^>]*role="radiogroup">([\s\S]*?)\n<\/div>/);assert(group,'the tiles are one radio group');
  const tiles=[...group[1].matchAll(/<button aria-checked="false" class="themePresetChoice" data-testid="theme-preset-([a-z]+)" data-theme-preset="([a-z]+)" role="radio" title="[^"]+" type="button">(.*?)<\/button>/g)];
  assert.deepEqual(tiles.map(m=>m[2]),THEME_PRESET_IDS);
  for(const m of tiles){
    assert.equal(m[1],m[2]);assert(m[3].includes(`<strong>${THEME_PRESETS[m[2]].name}</strong>`),'the tile carries the theme\'s name');
    for(const part of ['themeTileBar','themeTileSide','class="on"','themeTileCard','<em></em>'])assert(m[3].includes(part),`${m[2]} preview has ${part}`);
    assert(m[3].includes('aria-hidden="true"'),'the picture is decoration; the name and description are the label');
  }
  const order=['themePresetPicker','data-testid="color-mode-picker"','data-testid="theme-accent-picker"','data-testid="theme-contrast-note"','<details class="themeAdvanced"'].map(x=>panel.indexOf(x));
  assert(order.every((n,i)=>n>0&&(i===0||n>order[i-1])),'themes, Mode, Accent, contrast note, Advanced');
  for(const accent of [...THEME_ACCENTS,'custom'])assert(panel.slice(order[2],order[3]).includes(`data-theme="${accent}"`),accent+' is in the Accent row');
  assert(panel.slice(order[2],order[3]).includes('id="customThemePicker"'),'the custom colour is picked in the Accent row');
  const advanced=panel.slice(order[4]);
  assert(/^<details class="themeAdvanced" data-testid="theme-advanced" id="themeAdvanced"><summary>Advanced<\/summary>/.test(advanced),'Advanced is closed by default');
  for(const id of ['data-testid="theme-style-picker"','id="cardFill"','id="accentStrength"','id="customThemeHex"','id="customThemeR"','id="applyCustomTheme"','id="secondaryThemePicker"','id="tertiaryThemeControls"'])assert(advanced.includes(id),id+' moved into Advanced');
  for(const id of ['theme-style-picker','id="cardFill"','id="accentStrength"','id="secondaryThemePicker"'])assert(!panel.slice(0,order[4]).includes(id),id+' is not outside Advanced');
  assert.deepEqual([...advanced.matchAll(/data-theme-style="([a-z]+)"/g)].map(m=>m[1]),[...t.THEME_PLACEMENTS]);
  assert(advanced.indexOf('<option value="neutral">')<advanced.indexOf('<option value="accent">'),'neutral cards are the first choice');
  assert(!/Graphite<\/strong><small>|<strong>Aurora<\/strong>/.test(advanced),'the old style names that are themes now are gone from the placement list');
});

test('every page paints the theme in <head>, and the stylesheet keeps the calm roles',()=>{
  for(const name of ['index.html','login.html','setup.html','guest-join.html','source-webview.html']){
    const html=read(name),head=html.slice(0,html.indexOf('</head>'));
    assert.equal(html.split('/static/theme.js?v=').length,2,name+' loads theme.js once');
    assert(head.includes('<script src="/static/theme.js?v='),name+' loads it in <head>, before the page is drawn');
    assert(head.indexOf('/static/ui.css')<head.indexOf('/static/theme.js'),name);
  }
  assert(!read('guest.html').includes('theme.js'),'the guest pages load their one script only and use the default theme');
  const workbench=read('workbench.css'),reimagined=read('reimagined.css'),responsive=read('responsive.css'),ui=read('ui.css');
  const cards=workbench.match(/:root :is\(\.browseCard,[^{]*\{([^}]*)\}/)[1];
  assert(cards.includes('border-color:var(--card-border)!important')&&!cards.includes('--accent-border'),'cards take the neutral outline role');
  assert(/\.statusPanelHeader h3\)\s*\{color:var\(--heading\);?\}/.test(workbench),'card headings take the heading role');
  assert(!/--header:#/.test(workbench),'no accent fallback colours the top bar');
  for(const hard of ['#00000033','#0000004d','#ffffff45','#ffffff30','#ffffff1a','#00000020','#d5edea'])assert(!reimagined.includes(hard),'the top bar no longer assumes a dark coloured bar: '+hard);
  for(const role of ['--header-control','--header-control-hover','--header-outline'])assert(reimagined.includes(`var(${role})`),role);
  // The picker: no fixed colours, touch targets of 44px, two or more tiles across a 375px phone.
  const picker=responsive.slice(responsive.indexOf('/* 0.6.2 theme picker'));
  assert(!/#[0-9a-fA-F]{3,8}\b|rgba?\(/.test(picker.replace(/\/\*[\s\S]*?\*\//g,'')),'picker rules use theme roles only');
  assert(picker.includes('grid-template-columns:repeat(auto-fill,minmax(104px,1fr))'));
  for(const rule of ['.themePresetPicker .themePresetChoice{','.themeRow .colorModeChoice{','.themeRow .themeChoice{','.themeAdvanced>summary{'])assert(picker.slice(picker.indexOf(rule)).split('}')[0].includes('min-height:44px'),rule+' is a 44px target');
  assert(/\.accentCustomPick input\{width:44px;min-width:44px;height:44px/.test(picker));
  assert(ui.includes(picker.trim().slice(0,200)),'ui.css is rebuilt from the sources');
});

console.log(`\nPASS ${passed} theme preset checks`);
