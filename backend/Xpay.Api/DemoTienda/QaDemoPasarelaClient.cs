using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xpay.Api.DTOs;

namespace Xpay.Api.DemoTienda;

public sealed record QaDemoSnapshot(Guid IdIntegracion,long IdComercio,string TiendaOrigen,CobroPasarelaResponse Cobro);
public interface IQaDemoPasarelaClient
{
    Task<QaDemoSnapshot?> CrearAsync(QaDemoPedido pedido,string retorno,CancellationToken ct);
    Task<QaDemoSnapshot?> RecuperarAsync(Guid intento,CancellationToken ct);
    Task<QaDemoSnapshot?> ObtenerAsync(Guid cobro,CancellationToken ct);
}

// This merchant is a genuine HTTPS REST consumer; no reference to core services.
public sealed class QaDemoPasarelaClient(HttpClient http,QaDemoTiendaPolicy policy) : IQaDemoPasarelaClient
{
    public Task<QaDemoSnapshot?> CrearAsync(QaDemoPedido p,string retorno,CancellationToken ct) =>
        Enviar(HttpMethod.Post,"cobros",new {monto=p.Monto,moneda="COP",referenciaPedido=p.Referencia,
            descripcion=QaDemoTiendaPolicy.Producto,retornoUrl=retorno},p.Intento,ct);
    public Task<QaDemoSnapshot?> RecuperarAsync(Guid intento,CancellationToken ct) =>
        Enviar(HttpMethod.Get,$"cobros/intentos/{intento:D}",null,null,ct);
    public Task<QaDemoSnapshot?> ObtenerAsync(Guid cobro,CancellationToken ct) =>
        Enviar(HttpMethod.Get,$"cobros/{cobro:D}",null,null,ct);
    private async Task<QaDemoSnapshot?> Enviar(HttpMethod method,string ruta,object? body,Guid? intento,CancellationToken ct)
    {
        var config=policy.Require();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var request=new HttpRequestMessage(method,QaDemoTiendaPolicy.Api+ruta);
        request.Headers.Add("X-XPAY-Api-Key",config.ApiKey);request.Headers.Add("Accept","application/json");
        if(intento.HasValue)request.Headers.Add("Idempotency-Key",intento.Value.ToString("D"));
        if(body is not null)request.Content=JsonContent.Create(body);
        using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,timeout.Token);
        if(response.StatusCode==HttpStatusCode.NotFound && method==HttpMethod.Get)return null;
        if(!response.IsSuccessStatusCode)throw new InvalidOperationException("La confirmación de XPAY sigue pendiente.");
        if(response.Content.Headers.ContentLength>65536)throw new InvalidOperationException("Respuesta inválida de XPAY.");
        await using var stream=await response.Content.ReadAsStreamAsync(timeout.Token);
        using var memory=new MemoryStream();var buffer=new byte[4096];int read;
        while((read=await stream.ReadAsync(buffer,timeout.Token))>0)
        {if(memory.Length+read>65536)throw new InvalidOperationException("Respuesta inválida de XPAY.");await memory.WriteAsync(buffer.AsMemory(0,read),timeout.Token);}
        var result=JsonSerializer.Deserialize<Envelope>(memory.ToArray(),new JsonSerializerOptions(JsonSerializerDefaults.Web){MaxDepth=16});
        var snapshot=result?.Data;
        if(result?.Success!=true || snapshot is null || snapshot.IdIntegracion!=config.Integracion || snapshot.IdComercio!=config.Comercio
            || snapshot.TiendaOrigen!=QaDemoTiendaPolicy.Store || snapshot.Cobro is null || snapshot.Cobro.IdPublico==Guid.Empty)
            throw new InvalidOperationException("El cobro no corresponde a esta tienda de prueba.");
        if(snapshot.Cobro.Moneda!="COP" || snapshot.Cobro.Monto!=QaDemoTiendaPolicy.Monto
            || !QaDemoTiendaPolicy.CheckoutValido(snapshot.Cobro.CheckoutUrl))
            throw new InvalidOperationException("El cobro no corresponde al pedido.");
        return snapshot;
    }
    private sealed record Envelope(bool Success,QaDemoSnapshot? Data);
}
