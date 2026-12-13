using System.Net;
using System.Text.Json;
using Xpay.Api.Integrations.Passport;
using Xunit;

namespace Xpay.Api.Tests.Integrations.Passport;

// Real production transport with a synthetic handler; never reaches a provider.
public sealed class PassportKeyValueResolutionTests
{
    private static PassportKeyClient Client(FakeHttpMessageHandler handler)=>new(new PassportHttpClient(
        new FakeHttpClientFactory(handler),new FakePassportTokenProvider(),
        new FakeConfiguration(new Dictionary<string,string?>{
            [PassportOptions.EnvBaseUrl]="https://passport.test",[PassportOptions.EnvClientId]="synthetic-client",
            [PassportOptions.EnvClientSecret]="synthetic-secret"}),new CapturingLogger<PassportHttpClient>()));

    [Theory]
    [InlineData("3001234567")] [InlineData("0012345678")] [InlineData("0000012345")]
    [InlineData("persona@example.test")] [InlineData("@SYNTHETIC01")]
    public async Task Resuelve_valor_exactamente_una_vez_sin_key_type_nulo_ni_predeterminado(string value)
    {
        var handler=new FakeHttpMessageHandler(()=>FakeHttpMessageHandler.Json(HttpStatusCode.OK,"{\"id\":\"synthetic-resolution\"}"));
        await Client(handler).ResolveKeyValueAsync(new("synthetic-customer",new(value)));
        Assert.Equal(1,handler.CallCount);Assert.Equal(HttpMethod.Post,handler.LastRequest!.Method);
        Assert.Equal("https://passport.test/v1/resolve-key",handler.LastRequest.RequestUri!.AbsoluteUri);
        using var json=JsonDocument.Parse(handler.LastRequestBody!);
        Assert.Equal(new[]{"customer_id","key"},json.RootElement.EnumerateObject().Select(x=>x.Name).ToArray());
        var key=json.RootElement.GetProperty("key");
        Assert.Equal(new[]{"key_value"},key.EnumerateObject().Select(x=>x.Name).ToArray());
        Assert.Equal(value,key.GetProperty("key_value").GetString());
        Assert.False(key.TryGetProperty("key_type",out _));
    }

    [Fact]
    public async Task Solicitud_incompleta_no_accede_a_HTTP()
    {
        var handler=new FakeHttpMessageHandler(()=>throw new InvalidOperationException("Must not send."));var client=Client(handler);
        await Assert.ThrowsAsync<ArgumentNullException>(()=>client.ResolveKeyValueAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(()=>client.ResolveKeyValueAsync(new("",new("3001234567"))));
        await Assert.ThrowsAsync<ArgumentException>(()=>client.ResolveKeyValueAsync(new("synthetic-customer",null!)));
        await Assert.ThrowsAsync<ArgumentException>(()=>client.ResolveKeyValueAsync(new("synthetic-customer",new(" "))));
        Assert.Equal(0,handler.CallCount);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)] [InlineData(HttpStatusCode.NotFound)] [InlineData(HttpStatusCode.InternalServerError)]
    public async Task Rechazo_no_prueba_tipos_alternativos_ni_repite_resolucion(HttpStatusCode status)
    {
        var handler=new FakeHttpMessageHandler(()=>FakeHttpMessageHandler.Json(status,"{\"error\":\"synthetic\"}"));
        await Assert.ThrowsAsync<PassportTransportException>(()=>Client(handler).ResolveKeyValueAsync(new("synthetic-customer",new("3001234567"))));
        Assert.Equal(1,handler.CallCount);
        Assert.DoesNotContain("key_type",handler.LastRequestBody!);
    }

    [Fact]
    public async Task Respuesta_sin_resolucion_es_inutilizable_y_no_reintenta()
    {
        var handler=new FakeHttpMessageHandler(()=>FakeHttpMessageHandler.Json(HttpStatusCode.OK,"{}"));
        var error=await Assert.ThrowsAsync<PassportProtocolException>(()=>Client(handler).ResolveKeyValueAsync(new("synthetic-customer",new("3001234567"))));
        Assert.Equal(1,handler.CallCount);Assert.DoesNotContain("3001234567",error.Message);Assert.DoesNotContain("synthetic-customer",error.Message);
    }

    [Fact]
    public async Task Implementacion_anterior_sin_resolucion_automatica_falla_cerrado_sin_fallback()
    {
        var legacy=new LegacyKeyClient();IPassportKeyClient client=legacy;
        await Assert.ThrowsAsync<NotSupportedException>(async()=>await client.ResolveKeyValueAsync(new("synthetic-customer",new("3001234567"))));
        Assert.Equal(0,legacy.TypedLookups);
    }

    private sealed class LegacyKeyClient : IPassportKeyClient
    {
        internal int TypedLookups;
        public Task<PassportResolveKeyResponse> ResolveKeyAsync(PassportResolveKeyRequest request,CancellationToken ct=default)
        {TypedLookups++;return Task.FromResult(new PassportResolveKeyResponse{Id="synthetic-legacy-resolution"});}
        public Task<PassportKeyResponse> CreateKeyAsync(PassportCreateKeyRequest request,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<PassportKeyResponse> SuspendKeyAsync(string id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<PassportKeyResponse> ActivateKeyAsync(string id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task DeleteKeyAsync(string id,CancellationToken ct=default)=>throw new NotSupportedException();
        public Task<PassportListKeysResponse> ListKeysAsync(string id,PassportKeyType type,string value,CancellationToken ct=default)=>throw new NotSupportedException();
    }
}
