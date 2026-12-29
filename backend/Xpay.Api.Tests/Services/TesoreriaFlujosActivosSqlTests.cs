using System.Collections.Concurrent;
using System.Diagnostics;
using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;
using Xunit.Abstractions;

namespace Xpay.Api.Tests.Services;

// These tests run the actual services through DI, the global financial switch,
// and all four Treasury interceptors. The unguarded context seeds exclusively synthetic data in
// the dedicated disposable Treasury SQL database. No HTTP client is registered.
[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class TesoreriaFlujosActivosSqlTests(ITestOutputHelper output)
{
    [TesoreriaSqlFact]
    public async Task Reinicio_con_flag_cerrada_carga_latch_persistida_en_primer_SaveChanges_sin_lecturas_previas()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using (var active = await Fixture.CrearAsync(cs))
        {
            await using var scope = active.Scope();
            await scope.ServiceProvider.GetRequiredService<XpayDbContext>().Database.OpenConnectionAsync();
            Assert.True(active.Latch.Active);
        }
        await using var restarted = await Fixture.CrearAsync(cs, cobertura: false);
        Assert.False(restarted.Latch.Active, "Simula un proceso nuevo; el singleton no conserva memoria del anterior.");
        long before;
        await using (var seed = restarted.AbrirSemilla())
        {
            await seed.Database.OpenConnectionAsync();
            before = await TesoreriaCoberturaService.LeerVersionAsync(seed.Database.GetDbConnection(), null, default);
        }
        // This helper's first database operation is SaveChanges: no SELECT,
        // OpenConnection or explicit transaction is run on its new DI context.
        var pending = await restarted.CrearPendienteAjenoAsync();
        Assert.True(restarted.Latch.Active);
        await restarted.ExigirPendienteIntactoAsync(pending);
        await using var read = restarted.AbrirSemilla(); await read.Database.OpenConnectionAsync();
        Assert.Equal(before + 1, await TesoreriaCoberturaService.LeerVersionAsync(read.Database.GetDbConnection(), null, default));
    }

    [TesoreriaSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recarga_autenticada_con_inbox_ajeno_incompleto_aplica_una_vez_sin_consultar_saldo_bancario(bool bancoLento)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var recipient = await f.CrearUsuarioAsync(0m);
        var unknown = await f.CrearPendienteAjenoAsync();
        f.Bank.FallarOLentitud(bancoLento);
        var payment = f.Payments.Ingreso(recipient.Referencia, 123m);

        var first = await f.RecargarAsync(payment);
        var replay = await f.RecargarAsync(payment);

        Assert.Equal("APLICADA", first.Estado);
        Assert.Equal(first.IdRecarga, replay.IdRecarga);
        Assert.Equal(recipient.Wallet, first.IdWallet);
        await using var read = f.AbrirSemilla();
        Assert.Equal(123m, await f.SaldoAsync(recipient));
        Assert.Single(await read.WalletRecargasBreb.Where(x => x.PassportPaymentId == payment).ToListAsync());
        Assert.Single(await read.WalletMovimientos.Where(x => x.IdWallet == recipient.Wallet).ToListAsync());
        await f.ExigirPendienteIntactoAsync(unknown);
        Assert.Equal(0, f.Bank.Reads);
        Assert.True(f.Latch.Active, "La conexión de DI debe activar el control persistente de SQL.");
    }

    [TesoreriaSqlTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Transferencia_real_con_banco_caido_o_lento_y_evidencia_ajena_no_duplica_saldos(bool bancoLento)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var from = await f.CrearUsuarioAsync(300m);
        var to = await f.CrearUsuarioAsync(20m);
        var unknown = await f.CrearPendienteAjenoAsync();
        f.Bank.FallarOLentitud(bancoLento);
        var operation = Guid.NewGuid();

        var first = await f.TransferirAsync(from, to, operation, 75m);
        var replay = await f.TransferirAsync(from, to, operation, 75m);

        Assert.False(first.Replayed);
        Assert.True(replay.Replayed);
        Assert.Equal(first.Data.IdTransaccion, replay.Data.IdTransaccion);
        Assert.Equal(225m, await f.SaldoAsync(from));
        Assert.Equal(95m, await f.SaldoAsync(to));
        await using var read = f.AbrirSemilla();
        Assert.Equal(2, await read.WalletMovimientos.CountAsync(x => x.IdTransaccionLedger == first.Data.IdTransaccion));
        Assert.Single(await read.LedgerTransacciones.Where(x => x.IdTransaccionLedger == first.Data.IdTransaccion).ToListAsync());
        Assert.Equal(0, f.Bank.Reads);
        await f.ExigirPendienteIntactoAsync(unknown);
    }

    [TesoreriaSqlFact]
    public async Task Compra_QR_real_conserva_obligacion_en_contingencia_y_replay_no_cobra_dos_veces()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var buyer = await f.CrearUsuarioAsync(300m);
        var qr = await f.CrearComercioQrAsync();
        var unknown = await f.CrearPendienteAjenoAsync();
        f.Bank.FallarOLentitud(false);
        var operation = Guid.NewGuid();
        async Task<IdempotentOperationResult<PagoQrResultadoDto>> Pay()
        {
            await using var scope = f.Scope();
            return await scope.ServiceProvider.GetRequiredService<PagoQrService>().PagarQrAsync(
                buyer.Wallet, buyer.Usuario, operation, new() { CodigoQr = qr, Valor = 80m, Descripcion = "Compra sintética" });
        }

        var first = await Pay();
        var replay = await Pay();
        Assert.True(replay.Replayed);
        Assert.Equal(first.Data.IdVentaQr, replay.Data.IdVentaQr);
        Assert.Equal(220m, await f.SaldoAsync(buyer));
        await using var read = f.AbrirSemilla();
        var sale = await read.VentasQr.SingleAsync(x => x.IdVentaQr == first.Data.IdVentaQr);
        Assert.Equal("CONTINGENCIA", sale.Estado);
        Assert.Equal(80m, sale.ValorNetoComercio);
        Assert.Null(sale.IdTransaccionLiquidacion);
        Assert.Single(await read.WalletMovimientos.Where(x => x.IdWallet == buyer.Wallet).ToListAsync());
        Assert.Equal(0, f.Bank.Reads);
        await f.ExigirPendienteIntactoAsync(unknown);
    }

    [TesoreriaSqlFact]
    public async Task Retiro_real_reserva_envia_y_liquida_una_vez_con_control_activo()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var sender = await f.CrearUsuarioAsync(300m);
        await f.CrearLlaveAsync(sender);
        var unknown = await f.CrearPendienteAjenoAsync();
        f.Bank.FallarOLentitud(false);
        var operation = Guid.NewGuid();
        long withdrawal;
        await using (var scope = f.Scope())
        {
            var result = await scope.ServiceProvider.GetRequiredService<BrebPaymentService>()
                .SolicitarRetiroRealAsync(sender.Persona, sender.Usuario, 80m, operation);
            withdrawal = result.Data.IdBrebRetiro;
        }
        await using (var scope = f.Scope())
        {
            var service = scope.ServiceProvider.GetRequiredService<BrebPaymentService>();
            var db = scope.ServiceProvider.GetRequiredService<XpayDbContext>();
            f.Payments.BeforeCreate = () => Assert.Null(db.Database.CurrentTransaction);
            var sent = await service.EnviarPaymentAsync(withdrawal);
            Assert.Equal("LIQUIDADO", sent.Estado);
            var replay = await service.SolicitarRetiroRealAsync(sender.Persona, sender.Usuario, 80m, operation);
            Assert.True(replay.Replayed);
            Assert.Equal(withdrawal, replay.Data.IdBrebRetiro);
            await service.ConsultarEstadoAsync(withdrawal);
        }
        await using var read = f.AbrirSemilla();
        var balance = await read.WalletSaldos.SingleAsync(x => x.IdWallet == sender.Wallet);
        Assert.Equal(220m, balance.SaldoDisponible);
        Assert.Equal(0m, balance.SaldoRetenido);
        Assert.Equal(1, await read.WalletMovimientos.CountAsync(x => x.IdWallet == sender.Wallet && x.TipoMovimiento == "RETIRO_BREB_REAL_LIQUIDADO"));
        Assert.Equal(1, f.Payments.Creates);
        Assert.Equal(0, f.Bank.Reads);
        await f.ExigirPendienteIntactoAsync(unknown);
    }

    [TesoreriaSqlFact]
    public async Task Fallo_al_confirmar_marca_de_envio_no_alcanza_el_proveedor_y_conserva_la_reserva()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var sender = await f.CrearUsuarioAsync(300m);
        await f.CrearLlaveAsync(sender);
        long withdrawal;
        await using (var scope = f.Scope())
            withdrawal = (await scope.ServiceProvider.GetRequiredService<BrebPaymentService>()
                .SolicitarRetiroRealAsync(sender.Persona, sender.Usuario, 80m, Guid.NewGuid())).Data.IdBrebRetiro;
        await using (var scope = f.Scope())
        {
            scope.ServiceProvider.GetRequiredService<FalloCommitSintetico>().Fallar = true;
            await Assert.ThrowsAsync<FalloCommitSinteticoException>(() => scope.ServiceProvider.GetRequiredService<BrebPaymentService>().EnviarPaymentAsync(withdrawal));
        }
        Assert.Equal(0, f.Payments.Creates);
        await using (var read = f.AbrirSemilla())
        {
            Assert.Equal("PENDIENTE_ENVIO_PASSPORT", await read.PassportBrebRetiros.Where(x => x.IdBrebRetiro == withdrawal).Select(x => x.Estado).SingleAsync());
            var balance = await read.WalletSaldos.SingleAsync(x => x.IdWallet == sender.Wallet);
            Assert.Equal(220m, balance.SaldoDisponible); Assert.Equal(80m, balance.SaldoRetenido);
        }
        await using (var scope = f.Scope())
            Assert.Equal("LIQUIDADO", (await scope.ServiceProvider.GetRequiredService<BrebPaymentService>().EnviarPaymentAsync(withdrawal)).Estado);
        Assert.Equal(1, f.Payments.Creates);
        Assert.Equal(0, f.Bank.Reads);
    }

    [TesoreriaSqlFact]
    public async Task Envio_empresa_con_respuesta_perdida_marca_incierto_y_reinicio_no_repite_POST()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var actor = await f.CrearUsuarioAsync(0m);
        var intent = await f.CrearOrdenEmpresaReservadaAsync(actor);
        f.Payments.PerderRespuesta = true;
        f.Bank.FallarOLentitud(false);
        await using (var scope = f.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<XpayDbContext>();
            f.Payments.BeforeCreate = () => Assert.Null(db.Database.CurrentTransaction);
            var sent = await scope.ServiceProvider.GetRequiredService<TesoreriaPagoBancarioService>().EnviarAsync(intent);
            Assert.Equal("ENVIADO_PASSPORT", sent.Estado);
            Assert.Equal("ENVIO_INCIERTO", sent.CodigoError);
            Assert.NotNull(sent.FechaEnvioPassport); Assert.Null(sent.PassportPaymentId);
        }
        await using (var restart = f.Scope())
            await restart.ServiceProvider.GetRequiredService<TesoreriaRecuperacionService>().ProcesarAsync(intent);
        await using (var replay = f.Scope())
        {
            var service = replay.ServiceProvider.GetRequiredService<TesoreriaPagoBancarioService>();
            Assert.Equal("ENVIADO_PASSPORT", (await service.ActualizarAsync(intent)).Estado);
            Assert.Equal("ENVIADO_PASSPORT", (await service.EnviarAsync(intent)).Estado);
        }
        await using var read = f.AbrirSemilla();
        var receipt = await read.TesoreriaIntentosPago.SingleAsync(x => x.IdIntento == intent);
        Assert.Equal("ENVIO_INCIERTO", receipt.CodigoError);
        Assert.Null(receipt.PassportPaymentId); Assert.NotNull(receipt.FechaEnvioPassport);
        Assert.Equal("ACTIVA", (await read.TesoreriaReservas.SingleAsync(x => x.IdIntento == intent)).Estado);
        Assert.False(await read.LedgerTransacciones.AnyAsync(x => x.CreadoPor == actor.Usuario));
        Assert.Equal(0m, await f.SaldoAsync(actor));
        Assert.Equal(1, f.Payments.Creates);
        Assert.Equal(0, f.Payments.Gets); // no provider GET is possible without its payment ID
        Assert.Equal(0, f.Bank.Reads);
    }

    [TesoreriaSqlFact]
    public async Task Recarga_manual_no_puede_consumir_presupuesto_no_gastado_pero_transferencia_interna_si_puede_continuar()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var from = await f.CrearUsuarioAsync(100m);
        var to = await f.CrearUsuarioAsync(0m);
        await f.AmpliarPresupuestoSinteticoAsync(500m);
        var (obligations, unspent) = await f.CorteEstrictoAsync();
        Assert.True(unspent >= 500m);
        f.Bank.Available = obligations + unspent;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => f.RecargarManualAsync(to, 10m));
        Assert.Contains("presupuesto", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0m, await f.SaldoAsync(to));
        await using (var read = f.AbrirSemilla())
        {
            Assert.False(await read.WalletMovimientos.AnyAsync(x => x.IdWallet == to.Wallet));
            Assert.False(await read.LedgerTransacciones.AnyAsync(x => x.CreadoPor == to.Usuario));
        }
        Assert.Equal(1, f.Bank.Reads);
        await f.TransferirAsync(from, to, Guid.NewGuid(), 20m);
        Assert.Equal(80m, await f.SaldoAsync(from));
        Assert.Equal(20m, await f.SaldoAsync(to));
        Assert.Equal(1, f.Bank.Reads);
    }

    [TesoreriaSqlFact]
    public async Task Recarga_manual_con_banco_no_disponible_revierte_sin_crear_saldo_o_ledger()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var recipient = await f.CrearUsuarioAsync(0m);
        f.Bank.FallarOLentitud(false);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.RecargarManualAsync(recipient, 10m));
        await using var read = f.AbrirSemilla();
        Assert.Equal(0m, await f.SaldoAsync(recipient));
        Assert.False(await read.WalletMovimientos.AnyAsync(x => x.IdWallet == recipient.Wallet));
        Assert.False(await read.LedgerTransacciones.AnyAsync(x => x.CreadoPor == recipient.Usuario));
        Assert.Equal(1, f.Bank.Reads);
    }

    [TesoreriaSqlFact]
    public async Task Banco_lento_de_recarga_manual_no_retiene_la_exclusion_de_una_transferencia_fondeada()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var from = await f.CrearUsuarioAsync(100m);
        var to = await f.CrearUsuarioAsync(0m);
        f.Bank.Available = 900_000_000m;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Bank.BeforeRead = async (call, ct) => { if (call != 1) return; entered.TrySetResult(); await release.Task.WaitAsync(ct); };
        var manual = f.RecargarManualAsync(to, 10m);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await f.TransferirAsync(from, to, Guid.NewGuid(), 20m).WaitAsync(TimeSpan.FromSeconds(4));
            Assert.False(manual.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await manual.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(80m, await f.SaldoAsync(from));
        Assert.Equal(30m, await f.SaldoAsync(to));
        Assert.Equal(2, f.Bank.Reads); // changed SQL cut requires a fresh bank read
    }

    [TesoreriaSqlFact]
    public async Task Desembolso_cartera_real_exige_cobertura_y_aplica_una_sola_vez()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var borrower = await f.CrearUsuarioAsync(0m);
        await f.CrearCupoYPinAsync(borrower);
        f.Bank.Available = 900_000_000m;
        var operation = Guid.NewGuid();
        async Task<IdempotentOperationResult<ConfirmacionUtilizacionDto>> Advance()
        {
            await using var scope = f.Scope();
            return await scope.ServiceProvider.GetRequiredService<CarteraOrdinariaService>().ConfirmarAvanceWalletAsync(
                new("AVANCE_WALLET", 100_000m, 1, "MENSUAL", Fixture.Pin), borrower.Usuario, operation);
        }
        var first = await Advance();
        var replay = await Advance();
        Assert.True(replay.Replayed);
        Assert.Equal(first.Data.IdUtilizacion, replay.Data.IdUtilizacion);
        Assert.Equal(100_000m, await f.SaldoAsync(borrower));
        await using var read = f.AbrirSemilla();
        Assert.Single(await read.CarteraUtilizaciones.Where(x => x.IdUsuario == borrower.Usuario).ToListAsync());
        Assert.Single(await read.WalletMovimientos.Where(x => x.IdWallet == borrower.Wallet).ToListAsync());
        Assert.Equal(100_000m, await read.CarteraCuposOrdinarios.Where(x => x.IdUsuario == borrower.Usuario).Select(x => x.CupoUsado).SingleAsync());
        Assert.True(f.Bank.Reads >= 1);
    }

    [TesoreriaSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Anticipo_nomina_real_con_PIN_y_convenio_solo_desembolsa_con_respaldo_y_una_vez(bool respaldado)
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var employee = await f.CrearUsuarioAsync(0m);
        await f.CrearNominaYPinAsync(employee);
        f.Bank.Available = respaldado ? 900_000_000m : 0m;
        var operation = Guid.NewGuid();
        async Task<IdempotentOperationResult<AnticipoResponse>> Advance()
        {
            await using var scope = f.Scope();
            var db = scope.ServiceProvider.GetRequiredService<XpayDbContext>();
            var pin = await PruebaPinTransaccional.AutenticarAsync(db, employee.Usuario, Fixture.Pin);
            Assert.Equal(ResultadoPin.Correcto, pin.Verificacion.Resultado);
            Assert.NotNull(pin.Prueba);
            return await scope.ServiceProvider.GetRequiredService<LibranzaAnticipoService>().SolicitarAnticipoAsync(employee.Usuario,
                new() { ValorSolicitado = 100_000m, FechaSimulada = "2026-11-24", AutorizaDescuentoNomina = true,
                    VersionAutorizacionDescuento = AutorizacionDescuentoNomina.Version }, operation, pin.Prueba!);
        }
        if (respaldado)
        {
            var first = await Advance(); var replay = await Advance();
            Assert.False(first.Replayed); Assert.True(replay.Replayed);
            Assert.Equal(first.Data.IdAnticipo, replay.Data.IdAnticipo);
        }
        else await Assert.ThrowsAsync<InvalidOperationException>(Advance);
        await using var read = f.AbrirSemilla();
        Assert.Equal(respaldado ? 100_000m : 0m, await f.SaldoAsync(employee));
        Assert.Equal(respaldado ? 1 : 0, await read.LibranzaAnticipos.CountAsync(x => x.IdUsuario == employee.Usuario));
        Assert.Equal(respaldado ? 1 : 0, await read.WalletMovimientos.CountAsync(x => x.IdWallet == employee.Wallet));
        Assert.Equal(respaldado ? 1 : 0, await read.Auditorias.CountAsync(x => x.IdUsuario == employee.Usuario && x.Accion == "ANTICIPO_AUTORIZACION_DESCUENTO"));
        Assert.True(f.Bank.Reads >= 1);
    }

    [TesoreriaSqlFact]
    public async Task Veinticuatro_clientes_reales_recargan_y_recuperan_sus_recibos_sin_perdidas_ni_duplicados()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var f = await Fixture.CrearAsync(cs);
        var recipient = await f.CrearUsuarioAsync(0m);
        var unknown = await f.CrearPendienteAjenoAsync();
        f.Bank.FallarOLentitud(true);
        const int clients = 24;
        var payments = Enumerable.Range(0, clients).Select(_ => f.Payments.Ingreso(recipient.Referencia, 11m)).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var elapsed = new ConcurrentBag<double>();
        var tasks = payments.Select(async payment =>
        {
            await start.Task;
            var watch = Stopwatch.StartNew();
            try
            {
                var first = await f.RecargarAsync(payment);
                var replay = await f.RecargarAsync(payment);
                Assert.Equal("APLICADA", first.Estado);
                Assert.Equal(first.IdRecarga, replay.IdRecarga);
            }
            finally { elapsed.Add(watch.Elapsed.TotalMilliseconds); }
        }).ToArray();
        var total = Stopwatch.StartNew();
        start.SetResult();
        try { await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(90)); }
        finally
        {
            output.WriteLine("Clientes={0}; completados={1}; total_ms={2:F0}; max_cliente_ms={3:F0}; consultas_banco={4}",
                clients, elapsed.Count, total.Elapsed.TotalMilliseconds, elapsed.DefaultIfEmpty().Max(), f.Bank.Reads);
        }
        Assert.Equal(clients * 11m, await f.SaldoAsync(recipient));
        await using var read = f.AbrirSemilla();
        Assert.Equal(clients, await read.WalletRecargasBreb.CountAsync(x => payments.Contains(x.PassportPaymentId)));
        Assert.Equal(clients, await read.WalletMovimientos.CountAsync(x => x.IdWallet == recipient.Wallet));
        Assert.Equal(0, f.Bank.Reads);
        await f.ExigirPendienteIntactoAsync(unknown);
    }

    private sealed record User(long Usuario, long Persona, long Wallet, string Nombre, string Referencia);

    private sealed class Fixture : IAsyncDisposable
    {
        internal const string Account = "10000000-0000-4000-8000-000000000071";
        internal const string Customer = "20000000-0000-4000-8000-000000000071";
        internal const string Pin = "248601";
        private readonly string connection;
        private readonly ServiceProvider provider;
        private readonly List<long> pending = [];
        private long unit, account;
        internal BankFake Bank { get; } = new();
        internal PaymentFake Payments { get; } = new();
        internal TesoreriaEnforcementLatch Latch { get; } = new();

        private Fixture(string cs, bool cobertura)
        {
            connection = cs;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                [TesoreriaCoberturaService.ClaveCobertura] = cobertura ? "true" : "false", [TesoreriaCoberturaService.ClavePagos] = "true",
                [ControlOperacionesFinancieras.ClaveInterruptor] = "true", [ControlOperacionesFinancieras.ClaveUvbValor] = "11000",
                [ControlOperacionesFinancieras.ClaveUvbAnio] = ColombiaTime.DesdeUtc(DateTime.UtcNow).Year.ToString(),
                [ControlOperacionesFinancieras.ClaveTopeDiario] = "500000",
                [PassportOptions.EnvBaseUrl] = "https://api.paas.sandbox.co.passportfintech.com/",
                [PassportOptions.EnvOperationalAccountId] = Account, [PassportOptions.EnvOperationalCustomerId] = Customer,
                [PassportOptions.EnvCollectionKeyId] = "30000000-0000-4000-8000-000000000071"
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(config);
            services.AddSingleton<IPassportCustomerAccountClient>(Bank);
            services.AddSingleton<IPassportPaymentClient>(Payments);
            services.AddSingleton(Latch);
            services.AddSingleton<TimeProvider>(TimeProvider.System);
            services.AddSingleton<BloqueoFinancieroInterceptor>();
            services.AddScoped<TesoreriaTransaccionControl>();
            services.AddScoped<TesoreriaConexionInterceptor>();
            services.AddScoped<TesoreriaGuardarInterceptor>();
            services.AddScoped<TesoreriaTransaccionInterceptor>();
            services.AddScoped<TesoreriaComandoInterceptor>();
            services.AddScoped<FalloCommitSintetico>();
            services.AddDbContext<XpayDbContext>((sp, options) => options.UseSqlServer(connection).AddInterceptors(
                sp.GetRequiredService<BloqueoFinancieroInterceptor>(), sp.GetRequiredService<TesoreriaConexionInterceptor>(), sp.GetRequiredService<TesoreriaGuardarInterceptor>(),
                sp.GetRequiredService<TesoreriaTransaccionInterceptor>(), sp.GetRequiredService<TesoreriaComandoInterceptor>(),
                sp.GetRequiredService<FalloCommitSintetico>()));
            services.AddScoped<TesoreriaCuentaService>();
            services.AddScoped<TesoreriaAutorizacionService>();
            services.AddScoped<ITesoreriaPagoIntentoStore, TesoreriaPagoIntentoStore>();
            services.AddScoped<ITesoreriaContabilidadPago, TesoreriaContabilidadPago>();
            services.AddScoped<TesoreriaPagoBancarioService>();
            services.AddScoped<TesoreriaRecuperacionService>();
            services.AddScoped(sp => new TesoreriaExposicionService(sp.GetRequiredService<XpayDbContext>(), config,
                new BankSinTransaccion(sp.GetRequiredService<XpayDbContext>(), Bank), sp.GetRequiredService<TesoreriaCuentaService>(), Latch));
            services.AddScoped<DestinatarioWalletService>();
            services.AddScoped<WalletOperacionService>();
            services.AddScoped<PagoQrService>();
            services.AddScoped<CarteraOrdinariaService>();
            services.AddScoped<LibranzaAnticipoService>();
            services.AddSingleton(_ => new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production")));
            services.AddScoped<WalletRecargaBrebInboxService>();
            services.AddScoped<BrebPaymentService>();
            provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        }

        internal AsyncServiceScope Scope() => provider.CreateAsyncScope();
        internal XpayDbContext AbrirSemilla() => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(connection).Options);
        internal static async Task<Fixture> CrearAsync(string cs, bool cobertura = true)
        {
            var f = new Fixture(cs, cobertura);
            await using var db = f.AbrirSemilla();
            f.unit = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA'").SingleAsync();
            var ledger = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == f.unit && x.Codigo == "110103" && x.Estado == "ACTIVA");
            var source = await db.CuentasOperativas.SingleOrDefaultAsync(x => x.Proveedor == "PASSPORT" && x.Institucion == "COOPCENTRAL" && x.Moneda == "COP" && x.Ambiente == "SANDBOX");
            if (source is null)
            {
                source = new() { Proveedor = "PASSPORT", Institucion = "COOPCENTRAL", Moneda = "COP", Ambiente = "SANDBOX",
                    AccountIdFingerprint = Fingerprint.Compute(Account), ConfigKeyReference = PassportOptions.EnvOperationalAccountId,
                    IdCuentaLedger = ledger.IdCuenta, Estado = "ACTIVA", FechaCreacion = DateTime.UtcNow };
                db.CuentasOperativas.Add(source); await db.SaveChangesAsync();
            }
            Assert.Equal(Fingerprint.Compute(Account), source.AccountIdFingerprint);
            Assert.Equal(ledger.IdCuenta, source.IdCuentaLedger);
            Assert.Equal("ACTIVA", source.Estado);
            f.account = source.IdCuentaOperativa;
            return f;
        }

        internal async Task<User> CrearUsuarioAsync(decimal initial)
        {
            await using var db = AbrirSemilla();
            var now = DateTime.UtcNow; var suffix = Guid.NewGuid().ToString("N");
            var person = new Persona { IdUnidadNegocio = unit, TipoDocumento = "CC", NumeroDocumento = "FLOW-" + suffix[..12],
                PrimerNombre = "FLUJO", PrimerApellido = "SINTETICO", Pais = "Colombia", Estado = "ACTIVA", FechaCreacion = now };
            db.Personas.Add(person); await db.SaveChangesAsync();
            var user = new Usuario { IdPersona = person.IdPersona, NombreUsuario = "tes_flujo_" + suffix,
                PasswordHash = "synthetic-not-a-login", Estado = "ACTIVO", FechaCreacion = now };
            db.Usuarios.Add(user); await db.SaveChangesAsync();
            var wallet = new Wallet { IdUnidadNegocio = unit, IdPersona = person.IdPersona, TipoWallet = "PERSONA",
                NombreWallet = "Flujo sintético QA", Estado = "ACTIVA", FechaCreacion = now };
            db.Wallets.Add(wallet); await db.SaveChangesAsync();
            db.WalletSaldos.Add(new() { IdWallet = wallet.IdWallet, SaldoDisponible = initial, FechaActualizacion = now });
            var reference = "W" + LibranzaRecaudoReferencia.Generar();
            db.WalletRecargaBrebQrs.Add(new() { IdWallet = wallet.IdWallet, IdUsuario = user.IdUsuario, Referencia = reference,
                Estado = "ACTIVO", PassportAccountId = Account, PassportCustomerId = Customer,
                PassportKeyId = "30000000-0000-4000-8000-000000000071", PassportQrId = "synthetic-qr-" + suffix,
                QrCodeData = "000201010211" + suffix, FechaCreacion = now, FechaGeneracion = now });
            await db.SaveChangesAsync();
            return new(user.IdUsuario, person.IdPersona, wallet.IdWallet, user.NombreUsuario, reference);
        }

        internal async Task<long> CrearPendienteAjenoAsync()
        {
            await using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<XpayDbContext>();
            var now = DateTime.UtcNow;
            var row = new WalletRecargaBrebInbox { PassportPaymentId = Guid.NewGuid().ToString("D"), PassportAccountId = Account,
                Direccion = "INBOUND", Moneda = "COP", EstadoPassport = "SETTLED", Estado = "REQUIERE_REVISION",
                Fuente = "CONSULTA_PASSPORT", Motivo = "DATOS_INCOMPLETOS", FechaCreacion = now,
                FechaUltimaConsulta = now, FechaActualizacion = now };
            db.WalletRecargasBrebInbox.Add(row); await db.SaveChangesAsync(); pending.Add(row.IdInbox);
            return row.IdInbox;
        }

        internal async Task ExigirPendienteIntactoAsync(long id)
        {
            await using var db = AbrirSemilla();
            var row = await db.WalletRecargasBrebInbox.SingleAsync(x => x.IdInbox == id);
            Assert.Equal("REQUIERE_REVISION", row.Estado); Assert.Equal("DATOS_INCOMPLETOS", row.Motivo);
            Assert.Null(row.IdRecarga); Assert.Null(row.IdWallet); Assert.Null(row.Valor);
        }

        internal async Task<decimal> SaldoAsync(User user)
        { await using var db = AbrirSemilla(); return await db.WalletSaldos.Where(x => x.IdWallet == user.Wallet).Select(x => x.SaldoDisponible).SingleAsync(); }
        internal async Task<ResultadoRecargaBrebInbox> RecargarAsync(string payment)
        { await using var scope = Scope(); return await scope.ServiceProvider.GetRequiredService<WalletRecargaBrebInboxService>().ConciliarPagoAutenticadoAsync(payment); }
        internal async Task<IdempotentOperationResult<TransferenciaResultadoDto>> TransferirAsync(User from, User to, Guid operation, decimal amount)
        { await using var scope = Scope(); return await scope.ServiceProvider.GetRequiredService<WalletOperacionService>().TransferirWalletAsync(from.Wallet, from.Usuario, operation,
            new() { IdWalletDestino = to.Wallet, UsuarioDestinoEsperado = to.Nombre, Valor = amount, Descripcion = "Transferencia sintética QA" }); }
        internal async Task<long> RecargarManualAsync(User to, decimal amount)
        { await using var scope = Scope(); return await scope.ServiceProvider.GetRequiredService<WalletOperacionService>().RecargarWalletManualAsync(to.Wallet,
            new() { Valor = amount, CreadoPor = to.Usuario, Observacion = "Recarga manual sintética QA" }); }

        internal async Task<string> CrearComercioQrAsync()
        {
            await using var db = AbrirSemilla(); var now = DateTime.UtcNow;
            var merchant = new Comercio { IdUnidadNegocio = unit, NombreComercial = "Comercio sintético " + Guid.NewGuid().ToString("N"), Estado = "ACTIVO", FechaCreacion = now };
            db.Comercios.Add(merchant); await db.SaveChangesAsync();
            var store = new ComercioTienda { IdComercio = merchant.IdComercio, NombreTienda = "Sede sintética QA", Estado = "ACTIVO", FechaCreacion = now };
            db.ComercioTiendas.Add(store); await db.SaveChangesAsync();
            var code = "tes-flow-" + Guid.NewGuid().ToString("N");
            db.QrComercios.Add(new() { IdComercio = merchant.IdComercio, IdTienda = store.IdTienda, CodigoQr = code, Estado = "ACTIVO", FechaCreacion = now });
            await db.SaveChangesAsync(); return code;
        }

        internal async Task CrearLlaveAsync(User sender)
        {
            await using var db = AbrirSemilla(); var now = DateTime.UtcNow;
            db.PassportBrebLlaves.Add(new() { TipoSujeto = "USUARIO", IdUsuario = sender.Usuario, IdWallet = sender.Wallet,
                KeyType = "BCODE", KeyValueHash = "synthetic-" + Guid.NewGuid().ToString("N"), KeyValueMasked = "****0000", OwnerNameMasked = "S*** Q***",
                Estado = "VALIDADA", EsActiva = true, PassportResolutionId = Guid.NewGuid().ToString("D"),
                PassportResolutionExpiresAtUtc = now.AddHours(1), FechaRegistro = now });
            await db.SaveChangesAsync();
        }

        internal async Task CrearCupoYPinAsync(User borrower)
        {
            await using var db = AbrirSemilla(); var now = DateTime.UtcNow;
            Assert.False(await db.CarteraCuposOrdinarios.AnyAsync(x => x.IdUsuario == borrower.Usuario));
            db.CarteraCuposOrdinarios.Add(new() { IdUsuario = borrower.Usuario, IdWallet = borrower.Wallet, CupoAprobado = 700_000m,
                CupoUsado = 0m, Estado = "ACTIVO", FechaAprobacion = now, CreatedAt = now });
            db.PinesTransaccionales.Add(new() { IdUsuario = borrower.Usuario, PinHash = BCrypt.Net.BCrypt.HashPassword(Pin), LongitudPin = 6,
                FechaCreacion = now, Estado = EstadosPin.Activo });
            await db.SaveChangesAsync();
        }

        internal async Task CrearNominaYPinAsync(User employee)
        {
            await using var db = AbrirSemilla(); var now = DateTime.UtcNow;
            db.PinesTransaccionales.Add(new() { IdUsuario = employee.Usuario, PinHash = BCrypt.Net.BCrypt.HashPassword(Pin), LongitudPin = 6,
                FechaCreacion = now, Estado = EstadosPin.Activo });
            var agreement = new LibranzaEmpresaConvenio { NombreEmpresa = "Convenio sintético de flujos QA",
                Nit = "FLOW-" + Guid.NewGuid().ToString("N")[..12], Estado = "ACTIVO", PeriodicidadPago = "MENSUAL",
                PorcentajeMaximoCupo = 30m, PermiteAnticipodiaPago = true, FechaInicio = now, CreatedAt = now };
            db.LibranzaEmpresasConvenio.Add(agreement); await db.SaveChangesAsync();
            db.LibranzaParametrosEmpresas.Add(new() { IdConvenio = agreement.IdConvenio, PorcentajeMaximoCupo = 30m,
                MomentoCobroComision = "VENCIDO", MontoMinimoAnticipo = 100_000m, IvaPorcentaje = 19m, Estado = "ACTIVO", CreatedAt = now });
            db.LibranzaRangosCobro.Add(new() { IdConvenio = agreement.IdConvenio, ValorDesde = 1m, ValorHasta = 1_000_000m,
                TipoCobro = "FIJO", ValorCobro = 5_000m, AplicaIva = true, Estado = "ACTIVO", CreatedAt = now });
            var document = await db.Personas.Where(x => x.IdPersona == employee.Persona).Select(x => x.NumeroDocumento).SingleAsync();
            var payrollEmployee = new LibranzaEmpleado { IdConvenio = agreement.IdConvenio, TipoDocumento = "CC", NumeroDocumento = document!,
                Nombres = "Empleado sintético QA", SalarioMensual = 1_000_000m, PeriodicidadPago = "MENSUAL", Estado = "ACTIVO",
                CupoPreliminar = 300_000m, OrigenCarga = "MANUAL", CreatedAt = now };
            db.LibranzaEmpleados.Add(payrollEmployee); await db.SaveChangesAsync();
            db.LibranzaEmpleadoCortesPago.Add(new() { IdEmpleado = payrollEmployee.IdEmpleado, NumeroCorte = 1, DiaPago = 30,
                ValorPagoProgramado = 1_000_000m, Estado = "ACTIVO", CreatedAt = now });
            db.LibranzaEmpleadoUsuarios.Add(new() { IdEmpleado = payrollEmployee.IdEmpleado, IdUsuario = employee.Usuario, IdWallet = employee.Wallet,
                Estado = "ACTIVO", CreatedAt = now });
            await db.SaveChangesAsync();
        }

        internal async Task AmpliarPresupuestoSinteticoAsync(decimal amount)
        {
            await using var db = AbrirSemilla(); var now = DateTime.UtcNow;
            var budget = await db.TesoreriaPresupuestos.SingleOrDefaultAsync(x => x.IdCuentaOperativa == account);
            if (budget is null) { budget = new() { IdCuentaOperativa = account, FechaCreacion = now, FechaActualizacion = now }; db.TesoreriaPresupuestos.Add(budget); await db.SaveChangesAsync(); }
            budget.TopeSolicitado += amount; budget.FondosAsignados += amount; budget.Version++; budget.FechaActualizacion = now;
            await db.SaveChangesAsync();
        }

        internal async Task<Guid> CrearOrdenEmpresaReservadaAsync(User actor)
        {
            // This fixture starts at the durable reserved-command boundary.
            // The real sender/recovery/uncertainty paths below all use DI guards.
            await AmpliarPresupuestoSinteticoAsync(1000m);
            await using var db = AbrirSemilla(); var now = DateTime.UtcNow;
            var user = await db.Usuarios.SingleAsync(x => x.IdUsuario == actor.Usuario); user.EmailVerificado = true;
            var role = await db.Roles.SingleAsync(x => x.Codigo == "SUPERUSUARIO" && x.Estado == "ACTIVO");
            db.UsuarioRoles.Add(new() { IdUsuario = actor.Usuario, IdRol = role.IdRol, Estado = "ACTIVO", FechaAsignacion = now });
            var expense = Guid.NewGuid(); var prep = Guid.NewGuid(); var intent = Guid.NewGuid();
            var resolution = Guid.NewGuid().ToString("D"); var expiry = now.AddMinutes(4);
            db.TesoreriaGastos.Add(new() { IdGasto = expense, IdCuentaOperativa = account, IdUsuarioActor = actor.Usuario, RequestHash = new byte[32],
                Version = 1, Estado = "RESERVADO", Moneda = "COP", TotalBase = 100m, TotalImpuestos = 19m, TotalRetenciones = 4m,
                NetoProveedor = 115m, ReservaBruta = 119m, FechaCreacion = now, FechaActualizacion = now });
            db.TesoreriaGastoLineas.Add(new() { IdGasto = expense, Orden = 1, Concepto = "Gasto sintético de respuesta perdida", Base = 100m,
                Impuestos = 19m, Retenciones = 4m, Bruto = 119m, Neto = 115m });
            db.TesoreriaDestinos.Add(new() { IdPreparacion = prep, IdGasto = expense, VersionGasto = 1, IdUsuarioActor = actor.Usuario,
                VersionSeguridadActor = user.VersionSeguridad, NetoProveedor = 115m, Moneda = "COP", KeyType = "ALPHA", KeyValueHash = new string('A', 64),
                KeyValueMasked = "@s***", TitularNombreMasked = "S*** Q***", EntidadFinanciera = "SINTETICA", CuentaMasked = "***0000",
                PassportResolutionId = resolution, FechaCreacion = now, FechaExpiracion = expiry, FechaConsumo = now });
            db.TesoreriaIntentosPago.Add(new() { IdIntento = intent, IdOperacion = intent, IdGasto = expense, IdPreparacion = prep, IdCuentaOperativa = account,
                IdUsuarioActor = actor.Usuario, RequestHash = new byte[32], VersionGasto = 1, Estado = "PENDIENTE_ENVIO_PASSPORT", NetoProveedor = 115m,
                Moneda = "COP", PassportResolutionId = resolution, PassportResolutionExpiresAtUtc = expiry, AccountIdFingerprint = Fingerprint.Compute(Account),
                ConfigKeyReference = PassportOptions.EnvOperationalAccountId, Ambiente = "SANDBOX", FechaCreacion = now, FechaActualizacion = now });
            db.TesoreriaReservas.Add(new() { IdIntento = intent, IdCuentaOperativa = account, Bruto = 119m, Neto = 115m, Retenido = 4m,
                Estado = "ACTIVA", FechaCreacion = now });
            await db.SaveChangesAsync(); return intent;
        }

        internal async Task<(decimal Obligations, decimal Unspent)> CorteEstrictoAsync()
        {
            await using var db = AbrirSemilla(); await db.Database.OpenConnectionAsync();
            var obligations = await TesoreriaObligacionesConsulta.ObtenerAsync(db.Database.GetDbConnection(), null, "SANDBOX");
            await using var tx = await db.Database.BeginTransactionAsync();
            var unspent = await TesoreriaTransaccionControl.LeerPresupuestoNoConsumidoAsync(db.Database.GetDbConnection(), tx.GetDbTransaction(), default);
            await tx.RollbackAsync(); return (obligations, unspent);
        }

        public async ValueTask DisposeAsync()
        {
            // Resolve only our unassigned, deliberately incomplete fake evidence
            // after its invariance assertions. Financial receipts/ledger and the
            // persistent latch remain append-only until this QA DB is discarded.
            if (pending.Count > 0)
            {
                await using var scope = Scope(); var db = scope.ServiceProvider.GetRequiredService<XpayDbContext>();
                var own = await db.WalletRecargasBrebInbox.Where(x => pending.Contains(x.IdInbox)).ToListAsync();
                foreach (var row in own) { row.EstadoPassport = "REJECTED"; row.Motivo = "PAGO_RECHAZADO"; row.FechaActualizacion = DateTime.UtcNow; }
                await db.SaveChangesAsync();
            }
            await provider.DisposeAsync();
        }
    }

    private sealed class BankFake : IPassportCustomerAccountClient
    {
        private int reads;
        internal int Reads => reads;
        internal decimal Available = 900_000_000m;
        internal Func<int, CancellationToken, Task>? BeforeRead;
        internal void FallarOLentitud(bool slow) => BeforeRead = async (_, ct) => {
            if (slow) await Task.Delay(TimeSpan.FromSeconds(30), ct);
            throw new InvalidOperationException("Banco sintético no disponible.");
        };
        public async Task<PassportAccountResponse> RetrieveAccountAsync(string id, CancellationToken ct = default)
        {
            Assert.Equal(Fixture.Account, id); var call = Interlocked.Increment(ref reads);
            if (BeforeRead is not null) await BeforeRead(call, ct);
            return new() { Id = Fixture.Account, CustomerId = Fixture.Customer, Status = "ACTIVE",
                AvailableBalance = new() { Value = Available, Currency = "COP" }, PendingBalance = new() { Value = 0m, Currency = "COP" } };
        }
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    // The network boundary checks its own request context, rather than the
    // global mutex: an unrelated funded request may legitimately hold a lock.
    private sealed class BankSinTransaccion(XpayDbContext db, BankFake bank) : IPassportCustomerAccountClient
    {
        public Task<PassportAccountResponse> RetrieveAccountAsync(string id, CancellationToken ct = default)
        {
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Null(System.Transactions.Transaction.Current);
            return bank.RetrieveAccountAsync(id, ct);
        }
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest request, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class PaymentFake : IPassportPaymentClient
    {
        private readonly ConcurrentDictionary<string, PassportPaymentResponse> payments = new();
        private int creates;
        private int gets;
        internal int Creates => creates;
        internal int Gets => gets;
        internal Action? BeforeCreate;
        internal bool PerderRespuesta;
        internal string Ingreso(string reference, decimal amount)
        {
            var id = Guid.NewGuid().ToString("D");
            payments[id] = new() { Id = id, Status = "SETTLED", Direction = "INBOUND", AccountId = Fixture.Account,
                QrCodeReference = LibranzaRecaudoReferencia.PrefijoPassportQr + reference, SettledAt = DateTime.UtcNow.ToString("O"),
                Amount = new() { Value = amount, Currency = "COP" } }; return id;
        }
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string id, CancellationToken ct = default)
        {
            Interlocked.Increment(ref gets);
            return Task.FromResult(payments.TryGetValue(id, out var response) ? response : throw new InvalidOperationException("Pago sintético desconocido."));
        }
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken ct = default)
        {
            BeforeCreate?.Invoke();
            Interlocked.Increment(ref creates);
            var id = Guid.NewGuid().ToString("D");
            var response = new PassportPaymentResponse { Id = id, Status = "SETTLED", Direction = "OUTBOUND", AccountId = Fixture.Account,
                ResolutionId = request.ResolutionId, Amount = new() { Value = decimal.Parse(request.Amount.Value, CultureInfo.InvariantCulture), Currency = "COP" } };
            payments[id] = response;
            if (PerderRespuesta) throw new TimeoutException("Respuesta perdida sintética después de crear el pago.");
            return Task.FromResult(response);
        }
    }

    private sealed class FalloCommitSinteticoException : Exception { }
    private sealed class FalloCommitSintetico : DbTransactionInterceptor
    {
        public FalloCommitSintetico() { }
        internal bool Fallar;
        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken ct = default)
            => Fallar ? throw new FalloCommitSinteticoException() : ValueTask.FromResult(result);
    }
}
