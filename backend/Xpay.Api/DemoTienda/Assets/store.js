/* This public page never receives an API key, signature secret, wallet ID or payment authority. */
(() => {
  'use strict';
  const root='/qa-demo-tienda';const key='xpay_qa_demo_order_intent_v1:'+document.querySelector('meta[name="xpay-demo-run"]').content;
  const el=id=>document.getElementById(id);let inFlight=false;let timer;let failures=0;
  let orderToken=/^\/qa-demo-tienda\/pedido\/([A-Za-z0-9_-]{43})$/.exec(location.pathname)?.[1]||null;
  let intent=null;try{intent=sessionStorage.getItem(key);}catch{el('buy').disabled=true;showError('Este navegador no permite conservar el intento. No se ha creado ningún pedido.');}
  function showError(text){el('error').textContent=text;el('error').hidden=false;}
  function validCheckout(value){try{const u=new URL(value);return u.origin==='https://app-qa.xpaycol.com'&&/^\/pagar\/[A-Za-z0-9_-]{43}$/.test(u.pathname)&&!u.search&&!u.hash&&!u.username&&!u.password;}catch{return false;}}
  async function request(path,options={}){
    const r=await fetch(root+path,{...options,credentials:'same-origin',cache:'no-store',redirect:'error',signal:AbortSignal.timeout(20000)});
    if(r.status===404){const error=new Error('El pedido aún no está registrado. Puedes reintentar crear el mismo pedido.');error.status=404;throw error;}
    const body=await r.json();if(!r.ok||body.success!==true||!body.data)throw new Error(body.message||'El pedido sigue pendiente de confirmar. No repitas el pago.');return body.data;
  }
  function display(p){
    if(p.monto!==5000||p.moneda!=='COP'||typeof p.referencia!=='string')throw new Error('No pudimos confirmar los datos del pedido.');
    const url=new URL(p.pedidoUrl);if(url.origin!==location.origin||!/^\/qa-demo-tienda\/pedido\/[A-Za-z0-9_-]{43}$/.test(url.pathname)||url.search||url.hash)throw new Error('La dirección del pedido no es válida.');
    const finalizado=p.estado==='PAID'&&p.completado===true;el('retry').hidden=true;
    orderToken=url.pathname.split('/').pop();history.replaceState({},'',url.pathname);el('catalog').hidden=true;el('order').hidden=false;
    el('reference').textContent=p.referencia;el('title').textContent=finalizado?'Pedido confirmado':p.estado==='PAID'?'Pago confirmado, terminando pedido':'Confirmando tu pedido';
    el('status').textContent=finalizado?'XPAY confirmó el pago y el pedido se completó una sola vez.':p.estado==='PAID'?'El pago está confirmado. Estamos terminando el pedido; no vuelvas a pagar.':
      p.estado==='PENDING'?'Si ya pagaste, esperamos el aviso firmado de XPAY. No vuelvas a pagar.':
      ['EXPIRED','CANCELLED','REVIEW'].includes(p.estado)?'Este pedido requiere revisión. No lo pagues de nuevo.':'Estamos preparando el cobro. Conservamos el mismo intento.';
    el('checkout').hidden=p.estado!=='PENDING'||!validCheckout(p.checkoutUrl);
    if(!el('checkout').hidden){el('checkout').href=p.checkoutUrl;el('checkout').rel='noreferrer';}
    if(finalizado){clearTimeout(timer);try{sessionStorage.removeItem(key);}catch{}return true;}return false;
  }
  async function consult(){
    if(inFlight||document.visibilityState==='hidden'||!navigator.onLine)return;inFlight=true;clearTimeout(timer);el('error').hidden=true;
    let done=false;try{const p=await request(orderToken?'/api/pedidos/'+orderToken:'/api/intentos/'+intent);done=display(p);failures=0;}
    catch(error){failures++;if(error.status===404&&!orderToken&&intent){el('catalog').hidden=true;el('order').hidden=false;el('retry').hidden=false;}showError(error.message||'Sin conexión. Consulta el mismo pedido al reconectar.');}
    finally{inFlight=false;if(!done)timer=setTimeout(consult,Math.min(60000,7000*2**Math.min(failures,4)));}
  }
  async function createSameOrder(){
    if(inFlight||!intent||orderToken)return;
    inFlight=true;el('buy').disabled=true;el('retry').disabled=true;el('error').hidden=true;
    try{display(await request('/api/pedidos',{method:'POST',headers:{'Content-Type':'application/json','X-Xpay-Demo-Csrf':document.querySelector('meta[name="xpay-demo-csrf"]').content},body:JSON.stringify({intento:intent})}));}
    catch(error){showError(error.message||'El resultado está pendiente. Consultaremos el mismo intento.');}
    finally{inFlight=false;el('buy').disabled=false;el('retry').disabled=false;el('buy').textContent='Consultar pedido pendiente';timer=setTimeout(consult,7000);}
  }
  el('buy').addEventListener('click',async()=>{
    if(inFlight)return;if(intent){await consult();return;}
    try{intent=crypto.randomUUID();sessionStorage.setItem(key,intent);if(sessionStorage.getItem(key)!==intent)throw new Error();}
    catch{intent=null;showError('No pudimos guardar el intento. No se ha enviado el pedido.');return;}
    await createSameOrder();
  });
  // Explicit retry of the SAME store intent only. Store SQL reserves the sole gateway POST.
  el('retry').addEventListener('click',createSameOrder);
  el('refresh').addEventListener('click',consult);window.addEventListener('online',consult);document.addEventListener('visibilitychange',()=>{if(document.visibilityState==='visible'&&(orderToken||intent))consult();});
  if(orderToken||intent){el('catalog').hidden=true;el('order').hidden=false;consult();}
})();
