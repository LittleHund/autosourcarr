/* 0.6.0 first-boot setup: the step list and its rules, without any page code so node can test it
   (autosourcarr/tests/ui_first_boot_setup.js). setup-page.js draws the steps; setup.js (in the app) shows the notice
   after an update. Nothing here touches the document or the network. */
(function(global){
  'use strict';
  // Order decided by the owner. action = what the main button does; skip = the step may be skipped.
  const STEPS=Object.freeze([
    {key:'welcome',title:'Welcome',short:'Welcome',icon:'👋',lead:'A few short steps and AutoSourcarr is ready.',action:'Start setup',skip:false},
    {key:'owner',title:'Owner account',short:'Owner account',icon:'👤',lead:'The owner is the first admin and manages accounts and keys.',action:'Create account',skip:false},
    {key:'reach',title:'How you reach the app',short:'Address',icon:'🌐',lead:'The address your phone and browser use to open AutoSourcarr.',action:'Save address',skip:true},
    {key:'sources',title:'Sources',short:'Sources',icon:'🧩',lead:'Sources are the websites AutoSourcarr reads manga from. They come as extensions from a repository.',action:'Add sources',skip:true},
    {key:'reader',title:'Reader app',short:'Reader app',icon:'📱',lead:'Read your catalogue in Mihon on your phone.',action:'Create reader key',skip:true},
    {key:'library',title:'Your library',short:'Your library',icon:'📚',lead:'Bring in what you already read. Both ways are optional.',action:'Connect Suwayomi',skip:true},
    {key:'metadata',title:'Metadata providers',short:'Metadata',icon:'🏷️',lead:'These sites help tell titles apart and add covers and authors.',action:'Save providers',skip:true},
    {key:'icon',title:'App icon',short:'App icon',icon:'🎨',lead:'Choose the icon for the browser tab and your home screen.',action:'Use this icon',skip:true},
    {key:'finish',title:'Finish',short:'Finish',icon:'✅',lead:'Here is what was set up.',action:'Open AutoSourcarr',skip:false}
  ].map(Object.freeze));
  /* 0.6.1: no provider list here. The Metadata providers step reads it from the server (providers() below).
     The icon names and pictures are the page's own (the server knows the set names only); iconSets() follows the
     server's list of allowed values, and Settings -> Customization (app-icon.js) reads the same names from here. */
  const ICON_SETS=Object.freeze([['classic','Classic'],['gold','Gold gear'],['gear10','Blue gear']]);
  const ICON_FILES=Object.freeze(['favicon.ico','app-icon-32.png','app-icon-64.png','app-icon-192.png','app-icon-512.png','app-icon-maskable-512.png']);
  const KEIYOUSHI='https://github.com/keiyoushi/extensions/raw/repo/index.pb';
  /* 0.6.0: well-known general sources offered first in the Sources step, by package name. A name can have moved to a
     new package (Comick), so each entry lists its candidates; whatever the loaded list does not have is left out. */
  const SUGGESTED_LIMIT=8;
  const SUGGESTED=Object.freeze([
    ['eu.kanade.tachiyomi.extension.all.mangadex'],
    ['eu.kanade.tachiyomi.extension.all.comickfun','eu.kanade.tachiyomi.extension.all.comicklive','eu.kanade.tachiyomi.extension.en.comickfan'],
    ['eu.kanade.tachiyomi.extension.all.mangaplus'],
    ['eu.kanade.tachiyomi.extension.en.weebcentral'],
    ['eu.kanade.tachiyomi.extension.en.asurascans'],
    ['eu.kanade.tachiyomi.extension.all.batoto'],
    ['eu.kanade.tachiyomi.extension.all.mangafire'],
    ['eu.kanade.tachiyomi.extension.all.webtoons'],
    ['eu.kanade.tachiyomi.extension.all.mangapark'],
    ['eu.kanade.tachiyomi.extension.en.flamecomics']
  ].map(Object.freeze));

  /* 0.6.1: the metadata providers the step offers, from the answer of GET /api/v1/connections: every connection type
     of the group "Metadata providers" that can be switched on without typing anything (no required field), with the
     server's label and purpose and its real state. groupOf is the grouping of the Connections page (connections.js),
     so both screens show the same providers. chosen = the owner saved it (or older settings set it); a provider that
     is only on by default (the server lists it as a connection with source "default") is not a choice yet. */
  function providers(data,groupOf){
    if(typeof groupOf!=='function')return [];
    const connections=Array.isArray(data?.connections)?data.connections:[];
    return (Array.isArray(data?.types)?data.types:[])
      .filter(type=>type&&typeof type.type==='string'&&type.type&&groupOf(type)==='metadata'&&!(Array.isArray(type.fields)?type.fields:[]).some(field=>field?.required))
      .map(type=>{
        const connection=connections.find(item=>item?.type===type.type)||null;
        return {type:type.type,label:String(type.label||type.type),purpose:String(type.purpose||''),connection,enabled:!!connection?.enabled,
          locked:!!connection&&connection.editable===false,chosen:!!connection&&connection.source!=='default'};
      });
  }
  /* 0.6.1: the icon sets to offer: the server's allowed values of APP_ICON when it sent them (a set this page has no
     name for shows under its own name), else the list above. */
  function iconSets(choices){
    const values=(Array.isArray(choices)?choices:[]).map(value=>String(value||'')).filter(Boolean);
    return values.length?values.map(value=>ICON_SETS.find(([set])=>set===value)||[value,value]):ICON_SETS;
  }
  /* 0.6.1: a random secret for the proxy header: letters and digits only, so it can be pasted between double quotes
     in a proxy configuration. Bytes that would favour some characters are thrown away. */
  const SECRET_ALPHABET='ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789';
  function randomSecret(crypto,length=32){
    if(typeof crypto?.getRandomValues!=='function')return '';
    let text='';
    while(text.length<length){
      const bytes=crypto.getRandomValues(new Uint8Array(length*2));
      for(const byte of bytes)if(byte<248&&text.length<length)text+=SECRET_ALPHABET[byte%62];
    }
    return text;
  }
  /* The exact line for Nginx Proxy Manager's Advanced tab (the header name is fixed by the server). */
  const proxySecretLine=secret=>`proxy_set_header X-AutoSourcarr-Proxy-Secret "${secret}";`;

  const index=key=>STEPS.findIndex(step=>step.key===key);
  const step=key=>STEPS[index(key)]||null;
  const count=value=>Math.max(0,Number(value)||0);
  const plural=(number,one,many)=>`${number} ${number===1?one:many||one+'s'}`;
  const isKeiyoushi=url=>/^https:\/\/(?:github\.com|raw\.githubusercontent\.com)\/keiyoushi\/extensions\//i.test(String(url||''));

  /* 0.6.0: the suggested extensions that the loaded list really has, in the order above, at most eight. */
  function suggested(extensions){
    const byPackage=new Map();
    for(const item of Array.isArray(extensions)?extensions:[])if(item&&typeof item.pkgName==='string'&&!byPackage.has(item.pkgName))byPackage.set(item.pkgName,item);
    const found=[];
    for(const packages of SUGGESTED){
      const item=packages.map(name=>byPackage.get(name)).find(Boolean);
      if(item&&found.length<SUGGESTED_LIMIT)found.push(item);
    }
    return found;
  }
  /* 0.6.0: whether the repository index marks an extension as adult (field contentWarning of the extension list).
     Same rule as the app's index reader: in an index.pb the values 2 and 3, in the older index.min.json any value
     that is not 0. A main Suwayomi answers with a word instead (SAFE, MIXED, NSFW). */
  function adult(item){
    const raw=item?.contentWarning;
    if(raw===undefined||raw===null||raw===''||raw===false)return false;
    if(raw===true)return true;
    const number=Number(raw);
    if(Number.isFinite(number))return /\.pb(?:[?#]|$)/i.test(String(item.storeIndexUrl||''))?number===2||number===3:number!==0;
    return !['SAFE','UNKNOWN','NONE'].includes(String(raw).toUpperCase());
  }

  /* The owner step is the only one that can block: while no owner exists nothing behind it can work. */
  function ownerMissing(state){return !!state?.auth?.setup_required;}
  function signedIn(state){return !!state?.auth?.signed_in;}
  /* 0.6.0: external sign-in with nobody bound as owner (AUTH_OWNER_EXTERNAL_USER is not set or names nobody yet).
     The setup cannot create that owner, so the step explains what to set and lets the admin go on. */
  function ownerUnbound(state){const auth=state?.auth||{};return auth.method==='external'&&!!auth.signed_in&&auth.owner_bound===false;}
  function canSkip(key,state){
    const item=step(key);if(!item||!item.skip)return false;
    return !ownerMissing(state);
  }
  /* The furthest step that may be opened: Welcome and Owner account until an owner exists and is signed in. */
  function lastReachable(state){return ownerMissing(state)||!signedIn(state)?index('owner'):STEPS.length-1;}

  function setting(state,key){return state?.settings?.[key]||null;}
  function fromEnvironment(item,key){return item?.environment?` It is set by the environment variable ${key}.`:'';}

  /* Whether a step is already satisfied by what the instance has, with the one line the step shows for it.
     A value that comes from an environment variable counts: it is shown as done and is not asked again. */
  function already(key,state){
    const none={done:false,line:''};
    if(!state)return none;
    if(key==='owner'){
      const auth=state.auth||{};
      if(auth.setup_required||!auth.signed_in)return none;
      const who=auth.user?`You are signed in as ${auth.user}${auth.role?` (${auth.role})`:''}.`:'You are signed in.';
      // The owner's name is told to admins only (GET /api/v1/auth/status); others read where it comes from.
      const other=auth.role!=='owner'&&auth.owner?String(auth.owner):'';
      if(auth.method==='external'){
        if(ownerUnbound(state))return none;
        const owner=auth.role==='owner'?'AUTH_OWNER_EXTERNAL_USER names you as the owner.':other?`The owner is ${other}, the account named in AUTH_OWNER_EXTERNAL_USER.`:'The owner is the account named in AUTH_OWNER_EXTERNAL_USER.';
        return {done:true,line:`${who} ${owner} Your sign-in portal checks who you are (AUTH_METHOD is external), so AutoSourcarr keeps no password.`};
      }
      if(auth.method==='basic')return {done:true,line:`${who}${other?` The owner account is ${other}.`:''} The browser's sign-in window asks for the account (AUTH_METHOD is basic).`};
      return {done:true,line:`${other?`The owner account is ${other}.`:'The owner account already exists.'} ${who}`};
    }
    if(key==='reach'){
      const item=setting(state,'AUTOSOURCARR_PUBLIC_URL');
      // The built-in default is not the owner's choice: only a saved value or an environment variable counts.
      if(!item?.value||!(item.environment||item.saved))return none;
      return {done:true,line:`Already set: ${item.value}.${fromEnvironment(item,'AUTOSOURCARR_PUBLIC_URL')}`};
    }
    if(key==='sources'){
      const repositories=count(state.repositories?.length),installed=count(state.installed);
      if(!repositories||!installed)return none;
      return {done:true,line:`Already set: ${plural(repositories,'repository','repositories')} and ${plural(installed,'installed extension')}.`};
    }
    if(key==='reader'){
      const keys=count(state.readerKeys);
      if(keys)return {done:true,line:`Already set: ${plural(keys,'reader key')}. Create another one for each extra phone.`};
      // The 0.5.x single reader key is a setting, so it can come from an environment variable.
      const token=setting(state,'AUTOSOURCARR_READER_API_TOKEN');
      return token?.set?{done:true,line:`Already set: a reader key is saved.${fromEnvironment(token,'AUTOSOURCARR_READER_API_TOKEN')}`}:none;
    }
    if(key==='library'){
      if(state.suwayomi)return {done:true,line:`Already set: your main Suwayomi is connected${state.suwayomi.url?` (${state.suwayomi.url})`:''}.${state.suwayomi.environment?' It is set by the environment variable MAIN_SUWAYOMI_URL.':''}`};
      const imports=count(state.imports);
      return imports?{done:true,line:`Already set: ${plural(imports,'backup import')} on this instance.`}:none;
    }
    if(key==='metadata'){
      // 0.6.1: the providers that are on by default are nobody's choice: only a saved switch counts (as for the address).
      const list=Array.isArray(state.providers)?state.providers:[];
      if(!list.some(item=>item.chosen))return none;
      const on=list.filter(item=>item.enabled).map(item=>item.label);
      return {done:true,line:on.length?`Already set: ${on.join(', ')} ${on.length===1?'is':'are'} on.`:'Already set: every provider is off.'};
    }
    if(key==='icon'){
      const item=setting(state,'APP_ICON');
      if(!item||!(item.environment||item.saved))return none;
      const label=iconSets(item.choices).find(([value])=>value===item.value)?.[1]||item.value;
      return {done:true,line:`Already set: ${label}.${fromEnvironment(item,'APP_ICON')}`};
    }
    return none;
  }

  /* The main button is named after what it does; a step that is already done and untouched just continues. */
  function mainLabel(key,state,view={}){
    const item=step(key);if(!item)return 'Continue';
    if(key==='welcome'||key==='finish')return item.action;
    // Nothing to create here: the owner comes from AUTH_OWNER_EXTERNAL_USER.
    if(key==='owner'&&ownerUnbound(state))return 'Continue';
    if(view.acted&&!view.dirty)return 'Continue';
    if(already(key,state).done&&!view.dirty)return 'Continue';
    return item.action;
  }
  function progress(position){
    const number=Math.min(STEPS.length,Math.max(1,position+1));
    return {text:`Step ${number} of ${STEPS.length}`,percent:Math.round(number/STEPS.length*100)};
  }
  /* One line per step for Finish: what was done here, what was already there, or a Skipped mark.
     results[key] = {status:'done',text} from this run; a step nobody acted on is Skipped unless it was already set. */
  function summary(results,state){
    return STEPS.filter(item=>item.key!=='welcome'&&item.key!=='finish').map(item=>{
      const result=results?.[item.key];
      if(result?.status==='done')return {key:item.key,title:item.title,status:'done',text:result.text||'Done.'};
      const existing=already(item.key,state);
      if(existing.done)return {key:item.key,title:item.title,status:'already',text:existing.line};
      // 0.6.0: an owner that is not bound yet is not something the owner chose to skip.
      if(item.key==='owner'&&ownerUnbound(state))return {key:item.key,title:item.title,status:'missing',text:'No owner is bound yet. Set the environment variable AUTH_OWNER_EXTERNAL_USER to the owner\'s user name at your sign-in portal, then restart AutoSourcarr.'};
      return {key:item.key,title:item.title,status:'skipped',text:'Skipped. You can do this later in Settings.'};
    });
  }
  /* The notice after an update: a flat list of what changed, oldest first. */
  function changeNotes(changes){
    const notes=[];
    for(const change of Array.isArray(changes)?changes:[])for(const note of Array.isArray(change?.notes)?change.notes:[])if(typeof note==='string'&&note.trim())notes.push(note.trim());
    return notes;
  }
  /* What the app does with GET /api/v1/setup: open the full page on a fresh install, ask after an update, else nothing. */
  function decide(data){
    if(!data||typeof data!=='object')return 'none';
    if(data.fresh===true)return 'setup';
    if(data.ask===true&&changeNotes(data.changes).length)return 'ask';
    return 'none';
  }
  function validPassword(password,confirm){
    if(!password)return 'Enter a password.';
    if(String(password).length<8)return 'Use at least 8 characters.';
    if(password!==confirm)return 'The two passwords are not the same.';
    return '';
  }
  /* An address the owner typed: http or https, no sign-in part; returns '' or what to fix. Empty is allowed (not set). */
  function addressProblem(value){
    const text=String(value||'').trim();if(!text)return '';
    let parsed;try{parsed=new URL(text);}catch(_){return 'Enter a full address that starts with http:// or https://.';}
    if(!['http:','https:'].includes(parsed.protocol))return 'The address must start with http:// or https://.';
    if(parsed.username||parsed.password)return 'Leave the user name and password out of the address.';
    return '';
  }
  const loopback=address=>/^(127\.|::1$|localhost$)/i.test(String(address||''));

  global.AutoSourcarrSetupSteps={STEPS,providers,iconSets,randomSecret,proxySecretLine,ICON_SETS,ICON_FILES,KEIYOUSHI,SUGGESTED,suggested,adult,ownerUnbound,index,step,canSkip,lastReachable,already,mainLabel,progress,summary,changeNotes,decide,validPassword,addressProblem,isKeiyoushi,loopback,plural};
})(typeof globalThis!=='undefined'?globalThis:this);
