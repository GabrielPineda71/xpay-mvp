using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Xpay.Api.Controllers;
using Xpay.Api.Integrations.Passport;
using Xunit;

namespace Xpay.Api.Tests.Controllers;

public sealed class WalletRecargaBrebControllerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Error_de_Passport_conserva_502_y_no_pide_repetir_la_creacion(bool consulta)
    {
        var log = new Registro();
        var controller = new WalletRecargaBrebController(null!, log);
        var error = new PassportTransportException("RAW_BODY_SYNTHETIC_SECRET", 400,
            "OPAQUE_SYNTHETIC_CREDENTIAL", "PRIVATE_PROVIDER_BODY");
        error.Data["WalletQrStage"] = "CREATE";

        var response = Assert.IsType<ObjectResult>(controller.FalloPassport(error, consulta));
        var data = JsonSerializer.SerializeToElement(response.Value);

        Assert.Equal(502, response.StatusCode);
        Assert.False(data.GetProperty("success").GetBoolean());
        Assert.Equal("PASSPORT_HTTP_400", data.GetProperty("codigo").GetString());
        var soporte = data.GetProperty("referenciaSoporte").GetString();
        Assert.True(Guid.TryParseExact(soporte, "N", out _));
        var message = data.GetProperty("message").GetString()!;
        Assert.Contains(consulta ? "volver a consultar" : "Consulta el estado", message);
        Assert.DoesNotContain("Intenta de nuevo", message);
        Assert.Contains(soporte!, Assert.Single(log.Lines));
        foreach (var privateValue in new[] { "RAW_BODY_SYNTHETIC_SECRET", "OPAQUE_SYNTHETIC_CREDENTIAL", "PRIVATE_PROVIDER_BODY" })
        {
            Assert.DoesNotContain(privateValue, data.GetRawText());
            Assert.DoesNotContain(privateValue, log.Lines[0]);
        }
    }

    [Theory]
    [InlineData("auth", "PASSPORT_AUTH")]
    [InlineData("protocol", "PASSPORT_RESPONSE")]
    [InlineData("transport", "PASSPORT_CONNECTION")]
    public void Fallos_sin_respuesta_HTTP_no_inventan_un_estado_remoto(string kind, string code)
    {
        PassportException error = kind switch
        {
            "auth" => new PassportAuthenticationException("SYNTHETIC_PRIVATE_AUTH"),
            "protocol" => new PassportProtocolException("SYNTHETIC_PRIVATE_RESPONSE"),
            _ => new PassportTransportException("SYNTHETIC_PRIVATE_CONNECTION"),
        };
        var controller = new WalletRecargaBrebController(null!);
        var response = Assert.IsType<ObjectResult>(controller.FalloPassport(error, true));
        Assert.Equal(code, JsonSerializer.SerializeToElement(response.Value).GetProperty("codigo").GetString());
    }

    [Theory]
    [InlineData("invalid_client")]
    [InlineData("B003")]
    public void Diagnostico_permite_solo_codigos_conocidos_y_no_una_etapa_externa(string code)
    {
        var log = new Registro();
        var error = new PassportTransportException("SYNTHETIC_PRIVATE_MESSAGE", 503, code, null);
        error.Data["WalletQrStage"] = "SYNTHETIC_PRIVATE_STAGE";
        new WalletRecargaBrebController(null!, log).FalloPassport(error, true);
        Assert.Contains(code, Assert.Single(log.Lines));
        Assert.DoesNotContain("SYNTHETIC_PRIVATE_STAGE", log.Lines[0]);
    }

    private sealed class Registro : ILogger<WalletRecargaBrebController>
    {
        internal List<string> Lines { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Lines.Add(formatter(state, exception));
        }
    }
}
