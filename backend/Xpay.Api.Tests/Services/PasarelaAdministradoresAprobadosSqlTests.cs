using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

[Collection("SqlIntegration")]
[Trait("Category", "ContinuidadQaSql")]
public sealed class PasarelaAdministradoresAprobadosSqlTests
{
    private const string ApprovedAdminsFlag = "XPAY_PASARELA_ADMINISTRADORES_APROBADOS_ENABLED";

    private static void EnableApprovedAdmins(PasarelaSqlFixture f) => f.ConfigOverride =
        new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ApprovedAdminsFlag] = "true",
            // Deliberately excludes the fixture's real operational merchant.
            ["XPAY_PASARELA_COMERCIOS_HABILITADOS"] = long.MaxValue.ToString(CultureInfo.InvariantCulture)
        }).Build();

    [Fact]
    public async Task Administrador_aprobado_fuera_de_lista_accede_y_crea_integracion_sin_KYC_personal()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f);
        await using var db = f.Abrir();
        var scope = await f.Core(db).ResolverScopeAsync(f.Usuario);
        Assert.Equal("ADMIN_COMERCIO", scope.RolComercio);
        Assert.Equal(f.Comercio, scope.IdComercioExistente);
        Assert.True(f.Core(db).GatewayCompletoDisponible(scope));
        var integration = await f.Integracion(db).CrearAsync(f.Usuario,
            new("Integración sintética aprobada", "https://store.example", "/xpay/callback", f.Sede), default);
        Assert.Equal("PENDING", integration.Estado);
        var stored = await db.PasarelaIntegraciones.AsNoTracking().SingleAsync(x => x.IdPublico == integration.IdIntegracion);
        Assert.Equal(f.Comercio, stored.IdComercio); Assert.Equal(f.Aliado, stored.IdComercioAliado);
        Assert.Equal(f.Usuario, stored.IdActorUsuario); Assert.Equal(f.Sede, stored.IdEstablecimiento);
        Assert.NotEqual(integration.ApiKey, stored.ApiKeyHash);
        Assert.Empty(f.QrFake.Requests);
        Assert.False(await db.Wallets.AnyAsync(x => x.IdPersona == f.Persona));
        Assert.False(await db.KycVerificaciones.AnyAsync(x => x.IdUsuario == f.Usuario));
        Assert.Equal(0m, await db.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
    }

    [Fact]
    public async Task Dos_administradores_habilitados_conservan_aislamiento_de_integraciones_y_sedes()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var first = new PasarelaSqlFixture(cs); await first.SembrarAsync(); await first.HacerOperadorTipadoAsync();
        await using var second = new PasarelaSqlFixture(cs); await second.SembrarAsync(); await second.HacerOperadorTipadoAsync();
        EnableApprovedAdmins(first); EnableApprovedAdmins(second);
        await using var db = first.Abrir();
        var a = await first.Integracion(db).CrearAsync(first.Usuario,
            new("Tienda sintética uno", "https://first.example", "/callback", first.Sede), default);
        var b = await second.Integracion(db).CrearAsync(second.Usuario,
            new("Tienda sintética dos", "https://second.example", "/callback", second.Sede), default);
        Assert.Equal(a.IdIntegracion, Assert.Single(await first.Integracion(db).ListarAsync(first.Usuario, default)).IdIntegracion);
        Assert.Equal(b.IdIntegracion, Assert.Single(await second.Integracion(db).ListarAsync(second.Usuario, default)).IdIntegracion);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => first.Integracion(db).VerificarCallbackAsync(first.Usuario, b.IdIntegracion, default));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => first.Integracion(db).RevocarAsync(first.Usuario, b.IdIntegracion, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => first.Integracion(db).CrearAsync(first.Usuario,
            new("Sede ajena", "https://first.example", "/other", second.Sede), default));
        Assert.Equal(2, await db.PasarelaIntegraciones.CountAsync(x => x.IdComercio == first.Comercio || x.IdComercio == second.Comercio));
        Assert.All(await db.PasarelaIntegraciones.Where(x => x.IdComercio == second.Comercio).ToListAsync(), x => Assert.Equal("PENDING", x.Estado));
        Assert.Empty(first.QrFake.Requests); Assert.Empty(second.QrFake.Requests);
    }

    [Theory]
    [InlineData("correo")]
    [InlineData("aprobacion")]
    [InlineData("convenio")]
    [InlineData("wallet")]
    [InlineData("vinculo")]
    [InlineData("vinculos_multiples")]
    [InlineData("consulta_contable")]
    [InlineData("comercio")]
    public async Task Modo_general_no_omite_requisitos_actuales_ni_acepta_scope_anterior(string change)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f);
        await using (var read = f.Abrir()) Assert.True(f.Core(read).GatewayCompletoDisponible(await f.Core(read).ResolverScopeAsync(f.Usuario)));
        await using (var seed = f.Abrir())
        {
            switch (change)
            {
                case "correo":
                    await seed.Usuarios.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailVerificado, false)); break;
                case "aprobacion":
                    await seed.AccesosNegocio.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVO")); break;
                case "convenio":
                    await seed.ComerciosAliados.Where(x => x.IdComercioAliado == f.Aliado).ExecuteUpdateAsync(s => s
                        .SetProperty(x => x.FechaInicioConvenio, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-10)))
                        .SetProperty(x => x.FechaFinConvenio, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-3)))); break;
                case "wallet":
                    await seed.Wallets.Where(x => x.IdWallet == f.Wallet).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVA")); break;
                case "vinculo":
                    await seed.ComercioUsuarios.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVO")); break;
                case "vinculos_multiples":
                    seed.ComercioUsuarios.Add(new() { IdUsuario = f.Usuario, IdComercioAliado = f.Aliado, IdComercioExistente = f.Comercio,
                        IdEstablecimiento = f.Sede, RolComercio = "CAJERO", Estado = "ACTIVO", CreatedAt = DateTime.UtcNow });
                    await seed.SaveChangesAsync(); break;
                case "consulta_contable":
                    var role = await seed.Roles.Where(x => x.Codigo == "CONSULTA_CONTABLE_XPAY" && x.Estado == "ACTIVO").Select(x => x.IdRol).SingleAsync();
                    seed.UsuarioRoles.Add(new() { IdUsuario = f.Usuario, IdRol = role, Estado = "ACTIVO", FechaAsignacion = DateTime.UtcNow });
                    await seed.SaveChangesAsync(); break;
                case "comercio":
                    await seed.Comercios.Where(x => x.IdComercio == f.Comercio).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVO")); break;
                default: throw new InvalidOperationException("Caso sintético desconocido.");
            }
        }
        await using var db = f.Abrir();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Core(db).ResolverScopeAsync(f.Usuario));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Integracion(db).CrearAsync(f.Usuario,
            new("Acceso revocado", "https://store.example", "/callback", f.Sede), default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Core(db).CrearAsync(f.Scope,
            new(5000, "scope-anterior", IdEstablecimiento: f.Sede), Guid.NewGuid()));
        Assert.Empty(f.QrFake.Requests);
        Assert.False(await db.PasarelaIntegraciones.AnyAsync(x => x.IdComercio == f.Comercio));
        Assert.False(await db.PasarelaCobros.AnyAsync(x => x.IdComercio == f.Comercio));
        Assert.False(await db.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
    }

    [Theory]
    [InlineData("CAJERO")]
    [InlineData("ADMIN_SEDE_COMERCIO")]
    public async Task Modo_de_administradores_no_amplia_permisos_de_cajeros_ni_administradores_de_sede(string role)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync();
        // The existing operational schema supports site administrators, but
        // business invitations intentionally accept only merchant admins and
        // cashiers. Exercise a legitimate legacy site admin without weakening
        // that invitation constraint or fabricating an unsupported request.
        if (role != "ADMIN_SEDE_COMERCIO") await f.HacerOperadorTipadoAsync();
        EnableApprovedAdmins(f);
        await ChangeOperationalRole(f, role);
        await using var db = f.Abrir(); var scope = await f.Core(db).ResolverScopeAsync(f.Usuario);
        Assert.Equal(role, scope.RolComercio); Assert.Equal(f.Sede, scope.IdEstablecimiento);
        Assert.Equal(role == "CAJERO", await db.AccesosNegocio.AnyAsync(x => x.IdUsuario == f.Usuario));
        Assert.False(f.Core(db).GatewayCompletoDisponible(scope));
        Assert.Throws<PasarelaNoDisponibleException>(() => f.Core(db).ExigirPuedeCrearCobros(scope));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Integracion(db).CrearAsync(f.Usuario,
            new("Rol no autorizado", "https://store.example", "/callback", f.Sede), default));
        Assert.Empty(f.QrFake.Requests); Assert.False(await db.PasarelaIntegraciones.AnyAsync(x => x.IdComercio == f.Comercio));
    }

    [Fact]
    public async Task El_cliente_no_puede_elegir_otro_comercio_falsificando_un_scope_de_administrador()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs); await f.SembrarAsync(); await f.HacerOperadorTipadoAsync();
        await using var other = new PasarelaSqlFixture(cs); await other.SembrarAsync(); await other.HacerOperadorTipadoAsync();
        EnableApprovedAdmins(f);
        var forged = f.Scope with { IdComercioAliado = other.Aliado, IdComercioExistente = other.Comercio };
        await using var db = f.Abrir();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => f.Core(db).CrearAsync(forged,
            new(5000, "scope-ajeno", IdEstablecimiento: other.Sede), Guid.NewGuid()));
        Assert.Empty(f.QrFake.Requests);
        Assert.False(await db.PasarelaCobros.AnyAsync(x => x.IdComercio == f.Comercio || x.IdComercio == other.Comercio));
    }

    [Fact]
    public async Task Administrador_nuevo_recupera_respuesta_perdida_por_GET_sin_otro_POST_ni_abono()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f); f.QrFake.LoseResponse = true;
        var initial = await f.CrearAsync(); Assert.Equal("GENERATION_UNCERTAIN", initial.Estado);
        PasarelaCobro cobro;
        await using (var db = f.Abrir()) cobro = await db.PasarelaCobros.AsNoTracking().SingleAsync(x => x.IdPublico == initial.IdPublico);
        var bank = new WorkerBank(cobro);
        await using (var db = f.Abrir()) Assert.Equal(1, await Worker(f, db, bank).EjecutarAsync());
        await using (var db = f.Abrir())
        {
            var current = await db.PasarelaCobros.SingleAsync(x => x.IdCobro == cobro.IdCobro);
            Assert.Equal("PENDING", current.Estado); Assert.Equal(cobro.IdempotencyKey, current.IdempotencyKey);
            Assert.Equal(cobro.IdPublico, current.IdPublico); Assert.NotNull(current.QrData);
            Assert.False(await db.PasarelaPagos.AnyAsync(x => x.IdComercio == f.Comercio));
            Assert.False(await db.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
            Assert.Equal(0, await Worker(f, db, bank).EjecutarAsync());
        }
        Assert.Single(f.QrFake.Requests); Assert.Equal(1, bank.ListCalls); Assert.Equal(1, bank.RetrieveCalls);
    }

    [Theory]
    [InlineData("vinculo_inactivo")]
    [InlineData("rol_cajero")]
    public async Task Recuperacion_revalida_al_administrador_y_marca_revision_sin_consultar_banco(string change)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f); f.QrFake.LoseResponse = true;
        var initial = await f.CrearAsync(); PasarelaCobro cobro;
        await using (var db = f.Abrir()) cobro = await db.PasarelaCobros.AsNoTracking().SingleAsync(x => x.IdPublico == initial.IdPublico);
        if (change == "rol_cajero") await ChangeOperationalRole(f, "CAJERO");
        else
        {
            await using var update = f.Abrir();
            await update.ComercioUsuarios.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s.SetProperty(x => x.Estado, "INACTIVO"));
        }
        var bank = new WorkerBank(cobro);
        await using (var db = f.Abrir()) Assert.Equal(0, await Worker(f, db, bank).EjecutarAsync());
        await using (var db = f.Abrir())
        {
            var current = await db.PasarelaCobros.SingleAsync(x => x.IdCobro == cobro.IdCobro);
            Assert.Equal("REVIEW", current.Estado); Assert.Equal("CREATOR_SCOPE_REQUIRES_REVIEW", current.Motivo);
            Assert.False(await db.PasarelaQrRecuperaciones.AnyAsync(x => x.IdCobro == cobro.IdCobro));
            Assert.False(await db.WalletMovimientos.AnyAsync(x => x.IdWallet == f.Wallet));
        }
        Assert.Single(f.QrFake.Requests); Assert.Equal(0, bank.ListCalls); Assert.Equal(0, bank.RetrieveCalls);
    }

    [Fact]
    public async Task Integracion_nueva_verificada_recibe_un_evento_y_lista_GUID_malformada_no_toma_lease()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f);
        var integration = await MintVerifiedIntegration(f);
        var payment = await PayWithNotification(f, integration);
        var recipient = new SignedRecipient(integration.WebhookSecret);
        ConfigureNotifications(f, "*");
        string before;
        await using (var db = f.Abrir()) before = JsonSerializer.Serialize(await db.PasarelaNotificaciones.AsNoTracking()
            .SingleAsync(x => x.IdNotificacion == payment.NotificationId));
        Assert.Equal(0, await RunNotifications(f, recipient)); Assert.Equal(0, recipient.Calls);
        await using (var db = f.Abrir()) Assert.Equal(before, JsonSerializer.Serialize(await db.PasarelaNotificaciones.AsNoTracking()
            .SingleAsync(x => x.IdNotificacion == payment.NotificationId)));
        await AssertSinglePayment(f, payment.InboxId);

        // A valid legacy selection names a different integration. Only the
        // verified, currently approved administrator policy can select this one.
        ConfigureNotifications(f, Guid.NewGuid().ToString("D"));
        Assert.Equal(1, await RunNotifications(f, recipient));
        Assert.Equal(0, await RunNotifications(f, recipient));
        Assert.Equal(1, recipient.Calls); Assert.Equal(1, recipient.CommittedEvents);
        Assert.Equal(payment.EventId, Assert.Single(recipient.Deliveries).Id);
        Assert.All(recipient.Deliveries, x => Assert.True(x.SignatureValid));
        await using (var db = f.Abrir())
        {
            var row = await db.PasarelaNotificaciones.SingleAsync(x => x.IdNotificacion == payment.NotificationId);
            Assert.Equal("DELIVERED", row.Estado); Assert.Equal(1, row.Intentos);
            Assert.Null(row.LeaseToken); Assert.Null(row.LeaseHastaUtc); Assert.NotNull(row.FechaEntregaUtc);
        }
        await AssertSinglePayment(f, payment.InboxId);
    }

    [Theory]
    [InlineData("verificacion")]
    [InlineData("correo")]
    public async Task Aviso_de_pago_no_sale_si_la_integracion_o_su_administrador_pierden_requisitos(string change)
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f);
        var integration = await MintVerifiedIntegration(f);
        var payment = await PayWithNotification(f, integration);
        ConfigureNotifications(f, Guid.NewGuid().ToString("D"));
        await using (var db = f.Abrir())
        {
            if (change == "verificacion")
                await db.PasarelaIntegraciones.Where(x => x.IdPublico == integration.IdIntegracion)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.FechaVerificacionUtc, (DateTime?)null));
            else
                await db.Usuarios.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s.SetProperty(x => x.EmailVerificado, false));
        }
        var recipient = new SignedRecipient(integration.WebhookSecret);
        Assert.Equal(0, await RunNotifications(f, recipient)); Assert.Equal(0, recipient.Calls);
        await using (var db = f.Abrir())
        {
            var row = await db.PasarelaNotificaciones.SingleAsync(x => x.IdNotificacion == payment.NotificationId);
            Assert.Equal(payment.EventId, row.IdEvento); Assert.Equal("PENDING", row.Estado); Assert.Null(row.FechaEntregaUtc);
        }
        await AssertSinglePayment(f, payment.InboxId);
    }

    [Fact]
    public async Task Aviso_de_integracion_nueva_reintenta_mismo_evento_tras_ACK_perdido_sin_reabonar()
    {
        if (!PasarelaSqlFixture.Conexion(out var cs)) return;
        await using var f = new PasarelaSqlFixture(cs);
        await f.SembrarAsync(); await f.HacerOperadorTipadoAsync(); EnableApprovedAdmins(f);
        var integration = await MintVerifiedIntegration(f);
        var payment = await PayWithNotification(f, integration);
        ConfigureNotifications(f, Guid.NewGuid().ToString("D"));
        var recipient = new SignedRecipient(integration.WebhookSecret) { LoseFirstAcknowledgement = true };
        Assert.Equal(0, await RunNotifications(f, recipient));
        Assert.Equal(1, recipient.CommittedEvents);
        await AssertSinglePayment(f, payment.InboxId);
        await using (var db = f.Abrir())
        {
            Assert.True(await f.Aplicacion(db).ProcesarInboxAsync(payment.InboxId));
            var row = await db.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdNotificacion == payment.NotificationId);
            Assert.Equal("PENDING", row.Estado); Assert.Equal("CALLBACK_TIMEOUT", row.UltimoCodigo);
            Assert.Equal(1, row.Intentos); Assert.Null(row.LeaseToken); Assert.Null(row.LeaseHastaUtc);
            Assert.Equal(1, await db.PasarelaNotificaciones.Where(x => x.IdNotificacion == payment.NotificationId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProximoIntentoUtc, DateTime.UtcNow.AddSeconds(-1))));
        }
        Assert.Equal(1, await RunNotifications(f, recipient));
        Assert.Equal(0, await RunNotifications(f, recipient));
        Assert.Equal(2, recipient.Calls); Assert.Equal(1, recipient.CommittedEvents);
        Assert.All(recipient.Deliveries, x => { Assert.Equal(payment.EventId, x.Id); Assert.True(x.SignatureValid); });
        Assert.Equal(recipient.Deliveries[0].Body, recipient.Deliveries[1].Body);
        Assert.Equal(recipient.Deliveries[0].CanonicalSignature, recipient.Deliveries[1].CanonicalSignature);
        await using (var db = f.Abrir())
        {
            var row = await db.PasarelaNotificaciones.SingleAsync(x => x.IdNotificacion == payment.NotificationId);
            Assert.Equal("DELIVERED", row.Estado); Assert.Equal(2, row.Intentos);
            Assert.Null(row.LeaseToken); Assert.Null(row.LeaseHastaUtc);
            Assert.True(await f.Aplicacion(db).ProcesarInboxAsync(payment.InboxId));
        }
        await AssertSinglePayment(f, payment.InboxId);
    }

    private sealed record PaidEvent(long InboxId, long NotificationId, Guid EventId);

    private static async Task<PasarelaIntegracionCreadaResponse> MintVerifiedIntegration(PasarelaSqlFixture f)
    {
        await using var db = f.Abrir(); var service = f.Integracion(db);
        var created = await service.CrearAsync(f.Usuario, new("Nueva tienda sintética", "https://merchant.example", "/callback", f.Sede), default);
        Assert.Equal("ACTIVE", (await service.VerificarCallbackAsync(f.Usuario, created.IdIntegracion, default)).Estado);
        return created;
    }

    private static async Task<PaidEvent> PayWithNotification(PasarelaSqlFixture f, PasarelaIntegracionCreadaResponse integration)
    {
        long id;
        await using (var db = f.Abrir()) id = await db.PasarelaIntegraciones.Where(x => x.IdPublico == integration.IdIntegracion)
            .Select(x => x.IdIntegracion).SingleAsync();
        var order = await f.CrearAsync(idIntegracion: id); var inbox = await f.InboxAsync(order.IdPublico);
        await using var apply = f.Abrir(); Assert.True(await f.Aplicacion(apply).ProcesarInboxAsync(inbox.IdInbox));
        var notification = await apply.PasarelaNotificaciones.AsNoTracking().SingleAsync(x => x.IdIntegracion == id);
        Assert.Equal("PENDING", notification.Estado); Assert.Equal(0, notification.Intentos);
        return new(inbox.IdInbox, notification.IdNotificacion, notification.IdEvento);
    }

    private static void ConfigureNotifications(PasarelaSqlFixture f, string legacySelection) => f.ConfigOverride =
        new ConfigurationBuilder().AddConfiguration(f.Config).AddInMemoryCollection(new Dictionary<string, string?>
        {
            [PasarelaNotificacionWorker.WorkerFlag] = "true",
            [PasarelaNotificacionDeliveryPolicy.AllowedIntegrations] = legacySelection
        }).Build();

    private static async Task<int> RunNotifications(PasarelaSqlFixture f, IPasarelaCallbackTransport recipient)
    {
        await using var db = f.Abrir();
        return await new PasarelaNotificacionWorker(db, f.Integracion(db), recipient, f.Config, new Production()).EjecutarLoteAsync(default);
    }

    private static async Task AssertSinglePayment(PasarelaSqlFixture f, long inboxId)
    {
        await using var db = f.Abrir();
        var payment = Assert.Single(await db.PasarelaPagos.AsNoTracking().Where(x => x.IdComercio == f.Comercio).ToListAsync());
        Assert.Equal("PAID", payment.Estado); Assert.Equal(5000m, payment.Monto); Assert.NotNull(payment.IdTransaccionLedger);
        Assert.Equal(5000m, await db.WalletSaldos.Where(x => x.IdWallet == f.Wallet).Select(x => x.SaldoDisponible).SingleAsync());
        var movement = Assert.Single(await db.WalletMovimientos.Where(x => x.IdWallet == f.Wallet).ToListAsync());
        Assert.Equal(5000m, movement.Valor); Assert.Equal("C", movement.Naturaleza); Assert.Equal(payment.IdTransaccionLedger, movement.IdTransaccionLedger);
        Assert.Single(await db.LedgerTransacciones.Where(x => x.IdTransaccionLedger == payment.IdTransaccionLedger).ToListAsync());
        var entries = await db.LedgerMovimientos.Where(x => x.IdTransaccionLedger == payment.IdTransaccionLedger).ToListAsync();
        Assert.Equal(2, entries.Count); Assert.Equal(5000m, Assert.Single(entries, x => x.Naturaleza == "D").Valor);
        Assert.Equal(5000m, Assert.Single(entries, x => x.Naturaleza == "C").Valor);
        Assert.Single(await db.WalletRecargasBrebInbox.Where(x => x.IdInbox == inboxId).ToListAsync());
        Assert.Single(await db.PassportInboundAsignaciones.Where(x => x.PassportPaymentId == payment.PassportPaymentId).ToListAsync());
        Assert.Single(await db.PasarelaNotificaciones.Where(x => db.PasarelaIntegraciones.Any(i => i.IdIntegracion == x.IdIntegracion && i.IdComercio == f.Comercio)).ToListAsync());
        Assert.Single(f.QrFake.Requests);
    }

    private sealed record SignedDelivery(Guid Id, string Body, bool SignatureValid, string CanonicalSignature);
    private sealed class SignedRecipient(string expectedSecret) : IPasarelaCallbackTransport
    {
        private readonly HashSet<Guid> committed = [];
        private long? canonicalTimestamp;
        internal int Calls { get; private set; }
        internal int CommittedEvents => committed.Count;
        internal bool LoseFirstAcknowledgement { get; init; }
        internal List<SignedDelivery> Deliveries { get; } = [];
        public Task<PasarelaCallbackResult> SendAsync(Uri target, Guid id, string body, string secret, CancellationToken ct)
        {
            Calls++; var now = DateTimeOffset.UtcNow; var timestamp = now.ToUnixTimeSeconds(); canonicalTimestamp ??= timestamp;
            var signature = PasarelaWebhookSignature.Sign(secret, timestamp, id, body);
            var valid = target == new Uri("https://merchant.example/callback") && PasarelaWebhookSignature.Verify(expectedSecret,
                timestamp.ToString(CultureInfo.InvariantCulture), id.ToString("D"), body, signature, now);
            using var json = JsonDocument.Parse(body);
            valid &= json.RootElement.GetProperty("eventId").GetGuid() == id && json.RootElement.GetProperty("type").GetString() == "payment.paid";
            Deliveries.Add(new(id, body, valid, PasarelaWebhookSignature.Sign(secret, canonicalTimestamp.Value, id, body)));
            if (!valid) return Task.FromResult(new PasarelaCallbackResult(false, 401, "", "CALLBACK_REJECTED"));
            committed.Add(id);
            if (LoseFirstAcknowledgement && Calls == 1) return Task.FromResult(new PasarelaCallbackResult(false, null, "", "CALLBACK_TIMEOUT"));
            return Task.FromResult(new PasarelaCallbackResult(true, 200, JsonSerializer.Serialize(new { received = true, eventId = id }), ""));
        }
    }

    private sealed class Production : IAmbienteXpay
    {
        public string Nombre => "Production";
        public bool PermiteMecanismosNoProductivos => false;
        public bool EsProductivo => true;
    }

    private static async Task ChangeOperationalRole(PasarelaSqlFixture f, string role)
    {
        await using var db = f.Abrir();
        await db.ComercioUsuarios.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.RolComercio, role).SetProperty(x => x.IdEstablecimiento, (long?)f.Sede));
        if (role == "ADMIN_SEDE_COMERCIO") return; // Existing membership, not an invitation role.
        await db.AccesosNegocio.Where(x => x.IdUsuario == f.Usuario).ExecuteUpdateAsync(s => s.SetProperty(x => x.IdEstablecimiento, (long?)f.Sede));
        await db.ComercioUsuariosSolicitados.Where(x => x.IdUsuario == f.Usuario && x.IdComercioAliado == f.Aliado).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.RolSolicitado, role).SetProperty(x => x.IdEstablecimiento, (long?)f.Sede));
    }

    private static ComercioPasarelaQrRecoveryWorker Worker(PasarelaSqlFixture f, XpayDbContext db, WorkerBank bank)
    {
        var accounts = new FakePassportCustomerAccountClient(new PassportAccountResponse
            { Id = PasarelaSqlFixture.Account, CustomerId = PasarelaSqlFixture.Customer, Status = "ACTIVE" });
        var recovery = new ComercioPasarelaQrRecoveryService(db, bank, f.QrFake, f.KeyHttpFake, accounts,
            NullLogger<ComercioPasarelaQrRecoveryService>.Instance);
        return new(db, f.Config, f.Core(db), recovery, f.Control, NullLogger<ComercioPasarelaQrRecoveryWorker>.Instance);
    }

    private sealed class WorkerBank(PasarelaCobro c) : IPasarelaQrRecoveryClient
    {
        private readonly string id = Guid.NewGuid().ToString("D");
        internal int ListCalls, RetrieveCalls;
        public Task<PasarelaListQrResponse> ListarAsync(string customer, string key, bool fixedQr, int page, string? snapshot, CancellationToken ct)
        {
            Interlocked.Increment(ref ListCalls); Assert.Equal(c.PassportCustomerId, customer); Assert.Equal(c.PassportKeyId, key);
            Assert.False(fixedQr);
            return Task.FromResult(new PasarelaListQrResponse { QrCodes = [Qr()],
                PaginationInfo = new() { CurrentPage = 1, TotalPages = 1, TotalElements = 1 } });
        }
        public Task<PassportQrCodeResponse> ObtenerAsync(string value, CancellationToken ct)
        { Assert.Equal(id, value); Interlocked.Increment(ref RetrieveCalls); return Task.FromResult(Qr()); }
        private PassportQrCodeResponse Qr() => new()
        {
            Id = id, Type = "DYNAMIC", Status = "ACTIVE", KeyId = c.PassportKeyId, CustomerId = c.PassportCustomerId,
            QrCodeReference = LibranzaRecaudoReferencia.PrefijoPassportQr + c.ReferenciaQr,
            QrCodeData = "000201-synthetic-" + c.ReferenciaQr,
            Amount = new() { Value = c.Monto.ToString("F2", CultureInfo.InvariantCulture), Currency = "COP" }
        };
    }
}
