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
    }
}
