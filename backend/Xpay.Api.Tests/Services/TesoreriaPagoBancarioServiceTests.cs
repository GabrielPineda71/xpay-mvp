using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// No network or database: exercise the real orchestration against a committed
// intent store with an atomic send claim and a provider with observable calls.
public sealed class TesoreriaPagoBancarioServiceTests
{
    private const string Account = "080d1f7e-a2e7-4859-b9b4-53f16ea84221";
    private const string BaseUrl = "https://api.paas.sandbox.co.passportfintech.com";
    private static readonly DateTime Now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);

    internal static TesoreriaIntentoPago Intento(DateTime? now = null) => new()
    {
        IdIntento = Guid.NewGuid(), IdOperacion = Guid.NewGuid(), IdGasto = Guid.NewGuid(), IdPreparacion = Guid.NewGuid(),
        IdCuentaOperativa = 7, IdUsuarioActor = 9, VersionGasto = 1, NetoProveedor = 121.25m,
        Moneda = "COP", Estado = "PENDIENTE_ENVIO_PASSPORT", PassportResolutionId = "resolution-inmutable",
        PassportResolutionExpiresAtUtc = (now ?? DateTime.UtcNow).AddMinutes(4),
        AccountIdFingerprint = Fingerprint.Compute(Account), ConfigKeyReference = PassportOptions.EnvOperationalAccountId,
        Ambiente = "SANDBOX", FechaCreacion = now ?? DateTime.UtcNow
    };

    private static PassportPaymentResponse Respuesta(TesoreriaIntentoPago intento, string? status = "PROCESSING") => new()
    {
        Id = "357387b8-b58c-4f72-9a2c-d022ed6e91af", Status = status, AccountId = Account, Direction = "OUTBOUND",
        ResolutionId = intento.PassportResolutionId, Amount = new() { Value = intento.NetoProveedor, Currency = "COP" }
    };

    private static IConfigurationRoot Config(string? payments = "true", string? account = Account, string? financial = "true") =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TesoreriaPagoBancarioService.ClavePagos] = payments,
            [TesoreriaPagoBancarioService.ClaveCobertura] = "true",
            [ControlOperacionesFinancieras.ClaveInterruptor] = financial,
            [PassportOptions.EnvOperationalAccountId] = account, [PassportOptions.EnvBaseUrl] = BaseUrl
        }).Build();

    private static TesoreriaPagoBancarioService Service(Store store, Provider provider, Accounting accounting, IConfiguration? config = null)
    {
        var cfg = config ?? Config();
        return new(store, provider, cfg, new(cfg, AmbienteXpayTests.Ambiente("Production")), accounting,
            NullLogger<TesoreriaPagoBancarioService>.Instance);
    }

    [Fact]
    public void Builder_reconstruye_origen_configurado_y_snapshot_inmutable_sin_wallet()
    {
        var intento = Intento(Now);
        var request = TesoreriaPaymentRequestBuilder.Build(intento, Account, BaseUrl, Now);
        Assert.Equal(Account, request.AccountId);
        Assert.Equal("resolution-inmutable", request.ResolutionId);
        Assert.Equal("121.25", request.Amount.Value);
        Assert.Equal("COP", request.Amount.Currency);
    }

    [Fact]
    public void Builder_rechaza_cambio_de_origen_o_ambiente()
    {
        var intento = Intento(Now);
        Assert.Throws<PassportConfigurationException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Guid.NewGuid().ToString(), BaseUrl, Now));
        Assert.Throws<PassportConfigurationException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Account, "https://api.example.invalid", Now));
        intento.ConfigKeyReference = "OTRA_CUENTA";
        Assert.Throws<PassportConfigurationException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Account, BaseUrl, Now));
    }

    [Fact]
    public void Builder_rechaza_destino_vencido_y_valores_no_enviables()
    {
        var intento = Intento(Now); intento.PassportResolutionExpiresAtUtc = Now;
        Assert.Throws<BrebPaymentRequestBuilder.ResolutionExpiradaException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Account, BaseUrl, Now));
        intento.PassportResolutionExpiresAtUtc = Now.AddMinutes(1); intento.NetoProveedor = 0;
        Assert.Throws<InvalidOperationException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Account, BaseUrl, Now));
        intento.NetoProveedor = 1.001m;
        Assert.Throws<InvalidOperationException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Account, BaseUrl, Now));
        intento.NetoProveedor = 1; intento.Moneda = "USD";
        Assert.Throws<InvalidOperationException>(() => TesoreriaPaymentRequestBuilder.Build(intento, Account, BaseUrl, Now));
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("TRUE")] [InlineData("true ")]
    public async Task Flag_de_pagos_exige_true_exacto_antes_del_CAS(string? flag)
    {
        var store = new Store(Intento()); var provider = new Provider(); var accounting = new Accounting(store);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(store, provider, accounting, Config(flag)).EnviarAsync(store.Row.IdIntento));
        Assert.Equal(0, store.Claims); Assert.Equal(0, provider.Posts);
        Assert.Equal("PENDIENTE_ENVIO_PASSPORT", store.Row.Estado);
    }

    [Fact]
    public async Task Interruptor_financiero_y_origen_se_revisan_antes_del_POST()
    {
        var store = new Store(Intento()); var provider = new Provider(); var accounting = new Accounting(store);
        await Assert.ThrowsAnyAsync<Exception>(() => Service(store, provider, accounting, Config(financial: "false")).EnviarAsync(store.Row.IdIntento));
        await Assert.ThrowsAsync<PassportConfigurationException>(() => Service(store, provider, accounting, Config(account: Guid.NewGuid().ToString())).EnviarAsync(store.Row.IdIntento));
        Assert.Equal(0, store.Claims); Assert.Equal(0, provider.Posts);
    }

    [Theory]
    [InlineData(null)] [InlineData("TRUE")] [InlineData("false")]
    public async Task Cobertura_no_habilitada_impide_enviar(string? flag)
    {
        var store = new Store(Intento()); var provider = new Provider(); var cfg = Config();
        cfg[TesoreriaPagoBancarioService.ClaveCobertura] = flag;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service(store, provider, new Accounting(store), cfg).EnviarAsync(store.Row.IdIntento));
        Assert.Equal(0, store.Claims); Assert.Equal(0, provider.Posts);
    }

    [Fact]
    public async Task CAS_perdido_no_envia_ni_aplica_contabilidad()
    {
        var store = new Store(Intento()) { LoseClaim = true }; var provider = new Provider(); var accounting = new Accounting(store);
        await Service(store, provider, accounting).EnviarAsync(store.Row.IdIntento);
        Assert.Equal(1, store.Claims); Assert.Equal(0, provider.Posts); Assert.Equal(0, accounting.Calls);
    }

    [Fact]
    public async Task Timeout_y_replay_antiguo_no_repiten_POST_y_conservan_reserva()
    {
        var row = Intento(); var store = new Store(row); var provider = new Provider { Failure = new TimeoutException() };
        var accounting = new Accounting(store); var service = Service(store, provider, accounting);
        var first = await service.EnviarAsync(row.IdIntento);
        row.FechaCreacion = Now.AddYears(-3);
        var replay = await service.EnviarAsync(row.IdIntento);
        await service.ActualizarAsync(row.IdIntento);
        Assert.Equal("ENVIADO_PASSPORT", first.Estado); Assert.Equal("ENVIADO_PASSPORT", replay.Estado);
        Assert.Equal("ENVIO_INCIERTO", row.CodigoError); Assert.Null(row.PassportPaymentId);
        Assert.Equal(1, provider.Posts); Assert.Equal(0, provider.Gets); Assert.Equal(0, accounting.Calls);
        Assert.True(store.ReservaActiva);
    }

    [Fact]
    public async Task Cancelacion_durante_POST_no_restaurara_un_intento_enviable()
    {
        var store = new Store(Intento()); var provider = new Provider { Failure = new OperationCanceledException() };
        await Service(store, provider, new Accounting(store)).EnviarAsync(store.Row.IdIntento);
        Assert.Equal("ENVIADO_PASSPORT", store.Row.Estado); Assert.Equal(1, provider.Posts); Assert.True(store.ReservaActiva);
    }

    [Fact]
    public async Task Replay_ya_enviado_solo_lee_el_recibo_aunque_los_interruptores_se_cierren()
    {
        var row = Intento(); row.Estado = "ENVIADO_PASSPORT";
        var store = new Store(row); var provider = new Provider(); var accounting = new Accounting(store);
        var cfg = Config(payments: "false", account: null, financial: "false");
        cfg[TesoreriaPagoBancarioService.ClaveCobertura] = "false";
        var result = await Service(store, provider, accounting, cfg).EnviarAsync(row.IdIntento);
        Assert.Equal("ENVIADO_PASSPORT", result.Estado);
        Assert.Equal(0, store.Claims); Assert.Equal(0, provider.Posts); Assert.Equal(0, provider.Gets); Assert.Equal(0, accounting.Calls);
    }

    [Fact]
    public async Task Dos_envios_concurrentes_y_replay_tienen_un_solo_POST()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously); var arrivals = 0;
        var store = new Store(Intento()) { BeforeClaim = async () => {
            if (Interlocked.Increment(ref arrivals) == 2) ready.SetResult();
            await ready.Task;
        } };
        var provider = new Provider { Response = Respuesta(store.Row) };
        var accounting = new Accounting(store); var service = Service(store, provider, accounting);
        var first = service.EnviarAsync(store.Row.IdIntento);
        var second = service.EnviarAsync(store.Row.IdIntento);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        await service.EnviarAsync(store.Row.IdIntento);
        Assert.Equal("ENVIADO_PASSPORT", store.Row.Estado); Assert.Equal(1, provider.Posts); Assert.Equal(2, store.Claims);
        Assert.Equal(1, accounting.Calls); Assert.True(store.ReservaActiva);
    }

    [Fact]
    public async Task Estado_desconocido_guarda_id_y_solo_GET_puede_aportar_terminal()
    {
        var store = new Store(Intento()); var provider = new Provider { Response = Respuesta(store.Row, "NUEVO_ESTADO") };
        var accounting = new Accounting(store); var service = Service(store, provider, accounting);
        await service.EnviarAsync(store.Row.IdIntento);
        Assert.Equal("ENVIADO_PASSPORT", store.Row.Estado); Assert.True(store.ReservaActiva); Assert.NotNull(store.Row.PassportPaymentId);
        provider.Response = Respuesta(store.Row, "SETTLED");
        await service.ActualizarAsync(store.Row.IdIntento); await service.ActualizarAsync(store.Row.IdIntento);
        Assert.Equal("LIQUIDADO", store.Row.Estado); Assert.Equal(1, provider.Posts); Assert.Equal(1, provider.Gets);
        Assert.Equal(store.Row.PassportPaymentId, provider.LastRetrievedId); Assert.False(store.ReservaActiva);
    }

    [Fact]
    public async Task Respuesta_contradictoria_no_vincula_id_ni_libera_dinero()
    {
        var store = new Store(Intento()); var response = Respuesta(store.Row, "REJECTED"); response.Amount!.Value++;
        var provider = new Provider { Response = response }; var accounting = new Accounting(store);
        await Service(store, provider, accounting).EnviarAsync(store.Row.IdIntento);
        Assert.Equal("ENVIADO_PASSPORT", store.Row.Estado); Assert.Equal("RESPUESTA_REQUIERE_REVISION", store.Row.CodigoError);
        Assert.Null(store.Row.PassportPaymentId); Assert.True(store.ReservaActiva); Assert.Equal(0, accounting.Calls);
    }

    [Fact]
    public async Task GET_con_id_ajeno_no_aplica_terminal()
    {
        var row = Intento(); row.Estado = "ENVIADO_PASSPORT"; row.PassportPaymentId = Guid.NewGuid().ToString();
        var store = new Store(row); var provider = new Provider { Response = Respuesta(row, "SETTLED") }; var accounting = new Accounting(store);
        await Service(store, provider, accounting).ActualizarAsync(row.IdIntento);
        Assert.Equal(1, provider.Gets); Assert.Equal(0, provider.Posts); Assert.Equal(0, accounting.Calls); Assert.True(store.ReservaActiva);
    }

    [Theory]
    [InlineData("SETTLED", "LIQUIDADO")] [InlineData("REJECTED", "RECHAZADO")]
    [InlineData("PENDING", "ENVIADO_PASSPORT")] [InlineData("PROCESSING", "ENVIADO_PASSPORT")]
    [InlineData("settled", "ENVIADO_PASSPORT")] [InlineData(null, "ENVIADO_PASSPORT")]
    public void Validator_solo_clasifica_los_estados_explicitos(string? status, string expected)
    {
        var row = Intento(Now);
        Assert.Equal(expected, TesoreriaPaymentResponseValidator.Validar(row, Respuesta(row, status), Account));
    }

    [Theory]
    [InlineData("id")] [InlineData("account")] [InlineData("resolution")] [InlineData("amount")]
    [InlineData("currency")] [InlineData("direction")] [InlineData("reference")]
    public void Validator_rechaza_evidencia_ajena_o_contradictoria(string field)
    {
        var row = Intento(Now); var response = Respuesta(row, "SETTLED");
        switch (field)
        {
            case "id": response.Id = "no-es-guid"; break;
            case "account": response.AccountId = Guid.NewGuid().ToString(); break;
            case "resolution": response.ResolutionId = "otra-resolucion"; break;
            case "amount": response.Amount!.Value = row.NetoProveedor + 1; break;
            case "currency": response.Amount!.Currency = "USD"; break;
            case "direction": response.Direction = "INBOUND"; break;
            case "reference": response.QrCodeReference = "recaudo-ajeno"; break;
        }
        Assert.Throws<InvalidOperationException>(() => TesoreriaPaymentResponseValidator.Validar(row, response, Account));
    }

    private sealed class Store(TesoreriaIntentoPago row) : ITesoreriaPagoIntentoStore
    {
        internal TesoreriaIntentoPago Row => row;
        internal int Claims { get; private set; }
        internal bool LoseClaim { get; init; }
        internal Func<Task>? BeforeClaim { get; init; }
        internal bool ReservaActiva { get; set; } = true;
        public Task<TesoreriaIntentoPago> ObtenerAsync(Guid idIntento, CancellationToken ct = default) => Task.FromResult(row);
        public async Task<bool> IntentarMarcarEnviadoAsync(Guid idIntento, PassportCreatePaymentRequest request, CancellationToken ct = default)
        {
            if (BeforeClaim is not null) await BeforeClaim();
            lock (row)
            {
                Claims++;
                if (row.Estado != "PENDIENTE_ENVIO_PASSPORT" || LoseClaim) return false;
                row.Estado = "ENVIADO_PASSPORT"; row.FechaEnvioPassport = DateTime.UtcNow;
                return true;
            }
        }
        public Task MarcarInciertoAsync(Guid idIntento, string codigo, CancellationToken ct = default)
        { row.CodigoError = codigo; return Task.CompletedTask; }
    }

    private sealed class Provider : IPassportPaymentClient
    {
        internal int Posts { get; private set; }
        internal int Gets { get; private set; }
        internal string? LastRetrievedId { get; private set; }
        internal PassportPaymentResponse Response { get; set; } = new();
        internal Exception? Failure { get; init; }
        internal Func<Task>? BeforePost { get; init; }
        public async Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken ct = default)
        { Posts++; if (BeforePost is not null) await BeforePost(); if (Failure is not null) throw Failure; return Response; }
        public Task<PassportPaymentResponse> RetrievePaymentAsync(string paymentId, CancellationToken ct = default)
        { Gets++; LastRetrievedId = paymentId; if (Failure is not null) throw Failure; return Task.FromResult(Response); }
    }

    private sealed class Accounting(Store store) : ITesoreriaContabilidadPago
    {
        internal int Calls { get; private set; }
        public Task AplicarAsync(Guid idIntento, PassportPaymentResponse response, string estadoNormalizado, CancellationToken ct = default)
        {
            Calls++;
            store.Row.PassportPaymentId ??= response.Id;
            store.Row.Estado = estadoNormalizado;
            if (estadoNormalizado is "LIQUIDADO" or "RECHAZADO") store.ReservaActiva = false;
            return Task.CompletedTask;
        }
    }
}
