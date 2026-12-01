using Xpay.Api.Common;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class IdempotencyHashContinuidadTests
{
    [Fact]
    public void Retiro_equivalente_conserva_hash_pero_otro_actor_o_monto_no()
    {
        var hash = IdempotencyHashHelper.ComputeRetiroBrebHash(100, 5000m);
        Assert.Equal(hash, IdempotencyHashHelper.ComputeRetiroBrebHash(100, 5000.00m));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeRetiroBrebHash(101, 5000m));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeRetiroBrebHash(100, 5000.01m));
    }

    [Fact]
    public void Pago_separa_actor_credito_y_monto_sin_distinguir_escala_equivalente()
    {
        var hash = IdempotencyHashHelper.ComputePagoCuotaWalletHash(100, 200, 5000m);
        Assert.Equal(hash, IdempotencyHashHelper.ComputePagoCuotaWalletHash(100, 200, 5000.00m));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputePagoCuotaWalletHash(101, 200, 5000m));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputePagoCuotaWalletHash(100, 201, 5000m));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputePagoCuotaWalletHash(100, 200, 5000.01m));
    }

    [Theory]
    [InlineData("0.001")]
    [InlineData("5000.005")]
    public void No_se_identifica_como_otra_operacion_un_monto_que_SQL_redondearia(string texto)
    {
        var monto = decimal.Parse(texto, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputeRetiroBrebHash(100, monto));
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputePagoCuotaWalletHash(100, 200, monto));
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputeTransferenciaHash(100, 200, 300, monto, "test", "destino"));
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputePagoQrHash(100, 200, "QR-test", monto, "test"));
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputeCompraQrCupoHash(100, "QR-test", monto, 12, "MENSUAL"));
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(100, 200, monto, "test"));
        Assert.Throws<ArgumentException>(() => IdempotencyHashHelper.ComputeAnticipoLibranzaHash(100, monto, null));
    }

    [Fact]
    public void Compra_con_cupo_separa_cada_dato_de_la_intencion_y_normaliza_solo_lo_aceptado()
    {
        var hash = IdempotencyHashHelper.ComputeCompraQrCupoHash(100, " QR-Prueba ", 5000.00m, 12, " mensual ");
        Assert.Equal(hash, IdempotencyHashHelper.ComputeCompraQrCupoHash(100, "QR-Prueba", 5000m, 12, "MENSUAL"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeCompraQrCupoHash(101, "QR-Prueba", 5000m, 12, "MENSUAL"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeCompraQrCupoHash(100, "QR-Otro", 5000m, 12, "MENSUAL"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeCompraQrCupoHash(100, "QR-Prueba", 5000.01m, 12, "MENSUAL"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeCompraQrCupoHash(100, "QR-Prueba", 5000m, 6, "MENSUAL"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeCompraQrCupoHash(100, "QR-Prueba", 5000m, 12, "QUINCENAL"));
    }

    [Fact]
    public void Efectivo_separa_cajero_destinatario_monto_y_observaciones_sin_PIN()
    {
        var hash = IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(100, 200, 5000m, " prueba ");
        Assert.Equal(hash, IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(100, 200, 5000.00m, "prueba"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(101, 200, 5000m, "prueba"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(100, 201, 5000m, "prueba"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(100, 200, 5000.01m, "prueba"));
        Assert.NotEqual(hash, IdempotencyHashHelper.ComputeRecargaEfectivoComercioHash(100, 200, 5000m, "otra"));
    }

    [Theory]
    [InlineData(IdempotencyEndpoints.WalletsTransferencia)]
    [InlineData(IdempotencyEndpoints.QrPagar)]
    [InlineData(IdempotencyEndpoints.CarteraAvanceWallet)]
    [InlineData(IdempotencyEndpoints.LibranzaAnticipoDesembolso)]
    [InlineData(IdempotencyEndpoints.BrebRetiroReal)]
    [InlineData(IdempotencyEndpoints.CarteraPagoCuotaWallet)]
    [InlineData(IdempotencyEndpoints.CarteraCompraQrCupo)]
    [InlineData(IdempotencyEndpoints.WalletRecargaEfectivoComercio)]
    public void Una_intencion_de_dinero_no_se_hace_reutilizable_por_edad(string endpoint)
    {
        var reserva = IdempotencyStore.NuevaReserva(100, endpoint, Guid.NewGuid(), new byte[32]);
        Assert.Equal(new DateTime(9999, 12, 31, 23, 59, 59, 999), reserva.FechaExpiracion);
    }
}
