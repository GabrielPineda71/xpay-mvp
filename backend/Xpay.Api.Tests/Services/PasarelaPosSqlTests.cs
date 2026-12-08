using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
public sealed class PasarelaPosSqlTests
{
    [Fact]
    public async Task Factura_POS_con_dos_GUID_concurrentes_emite_un_solo_QR_y_el_conflicto_no_mueve_dinero()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();
        var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CobroPasarelaResponse?> Crear()
        {
            await start.Task;await using var db=f.Abrir();
            try{return await f.Core(db).CrearAsync(f.Scope,new(5000,"Factura-POS-sintetica",IdEstablecimiento:f.Sede),Guid.NewGuid());}
            catch(PasarelaPedidoExistenteException){return null;}
        }
        var a=Crear();var b=Crear();start.SetResult();
        var results=await Task.WhenAll(a,b).WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(results,x=>x is not null);Assert.Single(f.QrFake.Requests);
        await using var read=f.Abrir();
        Assert.Equal(1,await read.PasarelaCobros.CountAsync(x=>x.IdComercio==f.Comercio));
        Assert.Equal(0m,await read.WalletSaldos.Where(x=>x.IdWallet==f.Wallet).Select(x=>x.SaldoDisponible).SingleAsync());
        Assert.False(await read.WalletMovimientos.AnyAsync(x=>x.IdWallet==f.Wallet));
    }

    [Fact]
    public async Task Respuesta_perdida_POS_conserva_factura_GUID_y_QR_sin_admitir_otro_intento_para_la_misma_factura()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();f.QrFake.LoseResponse=true;
        var intent=Guid.NewGuid();var request=new CrearCobroPasarelaRequest(5000,"Factura-Respuesta-Perdida",IdEstablecimiento:f.Sede);
        await using(var db=f.Abrir())
        {
            var original=await f.Core(db).CrearAsync(f.Scope,request,intent);
            Assert.Equal("GENERATION_UNCERTAIN",original.Estado);
            f.QrFake.LoseResponse=false;
            var replay=await f.Core(db).CrearAsync(f.Scope,request,intent);
            Assert.Equal(original.IdPublico,replay.IdPublico);Assert.Equal(original.ReferenciaPedido,replay.ReferenciaPedido);
            await Assert.ThrowsAsync<PasarelaPedidoExistenteException>(()=>f.Core(db).CrearAsync(f.Scope,request,Guid.NewGuid()));
        }
        Assert.Single(f.QrFake.Requests);
        await using var read=f.Abrir();Assert.Equal(1,await read.PasarelaCobros.CountAsync(x=>x.IdComercio==f.Comercio));
    }

    [Fact]
    public async Task Referencia_POS_preserva_ochenta_caracteres_y_case_BIN2_y_separa_sedes()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();await using var db=f.Abrir();
        var reference=new string('A',79)+"x";var differentCase=new string('A',79)+"X";
        var otherSite=new ComercioEstablecimiento{IdComercioAliado=f.Aliado,NombreEstablecimiento="Otra sede sintética",Estado="ACTIVO",CreatedAt=DateTime.UtcNow};
        db.ComercioEstablecimientos.Add(otherSite);await db.SaveChangesAsync();
        var first=await f.Core(db).CrearAsync(f.Scope,new(5000,reference,IdEstablecimiento:f.Sede),Guid.NewGuid());
        var second=await f.Core(db).CrearAsync(f.Scope,new(5000,differentCase,IdEstablecimiento:f.Sede),Guid.NewGuid());
        var other=await f.Core(db).CrearAsync(f.Scope,new(5000,reference,IdEstablecimiento:otherSite.IdEstablecimiento),Guid.NewGuid());
        Assert.Equal(reference,first.ReferenciaPedido);Assert.Equal(differentCase,second.ReferenciaPedido);
        Assert.Equal(3,new[]{first.IdPublico,second.IdPublico,other.IdPublico}.Distinct().Count());
        await Assert.ThrowsAsync<PasarelaPedidoExistenteException>(()=>f.Core(db).CrearAsync(f.Scope,new(5000,reference,IdEstablecimiento:f.Sede),Guid.NewGuid()));
        Assert.Equal(3,f.QrFake.Requests.Count);
    }

    [Fact]
    public async Task Indice_SQL_impide_factura_POS_duplicada_aunque_se_omita_el_servicio()
    {
        if(!PasarelaSqlFixture.Conexion(out var cs))return;
        await using var f=new PasarelaSqlFixture(cs);await f.SembrarAsync();var first=await f.CrearAsync();
        await using var db=f.Abrir();var copy=await db.PasarelaCobros.AsNoTracking().SingleAsync(x=>x.IdPublico==first.IdPublico);
        copy.IdCobro=0;copy.IdPublico=Guid.NewGuid();copy.IdempotencyKey=Guid.NewGuid();
        copy.ReferenciaQr="C"+Guid.NewGuid().ToString("N")[..16].ToUpperInvariant();
        copy.TokenHash=System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        db.PasarelaCobros.Add(copy);
        var error=await Assert.ThrowsAsync<DbUpdateException>(()=>db.SaveChangesAsync());
        Assert.Contains(((SqlException)error.InnerException!).Number,new[]{2601,2627});
        await using var read=f.Abrir();Assert.Equal(1,await read.PasarelaCobros.CountAsync(x=>x.IdComercio==f.Comercio));
        Assert.Single(f.QrFake.Requests);
    }
}
