using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaRegistroContratoTests
{
    private static PlanificarTesoreriaPresupuestoRequest Plan() => new() { IdOperacion = Guid.Parse("11000000-0000-4000-8000-000000000001"),
        VersionEsperada = 0, TopeSolicitado = 100.25m, Origen = "APORTE_CAPITAL", Observacion = "Aporte sintético documentado" };

    [Fact]
    public void Un_presupuesto_nuevo_no_crea_fondos_y_la_preparacion_no_es_una_conciliacion()
    {
        var p = new TesoreriaPresupuesto();
        Assert.Equal(0m, p.TopeSolicitado); Assert.Equal(0m, p.FondosAsignados); Assert.Equal(0, p.Version);
        Assert.Equal("DECLARACION_ADMINISTRADOR", TesoreriaRegistroStore.Modo);
        Assert.Equal("COBERTURA_PENDIENTE", TesoreriaRegistroStore.CoberturaPendiente);
    }

    [Theory]
    [InlineData("PRESTAMO_SOCIOS")] [InlineData("APORTE_CAPITAL")]
    [InlineData("INGRESOS_OPERACION")] [InlineData("OTRO_DOCUMENTADO")]
    public void Normaliza_origen_y_texto_sin_alterar_importes_explicitos(string origen)
    {
        var p = Plan(); p.Origen = "  " + origen.ToLowerInvariant() + " "; p.Observacion = "  Evidencia sintética  ";
        var n = TesoreriaRegistroStore.NormalizarPlan(7, 9, p);
        Assert.Equal(origen, n.Origen); Assert.Equal("Evidencia sintética", n.Observacion); Assert.Equal(100.25m, n.TopeSolicitado);
    }

    [Theory]
    [InlineData("origen")] [InlineData("obs")] [InlineData("control")] [InlineData("uuid")]
    [InlineData("version")] [InlineData("negativo")] [InlineData("precision")]
    public void Rechaza_plan_invalido_antes_de_tocar_SQL(string caso)
    {
        var p = Plan();
        switch (caso)
        {
            case "origen": p.Origen = "SALDO_BANCARIO"; break;
            case "obs": p.Observacion = " "; break;
            case "control": p.Observacion = "texto\nsecreto"; break;
            case "uuid": p.IdOperacion = Guid.Empty; break;
            case "version": p.VersionEsperada = -1; break;
            case "negativo": p.TopeSolicitado = -1; break;
            case "precision": p.TopeSolicitado = 0.001m; break;
        }
        Assert.Throws<ArgumentException>(() => TesoreriaRegistroStore.NormalizarPlan(7, 9, p));
    }

    [Fact]
    public void Huella_vincula_actor_cuenta_version_y_tipo_y_no_depende_de_la_cultura()
    {
        var p = Plan(); var before = CultureInfo.CurrentCulture;
        try
        {
            var hash = TesoreriaRegistroStore.HashPlan(7, 9, p);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            Assert.Equal(hash, TesoreriaRegistroStore.HashPlan(7, 9, p));
            Assert.NotEqual(hash, TesoreriaRegistroStore.HashPlan(8, 9, p));
            Assert.NotEqual(hash, TesoreriaRegistroStore.HashPlan(7, 10, p));
            Assert.NotEqual(hash, TesoreriaRegistroStore.HashPlan(7, 9, p, 0m));
            p.VersionEsperada++;
            Assert.NotEqual(hash, TesoreriaRegistroStore.HashPlan(7, 9, p));
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Gasto_exacto_incluye_orden_y_retenciones_en_su_huella()
    {
        var id = Guid.NewGuid();
        TesoreriaGastoCalculoResponse Calc(decimal retencion) => TesoreriaGastoCalculadora.Calcular(new() { Lineas = [new() {
            Concepto = "Servicio sintético", Base = 100m, Impuestos = 19m, Retenciones = retencion }] });
        var c = Calc(4m); var hash = TesoreriaRegistroStore.HashGasto(7, 9, id, c);
        Assert.Equal(119m, c.ReservaBruta); Assert.Equal(115m, c.NetoProveedor);
        Assert.Equal(hash, TesoreriaRegistroStore.HashGasto(7, 9, id, Calc(4m)));
        Assert.NotEqual(hash, TesoreriaRegistroStore.HashGasto(7, 9, id, Calc(3m)));
        Assert.NotEqual(hash, TesoreriaRegistroStore.HashGasto(7, 9, Guid.NewGuid(), c));
    }

    [Fact]
    public void Dominio_es_aditivo_sin_wallet_y_todos_los_importes_se_mapean_decimal_18_2()
    {
        using var db = new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>()
            .UseSqlServer("Server=127.0.0.1;Database=unused_model_only;Integrated Security=true;TrustServerCertificate=true").Options);
        var types = new[] { typeof(TesoreriaPresupuesto), typeof(TesoreriaPresupuestoRevision), typeof(TesoreriaGasto),
            typeof(TesoreriaGastoLinea), typeof(TesoreriaDestino), typeof(TesoreriaIntentoPago), typeof(TesoreriaReserva), typeof(TesoreriaRetencion) };
        foreach (var type in types)
        {
            var entity = db.Model.FindEntityType(type); Assert.NotNull(entity);
            Assert.StartsWith("tesoreria_", entity!.GetTableName());
            Assert.DoesNotContain(entity.GetProperties(), x => x.Name.Contains("Wallet", StringComparison.Ordinal));
            Assert.DoesNotContain(entity.GetForeignKeys(), x => x.PrincipalEntityType.ClrType == typeof(Wallet));
            Assert.All(entity.GetProperties().Where(x => x.ClrType == typeof(decimal)), x => Assert.Equal("decimal(18,2)", x.GetColumnType()));
            Assert.All(entity.GetForeignKeys(), x => Assert.Equal(DeleteBehavior.Restrict, x.DeleteBehavior));
        }
        var intent = db.Model.FindEntityType(typeof(TesoreriaIntentoPago))!;
        Assert.Contains(intent.GetIndexes(), x => x.IsUnique && x.Properties.Count == 1 && x.Properties[0].Name == nameof(TesoreriaIntentoPago.IdOperacion));
        Assert.Contains(intent.GetIndexes(), x => x.IsUnique && x.Properties.Count == 1 && x.Properties[0].Name == nameof(TesoreriaIntentoPago.IdGasto));
        Assert.Contains(intent.GetForeignKeys(), x => x.Properties.Select(p => p.Name).SequenceEqual(new[] { "IdPreparacion", "IdGasto", "IdUsuarioActor" }));
    }

    [Fact]
    public void Dtos_publicos_no_exponen_resolucion_cruda_hash_o_cuenta_configurada()
    {
        var responseTypes = new[] { typeof(TesoreriaPresupuestoResponse), typeof(TesoreriaPresupuestoRevisionResponse),
            typeof(TesoreriaGastoResponse), typeof(TesoreriaDestinoResponse), typeof(TesoreriaIntentoResponse) };
        foreach (var type in responseTypes)
            Assert.DoesNotContain(type.GetProperties(), p => p.Name is "PassportResolutionId" or "PassportPaymentId" or "RequestHash" or "AccountId" or "Pin");
        var serialized = JsonSerializer.Serialize(new TesoreriaPresupuesto());
        Assert.DoesNotContain("Wallet", serialized);
    }

    [Fact]
    public void Resultado_sin_identidad_bancaria_se_distingue_de_un_pago_consultable_y_fechas_SQL_son_UTC()
    {
        var sqlTime = new DateTime(2026, 1, 2, 12, 0, 0, DateTimeKind.Unspecified);
        var row = new TesoreriaIntentoPago { FechaCreacion = sqlTime, FechaFinalizacion = sqlTime };
        var dto = TesoreriaRegistroStore.IntentoResponse(row);
        Assert.Null(dto.PaymentIdFingerprint);
        Assert.Equal(DateTimeKind.Utc, dto.FechaCreacion.Kind);
        Assert.Equal(DateTimeKind.Utc, dto.FechaFinalizacion!.Value.Kind);
        Assert.Null(dto.FechaEnvioPassport);
        row.PassportPaymentId = "10000000-0000-4000-8000-000000000099";
        Assert.Equal(12, TesoreriaRegistroStore.IntentoResponse(row).PaymentIdFingerprint!.Length);
    }
}
