using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class ComercioTarifaConfiguracionSqlTests
{
    private static GuardarComercioTarifaRequest Request(long? expected, decimal fixedValue=100,
        bool inherit=false) => new()
    {
        VersionEsperada=expected,HeredarGeneral=inherit,TipoTarifa="FIJO",ValorFijo=fixedValue,
        Porcentaje=0,ModoIva="ADICIONAL",PorcentajeIva=19,
    };
    private static async Task<long> AdminAsync(PasarelaSqlFixture f)
    {
        // The platform administrator and the typed business operator are
        // separate identities, just as they must be in the application.
        if(f.UsuarioXpay==0)await f.HacerOperadorTipadoAsync();
        Assert.True(f.UsuarioXpay>0);Assert.NotEqual(f.Usuario,f.UsuarioXpay);
        return f.UsuarioXpay;
    }
    [Fact]
    public async Task Guardar_versiona_solo_hacia_adelante_y_no_reescribe_snapshot_anterior()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var admin=await AdminAsync(f);
        var cobro=await f.CrearAsync();
        await using var db=f.Abrir();var svc=new ComercioTarifaService(db);
        var before=await svc.ObtenerAsync(admin,f.Aliado);var old=before.Propia!;
        var cobroId=await db.PasarelaCobros.Where(c=>c.IdPublico==cobro.IdPublico).Select(c=>c.IdCobro).SingleAsync();
        var quoteBefore=await db.PasarelaTarifasAplicadas.AsNoTracking().SingleAsync(q=>q.IdCobro==cobroId);
        var after=await svc.GuardarAsync(admin,f.Aliado,Request(before.VersionScope));
        Assert.NotEqual(old.IdVersion,after.VersionScope);Assert.Equal(100m,after.Efectiva!.ValorFijo);
        var merchantRoles=await (from ur in db.UsuarioRoles join r in db.Roles on ur.IdRol equals r.IdRol
            where ur.IdUsuario==f.Usuario&&ur.Estado=="ACTIVO"&&r.Estado=="ACTIVO" select r.Codigo).ToListAsync();
        var platformRoles=await (from ur in db.UsuarioRoles join r in db.Roles on ur.IdRol equals r.IdRol
            where ur.IdUsuario==admin&&ur.Estado=="ACTIVO"&&r.Estado=="ACTIVO" select r.Codigo).ToListAsync();
        Assert.Contains("COMERCIO",merchantRoles);Assert.DoesNotContain("ADMIN_XPAY",merchantRoles);
        Assert.Contains("ADMIN_XPAY",platformRoles);Assert.DoesNotContain("COMERCIO",platformRoles);
        var merchantScope=await f.Core(db).ResolverScopeAsync(f.Usuario);
        Assert.Equal(f.Aliado,merchantScope.IdComercioAliado);Assert.Equal(f.Comercio,merchantScope.IdComercioExistente);
        Assert.Equal(f.Usuario,merchantScope.IdUsuario);
        var oldRow=await db.ComercioTarifaVersiones.AsNoTracking().SingleAsync(v=>v.IdVersion==old.IdVersion);
        Assert.Equal(0m,oldRow.ValorFijo);Assert.Equal(after.Propia!.VigenteDesdeUtc,oldRow.VigenteHastaUtc);
        var quote=await db.PasarelaTarifasAplicadas.AsNoTracking().SingleAsync(v=>v.IdTarifaAplicada==quoteBefore.IdTarifaAplicada);
        Assert.Equal(quoteBefore.IdVersion,quote.IdVersion);Assert.Equal(quoteBefore.Neto,quote.Neto);Assert.Equal(0m,quote.Comision);
        await using var tx=await db.Database.BeginTransactionAsync();
        var historical=await svc.ResolverAsync(f.Aliado,f.Unidad,old.VigenteDesdeUtc,false);
        Assert.Equal(old.IdVersion,historical.IdVersion);Assert.Equal(0m,historical.Formula.ValorFijo);
        await tx.RollbackAsync();Assert.Single(f.QrFake.Requests);
    }
    [Fact]
    public async Task Version_obsoleta_rechaza_sin_cerrar_tarifa_actual_ni_agregar_auditoria()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var admin=await AdminAsync(f);
        await using var db=f.Abrir();var svc=new ComercioTarifaService(db);
        var initial=await svc.ObtenerAsync(admin,f.Aliado);
        var saved=await svc.GuardarAsync(admin,f.Aliado,Request(initial.VersionScope));
        var versions=await db.ComercioTarifaVersiones.CountAsync();var audits=await db.Auditorias.CountAsync();
        await Assert.ThrowsAsync<ComercioTarifaConflictoException>(()=>svc.GuardarAsync(admin,f.Aliado,Request(initial.VersionScope,200)));
        Assert.Equal(versions,await db.ComercioTarifaVersiones.CountAsync());Assert.Equal(audits,await db.Auditorias.CountAsync());
        Assert.Equal(saved.VersionScope,(await svc.ObtenerAsync(admin,f.Aliado)).VersionScope);
    }
    [Fact]
    public async Task Dos_administraciones_con_misma_version_producen_una_sola_version_nueva()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var admin=await AdminAsync(f);
        long? original;await using(var db=f.Abrir())original=(await new ComercioTarifaService(db).ObtenerAsync(admin,f.Aliado)).VersionScope;
        var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Save(decimal fee)
        {
            await start.Task;await using var db=f.Abrir();
            try{await new ComercioTarifaService(db).GuardarAsync(admin,f.Aliado,Request(original,fee));return true;}
            catch(ComercioTarifaConflictoException){return false;}
        }
        var a=Save(100);var b=Save(200);start.SetResult();var result=await Task.WhenAll(a,b).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(result,x=>x);
        await using var verify=f.Abrir();Assert.Equal(2,await verify.ComercioTarifaVersiones.CountAsync(v=>v.IdComercioAliado==f.Aliado));
        Assert.Single(await verify.ComercioTarifaVersiones.Where(v=>v.IdComercioAliado==f.Aliado&&v.VigenteHastaUtc==null).ToListAsync());
    }
    [Theory]
    [InlineData("contable")] [InlineData("usuario_inactivo")] [InlineData("persona_inactiva")] [InlineData("rol_revocado")]
    public async Task Autorizacion_consulta_estado_actual_de_DB_y_no_es_suficiente_el_rol_del_token(string state)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var admin=await AdminAsync(f);
        await using var db=f.Abrir();
        if(state=="contable")
        {
            var role=await db.Roles.Where(r=>r.Codigo=="CONSULTA_CONTABLE_XPAY").Select(r=>r.IdRol).SingleAsync();
            db.UsuarioRoles.Add(new(){IdUsuario=admin,IdRol=role,Estado="ACTIVO",FechaAsignacion=DateTime.UtcNow});await db.SaveChangesAsync();
        }
        if(state=="usuario_inactivo")await db.Usuarios.Where(u=>u.IdUsuario==admin).ExecuteUpdateAsync(x=>x.SetProperty(u=>u.Estado,"INACTIVO"));
        if(state=="persona_inactiva")await db.Personas.Where(p=>p.IdPersona==f.PersonaXpay).ExecuteUpdateAsync(x=>x.SetProperty(p=>p.Estado,"INACTIVA"));
        if(state=="rol_revocado")await db.UsuarioRoles.Where(r=>r.IdUsuario==admin).ExecuteUpdateAsync(x=>x.SetProperty(r=>r.Estado,"INACTIVO"));
        var count=await db.ComercioTarifaVersiones.CountAsync();var audits=await db.Auditorias.CountAsync();var svc=new ComercioTarifaService(db);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>svc.ObtenerAsync(admin,f.Aliado));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>svc.GuardarAsync(admin,f.Aliado,Request(null)));
        Assert.Equal(count,await db.ComercioTarifaVersiones.CountAsync());Assert.Equal(audits,await db.Auditorias.CountAsync());
        Assert.Empty(f.QrFake.Requests);
    }
    [Fact]
    public async Task Simular_no_cambia_version_saldos_auditoria_ni_llama_proveedor()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var admin=await AdminAsync(f);
        await using var db=f.Abrir();var versions=await db.ComercioTarifaVersiones.CountAsync();var audits=await db.Auditorias.CountAsync();
        var result=await new ComercioTarifaService(db).SimularAsync(admin,f.Aliado,new()
        {Monto=5000,HeredarGeneral=false,TipoTarifa="MIXTO",ValorFijo=100,Porcentaje=2,ModoIva="ADICIONAL",PorcentajeIva=19});
        Assert.Equal(4762m,result.Neto);Assert.Equal(versions,await db.ComercioTarifaVersiones.CountAsync());
        Assert.Equal(audits,await db.Auditorias.CountAsync());Assert.Equal(0,await db.WalletSaldos.Where(w=>w.IdWallet==f.Wallet).Select(w=>w.SaldoDisponible).SingleAsync());
        Assert.Empty(f.QrFake.Requests);
    }
    [Fact]
    public async Task Herencia_general_es_dinamica_pero_cada_version_historica_se_conserva()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var admin=await AdminAsync(f);
        await using var db=f.Abrir();var svc=new ComercioTarifaService(db);
        // This category runs only in the isolated QA dataset; never adopts another scope.
        Assert.False(await db.ComercioTarifaVersiones.AnyAsync(v=>v.IdComercioAliado==null));
        try
        {
            var global=await svc.GuardarAsync(admin,null,Request(null,100));
            var own=await svc.ObtenerAsync(admin,f.Aliado);
            Assert.Equal(0m,own.Efectiva!.ValorFijo);Assert.Equal(100m,own.General!.ValorFijo);
            var inherited=await svc.GuardarAsync(admin,f.Aliado,Request(own.VersionScope,0,true));
            Assert.True(inherited.Propia!.HeredarGeneral);Assert.Equal(global.General!.IdVersion,inherited.Efectiva!.IdVersion);
            var changed=await svc.GuardarAsync(admin,null,Request(global.VersionScope,200));
            var fresh=await svc.ObtenerAsync(admin,f.Aliado);Assert.Equal(200m,fresh.Efectiva!.ValorFijo);
            Assert.Equal(inherited.Propia.IdVersion,fresh.VersionScope);
            Assert.Equal(100m,(await db.ComercioTarifaVersiones.AsNoTracking().SingleAsync(v=>v.IdVersion==global.VersionScope)).ValorFijo);
        }
        finally
        {await db.ComercioTarifaVersiones.Where(v=>v.IdComercioAliado==null&&v.CreadoPorUsuario==admin).ExecuteDeleteAsync();}
    }
}
