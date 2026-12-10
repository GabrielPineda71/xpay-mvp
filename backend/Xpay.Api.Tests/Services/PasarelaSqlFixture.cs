using System.Collections.Concurrent;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Synthetic actor and merchant in the already migrated, disposable loopback/CI database.
// No provider client, token or HTTP connection is ever constructed by this fixture.
internal sealed class PasarelaSqlFixture(string connection) : IAsyncDisposable
{
    internal const string Account = "4f8fb7e3-af4c-45ed-a649-c61c4165f172";
    internal const string Customer = "b3db5c60-9ebe-4eb6-a847-2268bbe4ac2b";
    internal const string Key = "ee58ba86-145e-483b-b23a-40e6d39f3041";
    internal long Unidad { get; private set; }
    internal long Persona { get; private set; }
    internal long Usuario { get; private set; }
    internal long Comercio { get; private set; }
    internal long Aliado { get; private set; }
    internal long Sede { get; private set; }
    internal long Wallet { get; private set; }
    private long platformUser, platformPerson;
    internal long UsuarioXpay => platformUser;
    internal long PersonaXpay => platformPerson;
    private readonly List<long> reservedUsers = new(), reservedMerchants = new();
    internal bool EmissionEnabled { get; set; } = true;
    internal ComercioScope Scope { get; private set; } = null!;
    internal PasarelaQrFake QrFake { get; } = new();
    internal PasarelaKeyHttpFake KeyHttpFake { get; } = new();
    internal ConcurrentDictionary<string,byte> PaymentIdsTracked { get; }=new();
    internal void TrackPaymentId(string id)=>PaymentIdsTracked.TryAdd(id,0);
    internal IDataProtectionProvider Protection { get; } = new EphemeralDataProtectionProvider();
    internal ControlOperacionesFinancieras Control => ControlesFinancierosPrueba.Habilitado();
    internal IConfiguration? ConfigOverride { get; set; }
    internal IConfiguration Config => ConfigOverride ?? new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    {
        [ComercioPasarelaCobrosService.FeatureFlag] = EmissionEnabled ? "true" : "false",
        [ComercioPasarelaCobrosService.QrFijoFlag] = "true",
        ["XPAY_PASARELA_COMERCIOS_HABILITADOS"] = Comercio.ToString(System.Globalization.CultureInfo.InvariantCulture),
        [PasarelaNotificacionWorker.WorkerFlag] = "true",
        ["XPAY_PASARELA_CHECKOUT_BASE_URL"] = "https://checkout.example",
        [PassportOptions.EnvOperationalAccountId] = Account,
        [PassportOptions.EnvOperationalCustomerId] = Customer,
        [PassportOptions.EnvCollectionKeyId] = Key,
        [ControlOperacionesFinancieras.ClaveInterruptor] = "true"
    }).Build();
    internal static bool Conexion(out string cs) => BrebContinuidadFixture.Conexion(out cs);
    internal XpayDbContext Abrir() => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(connection).Options);
    internal ComercioPasarelaCobrosService Core(XpayDbContext db) => new(db, Config,
        new WalletCajaComercioService(db,new ComercioScopeService(db,NullLogger<ComercioScopeService>.Instance),NullLogger<WalletCajaComercioService>.Instance),
        QrFake,KeyHttpFake,new FakePassportCustomerAccountClient(new PassportAccountResponse { Id=Account,CustomerId=Customer,Status="ACTIVE" }),
        Control,Protection,NullLogger<ComercioPasarelaCobrosService>.Instance);
    internal ComercioPasarelaAplicacionService Aplicacion(XpayDbContext db) => new(db,
        new PassportInboundOwnershipService(db),Control,new PasarelaNotificacionWriter(db),NullLogger<ComercioPasarelaAplicacionService>.Instance);
    internal PasarelaIntegracionService Integracion(XpayDbContext db, IPasarelaCallbackTransport? transport=null) =>
        new(db,Protection,transport ?? new PasarelaCallbackFake(),Config,Core(db));

    internal async Task SembrarAsync()
    {
        await using var db = Abrir();
        Unidad = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0}","XPAY_COL").SingleAsync();
        Assert.Equal(2,await db.LedgerCuentas.CountAsync(x=>x.IdUnidadNegocio==Unidad && x.Estado=="ACTIVA" && (x.Codigo=="110103" || x.Codigo=="210202")));
        var suffix=Guid.NewGuid().ToString("N")[..12]; var now=DateTime.UtcNow;
        var persona=new Persona { IdUnidadNegocio=Unidad,TipoDocumento="CC",NumeroDocumento="PQR-"+suffix,PrimerNombre="SINTETICO",PrimerApellido="PASARELA",Email="pqr_"+suffix+"@example.invalid",Celular="3000000000",Estado="ACTIVA",FechaCreacion=now };
        db.Personas.Add(persona); await db.SaveChangesAsync(); Persona=persona.IdPersona;
        // Legacy demo mappings may deliberately reference identities not yet
        // allocated. Reserve only our own inert rows before creating the actor;
        // never adopt, delete or repair another fixture's mappings.
        var lastUser=await db.LibranzaUsuariosEmpresa.Select(x=>(long?)x.IdUsuario)
            .Concat(db.ComercioUsuarios.Select(x=>(long?)x.IdUsuario)).MaxAsync()??0;
        Assert.InRange(lastUser,0,10000);
        while(Convert.ToInt64(await db.Database.SqlQueryRaw<decimal>("SELECT IDENT_CURRENT('dbo.usuarios') AS Value").SingleAsync())<lastUser)
        {
            var reserve=new Usuario{IdPersona=Persona,NombreUsuario="pqr_reserved_"+Guid.NewGuid().ToString("N"),PasswordHash="synthetic-not-a-login",Estado="INACTIVO",FechaCreacion=now};
            db.Usuarios.Add(reserve);await db.SaveChangesAsync();reservedUsers.Add(reserve.IdUsuario);
        }
        var user=new Usuario { IdPersona=Persona,NombreUsuario="pqr_"+suffix,PasswordHash="synthetic-not-a-login",Estado="ACTIVO",EmailVerificado=true,FechaCreacion=now };
        db.Usuarios.Add(user); await db.SaveChangesAsync(); Usuario=user.IdUsuario;
        var lastMerchant=await db.ComerciosAliados.Select(x=>x.IdComercioExistente)
            .Concat(db.ComercioUsuarios.Select(x=>x.IdComercioExistente)).MaxAsync()??0;
        Assert.InRange(lastMerchant,0,10000);
        while(Convert.ToInt64(await db.Database.SqlQueryRaw<decimal>("SELECT IDENT_CURRENT('dbo.comercios') AS Value").SingleAsync())<lastMerchant)
        {
            var reserve=new Comercio{IdUnidadNegocio=Unidad,NombreComercial="SYNTHETIC_RESERVED_"+Guid.NewGuid().ToString("N"),Estado="INACTIVO",FechaCreacion=now};
            db.Comercios.Add(reserve);await db.SaveChangesAsync();reservedMerchants.Add(reserve.IdComercio);
        }
        var comercio=new Comercio { IdUnidadNegocio=Unidad,NombreComercial="Comercio sintético "+suffix,RazonSocial="Prueba sintética",Nit="PQ"+suffix,Estado="ACTIVO",FechaCreacion=now };
        db.Comercios.Add(comercio); await db.SaveChangesAsync(); Comercio=comercio.IdComercio;
        var wallet=new Wallet { IdUnidadNegocio=Unidad,IdComercio=Comercio,TipoWallet="COMERCIO",NombreWallet="Wallet sintética pasarela",Estado="ACTIVA",FechaCreacion=now };
        db.Wallets.Add(wallet); await db.SaveChangesAsync(); Wallet=wallet.IdWallet;
        comercio.IdWalletComercio=Wallet;
        db.WalletSaldos.Add(new WalletSaldo { IdWallet=Wallet,SaldoDisponible=0,FechaActualizacion=now });
        var aliado=new ComercioAliado { IdComercioExistente=Comercio,RazonSocial="Prueba sintética",NombreComercial="Prueba pasarela "+suffix,Nit="PQ"+suffix,TipoPersona="JURIDICA",Estado="ACTIVO",FechaSolicitud=now,CreatedAt=now,FechaInicioConvenio=DateOnly.FromDateTime(now.AddDays(-2)),FechaFinConvenio=DateOnly.FromDateTime(now.AddDays(20)) };
        db.ComerciosAliados.Add(aliado); await db.SaveChangesAsync(); Aliado=aliado.IdComercioAliado;
        // Explicit zero-price fixture, never a platform-wide default. Tests of
        // existing payment flows retain their gross/net equality deliberately.
        db.ComercioTarifaVersiones.Add(new() { IdUnidadNegocio=Unidad, IdComercioAliado=Aliado,
            VigenteDesdeUtc=now, TipoTarifa="FIJO", ValorFijo=0, Porcentaje=0,
            ModoIva="SIN_IVA", PorcentajeIva=0, CreadoPorUsuario=Usuario, CreadoUtc=now });
        await db.SaveChangesAsync();
        var location=new ComercioEstablecimiento { IdComercioAliado=Aliado,NombreEstablecimiento="Sede sintética",Estado="ACTIVO",CreatedAt=now };
        db.ComercioEstablecimientos.Add(location); await db.SaveChangesAsync(); Sede=location.IdEstablecimiento;
        var role=await db.Roles.SingleAsync(x=>x.Codigo=="COMERCIO" && x.Estado=="ACTIVO");
        db.UsuarioRoles.Add(new UsuarioRol { IdUsuario=Usuario,IdRol=role.IdRol,Estado="ACTIVO",FechaAsignacion=now });
        db.ComercioUsuarios.Add(new ComercioUsuario { IdUsuario=Usuario,IdComercioAliado=Aliado,IdComercioExistente=Comercio,RolComercio="ADMIN_COMERCIO",Estado="ACTIVO",CreatedAt=now });
        await db.SaveChangesAsync();
        Scope=await Core(db).ResolverScopeAsync(Usuario);
        Assert.Null(Scope.IdEstablecimiento); // Actual admin scope remains unchanged by integration scope.
    }

    internal async Task<CobroPasarelaResponse> CrearAsync(decimal monto=5000m,Guid? key=null,long? idIntegracion=null)
    {
        await using var db=Abrir();
        var intent=key??Guid.NewGuid();
        return await Core(db).CrearAsync(await Core(db).ResolverScopeAsync(Usuario),new(monto,"pedido-sintetico-"+intent.ToString("N"),IdEstablecimiento:Sede),intent,idIntegracion);
    }

    internal async Task HacerOperadorTipadoAsync()
    {
        await using var db=Abrir();var now=DateTime.UtcNow;
        await db.Usuarios.Where(x=>reservedUsers.Contains(x.IdUsuario)).ExecuteDeleteAsync();reservedUsers.Clear();
        var person=await db.Personas.SingleAsync(x=>x.IdPersona==Persona);
        person.TipoDocumento=null;person.NumeroDocumento=null;
        var p=new Persona{IdUnidadNegocio=Unidad,PrimerNombre="SYNTHETIC PLATFORM",Estado="ACTIVA",FechaCreacion=now};
        db.Personas.Add(p);await db.SaveChangesAsync();platformPerson=p.IdPersona;
        var u=new Usuario{IdPersona=platformPerson,NombreUsuario="pqr_platform_"+Guid.NewGuid().ToString("N"),PasswordHash="synthetic-not-a-login",Estado="ACTIVO",EmailVerificado=true,FechaCreacion=now};
        db.Usuarios.Add(u);await db.SaveChangesAsync();platformUser=u.IdUsuario;
        var role=await db.Roles.Where(x=>x.Codigo=="ADMIN_XPAY"&&x.Estado=="ACTIVO").Select(x=>x.IdRol).SingleAsync();
        db.UsuarioRoles.Add(new(){IdUsuario=platformUser,IdRol=role,Estado="ACTIVO",FechaAsignacion=now});
        var request=new ComercioUsuarioSolicitado{IdComercioAliado=Aliado,IdUsuario=Usuario,Nombres="SYNTHETIC BUSINESS ADMIN",Correo=person.Email,RolSolicitado="ADMIN_COMERCIO",Estado="CREADO",CreatedAt=now};
        db.ComercioUsuariosSolicitados.Add(request);await db.SaveChangesAsync();
        db.AccesosNegocio.Add(new(){IdUsuario=Usuario,Tipo="COMERCIO",IdComercioAliado=Aliado,IdSolicitudUsuarioComercio=request.IdUsuarioSolicitado,Estado="ACTIVO",Correo=person.Email!,CreatedAt=now,CreatedByUsuario=platformUser});
        await db.SaveChangesAsync();
    }

    internal async Task<WalletRecargaBrebInbox> InboxAsync(Guid cobroPublico,Action<WalletRecargaBrebInbox>? modify=null)
    {
        await using var db=Abrir();
        var cobro=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==cobroPublico && x.IdComercio==Comercio);
        var now=DateTime.UtcNow;
        var inbox=new WalletRecargaBrebInbox { PassportPaymentId=Guid.NewGuid().ToString("D"),PassportAccountId=Account,
            ReferenciaQr=cobro.ReferenciaQr,Valor=cobro.Monto,Moneda="COP",Direccion="INBOUND",EstadoPassport="SETTLED",
            Fuente=WalletRecargaBrebInboxService.Consulta,Estado="PENDIENTE",FechaCreacion=now,FechaActualizacion=now,
            FechaUltimaConsulta=now,FechaLiquidacionPassport=now };
        modify?.Invoke(inbox);
        TrackPaymentId(inbox.PassportPaymentId);
        db.WalletRecargasBrebInbox.Add(inbox);await db.SaveChangesAsync();return inbox;
    }

    public async ValueTask DisposeAsync()
    {
        if (Persona==0) return;
        await using var db=Abrir();
        var pagos=await db.PasarelaPagos.Where(x=>x.IdComercio==Comercio).Select(x=>new{x.PassportPaymentId,x.IdTransaccionLedger,x.IdPublico}).ToListAsync();
        var referencias=await db.PasarelaCobros.Where(x=>x.IdComercio==Comercio).Select(x=>x.ReferenciaQr)
            .Concat(db.PasarelaQrsFijos.Where(x=>x.IdComercio==Comercio).Select(x=>x.ReferenciaQr)).ToArrayAsync();
        var inboxPaymentIds=await db.WalletRecargasBrebInbox.Where(x=>x.ReferenciaQr!=null && referencias.Contains(x.ReferenciaQr)).Select(x=>x.PassportPaymentId).ToArrayAsync();
        var paymentIds=pagos.Select(x=>x.PassportPaymentId).Concat(inboxPaymentIds).Concat(PaymentIdsTracked.Keys).Distinct().ToArray();
        var ledgerIds=pagos.Where(x=>x.IdTransaccionLedger.HasValue).Select(x=>x.IdTransaccionLedger!.Value)
            .Concat(await db.WalletMovimientos.Where(x=>x.IdWallet==Wallet && x.IdTransaccionLedger!=null).Select(x=>x.IdTransaccionLedger!.Value).ToArrayAsync()).Distinct().ToArray();
        var publicIds=pagos.Select(x=>x.IdPublico.ToString("D")).ToArray();
        var integrationIds=await db.PasarelaIntegraciones.Where(x=>x.IdComercio==Comercio).Select(x=>x.IdIntegracion).ToArrayAsync();
        await db.PasarelaNotificaciones.Where(x=>integrationIds.Contains(x.IdIntegracion)).ExecuteDeleteAsync();
        var cobroIds=await db.PasarelaCobros.Where(x=>x.IdComercio==Comercio).Select(x=>x.IdCobro).ToArrayAsync();
        var fijoIds=await db.PasarelaQrsFijos.Where(x=>x.IdComercio==Comercio).Select(x=>x.IdQrFijo).ToArrayAsync();
        await db.PasarelaQrRecuperaciones.Where(x=>x.IdCobro!=null && cobroIds.Contains(x.IdCobro.Value)
            || x.IdQrFijo!=null && fijoIds.Contains(x.IdQrFijo.Value)).ExecuteDeleteAsync();
        var pagoIds=await db.PasarelaPagos.Where(x=>x.IdComercio==Comercio).Select(x=>x.IdPago).ToArrayAsync();
        await db.PasarelaTarifasAplicadas.Where(x=>x.IdCobro.HasValue&&cobroIds.Contains(x.IdCobro.Value)
            ||x.IdPago.HasValue&&pagoIds.Contains(x.IdPago.Value)).ExecuteDeleteAsync();
        await db.PasarelaCobros.Where(x=>x.IdComercio==Comercio).ExecuteUpdateAsync(s=>s
            .SetProperty(x=>x.Estado,"REVIEW").SetProperty(x=>x.IdPago,(long?)null));
        await db.PasarelaPagos.Where(x=>x.IdComercio==Comercio).ExecuteDeleteAsync();
        await db.PasarelaCobros.Where(x=>x.IdComercio==Comercio).ExecuteDeleteAsync();
        await db.PasarelaQrsFijos.Where(x=>x.IdComercio==Comercio).ExecuteDeleteAsync();
        await db.PasarelaIntegraciones.Where(x=>x.IdComercio==Comercio).ExecuteDeleteAsync();
        await db.PassportInboundAsignaciones.Where(x=>paymentIds.Contains(x.PassportPaymentId)).ExecuteDeleteAsync();
        await db.WalletRecargasBrebInbox.Where(x=>paymentIds.Contains(x.PassportPaymentId)).ExecuteDeleteAsync();
        await db.PassportWebhookEvents.Where(x=>x.PassportPaymentId!=null && paymentIds.Contains(x.PassportPaymentId)).ExecuteDeleteAsync();
        await db.WalletMovimientos.Where(x=>x.IdWallet==Wallet).ExecuteDeleteAsync();
        await db.LedgerMovimientos.Where(x=>ledgerIds.Contains(x.IdTransaccionLedger)).ExecuteDeleteAsync();
        await db.LedgerTransacciones.Where(x=>ledgerIds.Contains(x.IdTransaccionLedger)).ExecuteDeleteAsync();
        await db.PassportBrebDestinosOperacion.Where(x=>x.IdUsuarioActor==Usuario).ExecuteDeleteAsync();
        await db.AccesosNegocio.Where(x=>x.IdUsuario==Usuario).ExecuteDeleteAsync();
        await db.ComercioUsuariosSolicitados.Where(x=>x.IdComercioAliado==Aliado&&x.IdUsuario==Usuario).ExecuteDeleteAsync();
        await db.ComercioUsuarios.Where(x=>x.IdUsuario==Usuario).ExecuteDeleteAsync();
        await db.UsuarioRoles.Where(x=>x.IdUsuario==Usuario).ExecuteDeleteAsync();
        await db.Auditorias.Where(x=>x.IdUsuario==Usuario || (platformUser>0&&x.IdUsuario==platformUser) || x.Modulo=="PASARELA" && x.IdEntidad!=null && publicIds.Contains(x.IdEntidad)).ExecuteDeleteAsync();
        await db.ComercioEstablecimientos.Where(x=>x.IdComercioAliado==Aliado).ExecuteDeleteAsync();
        await db.ComercioTarifaVersiones.Where(x=>x.IdComercioAliado==Aliado).ExecuteDeleteAsync();
        await db.ComerciosAliados.Where(x=>x.IdComercioAliado==Aliado).ExecuteDeleteAsync();
        await db.Comercios.Where(x=>x.IdComercio==Comercio).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.IdWalletComercio,(long?)null));
        await db.WalletSaldos.Where(x=>x.IdWallet==Wallet).ExecuteDeleteAsync();
        await db.Wallets.Where(x=>x.IdWallet==Wallet).ExecuteDeleteAsync();
        await db.Comercios.Where(x=>x.IdComercio==Comercio).ExecuteDeleteAsync();
        await db.Usuarios.Where(x=>x.IdUsuario==Usuario).ExecuteDeleteAsync();
        await db.Usuarios.Where(x=>reservedUsers.Contains(x.IdUsuario)).ExecuteDeleteAsync();
        await db.Comercios.Where(x=>reservedMerchants.Contains(x.IdComercio)).ExecuteDeleteAsync();
        if(platformUser>0)
        {
            await db.UsuarioRoles.Where(x=>x.IdUsuario==platformUser).ExecuteDeleteAsync();
            await db.Usuarios.Where(x=>x.IdUsuario==platformUser).ExecuteDeleteAsync();
            await db.Personas.Where(x=>x.IdPersona==platformPerson).ExecuteDeleteAsync();
        }
        await db.Personas.Where(x=>x.IdPersona==Persona).ExecuteDeleteAsync();
    }
}

internal sealed class PasarelaQrFake : IPassportQrClient
{
    internal ConcurrentQueue<PassportCreateQrCodeRequest> Requests { get; }=new();
    internal bool LoseResponse { get; set; }
    internal bool DecodeMismatch { get; set; }
    public Task<PassportQrCodeResponse> CreateQrCodeAsync(PassportCreateQrCodeRequest request,CancellationToken ct=default)
    {
        Requests.Enqueue(request);
        if (LoseResponse) throw new PassportTransportException("Synthetic response loss; no network.");
        return Task.FromResult(new PassportQrCodeResponse { Id=Guid.NewGuid().ToString("D"),KeyId=request.KeyId,CustomerId=request.CustomerId,
            Type=request.Type.ToString(),Status="ACTIVE",QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+request.QrCodeReference,
            QrCodeData="000201-synthetic-"+request.QrCodeReference,
            Amount=request.Amount is null?null:new PassportQrAmountResponse { Value=request.Amount.Value,Currency="COP" } });
    }
    public Task<PassportDecodeQrCodeResponse> DecodeQrCodeAsync(PassportDecodeQrCodeRequest r,CancellationToken ct=default)
    {
        var original=Requests.Single(x=>r.QrCodeData=="000201-synthetic-"+x.QrCodeReference);
        return Task.FromResult(new PassportDecodeQrCodeResponse { Type=original.Type.ToString(),Status="ACTIVE",QrCodeData=r.QrCodeData,
            QrCodeReference=LibranzaRecaudoReferencia.PrefijoPassportQr+(DecodeMismatch?"C0000000000000000":original.QrCodeReference),
            Key=new PassportKeyResponseDetail{KeyType="BCODE",KeyValue="SYNTHETIC-XPAY-COLLECTION"},
            Amount=original.Amount is null?null:new PassportQrAmountResponse { Value=original.Amount.Value,Currency="COP" } });
    }
    public Task<(PassportDecodeQrCodeResponse? Response,string? RawResponseJson)> DecodeQrCodeWithRawCaptureAsync(PassportDecodeQrCodeRequest r,CancellationToken ct=default)=>throw new NotSupportedException();
}

internal sealed class PasarelaKeyHttpFake : IPassportHttpClient
{
    public Task<T?> GetAsync<T>(string relativePath,CancellationToken ct=default)
    {
        Assert.Equal("/v1/keys/"+PasarelaSqlFixture.Key,relativePath);
        return Task.FromResult((T?)(object)new PassportKeyResponse { Id=PasarelaSqlFixture.Key,AccountId=PasarelaSqlFixture.Account,Status="ACTIVE",
            Key=new PassportKeyResponseDetail{KeyType="BCODE",KeyValue="SYNTHETIC-XPAY-COLLECTION"} });
    }
    public Task<TResponse?> PostAsync<TRequest,TResponse>(string p,TRequest b,CancellationToken ct=default)=>throw new NotSupportedException();
    public Task<(TResponse? Response,string? RawResponseJson)> PostWithRawCaptureAsync<TRequest,TResponse>(string p,TRequest b,CancellationToken ct=default)=>throw new NotSupportedException();
    public Task<T?> PatchAsync<T>(string p,CancellationToken ct=default)=>throw new NotSupportedException();
    public Task DeleteAsync(string p,CancellationToken ct=default)=>throw new NotSupportedException();
}

internal sealed class PasarelaCallbackFake : IPasarelaCallbackTransport
{
    internal int Calls { get; private set; }
    internal Func<Guid,string,PasarelaCallbackResult>? Response { get; set; }
    public Task<PasarelaCallbackResult> SendAsync(Uri target,Guid id,string body,string secret,CancellationToken ct)
    {
        Calls++;
        using var json=System.Text.Json.JsonDocument.Parse(body);
        if (json.RootElement.GetProperty("type").GetString()=="integration.challenge")
        {
            Assert.Equal(id.ToString("D"),json.RootElement.GetProperty("eventId").GetString());
            var challenge=json.RootElement.GetProperty("challenge").GetString()!;
            return Task.FromResult(new PasarelaCallbackResult(true,200,System.Text.Json.JsonSerializer.Serialize(new { challenge,signature=PasarelaIntegracionService.ChallengeSignature(secret,challenge) }),""));
        }
        return Task.FromResult(Response?.Invoke(id,body) ?? new(true,200,System.Text.Json.JsonSerializer.Serialize(new { received=true,eventId=id }),""));
    }
}
