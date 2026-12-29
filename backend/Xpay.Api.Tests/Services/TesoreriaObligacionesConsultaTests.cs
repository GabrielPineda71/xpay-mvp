using Xpay.Api.Services;
using Xunit;
using Fila = Xpay.Api.Services.TesoreriaObligacionesConsulta.Fila;

namespace Xpay.Api.Tests.Services;

// Pure parser tests: no database, bank, credentials or real financial data.
public sealed class TesoreriaObligacionesConsultaTests
{
    private static List<Fila> CorteVacio() => TesoreriaObligacionesConsulta.CategoriasObligatorias
        .Select(bucket => new Fila(bucket, null, null, bucket == "UNIT_SCOPE" ? 1 : 0, 0m, 0m,
            bucket == "UNIT_SCOPE" || bucket.StartsWith("ALERT_", StringComparison.Ordinal) ? null : 0m)).ToList();
    private static decimal Sumar(List<Fila> filas) => TesoreriaObligacionesConsulta.SumarConCoberturaConocida(filas);
    private static void Cambiar(List<Fila> filas, string bucket, Func<Fila, Fila> cambio)
    {
        var i = filas.FindIndex(x => x.Bucket == bucket); filas[i] = cambio(filas[i]);
    }
    [Fact]
    public void CompletoVacioEsCero_SinAfirmarQueBancoOTopeAportanFondos()
    {
        var filas = CorteVacio();
        Assert.Equal(35, filas.Count); Assert.Equal(0m, Sumar(filas));
        Cambiar(filas, "LEDGER_BANK_REAL_CONTROL", x => x with { Items = 1, Amount = 80_000m });
        Cambiar(filas, "LEDGER_BANK_LEGACY_CONTROL", x => x with { Items = 1, Amount = -90_000m });
        Assert.Equal(0m, Sumar(filas));
    }
    [Fact]
    public void IncluyeTodosLosCompromisosUnaVez_YSinDuplicarRetenido()
    {
        var filas = CorteVacio();
        filas.Add(new("WALLETS", "PERSONA", "ACTIVA", 2, 100m, 60m, 160m));
        filas.Add(new("WALLETS", "COMERCIO", "BLOQUEADA", 1, 20m, 0m, 20m));
        filas.Add(new("WALLETS", "EMPRESA", "CERRADA", 1, 3m, 0m, 3m));
        Cambiar(filas, "BREB_HELD_PENDING_IN_WALLET", x => x with { Items = 1, Amount = 30m });
        Cambiar(filas, "BREB_HELD_SENT_ID_IN_WALLET", x => x with { Items = 1, Amount = 20m });
        Cambiar(filas, "BREB_HELD_SENT_NOID_IN_WALLET", x => x with { Items = 1, Amount = 10m });
        Cambiar(filas, "BREB_CREATED_NO_ADDITIONAL_HOLD", x => x with { Items = 1, Amount = 77m });
        var extras = new[] { "BREB_LEGACY_CONFIRMED_EXTRA", "MERCHANT_WITHDRAWAL_PENDING_EXTRA", "QR_CONTINGENCY_EXTRA", "INBOUND_SETTLED_UNAPPLIED_KNOWN", "TAX_PENDING", "TESORERIA_ACTIVE_GROSS", "TESORERIA_WITHHOLDING" };
        foreach (var bucket in extras) Cambiar(filas, bucket, x => x with { Items = 1, Amount = 5m });
        Assert.Equal(218m, Sumar(filas)); // 160 + 20 + 3 + 7*5, excluding 60 held already in wallets.
    }
    [Fact]
    public void CualquierMetricaObligatoriaAusenteORepetidaBloquea()
    {
        foreach (var bucket in TesoreriaObligacionesConsulta.CategoriasObligatorias)
        {
            var ausente = CorteVacio(); ausente.RemoveAll(x => x.Bucket == bucket);
            Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(ausente));
            var repetida = CorteVacio(); repetida.Add(repetida.Single(x => x.Bucket == bucket));
            Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(repetida));
        }
    }
    [Fact]
    public void TodaAlertaOCasoInboundDesconocidoBloqueaAunqueElImporteSeaCero()
    {
        foreach (var bucket in TesoreriaObligacionesConsulta.CategoriasObligatorias.Where(x => x.StartsWith("ALERT_", StringComparison.Ordinal)
            || x.StartsWith("INBOUND_", StringComparison.Ordinal) && x != "INBOUND_SETTLED_UNAPPLIED_KNOWN"))
        {
            var filas = CorteVacio(); Cambiar(filas, bucket, x => x with { Items = 1, Amount = 0m });
            Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(filas));
        }
    }
    [Fact]
    public void ObligatoriasMonetariasDesconocidasNegativasOConPrecisionExtraBloquean()
    {
        foreach (var bucket in new[] { "BREB_LEGACY_CONFIRMED_EXTRA", "MERCHANT_WITHDRAWAL_PENDING_EXTRA", "QR_CONTINGENCY_EXTRA", "INBOUND_SETTLED_UNAPPLIED_KNOWN", "TAX_PENDING", "TESORERIA_ACTIVE_GROSS", "TESORERIA_WITHHOLDING" })
            foreach (var importe in new decimal?[] { null, -0.01m, 0.001m })
            {
                var filas = CorteVacio(); Cambiar(filas, bucket, x => x with { Items = 1, Amount = importe });
                Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(filas));
            }
    }
    [Theory]
    [InlineData("UNKNOWN", "ACTIVA")]
    [InlineData("PERSONA", "UNKNOWN")]
    [InlineData("persona", "ACTIVA")]
    [InlineData(null, "ACTIVA")]
    public void ClaseOEstadoWalletNoConocidosBloquean(string? tipo, string estado)
    {
        var filas = CorteVacio(); filas.Add(new("WALLETS", tipo, estado, 1, 0m, 0m, 0m));
        Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(filas));
    }
    [Fact]
    public void WalletsNulosNegativosOComponentesContradictoriosNoSeConviertenEnCero()
    {
        foreach (var wallet in new[] {
            new Fila("WALLETS", "PERSONA", "ACTIVA", 1, null, 0m, 0m),
            new Fila("WALLETS", "PERSONA", "ACTIVA", 1, 0m, -1m, 0m),
            new Fila("WALLETS", "PERSONA", "ACTIVA", 1, 10m, 2m, null),
            new Fila("WALLETS", "PERSONA", "ACTIVA", 1, 10m, 2m, 11m),
            new Fila("WALLETS", "PERSONA", "ACTIVA", 1, 10m, 2m, 13m) })
        {
            var filas = CorteVacio(); filas.Add(wallet); Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(filas));
        }
    }
    [Fact]
    public void WalletMismaClaseEstadoDuplicadaBloquea_PeroClasesDistintasSeSuman()
    {
        var filas = CorteVacio(); var wallet = new Fila("WALLETS", "PERSONA", "ACTIVA", 1, 1m, 2m, 3m);
        filas.Add(wallet); filas.Add(wallet with { WalletStatus = "INACTIVA" }); Assert.Equal(6m, Sumar(filas));
        filas.Add(wallet); Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(filas));
    }
    [Fact]
    public void ScopeIncorrectoCategoriaNoPrevistaConteosODatosFueraDeFormaBloquean()
    {
        foreach (var scope in new long[] { -1, 0, 2 })
        {
            var filas = CorteVacio(); Cambiar(filas, "UNIT_SCOPE", x => x with { Items = scope });
            Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(filas));
        }
        var desconocida = CorteVacio(); desconocida.Add(new("OTHER_MONEY", null, null, 1, 0m, 0m, 1m));
        Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(desconocida));
        var sinFilasPeroMonto = CorteVacio(); Cambiar(sinFilasPeroMonto, "TAX_PENDING", x => x with { Amount = 1m });
        Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(sinFilasPeroMonto));
        var fueraDeForma = CorteVacio(); Cambiar(fueraDeForma, "TAX_PENDING", x => x with { WalletType = "PERSONA" });
        Assert.Throws<TesoreriaCoberturaDesconocidaException>(() => Sumar(fueraDeForma));
    }
}
