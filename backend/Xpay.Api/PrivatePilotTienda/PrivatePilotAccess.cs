using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Authorization;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Services;

namespace Xpay.Api.PrivatePilotTienda;

public sealed record PrivatePilotActor(long UserId,long Merchant,string MerchantName,int SecurityVersion,Guid RunId,long IdEstablecimiento=0,string NombreEstablecimiento="");
public interface IPrivatePilotAccess
{
    Task<PrivatePilotActor> RequireAsync(ClaimsPrincipal principal,bool cookie,CancellationToken ct);
}

// No role creation, fake identity or administrative shortcut. Every cookie use checks the current DB.
public sealed class PrivatePilotAccess(PrivatePilotPolicy policy,XpayDbContext db,PasarelaIntegracionService integrations):IPrivatePilotAccess
{
    public async Task<PrivatePilotActor> RequireAsync(ClaimsPrincipal principal,bool cookie,CancellationToken ct)
    {
        var config=policy.Require();
        if(principal.Identity?.IsAuthenticated!=true||!ValidadorVersionSeguridad.TryLeerClaims(principal,out var uid,out var version)
            ||uid!=config.Operator||!await ValidadorVersionSeguridad.EsVigenteAsync(db,uid,version,ct))throw new UnauthorizedAccessException();
        if(cookie&&(config.InlineDemo||principal.Identity.AuthenticationType!=PrivatePilotPolicy.Scheme
            ||!Exactly(principal,"pilot_run",config.RunId.ToString("D"))
            ||!Exactly(principal,"pilot_integration",config.Integration.ToString("D"))
            ||!Exactly(principal,"pilot_merchant",config.Merchant.ToString(CultureInfo.InvariantCulture))))throw new UnauthorizedAccessException();
        var scope=await integrations.RequireAdminAsync(uid,ct);
        if(scope.IdComercioExistente!=config.Merchant||scope.RolComercio!="ADMIN_COMERCIO")throw new UnauthorizedAccessException();
        var name=await db.Comercios.AsNoTracking().Where(x=>x.IdComercio==config.Merchant).Select(x=>x.NombreComercial).SingleAsync(ct);
        if(!config.InlineDemo)return new(uid,config.Merchant,name,version,config.RunId);
        // The configuration cannot send a merchant order with another integration's key.
        // Read only the approved binding; no personal identity or Wallet is created.
        var bound=await (from i in db.PasarelaIntegraciones.AsNoTracking()
            join e in db.ComercioEstablecimientos.AsNoTracking() on i.IdEstablecimiento equals (long?)e.IdEstablecimiento
            where i.IdPublico==config.Integration && i.Estado=="ACTIVE" && i.IdActorUsuario==uid
                && i.IdComercio==config.Merchant && i.IdComercioAliado==scope.IdComercioAliado
                && i.TiendaOrigen==PrivatePilotPolicy.StoreFor(config) && i.CallbackPath=="/piloto-tienda/api/xpay/eventos"
                && e.IdComercioAliado==scope.IdComercioAliado && e.Estado=="ACTIVO"
                && i.ApiKeyHash==PasarelaIntegracionService.HashKey(config.ApiKey)
            select new {e.IdEstablecimiento,e.NombreEstablecimiento}).SingleOrDefaultAsync(ct);
        if(bound is null)throw new UnauthorizedAccessException();
        return new(uid,config.Merchant,name,version,config.RunId,bound.IdEstablecimiento,bound.NombreEstablecimiento);
    }
    private static bool Exactly(ClaimsPrincipal p,string name,string expected)
    {var claims=p.FindAll(name).Take(2).ToArray();return claims.Length==1&&claims[0].Value==expected;}
    public static ClaimsPrincipal CookiePrincipal(PrivatePilotActor actor,PrivatePilotConfig config)=>new(new ClaimsIdentity(new[]
    {
        new Claim("idUsuario",actor.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(ClaimTypes.NameIdentifier,actor.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(VersionSeguridadUsuario.Claim,actor.SecurityVersion.ToString(CultureInfo.InvariantCulture)),
        new Claim(ClaimTypes.Role,"COMERCIO"),new Claim("pilot_run",actor.RunId.ToString("D")),
        new Claim("pilot_integration",config.Integration.ToString("D")),
        new Claim("pilot_merchant",actor.Merchant.ToString(CultureInfo.InvariantCulture))
    },PrivatePilotPolicy.Scheme));
}

public sealed class PrivatePilotCookieEvents(IPrivatePilotAccess access):CookieAuthenticationEvents
{
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        try {await access.RequireAsync(context.Principal!,true,context.HttpContext.RequestAborted);}
        catch(Exception ex)when(ex is UnauthorizedAccessException or PrivatePilotUnavailableException)
        {context.RejectPrincipal();await context.HttpContext.SignOutAsync(PrivatePilotPolicy.Scheme);}
    }
    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {context.Response.StatusCode=401;return Task.CompletedTask;}
    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {context.Response.StatusCode=403;return Task.CompletedTask;}
}
