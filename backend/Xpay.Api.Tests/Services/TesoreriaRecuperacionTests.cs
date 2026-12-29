using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaRecuperacionTests
{
    private static (TesoreriaIntentoPago Row, TesoreriaGasto Gasto, TesoreriaReserva Reserva) Pendiente()
    {
        var row = new TesoreriaIntentoPago { IdIntento = Guid.NewGuid(), IdGasto = Guid.NewGuid(), Estado = "PENDIENTE_ENVIO_PASSPORT",
            IdCuentaOperativa = 7, VersionGasto = 1, NetoProveedor = 115m };
        return (row, new() { IdGasto = row.IdGasto, IdCuentaOperativa = 7, Version = 1, Estado = "RESERVADO", ReservaBruta = 119m, NetoProveedor = 115m, TotalRetenciones = 4m },
            new() { IdIntento = row.IdIntento, IdCuentaOperativa = 7, Estado = "ACTIVA", Bruto = 119m, Neto = 115m, Retenido = 4m });
    }

    [Fact]
    public void Cancelacion_antes_del_primer_CAS_conserva_prueba_nunca_enviado()
    {
        var (row, gasto, reserva) = Pendiente();
        Assert.True(TesoreriaRecuperacionService.PuedeCancelarAntesEnvio(row));
        TesoreriaRecuperacionService.ExigirCancelacionCoherente(row, gasto, reserva);
    }

    [Theory]
    [InlineData("ENVIADO_PASSPORT")] [InlineData("LIQUIDADO")] [InlineData("RECHAZADO")] [InlineData("REVISION")] [InlineData("ERROR")]
    public void Un_estado_que_puede_haber_sido_enviado_no_libera_reserva(string estado)
    {
        var (row, gasto, reserva) = Pendiente(); row.Estado = estado;
        Assert.False(TesoreriaRecuperacionService.PuedeCancelarAntesEnvio(row));
        Assert.Throws<InvalidOperationException>(() => TesoreriaRecuperacionService.ExigirCancelacionCoherente(row, gasto, reserva));
    }

    [Theory]
    [InlineData("fechaEnvio")] [InlineData("providerId")] [InlineData("ledger")] [InlineData("fechaFinal")]
    public void Un_marcador_de_envio_o_aplicacion_impide_cancelar_aunque_el_estado_diga_pendiente(string marker)
    {
        var (row, gasto, reserva) = Pendiente();
        switch (marker) { case "fechaEnvio": row.FechaEnvioPassport = DateTime.UtcNow; break; case "providerId": row.PassportPaymentId = Guid.NewGuid().ToString(); break;
            case "ledger": row.IdTransaccionLedger = 1; break; case "fechaFinal": row.FechaFinalizacion = DateTime.UtcNow; break; }
        Assert.False(TesoreriaRecuperacionService.PuedeCancelarAntesEnvio(row));
        Assert.Throws<InvalidOperationException>(() => TesoreriaRecuperacionService.ExigirCancelacionCoherente(row, gasto, reserva));
    }

    [Theory]
    [InlineData("cuenta")] [InlineData("gasto")] [InlineData("neto")] [InlineData("retenido")] [InlineData("bruto")] [InlineData("estadoReserva")] [InlineData("version")]
    public void Cancelacion_no_compensa_una_reserva_incoherente(string bad)
    {
        var (row, gasto, reserva) = Pendiente();
        switch (bad) { case "cuenta": reserva.IdCuentaOperativa++; break; case "gasto": row.IdGasto = Guid.NewGuid(); break;
            case "neto": reserva.Neto++; break; case "retenido": reserva.Retenido++; break; case "bruto": reserva.Bruto++; break;
            case "estadoReserva": reserva.Estado = "CONSUMIDA"; break; case "version": gasto.Version++; break; }
        Assert.Throws<InvalidOperationException>(() => TesoreriaRecuperacionService.ExigirCancelacionCoherente(row, gasto, reserva));
    }

    [Theory]
    [InlineData(null, "true", "true")] [InlineData("TRUE", "true", "true")] [InlineData("true", null, "true")]
    [InlineData("true", "TRUE", "true")] [InlineData("true", "true", "false")]
    public async Task Recuperacion_cerrada_no_llega_a_SQL_ni_al_proveedor(string? pagos, string? cobertura, string? financiero)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            [TesoreriaPagoBancarioService.ClavePagos] = pagos, [TesoreriaPagoBancarioService.ClaveCobertura] = cobertura,
            [ControlOperacionesFinancieras.ClaveInterruptor] = financiero }).Build();
        await using var db = new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().Options);
        var control = new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production"));
        var service = new TesoreriaRecuperacionService(db, config, null!, null!, control, TimeProvider.System);
        Assert.False(TesoreriaRecuperacionService.Habilitado(config, control));
        await service.ProcesarAsync(Guid.NewGuid());
        Assert.False(await service.CancelarSiNoEnviadoAsync(Guid.NewGuid()));
    }
}
