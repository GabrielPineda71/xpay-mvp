using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Data.Common;
using System.Security.Claims;
using System.Text.Json;
using Xpay.Api.Exceptions;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Controllers;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Business-service path on real disposable SQL. No API host or external client.
// A RED invariant remains RED: these tests never turn a reproduced defect into PASS.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class ContinuidadCarteraSqlTests
{
    private const string Clave = "Continuidad-Sintetica-QA-2026!";
    private const string PinCorrecto = "258013";
    private const string PinIncorrecto = "999999";
    private const decimal Capital = 100_000m, Abono = 10_000m;

    [Fact]
    public async Task Control_pago_unico_con_PIN_correcto_debita_un_abono_y_asiento_balanceado()
    {
        if (!BrebContinuidadFixture.Conexion(out var connection)) return;
        await using var f = new Fixture(connection); await f.CrearPrestamoAsync();
        await using (var db = f.Abrir())
            Assert.Equal(ResultadoPin.Correcto, (await new PinTransaccionalService(db).VerificarAsync(f.Usuario, PinCorrecto)).Resultado);
        await using (var db = f.Abrir())
            await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid());
        var foto = await f.FotoAsync();
        Assert.Equal(1, foto.Pagos); Assert.Equal(Capital - Abono, foto.Saldo);
        Assert.Equal(Abono, foto.TotalPagado); Assert.Equal(foto.Debitos, foto.Creditos);
    }

    [Fact]
    public async Task Respuesta_perdida_tras_commit_y_reenvio_de_misma_solicitud_no_debe_duplicar_abono()
    {
        if (!BrebContinuidadFixture.Conexion(out var connection)) return;
        await using var f = new Fixture(connection); await f.CrearPrestamoAsync();
        var solicitud = new PagarCuotaWalletRequest(f.Utilizacion, Abono, PinCorrecto);
        var key = Guid.NewGuid();
        // Commit succeeded, but the caller never receives/uses its result.
        await using (var db = f.Abrir()) _ = await Servicio(db).PagarCuotaWalletAsync(solicitud, f.Usuario, key);
        // New context/service models recovery after a lost reply or process restart.
        await using (var db = f.Abrir())
            Assert.True((await Servicio(db).PagarCuotaWalletAsync(solicitud, f.Usuario, key)).Replayed);
        var foto = await f.FotoAsync();
        Assert.Equal(1, foto.Pagos); Assert.Equal(Capital - Abono, foto.Saldo); Assert.Equal(Abono, foto.TotalPagado);
    }

    [Fact]
    public async Task PIN_incorrecto_real_de_seis_digitos_no_debe_crear_pago_ni_debitar_Wallet()
    {
        if (!BrebContinuidadFixture.Conexion(out var connection)) return;
        await using var f = new Fixture(connection); await f.CrearPrestamoAsync();
        await using (var db = f.Abrir())
        {
            // Compare against the real persisted BCrypt PIN hash first. Counting
            // this failed PIN attempt changes no balance, ledger or payment row.
            var comprobacion = await new PinTransaccionalService(db).VerificarAsync(f.Usuario, PinIncorrecto);
            Assert.Equal(ResultadoPin.Incorrecto, comprobacion.Resultado);
        }
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<CarteraPinException>(() => Servicio(db).PagarCuotaWalletAsync(
                new(f.Utilizacion, Abono, PinIncorrecto), f.Usuario, Guid.NewGuid()));
        var foto = await f.FotoAsync();
        Assert.Equal(0, foto.Pagos); Assert.Equal(Capital, foto.Saldo); Assert.Equal(0m, foto.TotalPagado);
    }

    [Fact]
    public async Task GUID_repetido_con_otro_monto_conflicto_y_GUID_nuevo_permite_abono_legitimo()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, key);
        await using (var db = f.Abrir()) await Assert.ThrowsAsync<IdempotencyConflictException>(() =>
            Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono * 2, PinCorrecto), f.Usuario, key));
        Assert.Equal(1, (await f.FotoAsync()).Pagos);
        await using (var db = f.Abrir())
            Assert.False((await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid())).Replayed);
        var foto = await f.FotoAsync(); Assert.Equal(2, foto.Pagos); Assert.Equal(Capital - Abono * 2, foto.Saldo);
    }

    [Fact]
    public async Task Replay_multicuota_despues_otro_pago_conserva_recibo_original_y_GET_solo_titular()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync(2); var key = Guid.NewGuid();
        PagoCuotaResultDto original;
        await using (var db = f.Abrir()) original = (await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, 75_000m, PinCorrecto), f.Usuario, key)).Data;
        Assert.Equal(2, original.CuotasAfectadas.Count);
        await using (var db = f.Abrir()) await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid());
        await using (var db = f.Abrir())
        {
            var replay = await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, 75_000m, PinCorrecto), f.Usuario, key);
            Assert.True(replay.Replayed); AssertReciboOriginal(original, replay.Data);
            AssertReciboOriginal(original, await Servicio(db).ObtenerIntentoPagoCuotaAsync(f.Usuario, key));
            Assert.Null(await Servicio(db).ObtenerIntentoPagoCuotaAsync(f.Usuario + 1_000_000, key));
            Assert.Null(await Servicio(db).ObtenerIntentoPagoCuotaAsync(f.Usuario, Guid.NewGuid()));
        }
        Assert.Equal(2, (await f.FotoAsync()).Pagos);
        await using var lectura = f.Abrir();
        var row = await lectura.WalletIdempotencias.AsNoTracking().SingleAsync(x => x.IdUsuario == f.Usuario && x.IdempotencyKey == key);
        Assert.True(row.RespuestaDataJson!.Length < 1000);
        Assert.Equal(new DateTime(9999, 12, 31, 23, 59, 59, 999), row.FechaExpiracion);
        Assert.DoesNotContain(PinCorrecto, row.RespuestaDataJson); Assert.DoesNotContain("PinHash", row.RespuestaDataJson);
    }

    // SQL DECIMAL(18,2) can return 75000.00 where the original request used
    // 75000. Decimal record equality compares exact numeric value, not scale;
    // no rounding/tolerance is allowed. Compare all scalar fields and every
    // ordered cuota record, including historical saldo/state after later pays.
    private static void AssertReciboOriginal(PagoCuotaResultDto esperado, PagoCuotaResultDto? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(esperado with { CuotasAfectadas = actual.CuotasAfectadas }, actual);
        Assert.Equal<CuotaAfectadaDto>(esperado.CuotasAfectadas, actual.CuotasAfectadas);
    }

    [Fact]
    public void Comparacion_recibo_acepta_escala_decimal_equivalente_y_rechaza_cambio_en_cada_campo()
    {
        var original = new PagoCuotaResultDto(11, 22, 75000m, 100000m, 25000m, 90000m, 15000m,
            10000m, 85000m, 74000m, 500m, 200m, 250m, 50m,
            [new(33, 1, 49000m, 300m, 100m, 100m, 50m, 49550m, 0m, "PAGADA"),
             new(44, 2, 25000m, 200m, 100m, 150m, 0m, 25450m, 10000m, "PARCIAL")]);
        var otraEscala = original with { ValorPago = 75000.00m,
            CuotasAfectadas = original.CuotasAfectadas.Select(c => c with { ValorPagado = c.ValorPagado * 1.00m }).ToList() };
        AssertReciboOriginal(original, otraEscala);

        static object Cambiado(object valor) => valor switch
        {
            decimal d => d + 0.01m,
            long n => n + 1,
            int n => n + 1,
            string s => s + "_CAMBIADO",
            _ => throw new InvalidOperationException("Tipo de campo del recibo sin control de comparación."),
        };
        foreach (var campo in typeof(PagoCuotaResultDto).GetProperties().Where(p => p.Name != nameof(PagoCuotaResultDto.CuotasAfectadas)))
        {
            var cambiado = original with { };
            campo.SetValue(cambiado, Cambiado(campo.GetValue(original)!));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertReciboOriginal(original, cambiado));
        }
        for (var indice = 0; indice < original.CuotasAfectadas.Count; indice++)
        foreach (var campo in typeof(CuotaAfectadaDto).GetProperties())
        {
            var cuotas = original.CuotasAfectadas.Select(c => c with { }).ToList();
            campo.SetValue(cuotas[indice], Cambiado(campo.GetValue(cuotas[indice])!));
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertReciboOriginal(original, original with { CuotasAfectadas = cuotas }));
        }
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertReciboOriginal(original,
            original with { CuotasAfectadas = original.CuotasAfectadas.AsEnumerable().Reverse().ToList() }));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertReciboOriginal(original,
            original with { CuotasAfectadas = original.CuotasAfectadas.Take(1).ToList() }));
    }

    [Fact]
    public async Task Misma_key_concurrente_produce_un_solo_pago()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync(); var key = Guid.NewGuid();
        async Task Ejecutar()
        {
            await using var db = f.Abrir();
            await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, key);
        }
        await Task.WhenAll(Ejecutar(), Ejecutar());
        var foto = await f.FotoAsync(); Assert.Equal(1, foto.Pagos); Assert.Equal(Capital - Abono, foto.Saldo);
    }

    [Fact]
    public async Task Cinco_PIN_incorrectos_persisten_bloqueo_sin_reservar_pago_y_PIN_correcto_no_lo_omite()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync();
        for (var i = 0; i < PinTransaccionalService.MaxIntentos; i++)
        {
            await using var db = f.Abrir();
            await Assert.ThrowsAsync<CarteraPinException>(() => Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinIncorrecto), f.Usuario, Guid.NewGuid()));
        }
        await using (var db = f.Abrir())
        {
            var rechazo = await Assert.ThrowsAsync<CarteraPinException>(() => Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid()));
            Assert.Equal(ResultadoPin.Bloqueado, rechazo.Verificacion.Resultado);
            var pin = await db.PinesTransaccionales.AsNoTracking().SingleAsync(p => p.IdUsuario == f.Usuario);
            Assert.True(pin.Bloqueado); Assert.Equal(PinTransaccionalService.MaxIntentos, pin.IntentosFallidos);
            Assert.False(await db.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario && i.Endpoint == Xpay.Api.Common.IdempotencyEndpoints.CarteraPagoCuotaWallet));
        }
        var foto = await f.FotoAsync(); Assert.Equal(0, foto.Pagos); Assert.Equal(Capital, foto.Saldo);
    }

    [Fact]
    public async Task Cambio_PIN_entre_autenticar_y_primera_escritura_revierte_pago_y_reserva()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync();
        var gate = new CambiarPinAntesReserva(async () =>
        {
            await using var db = f.Abrir();
            var cambio = await new PinTransaccionalService(db).CambiarAsync(f.Usuario,
                new CambiarPinRequest { PinActual = PinCorrecto, PinNuevo = "369148", ConfirmacionPinNuevo = "369148" });
            Assert.Equal(ResultadoPin.Correcto, cambio.Resultado);
        });
        await using (var db = f.Abrir(gate))
        {
            var error = await Assert.ThrowsAsync<CarteraPinException>(() => Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid()));
            Assert.Equal(ResultadoPin.CambiadoConcurrentemente, error.Verificacion.Resultado); Assert.True(gate.Ejecutado);
        }
        var foto = await f.FotoAsync(); Assert.Equal(0, foto.Pagos); Assert.Equal(Capital, foto.Saldo);
        await using var lectura = f.Abrir();
        Assert.False(await lectura.WalletIdempotencias.AnyAsync(i => i.IdUsuario == f.Usuario && i.Endpoint == Xpay.Api.Common.IdempotencyEndpoints.CarteraPagoCuotaWallet));
    }

    [Fact]
    public async Task Contexto_con_tracking_antiguo_relee_saldo_cupo_y_cuotas_despues_de_otro_pago()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync();
        await using var viejo = f.Abrir();
        await viejo.WalletSaldos.Where(x => x.IdWallet == f.Wallet).LoadAsync();
        await viejo.CarteraCuposOrdinarios.Where(x => x.IdCupo == f.Cupo).LoadAsync();
        await viejo.CarteraUtilizaciones.Where(x => x.IdUtilizacion == f.Utilizacion).LoadAsync();
        await viejo.CarteraCuotas.Where(x => x.IdUtilizacion == f.Utilizacion).LoadAsync();
        await using (var otro = f.Abrir()) await Servicio(otro).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid());
        await Servicio(viejo).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, Guid.NewGuid());
        var foto = await f.FotoAsync(); Assert.Equal(2, foto.Pagos); Assert.Equal(Capital - 2 * Abono, foto.Saldo);
        Assert.Equal(2 * Abono, foto.TotalPagado);
    }

    [Fact]
    public async Task Falla_antes_commit_revierte_pago_saldo_ledger_y_reserva_y_permite_misma_key()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync(); var key = Guid.NewGuid();
        await using (var db = f.Abrir(new FallarAntesCommit()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, key));
        var antes = await f.FotoAsync(); Assert.Equal(0, antes.Pagos); Assert.Equal(Capital, antes.Saldo);
        Assert.Equal(0m, antes.Debitos); Assert.Equal(0m, antes.Creditos);
        await using (var db = f.Abrir())
        {
            Assert.Null(await Servicio(db).ObtenerIntentoPagoCuotaAsync(f.Usuario, key));
            Assert.False((await Servicio(db).PagarCuotaWalletAsync(new(f.Utilizacion, Abono, PinCorrecto), f.Usuario, key)).Replayed);
        }
        Assert.Equal(1, (await f.FotoAsync()).Pagos);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Comprobante_corrupto_no_devuelve_otro_recibo_ni_repite_dinero(bool recurso)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync(); var key = Guid.NewGuid();
        var solicitud = new PagarCuotaWalletRequest(f.Utilizacion, Abono, PinCorrecto);
        await using (var db = f.Abrir()) await Servicio(db).PagarCuotaWalletAsync(solicitud, f.Usuario, key);
        await using (var db = f.Abrir())
        {
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            if (recurso) row.IdRecurso += 1_000_000;
            else row.IdTransaccionLedger += 1_000_000;
            await db.SaveChangesAsync();
        }
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => Servicio(db).ObtenerIntentoPagoCuotaAsync(f.Usuario, key));
        await using (var db = f.Abrir())
            await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => Servicio(db).PagarCuotaWalletAsync(solicitud, f.Usuario, key));
        var foto = await f.FotoAsync(); Assert.Equal(1, foto.Pagos); Assert.Equal(Capital - Abono, foto.Saldo);
    }

    private sealed class FallarAntesCommit : DbTransactionInterceptor
    {
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData data, InterceptionResult result, CancellationToken ct = default)
            => throw new InvalidOperationException("Fallo sintético anterior al commit financiero.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Compra_QR_con_cupo_exige_PIN_real_y_con_PIN_valido_preserva_su_flujo(bool correcto)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync(); var qr = await f.CrearQrAsync();
        await using (var db = f.Abrir())
        {
            var solicitud = new PagarQrConCupoRequest(qr, 50_000m, 1, "MENSUAL", correcto ? PinCorrecto : PinIncorrecto);
            if (correcto)
            {
                var result = (await Servicio(db).PagarQrConCupoAsync(solicitud, f.Usuario, Guid.NewGuid())).Data;
                Assert.Equal(50_000m, result.ValorCompra); Assert.Equal(150_000m, result.NuevoCupoUsado);
                Assert.DoesNotContain("PinHash", JsonSerializer.Serialize(result));
            }
            else
            {
                var error = await Assert.ThrowsAsync<CarteraPinException>(() => Servicio(db).PagarQrConCupoAsync(solicitud, f.Usuario, Guid.NewGuid()));
                Assert.Equal(ResultadoPin.Incorrecto, error.Verificacion.Resultado);
            }
        }
        await using var lectura = f.Abrir();
        Assert.Equal(correcto ? 1 : 0, await lectura.VentasQr.CountAsync(v => v.IdWalletUsuario == f.Wallet));
        Assert.Equal(correcto ? 150_000m : 100_000m, await lectura.CarteraCuposOrdinarios.Where(c => c.IdCupo == f.Cupo).Select(c => c.CupoUsado).SingleAsync());
        Assert.Equal(Capital, (await f.FotoAsync()).Saldo);
    }

    private sealed class CambiarPinAntesReserva(Func<Task> cambiar) : DbCommandInterceptor
    {
        public bool Ejecutado { get; private set; }
        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (!Ejecutado && command.CommandText.Contains("[wallet_idempotencia]", StringComparison.Ordinal)
                && command.CommandText.Contains("INSERT", StringComparison.Ordinal))
            { Ejecutado = true; await cambiar(); }
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_doce_cuotas_replay_tras_otro_desembolso_y_pago_conserva_recibo_y_GET_propietario(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearPrestamoAsync();
        var codigo = qr ? await f.CrearQrAsync() : ""; var key = Guid.NewGuid(); object original;
        await using (var db = f.Abrir()) original = (await OriginarAsync(db, f, qr, codigo, key, PinCorrecto)).Data;
        var util = original is ConfirmacionUtilizacionDto avance ? avance.IdUtilizacion : ((PagarQrConCupoResultDto)original).IdUtilizacion;
        var cuotas = original is ConfirmacionUtilizacionDto a ? a.Cuotas : ((PagarQrConCupoResultDto)original).Cuotas;
        Assert.Equal(12, cuotas.Count);
        await using (var db = f.Abrir())
        {
            await OriginarAsync(db, f, qr, codigo, Guid.NewGuid(), PinCorrecto);
            await Servicio(db).PagarCuotaWalletAsync(new(util, Abono, PinCorrecto), f.Usuario, Guid.NewGuid());
        }
        await using (var db = f.Abrir())
        {
            var replay = await OriginarAsync(db, f, qr, codigo, key, PinCorrecto);
            Assert.True(replay.Replayed); AssertOriginacionOriginal(original, replay.Data);
            AssertOriginacionOriginal(original, (await LeerOrigenAsync(db, f.Usuario, qr, key))!);
            Assert.Null(await LeerOrigenAsync(db, f.Usuario + 1_000_000, qr, key));
            Assert.Null(await LeerOrigenAsync(db, f.Usuario, qr, Guid.NewGuid()));
            var row = await db.WalletIdempotencias.AsNoTracking().SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            Assert.True(row.RespuestaDataJson!.Length < 1000); Assert.DoesNotContain(PinCorrecto, row.RespuestaDataJson);
            Assert.Equal(3, await db.CarteraUtilizaciones.CountAsync(u => u.IdUsuario == f.Usuario));
            Assert.Equal(qr ? 2 : 0, await db.VentasQr.CountAsync(v => v.IdWalletUsuario == f.Wallet));
            Assert.Equal(qr ? Capital - Abono : Capital * 3 - Abono,
                await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
        }
        // Settle the original loan using real operations. A paid utilization
        // and its paid cuotas must still return the original disbursement.
        await using (var db = f.Abrir())
        {
            await Servicio(db).ConfirmarAvanceWalletAsync(new("AVANCE_WALLET", Capital, 1, "MENSUAL", PinCorrecto), f.Usuario, Guid.NewGuid());
            var restante = await db.CarteraCuotas.Where(c => c.IdUtilizacion == util).SumAsync(c => c.SaldoCuota);
            var saldoAntes = await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync();
            await Servicio(db).PagarCuotaWalletAsync(new(util, restante, PinCorrecto), f.Usuario, Guid.NewGuid());
            Assert.Equal(saldoAntes - restante, await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
            Assert.Equal("PAGADA", await db.CarteraUtilizaciones.Where(u => u.IdUtilizacion == util).Select(u => u.Estado).SingleAsync());
            Assert.False(await db.CarteraCuotas.AnyAsync(c => c.IdUtilizacion == util && (c.Estado != "PAGADA" || c.SaldoCuota != 0)));
        }
        await using (var db = f.Abrir())
        {
            AssertOriginacionOriginal(original, (await LeerOrigenAsync(db, f.Usuario, qr, key))!);
            var replay = await OriginarAsync(db, f, qr, codigo, key, PinCorrecto);
            Assert.True(replay.Replayed); AssertOriginacionOriginal(original, replay.Data);
            Assert.Equal(4, await db.CarteraUtilizaciones.CountAsync(u => u.IdUsuario == f.Usuario));
        }
    }

    [Fact]
    public async Task HTTP_Avance_sin_PIN_devuelve_PIN_REQUERIDO_sin_reserva_ni_desembolso()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); await using var db = f.Abrir();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("idUsuario", f.Usuario.ToString()) }, "synthetic")) };
        http.Request.Headers["Idempotency-Key"] = Guid.NewGuid().ToString();
        var controller = new CarteraOrdinariaController(Servicio(db), db, null!, null!, null!, null!, null!)
            { ControllerContext = new() { HttpContext = http } };
        var result = Assert.IsType<ObjectResult>(await controller.ConfirmarAvanceWallet(new("AVANCE_WALLET", Capital, 1, "MENSUAL")));
        Assert.Equal(400, result.StatusCode); Assert.Equal("PIN_REQUERIDO", JsonSerializer.SerializeToElement(result.Value).GetProperty("codigo").GetString());
        await AssertOrigenEfectosAsync(db, f, false, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_PIN_incorrecto_y_cinco_intentos_bloquean_sin_efectos(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : "";
        for (var i = 0; i < PinTransaccionalService.MaxIntentos; i++)
        {
            await using var db = f.Abrir();
            await Assert.ThrowsAsync<CarteraPinException>(() => OriginarAsync(db, f, qr, codigo, Guid.NewGuid(), PinIncorrecto));
            Assert.Equal(0, await db.CarteraUtilizaciones.CountAsync(u => u.IdUsuario == f.Usuario));
        }
        await using var lectura = f.Abrir();
        var error = await Assert.ThrowsAsync<CarteraPinException>(() => OriginarAsync(lectura, f, qr, codigo, Guid.NewGuid(), PinCorrecto));
        Assert.Equal(ResultadoPin.Bloqueado, error.Verificacion.Resultado);
        Assert.True((await lectura.PinesTransaccionales.AsNoTracking().SingleAsync(p => p.IdUsuario == f.Usuario)).Bloqueado);
        await AssertOrigenEfectosAsync(lectura, f, qr, 0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_GUID_payload_distinto_conflicto_y_nueva_GUID_permite_dos_operaciones(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : ""; var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await OriginarAsync(db, f, qr, codigo, key, PinCorrecto);
        await using (var db = f.Abrir()) await Assert.ThrowsAsync<IdempotencyConflictException>(() => OriginarAsync(db, f, qr, codigo, key, PinCorrecto, 200_000m));
        await using (var db = f.Abrir()) Assert.False((await OriginarAsync(db, f, qr, codigo, Guid.NewGuid(), PinCorrecto)).Replayed);
        await using var lectura = f.Abrir(); await AssertOrigenEfectosAsync(lectura, f, qr, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_misma_GUID_concurrente_un_solo_desembolso_venta_y_ledger(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : ""; var key = Guid.NewGuid();
        async Task<(bool Replayed, object Data)> Ejecutar() { await using var db = f.Abrir(); return await OriginarAsync(db, f, qr, codigo, key, PinCorrecto); }
        var resultados = await Task.WhenAll(Ejecutar(), Ejecutar());
        Assert.Single(resultados, r => r.Replayed); Assert.Single(resultados, r => !r.Replayed);
        AssertOriginacionOriginal(resultados[0].Data, resultados[1].Data);
        await using var lectura = f.Abrir(); await AssertOrigenEfectosAsync(lectura, f, qr, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_tracking_antiguo_no_sobrescribe_cupo_ni_saldo_de_otra_operacion(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : "";
        await using var viejo = f.Abrir();
        await viejo.CarteraCuposOrdinarios.Where(c => c.IdCupo == f.Cupo).LoadAsync();
        await viejo.WalletSaldos.Where(s => s.IdWallet == f.Wallet).LoadAsync();
        await using (var otro = f.Abrir()) await OriginarAsync(otro, f, qr, codigo, Guid.NewGuid(), PinCorrecto);
        await OriginarAsync(viejo, f, qr, codigo, Guid.NewGuid(), PinCorrecto);
        await using var lectura = f.Abrir(); await AssertOrigenEfectosAsync(lectura, f, qr, 2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_rollback_precommit_permite_recuperar_misma_GUID_sin_efectos_parciales(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : ""; var key = Guid.NewGuid();
        await using (var db = f.Abrir(new FallarAntesCommit()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => OriginarAsync(db, f, qr, codigo, key, PinCorrecto));
        await using (var db = f.Abrir())
        {
            Assert.Null(await LeerOrigenAsync(db, f.Usuario, qr, key)); await AssertOrigenEfectosAsync(db, f, qr, 0);
            Assert.False((await OriginarAsync(db, f, qr, codigo, key, PinCorrecto)).Replayed);
        }
        await using var lectura = f.Abrir(); await AssertOrigenEfectosAsync(lectura, f, qr, 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Originacion_cambio_PIN_tras_verificacion_no_permite_mover_dinero(bool qr)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : "";
        var gate = new CambiarPinAntesReserva(async () => { await using var otro = f.Abrir();
            Assert.Equal(ResultadoPin.Correcto, (await new PinTransaccionalService(otro).CambiarAsync(f.Usuario,
                new() { PinActual = PinCorrecto, PinNuevo = "369148", ConfirmacionPinNuevo = "369148" })).Resultado); });
        await using (var db = f.Abrir(gate))
        {
            var error = await Assert.ThrowsAsync<CarteraPinException>(() => OriginarAsync(db, f, qr, codigo, Guid.NewGuid(), PinCorrecto));
            Assert.True(gate.Ejecutado); Assert.Equal(ResultadoPin.CambiadoConcurrentemente, error.Verificacion.Resultado);
        }
        await using var lectura = f.Abrir(); await AssertOrigenEfectosAsync(lectura, f, qr, 0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Originacion_recibo_corrupto_GET_y_POST_no_inventan_recibo_ni_reabonan(bool qr, bool sinAsiento)
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var codigo = qr ? await f.CrearQrAsync() : ""; var key = Guid.NewGuid();
        await using (var db = f.Abrir()) await OriginarAsync(db, f, qr, codigo, key, PinCorrecto);
        await using (var db = f.Abrir())
        {
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            if (sinAsiento) await db.LedgerMovimientos.Where(m => m.IdTransaccionLedger == row.IdTransaccionLedger && m.Naturaleza == "C").ExecuteDeleteAsync();
            else row.IdTransaccionLedger += 1_000_000;
            await db.SaveChangesAsync();
        }
        await using (var db = f.Abrir()) await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => LeerOrigenAsync(db, f.Usuario, qr, key));
        await using (var db = f.Abrir()) await Assert.ThrowsAsync<IdempotencyUnavailableException>(() => OriginarAsync(db, f, qr, codigo, key, PinCorrecto));
        await using var lectura = f.Abrir(); await AssertOrigenEfectosAsync(lectura, f, qr, 1);
    }

    [Fact]
    public async Task Avance_recibo_historico_completo_sigue_recuperable_y_no_vuelve_a_desembolsar()
    {
        if (!BrebContinuidadFixture.Conexion(out var cs)) return;
        await using var f = new Fixture(cs); await f.CrearCuentaAsync(); var key = Guid.NewGuid(); ConfirmacionUtilizacionDto original;
        var req = new ConfirmarAvanceWalletRequest("AVANCE_WALLET", Capital, 1, "MENSUAL", PinCorrecto);
        await using (var db = f.Abrir()) original = (await Servicio(db).ConfirmarAvanceWalletAsync(req, f.Usuario, key)).Data;
        await using (var db = f.Abrir())
        {
            var row = await db.WalletIdempotencias.SingleAsync(i => i.IdUsuario == f.Usuario && i.IdempotencyKey == key);
            row.RespuestaDataJson = JsonSerializer.Serialize(original); Assert.True(row.RespuestaDataJson.Length < 1000); await db.SaveChangesAsync();
        }
        await using (var db = f.Abrir())
        {
            AssertOriginacionOriginal(original, (await Servicio(db).ObtenerIntentoAvanceWalletAsync(f.Usuario, key))!);
            var replay = await Servicio(db).ConfirmarAvanceWalletAsync(req, f.Usuario, key);
            Assert.True(replay.Replayed); AssertOriginacionOriginal(original, replay.Data);
            await AssertOrigenEfectosAsync(db, f, false, 1);
        }
    }

    private static async Task<(bool Replayed, object Data)> OriginarAsync(XpayDbContext db, Fixture f, bool qr, string codigo,
        Guid key, string pin, decimal valor = Capital)
    {
        if (qr) { var r = await Servicio(db).PagarQrConCupoAsync(new(codigo, valor, 12, "MENSUAL", pin), f.Usuario, key); return (r.Replayed, r.Data); }
        var avance = await Servicio(db).ConfirmarAvanceWalletAsync(new("AVANCE_WALLET", valor, 12, "MENSUAL", pin), f.Usuario, key);
        return (avance.Replayed, avance.Data);
    }

    private static async Task<object?> LeerOrigenAsync(XpayDbContext db, long usuario, bool qr, Guid key) => qr
        ? await Servicio(db).ObtenerIntentoCompraQrCupoAsync(usuario, key)
        : await Servicio(db).ObtenerIntentoAvanceWalletAsync(usuario, key);

    private static void AssertOriginacionOriginal(object esperado, object actual)
    {
        if (esperado is ConfirmacionUtilizacionDto a)
        {
            var b = Assert.IsType<ConfirmacionUtilizacionDto>(actual);
            Assert.Equal(a with { Cuotas = b.Cuotas }, b); Assert.Equal<CuotaSimuladaDto>(a.Cuotas, b.Cuotas);
        }
        else
        {
            var aQr = Assert.IsType<PagarQrConCupoResultDto>(esperado); var b = Assert.IsType<PagarQrConCupoResultDto>(actual);
            Assert.Equal(aQr with { Cuotas = b.Cuotas }, b); Assert.Equal<CuotaSimuladaDto>(aQr.Cuotas, b.Cuotas);
        }
    }

    private static async Task AssertOrigenEfectosAsync(XpayDbContext db, Fixture f, bool qr, int cantidad)
    {
        Assert.Equal(cantidad, await db.CarteraUtilizaciones.CountAsync(u => u.IdUsuario == f.Usuario));
        Assert.Equal(qr ? cantidad : 0, await db.VentasQr.CountAsync(v => v.IdWalletUsuario == f.Wallet));
        Assert.Equal(cantidad, await db.LedgerTransacciones.CountAsync(t => t.CreadoPor == f.Usuario));
        Assert.Equal(cantidad, await db.WalletIdempotencias.CountAsync(i => i.IdUsuario == f.Usuario));
        Assert.Equal(Capital * cantidad, await db.CarteraCuposOrdinarios.Where(c => c.IdCupo == f.Cupo).Select(c => c.CupoUsado).SingleAsync());
        Assert.Equal(qr ? 0m : Capital * cantidad, await db.WalletSaldos.Where(s => s.IdWallet == f.Wallet).Select(s => s.SaldoDisponible).SingleAsync());
    }

    private static CarteraOrdinariaService Servicio(XpayDbContext db) => new(db,
        new PagoQrService(db, NullLogger<PagoQrService>.Instance), NullLogger<CarteraOrdinariaService>.Instance);
    private sealed record Foto(int Pagos, decimal Saldo, decimal TotalPagado, decimal Debitos, decimal Creditos);

    private sealed class Fixture(string connection) : IAsyncDisposable
    {
        private readonly List<long> personas = new(), usuarios = new();
        internal long Usuario { get; private set; }
        internal long Wallet { get; private set; }
        internal long Cupo { get; private set; }
        internal long Utilizacion { get; private set; }
        private long Comercio, Tienda, Qr;
        internal XpayDbContext Abrir(params IInterceptor[] interceptors) => new(new DbContextOptionsBuilder<XpayDbContext>()
            .UseSqlServer(connection).AddInterceptors(interceptors).Options);

        internal async Task CrearCuentaAsync()
        {
            await using var db = Abrir(); var ahora = DateTime.UtcNow;
            var unidad = await db.Database.SqlQueryRaw<long>(
                "SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0}", "XPAY_COL").SingleAsync();
            Persona persona = null!;
            for (var intento = 1; ; intento++)
            {
                var suffix = Guid.NewGuid().ToString("N")[..12];
                persona = new() { IdUnidadNegocio = unidad, TipoDocumento = "CC", NumeroDocumento = "CONT-C-" + suffix,
                    PrimerNombre = "CONTINUIDAD", PrimerApellido = "SINTETICA", Celular = "3000000000",
                    Pais = "Colombia", Estado = "ACTIVA", FechaCreacion = ahora };
                db.Personas.Add(persona); await db.SaveChangesAsync(); personas.Add(persona.IdPersona);
                var usuario = new Usuario { IdPersona = persona.IdPersona, NombreUsuario = "continuidad_cartera_" + suffix,
                    PasswordHash = BCrypt.Net.BCrypt.HashPassword(Clave), Estado = "ACTIVO", FechaCreacion = ahora };
                db.Usuarios.Add(usuario); await db.SaveChangesAsync(); usuarios.Add(usuario.IdUsuario);
                // Preserve historical fixed-ID migration seeds; use a new actor.
                if (!await db.CarteraCuposOrdinarios.AsNoTracking().AnyAsync(c => c.IdUsuario == usuario.IdUsuario))
                { Usuario = usuario.IdUsuario; break; }
                Assert.True(intento < 3, "No hay actor sintético aislable sin cupo histórico preexistente.");
            }
            var wallet = new Wallet { IdUnidadNegocio = unidad, IdPersona = persona.IdPersona, TipoWallet = "PERSONA",
                Estado = "ACTIVA", NombreWallet = "Continuidad cartera sintética", FechaCreacion = ahora };
            db.Wallets.Add(wallet); await db.SaveChangesAsync(); Wallet = wallet.IdWallet;
            db.WalletSaldos.Add(new() { IdWallet = Wallet, FechaActualizacion = ahora });
            var cupo = new CarteraCupoOrdinario { IdUsuario = Usuario, IdWallet = Wallet, CupoAprobado = 700_000m,
                CupoUsado = 0m, Estado = "ACTIVO", FechaAprobacion = ahora, CreatedAt = ahora };
            db.CarteraCuposOrdinarios.Add(cupo); await db.SaveChangesAsync(); Cupo = cupo.IdCupo;
            await new PinTransaccionalService(db).CrearAsync(Usuario,
                new CrearPinRequest { ClaveActual = Clave, Pin = PinCorrecto, ConfirmacionPin = PinCorrecto });
        }

        internal async Task CrearPrestamoAsync(int plazoMeses = 1)
        {
            await CrearCuentaAsync(); await using var db = Abrir();
            var r = await Servicio(db).ConfirmarAvanceWalletAsync(new("AVANCE_WALLET", Capital, plazoMeses, "MENSUAL", PinCorrecto), Usuario, Guid.NewGuid());
            Assert.False(r.Replayed); Utilizacion = r.Data.IdUtilizacion;
        }

        internal async Task<string> CrearQrAsync()
        {
            await using var db = Abrir(); var ahora = DateTime.UtcNow;
            var unidad = await db.Wallets.Where(w => w.IdWallet == Wallet).Select(w => w.IdUnidadNegocio).SingleAsync();
            var comercio = new Comercio { IdUnidadNegocio = unidad, NombreComercial = "Comercio sintético de continuidad",
                Estado = "ACTIVO", FechaCreacion = ahora };
            db.Comercios.Add(comercio); await db.SaveChangesAsync(); Comercio = comercio.IdComercio;
            var tienda = new ComercioTienda { IdComercio = Comercio, NombreTienda = "Tienda sintética", Estado = "ACTIVO", FechaCreacion = ahora };
            db.ComercioTiendas.Add(tienda); await db.SaveChangesAsync(); Tienda = tienda.IdTienda;
            var qr = new QrComercio { IdComercio = Comercio, IdTienda = Tienda, CodigoQr = "CONT-QR-" + Guid.NewGuid().ToString("N"),
                Estado = "ACTIVO", FechaCreacion = ahora };
            db.QrComercios.Add(qr); await db.SaveChangesAsync(); Qr = qr.IdQr;
            return qr.CodigoQr;
        }

        internal async Task<Foto> FotoAsync()
        {
            await using var db = Abrir();
            var pagos = await db.CarteraPagos.AsNoTracking().Where(p => p.IdUtilizacion == Utilizacion).ToListAsync();
            var ids = pagos.Select(p => p.IdTransaccionLedger).ToArray();
            var mov = await db.LedgerMovimientos.AsNoTracking().Where(m => ids.Contains(m.IdTransaccionLedger)).ToListAsync();
            var saldo = await db.WalletSaldos.AsNoTracking().Where(s => s.IdWallet == Wallet).Select(s => s.SaldoDisponible).SingleAsync();
            return new(pagos.Count, saldo, pagos.Sum(p => p.ValorPago), mov.Where(m => m.Naturaleza == "D").Sum(m => m.Valor),
                mov.Where(m => m.Naturaleza == "C").Sum(m => m.Valor));
        }

        public async ValueTask DisposeAsync()
        {
            await using var db = Abrir();
            if (Cupo > 0)
            {
                var usos = await db.CarteraUtilizaciones.Where(u => u.IdCupo == Cupo).Select(u => u.IdUtilizacion).ToArrayAsync();
                var pagos = await db.CarteraPagos.Where(p => usos.Contains(p.IdUtilizacion)).Select(p => p.IdPago).ToArrayAsync();
                await db.CarteraPagosDetalle.Where(d => pagos.Contains(d.IdPago)).ExecuteDeleteAsync();
                await db.CarteraPagos.Where(p => usos.Contains(p.IdUtilizacion)).ExecuteDeleteAsync();
            }
            if (Wallet > 0) await db.WalletMovimientos.Where(m => m.IdWallet == Wallet).ExecuteDeleteAsync();
            if (Usuario > 0)
            {
                await db.WalletIdempotencias.Where(i => i.IdUsuario == Usuario).ExecuteDeleteAsync();
            }
            if (Cupo > 0)
            {
                var usos = await db.CarteraUtilizaciones.Where(u => u.IdCupo == Cupo).Select(u => u.IdUtilizacion).ToArrayAsync();
                await db.CarteraCuotas.Where(c => usos.Contains(c.IdUtilizacion)).ExecuteDeleteAsync();
                await db.CarteraUtilizaciones.Where(u => u.IdCupo == Cupo).ExecuteDeleteAsync();
                await db.CarteraCuposOrdinarios.Where(c => c.IdCupo == Cupo).ExecuteDeleteAsync();
            }
            if (Wallet > 0) await db.VentasQr.Where(v => v.IdWalletUsuario == Wallet).ExecuteDeleteAsync();
            if (Usuario > 0)
            {
                var ids = await db.LedgerTransacciones.Where(t => t.CreadoPor == Usuario).Select(t => t.IdTransaccionLedger).ToArrayAsync();
                await db.LedgerMovimientos.Where(m => ids.Contains(m.IdTransaccionLedger)).ExecuteDeleteAsync();
                await db.LedgerTransacciones.Where(t => ids.Contains(t.IdTransaccionLedger)).ExecuteDeleteAsync();
            }
            if (Qr > 0) await db.QrComercios.Where(q => q.IdQr == Qr).ExecuteDeleteAsync();
            if (Tienda > 0) await db.ComercioTiendas.Where(t => t.IdTienda == Tienda).ExecuteDeleteAsync();
            if (Comercio > 0) await db.Comercios.Where(c => c.IdComercio == Comercio).ExecuteDeleteAsync();
            if (Wallet > 0)
            {
                await db.WalletSaldos.Where(s => s.IdWallet == Wallet).ExecuteDeleteAsync();
                await db.Wallets.Where(w => w.IdWallet == Wallet).ExecuteDeleteAsync();
            }
            foreach (var id in usuarios)
            {
                await db.Auditorias.Where(a => a.IdUsuario == id).ExecuteDeleteAsync();
                await db.PinesTransaccionales.Where(p => p.IdUsuario == id).ExecuteDeleteAsync();
                await db.Usuarios.Where(u => u.IdUsuario == id).ExecuteDeleteAsync();
            }
            foreach (var id in personas) await db.Personas.Where(p => p.IdPersona == id).ExecuteDeleteAsync();
        }
    }
}
