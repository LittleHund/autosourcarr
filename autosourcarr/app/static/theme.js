/* AutoSourcarr theme module: the single palette table and the code that applies it.
   0.6.2: seven ready-made themes (THEME_PRESETS: neutral surfaces, one accent) x dark/light, plus an
   accent override (six accents or a custom colour). Colour is kept to selections, primary actions,
   links and focus; cards, headings and the top bar are neutral unless an Advanced placement asks otherwise.
   Light/dark follows the device setting unless the user picks a mode. Every built palette is held to WCAG AA:
   text 4.5:1, UI parts (borders, focus ring, fills) 3:1. User colours are adjusted
   until they pass and the adjustment is reported, never applied silently below AA.
   Loaded before app.js; depends on app.js helpers ($, toast, readLocalUiPreference,
   writeLocalUiPreference, queueUiPreferenceSave) only at call time. */
var THEME_AA={text:4.5,ui:3};
var THEME_ACCENTS=['blue','amber','emerald','violet','rose','cyan'];
// 0.6.2: "graphite" stopped being a placement (it is a ready-made theme now); stored values still migrate.
var THEME_PLACEMENTS=['neutral','tonal','dual','aurora'];
var DEFAULT_THEME_PRESET='slate',THEME_MODEL=3;
var DEFAULT_CUSTOM_COLOR='#ff2d78';
var DEFAULT_TERTIARY_COLOR='#EEB392';
var UI_THEMES=new Set([...THEME_ACCENTS,'custom']);
// The palette table. Base roles are shared by every accent; accent roles per accent and mode.
var THEME_TABLE={
  base:{
    dark:{bg:'#1B1F26',panel:'#272C33',panel2:'#22272D',chrome:'#12161D',control:'#2C3138','control-hover':'#363B43',sidebar:'#12161D',toolbar:'#22272D','sidebar-active':'#2C3138',line:'#434851','control-border':'#7B818A',text:'#E5E8ED',muted:'#ADB1B9',good:'#7ACE87',warn:'#FAC053',bad:'#FF958D'},
    light:{bg:'#F4F7FB',panel:'#FFFFFF',panel2:'#EDF0F6',chrome:'#E4E8EF',control:'#F1F4F8','control-hover':'#E1E5EB',sidebar:'#E7EBF2',toolbar:'#EFF2F7','sidebar-active':'#D8DEE9',line:'#CDD1D8','control-border':'#70757C',text:'#171B21',muted:'#4C5057',good:'#13662B',warn:'#7E4F04',bad:'#B02B27'},
  },
  accents:{
    blue:{seed:'#7DB0FF',dark:{accent:'#7DB0FF','accent-soft':'#2A394D',header:'#26538A','header-muted':'#D1DFF2'},light:{accent:'#2460A8','accent-soft':'#D9EAFF',header:'#26538A','header-muted':'#D1DFF2'}},
    amber:{seed:'#F1BD55',dark:{accent:'#F1BD55','accent-soft':'#443520',header:'#734800','header-muted':'#EADCC9'},light:{accent:'#8A5200','accent-soft':'#F6E5CF',header:'#734800','header-muted':'#EADCC9'}},
    emerald:{seed:'#61D49A',dark:{accent:'#61D49A','accent-soft':'#273E2F',header:'#0C6338','header-muted':'#CFE4D5'},light:{accent:'#007039','accent-soft':'#D6EFDE',header:'#0C6338','header-muted':'#CFE4D5'}},
    violet:{seed:'#B69AFF',dark:{accent:'#B69AFF','accent-soft':'#39344B',header:'#584389','header-muted':'#DFDBF0'},light:{accent:'#6C50AB','accent-soft':'#E9E4FE',header:'#584389','header-muted':'#DFDBF0'}},
    rose:{seed:'#F08CA5',dark:{accent:'#F08CA5','accent-soft':'#4A2F35',header:'#80364B','header-muted':'#F1D6DB'},light:{accent:'#9F3F5B','accent-soft':'#FEDFE5',header:'#80364B','header-muted':'#F1D6DB'}},
    cyan:{seed:'#62D4DF',dark:{accent:'#62D4DF','accent-soft':'#1C3E42',header:'#006069','header-muted':'#C8E4E7'},light:{accent:'#006B78','accent-soft':'#CEEFF3',header:'#006069','header-muted':'#C8E4E7'}},
  },
};
// 0.6.2: the ready-made themes. Each is one set of surface and text roles per mode (status colours come from
// THEME_TABLE.base) and one accent. "slate" is THEME_TABLE.base and the default of a new install.
var THEME_PRESETS={
  slate:{name:'Slate',accent:'blue',note:'Blue-grey, blue accent',dark:THEME_TABLE.base.dark,light:THEME_TABLE.base.light},
  graphite:{name:'Graphite',accent:'cyan',note:'Neutral grey, cyan accent',
    dark:{bg:'#161616',panel:'#202020',panel2:'#1B1B1B',chrome:'#0E0E0E',control:'#272727','control-hover':'#313131',sidebar:'#0E0E0E',toolbar:'#1B1B1B','sidebar-active':'#272727',line:'#3A3A3A','control-border':'#7C7C7C',text:'#E6E6E6',muted:'#ABABAB'},
    light:{bg:'#F5F5F5',panel:'#FFFFFF',panel2:'#EEEEEE',chrome:'#E6E6E6',control:'#F2F2F2','control-hover':'#E3E3E3',sidebar:'#E9E9E9',toolbar:'#F0F0F0','sidebar-active':'#DDDDDD',line:'#CFCFCF','control-border':'#727272',text:'#1A1A1A',muted:'#4D4D4D'}},
  black:{name:'Black',accent:'blue',note:'True black for OLED, plain white in light mode',
    dark:{bg:'#000000',panel:'#0D0D0E',panel2:'#070708',chrome:'#000000',control:'#161618','control-hover':'#202023',sidebar:'#000000',toolbar:'#070708','sidebar-active':'#19191C',line:'#2B2B30','control-border':'#77777D',text:'#EDEDED',muted:'#A8A8AD'},
    light:{bg:'#FFFFFF',panel:'#FFFFFF',panel2:'#F6F6F6',chrome:'#FFFFFF',control:'#F4F4F4','control-hover':'#E8E8E8',sidebar:'#FAFAFA',toolbar:'#F6F6F6','sidebar-active':'#E9E9E9',line:'#D4D4D4','control-border':'#6E6E6E',text:'#0A0A0A',muted:'#474747'}},
  sepia:{name:'Sepia',accent:'amber',note:'Warm brown, amber accent; paper in light mode',
    dark:{bg:'#1E1A16',panel:'#2A2520',panel2:'#25201B',chrome:'#15120F',control:'#302A24','control-hover':'#3A332C',sidebar:'#15120F',toolbar:'#25201B','sidebar-active':'#302A24',line:'#4A4239','control-border':'#8A7F72',text:'#EDE6DC',muted:'#B8AD9F'},
    light:{bg:'#F6F1E7',panel:'#FFFCF5',panel2:'#F0EADD',chrome:'#E9E2D3',control:'#F3EEE3','control-hover':'#E6DFD0',sidebar:'#ECE5D7',toolbar:'#F1EBDF','sidebar-active':'#E2DAC9',line:'#D3CABA','control-border':'#7A7163',text:'#231E16',muted:'#564E42'}},
  violet:{name:'Violet',accent:'violet',note:'Indigo-grey, violet accent',
    dark:{bg:'#1A1826',panel:'#252333',panel2:'#201E2D',chrome:'#12101C',control:'#2B2939','control-hover':'#353344',sidebar:'#12101C',toolbar:'#201E2D','sidebar-active':'#2B2939',line:'#423F54','control-border':'#7F7B93',text:'#E8E6F0',muted:'#AEABBD'},
    light:{bg:'#F6F5FB',panel:'#FFFFFF',panel2:'#EFEDF7',chrome:'#E7E4F1',control:'#F3F1F9','control-hover':'#E4E1EE',sidebar:'#EAE7F3',toolbar:'#F1EFF8','sidebar-active':'#DFDBEC',line:'#D0CCDB','control-border':'#75717F',text:'#1B1823',muted:'#4F4B59'}},
  forest:{name:'Forest',accent:'emerald',note:'Green-grey, emerald accent',
    dark:{bg:'#161D19',panel:'#212A25',panel2:'#1C2520',chrome:'#0F1512',control:'#27312B','control-hover':'#313B35',sidebar:'#0F1512',toolbar:'#1C2520','sidebar-active':'#27312B',line:'#3D4942','control-border':'#76847C',text:'#E4EBE6',muted:'#A9B5AD'},
    light:{bg:'#F3F8F4',panel:'#FFFFFF',panel2:'#EBF2ED',chrome:'#E2EBE5',control:'#F0F5F1','control-hover':'#E0E8E2',sidebar:'#E6EEE8',toolbar:'#EEF4EF','sidebar-active':'#D6E2DA',line:'#CAD4CD','control-border':'#6C776F',text:'#161D18',muted:'#49524C'}},
  rose:{name:'Rose',accent:'rose',note:'Warm grey, rose accent',
    dark:{bg:'#201A1C',panel:'#2C2427',panel2:'#261F22',chrome:'#171214',control:'#32292C','control-hover':'#3C3236',sidebar:'#171214',toolbar:'#261F22','sidebar-active':'#32292C',line:'#4B4044','control-border':'#8C7D82',text:'#EFE6E8',muted:'#B9ABAF'},
    light:{bg:'#FBF5F6',panel:'#FFFFFF',panel2:'#F6EDEF',chrome:'#F0E4E7',control:'#F8F1F2','control-hover':'#EDE1E4',sidebar:'#F2E7EA',toolbar:'#F7EFF1','sidebar-active':'#E8D8DC',line:'#DACCD0','control-border':'#7F7074',text:'#221A1C',muted:'#584C4F'}},
};
var THEME_PRESET_IDS=Object.keys(THEME_PRESETS);
// Contrast rules checked at runtime (adjustment) and by tests/ui_v050_theme_contrast.js.
var THEME_SURFACE_ROLES=['bg','panel','panel2','chrome','control','control-hover','sidebar','toolbar','sidebar-active','card','card-secondary','evidence-card','accent-soft','secondary-soft'];
var THEME_CONTRAST_RULES=[
  {roles:['text','muted','heading','accent','secondary','tertiary','good','warn','bad'],on:THEME_SURFACE_ROLES,min:THEME_AA.text,kind:'text'},
  {roles:['on-accent'],on:['accent-fill'],min:THEME_AA.text,kind:'text'},
  {roles:['header-text','header-muted'],on:['header','header-control','header-control-hover'],min:THEME_AA.text,kind:'text'},
  {roles:['control-border'],on:['bg','panel','panel2','chrome','control','card','card-secondary','evidence-card'],min:THEME_AA.ui,kind:'ui'},
  {roles:['focus'],on:['bg','panel','panel2','chrome','control','card','evidence-card'],min:THEME_AA.ui,kind:'ui'},
  {roles:['accent-border'],on:['bg','panel','panel2','control','card','card-secondary','evidence-card'],min:THEME_AA.ui,kind:'ui'},
  {roles:['accent-fill','progress'],on:['bg','panel','panel2','control'],min:THEME_AA.ui,kind:'ui'},
];

function normalizeHexColor(value){
  let raw=String(value||'').trim().replace(/^#/,'');
  if(/^[0-9a-fA-F]{3}$/.test(raw))raw=raw.split('').map(x=>x+x).join('');
  if(!/^[0-9a-fA-F]{6}$/.test(raw))return '';
  return `#${raw.toUpperCase()}`;
}
function hexToRgb(value){const hex=normalizeHexColor(value);if(!hex)return null;return {r:parseInt(hex.slice(1,3),16),g:parseInt(hex.slice(3,5),16),b:parseInt(hex.slice(5,7),16)};}
function rgbToHex(r,g,b){const clamp=v=>Math.max(0,Math.min(255,Number(v)||0));return '#'+[r,g,b].map(v=>Math.round(clamp(v)).toString(16).padStart(2,'0')).join('').toUpperCase();}
function mixRgb(rgb,target,amount){const a=Math.max(0,Math.min(1,Number(amount)||0));return {r:Math.round(rgb.r+(target.r-rgb.r)*a),g:Math.round(rgb.g+(target.g-rgb.g)*a),b:Math.round(rgb.b+(target.b-rgb.b)*a)};}
function rgbCss(rgb){return `rgb(${rgb.r} ${rgb.g} ${rgb.b})`;}
function themeColorRgb(value){if(value&&typeof value==='object')return value;const s=String(value||'');if(s.startsWith('#'))return hexToRgb(s);const n=s.match(/\d+(\.\d+)?/g);return n&&n.length>=3?{r:+n[0],g:+n[1],b:+n[2]}:null;}
function colorLuminance(c){const f=v=>{v/=255;return v<=.04045?v/12.92:((v+.055)/1.055)**2.4;};return .2126*f(c.r)+.7152*f(c.g)+.0722*f(c.b);}
function colorContrast(a,b){const x=colorLuminance(themeColorRgb(a)),y=colorLuminance(themeColorRgb(b));return (Math.max(x,y)+.05)/(Math.min(x,y)+.05);}
// Moves a colour toward white (dark surfaces) or black (light surfaces) until it reaches `min` on every surface.
function readableColor(color,surfaces,light=false,min=THEME_AA.text){
  let safe={...themeColorRgb(color)};const target=light?{r:0,g:0,b:0}:{r:255,g:255,b:255};
  const list=surfaces.map(themeColorRgb);
  for(let i=0;i<100&&list.some(bg=>colorContrast(safe,bg)<min);i++)safe=mixRgb(safe,target,.09);
  return safe;
}
function normalizeThemeStyle(value){return ['neutral','tonal','dual','paper','graphite','aurora'].includes(value)?value:'neutral';}
function normalizeColorMode(value){return value==='dark'||value==='light'?value:'auto';}
function normalizeAccentStrength(value){const n=Number(value);return Number.isFinite(n)&&n>=10&&n<=50?n:25;}
// 0.6.2: cards are neutral unless the tint is asked for (until 0.6.1 the tint was the default).
function normalizeCardFill(value){return value==='accent'?'accent':'neutral';}
function normalizeThemePreset(value){return Object.prototype.hasOwnProperty.call(THEME_PRESETS,String(value||''))?String(value):DEFAULT_THEME_PRESET;}
// "paper" was a light style before 0.5.0 and "graphite" a dark one before 0.6.2; as placements both mean neutral.
function themePlacement(style){const s=normalizeThemeStyle(style);return s==='paper'||s==='graphite'?'neutral':s;}
// 0.6.2: the ready-made theme nearest to a style stored by 0.6.1 or older. Styles that tinted the panels with the
// accent go to the theme with that slight surface hue; the stored accent itself is always kept.
function legacyThemePreset(style,accent){
  if(style==='graphite')return 'graphite';
  if(style==='tonal'||style==='aurora')return ({amber:'sepia',emerald:'forest',violet:'violet',rose:'rose'})[accent]||DEFAULT_THEME_PRESET;
  return DEFAULT_THEME_PRESET;
}
function migrateColorRoles(values){
  if(Number(values.colorRolesVersion)>=2)return values;
  const presets=Object.fromEntries(THEME_ACCENTS.map(n=>[n,THEME_TABLE.accents[n].seed]));
  const primary=values.theme==='custom'?(normalizeHexColor(values.customColor)||'#FF2D78'):(presets[values.theme]||presets.blue);
  return {...values,secondaryColor:primary,tertiaryColor:normalizeHexColor(values.secondaryColor)||DEFAULT_TERTIARY_COLOR,colorRolesVersion:2};
}
// 0.6.2: stored preferences -> what is painted. Choices stored before the ready-made themes (no themeModel) keep
// their accent, custom colours and strength, get the nearest theme, and lose the card tint and the placement:
// both were defaults nobody chose, and they are what made every page look busy. Nothing is written here, so an
// upgrade changes no stored value until the user changes a theme setting (ensureThemeModel).
function resolveThemeChoice(v={}){
  const current=Number(v.themeModel)>=THEME_MODEL;
  const stored=UI_THEMES.has(String(v.theme||''))?String(v.theme):'';
  const preset=Object.prototype.hasOwnProperty.call(THEME_PRESETS,String(v.themePreset||''))?String(v.themePreset):legacyThemePreset(v.themeStyle,stored);
  const theme=stored||(current?THEME_PRESETS[preset].accent:'blue');
  const custom=normalizeHexColor(v.customColor)||normalizeHexColor(DEFAULT_CUSTOM_COLOR);
  const primary=theme==='custom'?custom:THEME_TABLE.accents[theme].seed,roles=Number(v.colorRolesVersion)>=2;
  return {preset,theme,custom,secondary:roles?(normalizeHexColor(v.secondaryColor)||primary):primary,
    tertiary:normalizeHexColor(roles?v.tertiaryColor:v.secondaryColor)||DEFAULT_TERTIARY_COLOR,
    style:current?themePlacement(v.themeStyle):'neutral',cardFill:current?normalizeCardFill(v.cardFill):'neutral',
    strength:normalizeAccentStrength(v.accentStrength),migrated:!current};
}

// Builds every colour role for one theme. Returns {vars, adjustments, mode, placement, theme, preset}.
// options: preset (ready-made theme), theme (accent name or 'custom'; default: the preset's accent), mode,
// and the Advanced choices style (placement), cardFill, strength, custom, secondary, tertiary.
function buildThemePalette(options={}){
  const mode=options.mode==='light'?'light':'dark',light=mode==='light';
  const preset=normalizeThemePreset(options.preset),chosen=THEME_PRESETS[preset];
  const theme=THEME_TABLE.accents[options.theme]?options.theme:(options.theme==='custom'?'custom':chosen.accent);
  const placement=themePlacement(options.style),calm=placement==='neutral';
  const intensity=normalizeAccentStrength(options.strength)/100,cardFill=normalizeCardFill(options.cardFill);
  const table=theme==='custom'?null:THEME_TABLE.accents[theme][mode];
  const customHex=normalizeHexColor(options.custom)||normalizeHexColor(DEFAULT_CUSTOM_COLOR);
  const seedHex=table?table.accent:customHex;
  const secondHex=normalizeHexColor(options.secondary)||seedHex,thirdHex=normalizeHexColor(options.tertiary)||DEFAULT_TERTIARY_COLOR;
  const seed=hexToRgb(seedHex),second=hexToRgb(secondHex),third=hexToRgb(thirdHex);
  const p={...THEME_TABLE.base[mode],...chosen[mode]};
  const tint=(base,color,n)=>{const c=mixRgb(hexToRgb(base),color,n);return rgbToHex(c.r,c.g,c.b);};
  // Cards have their own colour role; tint from the neutral base so styles do not compound.
  p.card=cardFill==='accent'?tint(p.panel,second,intensity):p.panel;
  p['card-secondary']=p.card;
  p['evidence-card']=placement==='dual'&&cardFill==='accent'?tint(p.panel,third,intensity):p.card;
  if(placement==='tonal'||placement==='aurora'){
    p.panel=tint(p.panel,second,placement==='tonal'?intensity:intensity*.5);
    p.panel2=tint(p.panel2,second,placement==='tonal'?Math.min(.55,intensity+.05):intensity*.65);
    p.chrome=tint(p.chrome,seed,.08);p.sidebar=tint(p.sidebar,seed,.08);
  }
  p['secondary-soft']=tint(p.panel,second,placement==='dual'?intensity*.65:(light?.06:.10));
  p['accent-soft']=table&&preset==='slate'&&placement!=='tonal'&&placement!=='aurora'?table['accent-soft']:tint(p.panel,seed,.12);
  // Surfaces: strong tints must never make text or muted text unreadable.
  const darkInk={r:0,g:0,b:0},whiteInk={r:255,g:255,b:255},surfaceTarget=light?whiteInk:darkInk;
  const text=hexToRgb(p.text),muted=hexToRgb(p.muted);
  for(const key of THEME_SURFACE_ROLES){let s=hexToRgb(p[key]);for(let i=0;i<100&&(colorContrast(text,s)<THEME_AA.text||colorContrast(muted,s)<THEME_AA.text);i++)s=mixRgb(s,surfaceTarget,.08);p[key]=rgbToHex(s.r,s.g,s.b);}
  const surfaces=THEME_SURFACE_ROLES.map(k=>hexToRgb(p[k]));
  const fit=(rgb,list,min)=>{const c=readableColor(rgb,list,light,min);return rgbToHex(c.r,c.g,c.b);};
  const adjustments=[];
  const note=(role,from,to)=>{if(normalizeHexColor(from)!==normalizeHexColor(to))adjustments.push({role,from:normalizeHexColor(from),to,mode});};
  p.accent=fit(seed,surfaces,THEME_AA.text);if(theme==='custom')note('primary',seedHex,p.accent);
  // 0.6.2: the secondary colour only shows when an Advanced choice uses it, so only then is its adjustment reported.
  p.secondary=fit(second,surfaces,THEME_AA.text);if(!calm||cardFill==='accent')note('secondary',secondHex,p.secondary);
  p.tertiary=fit(third,surfaces,THEME_AA.text);if(placement==='dual')note('tertiary',thirdHex,p.tertiary);
  for(const k of ['good','warn','bad'])p[k]=fit(hexToRgb(p[k]),surfaces,THEME_AA.text);
  p['accent-text']=p.accent;p.focus=p.accent;p['accent-fill']=p.accent;p.progress=p.accent;
  p['accent-chip']=p['accent-soft'];p['surface-highlight']=p['accent-soft'];
  // Borders keep the exact chosen hue when it already reaches 3:1.
  const borderSurfaces=['bg','panel','panel2','control','card','card-secondary','evidence-card'].map(k=>hexToRgb(p[k]));
  p['accent-border']=fit(seed,borderSurfaces,THEME_AA.ui);if(theme==='custom')note('border',seedHex,p['accent-border']);
  p['control-border']=fit(hexToRgb(p['control-border']),['bg','panel','panel2','chrome','control','card','card-secondary','evidence-card'].map(k=>hexToRgb(p[k])),THEME_AA.ui);
  const accentRgb=hexToRgb(p.accent),ink=light?'#FFFFFF':'#111317';
  p['on-accent']=colorContrast(accentRgb,hexToRgb(ink))>=THEME_AA.text?ink:(colorContrast(accentRgb,darkInk)>=colorContrast(accentRgb,whiteInk)?'#000000':'#FFFFFF');
  p['on-accent-fill']=p['on-accent'];
  if(calm){
    // 0.6.2: the calm look. Card outlines are the neutral line, headings are text, and the top bar is a neutral
    // surface like the sidebar; the accent is left to selections, primary actions, links and focus.
    p['card-border']=p.line;p.heading=p.text;
    p.header=p.chrome;p['header-text']=p.text;p['header-muted']=p.muted;p['header-line']=p.line;
    p['header-control']=p.control;p['header-control-hover']=p['control-hover'];p['header-outline']=p['control-border'];
  }else{
    // Advanced placements keep the coloured look: accent outlines and headings, and an accent top bar with white text.
    p['card-border']=p['accent-border'];p.heading=p.accent;
    if(table){p.header=table.header;p['header-muted']=table['header-muted'];}
    else{
      // The header always carries white text, in both modes: darken the custom hue until it does.
      let h=mixRgb(seed,darkInk,.35);for(let i=0;i<100&&colorContrast(h,whiteInk)<5;i++)h=mixRgb(h,darkInk,.08);
      let hm=mixRgb(h,whiteInk,.8);for(let i=0;i<100&&colorContrast(hm,h)<THEME_AA.text;i++)hm=mixRgb(hm,whiteInk,.2);
      p.header=rgbToHex(h.r,h.g,h.b);p['header-muted']=rgbToHex(hm.r,hm.g,hm.b);
    }
    p['header-text']='#FFFFFF';
    const head=hexToRgb(p.header),shade=n=>{const c=mixRgb(head,n<0?darkInk:whiteInk,Math.abs(n));return rgbToHex(c.r,c.g,c.b);};
    p['header-line']=shade(-.25);p['header-control']=shade(-.2);p['header-control-hover']=shade(-.3);p['header-outline']=shade(.27);
  }
  return {vars:p,adjustments,mode,placement,theme,preset};
}
// Every rule result for a built palette (used by the contrast test and the Settings notice).
function themeContrastReport(vars){
  const out=[];
  for(const rule of THEME_CONTRAST_RULES)for(const role of rule.roles)for(const surface of rule.on){
    if(!vars[role]||!vars[surface])continue;out.push({role,surface,kind:rule.kind,min:rule.min,ratio:colorContrast(vars[role],vars[surface])});
  }
  return out;
}
// Compatibility wrapper for the 0.3.x signature: (style, accentRgb, secondaryRgb, strength, cardFill, tertiaryRgb[, mode]).
function appearancePalette(style,accent,secondary,strength=25,cardFill='accent',tertiary=secondary,mode){
  const hex=c=>c?rgbToHex(c.r,c.g,c.b):'';
  const m=mode||(normalizeThemeStyle(style)==='paper'?'light':'dark');
  return buildThemePalette({theme:'custom',custom:hex(accent),secondary:hex(secondary),tertiary:hex(tertiary),style,strength,cardFill,mode:m}).vars;
}

// 0.6.2: where each theme preference is kept in this browser (the same names as UI_PREF_LOCAL_KEYS in app.js;
// tests/ui_v062_theme_presets.js keeps the two in step). The pages without app.js (sign-in, setup, guest join,
// source WebView) and the first paint of the main page read them directly.
var THEME_LOCAL_KEYS={theme:'autosourcarr.theme',themePreset:'autosourcarr.themePreset',themeModel:'autosourcarr.themeModel',themeStyle:'autosourcarr.themeStyle',cardFill:'autosourcarr.cardFill',accentStrength:'autosourcarr.accentStrength',secondaryColor:'autosourcarr.secondaryColor',tertiaryColor:'autosourcarr.tertiaryColor',colorRolesVersion:'autosourcarr.colorRolesVersion',customColor:'autosourcarr_custom_color',colorMode:'autosourcarr.colorMode'};
function themeLocal(key){
  try{
    if(typeof readLocalUiPreference==='function')return readLocalUiPreference(key);
    const raw=THEME_LOCAL_KEYS[key]?localStorage.getItem(THEME_LOCAL_KEYS[key]):null;return raw===null?undefined:raw;
  }catch(_){return undefined;}
}
function themeStored(){const out={};for(const key of Object.keys(THEME_LOCAL_KEYS))out[key]=themeLocal(key);return out;}
function deviceColorMode(){try{return typeof matchMedia==='function'&&matchMedia('(prefers-color-scheme: light)').matches?'light':'dark';}catch(_){return 'dark';}}
// Stored mode; before 0.5.0 only the "paper" style was light and "graphite" was explicitly dark.
function storedColorMode(){const raw=themeLocal('colorMode');if(raw)return normalizeColorMode(raw);if(Number(themeLocal('themeModel'))>=THEME_MODEL)return 'auto';const style=themeLocal('themeStyle');return style==='paper'?'light':style==='graphite'?'dark':'auto';}
function resolveColorMode(pref){const v=normalizeColorMode(pref);return v==='auto'?deviceColorMode():v;}

function syncCustomColorInputs(hex){const q=s=>typeof document!=='undefined'?document.querySelector(s):null;const rgb=hexToRgb(hex)||hexToRgb(DEFAULT_CUSTOM_COLOR);const normalized=rgbToHex(rgb.r,rgb.g,rgb.b);if(q('#customThemePicker'))q('#customThemePicker').value=normalized;if(q('#customThemeHex'))q('#customThemeHex').value=normalized;if(q('#customThemeR'))q('#customThemeR').value=rgb.r;if(q('#customThemeG'))q('#customThemeG').value=rgb.g;if(q('#customThemeB'))q('#customThemeB').value=rgb.b;if(q('#customThemePreview'))q('#customThemePreview').style.background=normalized;return normalized;}
function clearCustomPalette(){}
function themeAdjustmentText(adjustments){
  if(!adjustments.length)return 'All colours meet WCAG AA contrast (text 4.5:1, borders and controls 3:1).';
  const names={primary:'Accent text',border:'Accent border',secondary:'Secondary text',tertiary:'Tertiary text'};
  return 'Adjusted to keep WCAG AA contrast in '+adjustments[0].mode+' mode: '+adjustments.map(a=>`${names[a.role]||a.role} ${a.from} → ${a.to}`).join(', ')+'.';
}
// Sets every colour role on <html> from the stored choice (plus `overrides`, same names as the stored keys).
// Needs no other script, so it also runs before the first paint and on the pages without app.js.
function paintTheme(overrides={}){
  const root=document.documentElement,pref=storedColorMode(),mode=resolveColorMode(pref);
  const choice=resolveThemeChoice({...themeStored(),...overrides});
  const result=buildThemePalette({...choice,mode});
  for(const [key,value] of Object.entries(result.vars))root.style.setProperty('--'+key,value);
  root.style.setProperty('--danger','var(--bad)');root.style.setProperty('--border','var(--line)');
  root.style.colorScheme=mode;root.dataset.colorMode=mode;root.dataset.colorModePreference=pref;
  root.dataset.theme=choice.theme;root.dataset.themePreset=result.preset;
  root.dataset.themeStyle=result.placement;root.dataset.riLight=String(mode==='light');root.dataset.cardFill=choice.cardFill;
  // The bar of the browser or of the installed app takes the colour of the top bar.
  try{const meta=typeof document.querySelector==='function'?document.querySelector('meta[name=theme-color]'):null;if(meta)meta.setAttribute('content',result.vars.header);}catch(_){}
  return {...result,pref,choice};
}
// The small previews in the theme picker are drawn with the theme's own roles (set as --t-* on each tile).
function themeTileColors(vars){return {bg:vars.bg,bar:vars.header,side:vars.sidebar,on:vars['sidebar-active'],card:vars.card,line:vars['card-border'],text:vars.text,muted:vars.muted,accent:vars['accent-fill']};}
function syncThemePresetTiles(result){
  document.querySelectorAll('.themePresetChoice[data-theme-preset]').forEach(b=>{
    const on=b.dataset.themePreset===result.preset;
    // The chosen tile shows what is on screen (accent override included); the others show their own accent.
    const vars=on?result.vars:buildThemePalette({preset:b.dataset.themePreset,mode:result.mode}).vars;
    for(const [key,value] of Object.entries(themeTileColors(vars)))b.style.setProperty('--t-'+key,value);
    b.classList.toggle('active',on);b.setAttribute('aria-checked',String(on));b.tabIndex=on?0:-1;
  });
}
function applyAppearancePalette(overrides={}){
  const result=paintTheme(overrides),{pref,mode,choice}=result;
  const q=s=>document.querySelector(s);
  const fillControl=q('#cardFill');if(fillControl)fillControl.value=choice.cardFill;
  const slider=q('#accentStrength'),label=q('#accentStrengthValue');if(slider)slider.value=String(choice.strength);if(label)label.textContent=choice.strength+'%';
  syncThemePresetTiles(result);
  document.querySelectorAll('.styleChoice[data-theme-style]').forEach(b=>{const on=b.dataset.themeStyle===result.placement;b.classList.toggle('active',on);b.setAttribute('aria-checked',String(on));});
  document.querySelectorAll('.colorModeChoice[data-color-mode]').forEach(b=>{const on=b.dataset.colorMode===pref;b.classList.toggle('active',on);b.setAttribute('aria-checked',String(on));});
  const deviceNote=q('#colorModeDeviceNote');if(deviceNote)deviceNote.textContent=pref==='auto'?`Following this device: ${mode}.`:`Always ${mode}.`;
  const toggle=q('#riThemeToggle');if(toggle){const next=mode==='light'?'dark':'light';toggle.setAttribute('aria-label',`Switch to ${next} mode`);toggle.title=`Switch to ${next} mode`;}
  const panel=q('#secondaryThemeControls');if(panel)panel.hidden=false;
  const thirdPanel=q('#tertiaryThemeControls');if(thirdPanel)thirdPanel.hidden=result.placement!=='dual';
  for(const id of ['#tertiaryThemePicker','#tertiaryThemeHex']){const el=q(id);if(el)el.value=choice.tertiary;}
  for(const id of ['#secondaryThemePicker','#secondaryThemeHex']){const el=q(id);if(el)el.value=choice.secondary;}
  const contrastNote=q('#themeContrastNote');if(contrastNote){contrastNote.textContent=themeAdjustmentText(result.adjustments);contrastNote.dataset.adjusted=String(result.adjustments.length>0);}
  return result;
}
// Applies an accent (one of the six or 'custom'); the ready-made theme and every other choice come from storage.
function applyTheme(theme,customColor){
  const name=UI_THEMES.has(String(theme||''))?String(theme):resolveThemeChoice(themeStored()).theme;
  writeLocalUiPreference('theme',name);
  const hex=normalizeHexColor(customColor||themeLocal('customColor'))||normalizeHexColor(DEFAULT_CUSTOM_COLOR);
  const result=applyAppearancePalette({theme:name,customColor:hex});
  document.querySelectorAll('.themeChoice').forEach(b=>{const active=b.dataset.theme===name;b.classList.toggle('active',active);b.setAttribute('aria-checked',String(active));});
  const customPanel=document.querySelector('#customThemeControls');if(customPanel)customPanel.hidden=false;
  syncCustomColorInputs(name==='custom'?hex:THEME_TABLE.accents[name].seed);
  const preview=document.querySelector('#customThemePreview');if(preview)preview.style.background=hex;
  return result;
}
function applyCustomPalette(value){
  const hex=syncCustomColorInputs(normalizeHexColor(value)||DEFAULT_CUSTOM_COLOR);
  writeLocalUiPreference('customColor',hex);
  applyAppearancePalette({theme:'custom',customColor:hex});
  return hex;
}
function storeThemeValues(pairs,save){for(const [key,value] of pairs){writeLocalUiPreference(key,value);if(save)queueUiPreferenceSave(key,value);}}
// A light or dark mode that 0.6.1 and older derived from the style ("paper", "graphite") is stored as a mode
// before the style is rewritten, so it does not get lost.
function keepLegacyColorMode(save){const pref=storedColorMode();if(!themeLocal('colorMode')&&pref!=='auto')storeThemeValues([['colorMode',pref]],save);}
// 0.6.2: the first accent or Advanced change after an upgrade stores the migrated choice (see resolveThemeChoice),
// so the change builds on what the user sees: the theme does not move when the accent it was derived from
// changes, and the placement and card tint of the old defaults do not come back.
function ensureThemeModel(save=true){
  if(Number(themeLocal('themeModel'))>=THEME_MODEL)return;
  const choice=resolveThemeChoice(themeStored());keepLegacyColorMode(save);
  storeThemeValues([['themePreset',choice.preset],['themeStyle','neutral'],['cardFill','neutral'],['themeModel',THEME_MODEL]],save);
}
// Picks a ready-made theme: its surfaces and its accent, with the Advanced choices back to the calm defaults.
function applyThemePreset(value,save=false){
  const id=normalizeThemePreset(value),accent=THEME_PRESETS[id].accent;keepLegacyColorMode(save);
  storeThemeValues([['themePreset',id],['theme',accent],['themeStyle','neutral'],['cardFill','neutral'],['themeModel',THEME_MODEL]],save);
  return applyTheme(accent,themeLocal('customColor'));
}
function applyThemeStyle(value,save=false){
  ensureThemeModel(save);
  const name=themePlacement(value);writeLocalUiPreference('themeStyle',name);
  applyTheme(themeLocal('theme'),themeLocal('customColor'));
  if(save)queueUiPreferenceSave('themeStyle',name);
}
// Mode: auto (device), dark or light. Picking a mode retires the legacy "paper" style.
function applyColorMode(value,save=false){
  const mode=normalizeColorMode(value);
  if(themeLocal('themeStyle')==='paper'){writeLocalUiPreference('themeStyle','neutral');if(save)queueUiPreferenceSave('themeStyle','neutral');}
  writeLocalUiPreference('colorMode',mode);
  applyTheme(themeLocal('theme'),themeLocal('customColor'));
  if(save)queueUiPreferenceSave('colorMode',mode);
  return mode;
}
function commitCustomThemeColor(hex){
  const normalized=normalizeHexColor(hex);if(!normalized){toast('Enter a valid HEX color such as #FF2D78');return false;}
  ensureThemeModel(true);applyCustomPalette(normalized);const result=applyTheme('custom',normalized);
  queueUiPreferenceSave('customColor',normalized);queueUiPreferenceSave('theme','custom');
  const changed=(result?.adjustments||[]).filter(a=>a.role==='primary'||a.role==='border');
  if(changed.length&&typeof toast==='function')toast(themeAdjustmentText(changed));
  return true;
}
function ensureColorRoles(){
  if(Number(themeLocal('colorRolesVersion'))>=2)return;
  const colors=migrateColorRoles({theme:themeLocal('theme'),customColor:themeLocal('customColor'),secondaryColor:themeLocal('secondaryColor')});
  for(const key of ['secondaryColor','tertiaryColor','colorRolesVersion']){writeLocalUiPreference(key,colors[key]);queueUiPreferenceSave(key,colors[key]);}
}
function commitSecondaryColor(value){
  const hex=normalizeHexColor(value);if(!hex){toast('Enter a valid secondary HEX color.');return;}
  ensureColorRoles();writeLocalUiPreference('secondaryColor',hex);const result=applyTheme(themeLocal('theme'),themeLocal('customColor'));queueUiPreferenceSave('secondaryColor',hex);
  const changed=(result?.adjustments||[]).filter(a=>a.role==='secondary');if(changed.length&&typeof toast==='function')toast(themeAdjustmentText(changed));
}
function commitTertiaryColor(value){
  const hex=normalizeHexColor(value);if(!hex){toast('Enter a valid tertiary HEX color.');return;}
  ensureColorRoles();writeLocalUiPreference('tertiaryColor',hex);const result=applyTheme(themeLocal('theme'),themeLocal('customColor'));queueUiPreferenceSave('tertiaryColor',hex);
  const changed=(result?.adjustments||[]).filter(a=>a.role==='tertiary');if(changed.length&&typeof toast==='function')toast(themeAdjustmentText(changed));
}
// Appearance controls owned by this module (called once from initializeWorkbench).
function bindThemeControls(){
  const q=s=>document.querySelector(s);
  for(const id of ['#tertiaryThemePicker','#tertiaryThemeHex'])q(id)?.addEventListener(id.endsWith('Picker')?'input':'change',event=>commitTertiaryColor(event.target.value));
  q('#accentStrength')?.addEventListener('input',event=>{const n=normalizeAccentStrength(event.target.value);writeLocalUiPreference('accentStrength',n);applyTheme(themeLocal('theme'),themeLocal('customColor'));queueUiPreferenceSave('accentStrength',n);});
  q('#cardFill')?.addEventListener('change',event=>{ensureThemeModel(true);const value=normalizeCardFill(event.target.value);writeLocalUiPreference('cardFill',value);applyTheme(themeLocal('theme'),themeLocal('customColor'));queueUiPreferenceSave('cardFill',value);});
  document.querySelectorAll('.styleChoice[data-theme-style]').forEach(b=>b.addEventListener('click',()=>applyThemeStyle(b.dataset.themeStyle,true)));
  document.querySelectorAll('.colorModeChoice[data-color-mode]').forEach(b=>b.addEventListener('click',()=>applyColorMode(b.dataset.colorMode,true)));
  // 0.6.2: the ready-made themes are one radio group: one tab stop, arrow keys (Home/End) move and choose.
  const tiles=[...document.querySelectorAll('.themePresetChoice[data-theme-preset]')];
  tiles.forEach(b=>b.addEventListener('click',()=>applyThemePreset(b.dataset.themePreset,true)));
  q('#themePresetPicker')?.addEventListener('keydown',event=>{
    const i=tiles.indexOf(document.activeElement);if(i<0)return;
    const next=event.key==='Home'?0:event.key==='End'?tiles.length-1:['ArrowRight','ArrowDown'].includes(event.key)?(i+1)%tiles.length:['ArrowLeft','ArrowUp'].includes(event.key)?(i-1+tiles.length)%tiles.length:-1;
    if(next<0)return;event.preventDefault();tiles[next].focus();tiles[next].click();
  });
  q('#customThemePicker')?.addEventListener('input',event=>commitCustomThemeColor(event.target.value));
  q('#secondaryThemePicker')?.addEventListener('input',event=>commitSecondaryColor(event.target.value));
  q('#secondaryThemeHex')?.addEventListener('change',event=>commitSecondaryColor(event.target.value));
}
// Runs as soon as this file loads (in <head>, before the page is drawn): paints the stored theme so no page
// shows the default colours first, and follows later device changes while the preference is "auto".
(function themeBootstrap(){
  if(typeof document==='undefined'||!document.documentElement||!document.documentElement.dataset)return;
  try{paintTheme();}
  catch(_){const mode=resolveColorMode(storedColorMode());document.documentElement.dataset.colorMode=mode;document.documentElement.dataset.riLight=String(mode==='light');document.documentElement.style.colorScheme=mode;}
  try{const media=matchMedia('(prefers-color-scheme: light)');const follow=()=>{if(storedColorMode()!=='auto')return;if(typeof writeLocalUiPreference==='function')applyTheme(themeLocal('theme'),themeLocal('customColor'));else paintTheme();};
    if(media.addEventListener)media.addEventListener('change',follow);else if(media.addListener)media.addListener(follow);}catch(_){}
})();
if(typeof module!=='undefined'&&module.exports)module.exports={THEME_TABLE,THEME_ACCENTS,THEME_PLACEMENTS,THEME_PRESETS,THEME_PRESET_IDS,THEME_LOCAL_KEYS,THEME_CONTRAST_RULES,THEME_SURFACE_ROLES,THEME_AA,buildThemePalette,themeContrastReport,appearancePalette,colorContrast,migrateColorRoles,resolveThemeChoice,legacyThemePreset,themePlacement,normalizeColorMode,readableColor,hexToRgb};
