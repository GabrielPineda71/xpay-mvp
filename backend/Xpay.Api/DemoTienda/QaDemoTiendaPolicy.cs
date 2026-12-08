using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Xpay.Api.Common;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.DemoTienda;

public sealed record QaDemoTiendaConfig(Guid RunId, Guid Integracion, long Comercio, int MaxPedidos,
    string ApiKey, string WebhookSecret, string ConnectionString);

// Demo of an external merchant: fixed public QA origins, never defaults to PROD.
public sealed class QaDemoTiendaPolicy
{
    private readonly IConfiguration configuration;
    private readonly IAmbienteXpay ambiente;
    public const string SqlServer="xpay-sql-qa.database.windows.net";
    public const string Database="sqldb-xpay-qa";
    public QaDemoTiendaPolicy(IConfiguration configuration,IAmbienteXpay ambiente)
    {this.configuration=configuration;this.ambiente=ambiente;}
    public const string Origin = "https://api-qa.xpaycol.com";
    public const string Store = Origin + "/qa-demo-tienda";
    public const string Api = Origin + "/api/pasarela/v1/";
    public const string SessionCookie = "__Host-XpayQaDemoSession";
    public const decimal Monto = 5000m;
    public const string Producto = "Compra de demostración XPAY";
    public static bool TokenValido(string? value) => value is not null && Regex.IsMatch(value,"^[A-Za-z0-9_-]{43}$",RegexOptions.CultureInvariant);
    public static string NuevoToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public bool TryGet(out QaDemoTiendaConfig config)
    {
        config=null!;
        if (ambiente.Nombre != AmbienteXpay.Qa || !ambiente.PermiteMecanismosNoProductivos
            || configuration["XPAY_QA_DEMO_STORE_ENABLED"] != "true") return false;
        if (!Uri.TryCreate(configuration[PassportOptions.EnvBaseUrl],UriKind.Absolute,out var passport)
            || passport.Scheme!="https" || passport.Port!=443 || passport.IdnHost!=PassportEnvironmentClassifier.SandboxHost
            || passport.UserInfo!="" || passport.Query!="" || passport.Fragment!="" || passport.AbsolutePath!="/") return false;
        if (!Guid.TryParseExact(configuration["XPAY_QA_DEMO_STORE_RUN_ID"],"D",out var run) || run==Guid.Empty
            || !Guid.TryParseExact(configuration["XPAY_QA_DEMO_STORE_INTEGRATION_ID"],"D",out var integration) || integration==Guid.Empty
            || !long.TryParse(configuration["XPAY_QA_DEMO_STORE_MERCHANT_ID"],out var merchant) || merchant<=0
            || !int.TryParse(configuration["XPAY_QA_DEMO_STORE_MAX_ORDERS"],out var max) || max is <1 or >20) return false;
        var key=configuration["XPAY_QA_DEMO_STORE_API_KEY"] ?? "";
        var secret=configuration["XPAY_QA_DEMO_STORE_WEBHOOK_SECRET"] ?? "";
        if (!Regex.IsMatch(key,"^xpay_sk_[A-Za-z0-9_-]{43}$",RegexOptions.CultureInvariant) || !TokenValido(secret)) return false;
        var cs=configuration.GetConnectionString("XpayConnection");
        try
        {
            var sql=new SqlConnectionStringBuilder(cs);
            var server=sql.DataSource.StartsWith("tcp:",StringComparison.OrdinalIgnoreCase)?sql.DataSource[4..]:sql.DataSource;
            if(server.EndsWith(",1433",StringComparison.Ordinal))server=server[..^5];
            if (!string.Equals(server,SqlServer,StringComparison.OrdinalIgnoreCase)
                || !string.Equals(sql.InitialCatalog,Database,StringComparison.Ordinal)
                || sql.FailoverPartner!="" || sql.AttachDBFilename!="" || sql.UserInstance
                || sql.HostNameInCertificate!="" || sql.TrustServerCertificate
                || sql.Encrypt.Equals(SqlConnectionEncryptOption.Optional)) return false;
        }
        catch (ArgumentException) { return false; }
        config=new(run,integration,merchant,max,key,secret,cs!); return true;
    }
    public QaDemoTiendaConfig Require()
        => TryGet(out var config) ? config : throw new QaDemoNoDisponibleException();
    public bool Permite(HttpRequest request) => TryGet(out _) && request.IsHttps
        && string.Equals(request.Host.Host,"api-qa.xpaycol.com",StringComparison.OrdinalIgnoreCase)
        && request.Host.Port is null or 443;
    public static bool CheckoutValido(string? value) => Uri.TryCreate(value,UriKind.Absolute,out var url)
        && url.Scheme=="https" && url.IdnHost=="app-qa.xpaycol.com" && url.Port==443
        && url.UserInfo=="" && url.Query=="" && url.Fragment==""
        && Regex.IsMatch(url.AbsolutePath,"^/pagar/[A-Za-z0-9_-]{43}$",RegexOptions.CultureInvariant);
}
public sealed class QaDemoNoDisponibleException : Exception { }
