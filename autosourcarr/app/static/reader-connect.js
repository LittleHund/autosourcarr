// 0.6.1: the two cards that connect Mihon without typing, shared by the first-boot setup (reader step),
// Status -> Reader setup and Settings -> Security (right after a reader key is created).
// Card 1 adds the extension repository, card 2 fills in the address and the key. Each QR code holds the https address
// of a small page on this server (/api/reader/repo/add and /connect): a phone camera opens an https address but
// usually not an app link, and on the phone itself nobody can scan their own screen, so every card also has a link
// to tap. The key is put in the URL fragment (#...) of the second page only: a browser never sends a fragment to a
// server, so the key is in no request and no proxy log. This script stores nothing and sends nothing.
(()=>{
  'use strict';
  const text=value=>String(value??'');
  const web=value=>/^https?:\/\//i.test(text(value))?text(value):'';
  const slots=setup=>Array.isArray(setup?.slots)?setup.slots:[];
  const slotOf=(setup,number)=>slots(setup).find(row=>text(row?.slot)===text(number))||slots(setup)[0]||null;

  /** The "Connect Mihon" page address for one slot and key; empty when any part is missing. */
  function connectAddress(setup,slot,key){
    const page=web(setup?.connect_page_url),address=web(slot?.address||setup?.address),secret=text(key).trim();
    if(!page||!slot||!address||!secret)return '';
    return `${page}#s=${encodeURIComponent(text(slot.slot))}&a=${encodeURIComponent(address)}&k=${encodeURIComponent(secret)}`;
  }

  /** What to show for a setup answer, a slot number and a key: plain data, so it can be checked without a page. */
  function model(setup,slotNumber,key,options={}){
    const slot=slotOf(setup,slotNumber),secret=text(key).trim(),cards=[],notes=[];
    const add=web(setup?.add_page_url),repository=web(setup?.repository_url);
    if(add&&repository){
      const links=[{href:add,text:'Open on this phone'}];
      if(/^mihon:\/\//i.test(text(setup.mihon_link)))links.push({href:text(setup.mihon_link),text:'Open in Mihon'});
      if(/^tachiyomi:\/\//i.test(text(setup.tachiyomi_link)))links.push({href:text(setup.tachiyomi_link),text:'Older Mihon or a fork'});
      cards.push({key:'add',title:'1. Add AutoSourcarr to Mihon',qr:add,links,copy:repository,copyLabel:'Copy repository address',manual:'',
        note:'Scan with the phone camera, or tap “Open on this phone” on the phone itself. Then install AutoSourcarr under Browse → Extensions.'});
    }else if(setup){
      notes.push(text(options.addressHint)||'The codes need the public address: set AUTOSOURCARR_PUBLIC_URL (Settings) to the address phones use to reach this server.');
    }
    const name=text(slot?.source_name)||'AutoSourcarr',link=connectAddress(setup,slot,secret);
    const manual=secret?(slot&&typeof slot.settings_text==='string'?slot.settings_text+secret:secret):'';
    if(link){
      cards.push({key:'connect',title:'2. Address and key',qr:link,links:[{href:link,text:'Connect on this phone'}],copy:link,copyLabel:'Copy link',manual,
        note:`Install the extension first. Then scan with the phone camera, or tap “Connect on this phone” on the phone itself, and tap “Connect Mihon” there (Android only). Mihon shows the server and saves ${name}’s address and key after you confirm there. To type them instead: Browse → Extensions → AutoSourcarr → ${name} settings.`});
    }else if(secret){
      cards.push({key:'connect',title:'Your reader key',qr:'',links:[],copy:manual,copyLabel:'Copy text',manual,
        note:`Enter this in Mihon under Browse → Extensions → AutoSourcarr → ${name} settings.`});
    }else{
      cards.push({key:'connect',title:'2. Address and key',qr:'',links:[],copy:'',copyLabel:'',manual:'',
        note:text(options.noKeyNote)||'Create a reader key (one per phone) under Settings → Security to get this code. A key is shown once, so the code is made right after creating it.'});
    }
    if(options.warnings)for(const warning of Array.isArray(setup?.warnings)?setup.warnings:[])notes.push(text(warning));
    return {slot:slot?Number(slot.slot)||1:null,cards,notes};
  }

  const STYLE='.readerConnectCards{display:flex;flex-wrap:wrap;gap:16px;margin-top:12px}'
    +'.readerConnectCard{margin:0;flex:1 1 240px;min-width:0;max-width:340px;display:grid;gap:6px;justify-items:start;align-content:start}'
    +'.readerConnectQr svg{width:210px;height:210px;max-width:100%;background:#fff;border-radius:6px}'
    +'.readerConnectLinks{display:flex;flex-wrap:wrap;gap:6px 14px}.readerConnectLinks a{font-weight:600;padding:6px 0}'
    +'.readerConnectCard pre{margin:0;white-space:pre-wrap;overflow-wrap:anywhere;font-size:12px;max-width:100%}'
    +'.readerConnectNote{margin:8px 0 0}';
  let styled=false;
  function style(){
    if(styled||!document.head)return;
    styled=true;const node=document.createElement('style');node.textContent=STYLE;document.head.append(node);
  }
  function element(tag,props={},children=[]){
    const node=document.createElement(tag);
    for(const [key,value] of Object.entries(props)){if(key==='text')node.textContent=value;else node.setAttribute(key,value);}
    for(const child of children)if(child)node.append(child);
    return node;
  }
  function qr(value){
    if(typeof globalThis.qrcode!=='function')throw new Error('the code drawer is missing');
    globalThis.qrcode.stringToBytes=globalThis.qrcode.stringToBytesFuncs['UTF-8'];
    const code=globalThis.qrcode(0,'M');code.addData(value);code.make();
    return code.createSvgTag({cellSize:4,margin:4,scalable:true});
  }
  function card(item){
    const figure=element('figure',{class:'readerConnectCard','data-testid':'reader-connect-'+item.key});
    if(item.qr){
      const art=element('div',{class:'readerConnectQr',role:'img','aria-label':item.title+' (QR code)'});
      // The drawing comes from the QR library (shapes only); every text on the card is set as text.
      try{art.innerHTML=qr(item.qr);}catch(problem){art.textContent='The code could not be drawn: '+problem.message;}
      figure.append(art);
    }
    figure.append(element('figcaption',{},[element('strong',{text:item.title})]));
    if(item.links.length)figure.append(element('div',{class:'readerConnectLinks'},item.links.map(link=>element('a',{href:link.href,rel:'noreferrer',text:link.text}))));
    if(item.note)figure.append(element('p',{class:'muted',text:item.note}));
    if(item.manual)figure.append(element('pre',{text:item.manual}));
    if(item.copy){
      const copy=element('button',{type:'button',text:item.copyLabel});
      copy.addEventListener('click',async()=>{
        try{await navigator.clipboard.writeText(item.copy);copy.textContent='Copied';}catch(_){copy.textContent='Copy failed: select the text instead';}
        setTimeout(()=>{copy.textContent=item.copyLabel;},2000);
      });
      figure.append(copy);
    }
    return figure;
  }

  /** The cards (and notes) as one element. */
  function render(data){
    style();
    return element('div',{'data-testid':'reader-connect'},[
      element('div',{class:'readerConnectCards'},data.cards.map(card)),
      ...data.notes.map(note=>element('p',{class:'muted readerConnectNote',text:note}))]);
  }

  /** Draws the cards into target, with a server-slot choice when the extension has more than one slot. */
  function mount(target,{setup=null,key='',slot='',...options}={}){
    const rows=slots(setup),holder=element('div');
    let select=null;
    const draw=()=>holder.replaceChildren(render(model(setup,select?select.value:slot,key,options)));
    if(rows.length>1){
      select=element('select',{'data-testid':'reader-connect-slot'},rows.map(row=>element('option',{value:text(row.slot),text:`Server ${text(row.slot)} (${text(row.source_name)})`})));
      if(slot)select.value=text(slot);
      select.addEventListener('change',draw);
      target.append(element('label',{},['Server slot in Mihon (one per AutoSourcarr server) ',select]));
    }
    target.append(holder);draw();
    return {redraw:draw};
  }

  const api={connectAddress,model,render,mount};
  if(typeof module==='object'&&module.exports)module.exports=api;
  globalThis.AutoSourcarrReaderConnect=api;
})();
