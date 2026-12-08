using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Xpay.Api.Common;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Integrations.Pasarela;

public sealed class PasarelaIntegracionSecurityTests
{
    private const string Secret = "test_synthetic_256_bit_shared_secret_not_a_real_key";
    private static readonly Guid EventId = Guid.Parse("8d8fa242-7ee4-4e50-9d50-ce8164f47a4c");
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1796400000);

    [Fact]
    public void SignatureBindsExactBodyTimestampAndEvent()
    {
        const string body = "{\"type\":\"payment.paid\",\"monto\":5000}";
        var timestamp = Now.ToUnixTimeSeconds();
        var signature = PasarelaWebhookSignature.Sign(Secret, timestamp, EventId, body);
        Assert.Equal("7a3b392b5734721efbd00128def0adccee6253c40a0dc14c27ccb23652744268", signature);
        Assert.True(PasarelaWebhookSignature.Verify(Secret, timestamp.ToString(), EventId.ToString("D"), body, signature, Now));
        Assert.False(PasarelaWebhookSignature.Verify(Secret, timestamp.ToString(), EventId.ToString("D"), body.Replace("5000", "6000"), signature, Now));
        Assert.False(PasarelaWebhookSignature.Verify(Secret, timestamp.ToString(), Guid.NewGuid().ToString("D"), body, signature, Now));
        Assert.False(PasarelaWebhookSignature.Verify(Secret + "other", timestamp.ToString(), EventId.ToString("D"), body, signature, Now));
        Assert.False(PasarelaWebhookSignature.Verify(Secret, timestamp.ToString(), EventId.ToString("D"), body + " ", signature, Now));
        Assert.Equal(64, signature.Length);
        Assert.Equal(signature, signature.ToLowerInvariant());
    }

    [Theory]
    [InlineData(-301, false)]
    [InlineData(301, false)]
    [InlineData(-300, true)]
    [InlineData(300, true)]
    [InlineData(0, true)]
    public void SignatureFreshnessIsBounded(int seconds, bool expected)
    {
        var ts = Now.AddSeconds(seconds).ToUnixTimeSeconds();
        var sig = PasarelaWebhookSignature.Sign(Secret, ts, EventId, "{}");
        Assert.Equal(expected, PasarelaWebhookSignature.Verify(Secret, ts.ToString(), EventId.ToString("D"), "{}", sig, Now));
    }

    [Fact]
    public void RejectsMalformedSignatureAndTimestampWithoutThrowing()
    {
        Assert.False(PasarelaWebhookSignature.Verify(Secret, "invalid", EventId.ToString(), "{}", new string('a',64), Now));
        Assert.False(PasarelaWebhookSignature.Verify(Secret, Now.ToUnixTimeSeconds().ToString(), EventId.ToString(), "{}", new string('z',64), Now));
        Assert.False(PasarelaWebhookSignature.Verify(Secret, Now.ToUnixTimeSeconds().ToString(), Guid.Empty.ToString(), "{}", new string('a',64), Now));
    }

    [Fact]
    public void HandshakeRequiresProofOfSecretAndRejectsAnEcho()
    {
        var challenge = "synthetic_random_challenge_32bytes";
        var echo = JsonSerializer.Serialize(new { challenge });
        Assert.False(PasarelaIntegracionService.ValidChallengeResponse(new(true,200,echo,""), challenge, Secret));
        var signature = PasarelaIntegracionService.ChallengeSignature(Secret, challenge);
        Assert.Equal("11e8be8f7c414fa87d294f00ec9dbb62add8f6699a6e5633742419a9e77997e7", signature);
        var response = JsonSerializer.Serialize(new { challenge, signature });
        Assert.True(PasarelaIntegracionService.ValidChallengeResponse(new(true,200,response,""), challenge, Secret));
        Assert.False(PasarelaIntegracionService.ValidChallengeResponse(new(true,201,response,""), challenge, Secret));
        Assert.False(PasarelaIntegracionService.ValidChallengeResponse(new(true,200,response,""), challenge, Secret+"other"));
        Assert.False(PasarelaIntegracionService.ValidChallengeResponse(new(true,200,response,""), challenge+"changed", Secret));
        Assert.False(PasarelaIntegracionService.ValidChallengeResponse(new(true,200,"not json",""), challenge, Secret));
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("10.1.2.3")]
    [InlineData("127.0.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("100.100.100.200")]
    [InlineData("169.254.169.254")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.2")]
    [InlineData("192.0.0.1")]
    [InlineData("192.0.2.1")]
    [InlineData("192.88.99.1")]
    [InlineData("192.31.196.1")]
    [InlineData("192.52.193.1")]
    [InlineData("192.175.48.1")]
    [InlineData("168.63.129.16")]
    [InlineData("198.18.1.2")]
    [InlineData("198.51.100.1")]
    [InlineData("203.0.113.1")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("fc00::1")]
    [InlineData("fe80::1")]
    [InlineData("ff02::1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2001:db8::1")]
    [InlineData("2001::1")]
    [InlineData("2002:7f00:1::1")]
    [InlineData("3fff::1")]
    [InlineData("2620:4f:8000::1")]
    public void DeniesPrivateMappedTransitionReservedAndMetadataAddresses(string ip)
        => Assert.False(PasarelaCallbackPolicy.IsPublicAddress(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("2606:4700:4700::1111")]
    public void AllowsGlobalUnicastAddresses(string ip)
        => Assert.True(PasarelaCallbackPolicy.IsPublicAddress(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("http://store.example/callback")]
    [InlineData("https://store.example:8443/callback")]
    [InlineData("https://user:pass@store.example/callback")]
    [InlineData("https://127.0.0.1/callback")]
    [InlineData("https://[::1]/callback")]
    [InlineData("https://localhost/callback")]
    [InlineData("https://store.local/callback")]
    [InlineData("https://store.internal/callback")]
    [InlineData("https://store.example/callback?redirect=other")]
    [InlineData("https://store.example/callback#fragment")]
    [InlineData("https://store.example/call%2fback")]
    public void RejectsUnsafeDestinationWithoutNetwork(string url)
        => Assert.Throws<InvalidOperationException>(() => PasarelaCallbackPolicy.RequirePublicHttps(new Uri(url)));

    [Fact]
    public void RegistrationAndReturnRemainInsideTheRegisteredStore()
    {
        var valid = PasarelaCallbackPolicy.ValidateRegistration("https://store.example/shop", "/shop/callback");
        Assert.Equal("https://store.example/shop/callback", valid.Target.AbsoluteUri);
        Assert.True(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example/shop/thanks"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://other.example/shop/thanks"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example/shop-evil/thanks"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example/thanks"));
        Assert.True(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example/shop/checkout?order=123#done"));
        Assert.True(PasarelaCallbackPolicy.ValidReturnUrl("https://store.example","https://store.example/#/resultado"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"http://store.example/shop/checkout"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example:8443/shop/checkout"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://user:pass@store.example/shop/checkout"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"/shop/checkout"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example/shop/checkout?x=%0d%0aHost:evil"));
        Assert.False(PasarelaCallbackPolicy.ValidReturnUrl(valid.Store,"https://store.example/shop/checkout?x=\r\nHost:evil"));
        Assert.Throws<InvalidOperationException>(() => PasarelaCallbackPolicy.ValidateRegistration(valid.Store,"/shop/../callback"));
        Assert.Throws<InvalidOperationException>(() => PasarelaCallbackPolicy.ValidateRegistration(valid.Store,"//other.example/callback"));
        Assert.Throws<InvalidOperationException>(() => PasarelaCallbackPolicy.ValidateRegistration(valid.Store,"/callback"));
    }

    [Fact]
    public void IntegrationScopeNeverCrossesMerchantsOrAlliedMerchantAndRejectsCashier()
    {
        var row = new PasarelaIntegracion { IdComercio = 7, IdComercioAliado = 9 };
        var scope = new ComercioScope(1,"ADMIN_COMERCIO",9,7,null,true,true,true,true,true,true);
        Assert.True(PasarelaIntegracionService.MatchesScope(row, scope));
        Assert.False(PasarelaIntegracionService.MatchesScope(row, scope with { IdComercioExistente = 8 }));
        Assert.False(PasarelaIntegracionService.MatchesScope(row, scope with { IdComercioAliado = 10 }));
        Assert.False(PasarelaIntegracionService.MatchesScope(row, scope with { RolComercio = "CAJERO" }));
    }

    [Fact]
    public void PersistedKeyIsHashAndPublicResponseDoesNotContainCredentials()
    {
        var key = "synthetic_api_key_no_real_credential";
        Assert.NotEqual(key, PasarelaIntegracionService.HashKey(key));
        Assert.Equal(64, PasarelaIntegracionService.HashKey(key).Length);
        Assert.NotEqual(PasarelaIntegracionService.HashKey(key), PasarelaIntegracionService.HashKey(key+"2"));
        var metadata = new PasarelaIntegracionResponse(Guid.NewGuid(),"Tienda","https://store.example","/callback",1,"ACTIVE",DateTime.UtcNow);
        var json = JsonSerializer.Serialize(metadata);
        Assert.DoesNotContain("ApiKey", json);
        Assert.DoesNotContain("WebhookSecret", json);
    }

    [Fact]
    public void RetryBackoffIsDurableAndBoundedForLongOutages()
    {
        Assert.Equal(15, PasarelaNotificacionWorker.BackoffSeconds(1));
        Assert.Equal(30, PasarelaNotificacionWorker.BackoffSeconds(2));
        Assert.Equal(60, PasarelaNotificacionWorker.BackoffSeconds(3));
        Assert.Equal(21600, PasarelaNotificacionWorker.BackoffSeconds(500));
    }

    [Fact]
    public void AcknowledgementRequiresTheCommittedEventReceiptNotAnArbitrarySuccessPage()
    {
        var valid = JsonSerializer.Serialize(new { received = true, eventId = EventId });
        Assert.True(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,200,valid,""), EventId));
        Assert.False(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,200,"{}",""), EventId));
        Assert.False(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,200,"{\"pending\":true}",""), EventId));
        Assert.False(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,200,valid,""), Guid.NewGuid()));
        Assert.False(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,202,valid,""), EventId));
        Assert.False(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,204,"",""), EventId));
        Assert.False(PasarelaNotificacionWorker.ValidAcknowledgement(new(true,200,"{\"received\":true,\"eventId\":\""+EventId+"\",\"received\":false}",""), EventId));
    }

    [Fact]
    public async Task PrivateDnsAnswerNeverReachesSocketAndMixedPublicPrivateIsRejected()
    {
        foreach (var ips in new[] { new[] { "127.0.0.1" }, new[] { "8.8.8.8", "169.254.169.254" }, Array.Empty<string>() })
        {
            var network = new FakeNetwork(ips.Select(IPAddress.Parse).ToArray());
            var result = await new PasarelaCallbackTransport(network).SendAsync(new Uri("https://store.example/callback"), EventId, "{}", Secret, default);
            Assert.False(result.Success);
            Assert.Equal(1, network.Resolutions);
            Assert.Empty(network.Connections);
        }
    }

    [Fact]
    public async Task PublicDnsAddressIsPinnedAndNeverResolvedAgainWhenConnecting()
    {
        var network = new FakeNetwork([IPAddress.Parse("8.8.8.8")]);
        var result = await new PasarelaCallbackTransport(network).SendAsync(new Uri("https://store.example/callback"), EventId, "{}", Secret, default);
        Assert.False(result.Success); // Synthetic network intentionally fails, without external traffic.
        Assert.Equal(1, network.Resolutions);
        var connection = Assert.Single(network.Connections);
        Assert.Equal("8.8.8.8", connection.Address.ToString());
        Assert.Equal(443, connection.Port);
        Assert.Equal("store.example", network.Host);
    }

    private sealed class FakeNetwork(IPAddress[] firstAnswer) : IPasarelaCallbackNetwork
    {
        public int Resolutions { get; private set; }
        public string Host { get; private set; } = "";
        public List<(IPAddress Address, int Port)> Connections { get; } = [];
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Host = host;
            Resolutions++;
            return Task.FromResult(Resolutions == 1 ? firstAnswer : [IPAddress.Loopback]);
        }
        public Task<Stream> ConnectAsync(IPAddress address, int port, CancellationToken ct)
        {
            Connections.Add((address, port));
            throw new SocketException((int)SocketError.NetworkUnreachable);
        }
    }
}
