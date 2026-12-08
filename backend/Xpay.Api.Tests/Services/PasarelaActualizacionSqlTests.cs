using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
public sealed class PasarelaActualizacionSqlTests
{
    [Fact]
    public async Task Reentrada_063_064_065_068_preserva_acceso_066_destino_067_y_dinero_sin_crear_permisos()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();await f.HacerOperadorTipadoAsync();
        var order=await f.CrearAsync();await using var db=f.Abrir();var now=DateTime.UtcNow;
        var destination=new PassportBrebDestinoOperacion{IdDestinoOperacion=Guid.NewGuid(),IdUsuarioActor=f.Usuario,IdWallet=f.Wallet,
            TipoSujeto="COMERCIO",IdComercio=f.Comercio,Monto=5000m,Moneda="COP",KeyType="BCODE",KeyValueHash=new string('a',64),
            KeyValueMasked="***0001",TitularNombreMasked="SYNTHETIC ***",EntidadFinanciera="SYNTHETIC BANK",CuentaMasked="***0001",
            PassportResolutionId=Guid.NewGuid().ToString("D"),FechaCreacion=now,FechaExpiracion=now.AddMinutes(5)};
        db.PassportBrebDestinosOperacion.Add(destination);await db.SaveChangesAsync();
        async Task<string> Photo()=>JsonSerializer.Serialize(new{
            access=await db.AccesosNegocio.AsNoTracking().SingleAsync(x=>x.IdUsuario==f.Usuario),
            user=await db.Usuarios.AsNoTracking().SingleAsync(x=>x.IdUsuario==f.Usuario),
            roles=await db.UsuarioRoles.AsNoTracking().Where(x=>x.IdUsuario==f.Usuario).OrderBy(x=>x.IdRol).ToListAsync(),
            destination=await db.PassportBrebDestinosOperacion.AsNoTracking().SingleAsync(x=>x.IdDestinoOperacion==destination.IdDestinoOperacion),
            order=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==order.IdPublico),
            balance=await db.WalletSaldos.AsNoTracking().SingleAsync(x=>x.IdWallet==f.Wallet),
            movements=await db.WalletMovimientos.CountAsync(x=>x.IdWallet==f.Wallet)});
        var before=await Photo();var roleCount=await db.UsuarioRoles.CountAsync();
        await db.Database.OpenConnectionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("DECLARE @catalog sysname=DB_NAME(); EXEC sys.sp_set_session_context @key=N'XPAY_PRIVATE_PILOT_DDL',@value=@catalog;");
            foreach(var file in new[]{"063_comercio_pasarela_qr.sql","064_pasarela_integraciones.sql","065_pasarela_piloto_privado.sql","068_pasarela_factura_pos_unica.sql"})
            {var script=await Script(file);await Execute(db,script);await Execute(db,script);}
            Assert.Equal(before,await Photo());Assert.Equal(roleCount,await db.UsuarioRoles.CountAsync());
        }
        finally{await db.Database.CloseConnectionAsync();}
        Assert.Single(f.QrFake.Requests);
    }

    [Theory]
    [InlineData("CK_pasarela_integraciones_estado","pasarela_integraciones")]
    [InlineData("CK_pasarela_notificaciones_estado","pasarela_notificaciones")]
    [InlineData("CK_pasarela_notificaciones_intentos","pasarela_notificaciones")]
    [InlineData("CK_pasarela_notificaciones_json","pasarela_notificaciones")]
    public async Task Reentrada_064_rechaza_CHECK_debilitado_aunque_nombre_y_confianza_se_conserven(string constraint,string table)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var db=Open(cs);await using var tx=await db.Database.BeginTransactionAsync();
        try
        {
            // Both identifiers are fixed InlineData, never application/user input.
            using(var mutation=new SqlCommand($"ALTER TABLE dbo.[{table}] DROP CONSTRAINT [{constraint}]; ALTER TABLE dbo.[{table}] WITH CHECK ADD CONSTRAINT [{constraint}] CHECK(1=1);",
                (SqlConnection)db.Database.GetDbConnection(),(SqlTransaction)tx.GetDbTransaction()))
                await mutation.ExecuteNonQueryAsync();
            var script=await Script("064_pasarela_integraciones.sql");
            var error=await Assert.ThrowsAsync<SqlException>(()=>Execute(db,script));
            Assert.Equal(51064,error.Number);
        }
        finally{await Rollback(tx);}
    }

    [Fact]
    public async Task Reentrada_065_rechaza_cambio_de_case_en_literal_BIN2_sin_reparar_filas()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var db=Open(cs);await using var tx=await db.Database.BeginTransactionAsync();
        try
        {
            await db.Database.ExecuteSqlRawAsync("DECLARE @catalog sysname=DB_NAME(); EXEC sys.sp_set_session_context @key=N'XPAY_PRIVATE_PILOT_DDL',@value=@catalog; ALTER TABLE dbo.pasarela_piloto_outbox DROP CONSTRAINT CK_private_pilot_job_tipo; ALTER TABLE dbo.pasarela_piloto_outbox WITH CHECK ADD CONSTRAINT CK_private_pilot_job_tipo CHECK(Tipo IN('recover','FULFILL'));");
            var script=await Script("065_pasarela_piloto_privado.sql");
            var error=await Assert.ThrowsAsync<SqlException>(()=>Execute(db,script));Assert.Equal(51003,error.Number);
        }
        finally{await Rollback(tx);}
    }

    [Theory]
    [InlineData("no_unico")]
    [InlineData("otra_columna")]
    [InlineData("otro_filtro")]
    public async Task Reentrada_068_rechaza_unicidad_POS_alterada_sin_recrear_el_indice(string change)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var db=Open(cs);await using var tx=await db.Database.BeginTransactionAsync();
        try
        {
            var create=change switch{
                "no_unico"=>"CREATE INDEX uq_pasarela_cobro_pedido_pos ON dbo.comercio_pasarela_cobros(id_comercio,id_establecimiento,referencia_pedido) WHERE id_integracion IS NULL;",
                "otra_columna"=>"CREATE UNIQUE INDEX uq_pasarela_cobro_pedido_pos ON dbo.comercio_pasarela_cobros(id_publico) WHERE id_integracion IS NULL;",
                _=>"CREATE UNIQUE INDEX uq_pasarela_cobro_pedido_pos ON dbo.comercio_pasarela_cobros(id_comercio,id_establecimiento,referencia_pedido) WHERE id_integracion IS NOT NULL;"};
            await db.Database.ExecuteSqlRawAsync("DROP INDEX uq_pasarela_cobro_pedido_pos ON dbo.comercio_pasarela_cobros;"+create);
            var script=await Script("068_pasarela_factura_pos_unica.sql");
            var error=await Assert.ThrowsAsync<SqlException>(()=>Execute(db,script));Assert.Equal(51068,error.Number);
        }
        finally{await Rollback(tx);}
    }

    private static XpayDbContext Open(string cs)=>new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
    private static async Task Rollback(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx)
    {try{await tx.RollbackAsync();}catch(InvalidOperationException){}}
    private static async Task Execute(XpayDbContext db,string script)
    {foreach(var batch in Regex.Split(script,@"^\s*GO\s*$",RegexOptions.Multiline|RegexOptions.IgnoreCase))if(!string.IsNullOrWhiteSpace(batch))await db.Database.ExecuteSqlRawAsync(batch);}
    private static async Task<string> Script(string name)
    {
        var path=new DirectoryInfo(AppContext.BaseDirectory);while(path is not null&&!Directory.Exists(Path.Combine(path.FullName,"database")))path=path.Parent;
        Assert.NotNull(path);return await File.ReadAllTextAsync(Path.Combine(path!.FullName,"database",name));
    }
}
