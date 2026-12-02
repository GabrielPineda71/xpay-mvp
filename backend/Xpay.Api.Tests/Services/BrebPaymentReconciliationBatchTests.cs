using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Tests de orquestación sin DB/red. Las comprobaciones financieras de la
// respuesta completa se ejercitan por Batch → BrebPaymentService con SQL
// efímero en BrebReconciliacionContinuidadSqlTests.
public class BrebPaymentReconciliationBatchTests
{
    private static PassportBrebRetiro Retiro(long id, string paymentId) => new()
    { IdBrebRetiro = id, Estado = "ENVIADO_PASSPORT", PassportPaymentId = paymentId };

    private sealed class ConsultaRecorder : IBrebPaymentStatusReconciler
    {
        internal readonly List<(long Id, CancellationToken Token)> Llamadas = new();
        internal readonly Dictionary<long, Exception> Excepciones = new();
        internal string Estado = "SETTLED";
        public Task<PassportBrebRetiro> ConsultarEstadoAsync(long id, CancellationToken ct = default)
        {
            Llamadas.Add((id, ct));
            if (Excepciones.TryGetValue(id, out var error)) throw error;
            return Task.FromResult(new PassportBrebRetiro { IdBrebRetiro = id, Estado = Estado });
        }
    }

    [Fact]
    public async Task ProcesarLoteAsync_Settled_ConsultaLaRutaValidadaPorId()
    {
        var consulta = new ConsultaRecorder();
        var resultado = await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            new[] { Retiro(1, "pay-1") }, consulta, NullLogger.Instance, CancellationToken.None);
        Assert.True(resultado.Single().Exitoso);
        Assert.Equal(1, consulta.Llamadas.Single().Id);
    }

    [Theory]
    [InlineData("PROCESSING")]
    [InlineData("PENDING")]
    public async Task ProcesarLoteAsync_Transitorio_NoInterpretaLaRespuestaDelServicio(string estado)
    {
        var consulta = new ConsultaRecorder { Estado = estado };
        var candidatos = new[] { Retiro(1, "pay-1"), Retiro(2, "pay-2") };
        var resultados = await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            candidatos, consulta, NullLogger.Instance, CancellationToken.None);
        Assert.All(resultados, r => Assert.True(r.Exitoso));
        Assert.Equal(new long[] { 1, 2 }, consulta.Llamadas.Select(l => l.Id));
        Assert.All(candidatos, r => Assert.Equal("ENVIADO_PASSPORT", r.Estado));
    }

    [Fact]
    public async Task ProcesarLoteAsync_RespuestaRechazadaPorServicio_RegistraErrorSinReintentar()
    {
        var consulta = new ConsultaRecorder();
        consulta.Excepciones[1] = new InvalidOperationException("Respuesta contradictoria sintética");
        var resultados = await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            new[] { Retiro(1, "pay-1") }, consulta, NullLogger.Instance, CancellationToken.None);
        var resultado = Assert.Single(resultados);
        Assert.False(resultado.Exitoso);
        Assert.Equal(nameof(InvalidOperationException), resultado.ErrorTipo);
        Assert.Single(consulta.Llamadas);
    }

    [Fact]
    public async Task ProcesarLoteAsync_UnRetiroFalla_LosDemasSeProcesanIgual()
    {
        var consulta = new ConsultaRecorder();
        consulta.Excepciones[1] = new PassportTransportException("timeout simulado");
        var resultados = await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            new[] { Retiro(1, "pay-1"), Retiro(2, "pay-2") }, consulta, NullLogger.Instance, CancellationToken.None);
        Assert.Equal(2, resultados.Count);
        Assert.False(resultados.Single(r => r.IdBrebRetiro == 1).Exitoso);
        Assert.True(resultados.Single(r => r.IdBrebRetiro == 2).Exitoso);
        Assert.Equal(new long[] { 1, 2 }, consulta.Llamadas.Select(l => l.Id));
    }

    [Fact]
    public async Task ProcesarLoteAsync_PasaElTokenDeCancelacionALaConsulta()
    {
        using var source = new CancellationTokenSource();
        var consulta = new ConsultaRecorder();
        await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            new[] { Retiro(1, "pay-1") }, consulta, NullLogger.Instance, source.Token);
        Assert.Equal(source.Token, consulta.Llamadas.Single().Token);
    }

    [Fact]
    public async Task ProcesarLoteAsync_CancelacionDelHost_InterrumpeSinConsultarOtroRetiro()
    {
        using var source = new CancellationTokenSource();
        source.Cancel();
        var consulta = new ConsultaRecorder();
        await Assert.ThrowsAsync<OperationCanceledException>(() => BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            new[] { Retiro(1, "pay-1"), Retiro(2, "pay-2") }, consulta, NullLogger.Instance, source.Token));
        Assert.Empty(consulta.Llamadas);
    }

    [Fact]
    public async Task ProcesarLoteAsync_LoteVacio_NoConsulta()
    {
        var consulta = new ConsultaRecorder();
        var resultados = await BrebPaymentReconciliationBatch.ProcesarLoteAsync(
            Array.Empty<PassportBrebRetiro>(), consulta, NullLogger.Instance, CancellationToken.None);
        Assert.Empty(resultados);
        Assert.Empty(consulta.Llamadas);
    }
}
