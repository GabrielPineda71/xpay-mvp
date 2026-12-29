using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaOperacionServiceTests
{
    private static readonly DateTime Now = new(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
    private const string Key = "0012345678";
    private static TesoreriaGasto Gasto() => new() { IdGasto = Guid.NewGuid(), Version = 3, IdCuentaOperativa = 8,
        Estado = "BORRADOR", Moneda = "COP", NetoProveedor = 121.25m, ReservaBruta = 130m, TotalRetenciones = 8.75m };
    private static PassportResolveKeyResponse Full() => new() { Id = "resolution-private", CustomerId = "customer-private",
        ExpiresAt = Now.AddMinutes(30).ToString("O"), Key = new() { KeyType = "BCODE", KeyValue = Key },
        Owner = new() { FirstName = "Synthetic PrivateSurname", IdentificationNumber = "private-owner-id", IdentificationType = "CC" },
        Participant = new() { Name = "Synthetic Bank" }, Account = new() { AccountType = "SAVINGS", AccountNumber = "000999123456" } };
    private static TesoreriaDestino Build(PassportResolveKeyResponse? response = null, TesoreriaGasto? gasto = null) =>
        TesoreriaOperacionService.ConstruirDestino(response ?? Full(), Key, "customer-private", 7, 11, gasto ?? Gasto(), Now);
    private static ConfirmarTesoreriaGastoRequest Confirmacion() => new() { IdOperacion = Guid.NewGuid(), IdPreparacion = Guid.NewGuid(),
        VersionEsperada = 3, TitularConfirmado = true, Pin = "123456" };

    [Fact]
    public void Destino_es_exclusivo_del_gasto_actor_version_y_neto_sin_wallet()
    {
        var gasto = Gasto(); var d = Build(gasto: gasto);
        Assert.Equal(gasto.IdGasto, d.IdGasto); Assert.Equal(gasto.Version, d.VersionGasto);
        Assert.Equal(7, d.IdUsuarioActor); Assert.Equal(11, d.VersionSeguridadActor);
        Assert.Equal(gasto.NetoProveedor, d.NetoProveedor); Assert.Equal("COP", d.Moneda);
        Assert.Equal("BCODE", d.KeyType); Assert.Equal(BrebKeyValue.ComputeHash(Key), d.KeyValueHash);
        Assert.Equal("resolution-private", d.PassportResolutionId); Assert.Null(d.FechaConsumo);
        Assert.Equal(Now.AddMinutes(5), d.FechaExpiracion);
        Assert.DoesNotContain(typeof(TesoreriaDestino).GetProperties(), p => p.Name.Contains("Wallet", StringComparison.Ordinal));
    }

    [Fact]
    public void Recibo_preparacion_oculta_llave_identidad_cuenta_y_resolution_con_UTC()
    {
        var d = Build(); d.FechaExpiracion = DateTime.SpecifyKind(d.FechaExpiracion, DateTimeKind.Unspecified);
        var response = TesoreriaOperacionService.DestinoResponse(d); var json = JsonSerializer.Serialize(response);
        Assert.DoesNotContain(Key, json); Assert.DoesNotContain("private-owner-id", json); Assert.DoesNotContain("000999123456", json);
        Assert.DoesNotContain("resolution-private", json); Assert.DoesNotContain("customer-private", json); Assert.DoesNotContain("PrivateSurname", json);
        Assert.Contains("Synthetic ***", json); Assert.Contains("Synthetic Bank", json);
        Assert.Equal(DateTimeKind.Utc, response.VigenteHasta.Kind); Assert.EndsWith("Z", response.VigenteHasta.ToString("O"));
    }

    [Fact]
    public void Vencimiento_corto_del_proveedor_tiene_prioridad()
    {
        var r = Full(); r.ExpiresAt = Now.AddSeconds(25).ToString("O");
        Assert.Equal(Now.AddSeconds(25), Build(r).FechaExpiracion);
    }

    [Theory]
    [InlineData("ID", "0012345678", "0012345678")]
    [InlineData("PHONE", "0012345678", "0012345678")]
    [InlineData("BCODE", "0012345678", "0012345678")]
    [InlineData("PHONE", "+573001234567", "+573001234567")]
    [InlineData("ALPHA", "@Alpha12", "@alpha12")]
    [InlineData("EMAIL", "Synthetic@Example.invalid", "synthetic@example.invalid")]
    public void El_tipo_lo_informa_el_directorio_y_no_se_infiere_del_valor(string type, string input, string echo)
    {
        var r = Full(); r.Key!.KeyType = type; r.Key.KeyValue = echo;
        var d = TesoreriaOperacionService.ConstruirDestino(r, input, "customer-private", 7, 11, Gasto(), Now);
        Assert.Equal(type, d.KeyType); Assert.Equal(BrebKeyValue.ComputeHash(echo), d.KeyValueHash);
        Assert.Equal("***" + input[^4..], d.KeyValueMasked);
    }

    [Theory]
    [InlineData("customer")] [InlineData("missingCustomer")] [InlineData("missingId")] [InlineData("date")]
    [InlineData("expired")] [InlineData("owner")] [InlineData("name")] [InlineData("identification")]
    [InlineData("account")] [InlineData("accountType")] [InlineData("bank")] [InlineData("key")]
    [InlineData("type")] [InlineData("differentKey")] [InlineData("leadingZeroes")]
    public void Datos_incompletos_o_ajenos_no_producen_preparacion_confirmable(string bad)
    {
        var r = Full();
        switch (bad)
        {
            case "customer": r.CustomerId = "other-customer"; break;
            case "missingCustomer": r.CustomerId = null; break;
            case "missingId": r.Id = null; break;
            case "date": r.ExpiresAt = "29/12/2026"; break;
            case "expired": r.ExpiresAt = Now.ToString("O"); break;
            case "owner": r.Owner = null; break;
            case "name": r.Owner!.FirstName = " "; break;
            case "identification": r.Owner!.IdentificationNumber = null; break;
            case "account": r.Account = null; break;
            case "accountType": r.Account!.AccountType = null; break;
            case "bank": r.Participant = null; break;
            case "key": r.Key = null; break;
            case "type": r.Key!.KeyType = "MOBILE"; break;
            case "differentKey": r.Key!.KeyValue = "0012345679"; break;
            case "leadingZeroes": r.Key!.KeyValue = "12345678"; break;
        }
        Assert.Throws<InvalidOperationException>(() => Build(r));
    }

    [Theory]
    [InlineData("amount")] [InlineData("currency")] [InlineData("version")] [InlineData("id")]
    public void No_crea_destino_para_snapshot_monetario_invalido(string bad)
    {
        var g = Gasto();
        switch (bad) { case "amount": g.NetoProveedor = 0; break; case "currency": g.Moneda = "USD"; break;
            case "version": g.Version = 0; break; case "id": g.IdGasto = Guid.Empty; break; }
        Assert.Throws<InvalidOperationException>(() => Build(gasto: g));
    }

    [Fact]
    public void Hash_ignora_PIN_y_fija_actor_origen_gasto_version_destino_importes_y_titular()
    {
        var r = Confirmacion(); var idGasto = Guid.NewGuid();
        byte[] Hash(long actor = 7, long cuenta = 8, Guid? gasto = null, decimal neto = 121.25m, decimal bruto = 130m) =>
            TesoreriaOperacionService.HashConfirmacion(actor, cuenta, gasto ?? idGasto, r, neto, bruto);
        var original = Hash(); r.Pin = "999999"; Assert.Equal(original, Hash()); r.Pin = null; Assert.Equal(original, Hash());
        Assert.Equal(32, original.Length); Assert.NotEqual(original, Hash(actor: 9)); Assert.NotEqual(original, Hash(cuenta: 10));
        Assert.NotEqual(original, Hash(gasto: Guid.NewGuid())); Assert.NotEqual(original, Hash(neto: 122)); Assert.NotEqual(original, Hash(bruto: 131));
        r.VersionEsperada++; Assert.NotEqual(original, Hash()); r.VersionEsperada--;
        var prep = r.IdPreparacion; r.IdPreparacion = Guid.NewGuid(); Assert.NotEqual(original, Hash()); r.IdPreparacion = prep;
        var op = r.IdOperacion; r.IdOperacion = Guid.NewGuid(); Assert.NotEqual(original, Hash()); r.IdOperacion = op;
        r.TitularConfirmado = false; Assert.NotEqual(original, Hash());
    }

    [Theory]
    [InlineData("actor")] [InlineData("actorVersion")] [InlineData("expense")] [InlineData("expenseVersion")]
    [InlineData("amount")] [InlineData("currency")] [InlineData("consumed")] [InlineData("expired")]
    public void Confirmacion_rechaza_destino_modificado_vencido_consumido_o_de_otro_actor(string bad)
    {
        var g = Gasto(); var d = Build(gasto: g);
        switch (bad)
        {
            case "actor": d.IdUsuarioActor++; break; case "actorVersion": d.VersionSeguridadActor++; break;
            case "expense": d.IdGasto = Guid.NewGuid(); break; case "expenseVersion": d.VersionGasto++; break;
            case "amount": d.NetoProveedor++; break; case "currency": d.Moneda = "USD"; break;
            case "consumed": d.FechaConsumo = Now; break; case "expired": d.FechaExpiracion = Now; break;
        }
        Assert.Throws<Xpay.Api.Exceptions.IdempotencyConflictException>(() => TesoreriaOperacionService.ExigirDestino(d, g, 7, 11, Now));
    }

    [Fact]
    public void Auditoria_de_reserva_omite_identificadores_proveedor_y_PIN()
    {
        var gasto = Gasto(); var intento = new TesoreriaIntentoPago { IdIntento = Guid.NewGuid(), VersionGasto = gasto.Version,
            PassportResolutionId = "private-resolution", PassportPaymentId = "private-payment" };
        var audit = TesoreriaOperacionService.AuditoriaReserva(7, gasto, intento, 17, Now);
        var json = JsonSerializer.Serialize(audit);
        Assert.DoesNotContain("private-resolution", json); Assert.DoesNotContain("private-payment", json);
        Assert.DoesNotContain("Pin", audit.ValorNuevo!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(7, audit.IdUsuario); Assert.Equal("PAGO_RESERVADO", audit.Accion);
        Assert.Contains("VersionCobertura", audit.ValorNuevo!); Assert.Contains(intento.IdIntento.ToString(), audit.ValorNuevo!);
    }

    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("TRUE")] [InlineData("true ")]
    public async Task Preparacion_cerrada_no_llega_a_SQL_ni_directorio(string? flag)
    {
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [TesoreriaOperacionService.ClavePreparacion] = flag }).Build();
        await using var db = new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().Options);
        var service = new TesoreriaOperacionService(db, null!, null!, new(db), new(db, cfg), null!, new(db, TimeProvider.System), cfg,
            new(cfg, AmbienteXpayTests.Ambiente("Production")), TimeProvider.System);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.PrepararDestinoAsync(7, Guid.NewGuid(), new() { Llave = Key }));
    }

    [Fact]
    public void DTO_no_acepta_cuenta_importe_resolution_payment_o_capacidad_PIN_del_navegador()
    {
        Assert.Equal(new[] { "Llave" }, typeof(PrepararTesoreriaDestinoRequest).GetProperties().Select(x => x.Name).Order().ToArray());
        Assert.Equal(new[] { "IdOperacion", "IdPreparacion", "Pin", "TitularConfirmado", "VersionEsperada" },
            typeof(ConfirmarTesoreriaGastoRequest).GetProperties().Select(x => x.Name).Order().ToArray());
        Assert.Empty(typeof(PruebaPinTransaccional).GetConstructors());
    }
}
