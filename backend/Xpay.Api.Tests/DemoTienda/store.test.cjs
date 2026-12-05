const {test}=require('node:test');const assert=require('node:assert/strict');const fs=require('node:fs');const vm=require('node:vm');const path=require('node:path');
const script=fs.readFileSync(path.join(__dirname,'../../Xpay.Api/DemoTienda/Assets/store.js'),'utf8');
const intent='46f419ae-d414-47cf-93ab-9f069b7ed94d';const token='t'.repeat(43);
function page(fetch,pathname='/qa-demo-tienda'){
 const nodes=new Map();const timers=new Map();const storage=new Map();let sequence=0;
 function element(id){if(!nodes.has(id))nodes.set(id,{hidden:id==='retry',disabled:false,textContent:'',listeners:{},addEventListener(name,fn){this.listeners[name]=fn;}});return nodes.get(id);}
 const ctx={URL,AbortSignal,console,fetch,crypto:{randomUUID:()=>intent},navigator:{onLine:true},location:{origin:'https://api-qa.xpaycol.com',pathname},history:{replaceState(){}},
 document:{visibilityState:'visible',getElementById:element,querySelector:q=>({content:q.includes('csrf')?'csrf':'run'}),addEventListener(){}},window:{addEventListener(){}},
 sessionStorage:{getItem:k=>storage.get(k)||null,setItem:(k,v)=>storage.set(k,v),removeItem:k=>storage.delete(k)},
 setTimeout:fn=>{const id=++sequence;timers.set(id,fn);return id;},clearTimeout:id=>timers.delete(id)};
 vm.runInNewContext(script,ctx);return {element,timers,storage,async click(id){await element(id).listeners.click();},async poll(){const [id,fn]=[...timers.entries()].at(-1);timers.delete(id);await fn();}};
}
const response=(data,status=200)=>({status,ok:status===200,json:async()=>({success:status===200,data})});
const order=(state='PENDING',completed=false)=>({monto:5000,moneda:'COP',referencia:'QA-DEMO-test',estado:state,completado:completed,pedidoUrl:'https://api-qa.xpaycol.com/qa-demo-tienda/pedido/'+token,checkoutUrl:'https://app-qa.xpaycol.com/pagar/'+token});
const flush=()=>new Promise(r=>setImmediate(r));
test('lost store POST before arrival recovers 404 then explicit same-intent retry; never automatic POST',async()=>{
 const requests=[];let posts=0;const p=page(async(url,options)=>{requests.push([url,options]);if(options.method==='POST'){posts++;if(posts===1)throw new Error('network before arrival');return response(order());}return response(null,404);});
 await p.click('buy');assert.equal(posts,1);await p.poll();assert.equal(posts,1);assert.equal(p.element('retry').hidden,false);
 await p.click('retry');assert.equal(posts,2);assert.equal(p.element('retry').hidden,true);
 const bodies=requests.filter(x=>x[1].method==='POST').map(x=>JSON.parse(x[1].body).intento);assert.deepEqual(bodies,[intent,intent]);
 assert.equal(requests.some(x=>x[0].startsWith('https://')),false);assert.equal(JSON.stringify(requests).includes('xpay_sk_'),false);
});
test('PAID waits for durable fulfillment before stopping polling and completing order',async()=>{
 let completed=false;const p=page(async()=>response(order('PAID',completed)),'/qa-demo-tienda/pedido/'+token);await flush();
 assert.equal(p.element('title').textContent,'Pago confirmado, terminando pedido');assert.ok(p.timers.size>0);
 assert.equal(p.element('checkout').hidden,true);completed=true;await p.poll();
 assert.equal(p.element('title').textContent,'Pedido confirmado');assert.equal(p.timers.size,0);
});
