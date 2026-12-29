using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Committed synthetic commands are required to test two independent SQL
// connections. Append-only evidence is retained in the disposable loopback QA
// database until its container is destroyed; no provider client is constructed.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaRecuperacionSqlTests
{
    [TesoreriaSqlFact]
    public async Task Reinicio_y_confirmacion_simultanea_despachan_una_sola_vez_el_mismo_pendiente()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs); var provider = new Provider();
        await using var db1 = f.Abrir(); await using var db2 = f.Abrir();
        await Task.WhenAll(f.Recovery(db1, provider).ProcesarAsync(f.Intento), f.Pagos(db2, provider).EnviarAsync(f.Intento));
        Assert.Equal(1, provider.Posts);
        await using var check = f.Abrir();
        var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
        Assert.Equal("ENVIADO_PASSPORT", row.Estado); Assert.NotNull(row.FechaEnvioPassport); Assert.Equal(provider.Id, row.PassportPaymentId);
        Assert.Equal("ACTIVA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
        await f.Handler(check).AplicarAsync(f.Intento, provider.Response(f.Resolution, "REJECTED"), "RECHAZADO");
        Assert.Equal(0, await check.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Actor));
    }

    [TesoreriaSqlFact]
    public async Task Cancelacion_contra_primer_CAS_no_libera_una_orden_que_gano_el_envio()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs); var provider = new Provider();
        await using var db1 = f.Abrir(); await using var db2 = f.Abrir();
        // Independent clocks model contenders at the expiry boundary; the
        // database lock, not an in-memory timer, decides which command wins.
        var cancel = f.Recovery(db1, provider, new FixedClock(DateTimeOffset.UtcNow.AddMinutes(5)));
        await Task.WhenAll(cancel.ProcesarAsync(f.Intento), f.Pagos(db2, provider).EnviarAsync(f.Intento));
        await using var check = f.Abrir();
        var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
        var reserve = await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento);
        Assert.InRange(provider.Posts, 0, 1);
        if (provider.Posts == 0)
        {
            Assert.Equal("ERROR", row.Estado); Assert.Equal(TesoreriaRecuperacionService.DestinoVencido, row.CodigoError);
            Assert.Null(row.FechaEnvioPassport); Assert.Null(row.PassportPaymentId); Assert.Equal("LIBERADA", reserve.Estado);
        }
        else
        {
            Assert.Equal("ENVIADO_PASSPORT", row.Estado); Assert.NotNull(row.FechaEnvioPassport); Assert.Equal("ACTIVA", reserve.Estado);
            await f.Handler(check).AplicarAsync(f.Intento, provider.Response(f.Resolution, "REJECTED"), "RECHAZADO");
        }
        Assert.Equal(0, await check.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Actor));
    }

    [TesoreriaSqlFact]
    public async Task Respuesta_HTTP_perdida_no_vuelve_a_ser_enviable_tras_reinicio()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs); var provider = new Provider { PerderRespuesta = true };
        await using (var first = f.Abrir()) await f.Pagos(first, provider).EnviarAsync(f.Intento);
        await using (var restart = f.Abrir()) await f.Recovery(restart, provider).ProcesarAsync(f.Intento);
        await using (var replay = f.Abrir()) await f.Pagos(replay, provider).EnviarAsync(f.Intento);
        await using var check = f.Abrir();
        var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
        Assert.Equal(1, provider.Posts); Assert.Equal(0, provider.Gets); Assert.Equal("ENVIADO_PASSPORT", row.Estado);
        Assert.Null(row.PassportPaymentId); Assert.NotNull(row.FechaEnvioPassport);
        Assert.Equal("ACTIVA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
        Assert.Equal(0, await check.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Actor));
        // The known timeout intentionally retains its reservation for review.
    }

    [TesoreriaSqlFact]
    public async Task Tope_propio_rige_despacho_y_recuperacion_y_configuracion_invalida_conserva_reserva()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        // The normal user limit is below the synthetic company payment. Both
        // recovery and first-send CAS must use the explicit company ceiling.
        var allowed = await Fixture.Crear(cs); allowed.Limites("100", "200"); var sent = new Provider();
        await using (var db = allowed.Abrir()) await allowed.Recovery(db, sent).ProcesarAsync(allowed.Intento);
        await using (var check = allowed.Abrir())
        {
            Assert.Equal(1, sent.Posts);
            Assert.Equal("ENVIADO_PASSPORT", (await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == allowed.Intento)).Estado);
            Assert.Equal("ACTIVA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == allowed.Intento)).Estado);
            await allowed.Handler(check).AplicarAsync(allowed.Intento, sent.Response(allowed.Resolution, "REJECTED"), "RECHAZADO");
        }

        var denied = await Fixture.Crear(cs); denied.Limites("500000", "100"); var notSent = new Provider();
        await using (var db = denied.Abrir()) await denied.Recovery(db, notSent).ProcesarAsync(denied.Intento);
        await using (var check = denied.Abrir())
        {
            var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == denied.Intento);
            Assert.Equal(0, notSent.Posts); Assert.Equal("ERROR", row.Estado);
            Assert.Equal(TesoreriaRecuperacionService.LimiteActual, row.CodigoError);
            Assert.Equal("LIBERADA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == denied.Intento)).Estado);
        }

        // An invalid setting is not evidence of a failed bank payment. The
        // transaction must roll back instead of cancelling or sending it.
        var invalid = await Fixture.Crear(cs); invalid.Limites("500000", "-1"); var noCalls = new Provider();
        await using (var db = invalid.Abrir())
            Assert.Equal(MotivoBloqueoFinanciero.ConfiguracionInvalida,
                (await Assert.ThrowsAsync<OperacionFinancieraBloqueadaException>(() => invalid.Recovery(db, noCalls).ProcesarAsync(invalid.Intento))).Motivo);
        await using (var check = invalid.Abrir())
        {
            var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == invalid.Intento);
            Assert.Equal(0, noCalls.Posts); Assert.Equal(0, noCalls.Gets);
            Assert.Equal("PENDIENTE_ENVIO_PASSPORT", row.Estado); Assert.Null(row.FechaEnvioPassport);
            Assert.Equal("ACTIVA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == invalid.Intento)).Estado);
            Assert.Equal(0, await check.LedgerTransacciones.CountAsync(x => x.CreadoPor == invalid.Actor));
        }
        invalid.Limites("500000", "100");
        await using (var cleanup = invalid.Abrir()) await invalid.Recovery(cleanup, noCalls).ProcesarAsync(invalid.Intento);
    }

    [TesoreriaSqlFact]
    public async Task Asignacion_con_PIN_y_banco_fresco_no_habilita_confirmacion_ni_worker_de_envios()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs); f.Configuracion[TesoreriaCoberturaService.ClavePagos] = "false";
        f.Configuracion[TesoreriaController.ClavePreparacion] = "true";
        await using var db = f.Abrir();
        db.PinesTransaccionales.Add(new() { IdUsuario = f.Actor, PinHash = BCrypt.Net.BCrypt.HashPassword("248601"),
            LongitudPin = 6, Estado = EstadosPin.Activo, FechaCreacion = DateTime.UtcNow });
        await db.SaveChangesAsync();
        var wallets = await db.Wallets.CountAsync(); var intents = await db.TesoreriaIntentosPago.CountAsync();
        var store = new TesoreriaRegistroStore(db, TimeProvider.System); var auth = new TesoreriaAutorizacionService(db);
        var accounts = new TesoreriaCuentaService(db, f.Configuracion); var bank = new AssignmentBank(db);
        var source = await accounts.ExigirAsync(); var before = await store.LeerPresupuestoAsync(f.Actor, source.IdCuentaOperativa);
        var coverage = new TesoreriaCoberturaService(db, f.Configuracion, bank, auth, accounts);
        var provider = new Provider();
        var operations = new TesoreriaOperacionService(db, null!, f.Pagos(db, provider), auth, accounts,
            coverage, store, f.Configuracion, f.ControladorFinanciero, TimeProvider.System);
        var controller = new TesoreriaOperacionController(db, f.Configuracion, auth, accounts, store, coverage, operations)
        { ControllerContext = Context(f.Actor) };
        var request = new AsignarTesoreriaPresupuestoRequest { IdOperacion = Guid.NewGuid(), VersionEsperada = before.Version,
            TopeSolicitado = before.FondosAsignados + 100m, FondosAsignados = before.FondosAsignados + 100m,
            Origen = "PRESTAMO_SOCIOS", Observacion = "Asignación sintética con envíos cerrados", Pin = "000000" };
        Assert.IsType<BadRequestObjectResult>(await controller.Asignar(request, default));
        Assert.Equal(0, bank.Reads);
        bank.AfterRead = () => f.Configuracion[TesoreriaCoberturaService.ClaveCobertura] = "false";
        request.Pin = "248601";
        Assert.IsType<ConflictObjectResult>(await controller.Asignar(request, default));
        Assert.Equal(before.FondosAsignados, (await store.LeerPresupuestoAsync(f.Actor, source.IdCuentaOperativa)).FondosAsignados);
        Assert.False(await db.TesoreriaPresupuestoRevisiones.AnyAsync(x => x.IdOperacion == request.IdOperacion));
        f.Configuracion[TesoreriaCoberturaService.ClaveCobertura] = "true"; bank.AfterRead = null;
        request.Pin = "248601";
        var result = Assert.IsType<OkObjectResult>(await controller.Asignar(request, default));
        var body = JsonSerializer.SerializeToElement(result.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.True(body.GetProperty("data").GetProperty("asignacionHabilitada").GetBoolean());
        Assert.Equal(request.FondosAsignados, (await store.LeerPresupuestoAsync(f.Actor, source.IdCuentaOperativa)).FondosAsignados);
        Assert.True(bank.Reads >= 1); Assert.Equal(0, bank.UnderTransaction);
        var configController = new TesoreriaController(db, f.Configuracion, null!) { ControllerContext = Context(f.Actor) };
        var configResult = Assert.IsType<OkObjectResult>(await configController.Configuracion(default));
        var configBody = JsonSerializer.SerializeToElement(configResult.Value, new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("data");
        Assert.True(configBody.GetProperty("asignacionHabilitada").GetBoolean());
        Assert.False(configBody.GetProperty("pagosHabilitados").GetBoolean());
        var pending = await db.TesoreriaIntentosPago.AsNoTracking().SingleAsync(x => x.IdIntento == f.Intento);
        await Assert.ThrowsAsync<InvalidOperationException>(() => operations.ConfirmarAsync(f.Actor, pending.IdGasto,
            new() { IdOperacion = Guid.NewGuid(), IdPreparacion = pending.IdPreparacion, VersionEsperada = 1, TitularConfirmado = true }, null));
        await f.Recovery(db, provider).ProcesarAsync(f.Intento);
        Assert.Equal(0, provider.Posts); Assert.Equal(0, provider.Gets);
        Assert.Equal(intents, await db.TesoreriaIntentosPago.CountAsync());
        Assert.Equal(wallets, await db.Wallets.CountAsync());
        Assert.Equal(0, await db.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Actor));
        Assert.Equal("PENDIENTE_ENVIO_PASSPORT", (await db.TesoreriaIntentosPago.AsNoTracking().SingleAsync(x => x.IdIntento == f.Intento)).Estado);
    }

    private static ControllerContext Context(long actor) => new() { HttpContext = new DefaultHttpContext {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("idUsuario", actor.ToString(CultureInfo.InvariantCulture)),
            new Claim(ClaimTypes.Role, "SUPERUSUARIO")], "synthetic-test")) } };

    private sealed class AssignmentBank(XpayDbContext db) : IPassportCustomerAccountClient
    {
        internal int Reads, UnderTransaction;
        internal Action? AfterRead;
        public Task<PassportAccountResponse> RetrieveAccountAsync(string id, CancellationToken cancellationToken = default)
        {
            Reads++; if (db.Database.CurrentTransaction is not null) UnderTransaction++;
            AfterRead?.Invoke();
            return Task.FromResult(new PassportAccountResponse { Id = Fixture.Account, CustomerId = Fixture.Customer,
                Status = "ACTIVE", AvailableBalance = new() { Currency = "COP", Value = 1_000_000_000m },
                PendingBalance = new() { Currency = "COP", Value = 0m } });
        }
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest r, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest r, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FixedClock(DateTimeOffset value) : TimeProvider { public override DateTimeOffset GetUtcNow() => value; }
    private sealed class Provider : IPassportPaymentClient
    {
        private int posts, gets;
        internal int Posts => posts; internal int Gets => gets;
        internal string Id { get; } = Guid.NewGuid().ToString("D");
        internal bool PerderRespuesta { get; init; }
        internal PassportPaymentResponse Response(string resolution, string status = "PROCESSING") => new() { Id = Id,
            Status = status, AccountId = Fixture.Account, ResolutionId = resolution, Direction = "OUTBOUND", Amount = new() { Value = 115m, Currency = "COP" } };
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken ct = default)
        {
            Interlocked.Increment(ref posts); Assert.Equal(Fixture.Account, request.AccountId);
            Assert.Equal(115m, decimal.Parse(request.Amount.Value, CultureInfo.InvariantCulture)); Assert.Equal("COP", request.Amount.Currency);
            if (PerderRespuesta) throw new TimeoutException("Synthetic reply lost after the committed send marker.");
            return Task.FromResult(Response(request.ResolutionId));
        }
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string id, CancellationToken ct = default)
        { Interlocked.Increment(ref gets); throw new InvalidOperationException("The no-ID scenario cannot use provider GET."); }
    }

    private sealed class Fixture(string connection)
    {
        internal const string Account = "10000000-0000-4000-8000-000000000071";
        internal const string Customer = "20000000-0000-4000-8000-000000000071";
        internal Guid Intento { get; } = Guid.NewGuid();
        internal string Resolution { get; } = "qa-recovery-" + Guid.NewGuid().ToString("N");
        internal long Actor { get; private set; }
        private IConfiguration Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [TesoreriaPagoBancarioService.ClavePagos] = "true", [TesoreriaPagoBancarioService.ClaveCobertura] = "true",
            [ControlOperacionesFinancieras.ClaveInterruptor] = "true", [ControlOperacionesFinancieras.ClaveUvbValor] = "11000",
            [ControlOperacionesFinancieras.ClaveUvbAnio] = ColombiaTime.DesdeUtc(DateTime.UtcNow).Year.ToString(),
            [ControlOperacionesFinancieras.ClaveTopeDiario] = "500000", [PassportOptions.EnvOperationalAccountId] = Account,
            [PassportOptions.EnvOperationalCustomerId] = Customer, [PassportOptions.EnvBaseUrl] = "https://api.paas.sandbox.co.passportfintech.com" }).Build();
        internal void Limites(string global, string? treasury)
        { Config[ControlOperacionesFinancieras.ClaveTopeDiario] = global; Config[ControlOperacionesFinancieras.ClaveTopeDiarioTesoreria] = treasury; }
        internal IConfiguration Configuracion => Config;
        internal ControlOperacionesFinancieras ControladorFinanciero => Control();
        internal XpayDbContext Abrir() => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(connection).Options);
        private ControlOperacionesFinancieras Control() => new(Config, AmbienteXpayTests.Ambiente("Production"));
        internal TesoreriaContabilidadPago Handler(XpayDbContext db) => new(db, new(db, Config), Control(), Config, TimeProvider.System);
        internal TesoreriaPagoBancarioService Pagos(XpayDbContext db, Provider provider) => new(
            new TesoreriaPagoIntentoStore(db, Config, Control(), new(db), new(db, Config)), provider, Config, Control(), Handler(db), NullLogger<TesoreriaPagoBancarioService>.Instance);
        internal TesoreriaRecuperacionService Recovery(XpayDbContext db, Provider provider, TimeProvider? clock = null)
            => new(db, Config, new(db), Pagos(db, provider), Control(), clock ?? TimeProvider.System);

        internal static async Task<Fixture> Crear(string connection)
        {
            var f = new Fixture(connection); await using var db = f.Abrir(); await using var tx = await db.Database.BeginTransactionAsync();
            var now = DateTime.UtcNow; var suffix = Guid.NewGuid().ToString("N");
            var unit = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'").SingleAsync();
            var ledger = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == unit && x.Codigo == "110103" && x.Estado == "ACTIVA");
            var person = new Persona { IdUnidadNegocio = unit, TipoDocumento = "CC", NumeroDocumento = "TREAS-" + suffix[..20],
                PrimerNombre = "RECUPERACION", PrimerApellido = "SINTETICA", Celular = "3000000000", Estado = "ACTIVA", FechaCreacion = now };
            db.Personas.Add(person); await db.SaveChangesAsync();
            var actor = new Usuario { IdPersona = person.IdPersona, NombreUsuario = "tes_recovery_" + suffix, PasswordHash = "synthetic-no-login",
                EmailVerificado = true, Estado = "ACTIVO", FechaCreacion = now };
            db.Usuarios.Add(actor); await db.SaveChangesAsync(); f.Actor = actor.IdUsuario;
            var role = await db.Roles.SingleAsync(x => x.Codigo == "SUPERUSUARIO" && x.Estado == "ACTIVO");
            db.UsuarioRoles.Add(new() { IdUsuario = f.Actor, IdRol = role.IdRol, Estado = "ACTIVO", FechaAsignacion = now });
            var account = await db.CuentasOperativas.SingleOrDefaultAsync(x => x.Proveedor == "PASSPORT" && x.Institucion == "COOPCENTRAL" && x.Moneda == "COP" && x.Ambiente == "SANDBOX");
            if (account is null)
            {
                account = new() { Proveedor = "PASSPORT", Institucion = "COOPCENTRAL", Moneda = "COP", Ambiente = "SANDBOX", AccountIdFingerprint = Fingerprint.Compute(Account),
                    ConfigKeyReference = PassportOptions.EnvOperationalAccountId, IdCuentaLedger = ledger.IdCuenta, Estado = "ACTIVA", FechaCreacion = now };
                db.CuentasOperativas.Add(account); await db.SaveChangesAsync();
            }
            Assert.Equal(Fingerprint.Compute(Account), account.AccountIdFingerprint); Assert.Equal(ledger.IdCuenta, account.IdCuentaLedger); Assert.Equal("ACTIVA", account.Estado);
            var budget = await db.TesoreriaPresupuestos.SingleOrDefaultAsync(x => x.IdCuentaOperativa == account.IdCuentaOperativa);
            if (budget is null)
            {
                budget = new() { IdCuentaOperativa = account.IdCuentaOperativa, FechaCreacion = now, FechaActualizacion = now };
                db.TesoreriaPresupuestos.Add(budget); await db.SaveChangesAsync();
            }
            budget.TopeSolicitado += 1000; budget.FondosAsignados += 1000; budget.Version++; budget.FechaActualizacion = DateTime.UtcNow;
            await db.SaveChangesAsync();
            var expense = Guid.NewGuid(); var prep = Guid.NewGuid(); var expiry = now.AddMinutes(4);
            db.TesoreriaGastos.Add(new() { IdGasto = expense, IdCuentaOperativa = account.IdCuentaOperativa, IdUsuarioActor = f.Actor, RequestHash = new byte[32],
                Version = 1, Estado = "RESERVADO", Moneda = "COP", TotalBase = 100, TotalImpuestos = 19, TotalRetenciones = 4, NetoProveedor = 115, ReservaBruta = 119,
                FechaCreacion = now, FechaActualizacion = now });
            db.TesoreriaGastoLineas.Add(new() { IdGasto = expense, Orden = 1, Concepto = "Gasto sintético", Base = 100, Impuestos = 19, Retenciones = 4, Bruto = 119, Neto = 115 });
            db.TesoreriaDestinos.Add(new() { IdPreparacion = prep, IdGasto = expense, VersionGasto = 1, IdUsuarioActor = f.Actor, VersionSeguridadActor = actor.VersionSeguridad,
                NetoProveedor = 115, Moneda = "COP", KeyType = "ALPHA", KeyValueHash = new string('A', 64), KeyValueMasked = "@s***", TitularNombreMasked = "S***",
                EntidadFinanciera = "SINTETICA", CuentaMasked = "***0000", PassportResolutionId = f.Resolution, FechaCreacion = now, FechaExpiracion = expiry, FechaConsumo = now });
            db.TesoreriaIntentosPago.Add(new() { IdIntento = f.Intento, IdOperacion = f.Intento, IdGasto = expense, IdPreparacion = prep,
                IdCuentaOperativa = account.IdCuentaOperativa, IdUsuarioActor = f.Actor, RequestHash = new byte[32], VersionGasto = 1, Estado = "PENDIENTE_ENVIO_PASSPORT",
                NetoProveedor = 115, Moneda = "COP", PassportResolutionId = f.Resolution, PassportResolutionExpiresAtUtc = expiry, AccountIdFingerprint = account.AccountIdFingerprint,
                ConfigKeyReference = account.ConfigKeyReference, Ambiente = account.Ambiente, FechaCreacion = now, FechaActualizacion = now });
            db.TesoreriaReservas.Add(new() { IdIntento = f.Intento, IdCuentaOperativa = account.IdCuentaOperativa, Bruto = 119, Neto = 115, Retenido = 4, Estado = "ACTIVA", FechaCreacion = now });
            await db.SaveChangesAsync(); await tx.CommitAsync(); return f;
        }
    }
}
