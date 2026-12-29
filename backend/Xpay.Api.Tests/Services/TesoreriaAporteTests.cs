using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaAporteTests
{
    private const string Payment = "10000000-0000-4000-8000-000000000019";
    private const string Account = "10000000-0000-4000-8000-000000000071";
    private static RegistrarTesoreriaAporteRequest Solicitud() => new() { IdOperacion = Guid.NewGuid(), IdCaso = 1,
        HuellaRevision = new string('a',64), ValorEsperado = 119m, Origen = "PRESTAMO_SOCIOS",
        ReferenciaSoporte = "Soporte sintético revisado", ConfirmoFondosEmpresa = true, Pin = "258014" };
    private static PassportPaymentResponse Prueba() => new() { Id = Payment, AccountId = Account, Status = "SETTLED", Direction = "INBOUND",
        Amount = new() { Value = 119m, Currency = "COP" } };

    [Fact]
    public void Declaracion_explicita_y_hash_no_contienen_PIN_y_vinculan_actor_caso_importe_y_soporte()
    {
        var r = Solicitud(); TesoreriaAporteService.ValidarSolicitud(r);
        var h = TesoreriaAporteService.HashSolicitud(1,2,r); r.Pin = "987654";
        Assert.Equal(h, TesoreriaAporteService.HashSolicitud(1,2,r));
        Assert.NotEqual(h, TesoreriaAporteService.HashSolicitud(3,2,r));
        Assert.NotEqual(h, TesoreriaAporteService.HashSolicitud(1,3,r));
        r.ValorEsperado++; Assert.NotEqual(h, TesoreriaAporteService.HashSolicitud(1,2,r));
        r.ValorEsperado--; r.ReferenciaSoporte += " modificado"; Assert.NotEqual(h, TesoreriaAporteService.HashSolicitud(1,2,r));
    }

    [Theory]
    [InlineData("sin_confirmar")] [InlineData("uuid_vacio")] [InlineData("caso_invalido")]
    [InlineData("valor_cero")] [InlineData("fraccion")] [InlineData("origen_distinto")]
    [InlineData("huella_invalida")] [InlineData("soporte_vacio")] [InlineData("soporte_control")]
    public void Solicitud_sin_declaracion_completa_no_puede_clasificar_un_pago(string caso)
    {
        var r = Solicitud();
        switch(caso) { case "sin_confirmar": r.ConfirmoFondosEmpresa=false; break; case "uuid_vacio":r.IdOperacion=Guid.Empty;break;
          case "caso_invalido":r.IdCaso=0;break;case "valor_cero":r.ValorEsperado=0;break;case "fraccion":r.ValorEsperado=1.001m;break;
          case "origen_distinto":r.Origen="VENTA";break;case "huella_invalida":r.HuellaRevision="no-valid";break;
          case "soporte_vacio":r.ReferenciaSoporte=" ";break;case "soporte_control":r.ReferenciaSoporte="Soporte\ninválido";break; }
        Assert.Throws<ArgumentException>(()=>TesoreriaAporteService.ValidarSolicitud(r));
    }

    [Theory]
    [InlineData("id")] [InlineData("cuenta")] [InlineData("estado")] [InlineData("direccion")]
    [InlineData("monto")] [InlineData("moneda")] [InlineData("qr")] [InlineData("error")] [InlineData("importe_ausente")]
    public void Prueba_bancaria_ausente_o_contradictoria_no_autoriza_aporte(string cambio)
    {
        var p=Prueba();
        switch(cambio){case "id":p.Id=Guid.NewGuid().ToString("D");break;case "cuenta":p.AccountId=Guid.NewGuid().ToString("D");break;
          case "estado":p.Status="PROCESSING";break;case "direccion":p.Direction="OUTBOUND";break;case "monto":p.Amount!.Value=120m;break;
          case "moneda":p.Amount!.Currency="USD";break;case "qr":p.QrCodeReference="C0000000000000000";break;
          case "error":p.Error=new(){ErrorCode="SYNTHETIC"};break;case "importe_ausente":p.Amount=null;break;}
        Assert.Throws<InvalidOperationException>(()=>TesoreriaAporteService.ValidarPruebaBancaria(p,Payment,Account,119m));
    }

    [Fact]
    public void Solo_pago_entrante_liquidado_sin_referencia_QR_es_elegible_y_recibo_no_tiene_wallet_o_id_crudo_publico()
    {
        TesoreriaAporteService.ValidarPruebaBancaria(Prueba(),Payment,Account,119m);
        var i=new WalletRecargaBrebInbox { PassportPaymentId=Payment,PassportAccountId=Account,Valor=119,Moneda="COP",Direccion="INBOUND",EstadoPassport="SETTLED",Motivo="SIN_REFERENCIA" };
        Assert.True(TesoreriaAporteService.CasoElegible(i));
        i.IdWallet=1;Assert.False(TesoreriaAporteService.CasoElegible(i));i.IdWallet=null;
        i.ReferenciaQr="otra-referencia";Assert.False(TesoreriaAporteService.CasoElegible(i));
        using var db=new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer("Server=127.0.0.1;Database=unused_model_only;Integrated Security=true;TrustServerCertificate=true").Options);
        var m=db.Model.FindEntityType(typeof(TesoreriaAporte));Assert.NotNull(m);
        Assert.DoesNotContain(m!.GetProperties(),p=>p.Name.Contains("Wallet",StringComparison.Ordinal));
        Assert.All(m.GetForeignKeys(),f=>Assert.Equal(DeleteBehavior.Restrict,f.DeleteBehavior));
        Assert.DoesNotContain(typeof(TesoreriaAporteResponse).GetProperties(),p=>p.Name is "PassportPaymentId" or "AccountIdFingerprint" or "Pin" or "RequestHash");
    }
}
