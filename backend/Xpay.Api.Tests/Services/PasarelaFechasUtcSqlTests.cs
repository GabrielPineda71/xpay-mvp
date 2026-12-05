using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class PasarelaFechasUtcSqlTests
{
    [Fact]
    public async Task Fechas_persistidas_salidas_JSON_con_Z_conservan_el_instante_sin_desplazar_ticks()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var initial=await f.CrearAsync();var inbox=await f.InboxAsync(initial.IdPublico);
        await using(var apply=f.Abrir())Assert.True(await f.Aplicacion(apply).ProcesarInboxAsync(inbox.IdInbox));
        Guid fijoId;
        await using(var create=f.Abrir())
            fijoId=(await f.Core(create).CrearQrFijoAsync(f.Scope,new("Fechas UTC",f.Sede),Guid.NewGuid())).IdPublico;
        // A fresh context proves the output is built after database materialization.
        await using var db=f.Abrir();var core=f.Core(db);
        var cobro=await core.ObtenerAsync(f.Scope,initial.IdPublico);Assert.NotNull(cobro);Assert.NotNull(cobro.Pago);
        var publico=await core.PublicoAsync(new Uri(initial.CheckoutUrl).Segments.Last());Assert.NotNull(publico);Assert.NotNull(publico.Pago);
        var fijo=(await core.ListarQrsFijosAsync(f.Scope)).Single(x=>x.IdPublico==fijoId);
        var ingreso=(await core.IngresosAsync(f.Scope)).Single(x=>x.IdCobroPublico==initial.IdPublico);
        var creado=await db.Database.SqlQueryRaw<DateTime>("SELECT creado_utc AS Value FROM dbo.comercio_pasarela_cobros WHERE id_publico={0}",initial.IdPublico).SingleAsync();
        var vence=await db.Database.SqlQueryRaw<DateTime>("SELECT vence_utc AS Value FROM dbo.comercio_pasarela_cobros WHERE id_publico={0}",initial.IdPublico).SingleAsync();
        var fechaPago=await db.Database.SqlQueryRaw<DateTime>("SELECT fecha AS Value FROM dbo.comercio_pasarela_pagos WHERE id_publico={0}",cobro.Pago.IdPublico).SingleAsync();
        var creadoFijo=await db.Database.SqlQueryRaw<DateTime>("SELECT creado_utc AS Value FROM dbo.comercio_pasarela_qrs_fijos WHERE id_publico={0}",fijoId).SingleAsync();
        var options=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        using var ownJson=JsonDocument.Parse(JsonSerializer.Serialize(cobro,options));
        using var publicJson=JsonDocument.Parse(JsonSerializer.Serialize(publico,options));
        using var fijoJson=JsonDocument.Parse(JsonSerializer.Serialize(fijo,options));
        using var ingresoJson=JsonDocument.Parse(JsonSerializer.Serialize(ingreso,options));
        IgualInstante(creado,ownJson.RootElement.GetProperty("creadoUtc"));
        IgualInstante(vence,ownJson.RootElement.GetProperty("venceUtc"));
        IgualInstante(fechaPago,ownJson.RootElement.GetProperty("pago").GetProperty("fecha"));
        IgualInstante(vence,publicJson.RootElement.GetProperty("venceUtc"));
        IgualInstante(fechaPago,publicJson.RootElement.GetProperty("pago").GetProperty("fecha"));
        IgualInstante(creadoFijo,fijoJson.RootElement.GetProperty("creadoUtc"));
        IgualInstante(fechaPago,ingresoJson.RootElement.GetProperty("fecha"));
    }
    private static void IgualInstante(DateTime persisted,JsonElement json)
    {
        var text=json.GetString();Assert.NotNull(text);Assert.EndsWith("Z",text,StringComparison.Ordinal);
        Assert.Equal(persisted.Ticks,DateTimeOffset.Parse(text,CultureInfo.InvariantCulture).UtcDateTime.Ticks);
    }
}
