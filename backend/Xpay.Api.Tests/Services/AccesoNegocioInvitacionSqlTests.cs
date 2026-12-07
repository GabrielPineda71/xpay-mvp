using System.Data.Common;
using System.Globalization;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Xpay.Api.Common;
using Xpay.Api.Controllers;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Exclusively synthetic accounts in the guarded local disposable SQL database.
// RecordingSender never constructs a provider. No production connection, real
// identity, KYC provider, personal Wallet or payment is used by this fixture.
[Collection("SqlIntegration")]
public sealed class AccesoNegocioInvitacionSqlTests
{
    [Fact]
    public async Task Preview_is_readonly_and_cannot_activate_a_requested_name_without_an_invitation()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var before=await f.Photo();
        var s=await f.Preview();Assert.Equal("SIN_CUENTA",s.Estado);Assert.True(s.PuedeInvitar);
        Assert.Null(s.IdUsuario);Assert.Null(s.IdAcceso);Assert.Empty(f.Sender.Messages);
        Assert.Equal(before,await f.Photo());
    }

    [Fact]
    public async Task Invitation_commits_a_separate_pending_account_before_email_without_KYC_personal_Wallet_or_permissions()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var committed=false;
        f.Sender.OnSend=async _=>
        {
            await using var read=f.Open();
            var u=await read.Usuarios.SingleAsync(x=>x.NombreUsuario==f.UserName);
            Assert.Equal("PENDIENTE_VERIFICACION",u.Estado);Assert.False(u.EmailVerificado);
            Assert.True(await read.AccesosNegocio.AnyAsync(x=>x.IdUsuario==u.IdUsuario&&x.Estado=="PENDIENTE_CORREO"));
            committed=true; // independent connection can see the committed account
        };
        var s=await f.Invite();Assert.True(committed);Assert.Equal("PENDIENTE_CORREO",s.Estado);
        Assert.Equal("ENVIADO",s.EstadoEnvio);Assert.True(s.PuedeReenviar);
        Assert.Single(f.Sender.Messages);await f.AssertBusinessOnly(active:false);
        await using var db=f.Open();
        Assert.Equal("INACTIVO",await db.ComercioUsuarios.Where(x=>x.IdUsuario==f.User).Select(x=>x.Estado).SingleAsync());
        Assert.Equal("PENDIENTE_CREACION",await db.ComercioUsuariosSolicitados.Where(x=>x.IdUsuarioSolicitado==f.Request).Select(x=>x.Estado).SingleAsync());
        Assert.DoesNotContain("token",JsonSerializer.Serialize(s),StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_shared_email_never_adopts_the_personal_account_document_Wallet_or_permissions()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var personal=await f.Accounts.CuentaAsync();
        await using(var seed=f.Open())
        {
            await seed.Personas.Where(x=>x.IdPersona==personal.Persona).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Email,f.Email)
                .SetProperty(x=>x.NumeroDocumento,"SYNTHETIC-PERSONAL").SetProperty(x=>x.PrimerApellido,"PERSONAL"));
            var w=new Wallet{IdPersona=personal.Persona,IdUnidadNegocio=f.Unit,TipoWallet="PERSONA",Estado="ACTIVA",NombreWallet="Synthetic personal",FechaCreacion=f.Clock.UtcNow};
            seed.Wallets.Add(w);await seed.SaveChangesAsync();seed.WalletSaldos.Add(new(){IdWallet=w.IdWallet,SaldoDisponible=91.23m,FechaActualizacion=f.Clock.UtcNow});await seed.SaveChangesAsync();
        }
        await f.Invite();Assert.NotEqual(personal.Usuario,f.User);Assert.NotEqual(personal.Persona,f.Person);
        await f.Accept();await f.AssertBusinessOnly(active:true);
        await using var read=f.Open();
        Assert.Equal("SYNTHETIC-PERSONAL",(await read.Personas.SingleAsync(x=>x.IdPersona==personal.Persona)).NumeroDocumento);
        var personalWallet=await read.Wallets.SingleAsync(w=>w.IdPersona==personal.Persona);
        Assert.Equal(91.23m,(await read.WalletSaldos.SingleAsync(s=>s.IdWallet==personalWallet.IdWallet)).SaldoDisponible);
        Assert.Equal(new[]{"USUARIO_FINAL"},await(from ur in read.UsuarioRoles join r in read.Roles on ur.IdRol equals r.IdRol
            where ur.IdUsuario==personal.Usuario&&ur.Estado=="ACTIVO"select r.Codigo).ToArrayAsync());
    }

    [Fact]
    public async Task Repeating_invite_after_a_lost_response_returns_the_same_account_without_a_second_email_or_token()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var review=(await f.Preview()).Revision;
        var first=await f.Invite(review);var after=await f.Photo();var second=await f.Invite(review);
        Assert.Equal(first.IdAcceso,second.IdAcceso);Assert.Equal(first.IdUsuario,second.IdUsuario);
        Assert.Equal(after,await f.Photo());Assert.Single(f.Sender.Messages);
        await using var read=f.Open();Assert.Single(await read.InvitacionesAccesoNegocio.Where(x=>x.IdAcceso==f.Access).ToListAsync());
    }

    [Fact]
    public async Task Accepting_the_isolated_invitation_verifies_email_and_activates_only_the_approved_commerce_scope()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var before=await f.MoneyPhoto();var token=f.Token();
        var valid=await f.PublicPreview(token);Assert.True(valid.Valida);Assert.Equal("VALIDA",valid.Estado);
        Assert.Equal(f.UserName,valid.Usuario);Assert.DoesNotContain(f.Email,valid.CorreoEnmascarado!);
        Assert.True((await f.Accept(token)).Activado);await f.AssertBusinessOnly(active:true);
        Assert.Equal(before,await f.MoneyPhoto());
        await using var read=f.Open();var map=await read.ComercioUsuarios.SingleAsync(x=>x.IdUsuario==f.User);
        Assert.Equal(f.Ally,map.IdComercioAliado);Assert.Equal(f.Site,map.IdEstablecimiento);Assert.Equal("ADMIN_COMERCIO",map.RolComercio);
        Assert.Equal("CREADO",await read.ComercioUsuariosSolicitados.Where(x=>x.IdUsuarioSolicitado==f.Request).Select(x=>x.Estado).SingleAsync());
        Assert.Equal("COMERCIO",(await SeguridadAccesoNegocio.ValidarIngresoAsync(read,f.User))!.Tipo);
        Assert.Equal(1,await read.Auditorias.CountAsync(x=>x.IdUsuario==f.User&&x.Modulo==AccesoNegocioInvitacionService.Modulo&&x.Accion==AccesoNegocioInvitacionService.AccionAceptar));
    }

    [Fact]
    public async Task Concurrent_claims_consume_once_and_never_duplicate_roles_scope_consent_or_security_revocation()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var token=f.Token();
        var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks=Enumerable.Range(0,2).Select(async _=>
        {
            await gate.Task;
            try{await f.Accept(token);return true;}catch(InvalidOperationException){return false;}
        }).ToArray();
        gate.SetResult();var results=await Task.WhenAll(tasks);Assert.Single(results,x=>x);
        await f.AssertBusinessOnly(active:true);await using var read=f.Open();
        Assert.Equal(1,await read.ComercioUsuarios.CountAsync(x=>x.IdUsuario==f.User));
        Assert.Equal(3,await read.Auditorias.CountAsync(x=>x.IdUsuario==f.User&&x.Modulo==AccesoNegocioInvitacionService.Modulo));
        Assert.Equal(1,await read.Usuarios.Where(x=>x.IdUsuario==f.User).Select(x=>x.VersionSeguridad).SingleAsync());
        var after=await f.Photo();Assert.Equal("UTILIZADA",(await f.PublicPreview(token)).Estado);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Accept(token));Assert.Equal(after,await f.Photo());
    }

    [Fact]
    public async Task A_crash_after_claim_SQL_writes_rolls_back_token_password_role_scope_consent_and_version_together()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var token=f.Token();var before=await f.Photo();
        await using(var db=f.ServiceDb(new CrashAfterActivation()))
            await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Service(db).AceptarInvitacionAsync(f.Acceptance(token),null));
        Assert.Equal(before,await f.Photo());await f.AssertBusinessOnly(active:false);
        Assert.True((await f.PublicPreview(token)).Valida);Assert.True((await f.Accept(token)).Activado);
        await f.AssertBusinessOnly(active:true);
    }

    [Fact]
    public async Task Malformed_unknown_expired_and_generic_identity_tokens_cannot_claim_business_access()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var valid=f.Token();var generic=AccesoNegocioInvitacionService.TokenNuevo();
        await using(var seed=f.Open())
        {
            seed.UsuarioTokens.Add(new(){IdUsuario=f.User,Proposito=PropositoTokenUsuario.VerificarEmail,
                TokenHash=AccesoNegocioInvitacionService.TokenHash(generic)!,EmailDestino=f.Email,
                FechaCreacion=f.Clock.UtcNow,FechaExpiracion=f.Clock.UtcNow.AddHours(24)});await seed.SaveChangesAsync();
        }
        var before=await f.Photo();
        foreach(var token in new[]{"short",AccesoNegocioInvitacionService.TokenNuevo(),generic})
        {
            Assert.False((await f.PublicPreview(token)).Valida);
            await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Accept(token));
        }
        Assert.Equal(before,await f.Photo());f.Clock.UtcNow=f.Clock.UtcNow.AddHours(25);
        Assert.False((await f.PublicPreview(valid)).Valida);await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Accept(valid));
        await f.AssertBusinessOnly(active:false);
    }

    [Fact]
    public async Task Explicit_resend_invalidates_old_links_and_obeys_the_three_per_hour_limit_without_automatic_retries()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var first=f.Token();
        await f.Action("reenviar",(await f.Preview()).Revision);var second=f.Token();
        Assert.NotEqual(first,second);Assert.False((await f.PublicPreview(first)).Valida);Assert.True((await f.PublicPreview(second)).Valida);
        await f.Action("reenviar",(await f.Preview()).Revision);var third=f.Token();
        Assert.False((await f.PublicPreview(second)).Valida);Assert.True((await f.PublicPreview(third)).Valida);
        var before=await f.Photo();var fourthReview=(await f.Preview()).Revision;
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Action("reenviar",fourthReview));
        Assert.Equal(before,await f.Photo());Assert.Equal(3,f.Sender.Messages.Count);
    }

    [Fact]
    public async Task A_changed_review_cannot_create_a_different_account_or_send_an_unreviewed_invitation()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var review=(await f.Preview()).Revision;
        await using(var seed=f.Open())await seed.ComercioUsuariosSolicitados.Where(x=>x.IdUsuarioSolicitado==f.Request)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Nombres,"Changed synthetic administrator").SetProperty(x=>x.UpdatedAt,(DateTime?)f.Clock.UtcNow));
        var before=await f.Photo();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Invite(review));
        Assert.Equal(before,await f.Photo());Assert.Empty(f.Sender.Messages);
    }

    [Fact]
    public async Task Removing_the_approving_admin_role_invalidates_the_unclaimed_invitation_without_touching_credentials()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var token=f.Token();
        await using(var seed=f.Open())await seed.UsuarioRoles.Where(x=>x.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));
        var before=await f.Photo();
        Assert.False((await f.PublicPreview(token)).Valida);await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Accept(token));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Preview());
        Assert.Equal(before,await f.Photo());await f.AssertBusinessOnly(active:false);
    }

    [Fact]
    public async Task A_changed_site_or_business_scope_does_not_turn_an_old_invitation_into_a_new_permission()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var token=f.Token();
        await using(var seed=f.Open())await seed.ComercioEstablecimientos.Where(x=>x.IdEstablecimiento==f.Site)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));
        Assert.False((await f.PublicPreview(token)).Valida);await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>f.Accept(token));
        await f.AssertBusinessOnly(active:false);
        await using var read=f.Open();Assert.Null((await read.InvitacionesAccesoNegocio.SingleAsync(x=>x.IdAcceso==f.Access)).FechaUso);
    }

    [Fact]
    public async Task Generic_email_confirmation_alone_cannot_login_but_the_real_business_invitation_still_can_be_claimed()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var token=f.Token();
        await using(var seed=f.Open())await seed.Usuarios.Where(x=>x.IdUsuario==f.User)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.EmailVerificado,true).SetProperty(x=>x.Estado,"ACTIVO"));
        await using(var read=f.Open())await Assert.ThrowsAsync<CredencialesInvalidasException>(()=>SeguridadAccesoNegocio.ValidarIngresoAsync(read,f.User));
        Assert.True((await f.PublicPreview(token)).Valida);await f.Accept(token);await f.AssertBusinessOnly(active:true);
    }

    [Fact]
    public async Task Revocation_remains_available_after_contract_expiry_and_removes_access_without_repair_or_money_changes()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();await f.Accept();var before=await f.MoneyPhoto();
        await using(var seed=f.Open())await seed.ComerciosAliados.Where(x=>x.IdComercioAliado==f.Ally)
            .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.FechaFinConvenio,(DateOnly?)DateOnly.FromDateTime(ColombiaTime.DesdeUtc(f.Clock.UtcNow)).AddDays(-1)));
        var review=await f.Preview();Assert.Equal("REQUIERE_REVISION",review.Estado);Assert.True(review.PuedeDesactivar);
        var result=await f.Action("desactivar",review.Revision);Assert.Equal("INACTIVO",result.Estado);Assert.False(result.PuedeReactivar);
        var after=await f.Photo();Assert.Equal("INACTIVO",(await f.Action("desactivar",review.Revision)).Estado);Assert.Equal(after,await f.Photo());
        Assert.Equal(before,await f.MoneyPhoto());
        await using var read=f.Open();Assert.Equal("INACTIVO",(await read.Usuarios.SingleAsync(x=>x.IdUsuario==f.User)).Estado);
        Assert.False(await read.ComercioUsuarios.AnyAsync(x=>x.IdUsuario==f.User&&x.Estado=="ACTIVO"));
        await Assert.ThrowsAsync<CredencialesInvalidasException>(()=>SeguridadAccesoNegocio.ValidarIngresoAsync(read,f.User));
    }

    [Fact]
    public async Task Explicit_reactivation_reuses_the_verified_account_scope_and_password_without_new_role_or_invitation_duplicates()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();await f.Accept();
        long mapping;string pass;
        await using(var read=f.Open()){mapping=await read.ComercioUsuarios.Where(x=>x.IdUsuario==f.User).Select(x=>x.IdComercioUsuario).SingleAsync();pass=(await read.Usuarios.SingleAsync(x=>x.IdUsuario==f.User)).PasswordHash;}
        await f.Action("desactivar",(await f.Preview()).Revision);
        var restored=await f.Action("reactivar",(await f.Preview()).Revision);Assert.Equal("ACTIVO",restored.Estado);
        var after=await f.Photo();await f.Action("reactivar",restored.Revision);Assert.Equal(after,await f.Photo());
        await f.AssertBusinessOnly(active:true);
        await using var db=f.Open();Assert.Equal(mapping,await db.ComercioUsuarios.Where(x=>x.IdUsuario==f.User).Select(x=>x.IdComercioUsuario).SingleAsync());
        Assert.Equal(pass,(await db.Usuarios.SingleAsync(x=>x.IdUsuario==f.User)).PasswordHash);
        Assert.Equal(1,await db.UsuarioRoles.CountAsync(x=>x.IdUsuario==f.User));Assert.Equal(3,await db.Usuarios.Where(x=>x.IdUsuario==f.User).Select(x=>x.VersionSeguridad).SingleAsync());
        Assert.Single(f.Sender.Messages);
    }

    [Fact]
    public async Task A_company_operator_uses_the_same_email_only_flow_and_gains_only_its_own_convenio()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs,company:true);await f.Invite();await f.AssertBusinessOnly(active:false);
        await f.Accept();await f.AssertBusinessOnly(active:true);
        await using var read=f.Open();var ctx=await SeguridadAccesoNegocio.ValidarIngresoAsync(read,f.User);
        Assert.Equal("EMPRESA",ctx!.Tipo);Assert.Equal(f.Company,ctx.IdConvenio);Assert.Null(ctx.IdComercioAliado);
        var association=await read.LibranzaUsuariosEmpresa.SingleAsync(x=>x.IdUsuario==f.User);
        Assert.Equal(f.Company,association.IdConvenio);Assert.Equal("ADMIN_EMPRESA",association.RolEmpresa);Assert.Equal("ACTIVO",association.Estado);
        Assert.Empty(await read.ComercioUsuarios.Where(x=>x.IdUsuario==f.User).ToListAsync());
    }

    [Fact]
    public async Task A_valid_legacy_business_operator_confirms_only_email_without_KYC_or_a_personal_Wallet()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();await f.Accept();
        await f.MakeLegacyEmailPending();
        int oldVersion;await using(var read=f.Open())oldVersion=await read.Usuarios.Where(x=>x.IdUsuario==f.User).Select(x=>x.VersionSeguridad).SingleAsync();
        await using(var read=f.Open())await Assert.ThrowsAsync<CorreoNegocioPendienteException>(()=>SeguridadAccesoNegocio.ValidarIngresoAsync(read,f.User));
        await using(var db=f.Open())await f.GenericEmail(db).ReenviarVerificacionAsync(f.UserName,null);
        Assert.Single(f.Sender.Messages);var token=f.Token();
        await using(var db=f.Open())Assert.True(await f.GenericEmail(db).VerificarEmailAsync(token));
        await using var check=f.Open();Assert.False(await check.AccesosNegocio.AnyAsync(x=>x.IdUsuario==f.User));
        Assert.Equal("COMERCIO",(await SeguridadAccesoNegocio.ValidarIngresoAsync(check,f.User))!.Tipo);
        var u=await check.Usuarios.SingleAsync(x=>x.IdUsuario==f.User);Assert.True(u.EmailVerificado);Assert.Equal("NO_INICIADO",u.EstadoKycActual);
        Assert.Equal(oldVersion+1,u.VersionSeguridad);
        Assert.False(await Xpay.Api.Authorization.ValidadorVersionSeguridad.EsVigenteAsync(check,f.User,oldVersion,default));
        Assert.Empty(await check.Wallets.Where(x=>x.IdPersona==f.Person).ToListAsync());
        Assert.False((await check.Personas.SingleAsync(x=>x.IdPersona==f.Person)).IdentidadVerificada);
    }

    [Fact]
    public async Task The_legacy_business_email_proof_path_does_not_activate_an_ordinary_active_personal_account()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);var personal=await f.Accounts.CuentaAsync();
        await using(var db=f.Open())await f.GenericEmail(db).ReenviarVerificacionAsync(personal.Nombre,null);
        Assert.Empty(f.Sender.Messages);
        var token=await f.GenericToken(personal.Usuario,personal.Nombre+"@example.test");
        await using(var db=f.Open())Assert.False(await f.GenericEmail(db).VerificarEmailAsync(token));
        await using var read=f.Open();var u=await read.Usuarios.SingleAsync(x=>x.IdUsuario==personal.Usuario);
        Assert.False(u.EmailVerificado);Assert.Equal("ACTIVO",u.Estado);Assert.Equal("NO_INICIADO",u.EstadoKycActual);
    }

    [Fact]
    public async Task Generic_resend_and_manually_issued_email_tokens_never_replace_a_typed_business_invitation()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();var businessToken=f.Token();
        await using(var db=f.Open())await f.GenericEmail(db).ReenviarVerificacionAsync(f.UserName,null);
        Assert.Single(f.Sender.Messages);
        var token=await f.GenericToken(f.User,f.Email);
        await using(var db=f.Open())Assert.False(await f.GenericEmail(db).VerificarEmailAsync(token));
        await f.AssertBusinessOnly(active:false);
        await using(var check=f.Open())
        {
            var hash=AccesoNegocioInvitacionService.TokenHash(token)!;
            Assert.NotNull((await check.UsuarioTokens.SingleAsync(x=>x.TokenHash==hash)).FechaUso);
            Assert.Null((await check.InvitacionesAccesoNegocio.SingleAsync(x=>x.IdAcceso==f.Access)).FechaUso);
        }
        Assert.True((await f.PublicPreview(businessToken)).Valida);await f.Accept(businessToken);await f.AssertBusinessOnly(active:true);
    }

    [Fact]
    public async Task The_real_resource_filter_chain_admits_verified_typed_business_without_KYC_but_never_personal_Wallet_or_credit()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs);await f.Invite();await f.Accept();
        await f.AssertBusinessOnly(active:true);var before=await f.MoneyPhoto();
        var business=await f.Pipeline(f.User,typeof(ComercioViewController),nameof(ComercioViewController.GetDashboard));
        Assert.True(business.Reached);Assert.Null(business.Result);
        var wallet=await f.Pipeline(f.User,typeof(WalletsController),nameof(WalletsController.ObtenerMiWallet));
        Assert.False(wallet.Reached);Assert.Equal(403,Assert.IsType<ObjectResult>(wallet.Result).StatusCode);
        var credit=await f.Pipeline(f.User,typeof(CarteraSolicitudClienteController),nameof(CarteraSolicitudClienteController.MiSolicitudActual));
        Assert.False(credit.Reached);Assert.Equal(403,Assert.IsType<ObjectResult>(credit.Result).StatusCode);
        Assert.Equal(before,await f.MoneyPhoto());
    }

    [Fact]
    public async Task A_limited_public_company_operator_reaches_only_its_verified_owned_business_action_in_the_real_filter_chain()
    {
        if(!BrebContinuidadFixture.Conexion(out var cs))return;
        await using var f=await Fixture.Start(cs,company:true);var legacy=await f.Accounts.CuentaAsync();
        await f.Accounts.ConfirmarCorreoAsync(legacy);f.User=legacy.Usuario;f.Person=legacy.Persona;
        await using(var seed=f.Open())
        {
            seed.LibranzaUsuariosEmpresa.Add(new(){IdUsuario=legacy.Usuario,IdConvenio=f.Company,RolEmpresa="ADMIN_EMPRESA",Estado="ACTIVO",CreatedAt=f.Clock.UtcNow,CreatedByUsuario=f.Actor});
            await seed.SaveChangesAsync();Assert.True(await RegistroPublicoService.EsCuentaLimitadaAsync(seed,legacy.Usuario));
            Assert.Equal("NO_INICIADO",(await seed.Usuarios.SingleAsync(x=>x.IdUsuario==legacy.Usuario)).EstadoKycActual);
        }
        var business=await f.Pipeline(legacy.Usuario,typeof(LibranzaEmpresaController),nameof(LibranzaEmpresaController.GetMiConvenio),f.Company);
        Assert.True(business.Reached);Assert.Null(business.Result);
        var foreign=await f.ExtraCompany();
        var other=await f.Pipeline(legacy.Usuario,typeof(LibranzaEmpresaController),nameof(LibranzaEmpresaController.GetMiConvenio),foreign);
        Assert.False(other.Reached);Assert.Equal(403,Assert.IsType<ObjectResult>(other.Result).StatusCode);
        var personal=await f.Pipeline(legacy.Usuario,typeof(WalletsController),nameof(WalletsController.ObtenerMiWallet));
        Assert.False(personal.Reached);Assert.Equal(403,Assert.IsType<ObjectResult>(personal.Result).StatusCode);
        await using var read=f.Open();Assert.True(await RegistroPublicoService.EsCuentaLimitadaAsync(read,legacy.Usuario));
        Assert.Empty(await read.Wallets.Where(w=>w.IdPersona==legacy.Persona).ToListAsync());
    }

    private sealed class Clock:TimeProvider
    {
        internal DateTime UtcNow=DateTime.UtcNow;
        public override DateTimeOffset GetUtcNow()=>new(UtcNow,TimeSpan.Zero);
    }
    private sealed class Fixture(string cs):IAsyncDisposable
    {
        internal readonly PreparacionWalletSqlTests.Semillero Accounts=new(cs);
        internal readonly AccesoNegocioInvitacionTests.RecordingSender Sender=new();
        internal readonly Clock Clock=new();
        private readonly HashSet<long> genericTokenUsers=[];
        private readonly HashSet<long> extraCompanies=[];
        private readonly List<long> reservedUsers=[],reservedPeople=[],reservedMerchants=[];
        private long[] previousCompanyMaps=[],previousAllies=[];
        private string? previousDemoSnapshot;
        internal long Actor,Unit,Ally,Site,Request,Company,Access,User,Person,Merchant,MerchantWallet;
        internal bool IsCompany;
        private readonly string suffix=Guid.NewGuid().ToString("N")[..12];
        internal string Name=>"BUSINESS_"+suffix;
        internal string UserName=>"biz_"+suffix;
        internal string Email=>"business_"+suffix+"@example.test";
        internal XpayDbContext Open(params IInterceptor[] extras)=>new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).AddInterceptors(extras).Options);
        internal XpayDbContext ServiceDb(params IInterceptor[] extras)=>Open([new BloqueoFinancieroInterceptor(ControlesFinancierosPrueba.CerradoEnProduccion()),..extras]);
        internal AccesoNegocioInvitacionService Service(XpayDbContext db)=>AccesoNegocioInvitacionTests.Service(db,Sender,AccesoNegocioInvitacionTests.Configuration(),time:Clock);
        internal RegistroPublicoService GenericEmail(XpayDbContext db)
        {
            var cfg=AccesoNegocioInvitacionTests.Configuration();cfg[PlantillasEmailIdentidad.ClaveRutaVerificacion]="/verificar-email";
            var env=AmbienteXpayTests.Ambiente("Test");
            return new(db,env,new TokenUsuarioService(db,cfg,Clock),Sender,new PlantillasEmailIdentidad(cfg,env),Clock,
                NullLogger<RegistroPublicoService>.Instance,cfg);
        }
        internal async Task<string> GenericToken(long user,string email)
        {
            genericTokenUsers.Add(user);await using var db=Open();
            return(await new TokenUsuarioService(db,AccesoNegocioInvitacionTests.Configuration(),Clock)
                .EmitirAsync(user,PropositoTokenUsuario.VerificarEmail,email,null)).Token;
        }
        internal async Task MakeLegacyEmailPending()
        {
            await using var db=Open();
            await db.InvitacionesAccesoNegocio.Where(x=>x.IdAcceso==Access).ExecuteDeleteAsync();
            await db.AccesosNegocio.Where(x=>x.IdAcceso==Access).ExecuteDeleteAsync();
            await db.Usuarios.Where(x=>x.IdUsuario==User).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.EmailVerificado,false));
            Sender.Messages.Clear();
        }
        internal async Task<long> ExtraCompany()
        {
            await using var db=Open();var row=new LibranzaEmpresaConvenio{NombreEmpresa=Name+"-foreign",Nit="OTHER-"+suffix,
                Estado="ACTIVO",PeriodicidadPago="QUINCENAL",PorcentajeMaximoCupo=30,FechaInicio=Clock.UtcNow.AddDays(-2),
                FechaFin=Clock.UtcNow.AddDays(20),CreatedAt=Clock.UtcNow,CreatedByUsuario=Actor};
            db.LibranzaEmpresasConvenio.Add(row);await db.SaveChangesAsync();extraCompanies.Add(row.IdConvenio);return row.IdConvenio;
        }
        internal async Task<(bool Reached,IActionResult? Result)> Pipeline(long user,Type controller,string action,long? company=null)
        {
            await using var db=Open();
            // Extra token roles and public request keys are intentionally forged:
            // only the current SQL memberships and private exact-action proof count.
            var http=new DefaultHttpContext{User=new ClaimsPrincipal(new ClaimsIdentity(new[]{
                new Claim("idUsuario",user.ToString(CultureInfo.InvariantCulture)),new Claim(ClaimTypes.Role,"COMERCIO"),
                new Claim(ClaimTypes.Role,"EMPRESA"),new Claim(ClaimTypes.Role,"ADMIN_XPAY"),new Claim(ClaimTypes.Role,"USUARIO_FINAL")},"synthetic-authenticated"))};
            http.Request.Method="GET";
            http.Items["ValidatedBusiness"]=true;http.Request.Headers["X-Business-Verified"]="true";
            if(company.HasValue)http.Request.QueryString=new QueryString("?idConvenio="+company.Value.ToString(CultureInfo.InvariantCulture));
            var descriptor=new ControllerActionDescriptor{ControllerTypeInfo=controller.GetTypeInfo(),MethodInfo=controller.GetMethod(action)!,ActionName=action};
            var context=new ResourceExecutingContext(new ActionContext(http,new RouteData(),descriptor),new List<IFilterMetadata>(),new List<IValueProviderFactory>());
            var reached=false;
            await new AccesoNegocioScopeFilter(db,NullLogger<AccesoNegocioScopeFilter>.Instance).OnResourceExecutionAsync(context,async()=>
            {
                await new CuentaLimitadaFilter(db,NullLogger<CuentaLimitadaFilter>.Instance).OnResourceExecutionAsync(context,()=>
                {reached=true;return Task.FromResult(new ResourceExecutedContext(context,context.Filters));});
                return new ResourceExecutedContext(context,context.Filters){Result=context.Result};
            });
            return(reached,context.Result);
        }
        internal async Task<AccesoNegocioAdminResponse> Preview()
        {
            await using var db=ServiceDb();var s=Service(db);
            if(!IsCompany)return await s.ConsultarComercioAsync(Ally,Request,Actor);
            if(Access>0)return await s.ConsultarAccesoEmpresaAsync(Company,Access,Actor);
            var list=await s.ConsultarEmpresaAsync(Company,Actor);
            return new(null,null,"EMPRESA","SIN_CUENTA",null,null,Company,null,null,list.NombreNegocio,null,null,null,"ADMIN_EMPRESA",
                "Preview",list.Revision,list.PuedeInvitar,false,false,false,null);
        }
        internal async Task<AccesoNegocioAdminResponse> Invite(string? review=null)
        {
            var revision=review??(await Preview()).Revision;await using var db=ServiceDb();var s=Service(db);
            AccesoNegocioAdminResponse response;
            try
            {
                response=!IsCompany?await s.InvitarComercioAsync(Ally,Request,Actor,new(UserName,revision))
                    :await s.InvitarEmpresaAsync(Company,Actor,new(UserName,Email,"SYNTHETIC BUSINESS ADMIN",revision));
            }
            catch(InvalidOperationException ex)
            {throw new InvalidOperationException(ex.Message+" Synthetic fixture diagnostic: "+await FailureSnapshot(revision),ex);}
            Access=response.IdAcceso!.Value;User=response.IdUsuario!.Value;
            await using var read=Open();Person=await read.Usuarios.Where(x=>x.IdUsuario==User).Select(x=>x.IdPersona).SingleAsync();return response;
        }
        internal async Task<AccesoNegocioAdminResponse> Action(string action,string review)
        {
            await using var db=ServiceDb();return !IsCompany
                ?await Service(db).AccionComercioAsync(Ally,Request,Actor,action,new(review))
                :await Service(db).AccionEmpresaAsync(Company,Access,Actor,action,new(review));
        }
        internal string Token()=>Regex.Match(Sender.Messages.Last().CuerpoTexto,@"#token=([A-Za-z0-9_-]{43})").Groups[1].Value;
        internal AceptarInvitacionNegocioRequest Acceptance(string token)=>new(token,"Synthetic#Strong26","Synthetic#Strong26",true,true,"1.3","1.3");
        internal async Task<AceptacionInvitacionNegocioResponse> Accept(string? token=null)
        {
            await using var db=ServiceDb();
            try{return await Service(db).AceptarInvitacionAsync(Acceptance(token??Token()),null);}
            catch(InvalidOperationException ex)
            {throw new InvalidOperationException(ex.Message+" Synthetic fixture diagnostic: "+await FailureSnapshot(null),ex);}
        }
        // Failure-only evidence for the disposable synthetic fixture. No token,
        // password, email, document or provider value is included; no retry or
        // mutation can turn a failed invariant into a pass.
        private async Task<string> FailureSnapshot(string? suppliedReview)
        {
            try{return await FailureSnapshotCore(suppliedReview);}
            catch(Exception ex){return JsonSerializer.Serialize(new{snapshotUnavailable=ex.GetType().Name});}
        }
        private async Task<string> FailureSnapshotCore(string? suppliedReview)
        {
            await using var read=Open();var preview=await Preview();
            var requested=await read.ComercioUsuariosSolicitados.AsNoTracking().Where(x=>x.IdUsuarioSolicitado==Request)
                .Select(x=>new{x.IdUsuario,x.IdEstablecimiento,x.Estado,x.RolSolicitado}).SingleOrDefaultAsync();
            var ally=await read.ComerciosAliados.AsNoTracking().Where(x=>x.IdComercioAliado==Ally)
                .Select(x=>new{x.IdComercioExistente,x.Estado,x.FechaInicioConvenio,x.FechaFinConvenio}).SingleOrDefaultAsync();
            var site=await read.ComercioEstablecimientos.AsNoTracking().Where(x=>x.IdEstablecimiento==Site)
                .Select(x=>new{x.IdComercioAliado,x.Estado}).SingleOrDefaultAsync();
            var merchant=await read.Comercios.AsNoTracking().Where(x=>x.IdComercio==Merchant)
                .Select(x=>new{x.IdUnidadNegocio,x.Estado,x.IdWalletComercio}).SingleOrDefaultAsync();
            var wallets=await read.Wallets.AsNoTracking().Where(x=>x.IdComercio==Merchant&&Merchant>0)
                .Select(x=>new{x.IdWallet,x.IdUnidadNegocio,x.IdPersona,x.TipoWallet,x.Estado}).ToListAsync();
            var invitation=await read.InvitacionesAccesoNegocio.AsNoTracking().Where(x=>x.IdAcceso==Access)
                .OrderByDescending(x=>x.IdInvitacion).Select(x=>new{x.RevisionScope,x.EstadoEnvio,x.FechaUso,x.FechaInvalidacion,x.FechaExpiracion}).FirstOrDefaultAsync();
            return JsonSerializer.Serialize(new{Clock.UtcNow,systemUtc=DateTime.UtcNow,Unit,Ally,Site,Request,Merchant,MerchantWallet,User,Access,
                suppliedReview,preview=new{preview.Estado,preview.Mensaje,preview.PuedeInvitar,preview.Revision},requested,ally,site,merchant,wallets,invitation});
        }
        internal async Task<InvitacionNegocioPublicaResponse> PublicPreview(string token)
        {await using var db=ServiceDb();return await Service(db).ConsultarInvitacionAsync(token);}
        private async Task<string> LegacyDemoSnapshot()
        {
            await using var db=Open();
            var companies=await db.LibranzaUsuariosEmpresa.AsNoTracking().Where(x=>previousCompanyMaps.Contains(x.IdUsuarioEmpresa))
                .OrderBy(x=>x.IdUsuarioEmpresa).ToListAsync();
            var allies=await db.ComerciosAliados.AsNoTracking().Where(x=>previousAllies.Contains(x.IdComercioAliado))
                .OrderBy(x=>x.IdComercioAliado).ToListAsync();
            return JsonSerializer.Serialize(new{companies,allies});
        }
        private async Task ReserveLegacyDemoIdentities()
        {
            // Historical migrations retain orphan demo references (company
            // user12, ally1->merchant2). They must neither become this fixture's
            // identity/scope nor be repaired/deleted by a successful cleanup.
            await using var db=Open();
            previousCompanyMaps=await db.LibranzaUsuariosEmpresa.Select(x=>x.IdUsuarioEmpresa).ToArrayAsync();
            previousAllies=await db.ComerciosAliados.Select(x=>x.IdComercioAliado).ToArrayAsync();
            previousDemoSnapshot=await LegacyDemoSnapshot();
            var lastReferencedUser=await db.LibranzaUsuariosEmpresa.Select(x=>(long?)x.IdUsuario)
                .Concat(db.LibranzaEmpleadoUsuarios.Select(x=>(long?)x.IdUsuario))
                .Concat(db.ComercioUsuariosSolicitados.Select(x=>x.IdUsuario)).MaxAsync()??0;
            var userIdentity=await db.Database.SqlQueryRaw<long>("SELECT CONVERT(bigint,IDENT_CURRENT('dbo.usuarios')) AS Value").SingleAsync();
            Assert.InRange(Math.Max(0,lastReferencedUser-userIdentity),0,1000);
            while(userIdentity<lastReferencedUser)
            {
                var person=new Persona{IdUnidadNegocio=Unit,PrimerNombre="SYNTHETIC RESERVED ID",Celular="",Estado="ACTIVA",FechaCreacion=Clock.UtcNow};
                db.Personas.Add(person);await db.SaveChangesAsync();reservedPeople.Add(person.IdPersona);
                var user=new Usuario{IdPersona=person.IdPersona,NombreUsuario="reserved_"+suffix+"_"+reservedPeople.Count.ToString(CultureInfo.InvariantCulture),
                    PasswordHash="unusable-synthetic-reservation",Estado="INACTIVO",EmailVerificado=false,EstadoKycActual="NO_INICIADO",FechaCreacion=Clock.UtcNow};
                db.Usuarios.Add(user);await db.SaveChangesAsync();reservedUsers.Add(user.IdUsuario);userIdentity=user.IdUsuario;
            }
            var lastReferencedMerchant=await db.ComerciosAliados.Select(x=>x.IdComercioExistente)
                .Concat(db.ComercioUsuarios.Select(x=>x.IdComercioExistente)).MaxAsync()??0;
            var merchantIdentity=await db.Database.SqlQueryRaw<long>("SELECT CONVERT(bigint,IDENT_CURRENT('dbo.comercios')) AS Value").SingleAsync();
            Assert.InRange(Math.Max(0,lastReferencedMerchant-merchantIdentity),0,1000);
            while(merchantIdentity<lastReferencedMerchant)
            {
                var merchant=new Comercio{IdUnidadNegocio=Unit,NombreComercial="SYNTHETIC RESERVED ID",Nit="RESERVED-"+suffix+"_"+reservedMerchants.Count.ToString(CultureInfo.InvariantCulture),
                    Estado="INACTIVO",FechaCreacion=Clock.UtcNow};
                db.Comercios.Add(merchant);await db.SaveChangesAsync();reservedMerchants.Add(merchant.IdComercio);merchantIdentity=merchant.IdComercio;
            }
        }
        internal static async Task<Fixture> Start(string cs,bool company=false)
        {
            var f=new Fixture(cs){IsCompany=company};
            try
            {
                await using(var db=f.Open())f.Unit=await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA'").SingleAsync();
                await f.ReserveLegacyDemoIdentities();
                f.Actor=(await f.Accounts.CuentaAsync(publica:false,rol:"ADMIN_XPAY")).Usuario;
                if(company)
                {
                    await using var db=f.Open();var c=new LibranzaEmpresaConvenio{NombreEmpresa=f.Name,Nit="BIZ-"+f.suffix,
                        Estado="ACTIVO",PeriodicidadPago="QUINCENAL",PorcentajeMaximoCupo=30,FechaInicio=f.Clock.UtcNow.AddDays(-2),
                        FechaFin=f.Clock.UtcNow.AddDays(20),CreatedAt=f.Clock.UtcNow,CreatedByUsuario=f.Actor};
                    db.LibranzaEmpresasConvenio.Add(c);await db.SaveChangesAsync();f.Company=c.IdConvenio;return f;
                }
                await using(var db=f.Open())
                {
                    var today=DateOnly.FromDateTime(ColombiaTime.DesdeUtc(f.Clock.UtcNow));
                    var ally=new ComercioAliado{NombreComercial=f.Name,RazonSocial="Synthetic business",Nit=System.Security.Cryptography.RandomNumberGenerator.GetInt32(100000000,999999999).ToString(CultureInfo.InvariantCulture)+"1",
                        TipoPersona="JURIDICA",Estado="ACTIVO",FechaInicioConvenio=today.AddDays(-2),FechaFinConvenio=today.AddDays(20),
                        FechaSolicitud=f.Clock.UtcNow,CreatedAt=f.Clock.UtcNow,CreatedByUsuario=f.Actor};
                    db.ComerciosAliados.Add(ally);await db.SaveChangesAsync();f.Ally=ally.IdComercioAliado;
                    var site=new ComercioEstablecimiento{IdComercioAliado=f.Ally,NombreEstablecimiento=f.Name+"-site",Estado="ACTIVO",CreatedAt=f.Clock.UtcNow};
                    db.ComercioEstablecimientos.Add(site);await db.SaveChangesAsync();f.Site=site.IdEstablecimiento;
                    var req=new ComercioUsuarioSolicitado{IdComercioAliado=f.Ally,IdEstablecimiento=f.Site,Nombres="SYNTHETIC BUSINESS ADMIN",Correo=f.Email,
                        RolSolicitado="ADMIN_COMERCIO",Estado="PENDIENTE_CREACION",CreatedAt=f.Clock.UtcNow};
                    db.ComercioUsuariosSolicitados.Add(req);await db.SaveChangesAsync();f.Request=req.IdUsuarioSolicitado;
                }
                await using(var db=f.ServiceDb())
                {
                    var linked=await new ComercioHabilitacionOperativaService(db).HabilitarAsync(f.Ally,f.Actor);
                    f.Merchant=linked.IdComercio!.Value;f.MerchantWallet=linked.IdWallet!.Value;
                }
                await using(var db=f.Open())await db.WalletSaldos.Where(x=>x.IdWallet==f.MerchantWallet)
                    .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.SaldoDisponible,123.45m).SetProperty(x=>x.SaldoRetenido,1m)
                        .SetProperty(x=>x.SaldoTransito,2m).SetProperty(x=>x.SaldoContingencia,3m));
                return f;
            }
            catch{await f.DisposeAsync();throw;}
        }
        internal async Task AssertBusinessOnly(bool active)
        {
            await using var db=Open();var u=await db.Usuarios.SingleAsync(x=>x.IdUsuario==User);var p=await db.Personas.SingleAsync(x=>x.IdPersona==u.IdPersona);
            Assert.Equal(Person,p.IdPersona);Assert.Equal("NO_INICIADO",u.EstadoKycActual);
            Assert.Null(p.NumeroDocumento);Assert.Null(p.TipoDocumento);Assert.False(p.IdentidadVerificada);Assert.Null(p.IdentidadVerificadaProveedor);
            Assert.Empty(await db.Wallets.Where(x=>x.IdPersona==p.IdPersona).ToListAsync());
            Assert.Empty(await db.WalletPreparaciones.Where(x=>x.IdUsuario==User).ToListAsync());
            Assert.Empty(await db.KycVerificaciones.Where(x=>x.IdUsuario==User).ToListAsync());
            Assert.Empty(await db.PinesTransaccionales.Where(x=>x.IdUsuario==User).ToListAsync());
            Assert.False(await RegistroPublicoService.EsAutorregistroAsync(db,User));
            Assert.Equal(active,u.EmailVerificado);Assert.Equal(active?"ACTIVO":"PENDIENTE_VERIFICACION",u.Estado);
            var roles=await(from ur in db.UsuarioRoles join r in db.Roles on ur.IdRol equals r.IdRol
                where ur.IdUsuario==User&&ur.Estado=="ACTIVO"select r.Codigo).ToListAsync();
            Assert.Equal(active?new[]{IsCompany?"EMPRESA":"COMERCIO"}:Array.Empty<string>(),roles);
            Assert.Equal(active?"ACTIVO":"PENDIENTE_CORREO",(await db.AccesosNegocio.SingleAsync(x=>x.IdAcceso==Access)).Estado);
        }
        internal async Task<string> MoneyPhoto()
        {
            await using var db=Open();
            var wallets=await db.Wallets.AsNoTracking().Where(x=>x.IdComercio==Merchant||x.IdPersona==Person&&Person>0).OrderBy(x=>x.IdWallet).ToListAsync();
            var ids=wallets.Select(x=>x.IdWallet).ToArray();
            var balances=await db.WalletSaldos.AsNoTracking().Where(x=>ids.Contains(x.IdWallet)).OrderBy(x=>x.IdWallet).ToListAsync();
            var moves=await db.WalletMovimientos.AsNoTracking().Where(x=>ids.Contains(x.IdWallet)).OrderBy(x=>x.IdMovimientoWallet).ToListAsync();
            var ledger=await db.LedgerTransacciones.AsNoTracking().Where(x=>x.CreadoPor==Actor||x.CreadoPor==User&&User>0).OrderBy(x=>x.IdTransaccionLedger).ToListAsync();
            return JsonSerializer.Serialize(new{wallets,balances,moves,ledger});
        }
        internal async Task<string> Photo()
        {
            await using var db=Open();
            var users=await db.Usuarios.AsNoTracking().Where(x=>x.IdUsuario==Actor||x.NombreUsuario==UserName).OrderBy(x=>x.IdUsuario).ToListAsync();
            var ids=users.Select(x=>x.IdUsuario).ToArray();var people=users.Select(x=>x.IdPersona).ToArray();
            var persons=await db.Personas.AsNoTracking().Where(x=>people.Contains(x.IdPersona)).OrderBy(x=>x.IdPersona).ToListAsync();
            var access=await db.AccesosNegocio.AsNoTracking().Where(x=>ids.Contains(x.IdUsuario)).OrderBy(x=>x.IdAcceso).ToListAsync();
            var accessIds=access.Select(x=>x.IdAcceso).ToArray();
            var invitations=await db.InvitacionesAccesoNegocio.AsNoTracking().Where(x=>accessIds.Contains(x.IdAcceso)).OrderBy(x=>x.IdInvitacion).ToListAsync();
            var roles=await db.UsuarioRoles.AsNoTracking().Where(x=>ids.Contains(x.IdUsuario)).OrderBy(x=>x.IdUsuario).ThenBy(x=>x.IdRol).ToListAsync();
            var maps=await db.ComercioUsuarios.AsNoTracking().Where(x=>ids.Contains(x.IdUsuario)).OrderBy(x=>x.IdComercioUsuario).ToListAsync();
            var companies=await db.LibranzaUsuariosEmpresa.AsNoTracking().Where(x=>ids.Contains(x.IdUsuario)).OrderBy(x=>x.IdUsuarioEmpresa).ToListAsync();
            var requests=await db.ComercioUsuariosSolicitados.AsNoTracking().Where(x=>x.IdUsuarioSolicitado==Request).ToListAsync();
            var audits=await db.Auditorias.AsNoTracking().Where(x=>x.IdUsuario!=null&&ids.Contains(x.IdUsuario.Value)).OrderBy(x=>x.IdAuditoria).ToListAsync();
            return JsonSerializer.Serialize(new{users,persons,access,invitations,roles,maps,companies,requests,audits,money=await MoneyPhoto()});
        }
        public async ValueTask DisposeAsync()
        {
            await using(var db=Open())
            {
                var accounts=await db.AccesosNegocio.Where(x=>x.CreatedByUsuario==Actor&&Actor>0).ToListAsync();
                var users=accounts.Select(x=>x.IdUsuario).Concat(User>0?new[]{User}:Array.Empty<long>()).Distinct().ToArray();var access=accounts.Select(x=>x.IdAcceso).ToArray();
                var people=await db.Usuarios.Where(x=>users.Contains(x.IdUsuario)).Select(x=>x.IdPersona).ToArrayAsync();
                await db.UsuarioTokens.Where(x=>users.Contains(x.IdUsuario)||genericTokenUsers.Contains(x.IdUsuario)).ExecuteDeleteAsync();
                await db.InvitacionesAccesoNegocio.Where(x=>access.Contains(x.IdAcceso)).ExecuteDeleteAsync();
                await db.ComercioUsuarios.Where(x=>x.IdComercioAliado==Ally&&Ally>0&&x.CreatedByUsuario==Actor).ExecuteDeleteAsync();
                await db.LibranzaUsuariosEmpresa.Where(x=>x.CreatedByUsuario==Actor
                    &&(x.IdConvenio==Company&&Company>0||extraCompanies.Contains(x.IdConvenio))).ExecuteDeleteAsync();
                await db.AccesosNegocio.Where(x=>access.Contains(x.IdAcceso)).ExecuteDeleteAsync();
                await db.ComercioUsuariosSolicitados.Where(x=>x.IdComercioAliado==Ally&&Ally>0).ExecuteDeleteAsync();
                await db.ComercioEstablecimientos.Where(x=>x.IdComercioAliado==Ally&&Ally>0).ExecuteDeleteAsync();
                await db.ComerciosAliados.Where(x=>x.IdComercioAliado==Ally&&Ally>0).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.IdComercioExistente,(long?)null));
                await db.Comercios.Where(x=>x.IdComercio==Merchant&&Merchant>0).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.IdWalletComercio,(long?)null));
                await db.WalletSaldos.Where(x=>x.IdWallet==MerchantWallet&&MerchantWallet>0).ExecuteDeleteAsync();
                await db.Wallets.Where(x=>x.IdWallet==MerchantWallet&&MerchantWallet>0).ExecuteDeleteAsync();
                await db.Comercios.Where(x=>x.IdComercio==Merchant&&Merchant>0).ExecuteDeleteAsync();
                await db.ComerciosAliados.Where(x=>x.IdComercioAliado==Ally&&Ally>0).ExecuteDeleteAsync();
                await db.LibranzaEmpresasConvenio.Where(x=>x.IdConvenio==Company&&Company>0||extraCompanies.Contains(x.IdConvenio)).ExecuteDeleteAsync();
                await db.Auditorias.Where(x=>x.IdUsuario==Actor||x.IdUsuario!=null&&users.Contains(x.IdUsuario.Value)).ExecuteDeleteAsync();
                await db.UsuarioRoles.Where(x=>users.Contains(x.IdUsuario)).ExecuteDeleteAsync();
                await db.Usuarios.Where(x=>users.Contains(x.IdUsuario)).ExecuteDeleteAsync();
                await db.Personas.Where(x=>people.Contains(x.IdPersona)).ExecuteDeleteAsync();
                await db.Comercios.Where(x=>reservedMerchants.Contains(x.IdComercio)).ExecuteDeleteAsync();
                await db.Usuarios.Where(x=>reservedUsers.Contains(x.IdUsuario)).ExecuteDeleteAsync();
                await db.Personas.Where(x=>reservedPeople.Contains(x.IdPersona)).ExecuteDeleteAsync();
            }
            await Accounts.DisposeAsync();
            if(previousDemoSnapshot is not null)Assert.Equal(previousDemoSnapshot,await LegacyDemoSnapshot());
        }
    }
    private sealed class CrashAfterActivation:SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData e,int value,CancellationToken ct=default)
        {
            if(e.Context?.ChangeTracker.Entries<AccesoNegocio>().Any(x=>x.Entity.Estado=="ACTIVO")==true)
                throw new InvalidOperationException("Synthetic fault after activation SQL, before transaction commit.");
            return ValueTask.FromResult(value);
        }
    }
}
