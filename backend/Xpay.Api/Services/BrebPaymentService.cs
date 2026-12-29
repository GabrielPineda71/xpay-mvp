using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text.Json;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

// XPAY-373 — orquesta el flujo REAL de Payment Bre-B: reserva Wallet
// (primer uso real de SaldoRetenido), envío a Passport, y aplicación
// idempotente del estado resultante. Deliberadamente SEPARADO de
// BrebService (que sigue gestionando el flujo SIMULADO — Fase 64/
// XPAY-371 — sin cambios funcionales): un usuario/retiro que pasa por este
// servicio usa dinero real de la cuenta operativa QA; uno que pasa por
// BrebService.SimularRetiroAsync no llama a Passport nunca. Mismo criterio
// de separación explícita ya aplicado entre ResolverMiLlaveAsync (real) y
// SimularValidacionAsync (QA) en XPAY-371.
//
// BrebContinuidadSqlTests ejercita este servicio con SQL real desechable
// y Passport ficticio: commits concurrentes, respuestas perdidas e
// idempotencia durable de una intención del usuario.
public class BrebPaymentService : IBrebPaymentStatusReconciler
{
    private readonly XpayDbContext             _db;
    private readonly IPassportPaymentClient    _paymentClient;
    private readonly IConfiguration            _config;
    private readonly ILogger<BrebPaymentService> _logger;
    private readonly ControlOperacionesFinancieras _control;

    // Piloto PROD — estados que devolvieron (o nunca tomaron) la reserva: no
    // cuentan para el límite diario. Todo lo demás cuenta, incluido un envío
    // incierto (ENVIADO_PASSPORT sin confirmación).
    internal static readonly string[] EstadosSinSalidaDeDinero = ["RECHAZADO", "ERROR", "CANCELADO"];

    public BrebPaymentService(
        XpayDbContext db, IPassportPaymentClient paymentClient, IConfiguration config,
        ILogger<BrebPaymentService> logger, ControlOperacionesFinancieras control)
    {
        _db            = db;
        _paymentClient = paymentClient;
        _config        = config;
        _logger        = logger;
        _control       = control;
    }

    internal static (string Obligacion,string Pendiente) CodigosLedger(string kind) => kind switch { "USUARIO" => ("210101","210204"), "COMERCIO" => ("210202","210203"), _ => throw new InvalidOperationException("Tipo de origen inválido.") };

    internal static (string Obligacion,string Pendiente) CodigosLedger(PassportBrebRetiro r) => CodigosLedger(r.IdDestinoOperacion.HasValue ? r.TipoSujeto : "USUARIO");

    internal static string ClaveLockRetiroUsuario(long idUsuario) => $"XPAY:BREB_RETIRO_USUARIO:{idUsuario}";

    // ═══════════════════════════════════════════════════════════════════
    // FASE 4/6 — Solicitar retiro real: valida llave RESUELTA REALMENTE
    // (nunca una validada sólo por simular-validacion-llave — XPAY-371
    // ResolucionVerificadaPassport), reserva Wallet atómicamente, persiste
    // el retiro con el snapshot inmutable de la resolución. NO llama
    // Passport todavía (eso es EnviarPaymentAsync) — permite que un fallo
    // de validación (llave no resuelta, resolución vencida, saldo
    // insuficiente) ocurra ANTES de reservar nada.
    // ═══════════════════════════════════════════════════════════════════
    public async Task<IdempotentOperationResult<PassportBrebRetiro>> SolicitarRetiroRealAsync(
        long idPersona, long idUsuario, decimal monto, Guid idempotencyKey, CancellationToken cancellationToken = default)
    {
        // XPAY-377 FASE 3 — punto de traza MÁS TEMPRANO posible dentro de
        // este método, ANTES de cualquier validación/DB. Gap diagnosticado
        // en XPAY-376: el intento real de Gabriel no dejó ningún rastro
        // server-side porque Application Logging estaba deshabilitado en
        // QA — este log por sí solo no habría bastado sin habilitar
        // logging (ver Program.cs / az webapp log config), pero es la
        // pieza que faltaba del lado del código para que, una vez
        // habilitado el logging, quede constancia de que el request
        // REALMENTE llegó hasta este método. idUsuario (id interno, no
        // PII) y monto (dato de negocio, no secreto) — nunca KeyValue,
        // BCODE, tokens ni IDs Passport.
        _logger.LogInformation(
            "BREB_RETIRO_REAL_REQUEST_RECEIVED: idUsuario={IdUsuario} monto={Monto}", idUsuario, monto);

        if (monto <= 0)
            throw new InvalidOperationException("El valor del retiro debe ser mayor a cero.");
        if (decimal.Round(monto, 2) != monto)
            throw new ArgumentException("El valor del retiro admite hasta dos decimales.");
        if (idempotencyKey == Guid.Empty)
            throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");

        var requestHash = IdempotencyHashHelper.ComputeRetiroBrebHash(idUsuario, monto);
        var anterior = await _db.WalletIdempotencias.AsNoTracking().FirstOrDefaultAsync(
            i => i.IdUsuario == idUsuario && i.Endpoint == IdempotencyEndpoints.BrebRetiroReal
                && i.IdempotencyKey == idempotencyKey, cancellationToken);
        if (anterior is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(anterior.RequestHash, requestHash))
                throw new IdempotencyConflictException("La clave de idempotencia ya fue utilizada para una operación diferente.");
            if (anterior.Estado != "COMPLETADA" || anterior.IdRecurso is null)
                throw new IdempotencyUnavailableException("El retiro está en curso. Consulta su estado antes de intentar otra operación.");
            return new(await ObtenerIntentoPropioAsync(idPersona, idUsuario, idempotencyKey, cancellationToken)
                ?? throw new IdempotencyUnavailableException("No pudimos recuperar el retiro. Conserva la misma solicitud."), true);
        }

        // Una nueva reserva exige el interruptor abierto. El replay anterior
        // solo recupera un recurso propio; no produce efectos financieros.
        _control.ExigirInterruptor();

        var wallet = await _db.Wallets.FirstOrDefaultAsync(
            w => w.IdPersona == idPersona && w.TipoWallet == "PERSONA" && w.Estado == "ACTIVA",
            cancellationToken)
            ?? throw new InvalidOperationException("No se encontró wallet activa para este usuario.");

        var llave = await _db.PassportBrebLlaves.FirstOrDefaultAsync(
            l => l.IdWallet == wallet.IdWallet && l.EsActiva && l.Estado == "VALIDADA", cancellationToken)
            ?? throw new InvalidOperationException("Debes tener una llave Bre-B validada para solicitar un retiro real.");

        // FASE 4 (XPAY-373) — sólo una llave VALIDADA por una resolución
        // Passport REAL puede usarse para mover dinero real. Una llave
        // marcada VALIDADA únicamente por el botón admin QA
        // (SimularValidacionAsync) nunca puebla estos campos — ver
        // BrebKeyResolutionResponseMapper.WasResolvedByPassport.
        if (!BrebKeyResolutionResponseMapper.WasResolvedByPassport(llave))
            throw new InvalidOperationException(
                "La llave debe estar resuelta realmente vía Passport (POST /api/breb/mi-llave/resolver) antes de solicitar un retiro real.");

        var nowUtc = DateTime.UtcNow;
        if (string.IsNullOrWhiteSpace(llave.PassportResolutionId)
            || llave.PassportResolutionExpiresAtUtc is null
            || llave.PassportResolutionExpiresAtUtc <= nowUtc)
            throw new BrebPaymentRequestBuilder.ResolutionExpiradaException(
                "La resolución Passport de tu llave está vencida o ausente. Vuelve a resolverla (POST /api/breb/mi-llave/resolver) antes de solicitar el retiro.");

        await using var dbTx = await _db.Database.BeginTransactionAsync(cancellationToken);
        var rolledBack = false;
        try
        {
            // La intención y su única reserva se confirman juntas. Un replay
            // nunca vuelve a resolver la llave ni envía otro payment.
            var idem = IdempotencyStore.NuevaReserva(idUsuario, IdempotencyEndpoints.BrebRetiroReal, idempotencyKey, requestHash);
            // La referencia mínima a un retiro no caduca a los siete días:
            // una intención antigua tampoco puede volver a reservar dinero.
            idem.FechaExpiracion = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc).AddMilliseconds(999);
            _db.WalletIdempotencias.Add(idem);
            try { await _db.SaveChangesAsync(cancellationToken); }
            catch (Exception ex) when (SqlExceptionHelper.IsUniqueViolation(ex))
            {
                await dbTx.RollbackAsync(cancellationToken);
                rolledBack = true;
                _db.ChangeTracker.Clear();
                _ = await IdempotencyStore.ResolverReplayAsync<RetiroReservado>(
                    _db, idUsuario, IdempotencyEndpoints.BrebRetiroReal, idempotencyKey, requestHash);
                return new(await ObtenerIntentoPropioAsync(idPersona, idUsuario, idempotencyKey, cancellationToken)
                    ?? throw new IdempotencyUnavailableException("No pudimos recuperar el retiro. Conserva la misma solicitud."), true);
            }

            // Piloto PROD — serializa los retiros reales del MISMO usuario
            // (aunque tuviera varias wallets) para que el acumulado diario se
            // lea y se supere bajo exclusión mutua. Siempre antes del UPDLOCK
            // de saldo; ningún otro camino toma esta clave, así que no hay ciclo.
            var lockUsuario = await AppLockHelper.AdquirirAsync(_db, ClaveLockRetiroUsuario(idUsuario), cancellationToken);
            if (lockUsuario < 0)
                throw new InvalidOperationException("Hay otro retiro en curso. Intenta de nuevo en unos segundos.");

            // El proveedor permite un solo pago por resolution_id. Incluso
            // con otro GUID, reutilizarla no es una segunda intención válida.
            // Bloquear/refrescar la llave mantiene estable el snapshot hasta
            // confirmar esta reserva y evita usar una resolución reemplazada.
            llave = await _db.PassportBrebLlaves
                .FromSqlInterpolated($"SELECT * FROM passport_breb_llaves WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {wallet.IdWallet} AND es_activa = 1 AND estado = 'VALIDADA'")
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new InvalidOperationException("Debes registrar y verificar tu llave Bre-B antes de retirar.");
            await _db.Entry(llave).ReloadAsync(cancellationToken);
            nowUtc = DateTime.UtcNow;
            if (!llave.EsActiva || llave.Estado != "VALIDADA" || !BrebKeyResolutionResponseMapper.WasResolvedByPassport(llave)
                || string.IsNullOrWhiteSpace(llave.PassportResolutionId)
                || llave.PassportResolutionExpiresAtUtc is null || llave.PassportResolutionExpiresAtUtc <= nowUtc)
                throw new BrebPaymentRequestBuilder.ResolutionExpiradaException("Verifica nuevamente tu llave Bre-B antes de retirar.");
            if (await _db.PassportBrebRetiros.AsNoTracking().AnyAsync(r => r.IdUsuario == idUsuario
                && r.PassportResolutionId == llave.PassportResolutionId, cancellationToken))
                throw new InvalidOperationException("Esta verificación de llave ya se utilizó. Verifica tu llave nuevamente para realizar otro retiro.");

            // Mismo patrón de lock pesimista ya probado en
            // WalletOperacionService.TransferirWalletAsync/
            // RecargarWalletManualAsync — necesario para que dos
            // solicitudes concurrentes sobre la misma wallet no lean el
            // mismo SaldoDisponible antes de que cualquiera confirme.
            var saldo = await _db.WalletSaldos
                .FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {wallet.IdWallet}")
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new InvalidOperationException("La wallet no tiene registro de saldo.");
            await _db.Entry(saldo).ReloadAsync(cancellationToken);

            // Piloto PROD — tope por operación (1.000 UVB) y límite diario
            // interno XPAY, evaluados bajo los dos locks.
            var inicioDiaUtc = ControlOperacionesFinancieras.InicioDiaColombiaUtc(nowUtc);
            var finDiaUtc    = inicioDiaUtc.AddDays(1);
            var acumuladoDia = await _db.PassportBrebRetiros
                .Where(r => r.IdUsuario == idUsuario && r.TipoSujeto == "USUARIO"
                    && r.FechaSolicitud >= inicioDiaUtc && r.FechaSolicitud < finDiaUtc
                    && !EstadosSinSalidaDeDinero.Contains(r.Estado))
                .SumAsync(r => (decimal?)r.Valor, cancellationToken) ?? 0m;
            _control.ExigirRetiro(monto, acumuladoDia, nowUtc);

            var reserva = WalletReservationCalculator.TryReserve(saldo.SaldoDisponible, saldo.SaldoRetenido, monto);
            if (!reserva.Success)
                throw new InvalidOperationException(reserva.MotivoRechazo);

            var cta210101 = await RequireCuenta(wallet.IdUnidadNegocio, "210101", "Obligación Wallet Usuarios", cancellationToken);
            var cta210204 = await RequireCuenta(wallet.IdUnidadNegocio, "210204", "Retiros Bre-B Pendientes", cancellationToken);

            var saldoDisponibleAntes = saldo.SaldoDisponible;

            var ledgerTx = new LedgerTransaccion
            {
                IdUnidadNegocio  = wallet.IdUnidadNegocio,
                TipoTransaccion  = "BREB_RETIRO_REAL_RESERVA",
                ReferenciaTipo   = "passport_breb_retiros",
                Descripcion      = "Reserva de saldo para retiro Bre-B real (payment pendiente de enviar).",
                ValorTotal       = monto,
                Estado           = "REGISTRADA",
                CreadoPor        = idUsuario,
                FechaTransaccion = nowUtc,
            };
            _db.LedgerTransacciones.Add(ledgerTx);
            await _db.SaveChangesAsync(cancellationToken);

            _db.LedgerMovimientos.AddRange(
                new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210101.IdCuenta, Naturaleza = "D", Valor = monto, Concepto = "BREB_RETIRO_REAL_RESERVA", ReferenciaTipo = "wallets", ReferenciaId = wallet.IdWallet, Descripcion = $"DR 210101 — reserva retiro Bre-B real wallet #{wallet.IdWallet}", FechaMovimiento = nowUtc },
                new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210204.IdCuenta, Naturaleza = "C", Valor = monto, Concepto = "BREB_RETIRO_REAL_RESERVA", ReferenciaTipo = "wallets", ReferenciaId = wallet.IdWallet, Descripcion = $"CR 210204 — retiro Bre-B real pendiente de pago wallet #{wallet.IdWallet}", FechaMovimiento = nowUtc }
            );
            _db.WalletMovimientos.Add(new WalletMovimiento
            {
                IdWallet = wallet.IdWallet, IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                TipoMovimiento = "RETIRO_BREB_REAL_RESERVA", Naturaleza = "D", Valor = monto,
                SaldoAntes = saldoDisponibleAntes, SaldoDespues = reserva.SaldoDisponibleResultante,
                Descripcion = "Reserva de saldo disponible para retiro Bre-B real (pendiente de payment).",
                Estado = "APLICADO", CreadoPor = idUsuario, FechaMovimiento = nowUtc,
            });

            saldo.SaldoDisponible    = reserva.SaldoDisponibleResultante;
            saldo.SaldoRetenido      = reserva.SaldoRetenidoResultante;
            saldo.FechaActualizacion = nowUtc;

            var referencia  = Guid.NewGuid().ToString("N")[..20].ToUpperInvariant();
            var idempotency = $"REAL-{nowUtc:yyyyMMddHHmmss}-{Guid.NewGuid():N}"[..50];

            var retiro = new PassportBrebRetiro
            {
                TipoSujeto                     = "USUARIO",
                IdUsuario                       = idUsuario,
                IdWallet                        = wallet.IdWallet,
                IdBrebLlave                     = llave.IdBrebLlave,
                Valor                           = monto,
                Moneda                          = "COP",
                Estado                          = "PENDIENTE_ENVIO_PASSPORT",
                // Snapshot INMUTABLE — ver comentario de clase en
                // PassportBrebRetiro.cs — independiente de la caché de la
                // llave, que podría refrescarse después.
                PassportResolutionId            = llave.PassportResolutionId,
                PassportResolutionExpiresAtUtc  = llave.PassportResolutionExpiresAtUtc,
                ReferenciaInterna               = referencia,
                IdempotencyKey                  = idempotency,
                FechaSolicitud                  = nowUtc,
                IdTransaccionLedger             = ledgerTx.IdTransaccionLedger,
                CreatedByUsuario                = idUsuario,
            };
            _db.PassportBrebRetiros.Add(retiro);
            await _db.SaveChangesAsync(cancellationToken);

            ledgerTx.ReferenciaId = retiro.IdBrebRetiro;
            IdempotencyStore.MarcarCompletada(idem, 200, retiro.IdBrebRetiro, ledgerTx.IdTransaccionLedger,
                JsonSerializer.Serialize(new RetiroReservado(retiro.IdBrebRetiro)));
            await _db.SaveChangesAsync(cancellationToken);
            await AssertBalanced(ledgerTx.IdTransaccionLedger, cancellationToken);
            await dbTx.CommitAsync(cancellationToken);

            _logger.LogInformation(
                "BREB_RETIRO_REAL_RESERVA_OK: wallet={Wallet} retiro={Retiro} ledger={Ledger}",
                wallet.IdWallet, retiro.IdBrebRetiro, ledgerTx.IdTransaccionLedger);

            return new(retiro, false);
        }
        catch { if (!rolledBack) await dbTx.RollbackAsync(cancellationToken); throw; }
    }

    private sealed record RetiroReservado(long IdBrebRetiro);

    private async Task<PassportBrebRetiro> ObtenerRetiroPropioAsync(
        long idPersona, long idUsuario, long idRetiro, CancellationToken ct) =>
        await _db.PassportBrebRetiros.AsNoTracking().FirstOrDefaultAsync(r => r.IdBrebRetiro == idRetiro
            && r.IdUsuario == idUsuario && r.TipoSujeto == "USUARIO"
            && _db.Wallets.Any(w => w.IdWallet == r.IdWallet && w.IdPersona == idPersona && w.TipoWallet == "PERSONA"), ct)
        ?? throw new KeyNotFoundException("Retiro no encontrado.");

    // Recuperación local por intención, incluso si la respuesta original o
    // su payment_id se perdieron. No ejecuta Passport ni modifica saldos.
    public async Task<PassportBrebRetiro?> ObtenerIntentoPropioAsync(
        long idPersona, long idUsuario, Guid idempotencyKey, CancellationToken ct = default)
    {
        if (idempotencyKey == Guid.Empty) return null;
        var row = await _db.WalletIdempotencias.AsNoTracking()
            .Where(i => i.IdUsuario == idUsuario && i.Endpoint == IdempotencyEndpoints.BrebRetiroReal
                && i.IdempotencyKey == idempotencyKey).SingleOrDefaultAsync(ct);
        if (row is null || row.Estado != "COMPLETADA") return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize<RetiroReservado>(row.RespuestaDataJson ?? "null");
            if (snapshot is null || snapshot.IdBrebRetiro <= 0 || snapshot.IdBrebRetiro != row.IdRecurso
                || row.IdTransaccionLedger is null) throw new InvalidOperationException();
            var retiro = await ObtenerRetiroPropioAsync(idPersona, idUsuario, snapshot.IdBrebRetiro, ct);
            if (!CryptographicOperations.FixedTimeEquals(row.RequestHash, IdempotencyHashHelper.ComputeRetiroBrebHash(idUsuario, retiro.Valor))
                || !await _db.LedgerTransacciones.AsNoTracking().AnyAsync(t => t.IdTransaccionLedger == row.IdTransaccionLedger
                    && t.CreadoPor == idUsuario && t.TipoTransaccion == "BREB_RETIRO_REAL_RESERVA"
                    && t.ReferenciaTipo == "passport_breb_retiros" && t.ReferenciaId == retiro.IdBrebRetiro
                    && t.ValorTotal == retiro.Valor, ct)) throw new InvalidOperationException();
            return retiro;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        { throw new IdempotencyUnavailableException("No pudimos recuperar el retiro. Conserva la misma solicitud."); }
    }

    // ═══════════════════════════════════════════════════════════════════
    // FASE 5/6 — Envía el Payment a Passport para un retiro YA RESERVADO.
    // Separado de SolicitarRetiroRealAsync a propósito: permite que un
    // fallo de reserva (saldo insuficiente) nunca llegue siquiera a
    // intentar construir un request Passport.
    // ═══════════════════════════════════════════════════════════════════
    public async Task<PassportBrebRetiro> EnviarPaymentAsync(
        long idBrebRetiro, CancellationToken cancellationToken = default)
    {
        var retiro = await _db.PassportBrebRetiros.FindAsync([idBrebRetiro], cancellationToken)
            ?? throw new InvalidOperationException($"Retiro {idBrebRetiro} no encontrado.");
        if (retiro.Estado != "PENDIENTE_ENVIO_PASSPORT")
            throw new InvalidOperationException(
                $"Sólo se puede enviar a Passport un retiro PENDIENTE_ENVIO_PASSPORT. Estado actual: {retiro.Estado}.");

        var operationalAccountId = _config[PassportOptions.EnvOperationalAccountId];
        var nowUtc = DateTime.UtcNow;

        // FASE 3/6 — construcción y validación PURA (resolución vigente,
        // account_id configurado, monto válido) ANTES de cualquier llamada
        // HTTP. Cualquier fallo aquí es un fallo LOCAL — Passport nunca
        // pudo haber recibido nada — es seguro liberar la reserva
        // (FASE 5: "fallo antes de que Passport pueda haber aceptado el
        // payment").
        PassportCreatePaymentRequest request;
        try
        {
            request = BrebPaymentRequestBuilder.Build(retiro, operationalAccountId, nowUtc);
        }
        catch (Exception ex) when (ex is PassportConfigurationException or InvalidOperationException)
        {
            await LiberarPorFalloLocalAsync(retiro.IdBrebRetiro, ex.Message, cancellationToken);
            throw;
        }

        // FASE 5 — se marca ENVIADO_PASSPORT y se hace COMMIT ANTES de la
        // llamada HTTP (no dentro de la misma transacción que la
        // llamada): si el proceso falla/se reinicia entre el commit y la
        // respuesta HTTP, el retiro queda correctamente varado en
        // ENVIADO_PASSPORT (estado indeterminado) en vez de revertir a un
        // estado que permitiría un segundo intento y un posible doble
        // envío del mismo payment. resolution_id ya garantiza
        // documentalmente (XPAY-372/373) que un reintento con el MISMO
        // resolution_id nunca crea un segundo payment — pero esta marca
        // local es una segunda capa de defensa, no depende únicamente de
        // esa garantía de Passport.
        // P0 J.6 - transición CONDICIONAL (compare-and-set) PENDIENTE → ENVIADO:
        // si una liberación de huérfano (LiberarPendienteEnvioHuerfanoAsync) ya
        // movió el retiro a ERROR, no se sobrescribe y NO se llama a Passport.
        // ExecuteUpdate no crea una transacción automáticamente. La transición
        // comparte la barrera de dinero y se confirma antes de llamar a Passport;
        // un fallo de este COMMIT nunca puede alcanzar el POST del proveedor.
        int marcados;
        await using (var envioTx = await _db.Database.BeginTransactionAsync(cancellationToken))
        {
            marcados = await _db.PassportBrebRetiros
                .Where(r => r.IdBrebRetiro == retiro.IdBrebRetiro && r.Estado == "PENDIENTE_ENVIO_PASSPORT")
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Estado, "ENVIADO_PASSPORT")
                    .SetProperty(r => r.FechaEnvioPassport, nowUtc), cancellationToken);
            await envioTx.CommitAsync(cancellationToken);
        }
        await _db.Entry(retiro).ReloadAsync(cancellationToken);
        if (marcados != 1)
            throw new InvalidOperationException(
                $"El retiro {retiro.IdBrebRetiro} dejó de estar PENDIENTE_ENVIO_PASSPORT (estado: {retiro.Estado}); no se envía a Passport.");

        PassportPaymentResponse response;
        try
        {
            response = await _paymentClient.CreateBrebPaymentAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is Xpay.Api.Integrations.Passport.PassportException)
        {
            // FASE 5 — INCERTIDUMBRE: no sabemos si Passport creó el
            // payment (timeout, error 4xx/5xx, o fallo de protocolo).
            // Deliberadamente NO se libera la reserva ni se marca ERROR/
            // RECHAZADO aquí — el retiro permanece en ENVIADO_PASSPORT
            // (ya committeado arriba) hasta que una consulta explícita
            // (ConsultarEstadoAsync, FASE 10) o un futuro webhook (FASE 11)
            // aporte una respuesta DEFINITIVA de Passport. Ver razonamiento
            // completo en el comentario de clase.
            _logger.LogWarning(
                "BREB_RETIRO_REAL_ENVIO_INCIERTO: retiro={Retiro} tipo={Tipo} — permanece ENVIADO_PASSPORT hasta reconciliar.",
                retiro.IdBrebRetiro, ex.GetType().Name);
            return retiro;
        }

        // Éxito de transporte — aplicar el estado devuelto vía la MISMA
        // función idempotente que usará el polling/webhook futuro
        // (FASE 11).
        ValidarRespuesta(retiro, response);
        return await ApplyPassportPaymentStatusAsync(
            retiro.IdBrebRetiro, response.Id, response.Status, response.Error, cancellationToken);
    }

    // ═══════════════════════════════════════════════════════════════════
    // FASE 10 — consulta GET /v1/payments/{payment_id} y aplica el estado
    // resultante vía la misma función idempotente. NO ejecuta red real en
    // XPAY-373 (el propio IPassportPaymentClient real requiere
    // PASSPORT_ACCOUNT_ID/PASSPORT_BASE_URL configurados, ausentes en todo
    // ambiente hoy).
    // ═══════════════════════════════════════════════════════════════════
    public async Task<PassportBrebRetiro> ConsultarEstadoAsync(
        long idBrebRetiro, CancellationToken cancellationToken = default)
    {
        var retiro = await _db.PassportBrebRetiros.FindAsync([idBrebRetiro], cancellationToken)
            ?? throw new InvalidOperationException($"Retiro {idBrebRetiro} no encontrado.");
        if (string.IsNullOrWhiteSpace(retiro.PassportPaymentId))
            throw new InvalidOperationException("El retiro todavía no tiene un payment_id de Passport — no hay nada que consultar.");

        var response = await _paymentClient.RetrievePaymentAsync(retiro.PassportPaymentId, cancellationToken).ConfigureAwait(false);
        ValidarRespuesta(retiro, response);
        return await ApplyPassportPaymentStatusAsync(
            retiro.IdBrebRetiro, response.Id, response.Status, response.Error, cancellationToken);
    }

    // ═══════════════════════════════════════════════════════════════════
    // XPAY-377 FASE 5 — misma operación que ConsultarEstadoAsync, pero
    // accesible por el USUARIO dueño del retiro (no sólo admin). Cierra el
    // gap documentado en XPAY-375/376: hasta ahora sólo existía un refresh
    // admin-only, dejando al usuario sin forma de reconciliar un retiro
    // propio tras una respuesta incierta (timeout del navegador).
    //
    // idBrebRetiro llega del CALLER (controller, desde la ruta) — es un id
    // LOCAL, nunca un payment_id — el payment_id real sigue resolviéndose
    // 100% server-side desde la fila ya persistida, igual que
    // ConsultarEstadoAsync. El único campo nuevo aquí es la verificación de
    // propiedad: la wallet del retiro debe coincidir con la wallet del
    // idPersona autenticado.
    //
    // Mensaje de error IDÉNTICO para "no existe" y "existe pero es de otro
    // usuario" — evita que la respuesta funcione como oráculo de
    // enumeración de ids de retiro ajenos (mismo criterio de no-filtración
    // ya aplicado en otras partes de XPAY para recursos por id).
    // ═══════════════════════════════════════════════════════════════════
    public async Task<PassportBrebRetiro> ConsultarEstadoPropioAsync(
        long idPersona, long idBrebRetiro, CancellationToken cancellationToken = default)
    {
        var wallet = await _db.Wallets.FirstOrDefaultAsync(
            w => w.IdPersona == idPersona && w.TipoWallet == "PERSONA" && w.Estado == "ACTIVA", cancellationToken)
            ?? throw new InvalidOperationException("No se encontró wallet activa para este usuario.");

        var retiro = await _db.PassportBrebRetiros.FirstOrDefaultAsync(
            r => r.IdBrebRetiro == idBrebRetiro, cancellationToken);

        if (retiro is null || retiro.IdWallet != wallet.IdWallet)
            throw new InvalidOperationException("Retiro no encontrado.");

        if (string.IsNullOrWhiteSpace(retiro.PassportPaymentId))
            throw new InvalidOperationException("Este retiro todavía no tiene un payment_id de Passport — no hay nada que consultar todavía.");

        var response = await _paymentClient.RetrievePaymentAsync(retiro.PassportPaymentId, cancellationToken).ConfigureAwait(false);
        ValidarRespuesta(retiro, response);
        return await ApplyPassportPaymentStatusAsync(
            retiro.IdBrebRetiro, response.Id, response.Status, response.Error, cancellationToken);
    }

    // ═══════════════════════════════════════════════════════════════════
    // FASE 7/8/9/11 — ÚNICA función que aplica un estado Payment de
    // Passport a un retiro, reutilizable por EnviarPaymentAsync (síncrono),
    // ConsultarEstadoAsync (polling) y, en el futuro, un webhook handler —
    // sin duplicar lógica financiera (FASE 11). Idempotente por
    // construcción: relee el retiro y decide con
    // BrebPaymentStateMachine.Decide, que hace NO-OP si el retiro YA está
    // en un estado local terminal (LIQUIDADO/RECHAZADO) — procesar el
    // mismo SETTLED o REJECTED dos veces nunca vuelve a mover dinero.
    // ═══════════════════════════════════════════════════════════════════
    public async Task<PassportBrebRetiro> ApplyPassportPaymentStatusAsync(
        long idBrebRetiro, string? passportPaymentId, string? passportStatusRaw,
        PassportPaymentErrorResponse? error, CancellationToken cancellationToken = default)
    {
        await using var dbTx = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            // XPAY-381 FASE 2 — relectura fresca DENTRO de la transacción CON
            // WITH (UPDLOCK, ROWLOCK), no un FindAsync plano. Antes de
            // XPAY-381 esta línea era un SELECT sin lock: bajo READ COMMITTED
            // (default de SQL Server), dos llamadas casi simultáneas a esta
            // función para el MISMO retiro (p. ej. el nuevo reconciliador
            // automático y el botón manual "Consultar estado", o dos ticks
            // del reconciliador) podían AMBAS leer el mismo Estado="ENVIADO_
            // PASSPORT" antes de que cualquiera hiciera commit, decidir AMBAS
            // FinalizarLiquidado/LiberarRechazado, y sólo serializar más
            // abajo en el UPDLOCK de wallet_saldos — para entonces la SEGUNDA
            // llamada ya había decidido con datos obsoletos y ejecutaba
            // AplicarLiquidacionAsync/AplicarRechazoAsync una SEGUNDA vez
            // (doble movimiento de wallet, doble asiento ledger). El UPDLOCK
            // aquí, con el MISMO patrón ya usado para wallet_saldos, hace que
            // la segunda llamada BLOQUEE hasta que la primera confirme, y al
            // reanudar relea el Estado YA finalizado — Decide() entonces
            // devuelve NoOpYaFinalizado, exactamente como debe ser. Mismo
            // orden de adquisición de locks en todos los casos (retiro
            // primero, wallet_saldos después) — sin riesgo de deadlock por
            // orden inconsistente.
            var retiro = await _db.PassportBrebRetiros
                .FromSqlInterpolated($"SELECT * FROM passport_breb_retiros WITH (UPDLOCK, ROWLOCK) WHERE id_breb_retiro = {idBrebRetiro}")
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new InvalidOperationException($"Retiro {idBrebRetiro} no encontrado.");
            // SQL conserva el lock hasta COMMIT; EF puede haber cargado la
            // misma entidad antes de esperar la respuesta HTTP. Refrescarla
            // aquí evita decidir sobre el estado anterior a otro commit.
            await _db.Entry(retiro).ReloadAsync(cancellationToken);

            if (string.IsNullOrWhiteSpace(passportPaymentId)
                || !string.IsNullOrWhiteSpace(retiro.PassportPaymentId)
                    && !string.Equals(retiro.PassportPaymentId, passportPaymentId, StringComparison.Ordinal))
                throw new InvalidOperationException("El pago recibido no corresponde al retiro; requiere revisión.");
            if (retiro.Estado is not ("ENVIADO_PASSPORT" or "LIQUIDADO" or "RECHAZADO"))
                throw new InvalidOperationException("El estado del retiro no permite aplicar una respuesta del proveedor.");
            if (!string.IsNullOrWhiteSpace(passportPaymentId) && string.IsNullOrWhiteSpace(retiro.PassportPaymentId))
                retiro.PassportPaymentId = passportPaymentId;

            var clase  = BrebPaymentStateMachine.Classify(passportStatusRaw);
            var accion = BrebPaymentStateMachine.Decide(retiro.Estado, clase);
            var nowUtc = DateTime.UtcNow;

            switch (accion)
            {
                case BrebPaymentStateMachine.RetiroTransitionAction.NoOpYaFinalizado:
                    _logger.LogInformation(
                        "BREB_PAYMENT_STATUS_NOOP: retiro={Retiro} yaFinalizadoComo={Estado} statusRecibido={Status}",
                        retiro.IdBrebRetiro, retiro.Estado, passportStatusRaw ?? "(null)");
                    break;

                case BrebPaymentStateMachine.RetiroTransitionAction.MantenerRetenido:
                    // FASE 9 — nada que mover; sólo se actualizó
                    // PassportPaymentId arriba si era la primera vez que
                    // se conocía.
                    _logger.LogInformation(
                        "BREB_PAYMENT_STATUS_TRANSITORIO: retiro={Retiro} status={Status} clase={Clase}",
                        retiro.IdBrebRetiro, passportStatusRaw ?? "(null)", clase);
                    break;

                case BrebPaymentStateMachine.RetiroTransitionAction.FinalizarLiquidado:
                    await AplicarLiquidacionAsync(retiro, nowUtc, cancellationToken);
                    break;

                case BrebPaymentStateMachine.RetiroTransitionAction.LiberarRechazado:
                    var motivo = error is not null
                        ? $"Passport error_code={error.ErrorCode ?? "(none)"}"
                        : "Payment REJECTED por Passport.";
                    await AplicarRechazoAsync(retiro, motivo, nowUtc, cancellationToken);
                    break;
            }

            await _db.SaveChangesAsync(cancellationToken);
            await dbTx.CommitAsync(cancellationToken);
            return retiro;
        }
        catch { await dbTx.RollbackAsync(cancellationToken); throw; }
    }

    // P0 J.1 - SOLO LECTURA: envíos inciertos que requieren revisión humana.
    // Filtro completo en SQL con el MISMO predicado compartido que el aviso del
    // reconciliador (BrebPaymentReconciliationSelector.RequiereRevisionHumana).
    // AsNoTracking + proyección mínima. No escribe, no llama a Passport, no
    // toca Wallet/Ledger y no lee resolucion_incierta_* ni resolution_id/payment_id.
    public async Task<List<RetiroEnvioInciertoResponse>> ListarEnviosInciertosSinPaymentIdAsync(
        CancellationToken cancellationToken = default)
    {
        var ahoraUtc = DateTime.UtcNow;
        var corte    = BrebPaymentReconciliationSelector.CorteRevisionHumana(ahoraUtc);

        var filas = await _db.PassportBrebRetiros
            .AsNoTracking()
            .Where(BrebPaymentReconciliationSelector.RequiereRevisionHumana(corte))
            .OrderBy(r => r.FechaEnvioPassport ?? r.FechaSolicitud)
            .Select(r => new
            {
                r.IdBrebRetiro,
                r.Valor,
                r.Estado,
                r.FechaSolicitud,
                r.FechaEnvioPassport,
                r.PassportResolutionExpiresAtUtc,
            })
            .ToListAsync(cancellationToken);

        return filas.Select(r => new RetiroEnvioInciertoResponse
        {
            IdBrebRetiro        = r.IdBrebRetiro,
            Valor               = r.Valor,
            Estado              = r.Estado,
            FechaSolicitud      = r.FechaSolicitud,
            FechaEnvioPassport  = r.FechaEnvioPassport,
            ResolucionExpiraUtc = r.PassportResolutionExpiresAtUtc,
            AntiguedadMinutos   = (ahoraUtc - (r.FechaEnvioPassport ?? r.FechaSolicitud)).TotalMinutes,
        }).ToList();
    }

    // ── Helpers privados ──────────────────────────────────────────────────

    // FASE 7 — SETTLED: SaldoRetenido baja; SaldoDisponible NUNCA vuelve a
    // tocarse aquí (ya bajó en la reserva). DR 210204 / CR 110102 — mismas
    // cuentas y misma dirección que BrebService.LiquidarRetiroAsync (Fase
    // 64), aplicadas ahora automáticamente en vez de por click de admin.
    private async Task AplicarLiquidacionAsync(PassportBrebRetiro retiro, DateTime nowUtc, CancellationToken ct)
    {
        var wallet = await _db.Wallets.FirstOrDefaultAsync(w => w.IdWallet == retiro.IdWallet, ct)
            ?? throw new InvalidOperationException("Wallet no encontrada.");
        ExigirWalletOrigen(wallet,retiro);
        var saldo = await _db.WalletSaldos
            .FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {retiro.IdWallet}")
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Saldo de wallet no encontrado.");
        await _db.Entry(saldo).ReloadAsync(ct);
        ExigirReservaConsistente(saldo, retiro);

        var cta210204 = await RequireCuenta(wallet.IdUnidadNegocio, CodigosLedger(retiro).Pendiente, "Retiros Bre-B Pendientes", ct);
        var cta110102 = await RequireCuenta(wallet.IdUnidadNegocio, "110102", "Banco Coopcentral XPAY", ct);

        var settle = WalletReservationCalculator.Settle(saldo.SaldoRetenido, retiro.Valor);
        var saldoRetenidoAntes = saldo.SaldoRetenido;
        saldo.SaldoRetenido      = settle.SaldoRetenidoResultante;
        saldo.FechaActualizacion = nowUtc;

        var ledgerTx = new LedgerTransaccion
        {
            IdUnidadNegocio = wallet.IdUnidadNegocio, TipoTransaccion = "BREB_RETIRO_REAL_LIQUIDAR",
            ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro,
            Descripcion = $"Liquidación (SETTLED) retiro Bre-B real #{retiro.IdBrebRetiro}.",
            ValorTotal = retiro.Valor, Estado = "REGISTRADA", CreadoPor = retiro.CreatedByUsuario ?? 0, FechaTransaccion = nowUtc,
        };
        _db.LedgerTransacciones.Add(ledgerTx);
        await _db.SaveChangesAsync(ct);

        _db.LedgerMovimientos.AddRange(
            new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210204.IdCuenta, Naturaleza = "D", Valor = retiro.Valor, Concepto = "BREB_RETIRO_REAL_LIQUIDAR", ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro, Descripcion = $"DR {CodigosLedger(retiro).Pendiente} — liquidación (SETTLED) retiro Bre-B real", FechaMovimiento = nowUtc },
            new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta110102.IdCuenta, Naturaleza = "C", Valor = retiro.Valor, Concepto = "BREB_RETIRO_REAL_LIQUIDAR", ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro, Descripcion = "CR 110102 — salida real Banco Coopcentral XPAY", FechaMovimiento = nowUtc }
        );
        _db.WalletMovimientos.Add(new WalletMovimiento
        {
            IdWallet = retiro.IdWallet, IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
            TipoMovimiento = "RETIRO_BREB_REAL_LIQUIDADO", Naturaleza = "D", Valor = retiro.Valor,
            SaldoAntes = saldoRetenidoAntes, SaldoDespues = settle.SaldoRetenidoResultante,
            Descripcion = $"Liquidación (SETTLED) retiro Bre-B real #{retiro.IdBrebRetiro} — saldo RETENIDO.",
            ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro,
            Estado = "APLICADO", CreadoPor = retiro.CreatedByUsuario, FechaMovimiento = nowUtc,
        });

        retiro.Estado           = BrebPaymentStateMachine.RetiroEstadoLiquidado;
        retiro.FechaLiquidacion = nowUtc;
        retiro.IdTransaccionLedger = ledgerTx.IdTransaccionLedger;

        await AssertBalanced(ledgerTx.IdTransaccionLedger, ct);
        _logger.LogInformation("BREB_RETIRO_REAL_LIQUIDADO: retiro={Retiro} ledger={Ledger}", retiro.IdBrebRetiro, ledgerTx.IdTransaccionLedger);
    }

    // FASE 8 — REJECTED: libera reserva íntegra (SaldoRetenido↓,
    // SaldoDisponible↑). DR 210204 / CR 210101 — mismas cuentas que la
    // reversión CONFIRMADO→RECHAZADO de BrebService.RechazarRetiroAsync.
    private async Task AplicarRechazoAsync(PassportBrebRetiro retiro, string motivo, DateTime nowUtc, CancellationToken ct)
    {
        var wallet = await _db.Wallets.FirstOrDefaultAsync(w => w.IdWallet == retiro.IdWallet, ct)
            ?? throw new InvalidOperationException("Wallet no encontrada.");
        ExigirWalletOrigen(wallet,retiro);
        var saldo = await _db.WalletSaldos
            .FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {retiro.IdWallet}")
            .FirstOrDefaultAsync(ct)
            ?? throw new InvalidOperationException("Saldo de wallet no encontrado.");
        await _db.Entry(saldo).ReloadAsync(ct);
        ExigirReservaConsistente(saldo, retiro);

        var cta210204 = await RequireCuenta(wallet.IdUnidadNegocio, CodigosLedger(retiro).Pendiente, "Retiros Bre-B Pendientes", ct);
        var cta210101 = await RequireCuenta(wallet.IdUnidadNegocio, CodigosLedger(retiro).Obligacion, "Obligación Wallet Usuarios", ct);

        var release = WalletReservationCalculator.Release(saldo.SaldoDisponible, saldo.SaldoRetenido, retiro.Valor);
        var saldoDisponibleAntes = saldo.SaldoDisponible;
        saldo.SaldoDisponible    = release.SaldoDisponibleResultante;
        saldo.SaldoRetenido      = release.SaldoRetenidoResultante;
        saldo.FechaActualizacion = nowUtc;

        var ledgerTx = new LedgerTransaccion
        {
            IdUnidadNegocio = wallet.IdUnidadNegocio, TipoTransaccion = "BREB_RETIRO_REAL_RECHAZAR",
            ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro,
            Descripcion = $"Rechazo (REJECTED) retiro Bre-B real #{retiro.IdBrebRetiro}.",
            ValorTotal = retiro.Valor, Estado = "REGISTRADA", CreadoPor = retiro.CreatedByUsuario ?? 0, FechaTransaccion = nowUtc,
        };
        _db.LedgerTransacciones.Add(ledgerTx);
        await _db.SaveChangesAsync(ct);

        _db.LedgerMovimientos.AddRange(
            new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210204.IdCuenta, Naturaleza = "D", Valor = retiro.Valor, Concepto = "BREB_RETIRO_REAL_RECHAZAR", ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro, Descripcion = $"DR {CodigosLedger(retiro).Pendiente} — reverso retiro Bre-B real rechazado", FechaMovimiento = nowUtc },
            new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210101.IdCuenta, Naturaleza = "C", Valor = retiro.Valor, Concepto = "BREB_RETIRO_REAL_RECHAZAR", ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro, Descripcion = $"CR {CodigosLedger(retiro).Obligacion} — devolución obligación wallet", FechaMovimiento = nowUtc }
        );
        _db.WalletMovimientos.Add(new WalletMovimiento
        {
            IdWallet = retiro.IdWallet, IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
            TipoMovimiento = "RETIRO_BREB_REAL_RECHAZADO", Naturaleza = "C", Valor = retiro.Valor,
            SaldoAntes = saldoDisponibleAntes, SaldoDespues = release.SaldoDisponibleResultante,
            Descripcion = $"Rechazo (REJECTED) retiro Bre-B real #{retiro.IdBrebRetiro} — reserva liberada.",
            ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro,
            Estado = "APLICADO", CreadoPor = retiro.CreatedByUsuario, FechaMovimiento = nowUtc,
        });

        retiro.Estado          = BrebPaymentStateMachine.RetiroEstadoRechazado;
        retiro.FechaRechazo    = nowUtc;
        retiro.MotivoRechazo   = motivo;
        retiro.IdTransaccionLedger = ledgerTx.IdTransaccionLedger;

        await AssertBalanced(ledgerTx.IdTransaccionLedger, ct);
        _logger.LogInformation("BREB_RETIRO_REAL_RECHAZADO: retiro={Retiro} ledger={Ledger}", retiro.IdBrebRetiro, ledgerTx.IdTransaccionLedger);
    }

    // FASE 5 — fallo LOCAL antes de cualquier HTTP (config ausente,
    // resolución vencida) — libera la reserva de forma segura porque
    // Passport nunca pudo haber recibido nada. Reutiliza el mismo cálculo
    // puro que un REJECTED real, pero el retiro queda en ERROR (estado ya
    // permitido por el CHECK constraint desde Fase 64), NUNCA en RECHAZADO
    // — RECHAZADO se reserva exclusivamente para un REJECTED confirmado
    // POR Passport (FASE 5: "no inventar un FAILED local que pueda ocultar
    // un payment creado" — aquí no hay ambigüedad posible, así que ERROR
    // es honesto: nunca se intentó el envío).
    // P0 J.6 - true solo si ESTA llamada liberó la reserva; la relectura con
    // UPDLOCK serializa liberaciones concurrentes (la segunda ve ERROR → false).
    private async Task<bool> LiberarPorFalloLocalAsync(
        long idBrebRetiro, string motivo, CancellationToken ct, TimeSpan? antiguedadMinima = null)
    {
        await using var dbTx = await _db.Database.BeginTransactionAsync(ct);
        try
        {
            var retiro = await _db.PassportBrebRetiros
                .FromSqlInterpolated($"SELECT * FROM passport_breb_retiros WITH (UPDLOCK, ROWLOCK) WHERE id_breb_retiro = {idBrebRetiro}")
                .FirstOrDefaultAsync(ct)
                ?? throw new InvalidOperationException($"Retiro {idBrebRetiro} no encontrado.");
            await _db.Entry(retiro).ReloadAsync(ct);
            // Defensa en profundidad — sólo se libera un retiro que
            // realmente nunca fue marcado ENVIADO_PASSPORT.
            if (retiro.Estado != "PENDIENTE_ENVIO_PASSPORT")
            {
                await dbTx.RollbackAsync(ct);
                return false;
            }
            // P0 J.6 - antigüedad validada sobre la fila bloqueada (misma
            // transacción y UPDLOCK que la compensación). La excepción la
            // revierte el catch del método.
            if (antiguedadMinima is { } minima && DateTime.UtcNow - retiro.FechaSolicitud <= minima)
                throw new InvalidOperationException(
                    $"El retiro tiene menos de {minima.TotalMinutes:0} minutos; podría estar en envío.");

            var wallet = await _db.Wallets.FirstOrDefaultAsync(w => w.IdWallet == retiro.IdWallet, ct)
                ?? throw new InvalidOperationException("Wallet no encontrada.");
            ExigirWalletOrigen(wallet,retiro);
            var saldo = await _db.WalletSaldos
                .FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {retiro.IdWallet}")
                .FirstOrDefaultAsync(ct)
                ?? throw new InvalidOperationException("Saldo de wallet no encontrado.");
            await _db.Entry(saldo).ReloadAsync(ct);
            ExigirReservaConsistente(saldo, retiro);

            var cta210204 = await RequireCuenta(wallet.IdUnidadNegocio, CodigosLedger(retiro).Pendiente, "Retiros Bre-B Pendientes", ct);
            var cta210101 = await RequireCuenta(wallet.IdUnidadNegocio, CodigosLedger(retiro).Obligacion, "Obligación Wallet Usuarios", ct);

            var release = WalletReservationCalculator.Release(saldo.SaldoDisponible, saldo.SaldoRetenido, retiro.Valor);
            var saldoDisponibleAntes = saldo.SaldoDisponible;
            saldo.SaldoDisponible    = release.SaldoDisponibleResultante;
            saldo.SaldoRetenido      = release.SaldoRetenidoResultante;
            var nowUtc = DateTime.UtcNow;
            saldo.FechaActualizacion = nowUtc;

            var ledgerTx = new LedgerTransaccion
            {
                IdUnidadNegocio = wallet.IdUnidadNegocio, TipoTransaccion = "BREB_RETIRO_REAL_ERROR_LOCAL",
                ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro,
                Descripcion = $"Reverso por fallo LOCAL antes de enviar a Passport: {motivo}",
                ValorTotal = retiro.Valor, Estado = "REGISTRADA", CreadoPor = retiro.CreatedByUsuario ?? 0, FechaTransaccion = nowUtc,
            };
            _db.LedgerTransacciones.Add(ledgerTx);
            await _db.SaveChangesAsync(ct);

            _db.LedgerMovimientos.AddRange(
                new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210204.IdCuenta, Naturaleza = "D", Valor = retiro.Valor, Concepto = "BREB_RETIRO_REAL_ERROR_LOCAL", ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro, Descripcion = $"DR {CodigosLedger(retiro).Pendiente} — reverso por fallo local pre-envío", FechaMovimiento = nowUtc },
                new LedgerMovimiento { IdTransaccionLedger = ledgerTx.IdTransaccionLedger, IdCuenta = cta210101.IdCuenta, Naturaleza = "C", Valor = retiro.Valor, Concepto = "BREB_RETIRO_REAL_ERROR_LOCAL", ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro, Descripcion = $"CR {CodigosLedger(retiro).Obligacion} — devolución obligación wallet", FechaMovimiento = nowUtc }
            );
            _db.WalletMovimientos.Add(new WalletMovimiento
            {
                IdWallet = retiro.IdWallet, IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                TipoMovimiento = "RETIRO_BREB_REAL_ERROR_LOCAL", Naturaleza = "C", Valor = retiro.Valor,
                SaldoAntes = saldoDisponibleAntes, SaldoDespues = release.SaldoDisponibleResultante,
                Descripcion = $"Reverso por fallo local: {motivo}",
                ReferenciaTipo = "passport_breb_retiros", ReferenciaId = retiro.IdBrebRetiro,
                Estado = "APLICADO", CreadoPor = retiro.CreatedByUsuario, FechaMovimiento = nowUtc,
            });

            retiro.Estado        = "ERROR";
            retiro.MotivoRechazo = motivo;
            retiro.IdTransaccionLedger = ledgerTx.IdTransaccionLedger;

            await AssertBalanced(ledgerTx.IdTransaccionLedger, ct);
            await _db.SaveChangesAsync(ct);
            await dbTx.CommitAsync(ct);

            _logger.LogWarning("BREB_RETIRO_REAL_ERROR_LOCAL: retiro={Retiro} motivo={Motivo}", retiro.IdBrebRetiro, motivo);
            return true;
        }
        catch { await dbTx.RollbackAsync(ct); throw; }
    }

    // ═══════════════════════════════════════════════════════════════════
    // P0 J.6 - libera un retiro HUÉRFANO en PENDIENTE_ENVIO_PASSPORT (el
    // proceso murió entre el commit de la reserva y el de ENVIADO_PASSPORT).
    // PENDIENTE implica que Passport NUNCA fue llamado: ENVIADO_PASSPORT se
    // confirma antes del HTTP mediante una transición condicional desde
    // PENDIENTE. Estado y antigüedad (> 15 min) se validan sobre la fila
    // bloqueada en LiberarPorFalloLocalAsync, misma transacción que la
    // compensación (DR 210204 / CR 210101, estado ERROR). La lectura previa
    // sin lock solo sirve para idempotencia y mensajes; no autoriza nada.
    // ═══════════════════════════════════════════════════════════════════
    public const string MotivoOrphanPendienteEnvio = "ORPHAN_PENDIENTE_ENVIO";
    public static readonly TimeSpan UmbralOrphanPendienteEnvio = TimeSpan.FromMinutes(15);

    public async Task<PassportBrebRetiro> LiberarPendienteEnvioHuerfanoAsync(
        long idBrebRetiro, long idAdmin, CancellationToken cancellationToken = default)
    {
        var previo = await _db.PassportBrebRetiros.AsNoTracking()
            .FirstOrDefaultAsync(r => r.IdBrebRetiro == idBrebRetiro, cancellationToken)
            ?? throw new KeyNotFoundException($"Retiro {idBrebRetiro} no encontrado.");
        if (previo.Estado == "ERROR" && previo.MotivoRechazo == MotivoOrphanPendienteEnvio)
            return previo;

        var liberado = await LiberarPorFalloLocalAsync(
            idBrebRetiro, MotivoOrphanPendienteEnvio, cancellationToken, UmbralOrphanPendienteEnvio);

        var final = await _db.PassportBrebRetiros.AsNoTracking()
            .FirstAsync(r => r.IdBrebRetiro == idBrebRetiro, cancellationToken);
        if (!liberado && !(final.Estado == "ERROR" && final.MotivoRechazo == MotivoOrphanPendienteEnvio))
            throw new InvalidOperationException(
                $"Solo se libera un retiro PENDIENTE_ENVIO_PASSPORT huérfano. Estado actual: {final.Estado}.");
        if (liberado)
            _logger.LogWarning("BREB_RETIRO_REAL_ORPHAN_LIBERADO: retiro={Retiro} admin={Admin}", idBrebRetiro, idAdmin);
        return final;
    }

    // ═══════════════════════════════════════════════════════════════════
    // P0 J.3 - RECHAZO_CONFIRMADO de un envío incierto (ENVIADO_PASSPORT sin
    // payment_id). Decisión operativa privilegiada: el administrador certifica
    // que dispone de evidencia FIRME de Passport de que el pago no fue
    // creado/ejecutado. La evidencia no se interpreta por contenido. Revisión
    // humana J.1 (> 2 h) y resolution vencida son PRECONDICIONES de seguridad,
    // no la prueba del rechazo. Todo se valida sobre la fila bloqueada
    // (UPDLOCK) en la misma transacción que la compensación, que reutiliza
    // AplicarRechazoAsync (Held → Disponible, DR 210204 / CR 210101,
    // RETIRO_BREB_REAL_RECHAZADO, RECHAZADO). Idempotente.
    // ═══════════════════════════════════════════════════════════════════
    public const string TipoResolucionRechazoConfirmado = "RECHAZO_CONFIRMADO";
    public const int EvidenciaMinLen = 20;
    public const int EvidenciaMaxLen = 500;

    public async Task<PassportBrebRetiro> ResolverRechazoConfirmadoAsync(
        long idBrebRetiro, string? evidencia, long idAdmin, CancellationToken cancellationToken = default)
    {
        var evid = evidencia?.Trim() ?? string.Empty;
        if (evid.Length < EvidenciaMinLen || evid.Length > EvidenciaMaxLen)
            throw new InvalidOperationException(
                $"La evidencia es obligatoria ({EvidenciaMinLen}-{EvidenciaMaxLen} caracteres).");

        await using var dbTx = await _db.Database.BeginTransactionAsync(cancellationToken);
        try
        {
            var retiro = await _db.PassportBrebRetiros
                .FromSqlInterpolated($"SELECT * FROM passport_breb_retiros WITH (UPDLOCK, ROWLOCK) WHERE id_breb_retiro = {idBrebRetiro}")
                .FirstOrDefaultAsync(cancellationToken)
                ?? throw new KeyNotFoundException($"Retiro {idBrebRetiro} no encontrado.");
            await _db.Entry(retiro).ReloadAsync(cancellationToken);
            var nowUtc = DateTime.UtcNow;

            if (retiro.Estado == BrebPaymentStateMachine.RetiroEstadoRechazado
                && retiro.ResolucionInciertaTipo == TipoResolucionRechazoConfirmado)
            {
                await dbTx.RollbackAsync(cancellationToken);
                return retiro;
            }
            if (retiro.ResolucionInciertaTipo is not null)
                throw new InvalidOperationException("El retiro ya tiene una resolución de envío incierto registrada.");
            if (retiro.Estado != BrebPaymentReconciliationSelector.EstadoCandidato)
                throw new InvalidOperationException(
                    $"Solo se resuelve un retiro ENVIADO_PASSPORT. Estado actual: {retiro.Estado}.");
            if (!string.IsNullOrWhiteSpace(retiro.PassportPaymentId))
                throw new InvalidOperationException(
                    "El retiro tiene payment_id: su estado se obtiene consultando a Passport, no por resolución manual.");
            var corte = BrebPaymentReconciliationSelector.CorteRevisionHumana(nowUtc);
            if (!BrebPaymentReconciliationSelector.RequiereRevisionHumana(corte).Compile()(retiro))
                throw new InvalidOperationException(
                    $"El envío tiene menos de {BrebPaymentReconciliationSelector.UmbralRevisionHumana.TotalHours:0} h; aún no requiere revisión humana.");
            if (retiro.PassportResolutionExpiresAtUtc is null || retiro.PassportResolutionExpiresAtUtc >= nowUtc)
                throw new InvalidOperationException(
                    "La resolution_id no ha vencido (o se desconoce su vencimiento); el intento original aún podría materializarse.");

            retiro.ResolucionInciertaTipo      = TipoResolucionRechazoConfirmado;
            retiro.ResolucionInciertaEvidencia = evid;
            retiro.ResolucionInciertaPor       = idAdmin;
            retiro.ResolucionInciertaFecha     = nowUtc;
            await AplicarRechazoAsync(retiro, $"{TipoResolucionRechazoConfirmado} por admin #{idAdmin}", nowUtc, cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
            await dbTx.CommitAsync(cancellationToken);

            _logger.LogWarning("BREB_RETIRO_REAL_RECHAZO_CONFIRMADO: retiro={Retiro} admin={Admin}", retiro.IdBrebRetiro, idAdmin);
            return retiro;
        }
        catch { await dbTx.RollbackAsync(cancellationToken); throw; }
    }

    private void ValidarRespuesta(PassportBrebRetiro retiro, PassportPaymentResponse response)
    {
        // Campos opcionales ausentes no inventan un rechazo. Una respuesta
        // contradictoria nunca liquida ni libera la reserva de este retiro.
        if (response.Amount?.Value is { } monto && monto != retiro.Valor
            || response.Amount?.Currency is { } moneda && moneda != "COP"
            || response.ResolutionId is { Length: > 0 } resolucion && resolucion != retiro.PassportResolutionId
            || response.AccountId is { Length: > 0 } cuenta && cuenta != _config[PassportOptions.EnvOperationalAccountId])
            throw new InvalidOperationException("La respuesta del pago requiere revisión; no se modificó la reserva.");
    }

    private static void ExigirWalletOrigen(Wallet w,PassportBrebRetiro r)
    {
        if(r.TipoSujeto=="USUARIO"&&(w.TipoWallet!="PERSONA"||!w.IdPersona.HasValue||r.IdComercio.HasValue)
            ||r.TipoSujeto=="COMERCIO"&&(w.TipoWallet!="COMERCIO"||w.IdPersona.HasValue||w.IdComercio!=r.IdComercio)
            ||r.TipoSujeto is not("USUARIO"or"COMERCIO"))throw new InvalidOperationException("El origen del retiro requiere revisión.");
    }
    private static void ExigirReservaConsistente(WalletSaldo saldo, PassportBrebRetiro retiro)
    {
        if (retiro.Valor <= 0 || saldo.SaldoDisponible < 0 || saldo.SaldoRetenido < retiro.Valor)
            throw new InvalidOperationException("La reserva del retiro requiere revisión; no se modificó el saldo.");
    }

    private async Task<LedgerCuenta> RequireCuenta(long idUnidadNegocio, string codigo, string nombreDescriptivo, CancellationToken ct) =>
        await _db.LedgerCuentas.FirstOrDefaultAsync(c =>
            c.IdUnidadNegocio == idUnidadNegocio && c.Codigo == codigo && c.Estado == "ACTIVA", ct)
        ?? throw new InvalidOperationException($"No existe cuenta {codigo} ({nombreDescriptivo}).");

    private async Task AssertBalanced(long idTransaccionLedger, CancellationToken ct)
    {
        var dr = await _db.LedgerMovimientos.Where(m => m.IdTransaccionLedger == idTransaccionLedger && m.Naturaleza == "D").SumAsync(m => m.Valor, ct);
        var cr = await _db.LedgerMovimientos.Where(m => m.IdTransaccionLedger == idTransaccionLedger && m.Naturaleza == "C").SumAsync(m => m.Valor, ct);
        if (dr != cr) throw new InvalidOperationException("Transacción ledger no balanceada.");
    }
}
