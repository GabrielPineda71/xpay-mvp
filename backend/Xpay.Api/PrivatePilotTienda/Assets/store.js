/* Private merchant page: no JWT, gateway API key, public capability or payment setter. */
(()=>{'use strict';
 const root='/piloto-tienda';const key='xpay_private_pilot_intent:'+document.querySelector('meta[name="xpay-pilot-run"]').content;
 const el=id=>document.getElementById(id);let sessionClosed=false,busy=false,timer,failures=0,canCreate=false,qrContent=null,confirmed=false;let orderId=/^\/piloto-tienda\/pedido\/([a-f0-9-]{36})$/.exec(location.pathname)?.[1]||null;
 let intent=null;try{intent=sessionStorage.getItem(key);}catch{}
 const money=n=>new Intl.NumberFormat('es-CO',{style:'currency',currency:'COP',maximumFractionDigits:2}).format(n);
 function error(text){el('error').textContent=text;el('error').hidden=false;}
 async function request(path,options={}){const r=await fetch(root+path,{...options,credentials:'same-origin',cache:'no-store',redirect:'error',signal:AbortSignal.timeout(20000)});
  if(r.status===401||r.status===403){const e=new Error('Tu sesión privada venció o cambió. Vuelve a abrir la tienda con tu sesión XPAY.');e.closed=true;throw e;}
  if(r.status===404){const e=new Error('El pedido aún no está registrado. Consulta el mismo intento antes de reintentarlo.');e.missing=true;throw e;}
  const b=await r.json();if(!r.ok||b.success!==true||!b.data)throw new Error(b.message||'El resultado sigue pendiente. No repitas el pago.');return b.data;}
 function csrf(){return {'Content-Type':'application/json','X-Xpay-Demo-Csrf':document.querySelector('meta[name="xpay-pilot-csrf"]').content};}
 function closed(){sessionClosed=true;canCreate=false;clearTimeout(timer);el('qr-panel').hidden=true;el('retry').hidden=true;el('buy').disabled=true;el('reopen').hidden=false;}
 async function display(p){
  if(!Number.isFinite(p.monto)||p.monto<=0||p.monto>5000||p.moneda!=='COP'||typeof p.referencia!=='string'||!/^[-a-f0-9]{36}$/.test(p.id))throw new Error('No pudimos confirmar los datos del pedido.');
  orderId=p.id;history.replaceState({},'',root+'/pedido/'+orderId);el('catalog').hidden=true;el('order').hidden=false;el('retry').hidden=true;
  const done=p.estado==='PAID'&&p.completado===true;confirmed=done;el('reference').textContent=p.referencia;el('order-merchant').textContent=p.comercio;el('order-amount').textContent=money(p.monto);
  el('title').textContent=done?'Pedido confirmado':p.estado==='PAID'?'Pago confirmado, terminando pedido':'Paga tu pedido';
  el('status').textContent=done?'La tienda recibió la confirmación de XPAY.':p.estado==='PAID'?'Tu pago está confirmado. No vuelvas a pagar.':p.estado==='PENDING'?'Si ya pagaste, esperamos la confirmación de XPAY. No repitas el pago.':['EXPIRED','CANCELLED','REVIEW'].includes(p.estado)?'Este pedido requiere revisión. No lo pagues de nuevo.':'Estamos preparando el QR. Conservamos el mismo intento.';
  const show=p.estado==='PENDING'&&typeof p.qrData==='string'&&p.qrData.length>0&&Date.parse(p.venceUtc)>Date.now();
  el('qr-panel').hidden=!show;
  if(show&&qrContent!==p.qrData){const content=p.qrData;const data=await XpayPilotQr.toDataURL(content,{width:384,margin:4,errorCorrectionLevel:'M'});if(orderId!==p.id)return false;qrContent=content;el('qr').src=data;el('download').href=data;}
  if(show)el('expiry').textContent='Válido hasta '+new Date(p.venceUtc).toLocaleString('es-CO');
  el('continue').hidden=!done;
  if(done){clearTimeout(timer);try{sessionStorage.removeItem(key);}catch{}return true;}if(['REVIEW','CANCELLED','EXPIRED'].includes(p.estado)){clearTimeout(timer);return true;}return false;
 }
 async function consult(){if(sessionClosed||busy||document.visibilityState==='hidden'||!navigator.onLine)return;busy=true;clearTimeout(timer);el('error').hidden=true;let done=false;
  try{done=await display(await request(orderId?'/api/pedidos/'+orderId:'/api/intentos/'+intent));failures=0;}
  catch(e){failures++;if(e.closed){closed();done=true;}else if(e.missing&&!orderId&&intent){el('catalog').hidden=true;el('order').hidden=false;el('retry').hidden=!canCreate;}error(e.message||'Sin conexión. Consultaremos el mismo pedido.');}
  finally{busy=false;if(!done)timer=setTimeout(consult,Math.min(60000,7000*2**Math.min(failures,4)));}}
 async function createSame(){if(sessionClosed||busy||!intent||orderId||!canCreate)return;let done=false;busy=true;el('buy').disabled=true;el('retry').disabled=true;el('error').hidden=true;
  try{done=await display(await request('/api/pedidos',{method:'POST',headers:csrf(),body:JSON.stringify({intento:intent})}));}
  catch(e){if(e.closed){closed();done=true;}error(e.message||'El resultado está pendiente. Consulta el mismo intento.');}
  finally{busy=false;el('buy').disabled=!canCreate;el('retry').disabled=false;if(!done)timer=setTimeout(consult,7000);}}
 el('buy').addEventListener('click',async()=>{if(intent){await consult();return;}try{intent=crypto.randomUUID();sessionStorage.setItem(key,intent);if(sessionStorage.getItem(key)!==intent)throw new Error();}catch{intent=null;error('No pudimos guardar el intento; no se ha enviado el pedido.');return;}await createSame();});
 el('retry').addEventListener('click',createSame);el('refresh').addEventListener('click',consult);
 el('continue').addEventListener('click',()=>{if(!confirmed)return;el('complete-reference').textContent=el('reference').textContent;el('order').hidden=true;el('complete').hidden=false;});
 el('logout').addEventListener('click',async()=>{try{await request('/api/salir',{method:'POST',headers:csrf(),body:'{}'});closed();el('order').hidden=true;el('catalog').hidden=true;}catch(e){error(e.message);}});
 window.addEventListener('online',()=>{if(orderId||intent)consult();});document.addEventListener('visibilitychange',()=>{if(document.visibilityState==='visible'&&(orderId||intent))consult();});
 (async()=>{try{const c=await request('/api/configuracion');if(c.moneda!=='COP'||c.monto<=0||c.monto>5000)throw new Error('Configuración no disponible.');canCreate=c.puedeCrear===true;el('merchant').textContent=c.comercio;el('amount').textContent=money(c.monto);el('buy').disabled=!canCreate;el('availability').textContent=canCreate?'Se creará un único pedido por intento.':'La creación de nuevos pedidos está pausada.';
   if(orderId||intent){el('order').hidden=false;await consult();}else{try{const p=await request('/api/pedido-actual');if(!await display(p))timer=setTimeout(consult,7000);}catch(e){if(!e.missing)throw e;el('catalog').hidden=false;}}}
  catch(e){if(e.closed)closed();error(e.message||'No pudimos abrir la tienda privada.');}})();
})();
