/* 0.6.0 first-boot setup, the page (setup.html). One step at a time: a card with the step's fields, Back, Skip and
   one main button named after what it does. The rules (order, skipping, "already set", the summary) live in
   setup-steps.js. Every text from the server or the owner is put on the page as text, never as HTML.
   Nothing secret is stored in the browser: a new reader key and passwords stay in memory until the step is left. */
(()=>{
  'use strict';
  const S=globalThis.AutoSourcarrSetupSteps;
  const $=id=>document.getElementById(id);
  const PROGRESS_KEY='autosourcarr.setup.progress',AFTER_KEY='autosourcarr.setup.after',COMPLETE_KEY='autosourcarr.setup.complete';
  const state={auth:null,setup:null,settings:{},settingsRevision:'',repositories:[],repositoryRevision:'',installed:0,extensions:null,
    readerKeys:0,suwayomi:null,imports:0,providers:{},connections:null,problems:{}};
  let position=0,results={},view={dirty:false,acted:false,label:''},busy=false,after='',restart=false,completed=false,action=null,edited=null,drawn=0;

  /* ---- requests ---- */
  async function request(path,options={}){
    const controller=new AbortController(),timer=setTimeout(()=>controller.abort(),options.timeoutMs||20000);
    const headers={Accept:'application/json'};
    if(options.body!==undefined)headers['Content-Type']='application/json';
    // The app's saved admin token (token-only access) is read, never written, here.
    let token='';try{token=localStorage.getItem('sc_admin_token')||'';}catch(_){}
    if(token)headers['X-Admin-Token']=token;
    let response,text='';
    try{
      response=await fetch(path,{method:options.method||'GET',headers,body:options.body,credentials:'same-origin',cache:'no-store',signal:controller.signal});
      text=await response.text();
    }catch(error){
      throw new Error(error?.name==='AbortError'?'AutoSourcarr did not answer in time. Check that it is running, then try again.':'AutoSourcarr could not be reached. Check your connection, then try again.');
    }finally{clearTimeout(timer);}
    let data=null;if(text){try{data=JSON.parse(text);}catch(_){data=null;}}
    if(!response.ok){
      const failure=new Error(typeof data?.detail==='string'&&data.detail?data.detail:`The request failed (HTTP ${response.status}).`);
      failure.status=response.status;failure.login=typeof data?.login==='string'&&data.login.startsWith('/')?data.login:'';
      throw failure;
    }
    return data;
  }
  const client=globalThis.AutoSourcarrApi.createClient({request});

  /* ---- small DOM helpers: text only ---- */
  function el(tag,props={},...children){
    const node=document.createElement(tag);
    for(const [key,value] of Object.entries(props)){
      if(value===undefined||value===null||value===false)continue;
      if(key==='text')node.textContent=String(value);
      else if(key==='on')for(const [event,handler] of Object.entries(value))node.addEventListener(event,handler);
      else if(value===true)node.setAttribute(key,'');
      else node.setAttribute(key,String(value));
    }
    for(const child of children.flat())if(child!==null&&child!==undefined&&child!==false)node.append(child);
    return node;
  }
  const p=(text,className)=>el('p',{text,class:className});
  function field(id,label,attributes={},hint=''){
    const input=el('input',{id,type:'text',...attributes,'aria-describedby':hint?id+'Hint':undefined});
    return el('div',{class:'setupField'},el('label',{for:id,text:label}),input,hint?el('span',{id:id+'Hint',class:'setupHint',text:hint}):null);
  }
  function check(id,label,checked,hint='',disabled=false){
    const input=el('input',{id,type:'checkbox',checked:!!checked,disabled:!!disabled,'aria-describedby':hint?id+'Hint':undefined});
    input.checked=!!checked;
    return el('div',{class:'setupCheck'},input,el('label',{for:id},label,hint?el('span',{id:id+'Hint',class:'setupHint',text:hint}):null));
  }
  const value=id=>String($(id)?.value??'').trim();
  function error(message,link){
    const target=$('setupError');target.replaceChildren();
    if(!message)return;
    target.append(document.createTextNode(message));
    if(link)target.append(' ',el('a',{href:link.href,text:link.text}));
  }
  /* A failed request says what happened and what to do next; signing in again is offered when that is the reason. */
  function fail(problem,next=''){
    if(problem?.status===401){
      error('You are signed out, so nothing was changed.',{href:(problem.login||'/login')+'?next=%2Fsetup',text:'Sign in again'});
      return;
    }
    if(problem?.status===403){error((problem.message||'This account may not do that.')+' Sign in as the owner or an admin to continue.');return;}
    error([String(problem?.message||problem||'Something went wrong.'),next].filter(Boolean).join(' '));
  }
  function setBusy(on){
    busy=on;$('setupForm').setAttribute('aria-busy',on?'true':'false');
    for(const id of ['setupBack','setupSkip','setupNext'])$(id).disabled=on;
  }
  function uuid(){return globalThis.crypto?.randomUUID?.()||'xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx'.replace(/[xy]/g,c=>{const r=Math.random()*16|0;return(c==='x'?r:(r&3|8)).toString(16);});}

  /* ---- what the instance already has ---- */
  function pickSettings(overview){
    const wanted=['AUTOSOURCARR_PUBLIC_URL','AUTH_TRUSTED_PROXIES','APP_ICON','AUTOSOURCARR_READER_API_TOKEN','MAIN_SUWAYOMI_URL'];
    const picked={};
    for(const group of overview?.groups||[])for(const item of group.items||[])if(wanted.includes(item.key))
      picked[item.key]={value:item.secret?'':String(item.value??''),set:!!item.is_set,environment:!!item.overridden_by_environment,saved:!!item.saved_in_app};
    state.settings=picked;state.settingsRevision=String(overview?.revision||'');
  }
  function pickConnections(data){
    state.connections=data;const list=Array.isArray(data?.connections)?data.connections:[];
    const main=list.find(item=>item.type==='suwayomi');
    state.suwayomi=main?{url:typeof main.values?.url==='string'?main.values.url:'',environment:main.source==='settings'&&!!state.settings.MAIN_SUWAYOMI_URL?.environment}:null;
    state.providers={};
    for(const [type] of S.PROVIDERS){const found=list.find(item=>item.type===type);if(found)state.providers[type]=!!found.enabled;}
  }
  const loaders={
    setup:async()=>{state.setup=await client.getSetup();},
    settings:async()=>{pickSettings(await client.getSettings());},
    repositories:async()=>{const data=await client.getSourceRepositories();state.repositories=(data?.repositories||[]).map(item=>String(item?.url||'')).filter(Boolean);state.repositoryRevision=String(data?.revision||'');},
    keys:async()=>{const data=await client.getKeys();state.readerKeys=(data?.keys||[]).filter(key=>key?.kind==='reader'&&!key.revoked).length;},
    connections:async()=>{pickConnections(await client.getConnections());},
    imports:async()=>{const data=await client.listImportRuns();state.imports=Array.isArray(data?.runs)?data.runs.length:0;}
  };
  async function load(...names){
    await Promise.all(names.map(async name=>{
      try{await loaders[name]();delete state.problems[name];}
      catch(problem){state.problems[name]=problem;}
    }));
    // Connections name where the Suwayomi address comes from, which the settings know.
    if(names.includes('settings')&&state.connections)pickConnections(state.connections);
  }
  async function loadExtensions(refresh=false){
    const data=await request('/api/v1/source-extensions'+(refresh?'?refresh=true':''),{timeoutMs:90000});
    state.extensions=Array.isArray(data?.extensions)?data.extensions:[];
    state.installed=state.extensions.filter(item=>item?.isInstalled).length;
    return state.extensions;
  }
  async function loadFacts(){
    await load('setup','settings','repositories','keys','connections','imports');
    // The extension list can take a while (the sources engine may still be starting): it never holds the page.
    loadExtensions().then(()=>{drawSide();drawButtons();}).catch(()=>{});
  }
  /* A step whose own data could not be loaded says so and offers to try again. */
  function problemNote(names){
    const failed=names.filter(name=>state.problems[name]);if(!failed.length)return null;
    const first=state.problems[failed[0]];
    const retry=el('button',{type:'button',text:'Try again',on:{click:async()=>{retry.disabled=true;await load(...failed);draw(false);}}});
    const hint=first?.status===401?' You are signed out: sign in again.':first?.status===403?' This account may not see it: sign in as the owner or an admin.':'';
    return el('div',{class:'setupNote',role:'status'},p('What is already set could not be loaded: '+String(first?.message||'unknown problem')+hint),retry);
  }

  /* ---- progress kept for a reload (no secrets: step number and the summary lines) ---- */
  function remember(){
    // Kept for this run of this instance only; without an instance id (not signed in yet) nothing is kept.
    const instance=String(state.setup?.instance_id||'');
    if(!instance)return;
    try{sessionStorage.setItem(PROGRESS_KEY,JSON.stringify({instance,position,results,after,restart}));}catch(_){}
  }
  function forget(){try{sessionStorage.removeItem(PROGRESS_KEY);}catch(_){}}
  function restore(){
    let saved=null;try{saved=JSON.parse(sessionStorage.getItem(PROGRESS_KEY)||'null');}catch(_){saved=null;}
    if(!saved||typeof saved!=='object')return;
    // Progress of another instance on this address (a reinstall, a second container), or of any instance when this
    // one is new and has no owner, is not ours: drop it and start at Welcome.
    const instance=String(state.setup?.instance_id||'');
    if(state.auth?.setup_required||!instance||saved.instance!==instance){forget();return;}
    if(Number.isInteger(saved.position))position=saved.position;
    if(saved.results&&typeof saved.results==='object'){
      for(const [key,item] of Object.entries(saved.results))if(S.step(key)&&item?.status==='done'&&typeof item.text==='string')results[key]={status:'done',text:item.text.slice(0,400)};
    }
    after=saved.after==='imports'?'imports':'';restart=saved.restart===true;
  }
  const current=()=>S.STEPS[position];
  const done=(key,text)=>{results[key]={status:'done',text};};

  /* ---- the frame ---- */
  function drawSide(){
    const progress=S.progress(position);
    $('setupProgressText').textContent=progress.text;
    $('setupBar').setAttribute('aria-valuenow',String(position+1));$('setupBar').setAttribute('aria-valuemax',String(S.STEPS.length));
    $('setupBar').setAttribute('aria-valuetext',`${progress.text}: ${current().title}`);
    $('setupBarFill').style.width=progress.percent+'%';
    $('setupSteps').replaceChildren(...S.STEPS.map((step,index)=>{
      const finished=index<position&&(results[step.key]?.status==='done'||S.already(step.key,state).done||step.key==='welcome');
      // 0.6.0: a step that was passed without doing it gets its own mark (a dash in a dashed circle, as on Finish),
      // not its number; the words are in the button's label, the mark itself is decoration.
      const passed=index<position&&!finished,unbound=passed&&step.key==='owner'&&S.ownerUnbound(state);
      const mark=el('span',{class:'setupStepMark','data-state':index===position?'current':finished?'done':passed?'skipped':'open','aria-hidden':'true',text:finished?'✓':passed?'–':String(index+1)});
      const label=step.short+(finished?' (done)':unbound?' (not set)':passed?' (skipped)':'');
      if(index<position)return el('li',{},el('button',{type:'button','aria-label':'Go back to '+label,on:{click:()=>{if(!busy)go(index);}}},mark,document.createTextNode(step.short)));
      return el('li',{},el('span',{class:'setupStepName','aria-current':index===position?'step':undefined},mark,document.createTextNode(step.short)));
    }));
    // Leaving is offered once setup was finished before; a first run ends with Finish.
    $('setupLeave').hidden=!(state.setup&&state.setup.fresh===false);
  }
  function drawButtons(){
    const step=current();
    $('setupBack').hidden=position===0;
    $('setupSkip').hidden=!S.canSkip(step.key,state);
    $('setupNext').textContent=view.label||S.mainLabel(step.key,state,view);
  }
  function draw(focus=true){
    const step=current(),own=++drawn;
    view={dirty:false,acted:view.acted&&!focus,label:''};action=null;edited=null;error('');
    document.title=`${step.title} · Setup · AutoSourcarr`;
    $('setupIcon').textContent=step.icon;$('setupTitle').textContent=step.title;$('setupLead').textContent=step.lead;
    const card=$('setupCard');card.replaceChildren();
    const existing=S.already(step.key,state);
    if(existing.done&&step.key!=='finish')card.append(el('p',{class:'setupAlready','data-testid':'setup-already',text:existing.line}));
    try{steps[step.key](card,existing);}
    catch(problem){card.append(p('This step could not be shown: '+String(problem?.message||problem)+' Reload the page, or skip this step.'));}
    drawSide();drawButtons();
    if(focus&&own===drawn){$('setupTitle').focus({preventScroll:true});window.scrollTo(0,0);}
  }
  function go(target){
    position=Math.max(0,Math.min(target,S.lastReachable(state)));
    view.acted=false;remember();draw(true);
  }
  // Typing in a field means there is something to save; a search box is not a field to save.
  for(const name of ['input','change'])$('setupCard').addEventListener(name,event=>{
    if(event.target?.type==='search'||event.target?.getAttribute?.('data-setup-filter'))return;
    view.dirty=true;
    // A step may rename the main button after an edit (edited is set by the step that is shown).
    if(edited)edited();
    drawButtons();
  });
  $('setupBack').addEventListener('click',()=>{if(!busy&&position>0)go(position-1);});
  $('setupSkip').addEventListener('click',()=>{if(!busy&&S.canSkip(current().key,state))go(position+1);});
  $('setupForm').addEventListener('submit',async event=>{
    event.preventDefault();
    if(busy)return;
    const key=current().key;error('');
    // Already done (also by an environment variable) and untouched: simply continue.
    if(key!=='welcome'&&key!=='finish'&&!view.dirty&&!view.label&&(view.acted||S.already(key,state).done)){go(position+1);return;}
    if(!action){go(position+1);return;}
    setBusy(true);
    let outcome;
    try{outcome=await action();}
    catch(problem){fail(problem,S.canSkip(key,state)?'Try again, or skip this step and do it later in Settings.':'Try again.');outcome=false;}
    finally{setBusy(false);}
    // 'leave': the page is on its way to another address and has saved what it needs.
    if(outcome===false||outcome==='leave')return;
    remember();
    if(outcome==='stay'){view.acted=true;view.dirty=false;view.label='';drawSide();drawButtons();return;}
    go(position+1);
  });

  /* ---- the steps: each fills the card and sets `action`, what the main button does ---- */
  const steps={
    welcome(card){
      card.append(p('Setup takes a few minutes. Every step after the owner account can be skipped, and everything can be changed later in Settings.'));
      card.append(el('ol',{},S.STEPS.filter(step=>step.key!=='welcome').map(step=>el('li',{},el('strong',{text:step.title}),document.createTextNode(' – '+step.lead)))));
      const notes=state.setup&&!state.setup.fresh?S.changeNotes(state.setup.changes):[];
      if(notes.length)card.append(el('h2',{text:'What changed in setup'}),el('ul',{},notes.map(note=>el('li',{text:note}))));
      if(state.setup&&!state.setup.fresh)card.append(p('What you set up before stays as it is. Steps that are already done say so, and you can simply continue.','setupHint'));
      action=async()=>true;
    },

    owner(card,existing){
      const auth=state.auth||{};
      if(existing.done){action=null;return;}
      const checkAgain=async()=>{
        state.auth=await client.getAuthStatus();
        if(state.auth?.signed_in){await loadFacts();draw(true);}else error('Still not signed in. Sign in first, then check again.');
        return false;
      };
      if(auth.method==='external'){
        // 0.6.0: with external sign-in the setup never asks for a name or password: the portal says who you are and
        // AUTH_OWNER_EXTERNAL_USER says who the owner is. It is read when AutoSourcarr starts.
        if(auth.signed_in){
          card.append(el('div',{class:'setupNote','data-testid':'setup-owner-unbound'},
            p(`No owner is bound yet. You are signed in as ${auth.user||'an account of your sign-in portal'}${auth.role?` (${auth.role})`:''}, but until there is an owner nobody can manage accounts, sign-in settings or the admin token.`),
            p(`Set the environment variable AUTH_OWNER_EXTERNAL_USER to the owner's user name at your sign-in portal${auth.user?` (for example AUTH_OWNER_EXTERNAL_USER=${auth.user})`:''}, then restart AutoSourcarr. It is read at start only.`)));
          card.append(p('AutoSourcarr keeps no password with external sign-in (AUTH_METHOD is external). The other steps work without an owner.','setupHint'));
          action=null;return;
        }
        card.append(p(auth.notice||'This instance uses your sign-in portal. Open AutoSourcarr through the portal, then come back to this page.'));
        card.append(p('The owner is the account named in the environment variable AUTH_OWNER_EXTERNAL_USER (your user name at the portal). If it is not set yet, set it and restart AutoSourcarr. No password is kept here (AUTH_METHOD is external).','setupHint'));
        view.label='Check again';action=checkAgain;
        return;
      }
      if(!auth.setup_required){
        // An owner exists but nobody is signed in here.
        if(auth.method==='basic')card.append(p('An owner account already exists. Open the start page, sign in in the browser window that appears, then come back to this page.'),el('p',{},el('a',{href:'/',text:'Open the start page'})));
        else card.append(p('An owner account already exists. Sign in to go on with setup.'));
        view.label=auth.method==='forms'?'Sign in':'Check again';
        action=auth.method==='forms'?async()=>{location.assign('/login?next=%2Fsetup');return 'leave';}:checkAgain;
        return;
      }
      card.append(p(auth.method==='basic'?'Create the owner account. Your browser will then ask for this name and password.':'Create the owner account. You sign in with this name and password.'));
      card.append(field('setupOwnerName','Name',{autocomplete:'username',maxlength:'64',required:true}));
      card.append(field('setupOwnerPassword','Password',{type:'password',autocomplete:'new-password',maxlength:'1024',required:true},'At least 8 characters.'));
      card.append(field('setupOwnerConfirm','Password again',{type:'password',autocomplete:'new-password',maxlength:'1024',required:true}));
      if(auth.setup_code_required)card.append(field('setupOwnerCode','Setup code',{autocomplete:'one-time-code',maxlength:'32',required:true},'AutoSourcarr wrote this code to its log when it started. It proves that you run this server.'));
      action=async()=>{
        const username=value('setupOwnerName'),password=$('setupOwnerPassword').value;
        if(!username){error('Enter a name for the owner account.');$('setupOwnerName').focus();return false;}
        const problem=S.validPassword(password,$('setupOwnerConfirm').value);
        if(problem){error(problem);$('setupOwnerPassword').focus();return false;}
        if(auth.setup_code_required&&!value('setupOwnerCode')){error('Enter the setup code from the AutoSourcarr log.');$('setupOwnerCode').focus();return false;}
        await client.createOwner({username,password,setup_code:auth.setup_code_required?value('setupOwnerCode'):''});
        done('owner',`Owner account ${username} created.`);
        if(auth.method==='basic'){
          // The browser asks for the new account on the start page; the app then returns to the setup.
          location.assign('/');return 'leave';
        }
        state.auth=await client.getAuthStatus();
        if(!state.auth?.signed_in){
          // The account exists, so creating it again would fail: sign in instead.
          location.assign('/login?next=%2Fsetup%23reach');return 'leave';
        }
        await loadFacts();
        return true;
      };
    },

    reach(card){
      const note=problemNote(['settings','setup']);if(note)card.append(note);
      const address=state.settings.AUTOSOURCARR_PUBLIC_URL||{},proxies=state.settings.AUTH_TRUSTED_PROXIES||{};
      // The built-in default (http://127.0.0.1:8282) is not something the owner set: the field then stays empty.
      const shown=address.environment||address.saved?String(address.value||''):'',trustedNow=proxies.environment||proxies.saved?String(proxies.value||''):'';
      card.append(field('setupPublicUrl','Public address',{type:'url',inputmode:'url',autocomplete:'url',maxlength:'2048',placeholder:'https://manga.example.org',value:shown},
        'The address you type to open AutoSourcarr from your phone, for example https://manga.example.org. The reader app needs it. Environment variable: AUTOSOURCARR_PUBLIC_URL.'));
      if(address.environment)card.append(p('This address is set by the environment variable AUTOSOURCARR_PUBLIC_URL. A value you save here is used instead.','setupHint'));
      card.append(field('setupProxies','Trusted proxy',{maxlength:'1024',placeholder:'172.18.0.3',value:trustedNow,autocomplete:'off',spellcheck:'false'},
        'Only when a reverse proxy such as Nginx Proxy Manager or Authelia sits in front of AutoSourcarr: the address of that one proxy, or the word gateway. Leave empty otherwise. Environment variable: AUTH_TRUSTED_PROXIES.'));
      card.append(p('Trusting a proxy means the app believes the user name this address sends. Enter only the address of the proxy itself, never a whole network.','setupHint'));
      // 0.6.0: the keyword is a choice the owner makes knowingly; it is typed into the field, never set by itself.
      card.append(el('p',{class:'setupHint','data-testid':'setup-gateway'},'Or trust the Docker gateway: the word gateway stands for this container\'s default gateway (the Status page shows the address it found). With Docker\'s default bridge network that is the address every request from outside the Docker network appears to come from (published ports, the Docker host itself). It is right when your reverse proxy runs on the Docker host or reaches the app through its published port. It is wrong when anyone you do not trust can reach the published port directly: they could send the identity header themselves and sign in as anyone. An installed extension runs inside this container and could do the same, so trust the gateway only with extensions you trust, or set AUTH_PROXY_SECRET afterwards (a secret header only your proxy sends), which closes that weakness. ',
        el('button',{type:'button',text:'Use gateway',on:{click:()=>{$('setupProxies').value='gateway';$('setupProxies').focus();}}})));
      // Shown as information only, and only when this request passed through a proxy; you type the address yourself.
      const remote=state.setup?.forwarded?String(state.setup.remote_address||''):'';
      if(remote)card.append(el('p',{class:'setupHint','data-testid':'setup-remote',text:`This request reached AutoSourcarr through a proxy, from ${remote}. Check in your proxy's settings that this is its own address before you enter it.`}));
      if(proxies.environment)card.append(p('The trusted proxy is set by the environment variable AUTH_TRUSTED_PROXIES. A value you save here is used instead.','setupHint'));
      card.append(p('A change here takes effect after AutoSourcarr restarts.','setupNote'));
      action=async()=>{
        const url=value('setupPublicUrl'),trusted=value('setupProxies');
        const problem=S.addressProblem(url);
        if(problem){error(problem);$('setupPublicUrl').focus();return false;}
        const values={};
        if(url!==shown)values.AUTOSOURCARR_PUBLIC_URL=url;
        if(trusted!==trustedNow)values.AUTH_TRUSTED_PROXIES=trusted;
        if(!Object.keys(values).length){
          if(!url){error('Enter the public address, or skip this step.');$('setupPublicUrl').focus();return false;}
          return true;
        }
        const saved=await saveSettings(values);
        if(saved.restart_required)restart=true;
        done('reach',(url?`Public address: ${url}.`:'No public address.')+(trusted?` Trusted proxy: ${trusted}.`:'')+(saved.restart_required?' Restart AutoSourcarr to apply it.':''));
        return true;
      };
    },

    sources(card){
      const note=problemNote(['repositories']);if(note)card.append(note);
      const hasDefault=state.repositories.some(S.isKeiyoushi);
      card.append(check('setupKeiyoushi','Keiyoushi',true,hasDefault?'Already added.':'The default repository with most sources. Recommended.',hasDefault));
      const preview=el('p',{id:'setupRepositoryPreview',class:'setupHint',role:'status'});
      let checked=null;
      const checkButton=el('button',{type:'button',text:'Check address',on:{click:async()=>{
        const url=value('setupRepository');error('');
        if(!url){preview.textContent='Enter a repository address first.';return;}
        checkButton.disabled=true;preview.textContent='Checking…';
        try{checked=await client.previewSourceRepository({url},{timeoutMs:15000});preview.textContent=describeRepository(checked);}
        catch(problem){checked=null;preview.textContent='This address could not be used: '+problem.message;}
        finally{checkButton.disabled=false;}
      }}});
      card.append(field('setupRepository','Another repository (optional)',{type:'url',inputmode:'url',maxlength:'2048',placeholder:'https://…/index.min.json',autocomplete:'off',spellcheck:'false'},
        'The address of its index file. Only add repositories you trust: their extensions run inside AutoSourcarr.'),el('div',{class:'setupRow'},checkButton),preview);
      $('setupRepository').addEventListener('input',()=>{checked=null;preview.textContent='';});
      const others=state.repositories.filter(url=>!S.isKeiyoushi(url));
      if(others.length)card.append(el('p',{class:'setupHint',text:'Also added: '+others.join(', ')}));
      const list=el('div',{id:'setupExtensions'});card.append(list);
      if(state.repositories.length)drawExtensions(list);
      action=async()=>{
        const other=value('setupRepository'),wanted=[];let added=0;
        if(!hasDefault&&$('setupKeiyoushi').checked&&!state.repositories.some(S.isKeiyoushi))wanted.push(S.KEIYOUSHI);
        if(other){
          const problem=S.addressProblem(other);
          if(problem){error(problem);$('setupRepository').focus();return false;}
          wanted.push(other);
        }
        if(!wanted.length&&!state.repositories.length){error('Tick Keiyoushi or enter a repository address, or skip this step.');return false;}
        for(const url of wanted){
          let found=url===other&&checked?.url?checked:null;
          try{
            found=found||await client.previewSourceRepository({url},{timeoutMs:15000});
            if(state.repositories.includes(found.url))continue;
            added++;
            const saved=await withRevision('repositories',()=>client.addSourceRepository({url:found.url,revision:state.repositoryRevision},{timeoutMs:15000}));
            if(Array.isArray(saved?.repositories))state.repositories=saved.repositories.map(item=>String(item?.url||'')).filter(Boolean);
            else state.repositories.push(found.url);
            if(saved?.revision)state.repositoryRevision=String(saved.revision);
            if(saved?.restart_required)pendingSources=true;
          }catch(problem){
            // A stale revision means the list changed elsewhere: read it again so the next try works.
            await load('repositories');
            const failure=new Error(`${S.isKeiyoushi(url)?'Keiyoushi':url} could not be added: ${problem.message}`);failure.status=problem.status;failure.login=problem.login;
            throw failure;
          }
        }
        sourcesDone();
        const input=$('setupRepository');if(input)input.value='';
        const box=$('setupKeiyoushi');if(box&&state.repositories.some(S.isKeiyoushi)){box.checked=true;box.disabled=true;const text=$('setupKeiyoushiHint');if(text)text.textContent='Already added.';}
        checked=null;preview.textContent=added?'Added.':'';
        if(added)pendingSources=true;
        await drawExtensions(list);
        preview.textContent='';
        return 'stay';
      };
    },

    reader(card){
      const note=problemNote(['keys']);if(note)card.append(note);
      card.append(p('Each phone gets its own key. AutoSourcarr then shows two codes to scan with the phone: one adds the AutoSourcarr extension to Mihon, the other holds the address and the key.'));
      card.append(field('setupReaderName','Name for this key',{maxlength:'64',value:'My phone',autocomplete:'off'},'For example the phone it is for. You can revoke a key later under Settings → Security.'));
      const codes=el('div',{id:'setupReaderCodes'});card.append(codes);
      action=async()=>{
        const name=value('setupReaderName');
        if(!name){error('Give the key a name, for example the phone it is for.');$('setupReaderName').focus();return false;}
        const key=await client.createKey({name,kind:'reader',role:'reader'});
        state.readerKeys++;done('reader',`Reader key "${name}" created.`);
        // The key exists now, whatever happens to the codes: show it first, it is not shown again.
        codes.replaceChildren(p('The key was created. Copy it or scan the codes now: it is not shown again after you leave this step.','setupNote'));
        let setup=null;
        try{setup=await client.getReaderExtensionSetup({timeoutMs:15000});}
        catch(problem){codes.append(p('The codes for Mihon could not be loaded: '+problem.message+' You can copy the key below and find the codes later under System → Reader setup.','setupHint'));}
        drawReaderCodes(codes,setup,String(key?.secret||''));
        $('setupReaderName').value='';
        return 'stay';
      };
    },

    library(card,existing){
      const note=problemNote(['connections','imports']);if(note)card.append(note);
      card.append(p('Both ways are optional: AutoSourcarr works on its own. Skip this step if you start with an empty library.'));
      card.append(el('h2',{text:'Connect your main Suwayomi'}));
      const status=el('p',{class:'setupHint',role:'status'});
      if(state.suwayomi){
        card.append(p('Change or remove the connection under Settings → Connections.','setupHint'));
      }else{
        card.append(p('AutoSourcarr reads your Suwayomi library once and then follows its changes.','setupHint'));
        card.append(field('setupSuwayomiUrl','Suwayomi address',{type:'url',inputmode:'url',maxlength:'2048',placeholder:'http://suwayomi:4567',autocomplete:'off',spellcheck:'false'},'Environment variable: MAIN_SUWAYOMI_URL.'));
        card.append(field('setupSuwayomiUser','User name (optional)',{maxlength:'256',autocomplete:'off'},'Only when your Suwayomi asks for a user name and password.'));
        card.append(field('setupSuwayomiPassword','Password (optional)',{type:'password',maxlength:'1024',autocomplete:'new-password'}));
        const test=el('button',{type:'button',text:'Test connection',on:{click:async()=>{
          const values=suwayomiValues();error('');
          if(!values){status.textContent='Enter the Suwayomi address first.';return;}
          test.disabled=true;status.textContent='Testing…';
          try{const result=await client.testConnectionValues({type:'suwayomi',values},{timeoutMs:25000});status.textContent=(result?.ok?'It works: ':'It did not work: ')+String(result?.message||'');}
          catch(problem){status.textContent='The test could not run: '+problem.message;}
          finally{test.disabled=false;}
        }}});
        card.append(el('div',{class:'setupRow'},test),status);
      }
      card.append(el('h2',{text:'Import a Mihon backup'}));
      card.append(check('setupImportAfter','Open the backup import when setup is finished',after==='imports','You choose the backup file there; AutoSourcarr adds its titles to your library.'));
      // Without a Suwayomi address the main button only notes the backup choice and goes on.
      edited=()=>{view.label=!value('setupSuwayomiUrl')&&($('setupImportAfter')?.checked||existing.done)?'Continue':'';};
      action=async()=>{
        const wantsImport=$('setupImportAfter').checked,values=state.suwayomi?null:suwayomiValues();
        if(!values){
          if(!state.suwayomi&&value('setupSuwayomiUser')){error('Enter the Suwayomi address too, or clear the user name.');$('setupSuwayomiUrl').focus();return false;}
          if(!wantsImport&&!existing.done){error('Enter your Suwayomi address, tick the backup import, or skip this step.');return false;}
          after=wantsImport?'imports':'';
          if(wantsImport)done('library','The backup import opens when you finish setup.');
          return true;
        }
        const problem=S.addressProblem(values.url);
        if(problem){error(problem);$('setupSuwayomiUrl').focus();return false;}
        let saved;
        try{saved=await withRevision('connections',()=>client.addConnection({revision:String(state.connections?.revision||''),type:'suwayomi',values},{timeoutMs:25000}));}
        catch(failure){await load('connections');throw failure;}
        await load('connections');
        after=wantsImport?'imports':'';
        done('library',`Suwayomi connected (${values.url}).`+(typeof saved?.notice==='string'&&saved.notice?' '+saved.notice:'')+(wantsImport?' The backup import opens when you finish setup.':''));
        return true;
      };
    },

    metadata(card){
      const note=problemNote(['connections']);if(note)card.append(note);
      card.append(p('AutoSourcarr asks these sites about a title to tell editions apart. No account is needed. Switch off the ones you do not want asked.'));
      const list=Array.isArray(state.connections?.connections)?state.connections.connections:[];
      const types=Array.isArray(state.connections?.types)?state.connections.types:[];
      const none=!S.PROVIDERS.some(([type])=>typeof state.providers[type]==='boolean');
      for(const [type,name] of S.PROVIDERS){
        const saved=list.find(item=>item.type===type),locked=!!saved&&saved.editable===false;
        const purpose=String(types.find(item=>item.type===type)?.purpose||'');
        card.append(check('setupProvider_'+type,name,saved?!!saved.enabled:none,locked?'Set in Settings; change it there.':purpose,locked));
      }
      action=async()=>{
        const on=[],off=[];
        for(const [type,name] of S.PROVIDERS){
          const wanted=$('setupProvider_'+type).checked;
          const saved=(state.connections?.connections||[]).find(item=>item.type===type);
          try{
            if(saved&&saved.editable!==false&&!!saved.enabled!==wanted){
              await withRevision('connections',()=>client.updateConnection(saved.id,{revision:String(state.connections?.revision||''),enabled:wanted},{timeoutMs:25000}));
            }else if(!saved&&wanted){
              await withRevision('connections',()=>client.addConnection({revision:String(state.connections?.revision||''),type,enabled:true,values:{}},{timeoutMs:25000}));
            }
          }catch(problem){
            await load('connections');
            const failure=new Error(`${name} could not be saved: ${problem.message}${on.length+off.length?' The providers before it were saved.':''}`);failure.status=problem.status;failure.login=problem.login;
            throw failure;
          }
          (saved&&saved.editable===false?!!saved.enabled:wanted?true:false)?on.push(name):off.push(name);
        }
        await load('connections');
        done('metadata',(on.length?`On: ${on.join(', ')}.`:'')+(on.length&&off.length?' ':'')+(off.length?`Off: ${off.join(', ')}.`:''));
        return true;
      };
    },

    icon(card){
      const note=problemNote(['settings']);if(note)card.append(note);
      const saved=state.settings.APP_ICON||{},chosen=S.ICON_SETS.some(([set])=>set===saved.value)?saved.value:'classic';
      const group=el('fieldset',{class:'setupIcons'},el('legend',{text:'Icon'}));
      for(const [set,name] of S.ICON_SETS){
        const input=el('input',{type:'radio',name:'setupIconSet',id:'setupIcon_'+set,value:set,checked:set===chosen});input.checked=set===chosen;
        group.append(el('label',{class:'setupIconChoice',for:'setupIcon_'+set},el('img',{src:iconPath(set,'app-icon-64.png'),width:'64',height:'64',alt:''}),el('span',{class:'setupIconName'},input,document.createTextNode(name))));
      }
      card.append(group);
      if(saved.environment)card.append(p('The icon is set by the environment variable APP_ICON. An icon you choose here is used instead.','setupHint'));
      card.append(p('The browser may show the old icon in its tab until you reload the page.','setupHint'));
      action=async()=>{
        const set=document.querySelector('input[name=setupIconSet]:checked')?.value||'classic';
        if(!(set===saved.value&&saved.saved))await saveSettings({APP_ICON:set});
        showIcon(set);
        done('icon',`App icon: ${S.ICON_SETS.find(([key])=>key===set)?.[1]||set}.`);
        return true;
      };
    },

    finish(card){
      $('setupIcon').replaceChildren(el('img',{src:'/app-icon/app-icon-64.png?t='+Date.now(),width:'64',height:'64',alt:''}));
      const status=el('p',{id:'setupFinishStatus',role:'status','data-testid':'setup-finish-status',text:completed?'Setup is finished.':'Saving that setup is finished…'});
      card.append(status);
      card.append(el('ul',{class:'setupSummary','data-testid':'setup-summary'},S.summary(results,state).map(item=>el('li',{'data-status':item.status,'data-step':item.key},
        el('span',{class:'setupStepMark','data-state':item.status==='skipped'||item.status==='missing'?'skipped':'done','aria-hidden':'true',text:item.status==='skipped'||item.status==='missing'?'–':'✓'}),
        el('div',{},el('strong',{text:item.title+(item.status==='skipped'?' · Skipped':item.status==='missing'?' · Not set':'')}),el('span',{class:item.status==='skipped'?'setupHint':'',text:item.status==='skipped'?'You can do this later in Settings.':item.text}))))));
      if(restart){
        const box=el('div',{class:'setupNote'},p('Some changes take effect after AutoSourcarr restarts.'));
        if(state.setup?.can_restart){
          const button=el('button',{type:'button',text:'Restart now',on:{click:async()=>{
            button.disabled=true;error('');
            try{if(!completed)await complete(status);await client.restartAfterSetup();button.textContent='Restarting… reload this page in a minute';restart=false;remember();}
            catch(problem){button.disabled=false;fail(problem,'Restart AutoSourcarr from your container manager instead.');}
          }}});
          box.append(button);
        }else box.append(p('Restart it from your container manager when you are ready.','setupHint'));
        card.append(box);
      }
      if(after==='imports')card.append(p('The backup import opens next.','setupHint'));
      action=async()=>{
        if(!completed)await complete(status);
        try{sessionStorage.removeItem(PROGRESS_KEY);sessionStorage.setItem(COMPLETE_KEY,'1');if(after==='imports')sessionStorage.setItem(AFTER_KEY,'imports');else sessionStorage.removeItem(AFTER_KEY);}catch(_){}
        location.assign('/');
        return 'leave';
      };
      // Reaching Finish completes setup, so closing the tab here does not bring the setup back.
      if(!completed)complete(status).catch(problem=>{status.textContent='Setup could not be marked as finished yet: '+String(problem?.message||problem)+' Use “Open AutoSourcarr” to try again.';});
    }
  };

  /* ---- step helpers ---- */
  /* Every save names the revision it is based on, and another step (or another tab) may have saved since this page
     read it. So: read the current revision, save, and on a conflict read again and try once more before giving up. */
  async function withRevision(name,send){
    for(let attempt=0;;attempt++){
      await load(name);
      if(state.problems[name])throw state.problems[name];
      try{return await send();}
      catch(problem){
        if(problem?.status!==409||attempt>0)throw problem;
      }
    }
  }
  async function saveSettings(values){
    try{
      const saved=await withRevision('settings',()=>client.saveSettings({revision:state.settingsRevision,values},{timeoutMs:20000}));
      await load('settings');
      return saved||{};
    }catch(problem){
      await load('settings');
      if(problem.status===409){const failure=new Error('The settings kept changing somewhere else while this was saved, so nothing was saved. Close other AutoSourcarr tabs, then save again.');failure.status=409;throw failure;}
      throw problem;
    }
  }
  function describeRepository(found){
    const amount=found?.extension_count==null?'':` · ${Number(found.extension_count)} extensions`;
    return `Found: ${String(found?.name||'Extension repository')}${amount}. It is added when you choose “Add sources”.`;
  }
  function sourcesDone(){
    done('sources',`${S.plural(state.repositories.length,'repository','repositories')} added, ${S.plural(state.installed,'extension')} installed.`);
  }
  function suwayomiValues(){
    const url=value('setupSuwayomiUrl');if(!url)return null;
    const values={url},user=value('setupSuwayomiUser'),password=$('setupSuwayomiPassword')?.value||'';
    if(user)values.username=user;
    if(password)values.password=password;
    return values;
  }
  const iconPath=(set,file)=>set==='classic'?`/static/icons/${file}`:`/static/icons/${encodeURIComponent(set)}/${file}`;
  /* 0.6.1: the same address form the server writes into the pages (?v=<set>), not a time stamp. */
  function showIcon(set){
    const stamp='?v='+encodeURIComponent(set);
    $('setupBrandIcon').src='/app-icon/app-icon-64.png'+stamp;
    for(const link of document.querySelectorAll('link[rel~=icon],link[rel=apple-touch-icon]'))link.href=link.getAttribute('href').split('?')[0]+stamp;
  }
  /* The searchable extension list: a first few installs here, everything else later under Sources. */
  /* The sources engine reads the repository list only when it is told to: after a repository was added it is applied
     with the same call as "Restart sources" on the Sources page, and the list is asked for until it has extensions. */
  let pendingSources=false,appliedSources=false;
  const pause=ms=>new Promise(resolve=>setTimeout(resolve,ms));
  async function applySources(alive){
    let unread=[];
    const answer=await client.restartSources({timeoutMs:120000});
    pendingSources=false;appliedSources=true;
    if(answer?.store_errors&&typeof answer.store_errors==='object')unread=Object.keys(answer.store_errors);
    const deadline=Date.now()+60000;
    for(;;){
      let extensions=[];
      try{extensions=await loadExtensions(true);}catch(_){extensions=[];}
      if(extensions.length||Date.now()>=deadline||!alive())return unread;
      await pause(3000);
    }
  }
  async function drawExtensions(target){
    const own=drawn,alive=()=>own===drawn,title=()=>el('h2',{text:'Install your first extensions'});
    const retry=()=>el('button',{type:'button',text:'Try again',on:{click:()=>{pendingSources=true;drawExtensions(target);}}});
    target.replaceChildren(title(),el('p',{class:'setupHint',role:'status',text:'Loading the extension list…'}));
    let extensions=state.extensions,unread=[];
    try{
      if(!extensions&&!pendingSources)extensions=await loadExtensions();
      // A list that is still empty although repositories are saved: the engine has not been told about them yet.
      if(pendingSources||(!appliedSources&&state.repositories.length&&!(extensions||[]).length)){
        unread=await applySources(alive);extensions=state.extensions||[];
      }
    }catch(problem){
      if(!alive())return;
      target.replaceChildren(title(),p('The extension list could not be loaded: '+problem.message+' Your repositories are saved. The sources engine may still be starting: try again in a moment, or continue and install extensions later under Sources.','setupHint'),retry());
      return;
    }
    if(!alive())return;
    if(!extensions.length&&state.repositories.length){
      const why=unread.length?'The sources engine could not read '+unread.join(', ')+'. Check the address, or try again later.':'The sources engine has not listed any extensions after a minute. It may still be reading the repository.';
      target.replaceChildren(title(),p(why+' Your repositories are saved: try again, or continue and install extensions later under Sources.','setupHint'),retry());
      drawSide();return;
    }
    if(own!==drawn)return;
    drawSide();
    /* 0.6.0: the list has about 1,700 extensions and, by the alphabet, opens with adult sources. So: a short list of
       well-known general sources first, then the search; what the index marks as adult stays out until the owner asks
       for it. Installed extensions always show. */
    const rows=el('ul',{class:'setupList','aria-label':'Extensions'}),count=el('p',{class:'setupHint',role:'status','data-testid':'setup-extension-count'});
    const picks=el('ul',{class:'setupList','aria-label':'Suggested extensions'}),picksBox=el('div',{class:'setupSuggested','data-testid':'setup-suggested'},el('h3',{text:'Suggested'}),p('Well-known sources to start with.','setupHint'),picks);
    const search=el('input',{id:'setupExtensionSearch',type:'search',maxlength:'80',placeholder:'For example MangaDex',autocomplete:'off'});
    const adults=check('setupShowAdult','Show adult sources',false,'Sources that the repository marks as adult (18+) are hidden until you tick this.');
    const adultBox=adults.children[0];adultBox.setAttribute('data-setup-filter','1');
    search.addEventListener('input',()=>fill());adultBox.addEventListener('change',()=>fill());
    const suggested=S.suggested(extensions);
    function row(item){
      const state_=el('span',{class:'setupHint',role:'status'});
      const button=el('button',{type:'button',text:item.isInstalled?'Installed':'Install',disabled:!!item.isInstalled,'aria-label':(item.isInstalled?'Installed: ':'Install ')+String(item.name||item.pkgName)});
      button.addEventListener('click',async()=>{
        if(item.isInstalled)return;
        button.disabled=true;button.textContent='Installing…';state_.textContent='';
        try{
          await client.changeSourceExtension(item.pkgName,{action:'install'},{timeoutMs:90000});
          item.isInstalled=true;state.installed++;button.textContent='Installed';button.setAttribute('aria-label','Installed: '+String(item.name||item.pkgName));sourcesDone();remember();
          if(!view.dirty){view.acted=true;drawButtons();}
          drawSide();
        }catch(problem){button.disabled=false;button.textContent='Install';state_.textContent='Not installed: '+problem.message;}
      });
      return el('li',{},el('span',{},document.createTextNode(String(item.name||item.pkgName)),' ',el('small',{text:String(item.lang||'')})),el('span',{class:'setupRow'},state_,button));
    }
    function fill(){
      const words=search.value.trim().toLowerCase().split(/\s+/).filter(Boolean),showAdult=!!adultBox.checked;
      // The suggestions show while nothing is searched; a search looks through everything, the suggestions included.
      picksBox.hidden=!!words.length||!suggested.length;
      picks.replaceChildren(...(picksBox.hidden?[]:suggested.map(row)));
      const named=extensions.filter(item=>item&&typeof item.pkgName==='string'&&words.every(word=>`${item.name||''} ${item.lang||''}`.toLowerCase().includes(word))&&(words.length||!suggested.includes(item)));
      // A suggested source is never hidden: it was chosen as a general one, whatever the index says about it.
      const matches=named.filter(item=>showAdult||item.isInstalled||suggested.includes(item)||!S.adult(item))
        .sort((a,b)=>Number(!!b.isInstalled)-Number(!!a.isInstalled)||String(a.name||'').localeCompare(String(b.name||'')));
      const shown=matches.slice(0,25),hidden=named.length-matches.length;
      rows.replaceChildren(...shown.map(row));
      const kept=hidden?` ${S.plural(hidden,'adult source')} ${hidden===1?'is':'are'} hidden.`:'';
      count.textContent=!extensions.length?'No extensions were found in your repositories yet.'
        :!matches.length?(words.length?'No extension matches that search.':'No other extensions to show.')+kept
        :(matches.length>shown.length?`Showing ${shown.length} of ${matches.length}. Type a name to find more.`:`${matches.length} shown.`)+kept;
    }
    target.replaceChildren(el('h2',{text:'Install your first extensions'}),picksBox,
      el('div',{class:'setupField'},el('label',{for:'setupExtensionSearch',text:'Search by name or language'}),search),adults,count,rows,
      p('You can install more at any time under Sources.','setupHint'));
    fill();
  }
  function qr(text){
    if(typeof globalThis.qrcode!=='function')throw new Error('the code drawer is missing');
    globalThis.qrcode.stringToBytes=globalThis.qrcode.stringToBytesFuncs['UTF-8'];
    const code=globalThis.qrcode(0,'M');code.addData(text);code.make();
    return code.createSvgTag({cellSize:4,margin:4,scalable:true});
  }
  function codeCard(title,text,note,link){
    const art=el('div',{role:'img','aria-label':title});
    // The drawing comes from the QR library (numbers only); the text itself is shown as text below.
    try{art.innerHTML=qr(text);}catch(problem){art.textContent='The code could not be drawn: '+problem.message;}
    const copy=el('button',{type:'button',text:'Copy text'});
    copy.addEventListener('click',async()=>{
      try{await navigator.clipboard.writeText(text);copy.textContent='Copied';}catch(_){copy.textContent='Copy failed: select the text instead';}
      setTimeout(()=>{copy.textContent='Copy text';},2000);
    });
    return el('figure',{class:'setupCode'},art,el('figcaption',{},el('strong',{text:title})),note?p(note,'setupHint'):null,link?el('a',{href:link.href,text:link.text}):null,el('pre',{text}),copy);
  }
  function drawReaderCodes(target,setup,secret){
    const slot=Array.isArray(setup?.slots)?setup.slots[0]:null;
    const cards=el('div',{class:'setupCodes'});
    if(setup?.repository_url&&setup.mihon_link)cards.append(codeCard('1. Add AutoSourcarr to Mihon',String(setup.mihon_link),'Scan with the phone camera, or tap the link on the phone. Then install AutoSourcarr under Browse → Extensions.',
      /^mihon:\/\//i.test(String(setup.mihon_link))?{href:String(setup.mihon_link),text:'Open in Mihon'}:null));
    if(slot&&typeof slot.settings_text==='string')cards.append(codeCard('2. Address and key',slot.settings_text+secret,`In Mihon open Browse → Extensions → AutoSourcarr → ${String(slot.source_name||'AutoSourcarr')} settings and enter this address and key.`));
    else if(secret)cards.append(codeCard('Your reader key',secret,'Enter this key in the AutoSourcarr extension settings in Mihon.'));
    target.append(cards);
    for(const warning of Array.isArray(setup?.warnings)?setup.warnings:[])target.append(p(String(warning),'setupHint'));
    if(setup&&!setup.repository_url)target.append(p('The code that adds AutoSourcarr to Mihon needs the public address. Go back to “How you reach the app”, save it, then look under System → Reader setup.','setupHint'));
  }
  let completing=null;
  function complete(status){
    if(completed)return Promise.resolve();
    if(completing)return completing;
    completing=(async()=>{
      try{
        // Finish names the settings revision it is based on: read the current one first, and once more after a conflict.
        let fresh;
        for(let attempt=0;;attempt++){
          fresh=await client.getSetup();
          try{await client.finishSetup({revision:fresh.revision,transaction:uuid(),changes:{}},{timeoutMs:20000});break;}
          catch(problem){if(problem?.status!==409||attempt>0)throw problem;}
        }
        completed=true;state.setup={...fresh,fresh:false,completed:true};
        if(status?.isConnected)status.textContent='Setup is finished.';
        drawSide();
      }finally{completing=null;}
    })();
    return completing;
  }

  /* ---- start ---- */
  async function start(){
    setBusy(true);
    try{state.auth=await client.getAuthStatus();}
    catch(problem){
      setBusy(false);$('setupLead').textContent='Setup could not start.';
      $('setupCard').replaceChildren(p('AutoSourcarr did not answer: '+problem.message),el('div',{class:'setupRow'},el('button',{type:'button',text:'Try again',on:{click:()=>location.reload()}})));
      for(const id of ['setupBack','setupSkip','setupNext'])$(id).hidden=true;
      return;
    }
    if(state.auth?.signed_in)await loadFacts();
    restore();
    // A link such as /setup#reader opens that step (Settings and the reader help use it).
    const wanted=S.index(location.hash.replace(/^#/,''));
    if(wanted>=0)position=wanted;
    position=Math.max(0,Math.min(position,S.lastReachable(state)));
    setBusy(false);draw(true);
  }
  start();
})();
