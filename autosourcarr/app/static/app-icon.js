/* AutoSourcarr app icon picker (0.6.1): Settings -> Customization shows the icon sets as pictures to choose from,
   in place of the APP_ICON text box that 0.6.0 had among the application settings. APP_ICON is a setting of the
   whole instance (config.json, or the Compose variable APP_ICON until a choice is saved in the app), so only an
   admin can read or change it: for anyone else the panel stays hidden. A choice is saved at once and the icon of
   the open page (browser tab, home screen, sidebar logo) is swapped without a reload.
   Depends on apiV1 and toast (app.js) and on AutoSourcarrSetupSteps.ICON_SETS (setup-steps.js) only at call time. */
(function(global){
  'use strict';
  const FALLBACK=Object.freeze([['classic','Classic'],['gold','Gold gear'],['gear10','Blue gear']]);
  const sets=()=>global.AutoSourcarrSetupSteps?.ICON_SETS||FALLBACK;
  const known=value=>sets().some(([set])=>set===value)?value:'classic';
  const label=value=>sets().find(([set])=>set===known(value))[1];
  /* The picture of one set, whichever set is in use: the files themselves, not the /app-icon/ address of the chosen one. */
  const preview=set=>known(set)==='classic'?'/static/icons/app-icon-64.png':`/static/icons/${encodeURIComponent(known(set))}/app-icon-64.png`;
  /* The server writes the chosen set into every icon address of a page (?v=gold); the same form is used here. */
  const address=(current,set)=>String(current||'').split('?')[0]+'?v='+encodeURIComponent(known(set));
  function item(view){
    for(const group of view?.groups||[])for(const entry of group.items||[])if(entry.key==='APP_ICON')return entry;
    return null;
  }
  function note(entry){
    return entry?.overridden_by_environment
      ?'Set by the Compose variable APP_ICON. An icon you choose here is saved in this app and used instead.'
      :'Applies to everyone who uses this AutoSourcarr.';
  }
  function apply(set,doc=global.document){
    for(const node of doc.querySelectorAll('link[rel~=icon],link[rel=apple-touch-icon],link[rel=manifest],img.riAppIcon')){
      const name=node.tagName==='IMG'?'src':'href';
      node.setAttribute(name,address(node.getAttribute(name),set));
    }
  }

  const state={entry:null,saved:'classic',wanted:null,saving:false,loading:null};
  const $=id=>global.document.getElementById(id);
  function el(tag,attributes,...children){
    const node=global.document.createElement(tag);
    for(const [name,value] of Object.entries(attributes||{}))node.setAttribute(name,value);
    node.append(...children);
    return node;
  }
  function status(text){const node=$('appIconStatus');if(node)node.textContent=text;}
  function render(){
    const panel=$('appIconPanel'),host=$('appIconPicker');
    if(!panel||!host)return;
    panel.hidden=!state.entry;
    if(!state.entry)return;
    /* Native radio buttons: one tab stop, arrow keys move and choose, and a screen reader says "Gold gear, radio
       button, 2 of 3, checked" in the group "App icon". The pictures are decoration: the name is the label. */
    host.replaceChildren(...sets().map(([set,name])=>{
      const input=el('input',{type:'radio',name:'appIconSet',id:'appIcon_'+set,value:set,'data-testid':'app-icon-'+set});
      input.checked=set===state.saved;
      input.addEventListener('change',()=>{if(input.checked)choose(set);});
      return el('label',{class:'appIconChoice',for:'appIcon_'+set},el('img',{src:preview(set),width:'64',height:'64',alt:'',loading:'lazy'}),el('span',{class:'appIconName'},input,name));
    }));
    const hint=$('appIconNote');if(hint)hint.textContent=note(state.entry);
  }
  function mark(){
    for(const input of global.document.querySelectorAll('input[name=appIconSet]'))input.checked=input.value===state.saved;
    const hint=$('appIconNote');if(hint)hint.textContent=note(state.entry);
  }
  function load(){
    if(state.loading)return state.loading;
    const loading=(async()=>{
      try{const view=await global.apiV1().getSettings();state.entry=item(view);state.saved=known(state.entry?.value);}
      catch(_){state.entry=null;} // not an admin (or the settings cannot be read): no picker
      if(!state.saving)render();
    })();
    state.loading=loading;
    return loading.finally(()=>{if(state.loading===loading)state.loading=null;});
  }
  /* Saves the newest choice; a choice made while a save is under way (arrow keys held down) is saved after it. */
  async function choose(set){
    state.wanted=known(set);
    if(state.saving)return;
    state.saving=true;
    try{
      while(state.wanted&&state.wanted!==state.saved){
        const next=state.wanted,client=global.apiV1();
        status('Saving…');
        const view=await client.getSettings(); // the newest revision: another settings save may have happened since
        const result=await client.saveSettings({revision:view.revision,values:{APP_ICON:next}});
        state.saved=next;
        state.entry={...(item(view)||state.entry),value:next,overridden_by_environment:false,saved_in_app:true};
        apply(next);
        global.appIconSaved?.(result,next);
        status(`Saved: ${label(next)}.`);
      }
    }catch(error){
      status('Not saved: '+(error?.message||'the settings could not be saved')+'.');
      global.toast?.('App icon not saved: '+(error?.message||'unknown error'));
    }finally{state.saving=false;state.wanted=null;mark();}
  }
  global.AutoSourcarrAppIcon={sets,known,label,preview,address,item,note,apply,load,choose,render,state};
  if(typeof module!=='undefined'&&module.exports)module.exports=global.AutoSourcarrAppIcon;
})(typeof globalThis!=='undefined'?globalThis:this);
