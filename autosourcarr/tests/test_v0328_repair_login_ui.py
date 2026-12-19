"""Explicit login clicks open the official page before the asynchronous POST."""
from test_v086_ui import node
from test_v0315_repair_ui import DOM, SOURCE, STATIC


def test_login_opens_official_page_with_immediate_progress_and_visible_code():
    helper = (STATIC / 'repair-login.js').read_text()
    fixture = DOM.replace("if(path.endsWith('/control/login'))return control=", "if(path.endsWith('/control/login')){await loginWait;}\n if(path.endsWith('/control/login'))return control=")
    node(fixture + helper + SOURCE + r'''
(async()=>{
 let finish;const loginWait=new Promise(r=>finish=r);globalThis.loginWait=loginWait;
 const opened=[];globalThis.open=(url,target)=>{assert.equal(url,'about:blank');assert.equal(target,'_blank');const popup={opener:'caller',location:{replace:url=>{assert.equal(popup.opener,null);opened.push(url);}}};return popup;};
 active=true;await loadSourceRepairs();const pending=click('repairLogin');
 assert.deepEqual(opened,['https://auth.openai.com/codex/device']);
 assert.match(ids.repairControlStatus.textContent,/Starting ChatGPT sign-in/);
 assert(!ids.repairDeviceLogin.hidden,'Fallback page link is available before the code');
 assert.match(ids.repairDeviceExpiry.textContent,/Waiting.*code/i);
 finish();await pending;assert.equal(ids.repairDeviceCode.textContent,'ABCD-12345');
 assert.equal(opened.length,1);await loadSourceRepairs();assert.equal(opened.length,1,'Polling does not open another page');
})().catch(e=>{console.error(e);process.exitCode=1});
''')


def test_popup_blocked_fallback_and_login_failure_remain_visible():
    helper = (STATIC / 'repair-login.js').read_text()
    fixture = DOM.replace("if(path.endsWith('/control/login'))return control=", "if(path.endsWith('/control/login'))throw Error('Login request failed');\n if(path.endsWith('/control/login'))return control=")
    node(fixture + helper + SOURCE + r'''
(async()=>{
 globalThis.open=()=>null;active=true;await loadSourceRepairs();
 const pending=click('repairLogin');assert.match(ids.repairDeviceExpiry.textContent,/browser.*Open.*sign-in page/i);
 await pending;assert.equal(ids.repairControlStatus.textContent,'Login request failed');
 assert(ids.repairDeviceLogin.hidden);assert(!ids.repairLogin.disabled,'Failure permits retry');
})().catch(e=>{console.error(e);process.exitCode=1});
''')


def test_stale_source_control_read_cannot_clear_new_login_and_cancel_is_scoped():
    fixture = DOM.replace("return control;}", "if(globalThis.oldRead){const wait=oldRead;oldRead=null;return wait;}return control;}")
    node(fixture + SOURCE + r'''
(async()=>{
 active=true;await loadSourceRepairs();let release;globalThis.oldRead=new Promise(r=>release=r);
 const pending=loadSourceRepairs();await tick();await click('repairLogin');
 const operation=JSON.parse(requests.find(x=>x.path.endsWith('/control/login')).opts.body).operation_id;
 release({busy:false});await pending;assert.equal(ids.repairDeviceCode.textContent,'ABCD-12345','Old GET cannot erase a newer accepted login');
 await click('repairCancelLogin');assert.equal(JSON.parse(requests.find(x=>x.path.endsWith('/control/cancel-login')).opts.body).operation_id,operation);
 assert(ids.repairDeviceLogin.hidden);
})().catch(e=>{console.error(e);process.exitCode=1});
''')


def test_stale_outer_source_status_cannot_hide_new_login():
    fixture=DOM.replace("if(path.endsWith('/source-maintenance'))return", "if(path.endsWith('/source-maintenance')&&globalThis.oldOuter){const wait=oldOuter;oldOuter=null;return wait;}\n if(path.endsWith('/source-maintenance'))return")
    node(fixture + SOURCE + r'''
(async()=>{
 active=true;await loadSourceRepairs();let release;globalThis.oldOuter=new Promise(r=>release=r);
 const pending=loadSourceRepairs();await tick();await click('repairLogin');
 release({mode:'integrated',configured:true,reachable:false,message:'Old worker unavailable'});await pending;
 assert.equal(ids.repairDeviceCode.textContent,'ABCD-12345');assert(!ids.repairDeviceLogin.hidden);assert.notEqual(ids.repairControlStatus.textContent,'Old worker unavailable');
})().catch(e=>{console.error(e);process.exitCode=1});
''')


def test_source_login_failure_keeps_request_ownership_until_reconciliation_finishes():
    fixture=DOM.replace("return control;}", "if(globalThis.recover){recover=false;return new Promise(r=>globalThis.finishRecovery=r);}return control;}")
    fixture=fixture.replace("if(path.endsWith('/control/login'))return control=", "if(path.endsWith('/control/login')){recover=true;const e=Error('Login failed');e.status_code=409;throw e;}\n if(path.endsWith('/control/login'))return control=")
    node(fixture + SOURCE + r'''
(async()=>{
 active=true;await loadSourceRepairs();const pending=click('repairLogin');await tick();assert.equal(ids.repairControlStatus.textContent,'Login failed','Error appears before the recovery read completes');
 await click('refreshSourceRepairs');await tick();assert(ids.repairLogin.disabled,'Refresh cannot enable a second login while first recovery is pending');
 await click('repairLogin');assert.equal(requests.filter(x=>x.path.endsWith('/control/login')).length,1,'No second POST or popup while recovery owns the request');
 finishRecovery({busy:false});await pending;assert(!ids.repairLogin.disabled);assert.equal(ids.repairControlStatus.textContent,'Login failed');
})().catch(e=>{console.error(e);process.exitCode=1});
''')
