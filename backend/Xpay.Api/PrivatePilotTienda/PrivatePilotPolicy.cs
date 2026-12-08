using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.PrivatePilotTienda;

public sealed record PrivatePilotConfig(Guid RunId,Guid Integration,long Merchant,long Operator,decimal Amount,
    int MaxOrders,string ApiKey,string WebhookSecret,bool CreationEnabled,DateTimeOffset? CreationUntilUtc,
    string ApiOrigin=PrivatePilotPolicy.Origin,bool InlineDemo=false);

// A real, explicitly selected merchant pilot. This is never a QA bypass or a public registration path.
public sealed class PrivatePilotPolicy(IConfiguration configuration,IAmbienteXpay environment)
{
    public const string Prefix="XPAY_PROD_PILOT_STORE_";
    public const string Origin="https://api.xpaycol.com";
    public const string Frontend="https://app.xpaycol.com";
    public const string NativeOrigin="https://xpay-api-prod.azurewebsites.net";
    public const string Store=Origin+"/piloto-tienda";
    public const string Api=Origin+"/api/pasarela/v1/";
    public const string Product="Compra de prueba privada XPAY";
    public const string Scheme="XpayProductionPilot";
    public const string CorsPolicy="XpayProductionPilotBootstrap";
    public const string Cookie="__Host-XpayProductionPilot";
    public const string SqlServer="xpay-sql-prod.database.windows.net";
    public const string Database="sqldb-xpay-prod";
    public const string ProductionPassport="api.paas.co.passportfintech.com";
    public static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private static bool Secret(string? value)=>value is not null&&Regex.IsMatch(value,"^[A-Za-z0-9_-]{43}$",RegexOptions.CultureInvariant);
    private static bool PositiveId(string? raw,out long id)=>long.TryParse(raw,NumberStyles.None,CultureInfo.InvariantCulture,out id)
        && id>0&&id.ToString(CultureInfo.InvariantCulture)==raw;
    public bool TryGet(out PrivatePilotConfig config)
    {
        config=null!;
        if(environment.Nombre!="Production"||!environment.EsProductivo||environment.PermiteMecanismosNoProductivos
            ||configuration[Prefix+"ENABLED"]!="true")return false;
        var inlineRaw=configuration[Prefix+"INLINE_ENABLED"];
        if(inlineRaw is not (null or "" or "false" or "true"))return false;
        var inline=inlineRaw=="true";
        var privateMode=configuration["XPAY_PASARELA_PRIVATE_PILOT_ONLY"];
        if(inline ? privateMode is not (null or "" or "false") : privateMode!="true")return false;
        var origin=configuration[Prefix+"API_ORIGIN"]??Origin;
        if(origin is not (Origin or NativeOrigin)||!inline&&origin!=Origin)return false;
        if(!Uri.TryCreate(configuration[PassportOptions.EnvBaseUrl],UriKind.Absolute,out var passport)
            ||passport.Scheme!="https"||passport.IdnHost!=ProductionPassport||passport.Port!=443
            ||passport.UserInfo!=""||passport.Query!=""||passport.Fragment!=""||passport.AbsolutePath!="/")return false;
        if(!Guid.TryParseExact(configuration[Prefix+"RUN_ID"],"D",out var run)||run==Guid.Empty
            ||!Guid.TryParseExact(configuration[Prefix+"INTEGRATION_ID"],"D",out var integration)||integration==Guid.Empty
            ||!PositiveId(configuration[Prefix+"MERCHANT_ID"],out var merchant)
            ||!PositiveId(configuration[Prefix+"OPERATOR_ID"],out var actor)
            ||!decimal.TryParse(configuration[Prefix+"AMOUNT"],NumberStyles.AllowDecimalPoint,CultureInfo.InvariantCulture,out var amount)
            ||amount<=0||amount>5000||decimal.Round(amount,2)!=amount
            ||!int.TryParse(configuration[Prefix+"MAX_ORDERS"],NumberStyles.None,CultureInfo.InvariantCulture,out var max)||max is <1 or >3 || inline&&(max!=1 || amount!=5000))return false;
        var key=configuration[Prefix+"API_KEY"]??"";var secret=configuration[Prefix+"WEBHOOK_SECRET"]??"";
        if(!key.StartsWith("xpay_sk_",StringComparison.Ordinal)||!Secret(key[8..])||!Secret(secret))return false;
        DateTimeOffset? until=null;
        if(configuration[Prefix+"CREATION_UNTIL_UTC"] is {Length:>0} expiry)
        {
            until=DateTimeOffset.TryParse(expiry,CultureInfo.InvariantCulture,DateTimeStyles.None,out var date)&&date.Offset==TimeSpan.Zero?date:DateTimeOffset.MinValue;
        }
        try
        {
            var sql=new SqlConnectionStringBuilder(configuration.GetConnectionString("XpayConnection"));
            var server=sql.DataSource.StartsWith("tcp:",StringComparison.OrdinalIgnoreCase)?sql.DataSource[4..]:sql.DataSource;
            if(server.EndsWith(",1433",StringComparison.Ordinal))server=server[..^5];
            if(!string.Equals(server,SqlServer,StringComparison.OrdinalIgnoreCase)||sql.InitialCatalog!=Database
                ||sql.FailoverPartner!=""||sql.AttachDBFilename!=""||sql.UserInstance||sql.HostNameInCertificate!=""
                ||sql.TrustServerCertificate||sql.Encrypt.Equals(SqlConnectionEncryptOption.Optional))return false;
        }
        catch(ArgumentException){return false;}
        config=new(run,integration,merchant,actor,amount,max,key,secret,configuration[Prefix+"CREATION_ENABLED"]=="true",until,origin,inline);
        return true;
    }
    public PrivatePilotConfig Require()=>TryGet(out var c)?c:throw new PrivatePilotUnavailableException();
    public static bool CanCreate(PrivatePilotConfig c)=>c.CreationEnabled&&c.CreationUntilUtc.HasValue&&c.CreationUntilUtc>DateTimeOffset.UtcNow;
    public static string StoreFor(PrivatePilotConfig c)=>c.ApiOrigin+"/piloto-tienda";
    public static string ApiFor(PrivatePilotConfig c)=>c.ApiOrigin+"/api/pasarela/v1/";
    public bool Permits(HttpRequest request)=>TryGet(out var c)&&request.IsHttps
        &&string.Equals(request.Host.Host,new Uri(c.ApiOrigin).Host,StringComparison.OrdinalIgnoreCase)
        &&request.Host.Port is null or 443;
    public static bool CheckoutValid(string? raw)=>Uri.TryCreate(raw,UriKind.Absolute,out var uri)&&uri.Scheme=="https"
        &&uri.IdnHost=="app.xpaycol.com"&&uri.Port==443&&uri.UserInfo==""&&uri.Query==""&&uri.Fragment==""
        &&Regex.IsMatch(uri.AbsolutePath,"^/pagar/[A-Za-z0-9_-]{43}$",RegexOptions.CultureInvariant);
}
public sealed class PrivatePilotUnavailableException:Exception { }
