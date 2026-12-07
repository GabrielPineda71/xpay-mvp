using System.Reflection;
using System.Data.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class AccesoNegocioInvitacionTests
{
    [Fact]
    public void Tokens_are_full_entropy_canonical_base64url_and_only_their_SHA256_is_persistable()
    {
        var values=Enumerable.Range(0,64).Select(_=>AccesoNegocioInvitacionService.TokenNuevo()).ToArray();
        Assert.Equal(64,values.Distinct(StringComparer.Ordinal).Count());
        foreach(var token in values)
        {
            Assert.Equal(43,token.Length);Assert.Matches(@"\A[A-Za-z0-9_-]{43}\z",token);
            var hash=AccesoNegocioInvitacionService.TokenHash(token);
            Assert.NotNull(hash);Assert.Equal(32,hash!.Length);
            Assert.Equal(hash,AccesoNegocioInvitacionService.TokenHash(token));
        }
    }
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    [InlineData(" AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA A")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA/")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB")]
    public void Noncanonical_tokens_and_decoder_aliases_are_not_accepted(string? token)
        =>Assert.Null(AccesoNegocioInvitacionService.TokenHash(token));

    [Fact]
    public void The_review_is_exact_and_does_not_accept_missing_or_mutated_scope_fingerprints()
    {
        var first=AccesoNegocioInvitacionService.HashRevision(new{ally=1,site=2,email="operator@example.test"});
        var changed=AccesoNegocioInvitacionService.HashRevision(new{ally=1,site=3,email="operator@example.test"});
        Assert.NotEqual(first,changed);Assert.True(AccesoNegocioInvitacionService.RevisionValida(first,first));
        Assert.False(AccesoNegocioInvitacionService.RevisionValida(first,changed));
        Assert.False(AccesoNegocioInvitacionService.RevisionValida(first,null));
        Assert.False(AccesoNegocioInvitacionService.RevisionValida(first," "+first));
    }

    [Fact]
    public void Operator_registration_uses_normalized_dedicated_usernames_without_a_production_QA_escape()
    {
        Assert.Equal("commerce.user-1",AccesoNegocioInvitacionService.NormalizarUsuario(" Commerce.User-1 ",AmbienteXpayTests.Ambiente("Production")));
        Assert.Throws<InvalidOperationException>(()=>AccesoNegocioInvitacionService.NormalizarUsuario("qa.operator",AmbienteXpayTests.Ambiente("Production")));
        Assert.Throws<InvalidOperationException>(()=>AccesoNegocioInvitacionService.NormalizarUsuario("admin@other.test",AmbienteXpayTests.Ambiente("Production")));
        Assert.Throws<InvalidOperationException>(()=>AccesoNegocioInvitacionService.NormalizarUsuario("ab",AmbienteXpayTests.Ambiente("Production")));
        Assert.Throws<InvalidOperationException>(()=>AccesoNegocioInvitacionService.NormalizarUsuario(new string('a',101),AmbienteXpayTests.Ambiente("Production")));
    }

    [Theory]
    [InlineData("XPAY_REGISTRO_PUBLICO_TERMINOS_SHA256","aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    [InlineData("XPAY_REGISTRO_PUBLICO_POLITICA_DATOS_URL","https://other.example.test/legal/v1.3/politica.pdf")]
    [InlineData("Identidad:UrlFrontend","https://app.xpaycol.com/?redirect=other")]
    public async Task Unapproved_legal_or_frontend_configuration_fails_before_database_account_or_email_work(string key,string value)
    {
        var cfg=Configuration();cfg[key]=value;var sender=new RecordingSender();
        await using var db=NoDatabase();
        var service=Service(db,sender,cfg);
        await Assert.ThrowsAsync<AccesoNegocioNoDisponibleException>(()=>service.InvitarComercioAsync(1,1,1,new("operator1","review")));
        Assert.Empty(db.ChangeTracker.Entries());Assert.Empty(sender.Messages);
    }

    [Fact]
    public async Task A_production_invitation_cannot_claim_success_with_a_fake_or_unconfigured_email_sender()
    {
        await using var db=NoDatabase();
        var sender=new RecordingSender();var service=Service(db,sender,Configuration(),"Production");
        await Assert.ThrowsAsync<AccesoNegocioNoDisponibleException>(()=>service.InvitarComercioAsync(1,1,1,new("operator1","review")));
        Assert.Empty(sender.Messages);Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Missing_business_terms_or_data_consent_is_rejected_before_token_consumption()
    {
        await using var db=NoDatabase();
        var service=Service(db,new RecordingSender(),Configuration());
        var body=new AceptarInvitacionNegocioRequest("unused","Strong#Pass26","Strong#Pass26",false,true,"1.3","1.3");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AceptarInvitacionAsync(body,null));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AceptarInvitacionAsync(body with{AceptaTerminos=true,AceptaDatos=false},null));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AceptarInvitacionAsync(body with{AceptaTerminos=true,VersionDatos="1.2"},null));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Password_confirmation_mismatch_is_rejected_before_token_consumption()
    {
        await using var db=NoDatabase();
        var service=Service(db,new RecordingSender(),Configuration());
        var body=new AceptarInvitacionNegocioRequest("unused","Strong#Pass26","Different#Pass26",true,true,"1.3","1.3");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AceptarInvitacionAsync(body,null));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public async Task Malformed_public_tokens_are_rejected_without_database_or_global_permission_lock_work()
    {
        await using var db=NoDatabase();var service=Service(db,new RecordingSender(),Configuration());
        var result=await service.ConsultarInvitacionAsync("not-a-canonical-token");
        Assert.False(result.Valida);Assert.Equal("NO_DISPONIBLE",result.Estado);Assert.Null(result.Usuario);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.AceptarInvitacionAsync(
            new("bad","Strong#Pass26","Strong#Pass26",true,true,"1.3","1.3"),null));
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [Fact]
    public void Invitation_inputs_never_reveal_tokens_or_passwords_through_ToString()
    {
        const string secret="PRIVATE-SYNTHETIC";
        Assert.DoesNotContain(secret,new ConsultarInvitacionNegocioRequest(secret).ToString());
        Assert.DoesNotContain(secret,new AceptarInvitacionNegocioRequest(secret,secret,secret,true,true,"1.3","1.3").ToString());
        Assert.DoesNotContain(secret,new InvitarAdministradorEmpresaRequest("user",secret,secret,"revision").ToString());
    }

    [Fact]
    public void Public_claim_endpoints_are_POST_only_rate_limited_no_store_and_separate_from_customer_registration()
    {
        var type=typeof(AccesosNegocioController);
        Assert.Null(type.GetCustomAttribute<AllowAnonymousAttribute>());
        Assert.Equal("IdentidadPublicaPolicy",type.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
        Assert.True(type.GetCustomAttribute<ResponseCacheAttribute>()!.NoStore);
        Assert.Equal("api/accesos-negocio/invitacion",type.GetCustomAttribute<RouteAttribute>()!.Template);
        foreach(var name in new[]{nameof(AccesosNegocioController.Consultar),nameof(AccesosNegocioController.Aceptar)})
        {
            var method=type.GetMethod(name)!;Assert.NotNull(method.GetCustomAttribute<HttpPostAttribute>());
            Assert.NotNull(method.GetCustomAttribute<AllowAnonymousAttribute>());
            Assert.Null(method.GetCustomAttribute<HttpGetAttribute>());
        }
        var admin=typeof(AdminAccesosNegocioController).GetCustomAttribute<AuthorizeAttribute>()!;
        Assert.Equal("ADMIN_XPAY,SUPERUSUARIO",admin.Roles);
    }
    internal static IConfigurationRoot Configuration()
    {
        var c=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{
            [PlantillasEmailIdentidad.ClaveUrlFrontend]="https://app.xpaycol.com",
        }).Build();
        foreach(var(p,file,hash)in new[]{
            ("XPAY_REGISTRO_PUBLICO_TERMINOS","terminos.pdf",PreparacionWalletConfiguracion.TerminosSha256),
            ("XPAY_REGISTRO_PUBLICO_POLITICA_DATOS","politica.pdf",PreparacionWalletConfiguracion.PoliticaDatosSha256)})
        {
            c[p+"_VERSION"]="1.3";c[p+"_FECHA"]="2026-11-21";c[p+"_SHA256"]=hash;c[p+"_URL"]="https://app.xpaycol.com/legal/v1.3/"+file;
        }
        return c;
    }
    internal static AccesoNegocioInvitacionService Service(XpayDbContext db,IEmailSender sender,IConfiguration config,string env="Test",TimeProvider? time=null)
        =>new(db,config,sender,AmbienteXpayTests.Ambiente(env),time??TimeProvider.System,NullLogger<AccesoNegocioInvitacionService>.Instance);
    private static XpayDbContext NoDatabase()=>new(new DbContextOptionsBuilder<XpayDbContext>()
        .UseSqlServer("Server=127.0.0.1;Database=XPAY_NO_NETWORK;Integrated Security=True;TrustServerCertificate=True")
        .AddInterceptors(new ForbidSql()).Options);
    private sealed class UnexpectedDatabaseUseException:Exception { }
    private sealed class ForbidSql:DbConnectionInterceptor
    {
        public override InterceptionResult ConnectionOpening(DbConnection c,ConnectionEventData e,InterceptionResult r)
            =>throw new UnexpectedDatabaseUseException();
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection c,ConnectionEventData e,InterceptionResult r,CancellationToken ct=default)
            =>throw new UnexpectedDatabaseUseException();
    }
    internal sealed class RecordingSender:IEmailSender
    {
        internal readonly List<MensajeEmail> Messages=[];
        internal bool Fail { get; set; }
        internal Func<MensajeEmail,Task>? OnSend { get; set; }
        public async Task EnviarAsync(MensajeEmail message,CancellationToken ct=default)
        {
            Messages.Add(message);
            if(OnSend is not null)await OnSend(message);
            if(Fail)throw new InvalidOperationException("Synthetic transport failure");
        }
    }
}
