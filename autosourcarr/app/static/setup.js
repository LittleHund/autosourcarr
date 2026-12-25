/* 0.6.0: the setup lives on its own page (/setup: setup.html, setup-page.js, setup-steps.js). In the app this file
   only decides when it shows: a fresh install goes there, and after an update that changed the setup a notice asks
   ("Go through setup" / "Not now"), never forces. "Run setup again" in Settings opens the same page. */
(()=>{
  'use strict';
  const $=selector=>document.querySelector(selector);
  const PROGRESS_KEY='autosourcarr.setup.progress',AFTER_KEY='autosourcarr.setup.after',COMPLETE_KEY='autosourcarr.setup.complete';
  const steps=()=>globalThis.AutoSourcarrSetupSteps;
  const setupApi=()=>AutoSourcarrApi.createClient({request:(path,options)=>api(path,{timeoutMs:2500,...options,cache:'no-store',noMutationRefresh:true,suppressClientError:true})});
  let asked=null,busy=false;
  const flag=(key,value)=>{try{if(value===undefined)return sessionStorage.getItem(key);if(value===null)sessionStorage.removeItem(key);else sessionStorage.setItem(key,value);}catch(_){}return null;};
  /* Opens the setup page from its first step, or at one step (a key of setup-steps.js such as "reader"). */
  function open(step=''){
    flag(PROGRESS_KEY,null);
    location.assign('/setup'+(step&&steps()?.step(step)?'#'+step:''));
  }
  function hideNotice(){
    const notice=$('#setupNotice');if(!notice||notice.hidden)return;
    const inside=notice.contains(document.activeElement);
    notice.hidden=true;asked=null;
    // Focus goes back to the page instead of being lost with the hidden notice.
    if(inside)($('#mainContent')||document.body).focus?.();
  }
  function showNotice(data){
    const notice=$('#setupNotice'),list=$('#setupNoticeChanges');if(!notice||!list)return;
    asked=data;
    list.replaceChildren(...steps().changeNotes(data.changes).map(note=>{const item=document.createElement('li');item.textContent=note;return item;}));
    $('#setupNoticeError').textContent='';
    notice.hidden=false;
  }
  async function notNow(){
    if(busy||!asked)return;
    const button=$('#setupNoticeLater'),revision=Number(asked.setup_revision);
    busy=true;button.disabled=true;$('#setupNoticeError').textContent='';
    try{await setupApi().dismissSetupNotice({revision},{timeoutMs:8000});hideNotice();}
    catch(error){$('#setupNoticeError').textContent='This could not be saved: '+error.message+' Try again; the notice shows again after a reload until it is saved.';}
    finally{busy=false;button.disabled=false;}
  }
  /* Reads the setup state once per page load. A failure never opens or hides anything: the app stays usable. */
  async function check(){
    let data;
    try{data=await setupApi().getSetup();}
    catch(_){return;} // guests and signed-out visitors may not read it; nothing to show them
    const decision=steps()?.decide(data)||'none';
    if(decision==='setup'){location.replace('/setup');await new Promise(()=>{});}
    flag(COMPLETE_KEY,'1');
    if(decision==='ask')showNotice(data);
    // The setup's "Your library" step can ask for the backup import to open afterwards.
    if(flag(AFTER_KEY)==='imports'){flag(AFTER_KEY,null);setTimeout(()=>{if(typeof switchTab==='function')switchTab('imports');},0);}
  }
  function initialize(){
    // A finished setup is remembered for this tab, so a reload does not wait for the answer again.
    const known=flag(COMPLETE_KEY)==='1',result=check();
    return known?undefined:result;
  }
  // Scripts load at the end of the page, so the controls exist.
  $('#runSetup')?.addEventListener('click',()=>{
    if(typeof settingsState!=='undefined'&&(settingsState.dirty||settingsState.saving)){toast('Save or discard your changes on this page first, then run setup.');return;}
    open();
  });
  $('#setupNoticeGo')?.addEventListener('click',()=>open());
  $('#setupNoticeLater')?.addEventListener('click',notNow);
  globalThis.AutoSourcarrSetup={initialize,open:()=>open(),openReaders:()=>open('reader'),
    // The repair AI settings left the setup; they are under Settings.
    openRepairAI:async()=>{
      if(typeof setSettingsSubtab==='function')setSettingsSubtab('configuration');
      if(typeof switchTab==='function')await switchTab('settings');
      const search=$('#settingsSearch');
      if(search){search.value='repair ai';search.dispatchEvent(new Event('input',{bubbles:true}));search.focus();}
      if(typeof toast==='function')toast('The repair AI settings are on this page.');
    },
    cancel:hideNotice};
})();
