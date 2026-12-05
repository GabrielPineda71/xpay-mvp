using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Xpay.Api.Integrations.Passport;

public interface IPasarelaQrRecoveryClient
{
    Task<PasarelaListQrResponse> ListarAsync(string customerId,string keyId,bool fijo,int pagina,string? snapshot,CancellationToken ct);
    Task<PassportQrCodeResponse> ObtenerAsync(string id,CancellationToken ct);
}
public sealed class PasarelaListQrResponse
{
    [JsonPropertyName("qr_codes")] public List<PassportQrCodeResponse>? QrCodes { get; set; }
    [JsonPropertyName("pagination_info")] public PassportListKeysPaginationInfo? PaginationInfo { get; set; }
}

// Only documented customer/key/type filters; qr_code_reference is NOT a
// provider search parameter. Scan the frozen snapshot and match locally.
public sealed class PasarelaQrRecoveryClient(IPassportHttpClient http) : IPasarelaQrRecoveryClient
{
    public async Task<PasarelaListQrResponse> ListarAsync(string customerId,string keyId,bool fijo,int pagina,string? snapshot,CancellationToken ct)
    {
        if(!Guid.TryParse(customerId,out var c)||c==Guid.Empty||!Guid.TryParse(keyId,out var k)||k==Guid.Empty||pagina is <1 or >50)
            throw new ArgumentException("Filtro de recuperación inválido.");
        var path=$"/v1/qrcodes?customer_id={c:D}&key_id={k:D}&type={(fijo?"STATIC":"DYNAMIC")}&page_params.page_number={pagina}&page_params.page_size=25";
        if(snapshot is not null)
        {
            var (seconds,nanos)=DescomponerSnapshot(snapshot);
            path+=$"&page_params.first_request_timestamp.seconds={seconds.ToString(CultureInfo.InvariantCulture)}&page_params.first_request_timestamp.nanos={nanos.ToString(CultureInfo.InvariantCulture)}";
        }
        var r=await http.GetAsync<PasarelaListQrResponse>(path,ct)??throw new PassportProtocolException("Listado QR sin respuesta.");
        var p=r.PaginationInfo;
        var vacio=pagina==1&&r.QrCodes?.Count==0&&p is {CurrentPage:0,TotalPages:0,TotalElements:0};
        if(r.QrCodes is null||r.QrCodes.Count>25||p?.TotalPages is not int pages||pages<0||p.TotalElements is not int total||total<0
            ||!vacio&&p.CurrentPage!=pagina||pages==0&&(total!=0||pagina>1)||pages>0&&pagina>pages
            ||pages<=1&&r.QrCodes.Count!=total||pages>1&&r.QrCodes.Count==0)
            throw new PassportProtocolException("Paginación QR no verificable.");
        if(pages>1)_=DescomponerSnapshot(p!.FirstRequestTimestamp??throw new PassportProtocolException("Listado QR sin snapshot."));
        if(snapshot is not null&&!string.Equals(snapshot,p!.FirstRequestTimestamp,StringComparison.Ordinal))
            throw new PassportProtocolException("El snapshot QR cambió.");
        return r;
    }
    public async Task<PassportQrCodeResponse> ObtenerAsync(string id,CancellationToken ct)
    {
        if(!Guid.TryParse(id,out var value)||value==Guid.Empty)throw new PassportProtocolException("Identificador QR no verificable.");
        return await http.GetAsync<PassportQrCodeResponse>($"/v1/qrcodes/{value:D}",ct)
            ??throw new PassportProtocolException("Consulta QR sin respuesta.");
    }
    internal static (long Seconds,int Nanos) DescomponerSnapshot(string snapshot)
    {
        var match=Regex.Match(snapshot,@"^(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,9}))?(?:Z|\+00:00)$",RegexOptions.CultureInvariant);
        if(!match.Success||!DateTimeOffset.TryParse(match.Groups[1].Value+"Z",CultureInfo.InvariantCulture,DateTimeStyles.None,out var date))
            throw new PassportProtocolException("Snapshot QR no verificable.");
        var nanos=match.Groups[2].Success?int.Parse(match.Groups[2].Value.PadRight(9,'0'),CultureInfo.InvariantCulture):0;
        return(date.ToUnixTimeSeconds(),nanos);
    }
}
