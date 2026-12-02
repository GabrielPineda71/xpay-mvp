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
        // The live API accepts Timestamp query fields as RFC3339 strings, not
        // the .seconds protobuf subfields shown in the documentation.
        var path="/v1/payments?account_id="+Uri.EscapeDataString(a.ToString("D"))+"&direction=INBOUND&status=SETTLED&updated_at_after="+Uri.EscapeDataString(new DateTimeOffset(desdeUtc).ToString("O",CultureInfo.InvariantCulture))+"&updated_at_before="+Uri.EscapeDataString(new DateTimeOffset(hastaUtc).ToString("O",CultureInfo.InvariantCulture))+"&page_params.page_number="+pagina+"&page_params.page_size="+tamano+"&order_params.order_key=updated_at&order_params.order_direction=ASC";
        if(primerTimestamp is not null)
        {
            if(!SnapshotValido(primerTimestamp))throw new PassportProtocolException("Paginación no verificable.");
            // Preserve the provider's exact snapshot, including nanosecond
            // precision, instead of rounding it through DateTimeOffset ticks.
            path+="&page_params.first_request_timestamp="+Uri.EscapeDataString(primerTimestamp);
        }
        var result=await http.GetAsync<PassportListPaymentsResponse>(path,ct)??throw new PassportProtocolException("Listado sin respuesta.");
        // Production returns current_page=0 for the first, completely empty
        // listing. That response cannot end an already-started later page.
        var vaciaInicial=pagina==1&&result.Payments?.Count==0&&result.PaginationInfo is {CurrentPage:0,TotalPages:0,TotalElements:0};
        if(result.Payments is null||result.Payments.Count>tamano||!vaciaInicial&&result.PaginationInfo?.CurrentPage!=pagina||result.PaginationInfo?.TotalPages is not int pages||pages<0||result.PaginationInfo.TotalElements is not int total||total<0||pages>0&&pagina>pages||pages==0&&(total!=0||pagina>1))
            throw new PassportProtocolException("Paginación no verificable.");
        if(pages>1&&!SnapshotValido(result.PaginationInfo.FirstRequestTimestamp))throw new PassportProtocolException("Listado paginado sin snapshot.");
        if(primerTimestamp is not null&&!string.Equals(primerTimestamp,result.PaginationInfo.FirstRequestTimestamp,StringComparison.Ordinal))throw new PassportProtocolException("El snapshot del listado cambió.");
        if(pages<=1&&total!=result.Payments.Count||pages>1&&result.Payments.Count==0)throw new PassportProtocolException("Listado paginado incoherente.");
        return result;
    }

    private static bool SnapshotValido(string? value)=>value is not null
        && System.Text.RegularExpressions.Regex.IsMatch(value,@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,9})?(?:Z|\+00:00)$")
        && DateTimeOffset.TryParse(value,CultureInfo.InvariantCulture,DateTimeStyles.None,out var t)
        && t.Offset==TimeSpan.Zero;
}
