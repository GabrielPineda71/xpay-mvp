using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
public sealed class PasarelaAccesoNegocioSqlTests
{
    [Fact]
    public async Task Operador_COMERCIO_tipado_confirma_correo_y_cobra_sin_Veriff_documento_ni_Wallet_personal()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();await f.HacerOperadorTipadoAsync();
        var order=await f.CrearAsync();var inbox=await f.InboxAsync(order.IdPublico);
        await using var db=f.Abrir();Assert.True(await f.Aplicacion(db).ProcesarInboxAsync(inbox.IdInbox));
        Assert.Equal(5000m,await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
        Assert.Equal("PAID",await db.PasarelaCobros.Where(x=>x.IdPublico==order.IdPublico).Select(x=>x.Estado).SingleAsync());
        Assert.False(await db.Wallets.AnyAsync(x=>x.IdPersona==f.Persona));Assert.False(await db.KycVerificaciones.AnyAsync(x=>x.IdUsuario==f.Usuario));
        var p=await db.Personas.AsNoTracking().SingleAsync(x=>x.IdPersona==f.Persona);
        Assert.Null(p.NumeroDocumento);Assert.False(p.IdentidadVerificada);
        Assert.Equal("COMERCIO",await(from ur in db.UsuarioRoles join r in db.Roles on ur.IdRol equals r.IdRol
            where ur.IdUsuario==f.Usuario&&ur.Estado=="ACTIVO" select r.Codigo).SingleAsync());
    }

    [Theory]
    [InlineData("correo")]
    [InlineData("vinculo")]
    [InlineData("permiso")]
    [InlineData("rol_mixto")]
    public async Task Cambio_de_correo_vinculo_o_rol_revoca_el_scope_antes_de_otro_cobro(string change)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();await f.HacerOperadorTipadoAsync();
        // Obtain the scope before revocation to exercise the stale-scope boundary.
        await using(var read=f.Abrir())Assert.Equal(f.Comercio,(await f.Core(read).ResolverScopeAsync(f.Usuario)).IdComercioExistente);
        await using(var seed=f.Abrir())
        {
            if(change=="correo")await seed.Usuarios.Where(x=>x.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.EmailVerificado,false));
            else if(change=="vinculo")await seed.ComercioUsuarios.Where(x=>x.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));
            else if(change=="permiso")await seed.AccesosNegocio.Where(x=>x.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));
            else
            {
                var role=await seed.Roles.Where(x=>x.Codigo=="ADMIN_XPAY"&&x.Estado=="ACTIVO").Select(x=>x.IdRol).SingleAsync();
                seed.UsuarioRoles.Add(new UsuarioRol{IdUsuario=f.Usuario,IdRol=role,Estado="ACTIVO",FechaAsignacion=DateTime.UtcNow});await seed.SaveChangesAsync();
            }
        }
        await using var db=f.Abrir();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Core(db).ResolverScopeAsync(f.Usuario));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Core(db).CrearAsync(f.Scope,new(5000,"Scope-revocado",IdEstablecimiento:f.Sede),Guid.NewGuid()));
        Assert.Empty(f.QrFake.Requests);Assert.False(await db.PasarelaCobros.AnyAsync(x=>x.IdComercio==f.Comercio));
        Assert.Equal(0m,await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
    }
}
