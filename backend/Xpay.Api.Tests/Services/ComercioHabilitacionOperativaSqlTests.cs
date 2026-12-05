using Microsoft.EntityFrameworkCore;
using System.Data.Common;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Real transactions in the already guarded loopback CI database, synthetic fixtures only.
// No provider, HTTP client, real identity, credentials or production connection is constructed.
[Collection("SqlIntegration")]
public sealed class ComercioHabilitacionOperativaSqlTests
{
    [Fact]public async Task Status_is_readonly_and_does_not_create_a_merchant_wallet_audit_or_permissions()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        await using var db=f.ServiceDb();var result=await new ComercioHabilitacionOperativaService(db).ConsultarAsync(f.Ally,f.Actor);
        Assert.False(result.Habilitado);Assert.Null(result.IdComercio);Assert.Null(result.IdWallet);Assert.False(result.Creado);
        Assert.Equal(0,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());await f.AssertIdentityUnchanged();
    }
    [Fact]public async Task Explicit_manual_creation_atomically_creates_zero_wallet_and_link_with_one_audit_even_with_financial_pause()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        await using var db=f.ServiceDb();var result=await f.Enable(db);Assert.True(result.Habilitado);Assert.True(result.Creado);
        await using var read=f.Open();var ally=await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally);
        var merchant=await read.Comercios.SingleAsync(c=>c.IdComercio==result.IdComercio);var wallet=await read.Wallets.SingleAsync(w=>w.IdWallet==result.IdWallet);
        var balance=await read.WalletSaldos.SingleAsync(s=>s.IdWallet==result.IdWallet);
        Assert.Equal(merchant.IdComercio,ally.IdComercioExistente);Assert.Equal(wallet.IdWallet,merchant.IdWalletComercio);Assert.Equal(f.Unit,merchant.IdUnidadNegocio);
        Assert.Equal(merchant.IdComercio,wallet.IdComercio);Assert.Null(wallet.IdPersona);Assert.Equal("COMERCIO",wallet.TipoWallet);
        Assert.Equal((0m,0m,0m,0m),(balance.SaldoDisponible,balance.SaldoRetenido,balance.SaldoTransito,balance.SaldoContingencia));
        Assert.Empty(await read.WalletMovimientos.Where(m=>m.IdWallet==wallet.IdWallet).ToListAsync());
        Assert.Empty(await read.LedgerTransacciones.Where(t=>t.CreadoPor==f.Actor).ToListAsync());
        Assert.Equal(1,await f.AuditCount());await f.AssertIdentityUnchanged();
    }
    [Fact]public async Task Lost_response_retry_returns_existing_verified_link_without_resetting_any_balance_or_audit()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        HabilitacionOperativaComercioResponse first;await using(var db=f.ServiceDb())first=await f.Enable(db);
        await using(var setup=f.Open())await setup.WalletSaldos.Where(s=>s.IdWallet==first.IdWallet).ExecuteUpdateAsync(s=>s
            .SetProperty(x=>x.SaldoDisponible,321m).SetProperty(x=>x.SaldoRetenido,12m).SetProperty(x=>x.SaldoTransito,34m).SetProperty(x=>x.SaldoContingencia,56m));
        DateTime updated;await using(var read=f.Open())updated=(await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).UpdatedAt!.Value;
        await using(var db=f.ServiceDb())
        {var second=await f.Enable(db);Assert.False(second.Creado);Assert.Equal(first.IdWallet,second.IdWallet);Assert.Equal(first.IdComercio,second.IdComercio);
         var status=await new ComercioHabilitacionOperativaService(db).ConsultarAsync(f.Ally,f.Actor);Assert.True(status.Habilitado);}
        await using(var read=f.Open())
        {var balance=await read.WalletSaldos.SingleAsync(s=>s.IdWallet==first.IdWallet);Assert.Equal((321m,12m,34m,56m),(balance.SaldoDisponible,balance.SaldoRetenido,balance.SaldoTransito,balance.SaldoContingencia));Assert.Equal(updated,(await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).UpdatedAt);}
        Assert.Equal(1,await f.MerchantCount());Assert.Equal(1,await f.AuditCount());
    }
    [Fact]public async Task Concurrent_clicks_on_same_ally_commit_only_one_merchant_wallet_and_audit()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        var results=await Task.WhenAll(Enumerable.Range(0,2).Select(async _=>{await using var db=f.ServiceDb();return await f.Enable(db);}));
        Assert.Single(results,r=>r.Creado);Assert.Single(results.Select(r=>r.IdWallet).Distinct());Assert.Single(results.Select(r=>r.IdComercio).Distinct());
        Assert.Equal(1,await f.MerchantCount());Assert.Equal(1,await f.AuditCount());
    }
    [Fact]public async Task Existing_same_NIT_different_format_without_link_is_never_adopted_or_changed()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        await using(var setup=f.Open())
        {var merchant=new Comercio{IdUnidadNegocio=f.Unit,NombreComercial=f.Name+"-existing",Nit=f.FormattedNit,Estado="ACTIVO",FechaCreacion=DateTime.UtcNow};setup.Comercios.Add(merchant);await setup.SaveChangesAsync();}
        await using(var db=f.ServiceDb())
        {await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));await Assert.ThrowsAsync<InvalidOperationException>(()=>new ComercioHabilitacionOperativaService(db).ConsultarAsync(f.Ally,f.Actor));}
        Assert.Equal(1,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());
        await using var check=f.Open();Assert.Null((await check.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).IdComercioExistente);
    }
    [Fact]public async Task Two_commercial_files_with_formatted_equivalent_NIT_are_rejected_without_creating_operational_records()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);await f.SecondAlly(f.FormattedNit);
        await using var db=f.ServiceDb();await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));
        Assert.Equal(0,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());
    }
    [Fact]public async Task Inactive_expired_future_or_incomplete_agreement_cannot_be_enabled()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        var today=DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow));
        foreach(var state in new[]{"BORRADOR","INACTIVO","ACTIVO"})
        {
            await using(var setup=f.Open())await setup.ComerciosAliados.Where(a=>a.IdComercioAliado==f.Ally).ExecuteUpdateAsync(s=>s.SetProperty(a=>a.Estado,state).SetProperty(a=>a.FechaInicioConvenio,(DateOnly?)today.AddDays(-10)).SetProperty(a=>a.FechaFinConvenio,(DateOnly?)today.AddDays(-1)));
            await using var db=f.ServiceDb();await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));
        }
        await using(var setup=f.Open())await setup.ComerciosAliados.Where(a=>a.IdComercioAliado==f.Ally).ExecuteUpdateAsync(s=>s.SetProperty(a=>a.Estado,"ACTIVO").SetProperty(a=>a.FechaInicioConvenio,(DateOnly?)today.AddDays(1)).SetProperty(a=>a.FechaFinConvenio,(DateOnly?)today.AddDays(5)));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));
        await using(var setup=f.Open())await setup.ComerciosAliados.Where(a=>a.IdComercioAliado==f.Ally).ExecuteUpdateAsync(s=>s.SetProperty(a=>a.FechaInicioConvenio,(DateOnly?)null));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));
        Assert.Equal(0,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());
    }
    [Fact]public async Task Revoked_current_admin_role_and_mixed_accounting_role_are_denied_regardless_of_old_admin_claims()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        await using(var setup=f.Open())await setup.UsuarioRoles.Where(r=>r.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Estado,"INACTIVO"));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Enable(db));
        await using(var setup=f.Open())
        {await setup.UsuarioRoles.Where(r=>r.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(r=>r.Estado,"ACTIVO"));var role=await setup.Roles.Where(r=>r.Codigo=="CONSULTA_CONTABLE_XPAY").Select(r=>r.IdRol).SingleAsync();setup.UsuarioRoles.Add(new(){IdUsuario=f.Actor,IdRol=role,Estado="ACTIVO",FechaAsignacion=DateTime.UtcNow});await setup.SaveChangesAsync();}
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Enable(db));
        Assert.Equal(0,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());
    }
    [Fact]public async Task Blocked_inactive_or_password_change_actor_cannot_operate()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        await using(var setup=f.Open())await setup.Usuarios.Where(u=>u.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.FechaBloqueo,(DateTime?)DateTime.UtcNow));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Enable(db));
        await using(var setup=f.Open())await setup.Usuarios.Where(u=>u.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.FechaBloqueo,(DateTime?)null).SetProperty(u=>u.Estado,"INACTIVO"));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Enable(db));
        await using(var setup=f.Open())await setup.Usuarios.Where(u=>u.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.Estado,"ACTIVO").SetProperty(u=>u.RequiereCambioClave,true));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Enable(db));
        Assert.Equal(0,await f.MerchantCount());
    }
    [Fact]public async Task Inconsistent_existing_wallet_is_not_repaired_and_its_balance_is_preserved()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);HabilitacionOperativaComercioResponse linked;
        await using(var db=f.ServiceDb())linked=await f.Enable(db);
        await using(var setup=f.Open())
        {await setup.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.SaldoDisponible,77m));await setup.Wallets.Where(w=>w.IdWallet==linked.IdWallet).ExecuteUpdateAsync(s=>s.SetProperty(w=>w.TipoWallet,"PERSONA").SetProperty(w=>w.IdPersona,(long?)f.Person));}
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));
        await using var read=f.Open();Assert.Equal(77m,await read.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).Select(s=>s.SaldoDisponible).SingleAsync());Assert.Equal(1,await f.AuditCount());
    }
    [Fact]public async Task Crash_after_wallet_SQL_write_before_commit_rolls_back_everything_then_retry_can_create_once()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        await using(var db=f.ServiceDb(new FailAfterWalletWrite()))await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Enable(db));
        Assert.Equal(0,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());
        await using(var read=f.Open())Assert.Null((await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).IdComercioExistente);
        await using(var db=f.ServiceDb())Assert.True((await f.Enable(db)).Creado);Assert.Equal(1,await f.MerchantCount());Assert.Equal(1,await f.AuditCount());
    }
    [Fact]public async Task Inactive_business_unit_is_rejected_before_any_provisioning_transaction_and_catalog_change_is_rolled_back()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);await using var db=f.ServiceDb();
        await using(var tx=await db.Database.BeginTransactionAsync())
        {await db.Database.ExecuteSqlRawAsync("UPDATE dbo.unidades_negocio SET estado='INACTIVA' WHERE id_unidad_negocio={0}",f.Unit);await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Enable(db));await tx.RollbackAsync();}
        Assert.Equal(0,await f.MerchantCount());Assert.Equal(0,await f.AuditCount());
    }

    [Fact]public async Task Legacy_link_cannot_replace_a_manually_enabled_merchant_or_reset_its_balance()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        HabilitacionOperativaComercioResponse linked;await using(var db=f.ServiceDb())linked=await f.Enable(db);
        var other=await f.OtherMerchant();
        await using(var setup=f.Open())await setup.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.SaldoDisponible,123m));
        await using(var db=f.ServiceDb())await Assert.ThrowsAsync<VinculacionOperativaConflictoException>(()=>
            new ComercioDisponibilidadService(db,NullLogger<ComercioDisponibilidadService>.Instance).VincularComercioOperativoAsync(f.Ally,other,f.Actor));
        await using var read=f.Open();Assert.Equal(linked.IdComercio,(await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).IdComercioExistente);
        Assert.Equal(123m,await read.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).Select(s=>s.SaldoDisponible).SingleAsync());Assert.Equal(1,await f.AuditCount());
    }
    [Fact]public async Task Legacy_read_of_null_cannot_overwrite_a_new_link_committed_before_its_conditional_update()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);var other=await f.OtherMerchant();
        var barrier=new PauseLegacyUpdate();await using var stale=f.ServiceDb(barrier);
        var pending=new ComercioDisponibilidadService(stale,NullLogger<ComercioDisponibilidadService>.Instance).VincularComercioOperativoAsync(f.Ally,other,f.Actor);
        await barrier.Reached.Task.WaitAsync(TimeSpan.FromSeconds(10));
        HabilitacionOperativaComercioResponse linked;
        try
        {
            await using(var fresh=f.ServiceDb())linked=await f.Enable(fresh);
            await using(var setup=f.Open())await setup.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.SaldoDisponible,88m));
        }
        finally{barrier.Release.TrySetResult(true);}
        await Assert.ThrowsAsync<VinculacionOperativaConflictoException>(()=>pending);
        await using var read=f.Open();Assert.Equal(linked.IdComercio,(await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).IdComercioExistente);
        Assert.Equal(88m,await read.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).Select(s=>s.SaldoDisponible).SingleAsync());Assert.Equal(1,await f.AuditCount());
    }

    [Fact]public async Task General_PUT_cannot_change_operational_link_or_balance_and_same_id_is_only_a_noop()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        HabilitacionOperativaComercioResponse linked;await using(var db=f.ServiceDb())linked=await f.Enable(db);var other=await f.OtherMerchant();
        await using(var setup=f.Open())await setup.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.SaldoDisponible,93m));
        await using(var db=f.ServiceDb())
        {
            var service=f.Legacy(db);
            await Assert.ThrowsAsync<VinculacionOperativaConflictoException>(()=>service.ActualizarAsync(f.Ally,new(){IdComercioExistente=other,NombreComercial="MUST NOT PERSIST"},f.Actor));
            Assert.DoesNotContain(db.ChangeTracker.Entries(),e=>e.State==EntityState.Modified);
            await service.ActualizarAsync(f.Ally,new(){IdComercioExistente=linked.IdComercio},f.Actor);
        }
        await using var read=f.Open();var ally=await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally);
        Assert.Equal(linked.IdComercio,ally.IdComercioExistente);Assert.Equal(f.Name,ally.NombreComercial);
        Assert.Equal(93m,await read.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).Select(s=>s.SaldoDisponible).SingleAsync());Assert.Equal(1,await f.AuditCount());
    }
    [Fact]public async Task General_create_cannot_prelink_an_operational_merchant_or_create_extra_wallets_permissions_or_funds()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;await using var f=await Fixture.Start(cs);
        HabilitacionOperativaComercioResponse linked;await using(var db=f.ServiceDb())linked=await f.Enable(db);
        await using(var setup=f.Open())await setup.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.SaldoDisponible,61m));
        await using(var db=f.ServiceDb())
        {
            var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Legacy(db).CrearAsync(new(){Nit="77"+f.Nit,RazonSocial="SINTETICO",NombreComercial=f.Name+"-prelink",TipoPersona="JURIDICA",Estado="ACTIVO",IdComercioExistente=linked.IdComercio},f.Actor));
            Assert.Contains("sin vínculo",error.Message);Assert.DoesNotContain(db.ChangeTracker.Entries(),e=>e.State==EntityState.Added);
        }
        await using var read=f.Open();Assert.Equal(1,await read.ComerciosAliados.CountAsync(a=>a.NombreComercial.StartsWith(f.Name)));
        Assert.Equal(linked.IdComercio,(await read.ComerciosAliados.SingleAsync(a=>a.IdComercioAliado==f.Ally)).IdComercioExistente);
        Assert.Equal(61m,await read.WalletSaldos.Where(s=>s.IdWallet==linked.IdWallet).Select(s=>s.SaldoDisponible).SingleAsync());Assert.Equal(1,await f.AuditCount());await f.AssertIdentityUnchanged();
    }

    private sealed class Fixture(string cs):IAsyncDisposable
    {
        private readonly string uploadRoot=Path.Combine(Path.GetTempPath(),"xpay_habilitacion_"+Guid.NewGuid().ToString("N"));
        internal ComercioAliadoService Legacy(XpayDbContext db)=>new(db,NullLogger<ComercioAliadoService>.Instance,new FixtureEnvironment(uploadRoot));
        internal long Actor,Person,Ally,Unit;internal readonly string Suffix=Guid.NewGuid().ToString("N")[..12];
        internal string Name=>"HAB_"+Suffix;internal string Nit="";internal string FormattedNit=>Nit[..3]+"."+Nit[3..6]+"."+Nit[6..9]+"-"+Nit[9..];private readonly List<long> allies=[];
        internal XpayDbContext Open(params IInterceptor[] interceptors)=>new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).AddInterceptors(interceptors).Options);
        internal XpayDbContext ServiceDb(params IInterceptor[] extras)=>Open([new BloqueoFinancieroInterceptor(ControlesFinancierosPrueba.CerradoEnProduccion()),..extras]);
        internal Task<HabilitacionOperativaComercioResponse> Enable(XpayDbContext db)=>new ComercioHabilitacionOperativaService(db).HabilitarAsync(Ally,Actor);
        internal static async Task<Fixture> Start(string cs)
        {
            var f=new Fixture(cs);f.Nit=System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000000,999999999).ToString()+"1";
            await using var db=f.Open();f.Unit=await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA'").SingleAsync();
            var person=new Persona{IdUnidadNegocio=f.Unit,TipoDocumento="CC",NumeroDocumento="HAB-"+f.Suffix,PrimerNombre="SINTETICO",PrimerApellido="HABILITACION",Celular="3000000000",Estado="ACTIVA",FechaCreacion=DateTime.UtcNow};db.Personas.Add(person);await db.SaveChangesAsync();f.Person=person.IdPersona;
            var user=new Usuario{IdPersona=f.Person,NombreUsuario="hab_admin_"+f.Suffix,PasswordHash="synthetic-not-a-login",Estado="ACTIVO",FechaCreacion=DateTime.UtcNow};db.Usuarios.Add(user);await db.SaveChangesAsync();f.Actor=user.IdUsuario;
            var role=await db.Roles.Where(r=>r.Codigo=="ADMIN_XPAY"&&r.Estado=="ACTIVO").Select(r=>r.IdRol).SingleAsync();db.UsuarioRoles.Add(new(){IdUsuario=f.Actor,IdRol=role,Estado="ACTIVO",FechaAsignacion=DateTime.UtcNow});await db.SaveChangesAsync();
            f.Ally=await f.SecondAlly(f.Nit);return f;
        }
        internal async Task<long> SecondAlly(string nit)
        {await using var db=Open();var today=DateOnly.FromDateTime(ColombiaTime.DesdeUtc(DateTime.UtcNow));var a=new ComercioAliado{Nit=nit,NombreComercial=Name,RazonSocial="Comercio sintético de habilitación",TipoPersona="JURIDICA",Estado="ACTIVO",FechaInicioConvenio=today.AddDays(-3),FechaFinConvenio=today.AddDays(10),CreatedAt=DateTime.UtcNow,FechaSolicitud=DateTime.UtcNow,CreatedByUsuario=Actor};db.ComerciosAliados.Add(a);await db.SaveChangesAsync();allies.Add(a.IdComercioAliado);return a.IdComercioAliado;}
        internal async Task<long> OtherMerchant()
        {await using var db=Open();var c=new Comercio{IdUnidadNegocio=Unit,NombreComercial=Name+"-other",Nit="88"+Nit,Estado="ACTIVO",FechaCreacion=DateTime.UtcNow};db.Comercios.Add(c);await db.SaveChangesAsync();return c.IdComercio;}
        internal async Task<int> MerchantCount(){await using var db=Open();return await db.Comercios.CountAsync(c=>c.NombreComercial.StartsWith(Name));}
        internal async Task<int> AuditCount(){await using var db=Open();return await db.Auditorias.CountAsync(a=>a.IdUsuario==Actor&&a.Accion==ComercioHabilitacionOperativaService.AuditAction);}
        internal async Task AssertIdentityUnchanged(){await using var db=Open();var user=await db.Usuarios.SingleAsync(u=>u.IdUsuario==Actor);Assert.Equal("NO_INICIADO",user.EstadoKycActual);Assert.Equal(0,user.VersionSeguridad);Assert.Equal(1,await db.UsuarioRoles.CountAsync(r=>r.IdUsuario==Actor));Assert.Empty(await db.CarteraCuposOrdinarios.Where(c=>c.IdUsuario==Actor).ToListAsync());}
        public async ValueTask DisposeAsync()
        {
            await using var db=Open();var merchants=await db.Comercios.Where(c=>c.NombreComercial.StartsWith(Name)).Select(c=>c.IdComercio).ToListAsync();var wallets=await db.Wallets.Where(w=>w.IdComercio.HasValue&&merchants.Contains(w.IdComercio.Value)).Select(w=>w.IdWallet).ToListAsync();
            await db.Auditorias.Where(a=>a.IdUsuario==Actor).ExecuteDeleteAsync();await db.ComerciosAliados.Where(a=>allies.Contains(a.IdComercioAliado)).ExecuteUpdateAsync(s=>s.SetProperty(a=>a.IdComercioExistente,(long?)null));
            await db.Comercios.Where(c=>merchants.Contains(c.IdComercio)).ExecuteUpdateAsync(s=>s.SetProperty(c=>c.IdWalletComercio,(long?)null));
            await db.WalletSaldos.Where(s=>wallets.Contains(s.IdWallet)).ExecuteDeleteAsync();await db.Wallets.Where(w=>wallets.Contains(w.IdWallet)).ExecuteDeleteAsync();await db.Comercios.Where(c=>merchants.Contains(c.IdComercio)).ExecuteDeleteAsync();
            await db.ComerciosAliados.Where(a=>allies.Contains(a.IdComercioAliado)).ExecuteDeleteAsync();await db.UsuarioRoles.Where(r=>r.IdUsuario==Actor).ExecuteDeleteAsync();await db.Usuarios.Where(u=>u.IdUsuario==Actor).ExecuteDeleteAsync();await db.Personas.Where(p=>p.IdPersona==Person).ExecuteDeleteAsync();
            if(Directory.Exists(uploadRoot))Directory.Delete(uploadRoot,true);
        }
    }
    private sealed class FixtureEnvironment(string root):IWebHostEnvironment
    {
        public string EnvironmentName{get;set;}="Test";public string ApplicationName{get;set;}="HabilitacionSynthetic";
        public string ContentRootPath{get;set;}=root;public string WebRootPath{get;set;}=root;
        public IFileProvider ContentRootFileProvider{get;set;}=new NullFileProvider();public IFileProvider WebRootFileProvider{get;set;}=new NullFileProvider();
    }
    private sealed class PauseLegacyUpdate:DbCommandInterceptor
    {
        internal TaskCompletionSource<bool> Reached=new(TaskCreationOptions.RunContinuationsAsynchronously),Release=new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand c,CommandEventData e,InterceptionResult<int> result,CancellationToken ct=default)
        {
            if(c.CommandText.Contains("UPDATE",StringComparison.OrdinalIgnoreCase)&&c.CommandText.Contains("comercios_aliados",StringComparison.OrdinalIgnoreCase)
                &&c.CommandText.Contains("id_comercio_existente",StringComparison.OrdinalIgnoreCase))
            {Reached.TrySetResult(true);await Release.Task.WaitAsync(TimeSpan.FromSeconds(10),ct);}
            return result;
        }
    }
    private sealed class FailAfterWalletWrite:SaveChangesInterceptor
    {public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData e,int result,CancellationToken ct=default)
     {if(e.Context?.ChangeTracker.Entries<Wallet>().Any()==true)throw new InvalidOperationException("Synthetic crash after SQL wallet row, before commit.");return ValueTask.FromResult(result);}}
}
