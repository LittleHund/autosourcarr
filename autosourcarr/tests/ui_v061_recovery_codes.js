'use strict';
// 0.6.1 (SET-12): Settings → Backup & restore has a "Recovery codes" section (generate, view, download as a text
// file, regenerate, lock and unlock, which saved backups carry secrets) for the owner, tells everyone else that it is
// the owner's, and the restore preview asks for a recovery code when the backup carries a secrets part.
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const vm=require('node:vm');
const source=fs.readFileSync(path.join(__dirname,'../app/static/instance-tools.js'),'utf8');
const client=fs.readFileSync(path.join(__dirname,'../app/static/generated/api-client.js'),'utf8');
const settle=async()=>{for(let i=0;i<10;i++)await new Promise(resolve=>setImmediate(resolve));};
const id=letter=>letter.repeat(32);
const codes=Array.from({length:8},(_,index)=>Array(8).fill('ABC'+(index+2)).join('-'));
const backup=(letter,extra)=>({id:id(letter),kind:'manual',created_at:'2026-12-20T02:00:00Z',bytes:2097152,entries:3,files:4,protected:false,schema_matches_build:true,secrets:false,secrets_set:null,...extra});
const listing=(included,items)=>({items,kinds:['manual','scheduled','automatic','pre-restore'],schedule:{available:false},limits:{manual:10,automatic_kept:3},
  secrets:{included,codes:included?'set-new':null,contains:[],can_manage:true}});
const state=extra=>({exists:true,count:8,set:'set-new',created_at:'2026-12-20T10:00:00Z',locked:false,viewable:true,readable:true,rewrap_pending:false,
  backups:{with_these_codes:1,with_older_codes:1,without_secrets:1},password_required:true,two_factor:false,...extra});
const shown=extra=>({...state(extra),codes,file_name:'autosourcarr-recovery-codes.txt',text:'AutoSourcarr backup recovery codes\n'+codes.join('\n')+'\n'});

async function harness(routes){
  const nodes=new Map(),calls=[],files=[];let created=0;
  function node(key){
    // Setting innerHTML replaces the elements inside, as in a browser: the ones it names start empty again.
    if(!nodes.has(key))nodes.set(key,{id:key,open:false,disabled:false,textContent:'',html:'',value:'',checked:false,files:[],children:[],className:'',href:'',download:'',attributes:{},
      get innerHTML(){return this.html;},set innerHTML(value){this.html=String(value);for(const match of this.html.matchAll(/ id="([^"]+)"/g)){const inner=node(match[1]);inner.children=[];inner.value='';inner.checked=false;inner.html='';}},
      replaceChildren(...children){this.children=children;},append(...children){this.children.push(...children);},
      addEventListener(){},showModal(){this.open=true;},close(){this.open=false;},focus(){},click(){if(this.download)files.push({name:this.download,href:this.href});},
      style:{},hidden:false,isConnected:true,classList:{add(){},remove(){},toggle(){}},setAttribute(name,value){this.attributes[name]=String(value);},remove(){},querySelector(selector){return node(this.id+' '+selector);}});
    return nodes.get(key);
  }
  const nav=node('nav-tool');nav.dataset={instanceTool:'backups'};
  const document={activeElement:nav,body:{append(){}},getElementById:node,createElement:tag=>{const n=node('created-'+(created++));n.tag=tag;return n;},
    querySelectorAll:selector=>selector==='.appNav [data-instance-tool]'?[nav]:[],addEventListener(){}};
  const api=async(url,options={})=>{
    const method=options.method||'GET',body=options.body?JSON.parse(options.body):undefined;
    calls.push({url,method,body});
    const route=routes[method+' '+url];
    if(!route)throw Error('Unexpected request '+method+' '+url);
    return route(body);
  };
  const blobs=[];
  const context=vm.createContext({window:{AutoSourcarrReimagined:{closeNavigation(){}}},document,api,AbortController,TextEncoder,setTimeout,confirm:()=>true,
    Blob:class{constructor(parts){this.text=parts.join('');blobs.push(this.text);}},URL:{createObjectURL:()=>'blob:codes',revokeObjectURL(){}},
    esc:value=>String(value??'').replace(/&/g,'&amp;').replace(/</g,'&lt;'),matchMedia:()=>({matches:false})});
  vm.runInContext(client,context);vm.runInContext(source,context);
  nav.onclick({preventDefault(){},stopPropagation(){}});
  await settle();
  const buttons=()=>node('riRecoveryActions').children.map(button=>button.textContent);
  const press=async(label,holder='riRecoveryActions')=>{
    const button=node(holder).children.find(item=>item.textContent===label);
    assert.ok(button,label+' is offered in '+holder+': '+node(holder).children.map(item=>item.textContent).join(', '));
    button.onclick();await settle();
  };
  return {node,calls,files,blobs,buttons,press};
}
const fact=(html,label)=>{const match=new RegExp('<span>'+label+'</span><strong>([^<]*)</strong>').exec(html);assert.ok(match,label+' is shown: '+html);return match[1];};
const sent=(calls,url)=>calls.filter(call=>call.url===url&&call.method==='POST').map(call=>call.body);

(async()=>{
  // 1. The owner, no codes yet: backups leave the secrets out and say so; generating asks for the password and shows the codes once.
  {
    let current={exists:false,count:8,backups:{with_these_codes:0,with_older_codes:0,without_secrets:1},password_required:true,two_factor:false};
    let included=false;
    const view=await harness({
      'GET /api/v1/backups':()=>listing(included,[backup('a')]),
      'GET /api/v1/recovery-codes':()=>current,
      'POST /api/v1/recovery-codes/generate':()=>{current=state({backups:{with_these_codes:0,with_older_codes:0,without_secrets:1}});included=true;return shown();},
    });
    const facts=view.node('riRecoveryFacts').innerHTML;
    assert.equal(fact(facts,'Secrets in new backups'),'Left out (this instance has no recovery codes)');
    assert.equal(fact(facts,'Recovery codes'),'None yet');
    const form=view.node('riRecoveryForm').innerHTML;
    assert.match(form,/Keep the codes outside this server/);
    assert.match(form,/<label>Your password[^<]*<input id="riRecoveryPassword" type="password" autocomplete="current-password"/);
    assert.ok(!form.includes('riRecoveryCode"'),'no authenticator field without two-factor sign-in');
    assert.deepEqual(view.buttons(),['Generate recovery codes']);
    assert.match(view.node('riBackupList').children[0].innerHTML,/· no secrets<\/span>/);
    // Without the password nothing is sent.
    await view.press('Generate recovery codes');
    assert.equal(sent(view.calls,'/api/v1/recovery-codes/generate').length,0);
    assert.match(view.node('riInstanceStatus').textContent,/Enter your password first/);
    view.node('riRecoveryPassword').value='owner-password';
    await view.press('Generate recovery codes');
    assert.deepEqual(sent(view.calls,'/api/v1/recovery-codes/generate'),[{password:'owner-password'}]);
    const box=view.node('riRecoveryCodes').children[0];
    assert.ok(box&&codes.every(code=>box.innerHTML.includes('<code>'+code+'</code>')),'the 8 codes are shown');
    assert.match(box.innerHTML,/Keep them outside this server/);
    assert.equal(fact(view.node('riRecoveryFacts').innerHTML,'Secrets in new backups'),'Included, encrypted. One recovery code opens them.');
    assert.match(view.node('riInstanceStatus').textContent,/Save them outside this server now/);
    // Hiding removes them from the page.
    box.children[0].children[0].onclick();
    assert.equal(view.node('riRecoveryCodes').children.length,0);
  }

  // 2. Codes exist, two-factor sign-in: view, download as a text file, regenerate (confirmed, old copies named), lock.
  {
    let current=state({two_factor:true});
    const view=await harness({
      'GET /api/v1/backups':()=>listing(true,[backup('a',{secrets:true,secrets_set:'set-new'}),backup('b',{secrets:true,secrets_set:'set-old'}),backup('c')]),
      'GET /api/v1/recovery-codes':()=>current,
      'POST /api/v1/recovery-codes/view':()=>shown({two_factor:true}),
      'POST /api/v1/recovery-codes/regenerate':()=>({...shown({two_factor:true}),message:'New codes were made. Copies you downloaded earlier still need the old codes.'}),
      'POST /api/v1/recovery-codes/lock':()=>{current=state({two_factor:true,locked:true,viewable:false});return current;},
      'POST /api/v1/recovery-codes/unlock':()=>{current=state({two_factor:true});return current;},
    });
    const facts=view.node('riRecoveryFacts').innerHTML;
    assert.equal(fact(facts,'Recovery codes'),'8 codes, made '+new Date('2026-12-20T10:00:00Z').toLocaleString());
    assert.equal(fact(facts,'Saved backups'),'1 open with these codes · 1 need older codes · 1 without secrets');
    assert.match(view.node('riRecoveryForm').innerHTML,/<input id="riRecoveryCode" inputmode="numeric" autocomplete="one-time-code"/);
    assert.deepEqual(view.buttons(),['View the codes','Download as a text file','Regenerate the codes','Lock the codes']);
    const rows=view.node('riBackupList').children.map(row=>row.innerHTML);
    assert.match(rows[0],/· with secrets<\/span>/);assert.match(rows[1],/· with secrets \(older recovery codes\)<\/span>/);assert.match(rows[2],/· no secrets<\/span>/);
    const fill=()=>{view.node('riRecoveryPassword').value='owner-password';view.node('riRecoveryCode').value=' 123456 ';};
    // The code from the app is asked for too.
    view.node('riRecoveryPassword').value='owner-password';
    await view.press('View the codes');
    assert.equal(sent(view.calls,'/api/v1/recovery-codes/view').length,0);
    assert.match(view.node('riInstanceStatus').textContent,/Enter the code from your authenticator app/);
    fill();await view.press('View the codes');
    assert.deepEqual(sent(view.calls,'/api/v1/recovery-codes/view'),[{password:'owner-password',code:'123456'}]);
    assert.equal(view.node('riRecoveryPassword').value,'','the password does not stay in the field');
    assert.ok(view.node('riRecoveryCodes').children[0].innerHTML.includes(codes[7]));
    fill();await view.press('Download as a text file');
    assert.deepEqual(sent(view.calls,'/api/v1/recovery-codes/view')[1],{download:true,password:'owner-password',code:'123456'});
    assert.deepEqual(view.files.map(file=>file.name),['autosourcarr-recovery-codes.txt']);
    assert.ok(view.blobs[0].includes(codes[0])&&view.blobs[0].startsWith('AutoSourcarr backup recovery codes'));
    fill();await view.press('Regenerate the codes');
    assert.deepEqual(sent(view.calls,'/api/v1/recovery-codes/regenerate'),[{confirm:true,password:'owner-password',code:'123456'}]);
    assert.match(view.node('riRecoveryCodes').children[0].innerHTML,/Your 8 new recovery codes/);
    assert.match(view.node('riRecoveryCodes').children[0].innerHTML,/downloaded earlier still need the old codes/);
    fill();await view.press('Lock the codes');
    assert.deepEqual(sent(view.calls,'/api/v1/recovery-codes/lock'),[{password:'owner-password',code:'123456'}]);
    // Locked: nothing to view or regenerate, only unlock; the shown codes are gone.
    assert.deepEqual(view.buttons(),['Unlock the codes']);
    assert.equal(view.node('riRecoveryCodes').children.length,0);
    assert.match(fact(view.node('riRecoveryFacts').innerHTML,'Recovery codes'),/· locked$/);
    assert.match(view.node('riInstanceStatus').textContent,/backups still carry the secrets/);
    fill();await view.press('Unlock the codes');
    assert.deepEqual(view.buttons(),['View the codes','Download as a text file','Regenerate the codes','Lock the codes']);
  }

  // 3. Declining the confirmation sends nothing; codes that can no longer be shown offer only regenerate and lock.
  {
    const view=await harness({
      'GET /api/v1/backups':()=>listing(true,[]),
      'GET /api/v1/recovery-codes':()=>state({viewable:false,password_required:false}),
    });
    assert.deepEqual(view.buttons(),['Regenerate the codes','Lock the codes']);
    assert.match(view.node('riRecoveryForm').innerHTML,/These codes can no longer be shown/);
    assert.match(view.node('riRecoveryForm').innerHTML,/signed in through your sign-in portal/);
    assert.ok(!view.node('riRecoveryForm').innerHTML.includes('riRecoveryPassword'));
  }

  // 4. An admin: sees whether backups carry secrets, and that the codes are the owner's.
  {
    const view=await harness({
      'GET /api/v1/backups':()=>{const answer=listing(true,[backup('a',{secrets:true,secrets_set:'set-new'})]);answer.secrets.can_manage=false;return answer;},
    });
    assert.ok(!view.calls.some(call=>call.url.startsWith('/api/v1/recovery-codes')),'an admin never asks for the owner-only route');
    assert.equal(fact(view.node('riRecoveryFacts').innerHTML,'Secrets in new backups'),'Included, encrypted. One recovery code opens them.');
    assert.match(view.node('riRecoveryForm').innerHTML,/Only the owner, signed in with their own account, can make, view, regenerate or lock the recovery codes/);
    assert.equal(view.node('riRecoveryActions').children.length,0);
  }

  // 5. Restore: a backup with a secrets part asks for a code; without one the restore goes on as before.
  {
    const preview=secrets=>({stage_id:id('s'),preview_token:'token-1',backup:{created_at:'2026-12-20T02:00:00Z',app_version:'0.6.1',format_version:4},version_check:{message:'ok'},
      databases:[],settings:{included:true,changed:[]},effect:'Applied at the next start.',secrets});
    const opened={unlocked:true,take_accounts:true,accounts:3,keys:2,owner:'owner',secret_settings:['settings.MAIN_SUWAYOMI_PASSWORD'],recovery_codes_taken:true,
      message:'The recovery code opened the secrets.'};
    const view=await harness({
      'GET /api/v1/backups':()=>({...listing(true,[backup('a',{secrets:true,secrets_set:'set-new'})]),restore_pending:{backup_created_at:'2026-12-20T02:00:00Z',secrets:{take_accounts:true}}}),
      'GET /api/v1/recovery-codes':()=>state(),
      'POST /api/v1/backups/restore/preview':()=>preview({present:true,unlocked:false,codes:'set-new',this_instance:true,attempts_left:5,message:'This backup carries accounts, keys and secret settings, encrypted.'}),
      'POST /api/v1/recovery-codes/restore-unlock':()=>opened,
    });
    // An armed restore names what the code opened.
    assert.match(view.node('riBackupNotice').children[0].innerHTML,/Its secrets were opened with a recovery code/);
    const row=view.node('riBackupList').children[0];
    row.children.find(item=>item.textContent==='Restore').onclick();await settle();
    const html=view.node('riRestoreSecrets').innerHTML;
    assert.match(html,/This backup carries secrets/);
    assert.match(html,/<input id="riRestoreCode" autocomplete="off" spellcheck="false"/);
    assert.match(html,/leave empty to restore without the secrets/);
    assert.match(html,/A wrong code changes nothing/);
    await view.press('Open the secrets with this code','riRestoreUnlock');
    assert.equal(sent(view.calls,'/api/v1/recovery-codes/restore-unlock').length,0,'no request without a code');
    view.node('riRestoreCode').value=' '+codes[0]+' ';view.node('riRestoreAccounts').checked=true;view.node('riRestoreOwnerPassword').value='owner-password';
    await view.press('Open the secrets with this code','riRestoreUnlock');
    assert.deepEqual(sent(view.calls,'/api/v1/recovery-codes/restore-unlock'),[{stage_id:id('s'),preview_token:'token-1',recovery_code:codes[0],take_accounts:true,password:'owner-password',code:''}]);
    const after=view.node('riRestoreSecrets').innerHTML;
    assert.match(after,/Secrets opened with a recovery code/);
    assert.match(after,/3 accounts and 2 keys are in the backup and replace this instance's/);
    assert.match(after,/settings\.MAIN_SUWAYOMI_PASSWORD/);
    assert.match(after,/takes over the codes of the backup/);
    assert.ok(!after.includes(codes[0]),'the code is not left on the page');
  }
  {
    const view=await harness({
      'GET /api/v1/backups':()=>listing(false,[backup('a')]),
      'GET /api/v1/recovery-codes':()=>({exists:false,count:8,backups:{},password_required:true,two_factor:false}),
      'POST /api/v1/backups/restore/preview':()=>({stage_id:id('s'),preview_token:'token-1',backup:{created_at:'2026-12-20T02:00:00Z',app_version:'0.6.0',format_version:3},version_check:{message:'ok'},
        databases:[],settings:{included:false,changed:[]},effect:'Applied at the next start.',secrets:{present:false,message:'This backup carries no secrets (it was made without recovery codes).'}}),
    });
    view.node('riBackupList').children[0].children.find(item=>item.textContent==='Restore').onclick();await settle();
    assert.match(view.node('riRestoreSecrets').innerHTML,/This backup carries no secrets/);
    assert.ok(!view.node('riRestoreSecrets').innerHTML.includes('riRestoreCode'));
  }
  console.log('ui_v061_recovery_codes: ok');
})().catch(error=>{console.error(error);process.exit(1);});
