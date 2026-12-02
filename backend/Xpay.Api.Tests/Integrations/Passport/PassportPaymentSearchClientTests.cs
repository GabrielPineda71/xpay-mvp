using Xpay.Api.Integrations.Passport;
using Xpay.Api.Services;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Xpay.Api.Tests.Integrations.Passport;

public sealed class PassportPaymentSearchClientTests
{
    private const string Account="11111111-1111-4111-8111-111111111111";
    [Fact]
    public async Task Listado_acota_cuenta_direccion_estado_tiempo_y_snapshot_sin_POST()
    {
        var fake=new Fake();var client=new PassportPaymentSearchClient(fake);
        fake.Response.PaginationInfo!.FirstRequestTimestamp="2026-01-02T00:00:01.123456789Z";
        await client.ListInboundSettledAsync(Account,new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc),new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc),1,10,"2026-01-02T00:00:01.123456789Z");
        Assert.Contains("account_id="+Account,fake.Path);Assert.Contains("direction=INBOUND&status=SETTLED",fake.Path);
        Assert.Contains("updated_at_after=2026-01-01T00%3A00%3A00.0000000%2B00%3A00",fake.Path);Assert.Contains("updated_at_before=2026-01-02T00%3A00%3A00.0000000%2B00%3A00",fake.Path);
        Assert.DoesNotContain("updated_at_after.seconds",fake.Path);
        Assert.Contains("page_params.first_request_timestamp=2026-01-02T00%3A00%3A01.123456789Z",fake.Path);
        Assert.DoesNotContain("first_request_timestamp.seconds",fake.Path);Assert.Equal(1,fake.GetCalls);
    }
    [Fact]
    public async Task Primera_pagina_vacia_admite_el_contrato_real_current_page_cero_sin_inventar_pagos()
    {
        var f=new Fake();f.Response.PaginationInfo!.CurrentPage=0;f.Response.PaginationInfo.TotalPages=0;
        var r=await new PassportPaymentSearchClient(f).ListInboundSettledAsync(
            Account,DateTime.UtcNow.AddHours(-1),DateTime.UtcNow,1,10,null);
        Assert.Empty(r.Payments!);Assert.Equal(0,r.PaginationInfo!.TotalElements);
    }
    [Theory]
    [InlineData("pagina_desaparecida")]
    [InlineData("snapshot_cambiado")]
    public async Task Pagina_posterior_no_puede_terminar_el_barrido_sin_el_snapshot_original(string caso)
    {
        const string snapshot="2026-01-02T00:00:01.123456789Z";
        var f=new Fake();f.Response.PaginationInfo!.CurrentPage=2;
        f.Response.PaginationInfo.FirstRequestTimestamp=snapshot;
        if(caso=="pagina_desaparecida")f.Response.PaginationInfo.TotalPages=0;
        else
        {
            f.Response.PaginationInfo.TotalPages=2;f.Response.PaginationInfo.TotalElements=2;
            f.Response.PaginationInfo.FirstRequestTimestamp="2026-01-02T00:00:02.123456789Z";
            f.Response.Payments=[new(){Id="22222222-2222-4222-8222-222222222222"}];
        }
        await Assert.ThrowsAsync<PassportProtocolException>(()=>new PassportPaymentSearchClient(f).ListInboundSettledAsync(
            Account,new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc),new DateTime(2026,1,2,0,0,0,DateTimeKind.Utc),2,1,snapshot));
    }
    [Theory]
    [InlineData("sin_coleccion")][InlineData("sin_paginacion")][InlineData("pagina_incorrecta")][InlineData("total_incoherente")][InlineData("snapshot_ausente")]
    public async Task Listado_incompleto_no_se_interpreta_como_barrido_exitoso(string caso)
    {
        var f=new Fake();switch(caso)
        {
            case "sin_coleccion":f.Response.Payments=null;break;
            case "sin_paginacion":f.Response.PaginationInfo=null;break;
            case "pagina_incorrecta":f.Response.PaginationInfo!.CurrentPage=2;break;
            case "total_incoherente":f.Response.PaginationInfo!.TotalElements=1;break;
            case "snapshot_ausente":f.Response.PaginationInfo!.TotalPages=2;f.Response.PaginationInfo.TotalElements=11;break;
        }
        await Assert.ThrowsAsync<PassportProtocolException>(()=>new PassportPaymentSearchClient(f).ListInboundSettledAsync(Account,DateTime.UtcNow.AddHours(-1),DateTime.UtcNow,1,10,null));
    }
    [Fact]
    public void Worker_no_se_habilita_por_omision_ni_sin_fecha_credenciales_y_scope()
    {
        var values=new Dictionary<string,string?>();IConfiguration C()=>new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        Assert.Null(WalletRecargaBrebReconciliationOptions.FromConfiguration(C()));values[WalletRecargaBrebReconciliationOptions.Enabled]="true";
        Assert.Null(WalletRecargaBrebReconciliationOptions.FromConfiguration(C()));values[PassportOptions.EnvOperationalAccountId]=Account;values[WalletRecargaBrebReconciliationOptions.Start]="2026-01-01T00:00:00Z";
        Assert.Null(WalletRecargaBrebReconciliationOptions.FromConfiguration(C()));values[PassportOptions.EnvBaseUrl]="https://synthetic.invalid";values[PassportOptions.EnvClientId]="synthetic-not-a-credential";values[PassportOptions.EnvClientSecret]="synthetic-not-a-credential";
        Assert.NotNull(WalletRecargaBrebReconciliationOptions.FromConfiguration(C()));values["WALLET_RECARGA_RECONCILIATION_REQUEST_DELAY_MS"]="0";
        Assert.Null(WalletRecargaBrebReconciliationOptions.FromConfiguration(C()));
    }
    private sealed class Fake:IPassportHttpClient
    {
        public string? Path{get;private set;}public int GetCalls{get;private set;}
        public PassportListPaymentsResponse Response{get;}=new(){Payments=[],PaginationInfo=new(){CurrentPage=1,TotalPages=1,TotalElements=0}};
        public Task<T?> GetAsync<T>(string relativePath,CancellationToken ct=default){Path=relativePath;GetCalls++;return Task.FromResult((T?)(object)Response);}
        public Task<TResponse?> PostAsync<TRequest,TResponse>(string path,TRequest body,CancellationToken ct=default)=>throw new InvalidOperationException("No se permite crear pagos.");
        public Task<(TResponse? Response,string? RawResponseJson)> PostWithRawCaptureAsync<TRequest,TResponse>(string path,TRequest body,CancellationToken ct=default)=>throw new InvalidOperationException();
        public Task<T?> PatchAsync<T>(string path,T body,CancellationToken ct=default)=>throw new InvalidOperationException();
        public Task<T?> PatchAsync<T>(string path,object body,CancellationToken ct=default)=>throw new InvalidOperationException();
        public Task<T?> PatchAsync<T>(string path,CancellationToken ct=default)=>throw new InvalidOperationException();
        public Task DeleteAsync(string path,CancellationToken ct=default)=>throw new InvalidOperationException();
    }
}
