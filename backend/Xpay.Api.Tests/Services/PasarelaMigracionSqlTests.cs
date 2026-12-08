using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Data;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category","ContinuidadQaSql")]
public sealed class PasarelaMigracionSqlTests
{
    [Theory]
    [InlineData("cobro")]
    [InlineData("fijo")]
    public async Task QR_Unicode_preserva_8192_caracteres_y_el_esquema_rechaza_8193(string target)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();await using var db=f.Abrir();
        var maximo=new string('Ñ',8192);var demasiado=maximo+"Ñ";
        if(target=="cobro")
        {
            var response=await f.CrearAsync();var row=db.PasarelaCobros.Where(x=>x.IdPublico==response.IdPublico);
            await row.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.QrData,maximo));
            Assert.Equal(maximo,await row.AsNoTracking().Select(x=>x.QrData).SingleAsync());
            var error=await Assert.ThrowsAsync<SqlException>(()=>row.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.QrData,demasiado)));Assert.Equal(547,error.Number);
        }
        else
        {
            var response=await f.Core(db).CrearQrFijoAsync(f.Scope,new("Unicode sintético",f.Sede),Guid.NewGuid());
            var row=db.PasarelaQrsFijos.Where(x=>x.IdPublico==response.IdPublico);
            await row.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.QrData,maximo));
            Assert.Equal(maximo,await row.AsNoTracking().Select(x=>x.QrData).SingleAsync());
            var error=await Assert.ThrowsAsync<SqlException>(()=>row.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.QrData,demasiado)));Assert.Equal(547,error.Number);
        }
    }
    [Fact]
    public async Task Migracion_repetida_preserva_intenciones_saldos_y_comprobantes_sin_activar_comercios()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var c=await f.CrearAsync();
        await using var db=f.Abrir();var before=JsonSerializer.Serialize(await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==c.IdPublico));
        var roles=await db.UsuarioRoles.CountAsync();var saldos=await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync();
        var script=await ScriptAsync();await EjecutarAsync(db,script);await EjecutarAsync(db,script);
        Assert.Equal(before,JsonSerializer.Serialize(await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==c.IdPublico)));
        Assert.Equal(roles,await db.UsuarioRoles.CountAsync());Assert.Equal(saldos,await db.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
    }
    [Theory]
    [InlineData("columna")]
    [InlineData("filtro")]
    [InlineData("check")]
    [InlineData("literal_corchetes")]
    [InlineData("literal_espacios")]
    [InlineData("filtro_literal_espacios")]
    public async Task Deriva_de_unicidad_o_validacion_falla_sin_repararla(string caso)
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var db=new XpayDbContext(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
        var script=await ScriptAsync();await using var tx=await db.Database.BeginTransactionAsync();
        var mutation=caso switch
        {
            "columna"=>"DROP INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos; CREATE UNIQUE INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos(id_publico) WHERE id_cobro IS NOT NULL AND estado='PAID';",
            "filtro"=>"DROP INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos; CREATE UNIQUE INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos(id_cobro) WHERE id_cobro IS NOT NULL AND estado='REVIEW';",
            "filtro_literal_espacios"=>"DROP INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos; CREATE UNIQUE INDEX uq_pasarela_pago_cobro ON dbo.comercio_pasarela_pagos(id_cobro) WHERE id_cobro IS NOT NULL AND estado='P AID';",
            "literal_corchetes"=>"ALTER TABLE dbo.comercio_pasarela_cobros DROP CONSTRAINT ck_pasarela_cobro_ref; ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_ref CHECK(DATALENGTH(referencia_qr)=17 AND LEFT(referencia_qr,1)='C' AND referencia_qr COLLATE Latin1_General_100_BIN2 NOT LIKE '%^0-9A-OQ-Z%');",
            "literal_espacios"=>"ALTER TABLE dbo.comercio_pasarela_cobros DROP CONSTRAINT ck_pasarela_cobro_estado; ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_estado CHECK(estado IN ('C REATING','PENDING','PAID','EXPIRED','CANCELLED','REVIEW','GENERATION_UNCERTAIN'));",
            _=>"ALTER TABLE dbo.comercio_pasarela_cobros DROP CONSTRAINT ck_pasarela_cobro_monto; ALTER TABLE dbo.comercio_pasarela_cobros WITH CHECK ADD CONSTRAINT ck_pasarela_cobro_monto CHECK(monto>=0 AND moneda='COP');"
        };
        try
        {
            await db.Database.ExecuteSqlRawAsync(mutation);
            var error=await Assert.ThrowsAsync<SqlException>(()=>EjecutarAsync(db,script));Assert.Equal(51063,error.Number);
        }
        finally{try{await tx.RollbackAsync();}catch(InvalidOperationException){}}
    }
    private static async Task EjecutarAsync(XpayDbContext db,string script)
    {foreach(var batch in Regex.Split(script,@"^\s*GO\s*$",RegexOptions.Multiline|RegexOptions.IgnoreCase))if(!string.IsNullOrWhiteSpace(batch))await db.Database.ExecuteSqlRawAsync(batch);}
    private static async Task<string> ScriptAsync()
    {
        var path=new DirectoryInfo(AppContext.BaseDirectory);while(path is not null&&!Directory.Exists(Path.Combine(path.FullName,"database")))path=path.Parent;
        Assert.NotNull(path);return await File.ReadAllTextAsync(Path.Combine(path!.FullName,"database","063_comercio_pasarela_qr.sql"));
    }
}
