/* Instance operations use one native modal, explicit revisions and owned writes. */
(() => {
  'use strict';
  const byId=id=>document.getElementById(id),dialog=byId('riInstanceDialog'),body=byId('riInstanceBody');
  let generation=0,read=null,busy=false,previousFocus=null,managed=null,profile=null,queue=null,review=null,staged=null;
  const status=message=>{byId('riInstanceStatus').textContent=message;};
  function show(title){
    if(busy)return false;
    read?.abort();read=new AbortController();generation++;managed=profile=queue=review=staged=null;
    if(!dialog.open){previousFocus=document.activeElement;dialog.showModal();}
    byId('riInstanceTitle').textContent=title;body.replaceChildren();status('Loading…');byId('riInstanceClose').focus({preventScroll:true});return true;
  }
  function close(){if(!busy)dialog.close();}
  dialog.addEventListener('cancel',event=>{if(busy)event.preventDefault();});
  dialog.addEventListener('close',()=>{generation++;read?.abort();body.replaceChildren();status('');managed=profile=queue=review=staged=null;previousFocus?.focus?.({preventScroll:true});});
  byId('riInstanceClose').onclick=close;
  async function write(button,operation,after){
    if(busy)return;busy=true;button.disabled=true;byId('riInstanceClose').disabled=true;status('Working…');
    const own=generation;
    try{const result=await operation();if(own===generation&&dialog.open){status('Saved.');if(after)await after(result);}}
    catch(error){if(own===generation&&dialog.open)status(error.message+' Refresh the current state before retrying.');}
    finally{busy=false;button.disabled=false;byId('riInstanceClose').disabled=false;}
  }
  function action(label,fn,options={}){
    const button=document.createElement('button');button.type='button';button.textContent=label;
    if(options.danger)button.className='dangerAction';button.onclick=()=>write(button,fn,options.after);return button;
  }
  // 0.5.5: a backup or restore shows a progress window that stays open until the work is done.
  function progressDialog(title){
    const box=document.createElement('dialog'),opener=document.activeElement;box.className='riProgressDialog';box.setAttribute('aria-labelledby','riProgressTitle');
    box.innerHTML='<h2 id="riProgressTitle"></h2><p class="riProgressText" aria-live="polite"></p><div class="taskProgress indeterminate"><div class="taskProgressBar"></div></div><p class="riProgressNumbers muted"></p><div class="riToolActions"></div>';
    box.querySelector('h2').textContent=title;
    let closable=false;
    box.addEventListener('cancel',event=>{if(!closable)event.preventDefault();});
    // Removed directly as well as on the close event: the window never lingers in the page if that event is late.
    const dispose=()=>{if(!box.isConnected)return;box.remove();if(opener?.isConnected&&!opener.disabled)opener.focus?.({preventScroll:true});else byId('riInstanceClose')?.focus?.({preventScroll:true});};
    box.addEventListener('close',dispose);
    document.body.append(box);box.showModal();
    const bar=box.querySelector('.taskProgress'),fill=box.querySelector('.taskProgressBar'),text=box.querySelector('.riProgressText'),numbers=box.querySelector('.riProgressNumbers'),actions=box.querySelector('.riToolActions');
    return {
      update(message,current=0,total=0){
        text.textContent=message||'';
        if(total>0){const pct=Math.max(0,Math.min(100,Math.round(current/total*100)));bar.classList.remove('indeterminate');fill.style.width=pct+'%';numbers.textContent=`${Number(current).toLocaleString()} / ${Number(total).toLocaleString()} · ${pct}%`;}
        else{bar.classList.add('indeterminate');fill.style.width='';numbers.textContent='';}
      },
      button(label,fn,danger){const b=document.createElement('button');b.type='button';b.textContent=label;if(danger)b.className='dangerAction';b.onclick=async()=>{b.disabled=true;try{await fn();}catch(error){if(!closable){text.textContent=error.message;b.disabled=false;}}};actions.append(b);return b;},
      // ok: true = done, false = failed, null = outcome unknown (shown without the failure colour).
      finish(message,ok){
        if(closable)return;
        closable=true;bar.hidden=true;numbers.textContent='';text.textContent=message;box.classList.toggle('failed',ok===false);actions.replaceChildren();
        const b=document.createElement('button');b.type='button';b.textContent='Close';b.onclick=()=>{box.close();dispose();};actions.append(b);b.focus();
      },
    };
  }
  const pause=ms=>new Promise(resolve=>setTimeout(resolve,ms));
  /** Follows one task in the task list until it ends; the window can only be closed afterwards. */
  async function followTask(taskId,title,noun){
    const view=progressDialog(title);view.update('Starting…');
    view.button('Cancel '+noun,()=>v1().cancelTask(taskId),true);
    let missing=0,unanswered=0;
    for(;;){
      await pause(1000);
      let tasks=null;
      try{tasks=await v1().getTasks({suppressClientError:true,timeoutMs:10000,noMutationRefresh:true});unanswered=0;}
      catch(error){
        // Never wait forever (signed out, app stopped): after about a minute the window can be closed.
        if(++unanswered>=30){view.finish('AutoSourcarr stopped answering ('+error.message+'). The '+noun+' may still be running; check Tasks.',null);return null;}
        view.update('Waiting for AutoSourcarr to answer…');continue;
      }
      const task=(tasks.items||[]).find(item=>item.id===taskId);
      if(!task){if(++missing>=5){view.finish('The '+noun+' is no longer in the task list, so its result is unknown; check the list of saved backups.',null);return null;}continue;}
      missing=0;
      if(task.state==='running'){view.update(task.activity==='queued'?'Waiting for other work to finish…':(task.message||'Working…'),Number(task.current||0),Number(task.total||0));continue;}
      if(task.state==='completed')view.finish(title+' finished. '+(task.message||''),true);
      else view.finish(task.cancel_requested?title+' cancelled.':title+' failed: '+(task.error||task.message||'unknown error'),false);
      return task;
    }
  }
  /** A restore restarts AutoSourcarr: wait until a new process answers (another instance id), then show the result. */
  async function followRestart(message,before){
    const view=progressDialog('Restore');view.update(message||'Restarting AutoSourcarr to apply the backup…');
    const deadline=Date.now()+30*60*1000;let down=false;
    while(Date.now()<deadline){
      await pause(2000);
      const health=await readHealth();
      if(!health){down=true;view.update('Restoring the backup… AutoSourcarr is restarting; this can take a few minutes on a large catalogue.');continue;}
      // A new process: it was unreachable in between, or it reports another instance id than before the restore.
      const restarted=down||(!!before&&!!health.instance_id&&health.instance_id!==before);
      if(!restarted){view.update('Waiting for the restart… (the old process is still finishing)');continue;}
      if(health.status==='safe-mode'){view.finish(health.message||'AutoSourcarr started in safe mode; open Backup & restore.',false);return;}
      // The restore result is the proof; a restart alone is not reported as a successful restore.
      let list=null;
      try{list=await v1().listBackups({suppressClientError:true,timeoutMs:10000});}
      catch(error){view.finish('AutoSourcarr restarted, but the restore result could not be read ('+error.message+'). Sign in again if asked and open Backup & restore.',null);return;}
      if(list.restore_pending){view.update('AutoSourcarr is back; waiting for the restore to be applied…');continue;}
      if(list.restore)view.finish(list.restore.message||(list.restore.status==='restored'?'The backup was restored.':'The restore was not applied.'),list.restore.status==='restored');
      else view.finish('AutoSourcarr restarted, but it recorded no restore result. Check Backup & restore.',null);
      return;
    }
    view.finish('AutoSourcarr did not come back within 30 minutes. Check the container log (docker logs).',false);
  }
  /** Health as plain JSON whatever the HTTP status (safe mode answers too); null while the app cannot be reached. */
  async function readHealth(){
    try{const response=await fetch('/api/v1/health',{cache:'no-store',credentials:'same-origin',signal:AbortSignal.timeout(5000)});return await response.json();}
    catch(_){return null;}
  }
  async function instanceId(){return (await readHealth())?.instance_id||'';}
  const line=(label,value)=>`<div class="riFact"><span>${esc(label)}</span><strong>${esc(value)}</strong></div>`;
  async function manage(id){
    if(!show('Library & serving profile'))return;
    const own=generation;
    try{
      const entry=await api('/api/v1/catalogue/entries/'+id,{signal:read.signal,suppressClientError:true});
      const controls=await api('/api/v1/library/'+id+'/controls',{signal:read.signal,suppressClientError:true});
      const saved=await api('/api/v1/profiles/'+id,{signal:read.signal,suppressClientError:true});
      if(own!==generation||!dialog.open)return;managed={...controls,id};profile=saved;
      renderManage(entry);
    }catch(error){if(own===generation&&!read.signal.aborted)status(error.message);}
  }
  function renderManage(entry){
    const own=generation,signal=read.signal;
    window.AutoSourcarrManageEntry.render({body,entry,id:managed.id,controls:managed,profile,action,write,status,signal,
      isCurrent:()=>own===generation&&dialog.open&&!signal.aborted});
  }
  async function openIdentities(){
    if(show('Identity review'))await window.AutoSourcarrIdentityReview.mount({body,signal:read.signal,write,status});
  }
  async function openGalleryPolicy(index){
    const group=sourceGroups[Number(index)];if(!group||!show('Gallery matching · '+group.name))return;
    const own=generation,signal=read.signal;
    try{await window.AutoSourcarrGalleryPolicy.mount({body,variants:group.variants,signal,write,status,close});}
    catch(error){if(own===generation&&dialog.open&&!signal.aborted)status(error.message);}
  }
  async function openGallerySource(sid){
    if(!/^-?[0-9]{1,20}$/.test(String(sid))||!show('Gallery matching · Source '+sid))return;
    const own=generation,signal=read.signal;
    try{await window.AutoSourcarrGalleryPolicy.mount({body,variants:[{source_id:String(sid),name:'Source '+sid,lang:'catalogue'}],signal,write,status,close});}
    catch(error){if(own===generation&&dialog.open&&!signal.aborted)status(error.message);}
  }
  async function openSharing(){
    if(show('Database sharing'))await window.AutoSourcarrCatalogSharing.mount({body,signal:read.signal,write,status,close});
  }
  async function openQueue(){
    if(!show('Download queue'))return;
    const own=generation;
    try{const result=await api('/api/v1/downloads',{signal:read.signal,suppressClientError:true});if(own===generation){queue=result;renderQueue();}}
    catch(error){if(own===generation&&!read.signal.aborted)status(error.message);}
  }
  async function openHistory(){
    if(!show('Activity history'))return;
    // PERF-5: download events are a keyset page (downloads_before = next_before); older pages append below the rows
    // already shown, so nothing above moves (UI-12). Paging the task list keeps the download pages already loaded.
    let downloads=null;
    const downloadRow=row=>`<tr><td>${esc(row.event)}</td><td>Entry ${Number(row.entry_id)} · chapter ${Number(row.chapter_id)}${row.detail?'<br><span class="muted">'+esc(row.detail)+'</span>':''}</td><td>${esc(row.created_at?new Date(row.created_at).toLocaleString():'')}</td></tr>`;
    const downloadPage=page=>({items:[...(Array.isArray(page?.items)?page.items:[])],next:page?.has_more&&page.next_before!=null?String(page.next_before):null});
    function downloadPager(offset){
      const pager=byId('riDownloadPager'),rows=byId('riDownloadRows');if(!pager||!rows)return;
      pager.replaceChildren();if(!downloads.next)return;
      pager.append(action('Older downloads',()=>api('/api/v1/activity/history?offset='+offset+'&limit=50&downloads_before='+encodeURIComponent(downloads.next),{signal:read.signal,suppressClientError:true}),{after:page=>{
        const more=downloadPage(page.downloads);downloads.items.push(...more.items);downloads.next=more.next;
        if(more.items.length)rows.insertAdjacentHTML('beforeend',more.items.map(downloadRow).join(''));
        downloadPager(offset);
      }}));
    }
    async function load(offset=0){
      const own=generation,result=await api('/api/v1/activity/history?offset='+offset+'&limit=50',{signal:read.signal,suppressClientError:true});
      if(own!==generation)return;
      if(!Array.isArray(result.items))result.items=[];
      if(!downloads)downloads=downloadPage(result.downloads);
      body.innerHTML='<p class="muted">'+esc(result.note)+'</p><div class="riTableScroll"><table><thead><tr><th>Task</th><th>Outcome</th><th>Updated</th></tr></thead><tbody>'+result.items.map(row=>`<tr><td><strong>${esc(row.name)}</strong><br>${esc(row.message||row.error||'')}</td><td>${esc(row.interrupted?'Interrupted':row.cancel_requested?'Cancelled':row.state)}</td><td>${esc(new Date(row.updated_at).toLocaleString())}</td></tr>`).join('')+'</tbody></table></div><div id="riHistoryPager" class="riToolActions"></div>'
        +'<h3>Downloads</h3><div class="riTableScroll"><table><thead><tr><th>Event</th><th>Chapter</th><th>When</th></tr></thead><tbody id="riDownloadRows">'
        +(downloads.items.map(downloadRow).join('')||'<tr><td colspan="3">No download events retained.</td></tr>')+'</tbody></table></div><div id="riDownloadPager" class="riToolActions"></div>';
      downloadPager(offset);
      if(offset>0)byId('riHistoryPager').append(action('Previous history',async()=>load(Math.max(0,offset-50))));
      if(offset+result.items.length<result.total)byId('riHistoryPager').append(action('More history',async()=>load(offset+50)));
      status(result.total?`${offset+1}–${offset+result.items.length} of ${result.total} retained general tasks`:'No retained general tasks.');
    }
    await load();
  }
  function renderQueue(){
    body.innerHTML='<p class="muted">This is AutoSourcarr\'s own download queue: chapters are saved as CBZ files in the library folder'+(queue.library_root?' ('+esc(queue.library_root)+')':'')+'. Each source downloads one chapter at a time. Pause and resume affect the whole downloader; removing a queued chapter keeps any downloaded files.</p><div class="riToolActions" id="riQueueActions"></div><div class="riTableScroll"><table><thead><tr><th>Manga / chapter</th><th>State</th><th>Progress</th><th>Queue controls</th></tr></thead><tbody id="riQueueRows"></tbody></table></div>';
    const update=async result=>{queue=result;renderQueue();};
    byId('riQueueActions').append(action(queue.state==='STARTED'?'Pause all downloads':'Resume downloads',()=>api('/api/v1/downloads',{method:'POST',body:JSON.stringify({action:queue.state==='STARTED'?'stop':'start',revision:queue.revision}),timeoutMs:45000}),{after:update}));
    byId('riQueueActions').append(action('Refresh queue',()=>api('/api/v1/downloads'),{after:update}));
    for(const row of queue.queue){
      const tr=document.createElement('tr');tr.innerHTML=`<td><strong>${esc(row.manga?.title||'Unknown manga')}</strong><br>${esc(row.chapter?.name||'Chapter')}${row.source?.name?' · '+esc(row.source.name):''}</td><td>${esc(row.state)}${row.error?'<br><span class="muted">'+esc(row.error)+'</span>':''}</td><td>${Math.round(Number(row.progress||0)*100)}%</td><td></td>`;
      const controls=tr.lastElementChild;
      if(row.state==='ERROR'||row.state==='CANCELLED')controls.append(action('Retry',()=>api('/api/v1/downloads',{method:'POST',body:JSON.stringify({action:'retry',revision:queue.revision,chapter_id:row.chapter.id}),timeoutMs:45000}),{after:update}));
      if(Number(row.position)>0)controls.append(action('Move to top',()=>api('/api/v1/downloads',{method:'POST',body:JSON.stringify({action:'move',revision:queue.revision,chapter_id:row.chapter.id,to:0}),timeoutMs:45000}),{after:update}));
      controls.append(action('Remove',()=>api('/api/v1/downloads',{method:'POST',body:JSON.stringify({action:'remove',revision:queue.revision,chapter_id:row.chapter.id}),timeoutMs:45000}),{after:update}));
      byId('riQueueRows').append(tr);
    }
    status(`${queue.queue.length} queued chapters · ${queue.state==='STARTED'?'Downloader running':'Downloader paused'}`);
  }
  // Phase 12 (SET-8/SET-9): backups live on /api/v1 through the generated client. The file upload (multipart, the
  // passphrase is a form field, never a header) uses api() directly; downloads are plain links (streamed by the server).
  const v1=()=>(window.AutoSourcarrApi||globalThis.AutoSourcarrApi).createClient({request:(path,options)=>api(path,options)});
  const when=value=>value?new Date(value).toLocaleString():'unknown time';
  const kindLabel=kind=>({manual:'Manual',scheduled:'Scheduled',automatic:'Automatic (before update)','pre-restore':'Before a restore'}[kind]||kind);
  // 0.6.1 (SET-10): the kinds the list can show, for the filter (the server names them; this is the order when it does not).
  const backupKinds=['manual','scheduled','automatic','pre-restore'];
  let kindFilter='',scheduleFormShown=false;
  const headerToken=()=>{try{return typeof token==='string'&&token?token:'';}catch(_){return '';}};
  function downloadLink(item,label='Download'){
    const url='/api/v1/backups/'+encodeURIComponent(item.id)+'/download';
    if(headerToken())return action(label,()=>api(url,{responseType:'blob'}),{after:blob=>{
      // An admin token sent as a header cannot ride on a plain link; only then the browser buffers the file.
      const href=URL.createObjectURL(blob),a=document.createElement('a');a.href=href;a.download='autosourcarr-'+item.id+'.ascbackup';a.click();setTimeout(()=>URL.revokeObjectURL(href),1000);
    }});
    const a=document.createElement('a');a.href=url;a.download='autosourcarr-'+item.id+'.ascbackup';a.textContent=label;a.className='riButtonLink';return a;
  }
  function multipart(file,passphrase){
    const boundary='----autosourcarr'+Math.random().toString(16).slice(2)+Date.now().toString(16);
    const parts=[];
    if(passphrase)parts.push('--'+boundary+'\r\nContent-Disposition: form-data; name="passphrase"\r\n\r\n',passphrase,'\r\n');
    parts.push('--'+boundary+'\r\nContent-Disposition: form-data; name="file"; filename="backup.ascbackup"\r\nContent-Type: application/octet-stream\r\n\r\n',file,'\r\n--'+boundary+'--\r\n');
    return {body:new Blob(parts),type:'multipart/form-data; boundary='+boundary};
  }
  async function openBackups(){
    if(!show('Backup & restore'))return;
    body.innerHTML='<div id="riBackupNotice"></div><p>A backup is one file with both databases (catalogue, manual decisions, chapter provenance), the settings without secrets, matching/serving/source profiles; optionally also the portable catalogue export (slow on a large catalogue). Accounts, keys and secret settings are left out, unless this instance has recovery codes (below): then they are in the file in encrypted form and only a recovery code opens them. Cookies, config.key and downloads are never included.</p><p class="muted">The passphrase is optional (12 to 1024 characters) and never saved; without it the file is not encrypted. An automatic backup is taken before every update or database migration; scheduled backups can be switched on below. A restore restarts AutoSourcarr and is applied before the databases open. A running backup can be cancelled in Tasks.</p><label>Backup passphrase (optional)<input id="riBackupPassword" type="password" autocomplete="new-password" minlength="12"/></label><label class="checkLabel"><input id="riBackupShare" type="checkbox"/> Also include the portable catalogue export (slow on a large catalogue)</label><div id="riBackupCreate" class="riToolActions"></div><h3>Recovery codes</h3><div id="riRecovery"><div id="riRecoveryFacts" class="riFacts"></div><div id="riRecoveryForm"></div><div id="riRecoveryCodes" aria-live="polite"></div></div><h3>Scheduled backups</h3><div id="riBackupSchedule"><div id="riScheduleFacts" class="riFacts"></div><div id="riScheduleForm"></div></div><h3>Saved backups</h3><div id="riBackupKinds" class="scopeChips" role="group" aria-label="Show backups of one kind"></div><p class="muted">Only scheduled backups are removed automatically, by the rules above. Manual backups, automatic backups before an update and backups before a restore are never removed by the schedule: manual ones stay until you delete them, and the newest of each other kind are kept.</p><div id="riBackupList"></div><h3>Restore from a file</h3><label>Backup file<input id="riRestoreFile" type="file" accept=".ascbackup"/></label><label>Its passphrase (if protected)<input id="riRestorePassword" type="password" autocomplete="off"/></label><div id="riRestoreActions" class="riToolActions"></div><div id="riRestorePreview"></div>';
    byId('riBackupCreate').append(action('Create backup',()=>{
      const passphrase=byId('riBackupPassword').value;byId('riBackupPassword').value='';
      const request=byId('riBackupShare').checked?{share_export:true}:{};if(passphrase)request.passphrase=passphrase;
      return v1().createBackup(request,{timeoutMs:30000}).then(async result=>{await followTask(result.task_id,'Backup','backup');return result;});
    },{after:()=>refreshBackups()}));
    byId('riRestoreActions').append(action('Check backup & preview restore',async()=>{
      const file=byId('riRestoreFile').files[0],password=byId('riRestorePassword').value;byId('riRestorePassword').value='';
      if(!file)throw Error('Select a backup file first');
      const upload=multipart(file,password);
      const view=progressDialog('Checking the backup');view.update('Uploading and checking '+file.name+'…');
      try{const result=await api('/api/v1/backups/restore/preview',{method:'POST',body:upload.body,headers:{'Content-Type':upload.type},timeoutMs:3600000});view.finish('The backup was checked. Review the preview before restoring.',true);return result;}
      catch(error){view.finish('The backup could not be checked: '+error.message,false);throw error;}
    },{after:renderRestorePreview}));
    kindFilter='';scheduleFormShown=false;
    await refreshBackups();
  }
  // 0.6.1 (SET-12): the backup recovery codes. Only the owner gets their state and the actions; everyone who can open
  // this tool sees whether backups carry the secrets. The codes are shown only after generate, view and regenerate.
  const secretsLabel=(item,current)=>!item.secrets?'no secrets':current&&item.secrets_set&&item.secrets_set!==current?'with secrets (older recovery codes)':'with secrets';
  function saveText(name,text){
    const href=URL.createObjectURL(new Blob([text],{type:'text/plain'})),a=document.createElement('a');
    a.href=href;a.download=name;a.click();setTimeout(()=>URL.revokeObjectURL(href),1000);
  }
  function showRecoveryCodes(result,title){
    const root=byId('riRecoveryCodes');root.replaceChildren();
    if(!result||!Array.isArray(result.codes))return;
    const box=document.createElement('div');box.className='notice';
    box.innerHTML='<strong>'+esc(title)+'</strong><p>Any one of these codes opens the accounts, keys and secret settings in a backup made from now on, and can set a new owner password on the login page. Keep them outside this server (a password manager, or on paper): they are no help when they are only stored here.</p><ol>'
      +result.codes.map(code=>'<li><code>'+esc(code)+'</code></li>').join('')+'</ol>'+(result.message?'<p>'+esc(result.message)+'</p>':'');
    const actions=document.createElement('div');actions.className='riToolActions';
    const hide=document.createElement('button');hide.type='button';hide.textContent='Hide the codes';hide.onclick=()=>showRecoveryCodes(null);
    actions.append(hide);box.append(actions);root.append(box);
  }
  async function renderRecovery(listing){
    const facts=byId('riRecoveryFacts'),form=byId('riRecoveryForm');if(!facts||!form)return;
    const own=generation,included=!!listing.secrets?.included;
    let state=null,reason='Only the owner, signed in with their own account, can make, view, regenerate or lock the recovery codes.';
    // Asked only for the owner: for anyone else the server would refuse it (and note the refusal in the security log).
    if(listing.secrets?.can_manage){
      try{state=await v1().getRecoveryCodes({signal:read.signal,suppressClientError:true});}
      catch(error){reason='The recovery codes could not be read: '+error.message;}
    }
    if(own!==generation)return;
    facts.innerHTML=line('Secrets in new backups',included?'Included, encrypted. One recovery code opens them.':'Left out (this instance has no recovery codes)')
      +(state?line('Recovery codes',state.exists?'8 codes, made '+when(state.created_at)+(state.locked?' · locked':'')+(state.rewrap_pending?' · saved backups are still being updated for these codes':'')+(state.regenerate_advised?' · one of them was used to recover the owner sign-in: regenerate them, whoever holds a code can do that again':''):'None yet')
        +(state.exists?line('Saved backups',Number(state.backups?.with_these_codes||0)+' open with these codes · '+Number(state.backups?.with_older_codes||0)+' need older codes · '+Number(state.backups?.without_secrets||0)+' without secrets'):''):'');
    if(!state){form.innerHTML='<p class="muted">'+esc(reason)+'</p>';return;}
    const secondField=state.two_factor?'<label>Code from your authenticator app<input id="riRecoveryCode" inputmode="numeric" autocomplete="one-time-code" maxlength="16"/></label>':'';
    form.innerHTML='<p class="muted">'+(state.exists
        ?'With recovery codes every backup (manual, scheduled, before an update, before a restore) also carries the accounts, keys and secret settings, encrypted. To move to a new machine: install AutoSourcarr there, create the first owner, restore a backup here and enter one code. A code also sets a new owner password on the login page. Keep the codes outside this server; whoever has a backup file and one code can read its secrets.'
        :'Without recovery codes a backup leaves out the accounts, keys and secret settings, and a restore on a new machine means entering them again. Generate 8 codes to have them carried in every backup, encrypted; any one code opens them. Keep the codes outside this server.')+'</p>'
      +(state.password_required?'<label>Your password (asked again for each of these actions)<input id="riRecoveryPassword" type="password" autocomplete="current-password" maxlength="1024"/></label>'+secondField
        :'<p class="muted">You signed in through your sign-in portal; no password is asked here: AutoSourcarr has none to ask for. Your portal session is the only protection for viewing or replacing these codes and for opening a backup\'s secrets, so switch on the portal\'s own second factor (in Authelia: policy two_factor for this address) and keep its session short.</p>')
      +(state.exists&&!state.locked&&!state.viewable?'<div class="notice"><strong>These codes can no longer be shown</strong><p>Your password changed while they were locked. They still open the backups made with them. Regenerate to get codes you can see.</p></div>':'')
      +'<div id="riRecoveryActions" class="riToolActions"></div>';
    const fresh=extra=>{
      const request={...extra};
      if(state.password_required){
        request.password=byId('riRecoveryPassword').value;byId('riRecoveryPassword').value='';
        if(!request.password)throw Error('Enter your password first.');
        if(state.two_factor){request.code=String(byId('riRecoveryCode').value).trim();byId('riRecoveryCode').value='';if(!request.code)throw Error('Enter the code from your authenticator app.');}
      }
      return request;
    };
    const actions=byId('riRecoveryActions'),again=message=>async result=>{await refreshBackups();if(message)status(typeof message==='function'?message(result):message);};
    if(!state.exists){
      actions.append(action('Generate recovery codes',()=>v1().generateRecoveryCodes(fresh()),{after:async result=>{await refreshBackups();showRecoveryCodes(result,'Your 8 recovery codes');status('Recovery codes made. Save them outside this server now; backups carry the secrets from the next one on.');}}));
      return;
    }
    if(state.locked){
      actions.append(action('Unlock the codes',()=>v1().unlockRecoveryCodes(fresh()),{after:again(result=>result.message||'The recovery codes are unlocked.')}));
      form.insertAdjacentHTML?.('beforeend','<p class="muted">Locked: the codes cannot be viewed, downloaded or regenerated until you unlock them. Backups still carry the secrets.</p>');
      return;
    }
    if(state.viewable){
      actions.append(action('View the codes',()=>v1().viewRecoveryCodes(fresh()),{after:result=>{showRecoveryCodes(result,'Your 8 recovery codes');status('Shown. Hide them when you are done.');}}));
      actions.append(action('Download as a text file',()=>v1().viewRecoveryCodes(fresh({download:true})),{after:result=>{saveText(result.file_name||'autosourcarr-recovery-codes.txt',result.text);status('Downloaded. Move the file off this computer if it is the server.');}}));
    }
    actions.append(action('Regenerate the codes',()=>{
      if(!confirm('Make 8 new recovery codes? The old codes stop working for new backups and for the backups kept here. Copies you downloaded earlier still need the old codes. What those backups carried (passwords, authenticator secrets, tokens, connection secrets) stays valid and is not replaced by this.'))return null;
      return v1().regenerateBackupRecoveryCodes(fresh({confirm:true}));
    },{danger:true,after:async result=>{if(!result){status('Nothing was changed.');return;}await refreshBackups();showRecoveryCodes(result,'Your 8 new recovery codes');status(result.message||'New recovery codes made.');}}));
    actions.append(action('Lock the codes',()=>v1().lockRecoveryCodes(fresh()),{after:async()=>{showRecoveryCodes(null);await refreshBackups();status('Locked. The codes cannot be viewed, downloaded or regenerated until you unlock them; backups still carry the secrets.');}}));
  }
  const weekdays=['sunday','monday','tuesday','wednesday','thursday','friday','saturday'];
  const scheduleStatus={completed:'Completed',failed:'Failed',skipped:'Skipped',cancelled:'Cancelled'};
  function scheduleNext(schedule){
    if(!schedule.enabled)return 'Off';
    if(schedule.next_run_state==='running')return 'Running now (see Tasks)';
    if(schedule.next_run_state==='waiting')return 'Waiting: '+(schedule.waiting||'other work is running')+'. It starts when that is over.';
    if(schedule.next_run_state==='due')return 'Due now; it starts within a few minutes';
    return schedule.next_run_at?when(schedule.next_run_at):'Not planned';
  }
  /** Next and last scheduled backup; refreshed with the list. The form is filled once per opening, so typing is never overwritten. */
  function renderSchedule(schedule){
    const facts=byId('riScheduleFacts'),form=byId('riScheduleForm');
    if(!schedule||!schedule.available){
      facts.innerHTML='';form.innerHTML='<p class="muted">Scheduled backups are not available now (safe mode, or an older server). Backups can still be created and restored here.</p>';scheduleFormShown=false;return;
    }
    const last=schedule.last;
    facts.innerHTML=line('Next scheduled backup',scheduleNext(schedule))
      +line('Last scheduled backup',last?when(last.at)+' · '+(scheduleStatus[last.status]||last.status)+(last.message?' · '+last.message:''):'None yet')
      +line('Scheduled backups kept now',Number(schedule.kept||0)+' · '+(Number(schedule.kept_bytes||0)/1048576).toFixed(1)+' MiB');
    if(scheduleFormShown)return;
    scheduleFormShown=true;
    form.innerHTML=(schedule.problem?'<div class="notice"><strong>A schedule setting is not valid</strong><p>'+esc(schedule.problem)+'</p></div>':'')
      +'<label class="checkLabel"><input id="riScheduleEnabled" type="checkbox"/> Take a backup every day</label>'
      +'<label>Time of day (server time, '+esc(schedule.time_zone||'TZ')+')<input id="riScheduleTime" type="time" required/></label>'
      +'<label>Daily backups to keep (the newest ones, 1 to 365)<input id="riScheduleDaily" type="number" min="1" max="365" step="1" inputmode="numeric"/></label>'
      +'<label>Weekly backups to keep (0 to 104; 0 keeps none)<input id="riScheduleWeekly" type="number" min="0" max="104" step="1" inputmode="numeric"/></label>'
      +'<label>The weekly backup is the one taken on<select id="riScheduleWeekday">'+weekdays.map(day=>'<option value="'+day+'">'+day[0].toUpperCase()+day.slice(1)+'</option>').join('')+'</select></label>'
      +'<label>Monthly backups to keep (the first of each month, 0 to 120; 0 keeps none)<input id="riScheduleMonthly" type="number" min="0" max="120" step="1" inputmode="numeric"/></label>'
      +'<p class="muted">One backup is made each day at this time, without a passphrase (a passphrase is never saved) and without the portable catalogue export. A backup missed because AutoSourcarr was off is made once shortly after the start. It waits while a restore, a reset or another backup runs, and is skipped when the data folder is nearly full. After each scheduled backup, older scheduled backups beyond these numbers are deleted; one backup can count as daily, weekly and monthly. The same settings are in Application settings under Backup &amp; restore (BACKUP_SCHEDULE_…) and can be set as environment variables.</p>'
      +'<div id="riScheduleActions" class="riToolActions"></div>';
    byId('riScheduleEnabled').checked=!!schedule.enabled;byId('riScheduleTime').value=schedule.time||'03:00';
    byId('riScheduleDaily').value=String(schedule.keep_daily??7);byId('riScheduleWeekly').value=String(schedule.keep_weekly??4);
    byId('riScheduleWeekday').value=schedule.weekday||'sunday';byId('riScheduleMonthly').value=String(schedule.keep_monthly??0);
    byId('riScheduleActions').append(action('Save schedule',async()=>{
      const count=(id,label,min,max)=>{const text=String(byId(id).value).trim(),value=Number(text);if(!/^[0-9]+$/.test(text)||value<min||value>max)throw Error(label+': use a whole number from '+min+' to '+max+'.');return value;};
      const time=String(byId('riScheduleTime').value).trim();
      if(!/^([01]?[0-9]|2[0-3]):[0-5][0-9]$/.test(time))throw Error('Time of day: use the 24-hour form HH:MM, for example 03:00.');
      const values={BACKUP_SCHEDULE_ENABLED:!!byId('riScheduleEnabled').checked,BACKUP_SCHEDULE_TIME:time,
        BACKUP_SCHEDULE_KEEP_DAILY:count('riScheduleDaily','Daily backups to keep',1,365),BACKUP_SCHEDULE_KEEP_WEEKLY:count('riScheduleWeekly','Weekly backups to keep',0,104),
        BACKUP_SCHEDULE_WEEKDAY:byId('riScheduleWeekday').value,BACKUP_SCHEDULE_KEEP_MONTHLY:count('riScheduleMonthly','Monthly backups to keep',0,120)};
      const current=await v1().getSettings({suppressClientError:true});
      return v1().saveSettings({revision:current.revision,values});
    },{after:async()=>{scheduleFormShown=false;await refreshBackups();status('Schedule saved. It is in use now; no restart is needed.');}}));
  }
  function renderRestorePreview(result){
    staged=result;
    const rows=(result.databases||[]).flatMap(db=>db.tables.map(t=>`<tr><td>${esc(db.name)}</td><td>${esc(t.table)}</td><td>${t.current??'—'}</td><td>${t.backup??'—'}</td></tr>`)).join('');
    const list=(title,items)=>items&&items.length?`<p><strong>${esc(title)}</strong>: ${items.map(esc).join(', ')}</p>`:'';
    const settings=result.settings||{};
    byId('riRestorePreview').innerHTML=`<div class="notice"><strong>Backup checked</strong><p>From ${esc(when(result.backup?.created_at))} · AutoSourcarr ${esc(result.backup?.app_version)} · format ${Number(result.backup?.format_version)}</p><p>${esc(result.version_check?.message)}</p>${result.decisions_warning?'<p><strong>'+esc(result.decisions_warning)+'</strong></p>':''}${result.chapter_provenance_warning?'<p><strong>'+esc(result.chapter_provenance_warning)+'</strong></p>':''}<div class="riTableScroll"><table><thead><tr><th>Database</th><th>Table</th><th>Now</th><th>Backup</th></tr></thead><tbody>${rows}</tbody></table></div>${settings.included?`<p>${Number(settings.changed.length)} setting values change.</p>`:'<p>The backup has no settings; current settings stay.</p>'}${list('Secrets kept from this instance',settings.secrets_kept_from_this_instance)}${list('Secrets to enter again after the restore',settings.secrets_to_enter_again)}<div id="riRestoreSecrets"></div><p class="muted">${esc(result.effect)}</p><label>Type RESTORE THIS INSTANCE<input id="riRestoreConfirmation" autocomplete="off"/></label><div id="riRestoreApply"></div></div>`;
    renderRestoreSecrets(result);
    byId('riRestoreApply').append(action('Restore at the next start',()=>{
      if(byId('riRestoreConfirmation').value!=='RESTORE THIS INSTANCE')throw Error('Type RESTORE THIS INSTANCE to confirm.');
      const ticked=[...document.querySelectorAll('.riRestoreDiffers:checked')].map(box=>box.value);
      return instanceId().then(before=>v1().applyBackupRestore({stage_id:staged.stage_id,preview_token:staged.preview_token,confirm:true,...(ticked.length?{restore_settings:ticked}:{})}).then(result=>({...result,before})));
    },{danger:true,after:async result=>{status(result.message);if(result.restarting)await followRestart(result.message,result.before);return refreshBackups().catch(error=>status('The backup list could not be refreshed: '+error.message));}}));
  }
  /** 0.6.1 (SET-12): the code prompt of a restore. Without a code the restore leaves the secrets out, as before. */
  function renderRestoreSecrets(result){
    const root=byId('riRestoreSecrets'),secrets=result.secrets;if(!root)return;
    if(!secrets){root.innerHTML='';return;}
    if(!secrets.present){root.innerHTML='<p><strong>Secrets</strong>: '+esc(secrets.message||'This backup carries no secrets.')+'</p>';return;}
    if(secrets.opened){
      const names=secrets.opened.secret_settings||[],differs=secrets.opened.differs_from_current||[],turned=secrets.opened.accounts_changes||{};
      // 0.6.1 (audit s40): what the restore turns back is named; a secret that differs from the current one comes back only when ticked.
      const back=[['Removed (not in the backup)',turned.removed],['Come back (not on this instance now)',turned.come_back],['Get the backup\'s password again',turned.password_from_backup],['Two-factor sign-in is off again',turned.two_factor_off_again]]
        .filter(row=>row[1]&&row[1].length).map(row=>'<p><strong>'+esc(row[0])+'</strong>: '+row[1].map(esc).join(', ')+'</p>').join('');
      root.innerHTML='<div class="notice"><strong>Secrets opened with a recovery code</strong><p>'+esc(secrets.opened.message)+'</p><p>'+Number(secrets.opened.accounts||0)+' accounts and '+Number(secrets.opened.keys||0)+' keys are in the backup'
        +(secrets.opened.take_accounts?' and replace this instance\'s':'; this instance keeps its own')+'. '+names.length+' secret settings are in the backup'+(names.length?': '+names.map(esc).join(', '):'')+'.'
        +(secrets.opened.recovery_codes_taken?' This instance has no recovery codes yet, so it takes over the codes of the backup.':'')+'</p>'+back
        +(differs.length?'<p><strong>These differ from the current ones and stay as they are now unless you tick them</strong> (a token or password you replaced since the backup would come back):</p>'
          +differs.map(name=>'<label class="checkLabel"><input type="checkbox" class="riRestoreDiffers" value="'+esc(name)+'"/> Bring back '+esc(name)+'</label>').join(''):'')+'</div>';
      return;
    }
    root.innerHTML='<div class="notice"><strong>This backup carries secrets</strong><p>'+esc(secrets.message)+'</p>'
      +'<label>Recovery code (leave empty to restore without the secrets)<input id="riRestoreCode" autocomplete="off" spellcheck="false" autocapitalize="characters" maxlength="128" placeholder="XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX-XXXX"/></label>'
      +'<label class="checkLabel"><input id="riRestoreAccounts" type="checkbox"/> Also replace the accounts and keys of this instance by those in the backup (for a move to a new machine). After the restart you sign in with an account of the backup.</label>'
      +'<label>Your password here (only when replacing the accounts)<input id="riRestoreOwnerPassword" type="password" autocomplete="current-password" maxlength="1024"/></label>'
      +'<label>Code from your authenticator app (only if you use two-factor sign-in here)<input id="riRestoreOwnerCode" inputmode="numeric" autocomplete="one-time-code" maxlength="16"/></label>'
      +'<p class="muted">Only the owner can open the secrets. A wrong code changes nothing; after 5 wrong codes the backup must be checked again. Sign-in settings (how people sign in) always stay as they are on this instance.</p><div id="riRestoreUnlock" class="riToolActions"></div></div>';
    byId('riRestoreUnlock').append(action('Open the secrets with this code',()=>{
      const code=String(byId('riRestoreCode').value).trim(),take=!!byId('riRestoreAccounts').checked;
      if(!code)throw Error('Enter a recovery code, or restore without the secrets.');
      const request={stage_id:result.stage_id,preview_token:result.preview_token,recovery_code:code,take_accounts:take};
      if(take){request.password=byId('riRestoreOwnerPassword').value;request.code=String(byId('riRestoreOwnerCode').value).trim();}
      byId('riRestoreOwnerPassword').value='';byId('riRestoreOwnerCode').value='';
      return v1().unlockBackupRestoreSecrets(request);
    },{after:opened=>{byId('riRestoreCode').value='';result.secrets={...secrets,opened};renderRestoreSecrets(result);status('The recovery code opened the secrets. Confirm the restore below.');}}));
  }
  function previewSaved(item,label){
    return action(label||(item.protected?'Restore (needs passphrase)':'Restore'),()=>{
      const passphrase=item.protected?byId('riRestorePassword').value:'';if(item.protected)byId('riRestorePassword').value='';
      const view=progressDialog('Checking the backup');view.update('Checking the backup from '+when(item.created_at)+'…');
      return Promise.resolve().then(()=>v1().previewBackupRestore(passphrase?{backup_id:item.id,passphrase}:{backup_id:item.id},{timeoutMs:600000}))
        .then(result=>{view.finish('The backup was checked. Review the preview before restoring.',true);return result;},error=>{view.finish('The backup could not be checked: '+error.message,false);throw error;});
    },{after:renderRestorePreview});
  }
  function noticeBox(title,lines){
    const box=document.createElement('div');box.className='notice';
    box.innerHTML=`<strong>${esc(title)}</strong>`+lines.filter(Boolean).map(line=>'<p>'+esc(line)+'</p>').join('');
    const actions=document.createElement('div');actions.className='riToolActions';box.append(actions);return {box,actions};
  }
  function renderNotices(result){
    const root=byId('riBackupNotice');root.replaceChildren();
    const safe=result.safe_mode;
    if(safe){
      const {box,actions}=noticeBox(safe.status==='rolled-back'?'Update rolled back — safe mode':'Update paused — safe mode',[safe.message,safe.previous_version_hint,safe.error,safe.retry_pending?'A retry is armed: restart AutoSourcarr to run the update again.':null]);
      if(!safe.retry_pending&&(safe.actions||[]).includes('retry'))actions.append(action('Retry the update',()=>{
        if(!confirm('Take a fresh backup now and run the update again at the next start?'))return;
        return v1().retryBackupUpdate({confirm:true});
      },{after:result=>{if(result)status(result.message);return refreshBackups();}}));
      const named=result.items.find(item=>item.id===safe.backup_id);
      if((safe.actions||[]).includes('restore')&&named)actions.append(previewSaved(named,'Restore the backup from '+when(named.created_at)));
      if((safe.actions||[]).includes('migrate-without-backup')&&safe.preview_token)actions.append(action('Migrate without a backup',()=>{
        if(!confirm('Migrate at the next start WITHOUT a backup? If the migration fails, there is nothing to roll back to.'))return;
        return v1().migrateWithoutBackup({confirm:true,preview_token:safe.preview_token});
      },{danger:true,after:result=>{if(result)status(result.message);return refreshBackups();}}));
      root.append(box);
    }
    if(result.restore_pending){
      const {box,actions}=noticeBox('Restore armed',['The backup from '+when(result.restore_pending.backup_created_at)+' is restored at the next start. Until then changes are refused.',
        result.restore_pending.secrets?'Its secrets were opened with a recovery code: the secret settings are restored'+(result.restore_pending.secrets.take_accounts?', and the accounts and keys of the backup replace this instance\'s.':'; the accounts and keys of this instance stay.'):null]);
      actions.append(action('Cancel the restore',()=>v1().cancelBackupRestore(),{after:()=>refreshBackups()}));root.append(box);
    }
    if(result.restore){
      const {box,actions}=noticeBox(result.restore.status==='restored'?'Backup restored':'Restore not applied',[result.restore.message,result.restore.error]);
      actions.append(action('Keep current',()=>v1().dismissBackupUpdateNotice(),{after:()=>refreshBackups()}));root.append(box);
    }
    const update=result.update;
    if(update){
      const backup=result.items.find(item=>item.id===update.backup_id);
      const lines=[update.message];
      if(backup&&!backup.schema_matches_build)lines.push('This backup is at the database schema of '+(update.from_version||'the previous version')+'. To go back, run AutoSourcarr '+(update.from_version||'(the previous image)')+' again and restore this backup there; restoring it here would upgrade it again.');
      const {box,actions}=noticeBox('Updated to '+update.to_version,lines);
      if(backup&&backup.schema_matches_build)actions.append(previewSaved(backup,'Roll back to the backup from '+when(update.backup_created_at)));
      else if(backup)actions.append(downloadLink(backup,'Download the backup from '+when(update.backup_created_at)));
      actions.append(action('Keep current',()=>v1().dismissBackupUpdateNotice(),{after:()=>refreshBackups()}));
      root.append(box);
    }
  }
  async function refreshBackups(){
    const own=generation,result=await v1().listBackups({signal:read.signal,suppressClientError:true});if(own!==generation)return;
    renderNotices(result);
    renderSchedule(result.schedule);
    renderRecovery(result).catch(error=>{if(own===generation)status(error.message);});
    // The kind of each backup, with a filter (0.6.1): a chip per kind that exists or can exist, with its count.
    const kinds=[...new Set([...(Array.isArray(result.kinds)&&result.kinds.length?result.kinds:backupKinds),...result.items.map(item=>item.kind)])];
    if(kindFilter&&!kinds.includes(kindFilter))kindFilter='';
    const chips=byId('riBackupKinds');chips.replaceChildren();
    for(const kind of ['',...kinds]){
      const chip=document.createElement('button');chip.type='button';chip.setAttribute('data-backup-kind',kind);
      chip.textContent=(kind?kindLabel(kind):'All')+' ('+(kind?result.items.filter(item=>item.kind===kind).length:result.items.length)+')';
      chip.className=kind===kindFilter?'active':'';chip.setAttribute('aria-pressed',String(kind===kindFilter));
      chip.onclick=()=>{kindFilter=kind;return refreshBackups().catch(error=>status(error.message));};chips.append(chip);
    }
    const shown=result.items.filter(item=>!kindFilter||item.kind===kindFilter);
    const root=byId('riBackupList');root.replaceChildren();
    if(!result.items.length)root.textContent='No backups saved yet.';
    else if(!shown.length)root.textContent='No '+kindLabel(kindFilter).toLowerCase()+' backups saved.';
    for(const item of shown){
      const row=document.createElement('div');row.className='riBackupRow';row.innerHTML=`<span>${esc(when(item.created_at))} · ${esc(kindLabel(item.kind))} · ${(item.bytes/1048576).toFixed(1)} MiB · ${Number(item.entries)} entries${item.protected?' · password protected':''} · ${esc(secretsLabel(item,result.secrets?.codes))}</span>`;
      row.append(downloadLink(item));
      row.append(previewSaved(item));
      row.append(action('Delete backup',async()=>{
        if(!confirm('Permanently delete this backup? Download a copy first if you need to keep it.'))return;
        return v1().deleteBackup(item.id);
      },{danger:true,after:()=>refreshBackups()}));root.append(row);
    }
    status(`${kindFilter?shown.length+' of ':''}${result.items.length} backups · manual backups kept: up to ${Number(result.limits?.manual)} · automatic and before-restore: newest ${Number(result.limits?.automatic_kept)} each · scheduled: by the schedule`);
  }
  async function openReview(){
    if(!show('Matching evidence & reviewed decisions'))return;
    body.innerHTML='<p class="muted">Review recorded matching, separate-work decisions and automatic merge evidence in one place. The existing match matrix and merge-history inspectors retain full evidence. Bulk actions here remember separate works and preserve all library data.</p><label>Work ID for the audit trail<input id="riAuditEntry" type="number" min="1" placeholder="Leave empty for recent history"/></label><div class="riToolActions" id="riAuditActions"></div><div id="riAuditResults"></div><details><summary>Review several separate-work decisions</summary><label>One exact pair per line<textarea id="riReviewPairs" rows="4" placeholder="12, 34&#10;56, 78"></textarea></label><div class="riToolActions" id="riReviewActions"></div><div id="riReviewPreview"></div></details>';
    byId('riAuditActions').append(action('Load evidence',()=>api('/api/v1/review-workbench'+(byId('riAuditEntry').value?'/entries/'+encodeURIComponent(byId('riAuditEntry').value):'')),{after:renderAudit}));
    byId('riReviewActions').append(action('Preview separate-work decisions',()=>{
      const pairs=byId('riReviewPairs').value.trim().split(/\n/).map(line=>line.split(',').map(v=>Number(v.trim())));
      return api('/api/v1/review-workbench/preview',{method:'POST',body:JSON.stringify({pairs})});
    },{after:result=>{
      review=result;byId('riReviewPreview').innerHTML='<ul>'+result.items.map(item=>`<li>${item.entries.map(e=>esc(e.preferred_title)+' (#'+e.id+')').join(' / ')} — ${esc(item.effect)}</li>`).join('')+'</ul><p class="muted">'+esc(result.undo)+'</p><div id="riReviewApply"></div>';
      byId('riReviewApply').append(action('Confirm reviewed separations',()=>api('/api/v1/review-workbench/apply',{method:'POST',body:JSON.stringify({pairs:review.items.map(item=>item.pair),revision:review.revision})}),{after:async result=>{
        byId('riReviewPreview').textContent=`${result.applied} reviewed decisions saved.`+(result.failure?' '+result.failure:'');renderAudit(await api('/api/v1/review-workbench'));
      }}));
    }}));
    const own=generation;const result=await api('/api/v1/review-workbench',{signal:read.signal,suppressClientError:true});if(own===generation)renderAudit(result);
    if(own===generation)await window.AutoSourcarrArrControls?.review({body,action,write,status,signal:read.signal});
  }
  function renderAudit(result){
    // Phase 8E: one decision log; every row names who made the decision (account, key or automatic).
    const who=actor=>actor?(actor.kind==='automatic'?'Automatic':actor.kind==='key'?'Key '+actor.name:actor.kind==='upgrade'?'Upgrade '+actor.name:actor.name):'Unknown';
    const rows=result.decisions.map(r=>({at:r.at,kind:r.kind,entry:r.entries[0],actor:who(r.actor),detail:r.reason+(r.records.length?' · '+r.records.join(', '):'')+(r.undo_of?' · undoes #'+r.undo_of:'')}));
    byId('riAuditResults').innerHTML='<p class="muted">'+esc(result.note)+'</p><div class="riTableScroll"><table><thead><tr><th>Date</th><th>Decision / evidence</th><th>Who</th><th>Work</th></tr></thead><tbody>'+rows.map(r=>`<tr><td>${esc(new Date(r.at).toLocaleString())}</td><td><strong>${esc(r.kind)}</strong><br>${esc(r.detail)}</td><td>${esc(r.actor)}</td><td>${r.entry?Number(r.entry):'Historical'}</td></tr>`).join('')+'</tbody></table></div><ul class="riReviewBatches">'+result.bulk_actions.map(b=>`<li>Reviewed batch #${Number(b.id)} · ${Number(b.items)} ${Number(b.items)===1?'item':'items'} · ${esc(who(b.actor))} · ${esc(new Date(b.created_at).toLocaleString())}${b.undone_at?' · undone by '+esc(who(b.undone_by))+' '+esc(new Date(b.undone_at).toLocaleString()):''}</li>`).join('')+'</ul><div id="riReviewUndoActions" class="riToolActions"></div>';
    if(result.entry){
      const evidence=document.createElement('details');evidence.open=true;
      evidence.innerHTML=`<summary>Current work evidence: ${esc(result.entry.preferred_title)}</summary><p class="muted">${result.entry.title_manual?'Manual title.':'Automatic title.'} The 0.94 automatic title floor and original-member/edition gates remain enforced.</p><div class="riTableScroll"><table><thead><tr><th>Source record (source / manga)</th></tr></thead><tbody>${(result.entry.records||[]).map(r=>`<tr><td>${esc(String(r).replace(':',' / '))}</td></tr>`).join('')}</tbody></table></div>`;
      byId('riAuditResults').prepend(evidence);
    }
    const merges=document.createElement('div');merges.className='riToolActions';
    for(const event of result.automatic_merges.items)merges.append(action('Inspect merge '+event.id,()=>api('/api/v1/duplicates/history/'+event.id),{after:detail=>{
      const box=document.createElement('details');box.open=true;const label=document.createElement('summary');label.textContent='Recorded merge evidence '+detail.id;const pre=document.createElement('pre');pre.textContent=JSON.stringify(detail,null,2);box.append(label,pre);byId('riAuditResults').append(box);
    }}));
    byId('riAuditResults').append(merges);
    for(const item of result.bulk_actions.filter(a=>!a.undone_at))byId('riReviewUndoActions').append(action('Undo reviewed batch #'+Number(item.id),()=>api('/api/v1/review-workbench/'+encodeURIComponent(item.id)+'/undo',{method:'POST',body:'{}'}),{after:async()=>renderAudit(await api('/api/v1/review-workbench'))}));
    status(`${rows.length} retained audit events shown.`);
  }
  function openTool(kind){
    window.AutoSourcarrReimagined?.closeNavigation?.();
    const operation={queue:openQueue,history:openHistory,backups:openBackups,review:openReview,identities:openIdentities,sharing:openSharing,research:async()=>{
      if(show('Freshness, performance & engine compatibility'))await window.AutoSourcarrArrControls.status({body,action,write,status,signal:read.signal});
    }}[kind];
    if(operation){const pending=operation(),own=generation,signal=read.signal;pending.catch(error=>{if(own===generation&&dialog.open&&!signal.aborted)status(error.message);});}
  }
  // Legacy navigation assigns every nav button a Browse fallback. Tool buttons
  // have their own owner and must not trigger source discovery as a side effect.
  for(const button of document.querySelectorAll('.appNav [data-instance-tool]'))button.onclick=event=>{
    event.preventDefault();event.stopPropagation();openTool(button.dataset.instanceTool);
  };
  document.addEventListener('click',event=>{
    const sharedGallery=event.target.closest('[data-gallery-policy-source]');if(sharedGallery){openGallerySource(sharedGallery.dataset.galleryPolicySource);return;}
    const gallery=event.target.closest('[data-gallery-policy]');if(gallery){openGalleryPolicy(gallery.dataset.galleryPolicy);return;}
    const manga=event.target.closest('[data-manage-entry]');if(manga){manage(Number(manga.dataset.manageEntry));return;}
    const tool=event.target.closest('[data-instance-tool]');if(!tool)return;
    openTool(tool.dataset.instanceTool);
  });
  window.AutoSourcarrInstanceTools={manage};
})();
