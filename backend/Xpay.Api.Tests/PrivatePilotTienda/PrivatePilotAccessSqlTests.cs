using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Authorization;
using Xpay.Api.Models;
using Xpay.Api.PrivatePilotTienda;
using Xpay.Api.Tests.Services;
using Xunit;

namespace Xpay.Api.Tests.PrivatePilotTienda;

[Collection("SqlIntegration")]
public sealed class PrivatePilotAccessSqlTests
{
    [Fact]public async Task Real_membership_agreement_wallet_security_version_and_account_changes_are_revalidated_for_the_cookie()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var values=PrivatePilotPureTests.Settings();values[PrivatePilotPolicy.Prefix+"OPERATOR_ID"]=f.Usuario.ToString();values[PrivatePilotPolicy.Prefix+"MERCHANT_ID"]=f.Comercio.ToString();
        var policy=PrivatePilotPureTests.Policy(values);await using var db=f.Abrir();var access=new PrivatePilotAccess(policy,db,f.Integracion(db));
        var jwt=Principal(f.Usuario,0);var actor=await access.RequireAsync(jwt,false,default);Assert.Equal(f.Comercio,actor.Merchant);
        var cookie=PrivatePilotAccess.CookiePrincipal(actor,policy.Require());Assert.Equal(actor,await access.RequireAsync(cookie,true,default));
        await db.Usuarios.Where(u=>u.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.RequiereCambioClave,true));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>access.RequireAsync(cookie,true,default));
        await db.Usuarios.Where(u=>u.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.RequiereCambioClave,false).SetProperty(u=>u.VersionSeguridad,1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>access.RequireAsync(cookie,true,default));
        actor=await access.RequireAsync(Principal(f.Usuario,1),false,default);cookie=PrivatePilotAccess.CookiePrincipal(actor,policy.Require());
        var role=await db.Roles.Where(r=>r.Codigo==ConsultaContableScope.Rol).Select(r=>r.IdRol).SingleAsync();
        db.UsuarioRoles.Add(new(){IdUsuario=f.Usuario,IdRol=role,Estado="ACTIVO",FechaAsignacion=DateTime.UtcNow});await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>access.RequireAsync(cookie,true,default));
        await db.UsuarioRoles.Where(r=>r.IdUsuario==f.Usuario&&r.IdRol==role).ExecuteDeleteAsync();
        await db.ComercioUsuarios.Where(u=>u.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.RolComercio,"CAJERO"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>access.RequireAsync(cookie,true,default));
        await db.ComercioUsuarios.Where(u=>u.IdUsuario==f.Usuario).ExecuteUpdateAsync(s=>s.SetProperty(u=>u.RolComercio,"ADMIN_COMERCIO"));
        await db.Wallets.Where(w=>w.IdWallet==f.Wallet).ExecuteUpdateAsync(s=>s.SetProperty(w=>w.Estado,"INACTIVA"));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>access.RequireAsync(cookie,true,default));
    }
    private static ClaimsPrincipal Principal(long uid,int version)=>new(new ClaimsIdentity(new[]{new Claim("idUsuario",uid.ToString()),new Claim("vs",version.ToString()),new Claim(ClaimTypes.Role,"COMERCIO")},"Bearer"));
}
