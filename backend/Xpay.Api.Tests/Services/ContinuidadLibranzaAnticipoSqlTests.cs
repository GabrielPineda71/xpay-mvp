using System.Data.Common;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadLibranzaAnticipoSqlTests
{
    private const string Pin = "258013", Clave = "Nomina-Sintetica-QA-2026!", Fecha = "2026-11-24";
    private const decimal Valor = 100_000m;

    [Theory]
    [InlineData(false, AutorizacionDescuentoNomina.Version)]
    [InlineData(true, null)]
    [InlineData(true, "ANTICIPO_DESCUENTO_ANTERIOR")]
    public async Task Sin_autorizacion_actual_no_crea_reserva_anticipo_saldo_ledger_ni_evidencia(bool autoriza, string? version)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, Guid.NewGuid(), autoriza: autoriza, version: version));
        await f.EfectosAsync(0, 1000m);
    }

    [Fact]
    public async Task La_evidencia_vigente_se_registra_una_vez_con_el_anticipo_y_no_se_duplica_en_replay_o_GET()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid(); AnticipoResponse original;
        await using (var db = f.Abrir()) original = (await f.SolicitarAsync(db, key)).Data;
        await using (var db = f.Abrir())
        {
            var evidencia = await db.Auditorias.AsNoTracking().SingleAsync(a => a.IdUsuario == f.Usuario && a.Accion == "ANTICIPO_AUTORIZACION_DESCUENTO");
            Assert.Equal("LIBRANZA", evidencia.Modulo); Assert.Equal("libranza_anticipos", evidencia.Entidad);
            Assert.Equal(original.IdAnticipo.ToString(), evidencia.IdEntidad); Assert.Equal("EXITOSO", evidencia.Resultado);
            Assert.NotNull(evidencia.IdPersona); Assert.Null(evidencia.ValorAnterior);
            using var json = JsonDocument.Parse(evidencia.ValorNuevo!); var e = json.RootElement;
            Assert.Equal(AutorizacionDescuentoNomina.Version, e.GetProperty("version").GetString());
            Assert.Equal(AutorizacionDescuentoNomina.Texto, e.GetProperty("texto").GetString());
            Assert.Equal(AutorizacionDescuentoNomina.Sha256, e.GetProperty("sha256").GetString());
            Assert.True(e.GetProperty("aceptada").GetBoolean()); Assert.Equal(key, e.GetProperty("idempotencyKey").GetGuid());
            Assert.Equal(original.IdAnticipo, e.GetProperty("idAnticipo").GetInt64());
            Assert.Equal(f.Convenio, e.GetProperty("idConvenio").GetInt64()); Assert.Equal(f.Empleado, e.GetProperty("idEmpleado").GetInt64());
            Assert.Equal(original.ValorSolicitado, e.GetProperty("valorSolicitado").GetDecimal());
            Assert.Equal(original.ValorComision, e.GetProperty("valorComision").GetDecimal());
            Assert.Equal(original.ValorIva, e.GetProperty("valorIva").GetDecimal());
            Assert.Equal(original.ValorTotalACobrar, e.GetProperty("valorTotalACobrar").GetDecimal());
            Assert.Equal(original.FechaPagoProgramada, e.GetProperty("fechaPagoProgramada").GetString());
            Assert.InRange(e.GetProperty("fechaAceptacionUtc").GetDateTime(), evidencia.FechaEvento.AddSeconds(-1), evidencia.FechaEvento.AddSeconds(1));
            Assert.DoesNotContain(e.EnumerateObject(), p => p.Name.Equals("pin", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(Clave, evidencia.ValorNuevo!);
            var replay = await f.SolicitarAsync(db, key, autoriza: false, version: null);
            Assert.True(replay.Replayed); Igual(original, replay.Data);
            Igual(original, (await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key))!);
        }
        await f.EfectosAsync(1, 1000m + Valor);
    }

    [Fact]
    public async Task Recibo_historico_sin_evidencia_de_check_se_recupera_sin_fabricar_una_aceptacion_retroactiva()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid(); AnticipoResponse original;
        await using (var db = f.Abrir()) original = (await f.SolicitarAsync(db, key)).Data;
        await using (var db = f.Abrir())
        {
            // Solo esta fila sintética: representa un recibo anterior a la función.
            Assert.Equal(1, await db.Auditorias.Where(a => a.IdUsuario == f.Usuario && a.Accion == "ANTICIPO_AUTORIZACION_DESCUENTO").ExecuteDeleteAsync());
        }
        await using (var db = f.Abrir())
        {
            var replay = await f.SolicitarAsync(db, key, autoriza: false, version: null);
            Assert.True(replay.Replayed); Igual(original, replay.Data);
            Igual(original, (await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key))!);
        }
        await f.EfectosAsync(1, 1000m + Valor, autorizacionesEsperadas: 0);
    }

    [Fact]
    public async Task Respuesta_perdida_replay_y_GET_conservan_original_tras_otro_anticipo_y_cambio_estado()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid(); AnticipoResponse original;
        await using (var db = f.Abrir()) original = (await f.SolicitarAsync(db, key)).Data;
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, Guid.NewGuid());
        await using (var db = f.Abrir()) await db.LibranzaAnticipos.Where(a => a.IdAnticipo == original.IdAnticipo)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.Estado, "PAGADO").SetProperty(a => a.ReferenciaPago, "Pago-sintetico-posterior").SetProperty(a => a.UpdatedAt, DateTime.UtcNow));
        await using (var db = f.Abrir())
        {
            var replay = await f.SolicitarAsync(db, key); Assert.True(replay.Replayed); Igual(original, replay.Data);
            Igual(original, (await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key))!);
            Assert.Null(await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario + 1_000_000, key));
            Assert.Null(await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, Guid.NewGuid()));
            var row = await db.WalletIdempotencias.AsNoTracking().SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            Assert.True(row.RespuestaDataJson!.Length < 1000); Assert.DoesNotContain(Pin, row.RespuestaDataJson);
        }
        await f.EfectosAsync(2, 1000m + Valor * 2);
    }

    [Fact]
    public async Task Misma_GUID_concurrente_desembolsa_una_vez()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        async Task<IdempotentOperationResult<AnticipoResponse>> Operar() { await using var db = f.Abrir(); return await f.SolicitarAsync(db, key); }
        var resultados = await Task.WhenAll(Operar(), Operar()); Assert.Single(resultados, r => r.Replayed); Assert.Single(resultados, r => !r.Replayed);
        Igual(resultados[0].Data, resultados[1].Data); await f.EfectosAsync(1, 1000m + Valor);
    }

    [Fact]
    public async Task Misma_GUID_otro_monto_conflicto_y_GUID_nueva_permite_anticipo_legitimo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, key);
        await using (var db = f.Abrir()) await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.SolicitarAsync(db, key, Valor * 2));
        await using (var db = f.Abrir()) Assert.False((await f.SolicitarAsync(db, Guid.NewGuid())).Replayed);
        await f.EfectosAsync(2, 1000m + Valor * 2);
    }

    [Fact]
    public async Task Tracking_antiguo_preserva_reserva_BreB_y_otro_anticipo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); await using var viejo = f.Abrir();
        await viejo.WalletSaldos.Where(s => s.IdWallet == f.Wallet).LoadAsync(); await viejo.LibranzaEmpleados.Where(e => e.IdEmpleado == f.Empleado).LoadAsync();
        await using (var db = f.Abrir()) await f.ReservarBrebAsync(db);
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, Guid.NewGuid());
        await f.SolicitarAsync(viejo, Guid.NewGuid()); await f.EfectosAsync(2, 900m + Valor * 2, 100m);
    }

    [Fact]
    public async Task Empleado_inactivado_no_se_autoriza_por_tracking_anterior()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); await using var viejo = f.Abrir();
        await viejo.LibranzaEmpleados.Where(e => e.IdEmpleado == f.Empleado).LoadAsync();
        await using (var otro = f.Abrir()) await otro.LibranzaEmpleados.Where(e => e.IdEmpleado == f.Empleado).ExecuteUpdateAsync(s => s.SetProperty(e => e.Estado, "INACTIVO"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(viejo, Guid.NewGuid())); await f.EfectosAsync(0, 1000m);
    }

    [Fact]
    public async Task Rollback_antes_commit_revierte_todo_y_misma_GUID_puede_confirmar()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir(new FallarCommit())) await Assert.ThrowsAsync<InvalidOperationException>(() => f.SolicitarAsync(db, key));
        await f.EfectosAsync(0, 1000m);
        await using (var db = f.Abrir()) { Assert.Null(await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key)); Assert.False((await f.SolicitarAsync(db, key)).Replayed); }
        await f.EfectosAsync(1, 1000m + Valor);
    }

    [Theory]
    [InlineData("recurso")]
    [InlineData("ledger")]
    [InlineData("asiento")]
    public async Task Comprobante_incongruente_no_reproduce_otro_recurso_ni_desembolsa(string campo)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await f.SolicitarAsync(db, key);
        await using (var db = f.Abrir())
        {
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            if (campo == "recurso") row.IdRecurso += 100000;
            else if (campo == "ledger") row.IdTransaccionLedger += 100000;
            else await db.LedgerMovimientos.Where(m => m.IdTransaccionLedger == row.IdTransaccionLedger && m.Naturaleza == "C").ExecuteDeleteAsync();
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key));
            await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => f.SolicitarAsync(db, key));
        }
        await f.EfectosAsync(1, 1000m + Valor, verificarLedger: campo != "asiento");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JSON_historico_recupera_fecha_intencion_null_o_ISO_sin_otro_anticipo(bool fechaNull)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); var key = Guid.NewGuid(); AnticipoResponse original;
        await using (var db = f.Abrir()) original = (await f.SolicitarAsync(db, key, fecha: fechaNull ? null : Fecha)).Data;
        await using (var db = f.Abrir()) { var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            row.RespuestaDataJson = JsonSerializer.Serialize(original); Assert.True(row.RespuestaDataJson.Length < 1000); await db.SaveChangesAsync(); }
        await using (var db = f.Abrir()) { Igual(original, (await f.Servicio(db).ObtenerIntentoPropioAsync(f.Usuario, key))!);
            var r = await f.SolicitarAsync(db, key, fecha: fechaNull ? null : Fecha); Assert.True(r.Replayed); Igual(original, r.Data); }
        await f.EfectosAsync(1, 1000m + Valor);
    }

    [Fact]
    public async Task Reset_PIN_entre_filtro_y_reserva_invalida_prueba_servidor_sin_dinero()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        var gate = new AntesReserva(async () => { await using var otro = f.Abrir(); Assert.Equal(ResultadoPin.Correcto,
            (await new PinTransaccionalService(otro).CambiarAsync(f.Usuario, new() { PinActual = Pin, PinNuevo = "369148", ConfirmacionPinNuevo = "369148" })).Resultado); });
        await using (var db = f.Abrir(gate)) { var ex = await Assert.ThrowsAsync<PruebaPinTransaccionalException>(() => f.SolicitarAsync(db, Guid.NewGuid()));
            Assert.True(gate.Done); Assert.Equal(ResultadoPin.CambiadoConcurrentemente, ex.Resultado); }
        await f.EfectosAsync(0, 1000m);
    }

    [Fact]
    public async Task Filtro_optin_autentica_PIN_real_borra_DTO_y_entrega_prueba_privada_al_servicio()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); await using var db = f.Abrir();
        var req = new SolicitarAnticipoRequest { ValorSolicitado = Valor, FechaSimulada = Fecha, Pin = Pin,
            AutorizaDescuentoNomina = true, VersionAutorizacionDescuento = AutorizacionDescuentoNomina.Version };
        var api = f.Controller(db, Guid.NewGuid());
        api.HttpContext.RequestServices = new ServiceCollection().AddSingleton(db).AddSingleton(new PinTransaccionalService(db)).BuildServiceProvider();
        var action = new ActionContext(api.HttpContext, new RouteData(), new ActionDescriptor(), new ModelStateDictionary());
        var context = new ActionExecutingContext(action, new List<IFilterMetadata>(), new Dictionary<string, object?> { ["req"] = req }, api);
        var ejecutado = false;
        await new RequierePinTransaccionalAttribute(conPrueba: true).OnActionExecutionAsync(context, async () =>
        { ejecutado = true; Assert.Null(req.Pin); var prueba = PruebaPinTransaccional.Obtener(api.HttpContext); Assert.NotNull(prueba);
            Assert.Equal("{}", JsonSerializer.Serialize(prueba)); var result = await api.SolicitarAnticipo(req); Assert.IsType<OkObjectResult>(result);
            return new ActionExecutedContext(action, new List<IFilterMetadata>(), api) { Result = result }; });
        Assert.True(ejecutado); await f.EfectosAsync(1, 1000m + Valor);
    }

    [Fact]
    public async Task Sin_prueba_servidor_un_PIN_en_DTO_no_autoriza_action_directa()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync(); await using var db = f.Abrir();
        var result = Assert.IsType<ObjectResult>(await f.Controller(db, Guid.NewGuid()).SolicitarAnticipo(new() { ValorSolicitado = Valor, FechaSimulada = Fecha, Pin = Pin }));
        Assert.Equal(428, result.StatusCode); await f.EfectosAsync(0, 1000m);
    }

    [Fact]
    public async Task Cinco_PIN_incorrectos_no_emiten_capacidad_y_bloqueo_no_se_revierte()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearAsync();
        for (var i = 0; i < 5; i++) { await using var db = f.Abrir(); var r = await PruebaPinTransaccional.AutenticarAsync(db, f.Usuario, "999999");
            Assert.Null(r.Prueba); Assert.NotEqual(ResultadoPin.Correcto, r.Verificacion.Resultado); }
        await using (var db = f.Abrir()) { var r = await PruebaPinTransaccional.AutenticarAsync(db, f.Usuario, Pin);
            Assert.Null(r.Prueba); Assert.Equal(ResultadoPin.Bloqueado, r.Verificacion.Resultado); }
        await f.EfectosAsync(0, 1000m);
    }

    [Fact]
    public void Prueba_PIN_no_tiene_constructor_publico_ni_serializa_sus_datos_internos()
    {
        Assert.Empty(typeof(PruebaPinTransaccional).GetConstructors());
        var constructor = Assert.Single(typeof(PruebaPinTransaccional).GetConstructors(BindingFlags.Instance | BindingFlags.NonPublic));
        var proof = constructor.Invoke(new object?[] { 11L, 22L, "synthetic-private-hash", (byte?)6 });
        Assert.Equal("{}", JsonSerializer.Serialize(proof)); Assert.DoesNotContain("hash", proof.ToString()!, StringComparison.OrdinalIgnoreCase);
    }

    private static void Igual(AnticipoResponse esperado, AnticipoResponse actual)
    { Assert.NotNull(actual); foreach (var p in typeof(AnticipoResponse).GetProperties()) Assert.Equal(p.GetValue(esperado), p.GetValue(actual)); }
    private sealed class FallarCommit : DbTransactionInterceptor
    { public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction t, TransactionEventData e, InterceptionResult r, CancellationToken ct = default) => throw new InvalidOperationException("Fallo sintético antes de commit."); }
    private sealed class AntesReserva(Func<Task> callback) : DbCommandInterceptor
    { public bool Done; public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand c, CommandEventData e, InterceptionResult<DbDataReader> r, CancellationToken ct = default)
        { if (!Done && c.CommandText.Contains("INSERT") && c.CommandText.Contains("[wallet_idempotencia]")) { Done = true; await callback(); } return r; } }

    internal sealed class Fixture(string cs) : IAsyncDisposable
    {
        private readonly BrebContinuidadFixture cuenta = new(cs);
        private long convenio;
        public long Convenio => convenio;
        public long Usuario => cuenta.Usuario; public long Wallet => cuenta.Wallet; public long Empleado { get; private set; }
        public XpayDbContext Abrir(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).AddInterceptors(interceptors).Options);
        public LibranzaAnticipoService Servicio(XpayDbContext db) => new(db, NullLogger<LibranzaAnticipoService>.Instance,
            new(new ConfigurationBuilder().Build(), AmbienteXpayTests.Ambiente("QA")));
        public LibranzaClienteController Controller(XpayDbContext db, Guid key)
        { var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("idUsuario", Usuario.ToString()) }, "synthetic")) };
            http.Request.Headers["Idempotency-Key"] = key.ToString(); return new(Servicio(db), NullLogger<LibranzaClienteController>.Instance, AmbienteXpayTests.Ambiente("QA")) { ControllerContext = new() { HttpContext = http } }; }
        public async Task<IdempotentOperationResult<AnticipoResponse>> SolicitarAsync(XpayDbContext db, Guid key, decimal valor = Valor, string? fecha = Fecha,
            bool autoriza = true, string? version = AutorizacionDescuentoNomina.Version)
        { var r = await PruebaPinTransaccional.AutenticarAsync(db, Usuario, Pin); Assert.Equal(ResultadoPin.Correcto, r.Verificacion.Resultado);
            return await Servicio(db).SolicitarAnticipoAsync(Usuario, new() { ValorSolicitado = valor, FechaSimulada = fecha,
                AutorizaDescuentoNomina = autoriza, VersionAutorizacionDescuento = version }, key, r.Prueba!); }
        public async Task ReservarBrebAsync(XpayDbContext db) =>
            _ = await cuenta.Servicio(db, new BrebContinuidadPaymentFake()).SolicitarRetiroRealAsync(cuenta.Persona, Usuario, 100m, Guid.NewGuid());
        public async Task CrearAsync()
        {
            await cuenta.SembrarAsync(); await using var db = Abrir(); var now = DateTime.UtcNow;
            var u = await db.Usuarios.SingleAsync(u => u.IdUsuario == Usuario); u.PasswordHash = BCrypt.Net.BCrypt.HashPassword(Clave, 4); await db.SaveChangesAsync();
            await new PinTransaccionalService(db).CrearAsync(Usuario, new() { ClaveActual = Clave, Pin = Pin, ConfirmacionPin = Pin });
            var c = new LibranzaEmpresaConvenio { NombreEmpresa = "Convenio sintético de continuidad", Nit = "CONT-" + Guid.NewGuid().ToString("N")[..12], Estado = "ACTIVO",
                PeriodicidadPago = "MENSUAL", PorcentajeMaximoCupo = 30m, PermiteAnticipodiaPago = true, FechaInicio = now, CreatedAt = now };
            db.LibranzaEmpresasConvenio.Add(c); await db.SaveChangesAsync(); convenio = c.IdConvenio;
            db.LibranzaParametrosEmpresas.Add(new() { IdConvenio = convenio, PorcentajeMaximoCupo = 30m, MomentoCobroComision = "VENCIDO", MontoMinimoAnticipo = Valor, IvaPorcentaje = 19m, Estado = "ACTIVO", CreatedAt = now });
            db.LibranzaRangosCobro.Add(new() { IdConvenio = convenio, ValorDesde = 1m, ValorHasta = 1_000_000m, TipoCobro = "FIJO", ValorCobro = 5000m, AplicaIva = true, Estado = "ACTIVO", CreatedAt = now });
            var documento = await db.Personas.Where(p => p.IdPersona == cuenta.Persona).Select(p => p.NumeroDocumento).SingleAsync();
            var e = new LibranzaEmpleado { IdConvenio = convenio, TipoDocumento = "CC", NumeroDocumento = documento!, Nombres = "Empleado sintético", SalarioMensual = 1_000_000m,
                PeriodicidadPago = "MENSUAL", Estado = "ACTIVO", CupoPreliminar = 300_000m, OrigenCarga = "MANUAL", CreatedAt = now };
            db.LibranzaEmpleados.Add(e); await db.SaveChangesAsync(); Empleado = e.IdEmpleado;
            db.LibranzaEmpleadoCortesPago.Add(new() { IdEmpleado = Empleado, NumeroCorte = 1, DiaPago = 30, ValorPagoProgramado = 1_000_000m, Estado = "ACTIVO", CreatedAt = now });
            db.LibranzaEmpleadoUsuarios.Add(new() { IdEmpleado = Empleado, IdUsuario = Usuario, IdWallet = Wallet, Estado = "ACTIVO", CreatedAt = now }); await db.SaveChangesAsync();
        }
        public async Task EfectosAsync(int cantidad, decimal saldo, decimal retenido = 0, bool verificarLedger = true, int? autorizacionesEsperadas = null)
        {
            await using var db = Abrir(); var s = await db.WalletSaldos.AsNoTracking().SingleAsync(s => s.IdWallet == Wallet);
            Assert.Equal(saldo, s.SaldoDisponible); Assert.Equal(retenido, s.SaldoRetenido);
            Assert.Equal(cantidad, await db.LibranzaAnticipos.CountAsync(a => a.IdUsuario == Usuario));
            Assert.Equal(cantidad, await db.WalletMovimientos.CountAsync(m => m.IdWallet == Wallet && m.TipoMovimiento == "ANTICIPO_NOMINA"));
            Assert.Equal(cantidad, await db.WalletIdempotencias.CountAsync(i => i.IdUsuario == Usuario && i.Endpoint == IdempotencyEndpoints.LibranzaAnticipoDesembolso));
            Assert.Equal(autorizacionesEsperadas ?? cantidad,
                await db.Auditorias.CountAsync(a => a.IdUsuario == Usuario && a.Accion == "ANTICIPO_AUTORIZACION_DESCUENTO"));
            if (verificarLedger) { var ids = await db.LedgerTransacciones.Where(t => t.CreadoPor == Usuario && t.TipoTransaccion == "LIBRANZA_ANTICIPO_DESEMBOLSO").Select(t => t.IdTransaccionLedger).ToArrayAsync();
                var m = await db.LedgerMovimientos.Where(m => ids.Contains(m.IdTransaccionLedger)).ToListAsync(); Assert.Equal(Valor * cantidad, m.Where(m => m.Naturaleza == "D").Sum(m => m.Valor)); Assert.Equal(Valor * cantidad, m.Where(m => m.Naturaleza == "C").Sum(m => m.Valor)); }
        }
        public async ValueTask DisposeAsync()
        {
            await using (var db = Abrir()) { if (Usuario > 0) {
                    await db.Auditorias.Where(a => a.IdUsuario == Usuario).ExecuteDeleteAsync();
                    await db.PinesTransaccionales.Where(p => p.IdUsuario == Usuario).ExecuteDeleteAsync(); }
                if (convenio > 0) {
                    SyntheticInboundClaimCleanup.ExigirLocal(db);
                    var idsLote = await db.LibranzaLotesRecaudo.Where(l => l.IdConvenio == convenio).Select(l => l.IdLote).ToListAsync();
                    var paymentIds=await db.LibranzaLotesRecaudo.Where(l=>l.IdConvenio==convenio&&l.PassportPaymentId!=null).Select(l=>l.PassportPaymentId!).ToArrayAsync();
                    await SyntheticInboundClaimCleanup.EliminarAsync(db,paymentIds,lotes:idsLote);
                    await db.LibranzaLoteRecaudoDetalles.Where(d => idsLote.Contains(d.IdLote)).ExecuteDeleteAsync();
                    await db.LibranzaLotesRecaudo.Where(l => l.IdConvenio == convenio).ExecuteDeleteAsync(); }
                if (Empleado > 0) { await db.LibranzaAnticipos.Where(a => a.IdEmpleado == Empleado).ExecuteDeleteAsync(); await db.LibranzaEmpleadoUsuarios.Where(a => a.IdEmpleado == Empleado).ExecuteDeleteAsync();
                    await db.LibranzaEmpleadoCortesPago.Where(c => c.IdEmpleado == Empleado).ExecuteDeleteAsync(); await db.LibranzaEmpleados.Where(e => e.IdEmpleado == Empleado).ExecuteDeleteAsync(); }
                if (convenio > 0) { await db.LibranzaRangosCobro.Where(r => r.IdConvenio == convenio).ExecuteDeleteAsync(); await db.LibranzaParametrosEmpresas.Where(p => p.IdConvenio == convenio).ExecuteDeleteAsync(); await db.LibranzaEmpresasConvenio.Where(c => c.IdConvenio == convenio).ExecuteDeleteAsync(); } }
            await cuenta.DisposeAsync();
        }
    }
}
