using System.Globalization;
using System.Text.Json.Serialization;

namespace Xpay.Api.Integrations.Passport;

public interface IPassportPaymentSearchClient
{
    Task<PassportListPaymentsResponse> ListInboundSettledAsync(string accountId,DateTime desdeUtc,DateTime hastaUtc,int pagina,int tamano,string? primerTimestamp,CancellationToken ct=default);
}
public sealed class PassportListPaymentsResponse
{
    [JsonPropertyName("payments")]public List<PassportPaymentResponse>? Payments {get;set;}
    [JsonPropertyName("pagination_info")]public PassportListKeysPaginationInfo? PaginationInfo {get;set;}
}
public sealed class PassportPaymentSearchClient(IPassportHttpClient http):IPassportPaymentSearchClient
{
    public async Task<PassportListPaymentsResponse> ListInboundSettledAsync(string accountId,DateTime desdeUtc,DateTime hastaUtc,int pagina,int tamano,string? primerTimestamp,CancellationToken ct=default)
    {
        if(!Guid.TryParse(accountId,out var a)||a==Guid.Empty||desdeUtc.Kind!=DateTimeKind.Utc||hastaUtc.Kind!=DateTimeKind.Utc||hastaUtc<=desdeUtc||pagina<1||tamano is <1 or >50)throw new ArgumentException("Filtro de conciliación inválido.");
        var path="/v1/payments?account_id="+Uri.EscapeDataString(a.ToString("D"))+"&direction=INBOUND&status=SETTLED&updated_at_after.seconds="+new DateTimeOffset(desdeUtc).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)+"&updated_at_before.seconds="+new DateTimeOffset(hastaUtc).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)+"&page_params.page_number="+pagina+"&page_params.page_size="+tamano+"&order_params.order_key=updated_at&order_params.order_direction=ASC";
        if(primerTimestamp is not null)
        {if(!DateTimeOffset.TryParse(primerTimestamp,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var t))throw new PassportProtocolException("Paginación no verificable.");path+="&page_params.first_request_timestamp.seconds="+t.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)+"&page_params.first_request_timestamp.nanos="+((t.UtcTicks%TimeSpan.TicksPerSecond)*100).ToString(CultureInfo.InvariantCulture);}
        var result=await http.GetAsync<PassportListPaymentsResponse>(path,ct)??throw new PassportProtocolException("Listado sin respuesta.");
        if(result.Payments is null||result.Payments.Count>tamano||result.PaginationInfo?.CurrentPage!=pagina||result.PaginationInfo.TotalPages is not int pages||pages<0||result.PaginationInfo.TotalElements is not int total||total<0||pages>0&&pagina>pages||pages==0&&total!=0)
            throw new PassportProtocolException("Paginación no verificable.");
        if(pages>1&&!DateTimeOffset.TryParse(result.PaginationInfo.FirstRequestTimestamp,CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out _))throw new PassportProtocolException("Listado paginado sin snapshot.");
        if(pages<=1&&total!=result.Payments.Count||pages>1&&result.Payments.Count==0)throw new PassportProtocolException("Listado paginado incoherente.");
        return result;
    }
}
