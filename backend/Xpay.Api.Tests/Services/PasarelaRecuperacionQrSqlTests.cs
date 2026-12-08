using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class PasarelaRecuperacionQrSqlTests
{
    [Fact]
    public async Task Listado_eventualmente_consistente_cero_y_luego_uno_recupera_mismo_intento_sin_segundo_POST()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var (c,key)=await InciertoAsync(f);
        var bank=new RecoveryFake(c){EmptyFirst=true};
        await RecuperarAsync(f,bank,key);
        await using(var db=f.Abrir())
        {
            var r=await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdCobro==c.IdCobro);
            Assert.Equal("PENDING",r.Estado);Assert.Equal(1,r.RecorridosVacios);Assert.Null(r.Snapshot);
            Assert.True(r.ProximaConsultaUtc>DateTime.UtcNow);Assert.Equal("GENERATION_UNCERTAIN",(await db.PasarelaCobros.SingleAsync(x=>x.IdCobro==c.IdCobro)).Estado);
        }
        await RecuperarAsync(f,bank,key);Assert.Equal(1,bank.ListCalls); // durable cooldown
        await AdelantarAsync(f,c.IdCobro);
        var recovered=await RecuperarAsync(f,bank,key);Assert.Equal("PENDING",recovered!.Estado);Assert.NotNull(recovered.QrData);
        Assert.Single(f.QrFake.Requests);Assert.Equal(2,bank.ListCalls);Assert.Equal(1,bank.RetrieveCalls);
        await using(var db=f.Abrir())Assert.Equal("COMPLETE",(await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdCobro==c.IdCobro)).Estado);
    }

    [Fact]
    public async Task Encontrar_un_candidato_en_primera_pagina_no_expone_QR_hasta_terminar_snapshot()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var(c,key)=await InciertoAsync(f);
        var bank=new RecoveryFake(c){TwoPages=true};
        var first=await RecuperarAsync(f,bank,key);Assert.Null(first!.QrData);Assert.Equal("GENERATION_UNCERTAIN",first.Estado);
        await using(var db=f.Abrir())
        {
            var r=await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdCobro==c.IdCobro);Assert.Equal(2,r.Pagina);
            Assert.Equal(RecoveryFake.Snapshot,r.Snapshot);Assert.Equal(1,r.Coincidencias);
        }
        Assert.Equal(0,bank.RetrieveCalls);await AdelantarAsync(f,c.IdCobro);
        var second=await RecuperarAsync(f,bank,key);Assert.Equal("PENDING",second!.Estado);Assert.NotNull(second.QrData);
        Assert.Equal(RecoveryFake.Snapshot,bank.RequestSnapshots[1]);Assert.Single(f.QrFake.Requests);Assert.Equal(1,bank.RetrieveCalls);
    }

    [Fact]
    public async Task Snapshot_con_totales_que_cambian_de_tres_a_dos_paginas_no_termina_anticipadamente_ni_expone_QR()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var(c,key)=await InciertoAsync(f);
        var bank=new RecoveryFake(c){DriftTotals=true};
        await RecuperarAsync(f,bank,key);
        await using(var db=f.Abrir())
        {
            var r=await db.PasarelaQrRecuperaciones.SingleAsync(x=>x.IdCobro==c.IdCobro);
            Assert.Equal(3,r.TotalPaginas);Assert.Equal(51,r.TotalElementos);Assert.Equal(2,r.Pagina);
        }
        await AdelantarAsync(f,c.IdCobro);var result=await RecuperarAsync(f,bank,key);
        Assert.Equal("REVIEW",result!.Estado);Assert.Null(result.QrData);Assert.Equal(0,bank.RetrieveCalls);Assert.Single(f.QrFake.Requests);
        await using var verify=f.Abrir();Assert.Equal("QR_RECUPERACION_PAGINACION_CAMBIO",(await verify.PasarelaCobros.SingleAsync(x=>x.IdCobro==c.IdCobro)).Motivo);
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("truncado")]
    public async Task Multiples_coincidencias_o_recorrido_incompleto_quedan_en_revision_sin_QR(string caso)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var(c,key)=await InciertoAsync(f);
        var bank=new RecoveryFake(c){Multiple=caso=="multiple",Truncated=caso=="truncado"};
        var result=await RecuperarAsync(f,bank,key);Assert.Equal("REVIEW",result!.Estado);Assert.Null(result.QrData);
        Assert.Single(f.QrFake.Requests);Assert.Equal(0,bank.RetrieveCalls);
    }

    [Fact]
    public async Task Metadata_QR_correcta_con_EMV_contradictorio_no_se_publica_en_creacion()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();f.QrFake.DecodeMismatch=true;
        var result=await f.CrearAsync();Assert.Equal("GENERATION_UNCERTAIN",result.Estado);Assert.Null(result.QrData);
        await using var db=f.Abrir();var row=await db.PasarelaCobros.SingleAsync(x=>x.IdPublico==result.IdPublico);
        Assert.Null(row.QrData);Assert.Null(row.PassportQrId);Assert.Equal(0,await db.WalletMovimientos.CountAsync(x=>x.IdWallet==f.Wallet));
    }

    private static async Task<(PasarelaCobro Cobro,Guid Key)> InciertoAsync(PasarelaSqlFixture f)
    {
        f.QrFake.LoseResponse=true;var key=Guid.NewGuid();var result=await f.CrearAsync(key:key);
        Assert.Equal("GENERATION_UNCERTAIN",result.Estado);Assert.Null(result.QrData);
        await using var db=f.Abrir();return(await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==result.IdPublico),key);
    }
    private static async Task<Xpay.Api.DTOs.CobroPasarelaResponse?> RecuperarAsync(PasarelaSqlFixture f,RecoveryFake bank,Guid key)
    {
        await using var db=f.Abrir();var accounts=new FakePassportCustomerAccountClient(new PassportAccountResponse
        {Id=PasarelaSqlFixture.Account,CustomerId=PasarelaSqlFixture.Customer,Status="ACTIVE"});
        var recovery=new ComercioPasarelaQrRecoveryService(db,bank,f.QrFake,f.KeyHttpFake,accounts,NullLogger<ComercioPasarelaQrRecoveryService>.Instance);
        var core=new ComercioPasarelaCobrosService(db,f.Config,new(db,new(db,NullLogger<ComercioScopeService>.Instance),NullLogger<WalletCajaComercioService>.Instance),
            f.QrFake,f.KeyHttpFake,accounts,f.Control,f.Protection,NullLogger<ComercioPasarelaCobrosService>.Instance,recovery);
        return await core.ObtenerIntentoAsync(f.Scope,key);
    }
    private static async Task AdelantarAsync(PasarelaSqlFixture f,long id)
    {await using var db=f.Abrir();await db.PasarelaQrRecuperaciones.Where(x=>x.IdCobro==id).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.ProximaConsultaUtc,DateTime.UtcNow.AddSeconds(-1)));}
    private sealed class RecoveryFake(PasarelaCobro c):IPasarelaQrRecoveryClient
    {
        internal const string Snapshot="2026-12-04T10:20:30.123456789Z";
        internal bool EmptyFirst,TwoPages,Multiple,Truncated,DriftTotals;
        internal int ListCalls,RetrieveCalls;
        internal List<string?> RequestSnapshots {get;}=[];
        private readonly string qrId=Guid.NewGuid().ToString("D");
        private PassportQrCodeResponse Qr(string? id=null)=>new(){Id=id??qrId,Type="DYNAMIC",Status="ACTIVE",KeyId=c.PassportKeyId,
            CustomerId=c.PassportCustomerId,QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+c.ReferenciaQr,
            QrCodeData="000201-synthetic-"+c.ReferenciaQr,Amount=new(){Value=c.Monto.ToString("F2",System.Globalization.CultureInfo.InvariantCulture),Currency="COP"}};
        public Task<PasarelaListQrResponse> ListarAsync(string customer,string key,bool fijo,int page,string? snapshot,CancellationToken ct)
        {
            Assert.Equal(c.PassportCustomerId,customer);Assert.Equal(c.PassportKeyId,key);Assert.False(fijo);
            ListCalls++;RequestSnapshots.Add(snapshot);
            if(EmptyFirst&&ListCalls==1)return Task.FromResult(new PasarelaListQrResponse{QrCodes=[],PaginationInfo=new(){CurrentPage=0,TotalPages=0,TotalElements=0}});
            if(TwoPages||DriftTotals)
            {
                var values=Enumerable.Range(0,page==1||DriftTotals?25:1).Select(_=>OtherQr()).ToList();
                if(page==1)values[0]=Qr();
                return Task.FromResult(new PasarelaListQrResponse{QrCodes=values,PaginationInfo=new(){CurrentPage=page,
                    TotalPages=DriftTotals&&page==1?3:2,TotalElements=DriftTotals?(page==1?51:50):26,FirstRequestTimestamp=Snapshot}});
            }
            return Task.FromResult(new PasarelaListQrResponse{QrCodes=Multiple?[Qr(),Qr(Guid.NewGuid().ToString("D"))]:[Qr()],
                PaginationInfo=new(){CurrentPage=1,TotalPages=Truncated?51:1,TotalElements=Multiple?2:1,FirstRequestTimestamp=Truncated?Snapshot:null}});
        }
        public Task<PassportQrCodeResponse> ObtenerAsync(string id,CancellationToken ct)
        {Assert.Equal(qrId,id);RetrieveCalls++;return Task.FromResult(Qr());}
        private PassportQrCodeResponse OtherQr()
        {
            var value=Qr(Guid.NewGuid().ToString("D"));value.QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+"C0000000000000000";
            value.QrCodeData="000201-synthetic-C0000000000000000";return value;
        }
    }
}
