using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// A declaration is explicit and product-specific. It cannot be used to convert
// an existing customer payment into an administrator Wallet or refill a budget.
public sealed class TesoreriaAporteService(XpayDbContext db, IConfiguration config,
    TesoreriaAutorizacionService auth, TesoreriaCuentaService cuentas,
    IPassportPaymentClient passport, ControlOperacionesFinancieras control, TimeProvider clock)
{
    public const string Clave = "XPAY_TESORERIA_APORTES_HABILITADOS";
    private bool Habilitado => config[Clave] == "true" && config[TesoreriaControllerClave] == "true" && control.EstaHabilitado();
    private const string TesoreriaControllerClave = "XPAY_TESORERIA_PREPARACION_HABILITADA";
    private DateTime Now => clock.GetUtcNow().UtcDateTime;
    private readonly PassportInboundOwnershipService owner = new(db);

    public async Task<TesoreriaAporteBandejaResponse> CasosAsync(long actor, int pagina, int tamanio, CancellationToken ct)
    {
        _ = await auth.ExigirAsync(actor, ct); _ = await cuentas.ExigirAsync(ct);
        if (pagina is < 1 or > 100000 || tamanio is < 1 or > 50) throw new ArgumentException("Página inválida.");
        var q = db.WalletRecargasBrebInbox.AsNoTracking().Where(x => x.Estado != "APLICADA" && x.Motivo != "OTRO_PRODUCTO"
            && !db.TesoreriaAportes.Any(a => a.IdInbox == x.IdInbox)
            && !db.PassportInboundAsignaciones.Any(a => a.PassportPaymentId == x.PassportPaymentId)
            && !db.WalletRecargasBreb.Any(a => a.PassportPaymentId == x.PassportPaymentId)
            && !db.PasarelaPagos.Any(a => a.PassportPaymentId == x.PassportPaymentId)
            && !db.LibranzaLotesRecaudo.Any(a => a.PassportPaymentId == x.PassportPaymentId && a.IdTransaccionLedgerAplicacion != null));
        var rows = await q.OrderBy(x => x.FechaCreacion).ThenBy(x => x.IdInbox).Skip((pagina - 1) * tamanio).Take(tamanio).ToListAsync(ct);
        return new(rows.Select(RespuestaCaso).ToArray(), await q.CountAsync(ct), pagina, tamanio, Habilitado);
    }

    public async Task<TesoreriaAporteCasoResponse> CasoAsync(long actor, long idCaso, CancellationToken ct)
    {
        _ = await auth.ExigirAsync(actor, ct); _ = await cuentas.ExigirAsync(ct);
        var row = await db.WalletRecargasBrebInbox.AsNoTracking().SingleOrDefaultAsync(x => x.IdInbox == idCaso, ct)
            ?? throw new KeyNotFoundException();
        var respuesta = RespuestaCaso(row);
        var otro = await db.PassportInboundAsignaciones.AnyAsync(x => x.PassportPaymentId == row.PassportPaymentId, ct)
            || await db.WalletRecargasBreb.AnyAsync(x => x.PassportPaymentId == row.PassportPaymentId, ct)
            || await db.PasarelaPagos.AnyAsync(x => x.PassportPaymentId == row.PassportPaymentId, ct)
            || await db.LibranzaLotesRecaudo.AnyAsync(x => x.PassportPaymentId == row.PassportPaymentId && x.IdTransaccionLedgerAplicacion != null, ct);
        return respuesta with { PuedeRegistrar = respuesta.PuedeRegistrar && !otro };
    }

    public async Task<TesoreriaAporteResponse?> OperacionAsync(long actor, Guid id, CancellationToken ct)
    {
        _ = await auth.ExigirAsync(actor, ct); var cuenta = await cuentas.ExigirAsync(ct);
        var r = await db.TesoreriaAportes.AsNoTracking().SingleOrDefaultAsync(x => x.IdOperacion == id
            && x.IdCuentaOperativa == cuenta.IdCuentaOperativa && x.IdUsuarioActor == actor, ct);
        return r is null ? null : Respuesta(r, true);
    }

    public async Task<TesoreriaAporteResponse> RegistrarAsync(long actor, RegistrarTesoreriaAporteRequest request,
        PruebaPinTransaccional? pin, CancellationToken ct)
    {
        ValidarSolicitud(request); request.Pin = null;
        var versionActor = await auth.ExigirAsync(actor, ct); var source = await cuentas.ExigirAsync(ct);
        var hash = HashSolicitud(actor, source.IdCuentaOperativa, request);
        var previous = await db.TesoreriaAportes.AsNoTracking().SingleOrDefaultAsync(x => x.IdOperacion == request.IdOperacion, ct);
        if (previous is not null) return Replay(previous, actor, source.IdCuentaOperativa, hash);
        ExigirHabilitado();
        if (pin is null) throw new UnauthorizedAccessException("Se requiere un PIN transaccional vigente.");
        var inbox = await db.WalletRecargasBrebInbox.AsNoTracking().SingleOrDefaultAsync(x => x.IdInbox == request.IdCaso, ct)
            ?? throw new KeyNotFoundException();
        try { ExigirCaso(inbox, request); }
        catch (InvalidOperationException)
        {
            // An identical confirmation may have committed its receipt and
            // classified the inbox between the two initial reads. Recover only
            // that same operation, with the usual actor/account/hash checks.
            // An unrelated change or another product keeps the original guard.
            previous = await db.TesoreriaAportes.AsNoTracking()
                .SingleOrDefaultAsync(x => x.IdOperacion == request.IdOperacion, ct);
            if (previous is null) throw;
            return Replay(previous, actor, source.IdCuentaOperativa, hash);
        }
        var paymentId = PassportInboundOwnershipService.Canonical(inbox.PassportPaymentId);
        var expectedAccount = config[PassportOptions.EnvOperationalAccountId]!;
        if (!MismaCuenta(inbox.PassportAccountId, expectedAccount)) throw new InvalidOperationException("El ingreso no pertenece a esta cuenta operativa.");
        // Authenticated provider GET is outside the money/ownership locks. The
        // browser never submits a provider DTO or a bank account identifier.
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(8));
        var verified = await passport.RetrievePaymentAsync(paymentId, timeout.Token);
        ValidarPruebaBancaria(verified, paymentId, expectedAccount, request.ValorEsperado);
        if (db.Database.CurrentTransaction is not null || System.Transactions.Transaction.Current is not null)
            throw new InvalidOperationException("El registro necesita una transacción propia.");
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        await owner.LockAsync(paymentId, ct);
        AppLockHelper.ValidarResultado(await AppLockHelper.AdquirirAsync(db,
            TesoreriaRegistroStore.ClaveCuenta(source.IdCuentaOperativa), ct), "Tesorería");
        previous = await db.TesoreriaAportes.AsNoTracking().SingleOrDefaultAsync(x => x.IdOperacion == request.IdOperacion, ct);
        if (previous is not null) { var replay = Replay(previous, actor, source.IdCuentaOperativa, hash); await tx.CommitAsync(ct); return replay; }
        if (await auth.ExigirAsync(actor, ct) != versionActor) throw new UnauthorizedAccessException();
        var freshSource = await cuentas.ExigirAsync(ct);
        if (freshSource.IdCuentaOperativa != source.IdCuentaOperativa || freshSource.AccountIdFingerprint != source.AccountIdFingerprint
            || freshSource.Ambiente != source.Ambiente || expectedAccount != config[PassportOptions.EnvOperationalAccountId])
            throw new InvalidOperationException("La cuenta operativa cambió durante la revisión.");
        await pin.RevalidarAsync(db, actor, ct);
        inbox = await db.WalletRecargasBrebInbox.FromSqlInterpolated($"SELECT * FROM dbo.wallet_recargas_breb_inbox WITH(UPDLOCK,HOLDLOCK) WHERE id_inbox={request.IdCaso}")
            .SingleAsync(ct);
        ExigirCaso(inbox, request);
        if (!MismaCuenta(inbox.PassportAccountId, expectedAccount)) throw new InvalidOperationException("La cuenta del ingreso cambió.");
        if (await db.TesoreriaAportes.AnyAsync(x => x.IdInbox == inbox.IdInbox || x.PassportPaymentId == paymentId, ct)
            || await db.PassportInboundAsignaciones.AnyAsync(x => x.PassportPaymentId == paymentId, ct))
            throw new IdempotencyConflictException("Este ingreso ya tiene una clasificación. Consulta el recibo original.");
        // A non-QR transfer is eligible. A reference already assigned to any
        // product is never reclassified as company money, even by an admin.
        if (!await owner.TryClaimAsync(paymentId, PassportInboundOwnershipService.TesoreriaAporte, inbox.IdInbox, ct))
            throw new IdempotencyConflictException("El pago pertenece a otro producto.");
        var bank = await db.LedgerCuentas.SingleAsync(x => x.IdCuenta == source.IdCuentaLedger && x.Codigo == "110103"
            && x.Estado == "ACTIVA" && x.Naturaleza == "D" && x.PermiteMovimiento, ct);
        var loan = await db.LedgerCuentas.SingleAsync(x => x.IdUnidadNegocio == bank.IdUnidadNegocio && x.Codigo == "230105"
            && x.TipoCuenta == "PASIVO" && x.Estado == "ACTIVA" && x.Naturaleza == "C" && x.PermiteMovimiento, ct);
        var now = Now;
        var ledger = new LedgerTransaccion { IdUnidadNegocio = bank.IdUnidadNegocio, TipoTransaccion = "TESORERIA_APORTE",
            ReferenciaTipo = "TESORERIA_APORTE", ReferenciaId = inbox.IdInbox, Descripcion = "Ingreso declarado: préstamo de socios",
            ValorTotal = request.ValorEsperado, Estado = "REGISTRADA", CreadoPor = actor, FechaTransaccion = now };
        db.LedgerTransacciones.Add(ledger); await db.SaveChangesAsync(ct);
        db.LedgerMovimientos.AddRange(new LedgerMovimiento { IdTransaccionLedger = ledger.IdTransaccionLedger, IdCuenta = bank.IdCuenta,
                Naturaleza = "D", Valor = request.ValorEsperado, Concepto = "Abono bancario verificado", ReferenciaTipo = "TESORERIA_APORTE", ReferenciaId = inbox.IdInbox, FechaMovimiento = now },
            new LedgerMovimiento { IdTransaccionLedger = ledger.IdTransaccionLedger, IdCuenta = loan.IdCuenta,
                Naturaleza = "C", Valor = request.ValorEsperado, Concepto = "Préstamo de socios declarado por administrador", ReferenciaTipo = "TESORERIA_APORTE", ReferenciaId = inbox.IdInbox, FechaMovimiento = now });
        var aporte = new TesoreriaAporte { IdOperacion = request.IdOperacion, IdInbox = inbox.IdInbox, IdCuentaOperativa = source.IdCuentaOperativa,
            IdUsuarioActor = actor, RequestHash = hash, PassportPaymentId = paymentId, AccountIdFingerprint = source.AccountIdFingerprint,
            Ambiente = source.Ambiente, Origen = "PRESTAMO_SOCIOS", Valor = request.ValorEsperado, Moneda = "COP",
            ReferenciaSoporte = request.ReferenciaSoporte.Trim(), IdTransaccionLedger = ledger.IdTransaccionLedger, FechaAplicacion = now, Estado = "APLICADO" };
        db.TesoreriaAportes.Add(aporte);
        // Preserve incoming evidence; this is deliberately not a Wallet receipt.
        inbox.Estado = "REQUIERE_REVISION"; inbox.Motivo = "OTRO_PRODUCTO"; inbox.FechaActualizacion = now;
        inbox.Fuente = WalletRecargaBrebInboxService.Consulta; inbox.FechaUltimaConsulta = now;
        if (PassportSettlementTimestamp.TryParse(verified.SettledAt, out var settled)) inbox.FechaLiquidacionPassport ??= settled;
        db.Auditorias.Add(new() { IdUsuario = actor, Modulo = "TESORERIA", Accion = "REGISTRAR_APORTE_EMPRESA", Entidad = "tesoreria_aportes",
            IdEntidad = request.IdOperacion.ToString("D"), FechaEvento = now, Resultado = "EXITOSO",
            Observacion = "Préstamo de socios declarado; prueba bancaria autenticada; sin abono Wallet ni asignación de presupuesto." });
        ExigirHabilitado(); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        return Respuesta(aporte, false);
    }

    private void ExigirHabilitado() { control.ExigirInterruptor(); if (!Habilitado) throw new InvalidOperationException("El registro de aportes de empresa aún no está habilitado."); }
    private TesoreriaAporteCasoResponse RespuestaCaso(WalletRecargaBrebInbox row) => new(row.IdInbox,
        WalletRecargaBrebInboxService.CalcularHuellaRevision(row), row.Valor, row.Moneda, Enmascarar(row.PassportPaymentId),
        DateTime.SpecifyKind(row.FechaCreacion, DateTimeKind.Utc), row.Estado,
        "Verifica el origen y el soporte. Registrar un aporte no abona una Wallet ni asigna presupuesto.", Habilitado && CasoElegible(row)
            && MismaCuenta(row.PassportAccountId, config[PassportOptions.EnvOperationalAccountId]));
    internal static bool CasoElegible(WalletRecargaBrebInbox row) => WalletRecargaBrebInboxService.PuedeAsignarManualmente(row)
        && row.IdWallet is null && row.IdRecarga is null && row.IdUsuarioAsignado is null && string.IsNullOrWhiteSpace(row.ReferenciaQr);
    private static void ExigirCaso(WalletRecargaBrebInbox row, RegistrarTesoreriaAporteRequest r)
    {
        if (!CasoElegible(row) || row.Valor != r.ValorEsperado || !string.Equals(WalletRecargaBrebInboxService.CalcularHuellaRevision(row), r.HuellaRevision, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("El ingreso cambió o ya tiene destinatario. Actualiza y revisa su clasificación.");
    }
    internal static void ValidarSolicitud(RegistrarTesoreriaAporteRequest r)
    {
        ArgumentNullException.ThrowIfNull(r);
        TesoreriaGastoCalculadora.ExigirImporte(r.ValorEsperado, "El aporte");
        if (r.IdOperacion == Guid.Empty || r.IdCaso <= 0 || r.ValorEsperado <= 0 || r.Origen != "PRESTAMO_SOCIOS"
            || !r.ConfirmoFondosEmpresa || r.HuellaRevision is null || r.HuellaRevision.Length != 64 || !r.HuellaRevision.All(char.IsAsciiHexDigit)
            || r.ReferenciaSoporte is null || r.ReferenciaSoporte.Trim().Length is < 10 or > 200 || r.ReferenciaSoporte.Any(char.IsControl))
            throw new ArgumentException("Selecciona el ingreso, declara su origen empresarial y conserva un soporte de la revisión.");
    }
    internal static void ValidarPruebaBancaria(PassportPaymentResponse p, string paymentId, string accountId, decimal valor)
    {
        if (!Guid.TryParse(p.Id, out var id) || id == Guid.Empty || id != Guid.Parse(paymentId)
            || !Guid.TryParse(p.AccountId, out var cuenta) || cuenta != Guid.Parse(accountId)
            || p.Status != "SETTLED" || p.Direction != "INBOUND" || p.Amount?.Currency != "COP"
            || p.Amount.Value != valor || valor <= 0
            // Passport's exact LLAVE marker denotes a key transfer, not a QR
            // reference. Do not normalize other values into an absent reference.
            || (!string.IsNullOrWhiteSpace(p.QrCodeReference) && !string.Equals(p.QrCodeReference, "LLAVE", StringComparison.Ordinal))
            || p.Error?.ErrorCode is not null || p.Error?.ErrorDescription is not null)
            throw new InvalidOperationException("El banco no confirmó un ingreso liquidado y coherente para esta cuenta.");
    }
    internal static byte[] HashSolicitud(long actor, long cuenta, RegistrarTesoreriaAporteRequest r) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Actor = actor, Cuenta = cuenta, r.IdOperacion, r.IdCaso,
            Huella = r.HuellaRevision.ToLowerInvariant(), Valor = r.ValorEsperado.ToString("0.00", CultureInfo.InvariantCulture),
            r.Origen, ReferenciaSoporte = r.ReferenciaSoporte.Trim(), r.ConfirmoFondosEmpresa }));
    private static TesoreriaAporteResponse Replay(TesoreriaAporte old, long actor, long cuenta, byte[] hash)
    {
        if (old.IdUsuarioActor != actor || old.IdCuentaOperativa != cuenta || !CryptographicOperations.FixedTimeEquals(old.RequestHash, hash))
            throw new IdempotencyConflictException("El identificador ya corresponde a otro registro.");
        return Respuesta(old, true);
    }
    private static TesoreriaAporteResponse Respuesta(TesoreriaAporte r, bool replay) => new(r.IdAporte, r.IdOperacion, r.IdInbox, r.Valor,
        r.Moneda, r.Origen, r.ReferenciaSoporte, DateTime.SpecifyKind(r.FechaAplicacion, DateTimeKind.Utc), r.Estado, replay);
    private static string Enmascarar(string value) => "***" + value[^Math.Min(4, value.Length)..];
    private static bool MismaCuenta(string? actual, string? esperada) => Guid.TryParse(actual, out var a) && a != Guid.Empty
        && Guid.TryParse(esperada, out var e) && a == e;
}
