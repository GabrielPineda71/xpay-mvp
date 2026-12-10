using Xpay.Api.Common;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PassportSettlementTimestampTests
{
    [Theory]
    [InlineData("2026-12-09T15:00:00Z")]
    [InlineData("2026-12-09T10:00:00-05:00")]
    [InlineData("2026-12-09T17:00:00+02:00")]
    public void Fechas_con_zona_representan_el_mismo_instante_UTC(string raw)
    {
        Assert.True(PassportSettlementTimestamp.TryParse(raw, out var parsed));
        Assert.Equal(new DateTime(2026, 12, 9, 15, 0, 0, DateTimeKind.Utc), parsed);
        Assert.Equal(DateTimeKind.Utc, parsed.Kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("2026-12-09T15:00:00")]
    [InlineData("2026-12-09")]
    [InlineData("2026-12-09T15:00:00+99:00")]
    [InlineData("2026-12-09T15:00:00Z ")]
    [InlineData(" 2026-12-09T15:00:00Z")]
    [InlineData("no-fechaZ")]
    public void Fecha_sin_zona_o_invalida_no_adquiere_la_zona_del_servidor(string? raw)
    { Assert.False(PassportSettlementTimestamp.TryParse(raw, out _)); }
}
