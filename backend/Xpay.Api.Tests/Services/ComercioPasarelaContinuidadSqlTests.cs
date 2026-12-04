using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class ComercioPasarelaContinuidadSqlTests
{
    [Fact]
    public async Task GUIDs_distintos_mismo_pedido_API_concurrente_crean_un_solo_QR_sin_alterar_el_mapeo_original()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var integration=await IntegracionActivaAsync(f);
        var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CobroPasarelaResponse?> Crear()
        {
            await start.Task;await using var db=f.Abrir();
            try{return await f.Core(db).CrearAsync(f.Scope,new(5000,"pedido-unico",IdEstablecimiento:f.Sede),Guid.NewGuid(),integration);}
            catch(IdempotencyConflictException){return null;}
        }
        var a=Crear();var b=Crear();start.SetResult();var results=await Task.WhenAll(a,b).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(results,x=>x is not null);Assert.Single(f.QrFake.Requests);
        await using var verify=f.Abrir();Assert.Equal(1,await verify.PasarelaCobros.CountAsync(x=>x.IdIntegracion==integration));
    }
    [Fact]
    public async Task USD_declarado_rechaza_antes_de_persistir_intento_o_crear_QR_bancario()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();await using var db=f.Abrir();
        await Assert.ThrowsAsync<ArgumentException>(()=>f.Core(db).CrearAsync(f.Scope,new(5000,"USD",IdEstablecimiento:f.Sede,Moneda:"USD"),Guid.NewGuid()));
        Assert.Empty(f.QrFake.Requests);Assert.False(await db.PasarelaCobros.AnyAsync(x=>x.IdComercio==f.Comercio));
    }
    [Fact]
    public async Task Webhook_firmado_y_GET_concurrentes_replay_abonan_un_solo_ledger_movimiento_y_outbox()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var integration=await IntegracionActivaAsync(f);var result=await f.CrearAsync(idIntegracion:integration);
        var cobro=await CobroAsync(f,result.IdPublico);var provider=Proveedor(f,cobro);
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Consulta(){await ready.Task;await using var db=f.Abrir();await Motor(f,db,provider).ConciliarPagoAutenticadoAsync(provider.Payment.Id!);}
        async Task Webhook(){await ready.Task;await NotificarAsync(f,provider);}
        var a=Consulta();var b=Webhook();ready.SetResult();await Task.WhenAll(a,b).WaitAsync(TimeSpan.FromSeconds(30));
        await NotificarAsync(f,provider);
        await using(var db=f.Abrir())await Motor(f,db,provider).ConciliarPagoAutenticadoAsync(provider.Payment.Id!);
        await EfectosAsync(f,1,5000);
        await using(var db=f.Abrir())
        {
            Assert.Single(await db.PassportInboundAsignaciones.Where(x=>x.PassportPaymentId==provider.Payment.Id).ToListAsync());
            Assert.Single(await db.PasarelaNotificaciones.Where(x=>x.IdCobro==cobro.IdCobro).ToListAsync());
            var own=await f.Core(db).ObtenerAsync(f.Scope,result.IdPublico);Assert.Equal("PAID",own!.Estado);
            Assert.Equal("PAID",own.Pago!.Estado);Assert.Equal(own.Monto,own.Pago.Monto);
        }
    }

    [Fact]
    public async Task Dos_paymentIDs_reales_mismo_pedido_conservan_segundo_en_revision_sin_doble_abono()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var c=await CobroAsync(f,(await f.CrearAsync()).IdPublico);
        foreach(var p in new[]{Proveedor(f,c),Proveedor(f,c)})
        {await using var db=f.Abrir();await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);}
        await EfectosAsync(f,1,5000);
        await using(var db=f.Abrir())
        {
            var pagos=await db.PasarelaPagos.Where(x=>x.IdCobro==c.IdCobro).ToListAsync();Assert.Equal(2,pagos.Count);
            Assert.Single(pagos,x=>x.Estado=="PAID");Assert.Equal("PAGO_ADICIONAL",Assert.Single(pagos,x=>x.Estado=="REVIEW").Motivo);
            var resumen=await f.Core(db).ResumenAsync(f.Scope);Assert.Equal(1,resumen.PagosEnRevision);Assert.Equal(5000,resumen.FondosEnRevision);
        }
    }

    [Theory]
    [InlineData("monto","MONTO_NO_COINCIDE")]
    [InlineData("tardio","PAGO_FUERA_VIGENCIA")]
    [InlineData("cuenta","DATOS_CONTRADICTORIOS")]
    [InlineData("moneda","DATOS_CONTRADICTORIOS")]
    public async Task Discrepancia_bancaria_visible_en_revision_sin_ledger(string caso,string motivo)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var c=await CobroAsync(f,(await f.CrearAsync()).IdPublico);var p=Proveedor(f,c);
        if(caso=="monto")p.Payment.Amount!.Value=6000;
        if(caso=="cuenta")p.Payment.AccountId=Guid.NewGuid().ToString("D");
        if(caso=="moneda")p.Payment.Amount!.Currency="USD";
        if(caso=="tardio")
        {
            await using var db=f.Abrir();await db.PasarelaCobros.Where(x=>x.IdCobro==c.IdCobro)
                .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.VenceUtc,DateTime.UtcNow.AddMinutes(-1)));
        }
        await using(var db=f.Abrir())await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);
        await EfectosAsync(f,0,0);
        await using(var db=f.Abrir())
        {
            var pago=await db.PasarelaPagos.SingleAsync(x=>x.PassportPaymentId==p.Payment.Id);Assert.Equal("REVIEW",pago.Estado);Assert.Equal(motivo,pago.Motivo);Assert.Null(pago.IdTransaccionLedger);
            var resumen=await f.Core(db).ResumenAsync(f.Scope);Assert.Equal(1,resumen.PagosEnRevision);
            Assert.Equal(caso is "moneda" or "cuenta"?0m:p.Payment.Amount!.Value!.Value,resumen.FondosEnRevision);
        }
    }

    [Theory]
    [InlineData("CONFIRMED")]
    [InlineData("RECEIVED")]
    public async Task Un_estado_no_SETTLED_nunca_acredita(string state)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var c=await CobroAsync(f,(await f.CrearAsync()).IdPublico);var p=Proveedor(f,c);p.Payment.Status=state;
        await using(var db=f.Abrir())await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);
        await EfectosAsync(f,0,0);
        await using(var db=f.Abrir())Assert.False(await db.PasarelaPagos.AnyAsync(x=>x.PassportPaymentId==p.Payment.Id));
    }

    [Fact]
    public async Task Sin_referencia_no_adivina_pedido_por_monto_nombre_o_hora()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var c=await CobroAsync(f,(await f.CrearAsync()).IdPublico);var p=Proveedor(f,c);p.Payment.QrCodeReference=null;
        try
        {
            await using(var db=f.Abrir())await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);
            await EfectosAsync(f,0,0);
            await using(var db=f.Abrir())
            {
                Assert.Equal("PENDING",(await db.PasarelaCobros.SingleAsync(x=>x.IdCobro==c.IdCobro)).Estado);
                Assert.False(await db.PasarelaPagos.AnyAsync(x=>x.PassportPaymentId==p.Payment.Id));
                Assert.Equal("SIN_REFERENCIA",(await db.WalletRecargasBrebInbox.SingleAsync(x=>x.PassportPaymentId==p.Payment.Id)).Motivo);
            }
        }
        finally{await using var db=f.Abrir();await db.WalletRecargasBrebInbox.Where(x=>x.PassportPaymentId==p.Payment.Id).ExecuteDeleteAsync();}
    }

    [Fact]
    public async Task Webhook_sin_firma_no_puede_generar_evidencia_financiera()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var c=await CobroAsync(f,(await f.CrearAsync()).IdPublico);var p=Proveedor(f,c);long eventId;
        await using(var db=f.Abrir())
        {
            var e=new PassportWebhookEvent{EventType="payment.inbound.settled",PassportPaymentId=p.Payment.Id,SignatureValid=false,FechaRecibido=DateTime.UtcNow};
            db.PassportWebhookEvents.Add(e);await db.SaveChangesAsync();eventId=e.IdEvent;
        }
        try
        {
            await using var db=f.Abrir();await Assert.ThrowsAsync<InvalidOperationException>(()=>Motor(f,db,p).RegistrarWebhookAsync(p.Payment.Id!,p.Payment,eventId,false));
            await EfectosAsync(f,0,0);
        }
        finally{await using var db=f.Abrir();await db.PassportWebhookEvents.Where(x=>x.IdEvent==eventId).ExecuteDeleteAsync();}
    }

    [Fact]
    public async Task Falla_antes_commit_revierte_claim_ledger_saldo_recibo_y_notificacion_y_reintento_abona_una_vez()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var c=await CobroAsync(f,(await f.CrearAsync()).IdPublico);var p=Proveedor(f,c);
        await using(var db=f.Abrir())
        {
            var apply=new ComercioPasarelaAplicacionService(db,new(db),f.Control,new FallaNotificacion(),NullLogger<ComercioPasarelaAplicacionService>.Instance);
            var motor=new WalletRecargaBrebInboxService(db,f.Config,f.Control,p,NullLogger<WalletRecargaBrebInboxService>.Instance,apply);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>motor.ConciliarPagoAutenticadoAsync(p.Payment.Id!));
        }
        await EfectosAsync(f,0,0);
        await using(var db=f.Abrir())
        {
            Assert.False(await db.PassportInboundAsignaciones.AnyAsync(x=>x.PassportPaymentId==p.Payment.Id));
            Assert.False(await db.PasarelaPagos.AnyAsync(x=>x.PassportPaymentId==p.Payment.Id));
            await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);
        }
        await EfectosAsync(f,1,5000);
    }

    [Fact]
    public async Task QR_fijo_recibe_dos_pagos_independientes_sin_cerrar_un_pedido()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();PasarelaQrFijo fijo;
        await using(var db=f.Abrir())
        {
            var result=await f.Core(db).CrearQrFijoAsync(f.Scope,new("Mostrador",f.Sede),Guid.NewGuid());
            Assert.Equal("ACTIVE",result.Estado);fijo=await db.PasarelaQrsFijos.SingleAsync(x=>x.IdPublico==result.IdPublico);
        }
        foreach(var amount in new[]{5000m,6000m})
        {
            var p=new PagoFake(new PassportPaymentResponse{Id=Guid.NewGuid().ToString("D"),AccountId=PasarelaSqlFixture.Account,
                Direction="INBOUND",Status="SETTLED",QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+fijo.ReferenciaQr,
                Amount=new(){Value=amount,Currency="COP"},SettledAt=DateTime.UtcNow.ToString("O")});
            await using var db=f.Abrir();await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);
        }
        await EfectosAsync(f,2,11000);
        await using(var db=f.Abrir())
        {Assert.Equal(2,await db.PasarelaPagos.CountAsync(x=>x.IdQrFijo==fijo.IdQrFijo&&x.IdCobro==null));Assert.Equal("ACTIVE",(await db.PasarelaQrsFijos.SingleAsync(x=>x.IdQrFijo==fijo.IdQrFijo)).Estado);}
    }

    [Fact]
    public async Task Una_sola_propiedad_global_compite_entre_persona_libranza_y_pasarela()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var payment=Guid.NewGuid().ToString("D");
        var ready=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Claim(string product,long resource)
        {
            await ready.Task;await using var db=f.Abrir();await using var tx=await db.Database.BeginTransactionAsync();
            var won=await new PassportInboundOwnershipService(db).TryClaimAsync(payment,product,resource);await tx.CommitAsync();return won;
        }
        var tasks=new[]{Claim(PassportInboundOwnershipService.Recarga,f.Wallet),Claim(PassportInboundOwnershipService.Libranza,123456),Claim(PassportInboundOwnershipService.Cobro,789123)};
        try
        {
            ready.SetResult();var r=await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(30));Assert.Single(r,x=>x);
            await using var db=f.Abrir();Assert.Single(await db.PassportInboundAsignaciones.Where(x=>x.PassportPaymentId==payment).ToListAsync());
            await EfectosAsync(f,0,0);
        }
        finally{await using var db=f.Abrir();await db.PassportInboundAsignaciones.Where(x=>x.PassportPaymentId==payment).ExecuteDeleteAsync();}
    }

    [Fact]
    public async Task Cerrar_nuevas_emisiones_despues_del_pago_conserva_consulta_publica_y_privada_PAID()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var result=await f.CrearAsync();
        var c=await CobroAsync(f,result.IdPublico);var p=Proveedor(f,c);
        await using(var db=f.Abrir())await Motor(f,db,p).ConciliarPagoAutenticadoAsync(p.Payment.Id!);
        var disabled=new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(new Dictionary<string,string?>
        { [ComercioPasarelaCobrosService.FeatureFlag]="false",["XPAY_PASARELA_COMERCIOS_HABILITADOS"]="" }).Build();
        await using(var db=f.Abrir())
        {
            var svc=new ComercioPasarelaCobrosService(db,disabled,new(db,new(db,NullLogger<ComercioScopeService>.Instance),NullLogger<WalletCajaComercioService>.Instance),
                f.QrFake,f.KeyHttpFake,new FakePassportCustomerAccountClient(new PassportAccountResponse{Id=PasarelaSqlFixture.Account,CustomerId=PasarelaSqlFixture.Customer,Status="ACTIVE"}),f.Control,f.Protection,NullLogger<ComercioPasarelaCobrosService>.Instance);
            Assert.Equal("PAID",(await svc.ObtenerAsync(f.Scope,result.IdPublico))!.Estado);
            Assert.Equal("PAID",(await svc.PublicoAsync(new Uri(result.CheckoutUrl).Segments.Last()))!.Estado);
            var summary=await svc.ResumenAsync(f.Scope);
            Assert.False(summary.PuedeCrearCobros);Assert.Equal(1,summary.CobrosPagados);Assert.Equal(5000m,summary.TotalCobros);
            await Assert.ThrowsAsync<PasarelaNoDisponibleException>(()=>svc.CrearAsync(f.Scope,new(5000,"otro",IdEstablecimiento:f.Sede),Guid.NewGuid()));
            Assert.Single(f.QrFake.Requests);
        }
    }

    [Theory]
    [InlineData("true","true","https://checkout.example",true)]
    [InlineData("true","false","https://checkout.example",false)]
    [InlineData("true","true",null,false)]
    [InlineData("true","true","http://checkout.example",false)]
    public async Task Resumen_ofrece_capacidad_real_de_emision_sin_consultar_proveedor(string emission,string finance,string? checkout,bool expected)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var configuration=new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(new Dictionary<string,string?>
        {
            [ComercioPasarelaCobrosService.FeatureFlag]=emission,
            [ControlOperacionesFinancieras.ClaveInterruptor]=finance,
            ["XPAY_PASARELA_CHECKOUT_BASE_URL"]=checkout
        }).Build();
        await using var db=f.Abrir();
        var control=new ControlOperacionesFinancieras(configuration,AmbienteXpayTests.Ambiente("Production"));
        var service=new ComercioPasarelaCobrosService(db,configuration,new(db,new(db,NullLogger<ComercioScopeService>.Instance),NullLogger<WalletCajaComercioService>.Instance),
            f.QrFake,f.KeyHttpFake,new FakePassportCustomerAccountClient(new PassportAccountResponse{Id=PasarelaSqlFixture.Account,CustomerId=PasarelaSqlFixture.Customer,Status="ACTIVE"}),
            control,f.Protection,NullLogger<ComercioPasarelaCobrosService>.Instance);
        Assert.Equal(expected,(await service.ResumenAsync(f.Scope)).PuedeCrearCobros);
        Assert.Empty(f.QrFake.Requests);Assert.Equal(0m,await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
    }

    private static WalletRecargaBrebInboxService Motor(PasarelaSqlFixture f,XpayDbContext db,PagoFake p)=>
        new(db,f.Config,f.Control,p,NullLogger<WalletRecargaBrebInboxService>.Instance,f.Aplicacion(db));
    private static async Task<PasarelaCobro> CobroAsync(PasarelaSqlFixture f,Guid id)
    {await using var db=f.Abrir();return await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==id);}
    private static PagoFake Proveedor(PasarelaSqlFixture f,PasarelaCobro c)=>new(new PassportPaymentResponse
    {Id=Guid.NewGuid().ToString("D"),AccountId=PasarelaSqlFixture.Account,Direction="INBOUND",Status="SETTLED",
        QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+c.ReferenciaQr,Amount=new(){Value=c.Monto,Currency="COP"},SettledAt=DateTime.UtcNow.ToString("O")});
    private static async Task<long> IntegracionActivaAsync(PasarelaSqlFixture f)
    {
        await using var db=f.Abrir();var service=f.Integracion(db);
        var key=await service.CrearAsync(f.Usuario,new("Tienda","https://merchant.example","/callback",f.Sede),default);
        await service.VerificarCallbackAsync(f.Usuario,key.IdIntegracion,default);
        return await db.PasarelaIntegraciones.Where(x=>x.IdPublico==key.IdIntegracion).Select(x=>x.IdIntegracion).SingleAsync();
    }
    private static async Task NotificarAsync(PasarelaSqlFixture f,PagoFake p)
    {
        var raw=JsonSerializer.Serialize(new{Event="payment.inbound.settled",payment_id=p.Payment.Id,account_id=p.Payment.AccountId,
            status="SETTLED",qr_code_reference=p.Payment.QrCodeReference,settled_at=p.Payment.SettledAt,
            amount=new{value=p.Payment.Amount!.Value!.Value.ToString(CultureInfo.InvariantCulture),currency=p.Payment.Amount.Currency}});
        Assert.True(PassportWebhookPayloadParser.TryParse(raw,out var payload));await using var db=f.Abrir();
        var recaudo=new LibranzaRecaudoAplicacionService(db,f.Config,NullLogger<LibranzaRecaudoAplicacionService>.Instance,f.Control);
        var reload=new WalletRecargaBrebService(db,f.Config,f.Control,p,NullLogger<WalletRecargaBrebService>.Instance,Motor(f,db,p));
        await new PassportWebhookService(db,TimeProvider.System,recaudo,NullLogger<PassportWebhookService>.Instance,reload).ProcessAsync(raw,payload,true);
    }
    private static async Task EfectosAsync(PasarelaSqlFixture f,int count,decimal total)
    {
        await using var db=f.Abrir();var paid=await db.PasarelaPagos.AsNoTracking().Where(x=>x.IdComercio==f.Comercio&&x.Estado=="PAID").ToListAsync();
        Assert.Equal(count,paid.Count);Assert.Equal(total,paid.Sum(x=>x.Monto));
        Assert.Equal(total,await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
        Assert.Equal(count,await db.WalletMovimientos.CountAsync(x=>x.IdWallet==f.Wallet));
        foreach(var payment in paid)
        {
            var ledger=await db.LedgerTransacciones.SingleAsync(x=>x.IdTransaccionLedger==payment.IdTransaccionLedger);Assert.Equal("PASARELA_QR_COBRO",ledger.TipoTransaccion);
            var rows=await db.LedgerMovimientos.Where(x=>x.IdTransaccionLedger==payment.IdTransaccionLedger).ToListAsync();Assert.Equal(2,rows.Count);
            Assert.Equal(payment.Monto,Assert.Single(rows,x=>x.Naturaleza=="D").Valor);Assert.Equal(payment.Monto,Assert.Single(rows,x=>x.Naturaleza=="C").Valor);
        }
        Assert.False(await db.WalletRecargasBreb.AnyAsync(x=>x.IdWallet==f.Wallet));
    }
    private sealed class PagoFake(PassportPaymentResponse payment):IPassportPaymentClient
    {
        internal PassportPaymentResponse Payment=>payment;
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string id,CancellationToken ct=default)
        {Assert.Equal(payment.Id,id);return Task.FromResult(payment);}
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request,CancellationToken ct=default)=>throw new InvalidOperationException("No network/payment creation in synthetic tests.");
    }
    private sealed class FallaNotificacion:IPasarelaNotificacionWriter
    {public Task EncolarPagoAsync(PasarelaCobro c,PasarelaPago p,CancellationToken ct)=>throw new InvalidOperationException("Synthetic pre-commit failure.");}
}
