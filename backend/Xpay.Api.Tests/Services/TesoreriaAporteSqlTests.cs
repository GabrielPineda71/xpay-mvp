using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// These are real SQL transactions with only fake provider clients. Records are
// append-only and die with the dedicated loopback database, never production.
[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class TesoreriaAporteSqlTests
{
    [TesoreriaSqlTheory]
    [InlineData(null)] [InlineData("LLAVE")]
    public async Task Seis_confirmaciones_guardan_un_solo_prestamo_sin_wallet_o_presupuesto_y_replay_es_estable(string? referencia)
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f=await Fixture.Crear(cs);f.Provider.Reference=referencia;var r=f.Request();
        await using var initial=f.Open(); var walletCount=await initial.Wallets.CountAsync(); var movementCount=await initial.WalletMovimientos.CountAsync();
        var budgets=await initial.TesoreriaPresupuestos.AsNoTracking().OrderBy(x=>x.IdCuentaOperativa).Select(x=>new{x.IdCuentaOperativa,x.FondosAsignados,x.TopeSolicitado,x.Version}).ToListAsync();
        var proof=await f.Proof(initial);
        var responses=await Task.WhenAll(Enumerable.Range(0,6).Select(async _=> { await using var db=f.Open();return await f.Service(db).RegistrarAsync(f.Actor,r,proof,default); }));
        Assert.Single(responses.Select(x=>x.IdAporte).Distinct()); Assert.Single(responses,x=>!x.YaAplicado);
        await using var check=f.Open();
        var gets=f.Provider.Gets;var replay=await f.Service(check).RegistrarAsync(f.Actor,r,null,default);
        Assert.True(replay.YaAplicado);Assert.Equal(responses[0].IdAporte,replay.IdAporte);Assert.Equal(gets,f.Provider.Gets);
        Assert.Equal(1,await check.TesoreriaAportes.CountAsync(x=>x.IdInbox==f.Case));
        Assert.Equal(1,await check.LedgerTransacciones.CountAsync(x=>x.CreadoPor==f.Actor&&x.TipoTransaccion=="TESORERIA_APORTE"));
        var receipt=await check.TesoreriaAportes.SingleAsync(x=>x.IdInbox==f.Case);
        var moves=await check.LedgerMovimientos.Where(x=>x.IdTransaccionLedger==receipt.IdTransaccionLedger).ToListAsync();
        Assert.Equal(2,moves.Count);Assert.Equal(f.Amount,moves.Where(x=>x.Naturaleza=="D").Sum(x=>x.Valor));Assert.Equal(f.Amount,moves.Where(x=>x.Naturaleza=="C").Sum(x=>x.Valor));
        var owner=await check.PassportInboundAsignaciones.SingleAsync(x=>x.PassportPaymentId==f.Payment);
        Assert.Equal(PassportInboundOwnershipService.TesoreriaAporte,owner.Producto);Assert.Equal(f.Case,owner.IdRecurso);
        var inbox=await check.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(x=>x.IdInbox==f.Case);
        Assert.Null(inbox.ReferenciaQr);Assert.Null(inbox.IdWallet);Assert.Equal("OTRO_PRODUCTO",inbox.Motivo);
        Assert.Equal(walletCount,await check.Wallets.CountAsync());Assert.Equal(movementCount,await check.WalletMovimientos.CountAsync());
        Assert.Equal(budgets,await check.TesoreriaPresupuestos.AsNoTracking().OrderBy(x=>x.IdCuentaOperativa).Select(x=>new{x.IdCuentaOperativa,x.FondosAsignados,x.TopeSolicitado,x.Version}).ToListAsync());
        r.ReferenciaSoporte+=" alterado";
        await Assert.ThrowsAsync<IdempotencyConflictException>(()=>f.Service(check).RegistrarAsync(f.Actor,r,null,default));
        Assert.Equal(0,f.Provider.Posts);
    }

    [TesoreriaSqlFact]
    public async Task Recibo_confirmado_entre_lectura_inicial_y_caso_se_recupera_sin_repetir_clasificacion()
    {
        if (!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f = await Fixture.Crear(cs);
        await using var initial = f.Open();
        var walletCount = await initial.Wallets.CountAsync();
        var movementCount = await initial.WalletMovimientos.CountAsync();
        var budgets = await initial.TesoreriaPresupuestos.AsNoTracking().OrderBy(x => x.IdCuentaOperativa)
            .Select(x => new { x.IdCuentaOperativa, x.FondosAsignados, x.TopeSolicitado, x.Version }).ToListAsync();
        var proof = await f.Proof(initial);
        var pause = new PausarPrimeraLecturaInbox();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        await using var slower = f.Open(pause);
        Task<TesoreriaAporteResponse>? pending = null;
        try
        {
            pending = f.Service(slower).RegistrarAsync(f.Actor, f.Request(), proof, deadline.Token);
            await pause.Iniciada.Task.WaitAsync(TimeSpan.FromSeconds(15), deadline.Token);
            // The slower request has already read no receipt, but has not read
            // the inbox yet. Complete the same operation on a separate context.
            Assert.Equal(1, pause.LecturasRecibo);
            Assert.Equal(0, f.Provider.Gets);
            TesoreriaAporteResponse winner;
            await using (var faster = f.Open())
                winner = await f.Service(faster).RegistrarAsync(f.Actor, f.Request(), proof, deadline.Token)
                    .WaitAsync(TimeSpan.FromSeconds(15), deadline.Token);
            Assert.False(winner.YaAplicado);
            Assert.Equal(1, f.Provider.Gets);
            pause.Continuar.TrySetResult();
            var replay = await pending.WaitAsync(TimeSpan.FromSeconds(15), deadline.Token);
            Assert.True(replay.YaAplicado);
            Assert.Equal(winner.IdAporte, replay.IdAporte);
            Assert.Equal(2, pause.LecturasRecibo);
            Assert.Equal(1, f.Provider.Gets);
            Assert.Equal(0, f.Provider.Posts);

            await using var check = f.Open();
            var receipt = Assert.Single(await check.TesoreriaAportes.Where(x => x.IdInbox == f.Case).ToListAsync());
            Assert.Equal(winner.IdAporte, receipt.IdAporte);
            Assert.Equal(1, await check.LedgerTransacciones.CountAsync(x => x.CreadoPor == f.Actor && x.TipoTransaccion == "TESORERIA_APORTE"));
            var moves = await check.LedgerMovimientos.Where(x => x.IdTransaccionLedger == receipt.IdTransaccionLedger).ToListAsync();
            Assert.Equal(2, moves.Count);
            Assert.Equal(f.Amount, moves.Where(x => x.Naturaleza == "D").Sum(x => x.Valor));
            Assert.Equal(f.Amount, moves.Where(x => x.Naturaleza == "C").Sum(x => x.Valor));
            var owner = Assert.Single(await check.PassportInboundAsignaciones.Where(x => x.PassportPaymentId == f.Payment).ToListAsync());
            Assert.Equal(PassportInboundOwnershipService.TesoreriaAporte, owner.Producto);
            Assert.Equal(f.Case, owner.IdRecurso);
            Assert.Equal(walletCount, await check.Wallets.CountAsync());
            Assert.Equal(movementCount, await check.WalletMovimientos.CountAsync());
            Assert.Equal(budgets, await check.TesoreriaPresupuestos.AsNoTracking().OrderBy(x => x.IdCuentaOperativa)
                .Select(x => new { x.IdCuentaOperativa, x.FondosAsignados, x.TopeSolicitado, x.Version }).ToListAsync());

            // Recovery never accepts a different payload, actor, source account
            // or case. A changed, unregistered case still throws the original
            // validation error; it is not turned into a successful replay.
            var altered = f.Request(); altered.ReferenciaSoporte += " alterado";
            await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Service(check).RegistrarAsync(f.Actor, altered, null, deadline.Token));
            var other = await Fixture.Crear(cs);
            await using var otherDb = other.Open();
            await Assert.ThrowsAsync<IdempotencyConflictException>(() => other.Service(otherDb).RegistrarAsync(other.Actor, f.Request(), null, deadline.Token));
            var wrongCase = f.Request(); wrongCase.IdCaso = other.Case;
            await Assert.ThrowsAsync<IdempotencyConflictException>(() => f.Service(check).RegistrarAsync(f.Actor, wrongCase, null, deadline.Token));
            var expectedAccount = f.Config[PassportOptions.EnvOperationalAccountId];
            try
            {
                f.Config[PassportOptions.EnvOperationalAccountId] = Guid.NewGuid().ToString("D");
                await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service(check).RegistrarAsync(f.Actor, f.Request(), null, deadline.Token));
            }
            finally { f.Config[PassportOptions.EnvOperationalAccountId] = expectedAccount; }
            var changed = await otherDb.WalletRecargasBrebInbox.SingleAsync(x => x.IdInbox == other.Case);
            changed.Valor = other.Amount + 1;
            await otherDb.SaveChangesAsync(deadline.Token);
            var otherProof = await other.Proof(otherDb);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => other.Service(otherDb)
                .RegistrarAsync(other.Actor, other.Request(), otherProof, deadline.Token));
            Assert.Equal("El ingreso cambió o ya tiene destinatario. Actualiza y revisa su clasificación.", error.Message);
            Assert.False(await otherDb.TesoreriaAportes.AnyAsync(x => x.IdInbox == other.Case));
            Assert.Equal(0, other.Provider.Gets);
            Assert.Equal(0, other.Provider.Posts);
            Assert.Equal(1, f.Provider.Gets);
        }
        finally
        {
            pause.Continuar.TrySetResult();
            await deadline.CancelAsync();
            if (pending is not null) { try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); } catch { } }
        }
    }

    [TesoreriaSqlFact]
    public async Task Pago_ya_asignado_a_wallet_no_puede_clasificarse_como_empresa()
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f=await Fixture.Crear(cs);await using var db=f.Open();var proof=await f.Proof(db);
        var personaId=await db.Usuarios.Where(u=>u.IdUsuario==f.Actor).Select(u=>u.IdPersona).SingleAsync();
        var persona=await db.Personas.SingleAsync(p=>p.IdPersona==personaId);
        var wallet=new Wallet{IdUnidadNegocio=persona.IdUnidadNegocio,IdPersona=persona.IdPersona,TipoWallet="PERSONA",NombreWallet="Asignación sintética",Estado="ACTIVA",FechaCreacion=DateTime.UtcNow};
        db.Wallets.Add(wallet);await db.SaveChangesAsync();db.WalletSaldos.Add(new(){IdWallet=wallet.IdWallet,FechaActualizacion=DateTime.UtcNow});await db.SaveChangesAsync();
        await using(var tx=await db.Database.BeginTransactionAsync())
        {Assert.True(await new PassportInboundOwnershipService(db).TryClaimAsync(f.Payment,PassportInboundOwnershipService.Recarga,wallet.IdWallet));await tx.CommitAsync();}
        await Assert.ThrowsAsync<IdempotencyConflictException>(()=>f.Service(db).RegistrarAsync(f.Actor,f.Request(),proof,default));
        Assert.False(await db.TesoreriaAportes.AnyAsync(x=>x.IdInbox==f.Case)); Assert.False(await db.LedgerTransacciones.AnyAsync(x=>x.CreadoPor==f.Actor));
        Assert.Equal(PassportInboundOwnershipService.Recarga,(await db.PassportInboundAsignaciones.SingleAsync(x=>x.PassportPaymentId==f.Payment)).Producto);
    }

    [TesoreriaSqlTheory]
    [InlineData("cuenta")] [InlineData("moneda")] [InlineData("estado")] [InlineData("valor")]
    public async Task Respuesta_bancaria_distinta_no_genera_recibo_ni_propietario(string change)
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f=await Fixture.Crear(cs);await using var db=f.Open();var proof=await f.Proof(db);
        f.Provider.Change=change;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Service(db).RegistrarAsync(f.Actor,f.Request(),proof,default));
        Assert.False(await db.TesoreriaAportes.AnyAsync(x=>x.IdInbox==f.Case));Assert.False(await db.PassportInboundAsignaciones.AnyAsync(x=>x.PassportPaymentId==f.Payment));
        Assert.False(await db.LedgerTransacciones.AnyAsync(x=>x.CreadoPor==f.Actor));
    }

    [TesoreriaSqlFact]
    public async Task Pausa_y_rol_revocado_impiden_registro_sin_afectar_otro_ingreso()
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f=await Fixture.Crear(cs);await using var db=f.Open();var proof=await f.Proof(db);var r=f.Request();
        f.Config[TesoreriaAporteService.Clave]="false";
        await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Service(db).RegistrarAsync(f.Actor,r,proof,default)); Assert.Equal(0,f.Provider.Gets);
        f.Config[TesoreriaAporteService.Clave]="true";
        f.Provider.AfterGet=async()=> {await using var revoke=f.Open();await revoke.Usuarios.Where(x=>x.IdUsuario==f.Actor).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Estado,"INACTIVO"));};
        await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>f.Service(db).RegistrarAsync(f.Actor,r,proof,default));
        Assert.False(await db.TesoreriaAportes.AnyAsync(x=>x.IdInbox==f.Case));Assert.False(await db.PassportInboundAsignaciones.AnyAsync(x=>x.PassportPaymentId==f.Payment));
        var row=await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(x=>x.IdInbox==f.Case);Assert.Equal("SIN_REFERENCIA",row.Motivo);Assert.Null(row.IdWallet);
    }

    [TesoreriaSqlFact]
    public async Task Dos_ingresos_se_registran_separados_y_se_excluye_solo_el_aporte_efectivamente_aplicado()
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var first=await Fixture.Crear(cs);var other=await Fixture.Crear(cs);
        await using var db=first.Open();await db.Database.OpenConnectionAsync();
        var before=await TesoreriaObligacionesConsulta.ObtenerAsync(db.Database.GetDbConnection(),null,"SANDBOX");
        var proof=await first.Proof(db);await first.Service(db).RegistrarAsync(first.Actor,first.Request(),proof,default);
        var after=await TesoreriaObligacionesConsulta.ObtenerAsync(db.Database.GetDbConnection(),null,"SANDBOX");
        Assert.Equal(before-first.Amount,after);
        Assert.Null((await db.WalletRecargasBrebInbox.AsNoTracking().SingleAsync(x=>x.IdInbox==other.Case)).IdWallet);
        Assert.False(await db.TesoreriaAportes.AnyAsync(x=>x.IdInbox==other.Case));
        await using var second=other.Open();var proof2=await other.Proof(second);await other.Service(second).RegistrarAsync(other.Actor,other.Request(),proof2,default);
        Assert.Equal(2,await second.TesoreriaAportes.CountAsync(x=>x.IdInbox==first.Case||x.IdInbox==other.Case));
    }

    [TesoreriaSqlFact]
    public async Task Recibo_y_propietario_aplicados_son_inmutables_y_migraciones_reentrantes_no_reescriben_dinero()
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        var f=await Fixture.Crear(cs);await using var db=f.Open();var proof=await f.Proof(db);
        var a=await f.Service(db).RegistrarAsync(f.Actor,f.Request(),proof,default);
        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>db.TesoreriaAportes.Where(x=>x.IdAporte==a.IdAporte).ExecuteDeleteAsync());
        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>db.PassportInboundAsignaciones.Where(x=>x.PassportPaymentId==f.Payment).ExecuteDeleteAsync());
        var counts=(await db.TesoreriaAportes.CountAsync(),await db.LedgerMovimientos.CountAsync(),await db.WalletMovimientos.CountAsync());
        var dir=new DirectoryInfo(AppContext.BaseDirectory);while(dir is not null&&!Directory.Exists(Path.Combine(dir.FullName,"database")))dir=dir.Parent;
        Assert.NotNull(dir);
        foreach(var name in new[]{"073_tesoreria_aportes_empresa.sql","063_comercio_pasarela_qr.sql","073_tesoreria_aportes_empresa.sql"})
            foreach(var batch in Regex.Split(await File.ReadAllTextAsync(Path.Combine(dir!.FullName,"database",name)),@"^\s*GO\s*$",RegexOptions.Multiline|RegexOptions.IgnoreCase))
                if(!string.IsNullOrWhiteSpace(batch)) await db.Database.ExecuteSqlRawAsync(batch);
        Assert.Equal(counts,(await db.TesoreriaAportes.CountAsync(),await db.LedgerMovimientos.CountAsync(),await db.WalletMovimientos.CountAsync()));
    }

    [TesoreriaSqlTheory]
    [InlineData("importe")] [InlineData("trigger")] [InlineData("propietario")]
    public async Task Esquema_debilitado_se_rechaza_sin_repararlo_en_silencio(string cambio)
    {
        if(!TesoreriaSqlPruebas.Conexion(out var cs)) return;
        await using var db=new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
        var dir=new DirectoryInfo(AppContext.BaseDirectory);while(dir is not null&&!Directory.Exists(Path.Combine(dir.FullName,"database")))dir=dir.Parent;
        Assert.NotNull(dir);var ddl=await File.ReadAllTextAsync(Path.Combine(dir!.FullName,"database","073_tesoreria_aportes_empresa.sql"));
        await using var tx=await db.Database.BeginTransactionAsync();
        var mutation=cambio switch {
            "importe"=>"ALTER TABLE dbo.tesoreria_aportes DROP CONSTRAINT CK_tes_aporte_importe; ALTER TABLE dbo.tesoreria_aportes WITH CHECK ADD CONSTRAINT CK_tes_aporte_importe CHECK(1=1)",
            "trigger"=>"ALTER TRIGGER dbo.TR_tes_aporte_inmutable ON dbo.tesoreria_aportes AFTER UPDATE,DELETE AS BEGIN SET NOCOUNT ON; END;",
            _=>"ALTER TABLE dbo.passport_inbound_asignaciones DROP CONSTRAINT ck_passport_inbound_owner; ALTER TABLE dbo.passport_inbound_asignaciones WITH CHECK ADD CONSTRAINT ck_passport_inbound_owner CHECK(producto IN('WALLET_PERSONA','LIBRANZA','PASARELA_COBRO','PASARELA_FIJO','TESORERIA_APORTE','OTRO') AND id_recurso>0)" };
        await db.Database.ExecuteSqlRawAsync(mutation);
        var error=await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>db.Database.ExecuteSqlRawAsync(ddl));
        Assert.Equal(59730,error.Number);
        try{await tx.RollbackAsync();}catch(InvalidOperationException){}
    }

    private sealed class Fixture(string cs)
    {
        internal const string Account="10000000-0000-4000-8000-000000000071";
        internal IConfiguration Config { get; }=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
            [PassportOptions.EnvBaseUrl]="https://api.paas.sandbox.co.passportfintech.com/",[PassportOptions.EnvOperationalAccountId]=Account,
            [PassportOptions.EnvOperationalCustomerId]="20000000-0000-4000-8000-000000000071",[ControlOperacionesFinancieras.ClaveInterruptor]="true",
            [TesoreriaAporteService.Clave]="true",["XPAY_TESORERIA_PREPARACION_HABILITADA"]="true" }).Build();
        internal long Actor,Case;internal decimal Amount=119;internal string Payment=Guid.NewGuid().ToString("D");internal Guid Operation=Guid.NewGuid();
        internal string Hash="";internal Provider Provider=new();
        internal XpayDbContext Open(DbCommandInterceptor? interceptor=null)
        {
            var options = new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs);
            if (interceptor is not null) options.AddInterceptors(interceptor);
            return new(options.Options);
        }
        internal TesoreriaAporteService Service(XpayDbContext db)=>new(db,Config,new(db),new(db,Config),Provider,new(Config,AmbienteXpayTests.Ambiente("Production")),TimeProvider.System);
        internal RegistrarTesoreriaAporteRequest Request()=>new(){IdOperacion=Operation,IdCaso=Case,HuellaRevision=Hash,ValorEsperado=Amount,Origen="PRESTAMO_SOCIOS",ReferenciaSoporte="Soporte sintético de ingreso",ConfirmoFondosEmpresa=true};
        internal async Task<PruebaPinTransaccional> Proof(XpayDbContext db)=>(await PruebaPinTransaccional.AutenticarAsync(db,Actor,"258014")).Prueba??throw new InvalidOperationException("PIN fixture inválido.");
        internal static async Task<Fixture> Crear(string cs)
        {
            var f=new Fixture(cs);var now=DateTime.UtcNow;var suffix=Guid.NewGuid().ToString("N");await using var db=f.Open();
            var unit=await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo='XPAY_COL' AND estado='ACTIVA'").SingleAsync();
            var bank=await db.LedgerCuentas.SingleAsync(x=>x.IdUnidadNegocio==unit&&x.Codigo=="110103"&&x.Estado=="ACTIVA");
            var co=await db.CuentasOperativas.SingleOrDefaultAsync(x=>x.Proveedor=="PASSPORT"&&x.Institucion=="COOPCENTRAL"&&x.Moneda=="COP"&&x.Ambiente=="SANDBOX");
            if(co is null){co=new(){Proveedor="PASSPORT",Institucion="COOPCENTRAL",Moneda="COP",Ambiente="SANDBOX",AccountIdFingerprint=Fingerprint.Compute(Account),ConfigKeyReference=PassportOptions.EnvOperationalAccountId,IdCuentaLedger=bank.IdCuenta,Estado="ACTIVA",FechaCreacion=now};db.CuentasOperativas.Add(co);await db.SaveChangesAsync();}
            Assert.Equal(Fingerprint.Compute(Account),co.AccountIdFingerprint);
            var p=new Persona{IdUnidadNegocio=unit,TipoDocumento="CC",NumeroDocumento="AP-"+suffix[..16],PrimerNombre="APORTE",PrimerApellido="SINTETICO",Estado="ACTIVA",FechaCreacion=now};db.Personas.Add(p);await db.SaveChangesAsync();
            var u=new Usuario{IdPersona=p.IdPersona,NombreUsuario="tes_aporte_"+suffix,PasswordHash="synthetic-no-login",Estado="ACTIVO",EmailVerificado=true,FechaCreacion=now};db.Usuarios.Add(u);await db.SaveChangesAsync();f.Actor=u.IdUsuario;
            var role=await db.Roles.SingleAsync(x=>x.Codigo=="SUPERUSUARIO"&&x.Estado=="ACTIVO");db.UsuarioRoles.Add(new(){IdUsuario=u.IdUsuario,IdRol=role.IdRol,Estado="ACTIVO",FechaAsignacion=now});
            db.PinesTransaccionales.Add(new(){IdUsuario=u.IdUsuario,PinHash=BCrypt.Net.BCrypt.HashPassword("258014"),LongitudPin=6,Estado=EstadosPin.Activo,FechaCreacion=now});
            var row=new WalletRecargaBrebInbox{PassportPaymentId=f.Payment,PassportAccountId=Account,Valor=f.Amount,Moneda="COP",Direccion="INBOUND",EstadoPassport="SETTLED",Estado="REQUIERE_REVISION",Motivo="SIN_REFERENCIA",Fuente=WalletRecargaBrebInboxService.Consulta,FechaUltimaConsulta=now,FechaCreacion=now,FechaActualizacion=now};
            db.WalletRecargasBrebInbox.Add(row);await db.SaveChangesAsync();
            f.Case=row.IdInbox;
            // Use the same fresh persisted snapshot returned to the browser.
            // Reload can retain a numerically equal decimal with its original
            // scale, which is not the serialized database representation.
            var snapshot=await f.Service(db).CasoAsync(f.Actor,f.Case,default);
            Assert.True(snapshot.PuedeRegistrar);Assert.Equal(f.Amount,snapshot.Valor);
            f.Hash=snapshot.HuellaRevision;f.Provider.Payment=f.Payment;f.Provider.Amount=f.Amount;return f;
        }
    }
    private sealed class Provider:IPassportPaymentClient
    {
        internal int Gets,Posts;internal string Payment="",Change="";internal string? Reference;internal decimal Amount;internal Func<Task>? AfterGet;
        public Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request,CancellationToken ct=default){Interlocked.Increment(ref Posts);throw new InvalidOperationException("No POST in an inflow classification.");}
        public async Task<PassportPaymentResponse> RetrievePaymentAsync(string id,CancellationToken ct=default)
        {Interlocked.Increment(ref Gets);Assert.Equal(Payment,id);if(AfterGet is not null)await AfterGet();return new(){Id=Payment,AccountId=Change=="cuenta"?Guid.NewGuid().ToString("D"):Fixture.Account,Status=Change=="estado"?"PROCESSING":"SETTLED",Direction="INBOUND",QrCodeReference=Reference,Amount=new(){Value=Change=="valor"?Amount+1:Amount,Currency=Change=="moneda"?"USD":"COP"}};}
    }

    private sealed class PausarPrimeraLecturaInbox : DbCommandInterceptor
    {
        private int lecturasRecibo;
        public int LecturasRecibo => Volatile.Read(ref lecturasRecibo);
        public TaskCompletionSource Iniciada { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Continuar { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("FROM [tesoreria_aportes]", StringComparison.Ordinal))
                Interlocked.Increment(ref lecturasRecibo);
            if (command.CommandText.Contains("FROM [wallet_recargas_breb_inbox]", StringComparison.Ordinal)
                && Iniciada.TrySetResult())
                await Continuar.Task.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);
            return result;
        }
    }
}
