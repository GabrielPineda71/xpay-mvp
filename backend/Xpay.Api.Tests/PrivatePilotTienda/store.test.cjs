const {test}=require('node:test');const assert=require('node:assert/strict');const fs=require('node:fs');const vm=require('node:vm');const path=require('node:path');
const source=fs.readFileSync(path.join(__dirname,'../../Xpay.Api/PrivatePilotTienda/Assets/store.js'),'utf8');
const intent='e33ebf78-b601-4ba9-85d9-1c879bb3611e',id='7ce728f2-e4de-4b18-97ed-ab2f460f2773';
const config={monto:5000,moneda:'COP',comercio:'Comercio sintético',puedeCrear:true};
const response=(data,status=200)=>({status,ok:status===200,json:async()=>({success:status===200,data})});
const order=(estado='PENDING',completado=false)=>({id,monto:5000,moneda:'COP',referencia:'PILOT-test',comercio:'Comercio sintético',estado,completado,qrData:'SYNTHETIC-QR',venceUtc:new Date(Date.now()+60000).toISOString()});
const flush=async()=>{for(let i=0;i<4;i++)await new Promise(r=>setImmediate(r));};
function page(fetch,pathname='/piloto-tienda'){
 const elements=new Map(),timers=new Map(),storage=new Map();let seq=0;const urls=[];
 const el=id=>{if(!elements.has(id))elements.set(id,{hidden:true,disabled:false,textContent:'',listeners:{},addEventListener(e,fn){this.listeners[e]=fn;}});return elements.get(id);};
 const context={URL,Date,Intl,AbortSignal,crypto:{randomUUID:()=>intent},fetch,navigator:{onLine:true},location:{pathname,origin:'https://api.xpaycol.com'},history:{replaceState:(_,__,url)=>urls.push(url)},
  document:{visibilityState:'visible',getElementById:el,querySelector:q=>({content:q.includes('csrf')?'csrf':'run'}),addEventListener(){}},window:{addEventListener(){}},
  XpayPilotQr:{toDataURL:async text=>{assert.equal(text,'SYNTHETIC-QR');return 'data:image/png;base64,c3ludGhldGlj';}},
  sessionStorage:{getItem:k=>storage.get(k)||null,setItem:(k,v)=>storage.set(k,v),removeItem:k=>storage.delete(k)},
  setTimeout:fn=>{timers.set(++seq,fn);return seq;},clearTimeout:id=>timers.delete(id)};
 vm.runInNewContext(source,context);return {el,timers,urls,async click(id){await el(id).listeners.click();},async poll(){const [id,fn]=[...timers.entries()].at(-1);timers.delete(id);await fn();}};
}
test('lost store creation can explicitly retry same intent; QR and order remain private without public capability',async()=>{
 const calls=[];let posts=0;
 const p=page(async(url,options)=>{calls.push([url,options]);if(url.endsWith('/configuracion'))return response(config);
  if(options.method==='POST'){if(++posts===1)throw new Error('response lost before arrival');return response(order());}return response(null,404);});
 await flush();await p.click('buy');assert.equal(posts,1);await p.poll();assert.equal(posts,1);assert.equal(p.el('retry').hidden,false);
 await p.click('retry');assert.equal(posts,2);assert.equal(p.el('qr-panel').hidden,false);assert.equal(p.el('continue').hidden,true);
 await p.click('continue');assert.equal(p.el('complete').hidden,true);
 assert.deepEqual(calls.filter(x=>x[1].method==='POST').map(x=>JSON.parse(x[1].body).intento),[intent,intent]);
 assert.ok(calls.every(x=>x[0].startsWith('/piloto-tienda/')));assert.ok(p.urls.every(x=>x==='/piloto-tienda/pedido/'+id));assert.doesNotMatch(JSON.stringify(calls),/Bearer|xpay_sk_|\/pagar\//);
});
test('private continuation needs confirmed PAID and durable fulfillment; paid alone keeps polling',async()=>{
 let completed=false;const p=page(async url=>response(url.endsWith('/configuracion')?config:order('PAID',completed)));await flush();
 assert.equal(p.el('title').textContent,'Pago confirmado, terminando pedido');assert.equal(p.el('continue').hidden,true);assert.ok(p.timers.size);
 completed=true;await p.poll();assert.equal(p.el('continue').hidden,false);assert.equal(p.timers.size,0);await p.click('continue');assert.equal(p.el('complete').hidden,false);
});
test('expired private session hides QR and cannot create or silently renew credentials',async()=>{
 let expires=false,posts=0;const p=page(async(url,options)=>{if(options.method==='POST')posts++;return response(url.endsWith('/configuracion')?config:order(),expires?401:200);});await flush();expires=true;await p.poll();
 assert.equal(p.el('qr-panel').hidden,true);assert.equal(p.el('reopen').hidden,false);assert.equal(p.timers.size,0);assert.equal(posts,0);
});
