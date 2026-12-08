using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class PasarelaQrRecoveryWorkerSqlTests
{
    [Fact]
    public async Task Diez_creadores_con_alcance_cambiado_no_impiden_recuperar_el_undecimo_valido()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        var f=new PasarelaSqlFixture(cs);var other=new PasarelaSqlFixture(cs);
        try
        {
            await f.SembrarAsync();await other.SembrarAsync();f.QrFake.LoseResponse=true;
            var invalidIds=new List<Guid>();for(var i=0;i<10;i++)invalidIds.Add((await f.CrearAsync()).IdPublico);
            var good=await f.CrearAsync();PasarelaCobro c;
            await using(var db=f.Abrir())
            {
                await db.PasarelaCobros.Where(x=>invalidIds.Contains(x.IdPublico)).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.IdUsuarioCreador,other.Usuario));
                c=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==good.IdPublico);
            }
            var bank=new WorkerBank(c);
            await using(var db=f.Abrir())Assert.Equal(0,await Worker(f,db,bank).EjecutarAsync());
            Assert.Equal(0,bank.ListCalls);
            await using(var db=f.Abrir())
            {
                var rows=await db.PasarelaCobros.Where(x=>invalidIds.Contains(x.IdPublico)).ToListAsync();
                Assert.Equal(10,rows.Count);Assert.All(rows,x=>{Assert.Equal("REVIEW",x.Estado);Assert.Equal("CREATOR_SCOPE_REQUIRES_REVIEW",x.Motivo);});
                Assert.Equal(1,await Worker(f,db,bank).EjecutarAsync());
            }
            Assert.Equal(1,bank.ListCalls);Assert.Equal(1,bank.RetrieveCalls);Assert.Equal(11,f.QrFake.Requests.Count);
            await using var verify=f.Abrir();Assert.Equal("PENDING",(await verify.PasarelaCobros.SingleAsync(x=>x.IdCobro==c.IdCobro)).Estado);
        }
        finally{await f.DisposeAsync();await other.DisposeAsync();}
    }
    [Fact]
    public async Task Cerrar_navegador_no_abandona_intento_y_worker_recupera_el_QR_sin_un_segundo_POST()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();f.QrFake.LoseResponse=true;
        var initial=await f.CrearAsync();Assert.Equal("GENERATION_UNCERTAIN",initial.Estado);PasarelaCobro cobro;
        await using(var db=f.Abrir())cobro=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==initial.IdPublico);
        var bank=new WorkerBank(cobro);
        // No authenticated browser/merchant GET is made: only the server tick.
        await using(var db=f.Abrir())Assert.Equal(1,await Worker(f,db,bank).EjecutarAsync());
        await using(var db=f.Abrir())
        {
            var current=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdCobro==cobro.IdCobro);
            Assert.Equal(cobro.IdPublico,current.IdPublico);Assert.Equal(cobro.IdempotencyKey,current.IdempotencyKey);
            Assert.Equal("PENDING",current.Estado);Assert.NotNull(current.QrData);
            var publicResult=await f.Core(db).PublicoAsync(new Uri(initial.CheckoutUrl).Segments.Last());
            Assert.Equal("PENDING",publicResult!.Estado);Assert.NotNull(publicResult.QrData);
            Assert.False(await db.PasarelaPagos.AnyAsync(x=>x.IdCobro==cobro.IdCobro));
            Assert.Equal(0,await db.WalletMovimientos.CountAsync(x=>x.IdWallet==f.Wallet));
        }
        Assert.Single(f.QrFake.Requests);Assert.Equal(1,bank.ListCalls);Assert.Equal(1,bank.RetrieveCalls);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("allowlist")]
    [InlineData("malformed")]
    public async Task Gate_cerrado_o_comercio_no_aprobado_no_consulta_proveedor(string caseName)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();f.QrFake.LoseResponse=true;
        var initial=await f.CrearAsync();await using var db=f.Abrir();var cobro=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==initial.IdPublico);
        var configuration=new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(new Dictionary<string,string?>
        {
            [ComercioPasarelaCobrosService.FeatureFlag]=caseName=="off"?"false":"true",
            ["XPAY_PASARELA_COMERCIOS_HABILITADOS"]=caseName=="allowlist"?long.MaxValue.ToString():caseName=="malformed"?"*":f.Comercio.ToString()
        }).Build();
        var bank=new WorkerBank(cobro);Assert.Equal(0,await Worker(f,db,bank,configuration).EjecutarAsync());
        Assert.Equal(0,bank.ListCalls);Assert.Equal(0,bank.RetrieveCalls);Assert.Single(f.QrFake.Requests);
        Assert.False(await db.PasarelaQrRecuperaciones.AnyAsync(x=>x.IdCobro==cobro.IdCobro));
    }

    [Fact]
    public async Task Dos_ticks_concurrentes_comparten_lease_y_consultan_una_sola_recuperacion()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();f.QrFake.LoseResponse=true;
        var initial=await f.CrearAsync();PasarelaCobro c;
        await using(var db=f.Abrir())c=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==initial.IdPublico);
        var bank=new WorkerBank(c){BlockList=true};
        await using var firstDb=f.Abrir();await using var secondDb=f.Abrir();
        var first=Worker(f,firstDb,bank).EjecutarAsync();await bank.ListStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
        try
        {
            await Worker(f,secondDb,bank).EjecutarAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(1,bank.ListCalls);
        }
        finally{bank.Continue.TrySetResult();}
        await first.WaitAsync(TimeSpan.FromSeconds(15));Assert.Equal(1,bank.RetrieveCalls);Assert.Single(f.QrFake.Requests);
        await using var verify=f.Abrir();Assert.Single(await verify.PasarelaQrRecuperaciones.Where(x=>x.IdCobro==c.IdCobro).ToListAsync());
        Assert.Equal("PENDING",(await verify.PasarelaCobros.SingleAsync(x=>x.IdCobro==c.IdCobro)).Estado);
    }

    private static ComercioPasarelaQrRecoveryWorker Worker(PasarelaSqlFixture f,XpayDbContext db,WorkerBank bank,IConfiguration? configuration=null)
    {
        var accounts=new FakePassportCustomerAccountClient(new PassportAccountResponse{Id=PasarelaSqlFixture.Account,CustomerId=PasarelaSqlFixture.Customer,Status="ACTIVE"});
        var recovery=new ComercioPasarelaQrRecoveryService(db,bank,f.QrFake,f.KeyHttpFake,accounts,NullLogger<ComercioPasarelaQrRecoveryService>.Instance);
        return new(db,configuration??f.Config,f.Core(db),recovery,f.Control,NullLogger<ComercioPasarelaQrRecoveryWorker>.Instance);
    }

    private sealed class WorkerBank(PasarelaCobro c):IPasarelaQrRecoveryClient
    {
        private readonly string id=Guid.NewGuid().ToString("D");
        internal int ListCalls,RetrieveCalls;
        internal bool BlockList;
        internal TaskCompletionSource ListStarted {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Continue {get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<PasarelaListQrResponse> ListarAsync(string customer,string key,bool fixedQr,int page,string? snapshot,CancellationToken ct)
        {
            Interlocked.Increment(ref ListCalls);Assert.Equal(c.PassportCustomerId,customer);Assert.Equal(c.PassportKeyId,key);Assert.False(fixedQr);
            ListStarted.TrySetResult();if(BlockList)await Continue.Task.WaitAsync(ct);
            return new(){QrCodes=[Qr()],PaginationInfo=new(){CurrentPage=1,TotalPages=1,TotalElements=1}};
        }
        public Task<PassportQrCodeResponse> ObtenerAsync(string value,CancellationToken ct)
        {Assert.Equal(id,value);Interlocked.Increment(ref RetrieveCalls);return Task.FromResult(Qr());}
        private PassportQrCodeResponse Qr()=>new(){Id=id,Type="DYNAMIC",Status="ACTIVE",KeyId=c.PassportKeyId,CustomerId=c.PassportCustomerId,
            QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+c.ReferenciaQr,QrCodeData="000201-synthetic-"+c.ReferenciaQr,
            Amount=new(){Value=c.Monto.ToString("F2",System.Globalization.CultureInfo.InvariantCulture),Currency="COP"}};
    }
}
