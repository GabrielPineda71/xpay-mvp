using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaContabilidadPagoTests
{
    [Theory]
    [InlineData("ENVIADO_PASSPORT", "LIQUIDADO", false)]
    [InlineData("ENVIADO_PASSPORT", "RECHAZADO", false)]
    [InlineData("LIQUIDADO", "LIQUIDADO", true)]
    [InlineData("RECHAZADO", "RECHAZADO", true)]
    [InlineData("LIQUIDADO", "ENVIADO_PASSPORT", true)]
    [InlineData("RECHAZADO", "ENVIADO_PASSPORT", true)]
    [InlineData("ERROR", "ENVIADO_PASSPORT", true)]
    public void Estado_final_no_se_reabre_y_observacion_transitoria_tardia_es_inofensiva(string guardado, string recibido, bool replay)
        => Assert.Equal(replay, TesoreriaContabilidadPago.EsResultadoYaAplicado(guardado, recibido));

    [Theory]
    [InlineData("LIQUIDADO", "RECHAZADO")]
    [InlineData("RECHAZADO", "LIQUIDADO")]
    [InlineData("ERROR", "LIQUIDADO")]
    [InlineData("ERROR", "RECHAZADO")]
    public void Estado_final_contradictorio_no_libera_ni_liquida_de_nuevo(string guardado, string recibido)
        => Assert.Throws<InvalidOperationException>(() => TesoreriaContabilidadPago.EsResultadoYaAplicado(guardado, recibido));

    [Theory]
    [InlineData(4)] [InlineData(0)]
    public void Reserva_bruta_protege_neto_y_retencion_y_mantiene_el_snapshot_monetario(decimal retenido)
    {
        var (i, g, r) = Reserva(retenido);
        TesoreriaContabilidadPago.ExigirReserva(i, g, r);
        Assert.Equal(r.Bruto, r.Neto + r.Retenido);
        Assert.Equal(g.TotalBase + g.TotalImpuestos, r.Bruto);
    }

    [Theory]
    [InlineData("version")] [InlineData("cuenta")] [InlineData("gasto")] [InlineData("intento")]
    [InlineData("neto")] [InlineData("bruto")] [InlineData("retenido")] [InlineData("reserva_consumida")]
    [InlineData("gasto_final")] [InlineData("moneda")] [InlineData("fraccion")]
    [InlineData("ledger_ya_asociado")] [InlineData("reserva_cerrada")] [InlineData("intento_finalizado")]
    public void Reserva_o_snapshot_distinto_no_autoriza_asiento(string caso)
    {
        var (i, g, r) = Reserva(4);
        switch (caso)
        {
            case "version": g.Version++; break;
            case "cuenta": r.IdCuentaOperativa++; break;
            case "gasto": g.IdGasto = Guid.NewGuid(); break;
            case "intento": r.IdIntento = Guid.NewGuid(); break;
            case "neto": r.Neto++; break;
            case "bruto": r.Bruto++; break;
            case "retenido": g.TotalRetenciones++; break;
            case "reserva_consumida": r.Estado = "CONSUMIDA"; break;
            case "gasto_final": g.Estado = "LIQUIDADO"; break;
            case "moneda": i.Moneda = "USD"; break;
            case "ledger_ya_asociado": i.IdTransaccionLedger = 55; break;
            case "reserva_cerrada": r.FechaFinalizacion = DateTime.UtcNow; break;
            case "intento_finalizado": i.FechaFinalizacion = DateTime.UtcNow; break;
            case "fraccion": r.Bruto += 0.001m; g.ReservaBruta = r.Bruto; g.TotalImpuestos += 0.001m; r.Neto += 0.001m; i.NetoProveedor = r.Neto; g.NetoProveedor = r.Neto; break;
        }
        Assert.Throws<InvalidOperationException>(() => TesoreriaContabilidadPago.ExigirReserva(i, g, r));
    }

    private static (TesoreriaIntentoPago, TesoreriaGasto, TesoreriaReserva) Reserva(decimal retenido)
    {
        var id = Guid.NewGuid(); var gasto = Guid.NewGuid();
        return (new() { IdIntento = id, IdGasto = gasto, IdCuentaOperativa = 7, VersionGasto = 1, NetoProveedor = 119 - retenido },
            new() { IdGasto = gasto, IdCuentaOperativa = 7, Version = 1, Estado = "ENVIADO_PASSPORT", TotalBase = 100, TotalImpuestos = 19, TotalRetenciones = retenido, ReservaBruta = 119, NetoProveedor = 119 - retenido },
            new() { IdIntento = id, IdCuentaOperativa = 7, Bruto = 119, Neto = 119 - retenido, Retenido = retenido });
    }
}

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaContabilidadPagoSqlTests
{
    [TesoreriaSqlFact]
    public async Task Seis_confirmaciones_concurrentes_liquidan_un_solo_asiento_sin_tocar_wallet_y_conservan_retencion()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs, 4);
        await using var before = f.Abrir(); var wallets = await before.WalletMovimientos.CountAsync();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ => {
            await using var db = f.Abrir(); await f.Handler(db).AplicarAsync(f.Intento, f.Response("SETTLED"), "LIQUIDADO");
        }));
        await using var check = f.Abrir();
        var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
        Assert.Equal("LIQUIDADO", row.Estado); Assert.NotNull(row.IdTransaccionLedger);
        var ledger = await check.LedgerTransacciones.SingleAsync(x => x.IdTransaccionLedger == row.IdTransaccionLedger);
        var moves = await check.LedgerMovimientos.Where(x => x.IdTransaccionLedger == ledger.IdTransaccionLedger).ToListAsync();
        Assert.Equal(119, ledger.ValorTotal); Assert.Equal(119, moves.Where(x => x.Naturaleza == "D").Sum(x => x.Valor));
        Assert.Equal(119, moves.Where(x => x.Naturaleza == "C").Sum(x => x.Valor)); Assert.Equal(3, moves.Count);
        Assert.Equal(1, await check.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Actor && x.TipoTransaccion == "TESORERIA_GASTO"));
        Assert.Equal("CONSUMIDA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
        Assert.Equal(4, (await check.TesoreriaRetenciones.SingleAsync(x => x.IdIntento == f.Intento)).Valor);
        Assert.Equal(wallets, await check.WalletMovimientos.CountAsync());
        Assert.Equal(f.DisponibleTrasReserva, (await new TesoreriaRegistroStore(check, TimeProvider.System).LeerPresupuestoAsync(f.Actor, f.Cuenta)).DisponiblePresupuesto);
    }

    [TesoreriaSqlTheory]
    [InlineData(0)] [InlineData(4)]
    public async Task Rechazo_definitivo_libera_reserva_una_vez_y_no_crea_ledger_ni_retencion(decimal retenido)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs, retenido);
        for (var n = 0; n < 2; n++) { await using var db = f.Abrir(); await f.Handler(db).AplicarAsync(f.Intento, f.Response("REJECTED"), "RECHAZADO"); }
        await using var check = f.Abrir();
        var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
        Assert.Equal("RECHAZADO", row.Estado); Assert.Null(row.IdTransaccionLedger);
        Assert.Equal("LIBERADA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
        Assert.False(await check.TesoreriaRetenciones.AnyAsync(x => x.IdIntento == f.Intento));
        Assert.False(await check.LedgerTransacciones.AnyAsync(x => x.CreadoPor == f.Actor && x.TipoTransaccion == "TESORERIA_GASTO"));
        Assert.Equal(f.DisponibleTrasReserva + 119, (await new TesoreriaRegistroStore(check, TimeProvider.System).LeerPresupuestoAsync(f.Actor, f.Cuenta)).DisponiblePresupuesto);
    }

    [TesoreriaSqlFact]
    public async Task Identidad_sobrevive_a_fallo_antes_de_asiento_y_reconsulta_aplica_el_mismo_pago_una_vez()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs, 4);
        await using (var fail = f.Abrir(new FalloLedger()))
            await Assert.ThrowsAsync<FalloSintetico>(() => f.Handler(fail).AplicarAsync(f.Intento, f.Response("SETTLED"), "LIQUIDADO"));
        await using (var check = f.Abrir())
        {
            var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
            Assert.Equal(f.PaymentId, row.PassportPaymentId); Assert.Equal("ENVIADO_PASSPORT", row.Estado); Assert.Null(row.IdTransaccionLedger);
            Assert.Equal("ACTIVA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
            Assert.False(await check.LedgerTransacciones.AnyAsync(x => x.CreadoPor == f.Actor && x.TipoTransaccion == "TESORERIA_GASTO"));
        }
        await using (var retry = f.Abrir()) await f.Handler(retry).AplicarAsync(f.Intento, f.Response("SETTLED"), "LIQUIDADO");
        await using var final = f.Abrir(); Assert.Equal("LIQUIDADO", (await final.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
    }

    [TesoreriaSqlFact]
    public async Task Origen_configurado_distinto_no_persiste_identidad_ni_mueve_reserva()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs, 4);
        f.Config[PassportOptions.EnvOperationalAccountId] = Guid.NewGuid().ToString("D");
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<PassportConfigurationException>(() => f.Handler(db).AplicarAsync(f.Intento, f.Response("SETTLED"), "LIQUIDADO"));
        await using var check = f.Abrir();
        Assert.Null((await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento)).PassportPaymentId);
        Assert.Equal("ACTIVA", (await check.TesoreriaReservas.SingleAsync(x => x.IdIntento == f.Intento)).Estado);
    }

    [TesoreriaSqlFact]
    public async Task Respuesta_transitoria_guarda_id_sin_asiento_y_una_respuesta_tardia_no_cambia_terminal()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs, 0);
        await using (var db = f.Abrir()) await f.Handler(db).AplicarAsync(f.Intento, f.Response("PROCESSING"), "ENVIADO_PASSPORT");
        await using (var check = f.Abrir())
        {
            var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
            Assert.Equal(f.PaymentId, row.PassportPaymentId); Assert.Equal("ENVIADO_PASSPORT", row.Estado); Assert.Null(row.IdTransaccionLedger);
        }
        await using (var db = f.Abrir()) await f.Handler(db).AplicarAsync(f.Intento, f.Response("SETTLED"), "LIQUIDADO");
        DateTime? finalDate; long? ledger;
        await using (var check = f.Abrir())
        {
            var row = await check.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
            finalDate = row.FechaFinalizacion; ledger = row.IdTransaccionLedger;
            Assert.Equal(2, await check.LedgerMovimientos.CountAsync(x => x.IdTransaccionLedger == ledger));
            Assert.False(await check.TesoreriaRetenciones.AnyAsync(x => x.IdIntento == f.Intento));
        }
        await using (var late = f.Abrir()) await f.Handler(late).AplicarAsync(f.Intento, f.Response("PROCESSING"), "ENVIADO_PASSPORT");
        await using (var opposite = f.Abrir()) await Assert.ThrowsAsync<InvalidOperationException>(() => f.Handler(opposite).AplicarAsync(f.Intento, f.Response("REJECTED"), "RECHAZADO"));
        await using var final = f.Abrir(); var last = await final.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == f.Intento);
        Assert.Equal("LIQUIDADO", last.Estado); Assert.Equal(finalDate, last.FechaFinalizacion); Assert.Equal(ledger, last.IdTransaccionLedger);
    }

    private sealed class FalloSintetico : Exception;
    private sealed class FalloLedger : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData data, InterceptionResult<int> result, CancellationToken ct = default)
        {
            if (data.Context!.ChangeTracker.Entries<LedgerTransaccion>().Any(x => x.State == EntityState.Added)) throw new FalloSintetico();
            return ValueTask.FromResult(result);
        }
    }

    // Append-only synthetic evidence lives only in the disposable loopback DB.
    // No trigger is disabled and no broad cleanup deletes financial history.
    private sealed class Fixture(string connection)
    {
        internal IConfiguration Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [PassportOptions.EnvBaseUrl] = "https://api.paas.sandbox.co.passportfintech.com/",
            [PassportOptions.EnvOperationalAccountId] = "10000000-0000-4000-8000-000000000071",
            [PassportOptions.EnvOperationalCustomerId] = "20000000-0000-4000-8000-000000000071",
            [ControlOperacionesFinancieras.ClaveInterruptor] = "true"
        }).Build();
        internal long Actor { get; private set; }
        internal long Cuenta { get; private set; }
        internal decimal DisponibleTrasReserva { get; private set; }
        internal Guid Intento { get; } = Guid.NewGuid();
        internal string PaymentId { get; } = Guid.NewGuid().ToString("D");
        private string Resolution { get; } = "synthetic-resolution-" + Guid.NewGuid().ToString("N");
        private decimal Neto { get; set; }
        internal XpayDbContext Abrir(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<XpayDbContext>()
            .UseSqlServer(connection).AddInterceptors(interceptors).Options);
        internal TesoreriaContabilidadPago Handler(XpayDbContext db) => new(db, new(db, Config),
            new(Config, AmbienteXpayTests.Ambiente("Production")), Config, TimeProvider.System);
        internal PassportPaymentResponse Response(string status) => new() { Id = PaymentId, Status = status, AccountId = Config[PassportOptions.EnvOperationalAccountId],
            ResolutionId = Resolution, Direction = "OUTBOUND", Amount = new() { Value = Neto, Currency = "COP" } };

        internal static async Task<Fixture> Crear(string cs, decimal retenido)
        {
            var f = new Fixture(cs) { Neto = 119 - retenido }; var now = DateTime.UtcNow.AddSeconds(-2); var suffix = Guid.NewGuid().ToString("N");
            await using var db = f.Abrir();
            var unit = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL'").SingleAsync();
            var bank = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == unit && x.Codigo == "110103" && x.Estado == "ACTIVA");
            var persona = new Persona { IdUnidadNegocio = unit, TipoDocumento = "CC", NumeroDocumento = "TL-" + suffix[..20],
                PrimerNombre = "TESORERIA", PrimerApellido = "SINTETICA", Celular = "3000000000", Estado = "ACTIVA", FechaCreacion = now };
            db.Personas.Add(persona); await db.SaveChangesAsync();
            var actor = new Usuario { IdPersona = persona.IdPersona, NombreUsuario = "tes_ledger_" + suffix, PasswordHash = "synthetic-no-login", Estado = "ACTIVO", FechaCreacion = now };
            db.Usuarios.Add(actor); await db.SaveChangesAsync(); f.Actor = actor.IdUsuario;
            var cuenta = await db.CuentasOperativas.SingleOrDefaultAsync(x => x.Proveedor == "PASSPORT" && x.Institucion == "COOPCENTRAL" && x.Moneda == "COP" && x.Ambiente == "SANDBOX");
            if (cuenta is null)
            {
                cuenta = new() { Proveedor = "PASSPORT", Institucion = "COOPCENTRAL", Moneda = "COP", Ambiente = "SANDBOX",
                    AccountIdFingerprint = Fingerprint.Compute(f.Config[PassportOptions.EnvOperationalAccountId]), ConfigKeyReference = PassportOptions.EnvOperationalAccountId,
                    IdCuentaLedger = bank.IdCuenta, Estado = "ACTIVA", FechaCreacion = now };
                db.CuentasOperativas.Add(cuenta); await db.SaveChangesAsync();
            }
            Assert.Equal(Fingerprint.Compute(f.Config[PassportOptions.EnvOperationalAccountId]), cuenta.AccountIdFingerprint);
            Assert.Equal(PassportOptions.EnvOperationalAccountId, cuenta.ConfigKeyReference);
            Assert.Equal(bank.IdCuenta, cuenta.IdCuentaLedger); Assert.Equal("ACTIVA", cuenta.Estado);
            f.Cuenta = cuenta.IdCuentaOperativa;
            var budget = await db.TesoreriaPresupuestos.SingleOrDefaultAsync(x => x.IdCuentaOperativa == f.Cuenta);
            if (budget is null)
            {
                budget = new() { IdCuentaOperativa = f.Cuenta, TopeSolicitado = 0, FondosAsignados = 0, Version = 0, FechaCreacion = now, FechaActualizacion = now };
                db.TesoreriaPresupuestos.Add(budget); await db.SaveChangesAsync();
            }
            budget.TopeSolicitado += 1000; budget.FondosAsignados += 1000; budget.Version++; budget.FechaActualizacion = DateTime.UtcNow;
            await db.SaveChangesAsync();
            var idGasto = Guid.NewGuid(); var prep = Guid.NewGuid();
            db.TesoreriaGastos.Add(new() { IdGasto = idGasto, IdCuentaOperativa = f.Cuenta, IdUsuarioActor = f.Actor, RequestHash = new byte[32], Version = 1,
                Estado = "ENVIADO_PASSPORT", Moneda = "COP", TotalBase = 100, TotalImpuestos = 19, TotalRetenciones = retenido,
                NetoProveedor = f.Neto, ReservaBruta = 119, FechaCreacion = now, FechaActualizacion = now });
            db.TesoreriaGastoLineas.Add(new() { IdGasto = idGasto, Orden = 1, Concepto = "Gasto sintético", Base = 100, Impuestos = 19, Retenciones = retenido, Bruto = 119, Neto = f.Neto });
            db.TesoreriaDestinos.Add(new() { IdPreparacion = prep, IdGasto = idGasto, VersionGasto = 1, IdUsuarioActor = f.Actor, VersionSeguridadActor = 0,
                NetoProveedor = f.Neto, Moneda = "COP", KeyType = "ALPHA", KeyValueHash = new string('A', 64), KeyValueMasked = "@s***", TitularNombreMasked = "S***", EntidadFinanciera = "SINTETICA", CuentaMasked = "***0000",
                PassportResolutionId = f.Resolution, FechaCreacion = now, FechaExpiracion = now.AddMinutes(4), FechaConsumo = now });
            db.TesoreriaIntentosPago.Add(new() { IdIntento = f.Intento, IdOperacion = f.Intento, IdGasto = idGasto, IdPreparacion = prep, IdCuentaOperativa = f.Cuenta, IdUsuarioActor = f.Actor,
                RequestHash = new byte[32], VersionGasto = 1, Estado = "ENVIADO_PASSPORT", NetoProveedor = f.Neto, Moneda = "COP", PassportResolutionId = f.Resolution,
                PassportResolutionExpiresAtUtc = now.AddMinutes(4), AccountIdFingerprint = cuenta.AccountIdFingerprint, ConfigKeyReference = cuenta.ConfigKeyReference, Ambiente = cuenta.Ambiente,
                FechaCreacion = now, FechaEnvioPassport = now, FechaActualizacion = now });
            db.TesoreriaReservas.Add(new() { IdIntento = f.Intento, IdCuentaOperativa = f.Cuenta, Bruto = 119, Neto = f.Neto, Retenido = retenido, Estado = "ACTIVA", FechaCreacion = now });
            await db.SaveChangesAsync();
            f.DisponibleTrasReserva = (await new TesoreriaRegistroStore(db, TimeProvider.System).LeerPresupuestoAsync(f.Actor, f.Cuenta)).DisponiblePresupuesto;
            return f;
        }
    }
}
