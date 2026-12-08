using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Real SQL leases, outbox and settlement; the callback recipient and Passport are
// synthetic. The shared fixture rejects every non-loopback database connection.
[Collection("SqlIntegration")]
public sealed class PasarelaNotificacionDeliverySqlTests
{
    [Fact]
    public async Task Production_flag_without_explicit_selection_does_not_lease_or_deliver_existing_paid_events()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync();
        var integration = await Mint(f, "No selected destination");
        var payment = await Pay(f, integration);
        Configure(f, null);
        var recipient = new SignedRecipient(integration.WebhookSecret);
        var before = await NotificationSnapshot(f, payment.NotificationId);

        Assert.Equal(0, await Run(f, recipient));
        Assert.Equal(0, recipient.Calls);
        Assert.Equal(before, await NotificationSnapshot(f, payment.NotificationId));
        await using var db = f.Abrir();
        var row = await db.PasarelaNotificaciones.SingleAsync(x => x.IdNotificacion == payment.NotificationId);
        Assert.Equal("PENDING", row.Estado); Assert.Equal(0, row.Intentos);
        Assert.Null(row.LeaseToken); Assert.Null(row.LeaseHastaUtc); Assert.Null(row.FechaEntregaUtc);
        await AssertMoney(f, 1, 5000m);
    }

    [Fact]
    public async Task Production_selection_delivers_only_the_selected_public_integration_and_leaves_other_rows_untouched()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync();
        var selected = await Mint(f, "Selected destination");
        var excluded = await Mint(f, "Unselected destination");
        // The older unselected event is a due candidate unless the SQL query
        // applies the public integration allowlist before taking a lease.
        var other = await Pay(f, excluded);
        var approved = await Pay(f, selected);
        var otherBefore = await NotificationSnapshot(f, other.NotificationId);
        Configure(f, selected.IdIntegracion);
        var recipient = new SignedRecipient(selected.WebhookSecret);

        Assert.Equal(1, await Run(f, recipient));
        Assert.Equal(0, await Run(f, recipient));
        Assert.Equal(1, recipient.Calls); Assert.Equal(1, recipient.CommittedEvents);
        Assert.Equal(approved.EventId, Assert.Single(recipient.Deliveries).EventId);
        Assert.All(recipient.Deliveries, x => Assert.True(x.SignatureValid));
        Assert.Equal(otherBefore, await NotificationSnapshot(f, other.NotificationId));
        await AssertDelivered(f, approved.NotificationId, 1);
        await AssertMoney(f, 2, 10000m);
    }

    [Fact]
    public async Task Lost_ack_replays_the_same_signed_event_without_a_second_credit_ledger_or_inbox()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync();
        var integration = await Mint(f, "Lost acknowledgement");
        var payment = await Pay(f, integration);
        Configure(f, integration.IdIntegracion);
        var recipient = new SignedRecipient(integration.WebhookSecret) { LoseFirstAcknowledgement = true };

        Assert.Equal(0, await Run(f, recipient));
        Assert.Equal(1, recipient.CommittedEvents); // Recipient committed; its HTTP ACK was lost.
        await AssertPendingRetry(f, payment.NotificationId, "CALLBACK_TIMEOUT");
        await AssertMoney(f, 1, 5000m);
        await ReplaySettledInbox(f, payment.InboxId);
        await MakeDue(f, payment.NotificationId);

        Assert.Equal(1, await Run(f, recipient));
        Assert.Equal(0, await Run(f, recipient));
        Assert.Equal(2, recipient.Calls); Assert.Equal(1, recipient.CommittedEvents);
        AssertStableSignedEvent(recipient, payment.EventId);
        await AssertDelivered(f, payment.NotificationId, 2);
        await ReplaySettledInbox(f, payment.InboxId);
        await AssertMoney(f, 1, 5000m);
    }

    [Fact]
    public async Task Unavailable_callback_recovers_the_same_event_without_losing_or_reapplying_the_bank_payment()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync();
        var integration = await Mint(f, "Unavailable callback");
        var payment = await Pay(f, integration);
        Configure(f, integration.IdIntegracion);
        var recipient = new SignedRecipient(integration.WebhookSecret) { FailFirstConnection = true };

        Assert.Equal(0, await Run(f, recipient));
        Assert.Equal(0, recipient.CommittedEvents);
        await AssertPendingRetry(f, payment.NotificationId, "CALLBACK_UNAVAILABLE");
        await AssertMoney(f, 1, 5000m);
        await ReplaySettledInbox(f, payment.InboxId);
        await MakeDue(f, payment.NotificationId);

        Assert.Equal(1, await Run(f, recipient));
        Assert.Equal(0, await Run(f, recipient));
        Assert.Equal(2, recipient.Calls); Assert.Equal(1, recipient.CommittedEvents);
        AssertStableSignedEvent(recipient, payment.EventId);
        await AssertDelivered(f, payment.NotificationId, 2);
        await AssertMoney(f, 1, 5000m);
    }

    private static async Task<PasarelaIntegracionCreadaResponse> Mint(PasarelaSqlFixture f, string name)
    {
        await using var db = f.Abrir();
        var service = f.Integracion(db);
        var created = await service.CrearAsync(f.Usuario, new(name, "https://merchant.example", "/callback", f.Sede), default);
        Assert.Equal("PENDING", created.Estado);
        Assert.Equal("ACTIVE", (await service.VerificarCallbackAsync(f.Usuario, created.IdIntegracion, default)).Estado);
        return created;
    }

    private sealed record PaidEvent(long InboxId, long NotificationId, Guid EventId);

    private static async Task<PaidEvent> Pay(PasarelaSqlFixture f, PasarelaIntegracionCreadaResponse integration)
    {
        long id;
        await using (var db = f.Abrir())
            id = await db.PasarelaIntegraciones.Where(x => x.IdPublico == integration.IdIntegracion).Select(x => x.IdIntegracion).SingleAsync();
        var cobro = await f.CrearAsync(idIntegracion: id);
        var inbox = await f.InboxAsync(cobro.IdPublico);
        await using var apply = f.Abrir();
        Assert.True(await f.Aplicacion(apply).ProcesarInboxAsync(inbox.IdInbox));
        var row = await apply.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdIntegracion == id);
        Assert.Equal("PENDING", row.Estado); Assert.Equal(0, row.Intentos);
        Assert.Equal("PAID", (await apply.PasarelaCobros.AsNoTracking().SingleAsync(x => x.IdPublico == cobro.IdPublico)).Estado);
        return new(inbox.IdInbox, row.IdNotificacion, row.IdEvento);
    }

    private static void Configure(PasarelaSqlFixture f, Guid? selected)
    {
        f.ConfigOverride = new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PasarelaNotificacionWorker.WorkerFlag] = "true",
            [PasarelaNotificacionDeliveryPolicy.AllowedIntegrations] = selected?.ToString("D")
        }).Build();
    }

    private static async Task<int> Run(PasarelaSqlFixture f, IPasarelaCallbackTransport recipient)
    {
        // Every attempt is a fresh process scope, never a tracked notification
        // left over from the preceding ExecuteUpdateAsync lease or completion.
        await using var db = f.Abrir();
        return await new PasarelaNotificacionWorker(db, f.Integracion(db), recipient, f.Config, new Production()).EjecutarLoteAsync(default);
    }

    private static async Task<string> NotificationSnapshot(PasarelaSqlFixture f, long id)
    {
        await using var db = f.Abrir();
        return JsonSerializer.Serialize(await db.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdNotificacion == id));
    }

    private static async Task MakeDue(PasarelaSqlFixture f, long id)
    {
        await using var db = f.Abrir();
        Assert.Equal(1, await db.PasarelaNotificaciones.Where(x => x.IdNotificacion == id && x.Estado == "PENDING"
                && x.LeaseToken == null && x.LeaseHastaUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProximoIntentoUtc, DateTime.UtcNow.AddSeconds(-1))));
    }

    private static async Task AssertPendingRetry(PasarelaSqlFixture f, long id, string code)
    {
        await using var db = f.Abrir();
        var row = await db.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdNotificacion == id);
        Assert.Equal("PENDING", row.Estado); Assert.Equal(1, row.Intentos); Assert.Equal(code, row.UltimoCodigo);
        Assert.Null(row.LeaseToken); Assert.Null(row.LeaseHastaUtc); Assert.Null(row.FechaEntregaUtc);
        Assert.True(row.ProximoIntentoUtc > row.FechaCreacionUtc);
    }

    private static async Task AssertDelivered(PasarelaSqlFixture f, long id, int attempts)
    {
        await using var db = f.Abrir();
        var row = await db.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdNotificacion == id);
        Assert.Equal("DELIVERED", row.Estado); Assert.Equal(attempts, row.Intentos);
        Assert.Null(row.LeaseToken); Assert.Null(row.LeaseHastaUtc); Assert.Null(row.UltimoCodigo);
        Assert.NotNull(row.FechaEntregaUtc);
    }

    private static async Task ReplaySettledInbox(PasarelaSqlFixture f, long id)
    {
        await using var db = f.Abrir();
        Assert.True(await f.Aplicacion(db).ProcesarInboxAsync(id));
    }

    private static async Task AssertMoney(PasarelaSqlFixture f, int count, decimal total)
    {
        await using var db = f.Abrir();
        var payments = await db.PasarelaPagos.AsNoTracking().Where(x => x.IdComercio == f.Comercio).ToListAsync();
        Assert.Equal(count, payments.Count);
        Assert.All(payments, x => { Assert.Equal("PAID", x.Estado); Assert.NotNull(x.IdTransaccionLedger); });
        Assert.Equal(total, payments.Sum(x => x.Monto));
        Assert.Equal(total, await db.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        var movements = await db.WalletMovimientos.AsNoTracking().Where(x => x.IdWallet == f.Wallet).ToListAsync();
        Assert.Equal(count, movements.Count); Assert.Equal(total, movements.Sum(x => x.Valor));
        Assert.All(movements, x => { Assert.Equal("C", x.Naturaleza); Assert.Equal("APLICADO", x.Estado); });
        var ledgerIds = payments.Select(x => x.IdTransaccionLedger!.Value).ToArray();
        Assert.Equal(count, ledgerIds.Distinct().Count());
        var headers = await db.LedgerTransacciones.AsNoTracking().Where(x => ledgerIds.Contains(x.IdTransaccionLedger)).ToListAsync();
        Assert.Equal(count, headers.Count);
        Assert.All(headers, x => Assert.Equal("PASARELA_QR_COBRO", x.TipoTransaccion));
        var entries = await db.LedgerMovimientos.AsNoTracking().Where(x => ledgerIds.Contains(x.IdTransaccionLedger)).ToListAsync();
        Assert.Equal(count * 2, entries.Count);
        Assert.Equal(total, entries.Where(x => x.Naturaleza == "D").Sum(x => x.Valor));
        Assert.Equal(total, entries.Where(x => x.Naturaleza == "C").Sum(x => x.Valor));
        foreach (var payment in payments)
        {
            var pair = entries.Where(x => x.IdTransaccionLedger == payment.IdTransaccionLedger).ToArray();
            Assert.Equal(payment.Monto, Assert.Single(pair, x => x.Naturaleza == "D").Valor);
            Assert.Equal(payment.Monto, Assert.Single(pair, x => x.Naturaleza == "C").Valor);
        }
        var paymentIds = payments.Select(x => x.PassportPaymentId).ToArray();
        Assert.Equal(count, await db.WalletRecargasBrebInbox.CountAsync(x => paymentIds.Contains(x.PassportPaymentId)));
        Assert.Equal(count, await db.PassportInboundAsignaciones.CountAsync(x => paymentIds.Contains(x.PassportPaymentId)));
        Assert.Equal(count, await db.PasarelaNotificaciones.CountAsync(x => db.PasarelaIntegraciones.Any(i => i.IdIntegracion == x.IdIntegracion && i.IdComercio == f.Comercio)));
        Assert.False(await db.WalletRecargasBreb.AnyAsync(x => x.IdWallet == f.Wallet));
    }

    private static void AssertStableSignedEvent(SignedRecipient recipient, Guid id)
    {
        Assert.Equal(2, recipient.Deliveries.Count);
        Assert.All(recipient.Deliveries, x => { Assert.Equal(id, x.EventId); Assert.True(x.SignatureValid); });
        Assert.Equal(recipient.Deliveries[0].Body, recipient.Deliveries[1].Body);
        // The real sender renews its timestamp on retries. The HMAC remains
        // identical for identical canonical inputs; the wire signature need not.
        Assert.Equal(recipient.Deliveries[0].CanonicalSignature, recipient.Deliveries[1].CanonicalSignature);
    }

    private sealed record Delivery(Guid EventId, string Body, bool SignatureValid, string CanonicalSignature);

    private sealed class SignedRecipient(string expectedSecret) : IPasarelaCallbackTransport
    {
        private readonly HashSet<Guid> committed = [];
        private long? canonicalTimestamp;
        internal int Calls { get; private set; }
        internal int CommittedEvents => committed.Count;
        internal List<Delivery> Deliveries { get; } = [];
        internal bool LoseFirstAcknowledgement { get; init; }
        internal bool FailFirstConnection { get; init; }

        public Task<PasarelaCallbackResult> SendAsync(Uri target, Guid id, string body, string secret, CancellationToken ct)
        {
            Calls++;
            var now = DateTimeOffset.UtcNow;
            var timestamp = now.ToUnixTimeSeconds(); canonicalTimestamp ??= timestamp;
            // This is the same signer as PasarelaCallbackTransport. The receiver
            // independently verifies against the secret provisioned on creation.
            var signature = PasarelaWebhookSignature.Sign(secret, timestamp, id, body);
            var valid = target == new Uri("https://merchant.example/callback")
                && PasarelaWebhookSignature.Verify(expectedSecret, timestamp.ToString(CultureInfo.InvariantCulture), id.ToString("D"), body, signature, now);
            using var json = JsonDocument.Parse(body);
            valid &= json.RootElement.GetProperty("eventId").GetGuid() == id
                && json.RootElement.GetProperty("type").GetString() == "payment.paid";
            Deliveries.Add(new(id, body, valid, PasarelaWebhookSignature.Sign(secret, canonicalTimestamp.Value, id, body)));
            if (!valid) return Task.FromResult(new PasarelaCallbackResult(false, 401, "", "CALLBACK_REJECTED"));
            if (FailFirstConnection && Calls == 1)
                return Task.FromResult(new PasarelaCallbackResult(false, null, "", "CALLBACK_UNAVAILABLE"));
            // A receiver commits/deduplicates the stable event before sending ACK.
            committed.Add(id);
            if (LoseFirstAcknowledgement && Calls == 1)
                return Task.FromResult(new PasarelaCallbackResult(false, null, "", "CALLBACK_TIMEOUT"));
            return Task.FromResult(new PasarelaCallbackResult(true, 200, JsonSerializer.Serialize(new { received = true, eventId = id }), ""));
        }
    }

    private sealed class Production : IAmbienteXpay
    {
        public string Nombre => "Production";
        public bool PermiteMecanismosNoProductivos => false;
        public bool EsProductivo => true;
    }
}
