using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Xpay.Api.Common;

namespace Xpay.Api.Integrations.Pasarela;

public sealed record PasarelaCallbackResult(bool Success, int? StatusCode, string Body, string FailureCode);

public interface IPasarelaCallbackTransport
{
    Task<PasarelaCallbackResult> SendAsync(Uri target, Guid eventId, string rawBody, string secret,
        CancellationToken ct);
}

/// <summary>Public HTTPS only. DNS is checked inside ConnectCallback and sockets connect to that exact IP.</summary>
public sealed class PasarelaCallbackTransport : IPasarelaCallbackTransport
{
    private readonly IPasarelaCallbackNetwork _network;
    public PasarelaCallbackTransport() : this(new PasarelaCallbackNetwork()) { }
    internal PasarelaCallbackTransport(IPasarelaCallbackNetwork network) => _network = network;

    public async Task<PasarelaCallbackResult> SendAsync(Uri target, Guid eventId, string rawBody,
        string secret, CancellationToken ct)
    {
        PasarelaCallbackPolicy.RequirePublicHttps(target);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            ConnectTimeout = TimeSpan.FromSeconds(4),
            MaxResponseHeadersLength = 8,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectCallback = async (context, token) =>
            {
                if (context.DnsEndPoint.Port != 443
                    || !string.Equals(context.DnsEndPoint.Host, target.IdnHost, StringComparison.OrdinalIgnoreCase))
                    throw new HttpRequestException("CALLBACK_DESTINATION_REJECTED");
                var addresses = await _network.ResolveAsync(target.IdnHost, token);
                if (addresses.Length == 0 || addresses.Any(x => !PasarelaCallbackPolicy.IsPublicAddress(x)))
                    throw new HttpRequestException("CALLBACK_DNS_REJECTED");
                // No second hostname resolution and no proxy; default TLS validates the original request hostname.
                var address = addresses.OrderBy(x => x.AddressFamily == AddressFamily.InterNetwork ? 0 : 1).First();
                return await _network.ConnectAsync(address, 443, token);
            }
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var request = new HttpRequestMessage(HttpMethod.Post, target)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            Content = new StringContent(rawBody, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-XPAY-Timestamp", timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("X-XPAY-Event-Id", eventId.ToString("D"));
        request.Headers.Add("X-XPAY-Signature", PasarelaWebhookSignature.Sign(secret, timestamp, eventId, rawBody));
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.Content.Headers.ContentLength > 4096)
                return new(false, (int)response.StatusCode, "", "CALLBACK_RESPONSE_TOO_LARGE");
            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var bytes = new byte[4097];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = await stream.ReadAsync(bytes.AsMemory(read), timeout.Token);
                if (n == 0) break;
                read += n;
            }
            if (read > 4096) return new(false, (int)response.StatusCode, "", "CALLBACK_RESPONSE_TOO_LARGE");
            var body = Encoding.UTF8.GetString(bytes, 0, read);
            var json = string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase);
            return new(response.IsSuccessStatusCode && json, (int)response.StatusCode, body,
                response.IsSuccessStatusCode && json ? "" : "CALLBACK_REJECTED");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { return new(false, null, "", "CALLBACK_TIMEOUT"); }
        catch (HttpRequestException) { return new(false, null, "", "CALLBACK_UNAVAILABLE"); }
    }
}

internal interface IPasarelaCallbackNetwork
{
    Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
    Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken ct);
}

internal sealed class PasarelaCallbackNetwork : IPasarelaCallbackNetwork
{
    public async Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => await Dns.GetHostAddressesAsync(host, ct);
    public async Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch { socket.Dispose(); throw; }
    }
}

public static class PasarelaCallbackPolicy
{
    public static void RequirePublicHttps(Uri target)
    {
        if (!target.IsAbsoluteUri || target.Scheme != Uri.UriSchemeHttps || target.Port != 443
            || !string.IsNullOrEmpty(target.UserInfo) || !string.IsNullOrEmpty(target.Query)
            || !string.IsNullOrEmpty(target.Fragment) || target.HostNameType != UriHostNameType.Dns
            || !target.IdnHost.Contains('.') || target.IdnHost.EndsWith('.')
            || target.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || target.IdnHost.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
            || target.IdnHost.EndsWith(".internal", StringComparison.OrdinalIgnoreCase)
            || !SafePath(target.AbsolutePath))
            throw new InvalidOperationException("Se requiere una URL HTTPS pública sin parámetros y en el puerto 443.");
    }

    public static (string Store, string Path, Uri Target) ValidateRegistration(string store, string callbackPath)
    {
        if (!Uri.TryCreate(store, UriKind.Absolute, out var origin))
            throw new InvalidOperationException("La URL de la tienda no es válida.");
        RequirePublicHttps(origin);
        if (string.IsNullOrWhiteSpace(callbackPath) || !callbackPath.StartsWith('/')
            || callbackPath.StartsWith("//") || !SafePath(callbackPath))
            throw new InvalidOperationException("El callback debe ser una ruta absoluta de la tienda.");
        var basePath = origin.AbsolutePath.TrimEnd('/');
        if (basePath.Length > 0 && !callbackPath.StartsWith(basePath + "/", StringComparison.Ordinal))
            throw new InvalidOperationException("El callback debe pertenecer a la ruta registrada de la tienda.");
        var target = new Uri(origin.GetLeftPart(UriPartial.Authority) + callbackPath);
        RequirePublicHttps(target);
        return (origin.GetLeftPart(UriPartial.Authority) + basePath, callbackPath, target);
    }

    public static bool ValidReturnUrl(string store, string? returnUrl)
    {
        if (string.IsNullOrEmpty(returnUrl)) return true;
        if (returnUrl.Length > 2048 || returnUrl.Any(char.IsControl) || returnUrl.Contains('\\')
            || Regex.IsMatch(returnUrl, "%0[0-9a-f]|%1[0-9a-f]|%7f", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            || !Uri.TryCreate(store, UriKind.Absolute, out var origin)
            || !Uri.TryCreate(returnUrl, UriKind.Absolute, out var target)) return false;
        // Query/fragment belong to the merchant's own navigation (including SPA hash routers).
        // They are never used as an outbound HTTP destination or payment proof.
        try { RequirePublicHttps(new UriBuilder(target) { Query = "", Fragment = "" }.Uri); }
        catch (InvalidOperationException) { return false; }
        var basePath = origin.AbsolutePath.TrimEnd('/');
        return string.Equals(origin.IdnHost, target.IdnHost, StringComparison.OrdinalIgnoreCase)
            && target.Port == origin.Port
            && (basePath.Length == 0 || target.AbsolutePath == basePath || target.AbsolutePath.StartsWith(basePath + "/", StringComparison.Ordinal));
    }

    private static bool SafePath(string path) => path.Length is > 0 and <= 1024
        && Regex.IsMatch(path, @"^/[A-Za-z0-9_~./-]*$", RegexOptions.CultureInvariant)
        && !path.Split('/').Any(x => x is "." or "..") && !path.Contains("//");

    public static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6 || IPAddress.IsLoopback(address)) return false;
        var b = address.GetAddressBytes();
        if (b.Length == 4)
        {
            if (b[0] is 0 or 10 or 127 || b[0] >= 224) return false;
            if (b[0] == 100 && b[1] is >= 64 and <= 127) return false;
            if (b[0] == 169 && b[1] == 254 || b[0] == 172 && b[1] is >= 16 and <= 31) return false;
            if (b[0] == 192 && (b[1] == 168 || b[1] == 0 && b[2] is 0 or 2 || b[1] == 88 && b[2] == 99
                || b[1] == 31 && b[2] == 196 || b[1] == 52 && b[2] == 193 || b[1] == 175 && b[2] == 48)) return false;
            if (b[0] == 168 && b[1] == 63 && b[2] == 129 && b[3] == 16) return false; // Azure platform virtual IP.
            if (b[0] == 198 && (b[1] is 18 or 19 || b[1] == 51 && b[2] == 100)) return false;
            if (b[0] == 203 && b[1] == 0 && b[2] == 113) return false;
            return true;
        }
        if (b.Length != 16 || (b[0] & 0xe0) != 0x20) return false; // Only global-unicast 2000::/3.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] <= 1) return false; // IETF special-use 2001::/23.
        if (b[0] == 0x20 && b[1] == 0x01 && b[2] == 0x0d && b[3] == 0xb8) return false;
        if (b[0] == 0x20 && b[1] == 0x02) return false; // 6to4 embeds an IPv4 destination.
        if (b[0] == 0x3f && b[1] == 0xff && (b[2] & 0xf0) == 0) return false;
        if (b[0] == 0x26 && b[1] == 0x20 && b[2] == 0 && b[3] == 0x4f && b[4] == 0x80 && b[5] == 0) return false;
        return true;
    }
}
