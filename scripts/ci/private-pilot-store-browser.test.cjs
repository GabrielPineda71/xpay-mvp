// Browser-state tests only. No server, SQL, network or provider credentials.
const {test}=require('node:test');
const assert=require('node:assert/strict');
const fs=require('node:fs');
const path=require('node:path');
const vm=require('node:vm');
const source=fs.readFileSync(path.resolve(__dirname,'../../backend/Xpay.Api/PrivatePilotTienda/Assets/store.js'),'utf8');
const intent='17e56c90-1d6e-45fb-ad1e-a165cdf0ddce';
const id='edbdc41f-3636-4613-920e-8b1702396046';
const config={moneda:'COP',monto:5000,comercio:'Comercio sintético',puedeCrear:true};
const envelope=(data,status=200)=>({status,ok:status===200,json:async()=>({success:status===200,data})});
const order=(state='PENDING',done=false)=>({id,monto:5000,moneda:'COP',referencia:'PILOT-'+id.replaceAll('-',''),comercio:config.comercio,estado:state,completado:done,qrData:'SYNTHETIC-NOT-A-BANK-QR',venceUtc:new Date(Date.now()+600000).toISOString()});
const flush=()=>new Promise(resolve=>setImmediate(resolve));

function page(handler,{pathname='/piloto-tienda',creation=true,storageAvailable=true}={}){
 const nodes=new Map(),timers=new Map(),storage=new Map(),events=new Map(),calls=[];let sequence=0;
 const element=id=>{if(!nodes.has(id))nodes.set(id,{hidden:true,disabled:false,textContent:'',listeners:{},addEventListener(name,fn){this.listeners[name]=fn;}});return nodes.get(id);};
 const ctx={URL,AbortSignal,console,crypto:{randomUUID:()=>intent},navigator:{onLine:true},
  location:{origin:'https://api.xpaycol.com',pathname},history:{replaceState(){}},
  document:{visibilityState:'visible',getElementById:element,querySelector:q=>({content:q.includes('csrf')?'synthetic-csrf':'synthetic-run'}),addEventListener:(name,fn)=>events.set(name,fn)},
  window:{addEventListener:(name,fn)=>events.set(name,fn)},XpayPilotQr:{toDataURL:async()=> 'data:image/png;base64,SYNTHETIC'},
  sessionStorage:{getItem:k=>{if(!storageAvailable)throw Error('storage closed');return storage.get(k)||null;},setItem:(k,v)=>{if(!storageAvailable)throw Error('storage closed');storage.set(k,v);},removeItem:k=>storage.delete(k)},
  setTimeout:fn=>{const n=++sequence;timers.set(n,fn);return n;},clearTimeout:n=>timers.delete(n),
  fetch:async(url,options)=>{calls.push({url,options});if(url.endsWith('/api/configuracion'))return envelope({...config,puedeCrear:creation});return handler(url,options);}};
 vm.runInNewContext(source,ctx);
 return {calls,element,timers,storage,events,ctx,async click(n){await element(n).listeners.click();},async poll(){const last=[...timers].at(-1);assert.ok(last,'A status poll is scheduled');timers.delete(last[0]);await last[1]();}};
}

test('lost POST response and double tap recover the same order without a second POST',async()=>{
 let release;const waiting=new Promise(resolve=>release=resolve);let created=false;
 const p=page(async(url,options)=>{
  if(options.method==='POST'){created=true;await waiting;throw Error('synthetic lost response');}
  return created?envelope(order()):envelope(null,404);
 });
 await flush();const first=p.click('buy');await p.click('buy');release();await first;await p.poll();
 const posts=p.calls.filter(x=>x.options.method==='POST');assert.equal(posts.length,1);
 assert.equal(JSON.parse(posts[0].options.body).intento,intent);
 assert.equal(p.element('qr-panel').hidden,false);
 await p.click('refresh');await p.events.get('online')();await flush();
 assert.equal(p.calls.filter(x=>x.options.method==='POST').length,1);
 assert.equal(p.calls.some(x=>x.url.includes('/pagar/')),false);
 assert.equal(JSON.stringify(p.calls).includes('xpay_sk_'),false);
});

test('a new browser tab recovers the existing durable order even when creation is paused',async()=>{
 const p=page(async()=>envelope(order()),{creation:false});await flush();
 assert.equal(p.element('qr-panel').hidden,false);assert.equal(p.element('buy').disabled,true);
 assert.equal(p.calls.filter(x=>x.options.method==='POST').length,0);
 assert.equal(p.element('reference').textContent,order().referencia);
});

test('without durable browser intent storage, no creation request is sent',async()=>{
 const p=page(async()=>envelope(null,404),{storageAvailable:false});await flush();await p.click('buy');
 assert.equal(p.calls.filter(x=>x.options.method==='POST').length,0);
 assert.match(p.element('error').textContent,/no se ha enviado/i);
});

test('an expired QR is hidden and an unfinished paid order cannot continue checkout',async()=>{
 let value={...order(),venceUtc:'2000-01-01T00:00:00.000Z'};
 const p=page(async()=>envelope(value));await flush();assert.equal(p.element('qr-panel').hidden,true);
 value=order('PAID');await p.poll();assert.equal(p.element('continue').hidden,true);
 assert.match(p.element('status').textContent,/No vuelvas a pagar/);
 value=order('PAID',true);await p.poll();assert.equal(p.element('continue').hidden,false);
 assert.equal(p.timers.size,0);await p.click('continue');assert.equal(p.element('complete').hidden,false);
 assert.equal(p.calls.filter(x=>x.options.method==='POST').length,0);
});

test('an expired private session hides QR and only offers returning through XPAY login',async()=>{
 let expired=false;const p=page(async()=>expired?envelope(null,401):envelope(order()));await flush();
 assert.equal(p.element('qr-panel').hidden,false);expired=true;await p.poll();
 assert.equal(p.element('qr-panel').hidden,true);assert.equal(p.element('reopen').hidden,false);
 assert.equal(p.element('buy').disabled,true);assert.equal(p.timers.size,0);
});

test('session expiry during order creation keeps the create button disabled and stops polling',async()=>{
 const p=page(async(_,options)=>options.method==='POST'?envelope(null,401):envelope(null,404));
 await flush();await p.click('buy');
 assert.equal(p.element('reopen').hidden,false);assert.equal(p.element('buy').disabled,true);
 assert.equal(p.timers.size,0);
});

test('a disconnected phone sends neither a new order nor a status request until reconnection',async()=>{
 const p=page(async()=>envelope(order()));await flush();const before=p.calls.length;p.ctx.navigator.onLine=false;
 await p.click('refresh');assert.equal(p.calls.length,before);
 p.ctx.navigator.onLine=true;await p.events.get('online')();await flush();
 assert.ok(p.calls.length>before);assert.equal(p.calls.filter(x=>x.options.method==='POST').length,0);
});
