// Phase 10 reader setup (READ-5) and installed-source downloads (READ-2).
// System -> Status -> Reader setup: per server slot, the two cards of reader-connect.js (0.6.1): a QR code + links that add
// AutoSourcarr's extension repository to Mihon, and a QR code + link that hands the slot's address and reader key to
// "AutoSourcarr (n)" through the "Connect Mihon" page (Mihon shows the server and saves after you confirm). The key box is for a key you already have (a key is shown once,
// when it is created under Settings -> Security, where the same cards appear).
// The key never leaves this page: the server does not store or return it; it only goes into the drawn code and link,
// in the URL fragment, which a browser never sends to a server.
(()=>{
  'use strict';
  const byId=id=>document.getElementById(id);
  const state={setup:null,loading:null};
  function element(tag,props={},children=[]){
    const node=document.createElement(tag);
    for(const [key,value] of Object.entries(props)){if(key==='text')node.textContent=value;else node.setAttribute(key,value);}
    for(const child of children)node.append(child);
    return node;
  }
  function render(){
    const setup=state.setup,codes=byId('readerSetupCodes'),status=byId('readerSetupStatus'),select=byId('readerSetupSlot');
    if(!setup||!codes)return;
    const slots=setup.slots||[];
    if(select.options.length!==slots.length){
      select.replaceChildren(...slots.map(slot=>element('option',{value:String(slot.slot),text:`Server ${slot.slot} (${slot.source_name})`})));
    }
    const slot=slots.find(row=>String(row.slot)===select.value)||slots[0];
    const extension=setup.extension||{};
    status.textContent=[extension.available?`Reader extension ${extension.version_name||''}, ${extension.slots} server slots${extension.signed_for_release?'':' (UNSIGNED-FOR-RELEASE build)'}`:'',...(setup.warnings||[])].filter(Boolean).join(' · ')||'Ready.';
    codes.replaceChildren();
    if(!setup.repository_url||!slot)return;
    const key=byId('readerSetupKey').value.trim();
    codes.append(window.AutoSourcarrReaderConnect.render(window.AutoSourcarrReaderConnect.model(setup,slot.slot,key,
      {noKeyNote:'Paste a reader key above to get this code. A new key (one per phone) is created under Settings → Security, where both codes are shown right away.'})));
  }
  async function load(){
    if(state.loading)return state.loading;
    const status=byId('readerSetupStatus');status.textContent='Loading reader setup…';
    state.loading=(async()=>{
      try{state.setup=await api('/api/v1/reader-extension/setup',{timeoutMs:10000,suppressClientError:true,noMutationRefresh:true});render();}
      catch(error){status.textContent='Reader setup could not be loaded: '+error.message;}
      finally{state.loading=null;}
    })();
    return state.loading;
  }
  // READ-2: APK and JAR downloads for installed sources (Sources -> Installed); resolved by the server at request time.
  function escapeAttribute(value){return String(value).replace(/[&<>"']/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'})[c]);}
  window.readerExtensionDownloads=ext=>{
    if(!ext||!ext.isInstalled||!/^[A-Za-z0-9._]{1,200}$/.test(ext.pkgName||''))return '';
    const pkg=escapeAttribute(ext.pkgName);
    return `<button type="button" class="sourceExtensionDownload" data-package="${pkg}" data-kind="apk" onclick="downloadSourceExtension(this)">APK</button><button type="button" class="sourceExtensionDownload" data-package="${pkg}" data-kind="jar" onclick="downloadSourceExtension(this)">JAR</button>`;
  };
  window.downloadSourceExtension=async button=>{
    const pkg=button.dataset.package,kind=button.dataset.kind;if(button.disabled||!pkg||!['apk','jar'].includes(kind))return;
    button.disabled=true;const label=button.textContent;button.textContent='…';
    try{
      const blob=await api(`/api/v1/source-extensions/${encodeURIComponent(pkg)}/${kind}`,{responseType:'blob',cache:'no-store',timeoutMs:120000,noMutationRefresh:true});
      if(!blob||!blob.size)throw new Error('No file returned');
      downloadBlob(blob,`${pkg}.${kind}`);
    }catch(error){button.title=error.message;button.textContent='Failed';setTimeout(()=>{button.textContent=label;},2500);return;}
    finally{button.disabled=false;}
    button.textContent=label;
  };
  const STYLE='.sourceExtensionDownload{min-width:3.5em}';
  document.addEventListener('DOMContentLoaded',()=>{
    const panel=byId('readerSetupPanel');if(!panel)return;
    document.head.append(element('style',{text:STYLE}));
    panel.addEventListener('toggle',()=>{if(panel.open)load();});
    byId('readerSetupSlot').addEventListener('change',render);
    byId('readerSetupKey').addEventListener('input',render);
    byId('readerSetupRefresh').addEventListener('click',()=>{state.setup=null;load();});
  });
  window.loadReaderSetup=load;
})();
