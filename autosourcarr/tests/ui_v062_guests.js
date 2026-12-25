// 0.6.2 (GST-1, GST-2; invite only): Settings -> Security -> Guests (guests.js) and the page an invite link opens
// (guest-join.html). The admin makes an invite and gets its link and QR code once; invites and guest devices are listed
// and revoked; every text from a guest (a device name) is set as text. The join page takes the code from the address
// fragment, removes it from the address, sends it once and stores nothing. No browser needed.
const fs=require('fs'),path=require('path'),vm=require('vm'),assert=require('node:assert/strict');
const root=path.join(__dirname,'../app/static'),read=file=>fs.readFileSync(path.join(root,file),'utf8');
const CODE='asi_'+'ab'.repeat(32);

class Node{
  constructor(tag){this.tagName=String(tag).toUpperCase();this.children=[];this.attributes={};this.listeners={};this.text='';this.html='';this.id='';this.hidden=false;this.value='';this.disabled=false;this.focused=0;}
  setAttribute(key,value){this.attributes[key]=String(value);if(key==='id')this.id=String(value);if(key==='value')this.value=String(value);}
  getAttribute(key){return key in this.attributes?this.attributes[key]:null;}
  append(...items){for(const item of items){const node=item instanceof Node?item:Object.assign(new Node('#text'),{text:String(item)});this.children.push(node);}}
  replaceChildren(...items){this.children=[];this.text='';this.html='';this.append(...items);}
  get textContent(){return this.text+this.children.map(child=>child.textContent).join('');}
  set textContent(value){this.children=[];this.html='';this.text=String(value);}
  get innerHTML(){return this.html;}
  set innerHTML(value){this.children=[];this.text='';this.html=String(value);}
  addEventListener(name,handler){(this.listeners[name]||=[]).push(handler);}
  async emit(name){for(const handler of this.listeners[name]||[])await handler({type:name,target:this,preventDefault(){}});}
  focus(){this.focused++;}
  all(test,out=[]){if(test(this))out.push(this);for(const child of this.children)child.all(test,out);return out;}
  find(test){return this.all(test)[0]||null;}
}
const byText=(node,tag,label)=>node.find(item=>item.tagName===tag&&item.textContent===label);
const noStorage={getItem(){throw new Error('nothing is read from browser storage');},setItem(){throw new Error('nothing is written to browser storage');}};

function guestsPage(server,confirmAnswer=true){
  const body=new Node('body'),head=new Node('head'),calls=[],toasts=[],confirms=[],copied=[],drawn=[];
  for(const id of ['securityGuests','securityGuestsNote']){const node=new Node('div');node.setAttribute('id',id);body.append(node);}
  const client=new Proxy({},{get:(_,name)=>async(...args)=>{calls.push([name,...args]);if(!server[name])throw new Error('unexpected call '+String(name));return server[name](...args);}});
  const context={console,setTimeout,clearTimeout,JSON,Date,Math,Number,String,Object,Array,Promise,Error,Node,
    document:{head,getElementById:id=>body.find(node=>node.id===id),createElement:tag=>new Node(tag)},
    navigator:{clipboard:{writeText:async text=>{copied.push(text);}}},location:{origin:'http://nas:8282'},
    apiV1:()=>client,toast:message=>toasts.push(message),confirm:message=>{confirms.push(message);return confirmAnswer;},localStorage:noStorage,sessionStorage:noStorage,
    qrcode:Object.assign(()=>{let value='';return {addData(text){value=text;},make(){drawn.push(value);},createSvgTag:()=>'<svg></svg>'};},{stringToBytesFuncs:{'UTF-8':()=>[]}})};
  context.globalThis=context;context.window=context;vm.createContext(context);
  vm.runInContext(read('guests.js'),context,{filename:'guests.js'});
  return {context,body,calls,toasts,confirms,copied,drawn,box:()=>body.find(node=>node.id==='securityGuests'),note:()=>body.find(node=>node.id==='securityGuestsNote').textContent};
}
const overview=extra=>Object.assign({mode:'invite',idle_days:30,invites_work:'login-page',sign_in:'forms',portal_guest_groups:null,max_invites:200,max_devices_per_invite:5,link_valid_days:7,invites:[],devices:[]},extra);

(async()=>{
  {
    // Off (the default): it says so, says who switches it on, and offers no way to make an invite.
    const page=guestsPage({getGuests:async()=>overview({mode:'off'})});
    await page.context.loadGuestsPanel();
    const text=page.box().textContent;
    assert.match(text,/Guest access is off/);assert.match(text,/GUEST_ACCESS = invite/);assert.match(text,/no guest button/);
    assert.equal(byText(page.box(),'BUTTON','Make invite'),null);
    assert.match(text,/never gets a reader key/);
  }
  {
    // On: an invite is made for a label; the link (address + path) and its QR code are shown once; the lists follow.
    const state=overview({});
    const page=guestsPage({
      getGuests:async()=>JSON.parse(JSON.stringify(state)),
      createGuestInvite:async body=>{state.invites.push({id:'i1',label:body.label,identity:'guest:i1',created:1800000000,created_by:'owner',link_pending:true,link_expires:1800600000,devices:0});
        return {id:'i1',label:body.label,link:{path:'/guest/join#'+CODE,valid_days:7}};},
      renewGuestInviteLink:async id=>({id,link:{path:'/guest/join#asi_'+'cd'.repeat(32),valid_days:7}}),
      revokeGuestInvite:async id=>{state.invites=state.invites.filter(invite=>invite.id!==id);state.devices=state.devices.filter(device=>device.invite_id!==id);return {revoked:id};},
      revokeGuestDevice:async id=>{state.devices=state.devices.filter(device=>device.id!==id);return {revoked:id};},
    });
    await page.context.loadGuestsPanel();
    assert.match(page.box().textContent,/Guest access is on \(by invite\).*30 days/);
    const label=page.box().find(node=>node.id==='securityGuestLabel'),make=byText(page.box(),'BUTTON','Make invite');
    await make.emit('click');
    assert.match(page.note(),/Say who the invite is for/);assert.equal(page.calls.filter(call=>call[0]==='createGuestInvite').length,0);
    label.value="Sam's tablet";
    await byText(page.box(),'BUTTON','Make invite').emit('click');
    assert.deepEqual(JSON.parse(JSON.stringify(page.calls.find(call=>call[0]==='createGuestInvite')[1])),{label:"Sam's tablet"});
    const link='http://nas:8282/guest/join#'+CODE;
    assert.equal(page.box().find(node=>node.id==='securityGuestLink').textContent,link);
    assert.equal(page.drawn.at(-1),link,'the QR code holds the whole link');
    assert.match(page.box().textContent,/works once, for 7 days, and is shown only now/);
    await byText(page.box(),'BUTTON','Copy link').emit('click');assert.deepEqual(page.copied,[link]);
    // The address in front of the link can be changed (behind a sign-in portal the guest opens the direct address).
    const base=page.box().find(node=>node.id==='securityGuestBase');
    base.value='http://192.168.1.5:8282/';await base.emit('input');await base.emit('change');
    assert.equal(page.box().find(node=>node.id==='securityGuestLink').textContent,'http://192.168.1.5:8282/guest/join#'+CODE);
    assert.equal(page.drawn.at(-1),'http://192.168.1.5:8282/guest/join#'+CODE);
    // "Done" forgets the link; it is in no later view.
    await byText(page.box(),'BUTTON','Done').emit('click');
    assert.ok(!page.box().textContent.includes(CODE),'the link is not shown again');
    assert.match(page.box().textContent,/Sam's tablet/);assert.match(page.box().textContent,/0 of 5/);

    // A device with a hostile name is listed as text; the only markup ever set is the QR drawing.
    state.devices.push({id:'d1',invite_id:'i1',label:"Sam's tablet",name:'<img src=x onerror=alert(1)>',created:1800000100,last_used:1800000200,expires:1802592200});
    state.invites[0].devices=1;state.invites[0].link_pending=false;
    await page.context.loadGuestsPanel();
    assert.ok(page.box().textContent.includes('<img src=x onerror=alert(1)>'));
    assert.deepEqual(page.box().all(node=>node.html!=='').map(node=>node.html),[],'no markup is built from data');
    assert.ok(!/innerHTML\s*=(?![^;]*createSvgTag)/.test(read('guests.js')),'guests.js sets markup only for the QR drawing');
    // New link, revoke a device, revoke the invite (each asks first where it ends something).
    await byText(page.box(),'BUTTON','New link').emit('click');
    assert.deepEqual(page.calls.find(call=>call[0]==='renewGuestInviteLink'),['renewGuestInviteLink','i1']);
    assert.ok(page.box().find(node=>node.id==='securityGuestLink').textContent.endsWith('cd'.repeat(32)));
    const revokes=page.box().all(node=>node.tagName==='BUTTON'&&node.textContent==='Revoke');
    assert.equal(revokes.length,2);
    await revokes[1].emit('click');
    assert.deepEqual(page.calls.find(call=>call[0]==='revokeGuestDevice'),['revokeGuestDevice','d1']);
    assert.match(page.confirms.at(-1),/stops working at once/);
    await page.box().all(node=>node.tagName==='BUTTON'&&node.textContent==='Revoke')[0].emit('click');
    assert.deepEqual(page.calls.find(call=>call[0]==='revokeGuestInvite'),['revokeGuestInvite','i1']);
    assert.match(page.box().textContent,/No invites\./);assert.match(page.box().textContent,/No guest devices\./);
    assert.ok(!page.box().find(node=>node.id==='securityGuestLink'),'a revoked invite\'s link is no longer shown');
  }
  {
    // Declining the question revokes nothing.
    const page=guestsPage({getGuests:async()=>overview({invites:[{id:'i1',label:'Sam',created:1,created_by:'owner',link_pending:false,link_expires:null,devices:0}]})},false);
    await page.context.loadGuestsPanel();
    await byText(page.box(),'BUTTON','Revoke').emit('click');
    assert.equal(page.calls.filter(call=>call[0]==='revokeGuestInvite').length,0);
  }
  {
    // Sign-in through a portal: who the portal's guests are, and where an invite link works. Without a login page: no invites.
    const portal=guestsPage({getGuests:async()=>overview({sign_in:'external',invites_work:'fallback-login-page',portal_guest_groups:'family'})});
    await portal.context.loadGuestsPanel();
    assert.match(portal.box().textContent,/members of the group family/);assert.match(portal.box().textContent,/direct address/);
    assert.ok(byText(portal.box(),'BUTTON','Make invite'));
    for(const signIn of ['external','basic']){
      const none=guestsPage({getGuests:async()=>overview({sign_in:signIn,invites_work:'none'})});
      await none.context.loadGuestsPanel();
      assert.equal(byText(none.box(),'BUTTON','Make invite'),null);assert.match(none.box().textContent,/login page/);
    }
    const failed=guestsPage({getGuests:async()=>{throw new Error('HTTP 503');}});
    await failed.context.loadGuestsPanel();
    assert.match(failed.box().textContent,/Unable to load guest access: HTTP 503/);
  }

  /* ---------- the page an invite link opens ---------- */
  const html=read('guest-join.html');
  const script=html.slice(html.indexOf('<script>')+8,html.lastIndexOf('</script>'));
  assert.ok(!/localStorage|sessionStorage|document\.cookie|indexedDB/.test(html),'the join page stores nothing');
  assert.match(html,/name="referrer" content="no-referrer"/);
  function joinPage(hash,respond){
    const nodes={},sent=[],replaced=[];
    const get=id=>nodes[id]||(nodes[id]=Object.assign(new Node('div'),{id,hidden:id==='joinDone'})); // as in the page: "done" starts hidden
    const context={console,JSON,String,Error,Promise,navigator:{userAgent:'Mozilla/5.0 (Linux; Android 14) Mobile'},
      location:{hash,pathname:'/guest/join',search:''},history:{replaceState:(_,__,url)=>{replaced.push(url);context.location.hash='';}},
      document:{getElementById:get},localStorage:noStorage,sessionStorage:noStorage,
      fetch:async(url,options)=>{sent.push({url,options});const answer=respond(JSON.parse(options.body));return {ok:answer.status<400,status:answer.status,json:async()=>answer.body};}};
    context.globalThis=context;vm.createContext(context);vm.runInContext(script,context,{filename:'guest-join.html'});
    return {get,sent,replaced,context};
  }
  {
    const page=joinPage('#'+CODE,body=>({status:200,body:{joined:true,label:'Sam',device:body.device,idle_days:30}}));
    assert.deepEqual(page.replaced,['/guest/join'],'the code is taken out of the address at once');
    assert.equal(page.get('joinDevice').value,'Phone');
    assert.equal(page.sent.length,0,'opening the link sends nothing: only the button does (a link preview cannot use the code up)');
    await page.get('joinForm').emit('submit');
    assert.equal(page.sent.length,1);assert.equal(page.sent[0].url,'/api/v1/guests/exchange');assert.equal(page.sent[0].options.method,'POST');
    assert.deepEqual(JSON.parse(page.sent[0].options.body),{code:CODE,device:'Phone'});
    assert.equal(page.get('joinForm').hidden,true);assert.equal(page.get('joinDone').hidden,false);
    assert.match(page.get('joinIntro').textContent,/now a guest \(Sam\)/);assert.match(page.get('joinDoneText').textContent,/every 30 days/);
    await page.get('joinForm').emit('submit');
    assert.equal(page.sent.length,1,'the code is forgotten after it was used');
  }
  {
    const refused=joinPage('#'+CODE,()=>({status:400,body:{detail:'This invite link does not work: it was used already.'}}));
    await refused.get('joinForm').emit('submit');
    assert.match(refused.get('joinError').textContent,/does not work/);assert.equal(refused.get('joinDone').hidden,true);
    for(const hash of ['','#','#asi_short','#'+CODE+'x','#<script>']){
      const empty=joinPage(hash,()=>{throw new Error('nothing may be sent');});
      assert.equal(empty.get('joinForm').hidden,true);assert.match(empty.get('joinError').textContent,/needs an invite link/);
      await empty.get('joinForm').emit('submit');assert.equal(empty.sent.length,0);
    }
  }
  // The section, its script and the search words are in the page.
  const index=read('index.html');
  assert.match(index,/id="securityGuestsPanel"/);assert.match(index,/id="securityGuests"/);assert.match(index,/\/static\/guests\.js\?v=/);
  assert.ok(index.indexOf('/static/guests.js')>index.indexOf('/static/accounts.js'));
  assert.match(read('accounts.js'),/window\.loadGuestsPanel\?\.\(\)/);
  assert.match(read('reimagined.js'),/label:'Security'[^}]*words:'[^']*guest access invite link qr code guest device/);
  console.log('ui_v062_guests: ok');
})().catch(error=>{console.error(error);process.exit(1);});
