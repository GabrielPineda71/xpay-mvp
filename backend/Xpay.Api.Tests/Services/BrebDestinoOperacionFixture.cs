using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Synthetic disposable SQL only; providers below never create an HTTP client.
internal sealed class BrebDestinoOperacionFixture(string cs, bool merchant) : IAsyncDisposable
{
    internal const decimal Initial = 1000m;
    internal const string Pin = "928374", Password = "SyntheticFixture92!";
    internal const string Customer = "11111111-1111-4111-8111-111111111111";
    private readonly BrebContinuidadFixture personal = new(cs);
    private long platformUser, platformPerson;
    internal long Actor => personal.Usuario;
    internal long Persona => personal.Persona;
    internal long Wallet { get; private set; }
    internal long? Merchant { get; private set; }
    internal long? Ally { get; private set; }
    internal long Unit { get; private set; }
    internal readonly BrebDestinoOperacionClock Clock = new();
    internal readonly BrebDestinoOperacionKeyFake Keys = new();
    internal readonly BrebDestinoOperacionPaymentFake Payments = new();
    internal IConfigurationRoot Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        [BrebEnvioService.Flag] = "true",
        [ControlOperacionesFinancieras.ClaveInterruptor] = "true",
        [ControlOperacionesFinancieras.ClaveUvbValor] = "11000",
        [ControlOperacionesFinancieras.ClaveUvbAnio] = ColombiaTime.DesdeUtc(DateTime.UtcNow).Year.ToString(),
        [ControlOperacionesFinancieras.ClaveTopeDiario] = "500000",
        [PassportOptions.EnvOperationalCustomerId] = Customer,
        [PassportOptions.EnvOperationalAccountId] = "synthetic-account-no-network"
    }).Build();

    internal XpayDbContext Open(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<XpayDbContext>()
        .UseSqlServer(cs).AddInterceptors(interceptors).Options);
    private ControlOperacionesFinancieras Control => new(Config, AmbienteXpayTests.Ambiente("Production"));
    internal BrebPaymentService PaymentService(XpayDbContext db) => new(db, Payments, Config, NullLogger<BrebPaymentService>.Instance, Control);
    internal BrebEnvioService Service(XpayDbContext db) => new(db, Keys, PaymentService(db), new ComercioScopeService(db, NullLogger<ComercioScopeService>.Instance),
        Config, AmbienteXpayTests.Ambiente("Production"), Control, Clock, new RequisitoContactosVerificados(Config, Array.Empty<ICanalCodigoContacto>()));
    internal async Task Start()
    {
        await personal.SembrarAsync(); Wallet = personal.Wallet;
        await using var db = Open();
        Unit = await db.Wallets.Where(w => w.IdWallet == Wallet).Select(w => w.IdUnidadNegocio).SingleAsync();
        var u = await db.Usuarios.SingleAsync(x => x.IdUsuario == Actor); u.EmailVerificado = true; u.PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password);
        var p = await db.Personas.SingleAsync(x => x.IdPersona == Persona); p.Email = "breb." + Guid.NewGuid().ToString("N") + "@example.invalid";
        if (!merchant)
        {
            u.EstadoKycActual = "APROBADO"; p.IdentidadVerificada = true; p.IdentidadVerificadaProveedor = "VERIFF";
            db.KycVerificaciones.Add(new() { IdUsuario = Actor, IdPersona = Persona, Proveedor = "VERIFF", EstadoKyc = "APROBADO", EsActual = true,
                SessionId = "synthetic-only-" + Guid.NewGuid().ToString("N"), FechaCreacion = Clock.GetUtcNow().UtcDateTime });
        }
        await db.SaveChangesAsync();
        if (merchant)
        {
            // A business operator requires email, scope and own PIN, without
            // manufacturing a personal KYC approval or personal Wallet.
            await db.PassportBrebLlaves.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.WalletSaldos.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.Wallets.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
            var suffix = Guid.NewGuid().ToString("N");
            var c = new Comercio { IdUnidadNegocio = Unit, NombreComercial = "DEST_SYNTHETIC_" + suffix, Nit = "SYN" + suffix[..12],
                Estado = "ACTIVO", FechaCreacion = DateTime.UtcNow };
            db.Comercios.Add(c); await db.SaveChangesAsync(); Merchant = c.IdComercio;
            var w = new Wallet { IdUnidadNegocio = Unit, IdComercio = Merchant, TipoWallet = "COMERCIO", Estado = "ACTIVA", NombreWallet = "Synthetic destination merchant", FechaCreacion = DateTime.UtcNow };
            db.Wallets.Add(w); await db.SaveChangesAsync(); Wallet = w.IdWallet; c.IdWalletComercio = Wallet;
            db.WalletSaldos.Add(new() { IdWallet = Wallet, SaldoDisponible = Initial, FechaActualizacion = DateTime.UtcNow });
            var today = DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow));
            var a = new ComercioAliado { IdComercioExistente = Merchant, RazonSocial = "Synthetic only", NombreComercial = c.NombreComercial, Nit = c.Nit!, TipoPersona = "JURIDICA",
                Estado = "ACTIVO", FechaSolicitud = DateTime.UtcNow, CreatedAt = DateTime.UtcNow, CreatedByUsuario = Actor,
                FechaInicioConvenio = today.AddDays(-1), FechaFinConvenio = today.AddDays(30) };
            db.ComerciosAliados.Add(a); await db.SaveChangesAsync(); Ally = a.IdComercioAliado;
            db.ComercioUsuarios.Add(new() { IdUsuario = Actor, IdComercioAliado = a.IdComercioAliado, IdComercioExistente = Merchant,
                RolComercio = "ADMIN_COMERCIO", Estado = "ACTIVO", CreatedAt = DateTime.UtcNow, CreatedByUsuario = Actor });
            var role = await db.Roles.Where(x => x.Codigo == "COMERCIO" && x.Estado == "ACTIVO").Select(x => x.IdRol).SingleAsync();
            db.UsuarioRoles.Add(new() { IdUsuario = Actor, IdRol = role, Estado = "ACTIVO", FechaAsignacion = DateTime.UtcNow }); await db.SaveChangesAsync();
        }
        await new PinTransaccionalService(db).CrearAsync(Actor, new() { ClaveActual = Password, Pin = Pin, ConfirmacionPin = Pin });
        var codes = merchant ? new[] { "210202", "210203", "110102" } : new[] { "210101", "210204", "110102" };
        Assert.Equal(3, await db.LedgerCuentas.CountAsync(x => x.IdUnidadNegocio == Unit && x.Estado == "ACTIVA" && codes.Contains(x.Codigo)));
        Keys.Now = () => Clock.GetUtcNow().UtcDateTime;
    }

    internal async Task<PruebaPinTransaccional> Proof()
    {
        await using var db = Open(); var p = await PruebaPinTransaccional.AutenticarAsync(db, Actor, Pin);
        Assert.Equal(ResultadoPin.Correcto, p.Verificacion.Resultado); return Assert.IsType<PruebaPinTransaccional>(p.Prueba);
    }
    internal async Task MakeTypedBusiness()
    {
        Assert.NotNull(Merchant); await using var db = Open();
        var person = await db.Personas.SingleAsync(x => x.IdPersona == Persona);
        person.TipoDocumento = null; person.NumeroDocumento = null; person.IdentidadVerificada = false; person.IdentidadVerificadaProveedor = null;
        var creatorPerson = new Persona { IdUnidadNegocio = Unit, PrimerNombre = "SYNTHETIC PLATFORM", Estado = "ACTIVA", FechaCreacion = DateTime.UtcNow };
        db.Personas.Add(creatorPerson); await db.SaveChangesAsync(); platformPerson = creatorPerson.IdPersona;
        var creator = new Usuario { IdPersona = platformPerson, NombreUsuario = "dest_platform_" + Guid.NewGuid().ToString("N"), PasswordHash = "synthetic-not-a-login",
            Estado = "ACTIVO", EmailVerificado = true, FechaCreacion = DateTime.UtcNow };
        db.Usuarios.Add(creator); await db.SaveChangesAsync(); platformUser = creator.IdUsuario;
        var role = await db.Roles.Where(x => x.Codigo == "ADMIN_XPAY" && x.Estado == "ACTIVO").Select(x => x.IdRol).SingleAsync();
        db.UsuarioRoles.Add(new() { IdUsuario = platformUser, IdRol = role, Estado = "ACTIVO", FechaAsignacion = DateTime.UtcNow });
        // Already approved synthetic business state. The separate invitation
        // tests exercise who may create/activate it and the email acceptance.
        var request = new ComercioUsuarioSolicitado { IdComercioAliado = Ally!.Value, IdUsuario = Actor, Nombres = "SYNTHETIC BUSINESS ADMIN", Correo = person.Email,
            RolSolicitado = "ADMIN_COMERCIO", Estado = "CREADO", CreatedAt = DateTime.UtcNow };
        db.ComercioUsuariosSolicitados.Add(request); await db.SaveChangesAsync();
        db.AccesosNegocio.Add(new() { IdUsuario = Actor, Tipo = "COMERCIO", IdComercioAliado = Ally, IdSolicitudUsuarioComercio = request.IdUsuarioSolicitado,
            Estado = "ACTIVO", Correo = person.Email!, CreatedAt = DateTime.UtcNow, CreatedByUsuario = platformUser });
        await db.SaveChangesAsync();
    }
    internal async Task<PreparacionEnvioBrebResponse> Prepare(decimal amount = 100m, string key = "SYNTHETICKEY001")
    {
        await using var db = Open(); return await Service(db).PrepararAsync(Actor, Merchant, new() { KeyType = "BCODE", KeyValue = key, Monto = amount });
    }
    internal async Task<PreparacionEnvioBrebResponse> PrepareAuto(decimal amount = 100m, string key = "3001234567")
    {
        await using var db = Open(); return await Service(db).PrepararAsync(Actor, Merchant, new() { KeyValue = key, Monto = amount });
    }
    internal async Task<IdempotentOperationResult<PassportBrebRetiro>> Confirm(Guid prep, Guid idem, bool send = false, CancellationToken ct = default)
    {
        var proof = await Proof(); await using var db = Open(); var r = await Service(db).ConfirmarAsync(Actor, Merchant, prep, idem, proof, ct);
        if (send && !r.Replayed) await PaymentService(db).EnviarPaymentAsync(r.Data.IdBrebRetiro, ct);
        return r;
    }
    internal async Task<(decimal Available, decimal Held, int Withdrawals, int Reserves, int Ledgers)> Photo()
    {
        await using var db = Open(); var b = await db.WalletSaldos.AsNoTracking().SingleAsync(x => x.IdWallet == Wallet);
        return (b.SaldoDisponible, b.SaldoRetenido, await db.PassportBrebRetiros.CountAsync(x => x.IdWallet == Wallet),
            await db.WalletMovimientos.CountAsync(x => x.IdWallet == Wallet && x.TipoMovimiento == "RETIRO_BREB_REAL_RESERVA"),
            await db.LedgerTransacciones.CountAsync(x => x.CreadoPor == Actor));
    }
    internal async Task AssertPosting(long ledger, params (string Code, string Side, decimal Value)[] expected)
    {
        await using var db = Open(); var rows = await (from m in db.LedgerMovimientos.AsNoTracking() join c in db.LedgerCuentas.AsNoTracking() on m.IdCuenta equals c.IdCuenta
            where m.IdTransaccionLedger == ledger select new { c.Codigo, m.Naturaleza, m.Valor }).ToListAsync();
        Assert.Equal(expected.OrderBy(x => x.Code).ToArray(), rows.Select(x => (x.Codigo, x.Naturaleza, x.Valor)).OrderBy(x => x.Codigo).ToArray());
        Assert.Equal(0m, rows.Sum(x => x.Naturaleza == "D" ? x.Valor : -x.Valor));
    }
    public async ValueTask DisposeAsync()
    {
        if (Actor == 0) return;
        await using var db = Open(); var ledgers = await db.LedgerTransacciones.Where(x => x.CreadoPor == Actor).Select(x => x.IdTransaccionLedger).ToArrayAsync();
        await db.WalletMovimientos.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
        await db.PassportBrebRetiros.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
        await db.PassportBrebDestinosOperacion.Where(x => x.IdUsuarioActor == Actor).ExecuteDeleteAsync();
        await db.WalletIdempotencias.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
        await db.LedgerMovimientos.Where(x => ledgers.Contains(x.IdTransaccionLedger)).ExecuteDeleteAsync();
        await db.LedgerTransacciones.Where(x => ledgers.Contains(x.IdTransaccionLedger)).ExecuteDeleteAsync();
        await db.KycVerificaciones.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
        await db.PinesTransaccionales.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
        await db.AccesosNegocio.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
        await db.ComercioUsuariosSolicitados.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
        await db.UsuarioRoles.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
        if (Merchant.HasValue)
        {
            await db.ComercioUsuarios.Where(x => x.IdUsuario == Actor).ExecuteDeleteAsync();
            await db.ComerciosAliados.Where(x => x.IdComercioAliado == Ally).ExecuteUpdateAsync(x => x.SetProperty(a => a.IdComercioExistente, (long?)null));
            await db.Comercios.Where(x => x.IdComercio == Merchant).ExecuteUpdateAsync(x => x.SetProperty(a => a.IdWalletComercio, (long?)null));
            await db.WalletSaldos.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync(); await db.Wallets.Where(x => x.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.Comercios.Where(x => x.IdComercio == Merchant).ExecuteDeleteAsync(); await db.ComerciosAliados.Where(x => x.IdComercioAliado == Ally).ExecuteDeleteAsync();
        }
        if (platformUser > 0)
        {
            await db.UsuarioRoles.Where(x => x.IdUsuario == platformUser).ExecuteDeleteAsync();
            await db.Usuarios.Where(x => x.IdUsuario == platformUser).ExecuteDeleteAsync();
            await db.Personas.Where(x => x.IdPersona == platformPerson).ExecuteDeleteAsync();
        }
        await personal.DisposeAsync();
    }
}

internal sealed class BrebDestinoOperacionClock : TimeProvider
{
    private DateTimeOffset now = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => now;
    internal void Advance(TimeSpan delta) => now += delta;
}
internal sealed class BrebDestinoOperacionPaymentFake : IPassportPaymentClient
{
    internal readonly BrebContinuidadPaymentFake Core = new();
    internal readonly ConcurrentQueue<PassportCreatePaymentRequest> Requests = new();
    public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken ct = default)
    { Requests.Enqueue(request); return Core.CreateBrebPaymentAsync(request, ct); }
    public Task<PassportPaymentResponse> RetrievePaymentAsync(string id, CancellationToken ct = default) => Core.RetrievePaymentAsync(id, ct);
}
internal sealed class BrebDestinoOperacionKeyFake : IPassportKeyClient
{
    private int calls;
    internal int Calls => calls;
    private int automaticCalls, typedCalls;
    internal int AutomaticCalls => automaticCalls;
    internal int TypedCalls => typedCalls;
    internal PassportKeyType AutomaticType = PassportKeyType.PHONE;
    internal string? LastAutomaticValue;
    internal Func<DateTime> Now = () => DateTime.UtcNow;
    internal Func<PassportResolveKeyResponse, PassportResolveKeyResponse>? Alter;
    internal Func<CancellationToken, Task>? BeforeReturn;
    internal bool Fail;
    public Task<PassportResolveKeyResponse> ResolveKeyAsync(PassportResolveKeyRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref typedCalls);
        return Resolve(request.CustomerId,request.Key.KeyValue,request.Key.KeyType,ct);
    }
    public Task<PassportResolveKeyResponse> ResolveKeyValueAsync(PassportResolveKeyValueRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref automaticCalls);LastAutomaticValue=request.Key.KeyValue;
        return Resolve(request.CustomerId,request.Key.KeyValue,AutomaticType,ct);
    }
    private async Task<PassportResolveKeyResponse> Resolve(string customer,string value,PassportKeyType type,CancellationToken ct)
    {
        Interlocked.Increment(ref calls); if (BeforeReturn is not null) await BeforeReturn(ct);
        if (Fail) throw new PassportTransportException("Synthetic resolve failure; no network.");
        var response = new PassportResolveKeyResponse { Id = "synthetic-destination-" + Guid.NewGuid().ToString("N"), CustomerId = customer,
            ExpiresAt = Now().AddMinutes(30).ToString("O"), ResolvedAt = Now().ToString("O"),
            Key = new() { KeyType = type.ToString(), KeyValue = value },
            Owner = new() { IdentificationType = "CC", IdentificationNumber = "SYNTHETIC-BENEFICIARY", FirstName = "BENEFICIARIO SINTETICO" },
            Participant = new() { Name = "BANCO SINTETICO" }, Account = new() { AccountType = "SAVINGS", AccountNumber = "000000123456789" } };
        return Alter is null ? response : Alter(response);
    }
    public Task<PassportKeyResponse> CreateKeyAsync(PassportCreateKeyRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<PassportKeyResponse> SuspendKeyAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<PassportKeyResponse> ActivateKeyAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    public Task DeleteKeyAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<PassportListKeysResponse> ListKeysAsync(string id, PassportKeyType type, string value, CancellationToken ct = default) => throw new NotSupportedException();
}
