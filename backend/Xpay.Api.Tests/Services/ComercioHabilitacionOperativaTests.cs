using System.Reflection;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class ComercioHabilitacionOperativaTests
{
    [Theory][InlineData("901.234.567-8","9012345678")][InlineData(" 901 234 567 - 8 ","9012345678")][InlineData("9012345678","9012345678")]
    public void Tax_id_format_is_normalized_without_claiming_external_or_check_digit_validation(string input,string expected)=>Assert.Equal(expected,ComercioHabilitacionOperativaService.NormalizarNit(input));
    [Theory][InlineData(null)][InlineData("")][InlineData("ABC9012345678")][InlineData("۹۰۱۲۳۴۵۶۷۸")][InlineData("901\t2345678")][InlineData("0000000000")][InlineData("1234")][InlineData("1234567890123456")]
    public void Malformed_tax_id_closes_setup(string? input)=>Assert.Throws<InvalidOperationException>(()=>ComercioHabilitacionOperativaService.NormalizarNit(input));
    [Theory][InlineData("BORRADOR")][InlineData("APROBADO")][InlineData("INACTIVO")]
    public void Setup_never_activates_an_agreement(string state)
    {var a=Agreement();a.Estado=state;Assert.Throws<InvalidOperationException>(()=>ComercioHabilitacionOperativaService.ValidarConvenio(a,new(2026,12,5)));Assert.Equal(state,a.Estado);}
    [Fact]public void Agreement_dates_are_complete_and_inclusive_in_Bogota_operational_date()
    {
        var a=Agreement();ComercioHabilitacionOperativaService.ValidarConvenio(a,new(2026,12,5));ComercioHabilitacionOperativaService.ValidarConvenio(a,new(2026,12,6));
        Assert.Throws<InvalidOperationException>(()=>ComercioHabilitacionOperativaService.ValidarConvenio(a,new(2026,12,4)));
        Assert.Throws<InvalidOperationException>(()=>ComercioHabilitacionOperativaService.ValidarConvenio(a,new(2026,12,7)));
        a.FechaInicioConvenio=null;Assert.Throws<InvalidOperationException>(()=>ComercioHabilitacionOperativaService.ValidarConvenio(a,new(2026,12,5)));
        Assert.Equal(new DateOnly(2026,12,4),DateOnly.FromDateTime(ColombiaTime.DesdeUtc(new DateTime(2026,12,5,4,59,59,DateTimeKind.Utc))));
    }
    [Fact]public void New_routes_keep_admin_role_and_default_security_policies_with_no_anonymous_or_limited_exception()
    {
        var type=typeof(ComerciosAliadosController);Assert.Contains(type.GetCustomAttributes<AuthorizeAttribute>(),a=>a.Roles=="ADMIN_XPAY,SUPERUSUARIO");
        foreach(var name in new[]{"HabilitacionOperativa","HabilitarOperativo"})
        {var method=type.GetMethod(name)!;Assert.False(method.IsDefined(typeof(AllowAnonymousAttribute),true));Assert.False(method.IsDefined(typeof(CuentaLimitadaPermitidaAttribute),true));Assert.Single(method.GetCustomAttributes<HttpMethodAttribute>());}
        Assert.Equal("{id:long}/habilitacion-operativa",type.GetMethod("HabilitacionOperativa")!.GetCustomAttribute<HttpGetAttribute>()!.Template);
        Assert.Equal("{id:long}/habilitar-operativo",type.GetMethod("HabilitarOperativo")!.GetCustomAttribute<HttpPostAttribute>()!.Template);
    }
    [Theory][InlineData("1","2")][InlineData("001",null)][InlineData("-1",null)]
    public async Task Noncanonical_or_duplicate_actor_claims_do_not_reach_the_service(string first,string? second)
    {
        var controller=new ComerciosAliadosController(null!,null!,null!,null!);var claims=new List<Claim>{new("idUsuario",first)};if(second is not null)claims.Add(new("idUsuario",second));
        controller.ControllerContext=new(){HttpContext=new DefaultHttpContext{User=new ClaimsPrincipal(new ClaimsIdentity(claims,"synthetic"))}};
        Assert.IsType<UnauthorizedResult>(await controller.HabilitarOperativo(1,default));
        Assert.IsType<UnauthorizedResult>(await controller.HabilitacionOperativa(1,default));
    }
    private static ComercioAliado Agreement()=>new(){Estado="ACTIVO",FechaInicioConvenio=new(2026,12,5),FechaFinConvenio=new(2026,12,6)};
}
