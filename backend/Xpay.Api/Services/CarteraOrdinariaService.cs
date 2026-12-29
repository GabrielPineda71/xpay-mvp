using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public class CarteraOrdinariaService(XpayDbContext db, PagoQrService pagoQrService, ILogger<CarteraOrdinariaService> logger, TesoreriaExposicionService? exposicion = null)
{
    private const string CodCarteraOrdinaria      = "130105"; // Cartera Ordinaria - Avance Wallet (ACTIVO, D)
    private const string CodCarteraCompraComercio = "130106"; // Cartera Ordinaria - Compra Comercio (ACTIVO, D)
    private const string CodObligacionWallet      = "210101"; // Obligación Wallet Usuarios (PASIVO, C)
    private const string CodContingenciaQr        = "210201"; // Ventas QR en Contingencia Comercios (PASIVO, C)
    private const string CodIngresoInteres        = "410301"; // Ingreso Intereses Cartera Ordinaria (INGRESO, C)
    private const string CodIngresoAval           = "410302"; // Ingreso Aval Cartera Ordinaria (INGRESO, C)
    private const string CodIngresoAdmin          = "410303"; // Ingreso Administración Cartera Ordinaria (INGRESO, C)
    private const string CodIvaCarteraPagar       = "240803"; // IVA Cartera Ordinaria por Pagar (PASIVO, C)
    private const long IdUnidadNegocio = 1;

    // Estados "activos" de una solicitud de cupo — copia exacta del filtro del
    // índice UNIQUE ux_cartera_solicitudes_cupo_usuario_activa. La migración 040
    // lo recreó con 6 estados: añadió PENDIENTE_REVISION_MANUAL (una solicitud
    // NO_DECIDIBLE de M2.4b sigue bloqueando una segunda solicitud paralela del
    // mismo usuario). Este array debe reflejar EXACTAMENTE ese filtro para que el
    // pre-check C# rechace la 2ª solicitud con un 409 limpio antes de chocar con
    // el UNIQUE de SQL (XPAY-204).
    private static readonly string[] EstadosSolicitudActivos =
    {
        CarteraSolicitudCupoEstados.Recibida,
        CarteraSolicitudCupoEstados.Validando,
        CarteraSolicitudCupoEstados.ConsultandoRiesgo,
        CarteraSolicitudCupoEstados.EnEvaluacion,
        CarteraSolicitudCupoEstados.AprobadaPendienteCupo,
        CarteraSolicitudCupoEstados.PendienteRevisionManual,
    };

    // ── Parámetros de utilización ──────────────────────────────────────
    public async Task<List<ParametroUtilizacionDto>> GetParametrosAsync()
    {
        var rows = await db.CarteraParametrosUtilizacion
            .OrderBy(x => x.TipoUtilizacion)
            .ToListAsync();
        return rows.Select(ToDto).ToList();
    }

    public async Task<ParametroUtilizacionDto?> GetParametroByTipoAsync(string tipo)
    {
        var row = await db.CarteraParametrosUtilizacion
            .FirstOrDefaultAsync(x => x.TipoUtilizacion == tipo && x.Estado == "ACTIVO");
        return row is null ? null : ToDto(row);
    }

    public async Task<ParametroUtilizacionDto> UpsertParametroAsync(string tipo, UpsertParametroUtilizacionRequest req, long idUsuario)
    {
        tipo = CarteraParametrosValidacion.Tipo(tipo);
        req = CarteraParametrosValidacion.Validar(req);
        var row = await db.CarteraParametrosUtilizacion
            .FirstOrDefaultAsync(x => x.TipoUtilizacion == tipo);
        if (row is null)
        {
            row = new CarteraParametroUtilizacion { TipoUtilizacion = tipo, CreatedAt = DateTime.UtcNow, CreatedByUsuario = idUsuario };
            db.CarteraParametrosUtilizacion.Add(row);
        }
        AplicarParametro(row, req, idUsuario);
        await db.SaveChangesAsync();
        return ToDto(row);
    }

    // Creación explícita: INSERT directo, sin transformar una carrera de
    // creación en una edición de las condiciones de otro administrador.
    public async Task<ParametroUtilizacionDto> CrearParametroAsync(string tipo, UpsertParametroUtilizacionRequest req, long idUsuario)
    {
        tipo = CarteraParametrosValidacion.Tipo(tipo);
        req = CarteraParametrosValidacion.Validar(req);
        var row = new CarteraParametroUtilizacion
        {
            TipoUtilizacion = tipo, Estado = "ACTIVO",
            CreatedAt = DateTime.UtcNow, CreatedByUsuario = idUsuario,
        };
        AplicarParametro(row, req, idUsuario);
        db.CarteraParametrosUtilizacion.Add(row);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException sql
            && sql.Errors.Cast<SqlError>().Any(e => e.Number is 2601 or 2627))
        {
            db.Entry(row).State = EntityState.Detached;
            // Una colisión de PK u otra clave no equivale por sí sola a un
            // tipo duplicado. Confirmar el tipo en el estado persistido.
            if (await db.CarteraParametrosUtilizacion.AsNoTracking().AnyAsync(p => p.TipoUtilizacion == tipo))
                throw new CarteraParametroDuplicadoException();
            throw;
        }
        return ToDto(row);
    }

    private static void AplicarParametro(CarteraParametroUtilizacion row, UpsertParametroUtilizacionRequest req, long idUsuario)
    {
        row.TasaEmv          = req.TasaEmv;
        row.PorcAval         = req.PorcAval;
        row.PorcAdmin        = req.PorcAdmin;
        row.AplicaIva        = req.AplicaIva;
        row.PorcIva          = req.PorcIva;
        row.PlazoMin         = req.PlazoMin;
        row.PlazoMax         = req.PlazoMax;
        row.Frecuencia       = req.Frecuencia;
        row.MontoMin         = req.MontoMin;
        row.MontoMax         = req.MontoMax;
        row.UpdatedAt        = DateTime.UtcNow;
        row.UpdatedByUsuario = idUsuario;
    }

    // ── Gastos de cobranza ─────────────────────────────────────────────
    public async Task<List<GastosCobranzaDto>> GetGastosCobranzaAsync()
    {
        var rows = await db.CarteraParametrosGastosCobranza
            .OrderBy(x => x.DiasDesde)
            .ToListAsync();
        return rows.Select(ToGastoDto).ToList();
    }

    public async Task<GastosCobranzaDto> UpsertGastoCobranzaAsync(long? id, UpsertGastosCobranzaRequest req)
    {
        CarteraParametroGastosCobranza row;
        if (id.HasValue)
        {
            row = await db.CarteraParametrosGastosCobranza.FindAsync(id.Value)
                  ?? throw new KeyNotFoundException("Gasto no encontrado");
        }
        else
        {
            row = new CarteraParametroGastosCobranza { CreatedAt = DateTime.UtcNow };
            db.CarteraParametrosGastosCobranza.Add(row);
        }
        row.DiasDesde   = req.DiasDesde;
        row.DiasHasta   = req.DiasHasta;
        row.TipoCobro   = req.TipoCobro;
        row.ValorCobro  = req.ValorCobro;
        row.Descripcion = req.Descripcion;
        row.UpdatedAt   = DateTime.UtcNow;
        await db.SaveChangesAsync();
        return ToGastoDto(row);
    }

    // ── Política de crédito ────────────────────────────────────────────
    public async Task<PoliticaCreditoDto?> GetPoliticaVigenteAsync()
    {
        var row = await db.CarteraPoliticasCredito
            .Where(x => x.Estado == "ACTIVO")
            .OrderByDescending(x => x.VigenteDesde)
            .FirstOrDefaultAsync();
        return row is null ? null : ToPoliticaDto(row);
    }

    // ── Cupos ordinarios (admin) ────────────────────────────────────────
    public async Task<List<CupoOrdinarioDto>> GetCuposAsync()
    {
        var cupos = await db.CarteraCuposOrdinarios.ToListAsync();
        var uIds  = cupos.Select(x => x.IdUsuario).Distinct().ToList();
        var users = await db.Usuarios
            .Where(u => uIds.Contains(u.IdUsuario))
            .ToDictionaryAsync(u => u.IdUsuario, u => u.NombreUsuario);
        return cupos.Select(c => ToCupoDto(c, users.GetValueOrDefault(c.IdUsuario, ""))).ToList();
    }

    public async Task<CupoOrdinarioDto> AsignarCupoAsync(AsignarCupoRequest req, long idAdmin)
    {
        // El usuario es contexto inmutable para esta operación (ninguna operación
        // de cupo muta `usuarios`): se resuelve ANTES de la transacción para no
        // alargar la sección crítica. `req.IdUsuario` es además la entrada de la
        // clave del AppLock — no requiere ninguna lectura.
        var user = await db.Usuarios.FindAsync(req.IdUsuario)
                   ?? throw new KeyNotFoundException("Usuario no encontrado");

        // ── Sección crítica ────────────────────────────────────────────────
        // Serializa la asignación admin del cupo ordinario con la
        // materialización TX2 (M2.4c) y con otra asignación admin del mismo
        // usuario, mediante el MISMO AppLock que
        // CarteraMaterializacionCupoStore: XPAY:CARTERA_CUPO:{idUsuario}
        // (owner=Transaction, adquirido dentro de la transacción, antes de
        // cualquier otra consulta). La fila del cupo NO se lee hasta tener el
        // lock: así el write nunca se basa en un snapshot que otro escritor con
        // lock pueda cambiar después. NO impone ninguna regla comercial de cupo
        // — el admin conserva su autoridad para fijar cualquier valor sobre
        // estado autoritativo re-leído.
        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            ValidarResultadoLockCupo(
                await AppLockHelper.AdquirirAsync(db, $"XPAY:CARTERA_CUPO:{req.IdUsuario}"));

            // Re-lectura AUTORITATIVA del cupo bajo el lock, con el mismo lock
            // pesimista de fila (UPDLOCK, ROWLOCK) que usan TX2 y las
            // operaciones de utilización sobre esta tabla. Entidad TRACKED.
            var row = await db.CarteraCuposOrdinarios
                .FromSqlInterpolated(
                    $"SELECT * FROM cartera_cupos_ordinarios WITH (UPDLOCK, ROWLOCK) WHERE id_usuario = {req.IdUsuario}")
                .FirstOrDefaultAsync();

            var ahora = DateTime.UtcNow;
            if (row is null)
            {
                // Regla de wallet EXISTENTE (sin filtro de estado). El finding
                // de wallet activa queda deliberadamente FUERA de alcance de
                // este hardening de concurrencia.
                var wallet = await db.Wallets
                    .FirstOrDefaultAsync(w => w.IdPersona == user.IdPersona && w.TipoWallet == "PERSONA")
                    ?? throw new InvalidOperationException("Wallet no encontrada");
                row = new CarteraCupoOrdinario
                {
                    IdUsuario       = req.IdUsuario,
                    IdWallet        = wallet.IdWallet,
                    CreatedAt       = ahora,
                    FechaAprobacion = ahora,
                };
                db.CarteraCuposOrdinarios.Add(row);
            }

            // Write-set INALTERADO respecto de la versión previa.
            row.CupoAprobado       = req.CupoAprobado;
            row.FechaVencimiento   = req.FechaVencimiento;
            row.AprobadoPorUsuario = idAdmin;
            row.Observaciones      = req.Observaciones;
            row.UpdatedAt          = ahora;

            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return ToCupoDto(row, user.NombreUsuario);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            db.ChangeTracker.Clear();
            throw;
        }
    }

    // ── Mi cupo (vista usuario) ────────────────────────────────────────
    public async Task<MiCupoOrdinarioDto?> GetMiCupoAsync(long idUsuario)
    {
        // uq_cart_cupo_usuario identifica el registro canónico del titular.
        // Un cupo suspendido/cerrado también existe: no debe presentarse como
        // ausencia ni habilitar una nueva originación desde la interfaz.
        var cupo = await db.CarteraCuposOrdinarios.AsNoTracking()
            .SingleOrDefaultAsync(x => x.IdUsuario == idUsuario);
        if (cupo is null) return null;
        return new MiCupoOrdinarioDto(
            cupo.IdCupo,
            cupo.IdWallet,
            cupo.CupoAprobado,
            cupo.CupoUsado,
            cupo.CupoAprobado - cupo.CupoUsado,
            cupo.Estado,
            cupo.FechaAprobacion,
            cupo.FechaVencimiento);
    }

    // ── Simulador de amortización (French) ─────────────────────────────
    public async Task<SimulacionResultDto> SimularUtilizacionAsync(SimularUtilizacionRequest req, long idUsuario)
    {
        var param = await GetParametroValidadoAsync(req);
        var (frecuencia, n, cuotas, sumInteres, totalAval, totalAdmin, totalIva, valorCuota, valorTotalPagar) =
            CalcularAmortizacion(param, req.ValorCapital, req.PlazoMeses, req.Frecuencia);

        return new SimulacionResultDto(
            TipoUtilizacion:     req.TipoUtilizacion,
            ValorCapital:        req.ValorCapital,
            TasaEmv:             param.TasaEmv,
            PorcAval:            param.PorcAval,
            PorcAdmin:           param.PorcAdmin,
            AplicaIva:           param.AplicaIva,
            PorcIva:             param.PorcIva,
            PlazoMeses:          req.PlazoMeses,
            Frecuencia:          frecuencia,
            TotalCuotas:         n,
            ValorCuota:          valorCuota,
            ValorTotalIntereses: sumInteres,
            ValorTotalAval:      totalAval,
            ValorTotalAdmin:     totalAdmin,
            ValorTotalIva:       totalIva,
            ValorTotalPagar:     valorTotalPagar,
            Cuotas:              cuotas);
    }

    // ── Confirmación real: AVANCE_WALLET ────────────────────────────────
    // XPAY-712 - idempotencia durable, mismo patrón que PagoQrService.
    public async Task<IdempotentOperationResult<ConfirmacionUtilizacionDto>> ConfirmarAvanceWalletAsync(
        ConfirmarAvanceWalletRequest req,
        long idUsuario,
        Guid idempotencyKey)
    {
        req = req with { TipoUtilizacion = req.TipoUtilizacion?.Trim().ToUpperInvariant() ?? "", Frecuencia = req.Frecuencia?.Trim().ToUpperInvariant() ?? "" };
        if (!string.Equals(req.TipoUtilizacion, "AVANCE_WALLET", StringComparison.Ordinal))
            throw new ArgumentException("Solo se puede confirmar utilización de tipo AVANCE_WALLET en esta fase");
        if (idempotencyKey == Guid.Empty) throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");
        if (decimal.Round(req.ValorCapital, 2) != req.ValorCapital) throw new ArgumentException("El monto admite como máximo dos decimales.");

        const string endpoint = IdempotencyEndpoints.CarteraAvanceWallet;
        var requestHash = IdempotencyHashHelper.ComputeAvanceWalletHash(
            idUsuario,
            req.TipoUtilizacion,
            req.ValorCapital,
            req.PlazoMeses,
            req.Frecuencia);
        var pin = await VerificarPinParaCarteraAsync(idUsuario, req.Pin);

        // Todo lo que sigue se lee y revalida dentro de la transacción — nunca se confía en
        // valores ya calculados por el cliente (simulación previa), solo en TipoUtilizacion/
        // ValorCapital/PlazoMeses/Frecuencia como entrada cruda a recalcular en el servidor.
        await using var tx = exposicion is null ? await db.Database.BeginTransactionAsync() : await exposicion.ComenzarAsync();
        var rolledBack = false;
        try
        {
            // XPAY-712 - reserva EN_PROCESO, primera escritura de la transacción.
            var idem = IdempotencyStore.NuevaReserva(idUsuario, endpoint, idempotencyKey, requestHash);
            idem.FechaExpiracion = new DateTime(9999, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc);
            db.WalletIdempotencias.Add(idem);
            try
            {
                await db.SaveChangesAsync();
            }
            catch (Exception ex) when (SqlExceptionHelper.IsUniqueViolation(ex))
            {
                await tx.RollbackAsync();
                rolledBack = true;
                db.ChangeTracker.Clear();
                await ValidarHashReplayOriginacionAsync(idUsuario, endpoint, idempotencyKey, requestHash);
                return new(await ObtenerIntentoAvanceWalletAsync(idUsuario, idempotencyKey)
                    ?? throw new IdempotencyUnavailableException("No pudimos recuperar el desembolso. Conserva la misma solicitud."), true);
            }

            await BloquearPinParaCarteraAsync(idUsuario, pin);
            var param = await GetParametroValidadoAsync(new(req.TipoUtilizacion, req.ValorCapital, req.PlazoMeses, req.Frecuencia));

            // ── Lock pesimista sobre el cupo del usuario ────────────────────
            // WITH (UPDLOCK, ROWLOCK) toma un lock exclusivo de actualización sobre esa fila
            // hasta que esta transacción haga COMMIT o ROLLBACK. Si una segunda confirmación
            // concurrente del mismo usuario intenta leer el mismo cupo, SQL Server la bloquea
            // hasta que esta termine; al continuar, esa segunda lectura ve el cupo_usado ya
            // actualizado por la primera, por lo que la validación de cupo disponible que sigue
            // no puede ser burlada por una carrera entre dos requests concurrentes.
            var cupo = await db.CarteraCuposOrdinarios
                .FromSqlInterpolated($"SELECT * FROM cartera_cupos_ordinarios WITH (UPDLOCK, ROWLOCK) WHERE id_usuario = {idUsuario}")
                .FirstOrDefaultAsync()
                ?? throw new KeyNotFoundException("No tienes un cupo ordinario asignado");
            await db.Entry(cupo).ReloadAsync();
            if (cupo.Estado != "ACTIVO")
                throw new InvalidOperationException("Tu cupo ordinario no está activo");
            if (cupo.FechaVencimiento.HasValue && cupo.FechaVencimiento.Value < DateTime.UtcNow)
                throw new InvalidOperationException("Tu cupo ordinario está vencido");

            decimal cupoDisponible = cupo.CupoAprobado - cupo.CupoUsado;
            if (req.ValorCapital > cupoDisponible)
                throw new InvalidOperationException($"El valor solicitado supera tu cupo disponible ({cupoDisponible:N0})");

            var wallet = await db.Wallets
                .FirstOrDefaultAsync(w => w.IdWallet == cupo.IdWallet && w.Estado == "ACTIVA")
                ?? throw new InvalidOperationException("La wallet asociada al cupo no está activa");

            // ── Lock pesimista sobre el saldo de la wallet ──────────────────
            // Misma razón que el cupo: serializa desembolsos concurrentes sobre la misma wallet
            // para que "SaldoAntes"/"SaldoDespues" y el crédito aplicado sean siempre exactos,
            // sin condición de carrera "leer-calcular-escribir" entre dos transacciones.
            var saldo = await db.WalletSaldos
                .FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {wallet.IdWallet}")
                .FirstOrDefaultAsync()
                ?? throw new InvalidOperationException("La wallet no tiene registro de saldo");
            await db.Entry(saldo).ReloadAsync();

            var (frecuencia, n, cuotasSimuladas, sumInteres, totalAval, totalAdmin, totalIva, valorCuota, valorTotalPagar) =
                CalcularAmortizacion(param, req.ValorCapital, req.PlazoMeses, req.Frecuencia);

            var cuentaCartera    = await GetCuentaLedgerAsync(CodCarteraOrdinaria);
            var cuentaObligacion = await GetCuentaLedgerAsync(CodObligacionWallet);

            var now = DateTime.UtcNow;

            var utilizacion = new CarteraUtilizacion
            {
                IdCupo               = cupo.IdCupo,
                IdUsuario            = idUsuario,
                IdWallet             = wallet.IdWallet,
                TipoUtilizacion      = "AVANCE_WALLET",
                ValorCapital         = req.ValorCapital,
                TasaEmv              = param.TasaEmv,
                PorcAval             = param.PorcAval,
                PorcAdmin            = param.PorcAdmin,
                AplicaIva            = param.AplicaIva,
                PorcIva              = param.PorcIva,
                PlazoMeses           = req.PlazoMeses,
                Frecuencia           = frecuencia,
                TotalCuotas          = n,
                ValorCuota           = valorCuota,
                ValorTotalAval       = totalAval,
                ValorTotalAdmin      = totalAdmin,
                ValorTotalIva        = totalIva,
                ValorTotalIntereses  = sumInteres,
                ValorTotalPagar      = valorTotalPagar,
                Estado               = "DESEMBOLSADO",
                FechaSolicitud       = now,
                FechaDesembolso      = now,
                CreatedAt            = now,
                CreatedByUsuario     = idUsuario,
            };
            db.CarteraUtilizaciones.Add(utilizacion);
            await db.SaveChangesAsync();

            var cuotas = cuotasSimuladas.Select(c => new CarteraCuota
            {
                IdUtilizacion        = utilizacion.IdUtilizacion,
                NumeroCuota          = c.NumeroCuota,
                FechaVencimiento     = DateOnly.Parse(c.FechaVencimiento),
                ValorCapital         = c.ValorCapital,
                ValorInteres         = c.ValorInteres,
                ValorAval            = c.ValorAval,
                ValorAdmin           = c.ValorAdmin,
                ValorIva             = c.ValorIva,
                ValorTotal           = c.ValorTotal,
                SaldoCapitalAntes    = c.SaldoCapitalAntes,
                SaldoCapitalDespues  = c.SaldoCapitalDespues,
                SaldoCuota           = c.ValorTotal,
                Estado               = "PENDIENTE",
                CreatedAt            = now,
            }).ToList();
            db.CarteraCuotas.AddRange(cuotas);

            var ledgerTx = new LedgerTransaccion
            {
                IdUnidadNegocio  = IdUnidadNegocio,
                TipoTransaccion  = "CARTERA_AVANCE_WALLET_DESEMBOLSO",
                ReferenciaTipo   = "cartera_utilizaciones",
                ReferenciaId     = utilizacion.IdUtilizacion,
                Descripcion      = $"Desembolso avance wallet #{utilizacion.IdUtilizacion} usuario #{idUsuario}",
                ValorTotal       = req.ValorCapital,
                Estado           = "REGISTRADA",
                CreadoPor        = idUsuario,
                FechaTransaccion = now,
            };
            db.LedgerTransacciones.Add(ledgerTx);
            await db.SaveChangesAsync();

            var movimientos = new List<LedgerMovimiento>
            {
                new() {
                    IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                    IdCuenta       = cuentaCartera.IdCuenta,
                    Naturaleza     = "D",
                    Valor          = req.ValorCapital,
                    Concepto       = "CARTERA_AVANCE_WALLET",
                    ReferenciaTipo = "cartera_utilizaciones",
                    ReferenciaId   = utilizacion.IdUtilizacion,
                    Descripcion    = "Cartera ordinaria — avance a wallet por cobrar.",
                    FechaMovimiento = now,
                },
                new() {
                    IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                    IdCuenta       = cuentaObligacion.IdCuenta,
                    Naturaleza     = "C",
                    Valor          = req.ValorCapital,
                    Concepto       = "CARTERA_AVANCE_WALLET",
                    ReferenciaTipo = "cartera_utilizaciones",
                    ReferenciaId   = utilizacion.IdUtilizacion,
                    Descripcion    = "Obligación wallet usuario por avance de cartera ordinaria.",
                    FechaMovimiento = now,
                },
            };
            db.LedgerMovimientos.AddRange(movimientos);

            var saldoAntes   = saldo.SaldoDisponible;
            var saldoDespues = saldoAntes + req.ValorCapital;
            db.WalletMovimientos.Add(new WalletMovimiento
            {
                IdWallet            = wallet.IdWallet,
                IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                TipoMovimiento      = "CARTERA_AVANCE_WALLET",
                Naturaleza          = "C",
                Valor               = req.ValorCapital,
                SaldoAntes          = saldoAntes,
                SaldoDespues        = saldoDespues,
                Descripcion         = $"Avance de cartera ordinaria #{utilizacion.IdUtilizacion}",
                ReferenciaTipo      = "cartera_utilizaciones",
                ReferenciaId        = utilizacion.IdUtilizacion,
                Estado              = "APLICADO",
                CreadoPor           = idUsuario,
                FechaMovimiento     = now,
            });

            saldo.SaldoDisponible    = saldoDespues;
            saldo.FechaActualizacion = now;

            cupo.CupoUsado = cupo.CupoUsado + req.ValorCapital;
            cupo.UpdatedAt = now;

            // XPAY-712 - respuesta ORIGINAL del desembolso (se persiste abajo).
            var resultado = new ConfirmacionUtilizacionDto(
                IdUtilizacion:       utilizacion.IdUtilizacion,
                TipoUtilizacion:     utilizacion.TipoUtilizacion,
                ValorCapital:        utilizacion.ValorCapital,
                Estado:              utilizacion.Estado,
                FechaDesembolso:     now,
                NuevoSaldoWallet:    saldoDespues,
                NuevoCupoDisponible: cupo.CupoAprobado - cupo.CupoUsado,
                Cuotas:              cuotasSimuladas);

            var respuestaJson = System.Text.Json.JsonSerializer.Serialize(new OriginacionReplay(1, utilizacion.IdUtilizacion,
                ledgerTx.IdTransaccionLedger, null, now, saldoDespues, cupo.CupoUsado, cupo.CupoAprobado - cupo.CupoUsado));
            IdempotencyStore.MarcarCompletada(idem, httpStatus: 200,
                idRecurso: utilizacion.IdUtilizacion,
                idTransaccionLedger: ledgerTx.IdTransaccionLedger,
                respuestaJson);

            await db.SaveChangesAsync();

            var totalD = movimientos.Where(m => m.Naturaleza == "D").Sum(m => m.Valor);
            var totalC = movimientos.Where(m => m.Naturaleza == "C").Sum(m => m.Valor);
            if (totalD != totalC)
                throw new InvalidOperationException($"Ledger desbalanceado: DR={totalD} CR={totalC}.");

            await tx.CommitAsync();

            return new IdempotentOperationResult<ConfirmacionUtilizacionDto>(resultado, Replayed: false);
        }
        catch
        {
            if (!rolledBack)
                await tx.RollbackAsync();
            throw;
        }
    }

    // ── Mis créditos (vista usuario) ─────────────────────────────────────
    public async Task<List<MiCreditoDto>> GetMisCreditosAsync(long idUsuario)
    {
        var utilizaciones = await db.CarteraUtilizaciones
            .Where(u => u.IdUsuario == idUsuario)
            .OrderByDescending(u => u.IdUtilizacion)
            .ToListAsync();
        if (utilizaciones.Count == 0) return new List<MiCreditoDto>();

        var idsUtilizacion = utilizaciones.Select(u => u.IdUtilizacion).ToList();
        var cuotas = await db.CarteraCuotas
            .Where(c => idsUtilizacion.Contains(c.IdUtilizacion))
            .ToListAsync();

        var result = new List<MiCreditoDto>();
        foreach (var u in utilizaciones)
        {
            var cuotasCredito = cuotas.Where(c => c.IdUtilizacion == u.IdUtilizacion)
                .OrderBy(c => c.FechaVencimiento).ThenBy(c => c.NumeroCuota).ToList();
            var saldoPendiente = cuotasCredito.Sum(c => c.SaldoCuota);
            var cuotasPagadas  = cuotasCredito.Count(c => c.Estado == "PAGADA");
            var proxima        = cuotasCredito.FirstOrDefault(c => c.SaldoCuota > 0);

            result.Add(new MiCreditoDto(
                IdUtilizacion:     u.IdUtilizacion,
                NroCredito:        u.IdUtilizacion,
                TipoUtilizacion:   u.TipoUtilizacion,
                ValorCapital:      u.ValorCapital,
                Estado:            u.Estado,
                FechaDesembolso:   u.FechaDesembolso,
                TotalCuotas:       u.TotalCuotas,
                CuotasPagadas:     cuotasPagadas,
                SaldoPendiente:    saldoPendiente,
                ProximaCuota:      proxima?.NumeroCuota,
                ValorProximaCuota: proxima?.SaldoCuota));
        }
        return result;
    }

    public async Task<List<CuotaDetalleDto>> GetCuotasCreditoAsync(long idUtilizacion, long idUsuario)
    {
        // WHERE por IdUsuario en la misma consulta — evita revelar si el crédito existe para otro usuario.
        var utilizacion = await db.CarteraUtilizaciones
            .FirstOrDefaultAsync(u => u.IdUtilizacion == idUtilizacion && u.IdUsuario == idUsuario)
            ?? throw new KeyNotFoundException("Crédito no encontrado");

        var cuotas = await db.CarteraCuotas
            .Where(c => c.IdUtilizacion == utilizacion.IdUtilizacion)
            .OrderBy(c => c.FechaVencimiento).ThenBy(c => c.NumeroCuota)
            .ToListAsync();

        return cuotas.Select(c => new CuotaDetalleDto(
            IdCuota:             c.IdCuota,
            NumeroCuota:         c.NumeroCuota,
            FechaVencimiento:    c.FechaVencimiento.ToString("yyyy-MM-dd"),
            ValorCapital:        c.ValorCapital,
            ValorInteres:        c.ValorInteres,
            ValorAval:           c.ValorAval,
            ValorAdmin:          c.ValorAdmin,
            ValorIva:            c.ValorIva,
            ValorGastosCobranza: 0m, // sin gastos de cobranza automáticos en esta fase
            ValorTotal:          c.ValorTotal,
            PagadoCapital:       c.PagadoCapital,
            PagadoInteres:       c.PagadoInteres,
            PagadoAval:          c.PagadoAval,
            PagadoAdmin:         c.PagadoAdmin,
            PagadoIva:           c.PagadoIva,
            SaldoCuota:          c.SaldoCuota,
            Estado:              c.Estado)).ToList();
    }

    // ── Pago manual de cuotas desde Wallet ──────────────────────────────
    public async Task<IdempotentOperationResult<PagoCuotaResultDto>> PagarCuotaWalletAsync(
        PagarCuotaWalletRequest req, long idUsuario, Guid idempotencyKey)
    {
        if (idempotencyKey == Guid.Empty)
            throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");
        if (req.ValorPago <= 0)
            throw new ArgumentException("El valor a pagar debe ser mayor a cero");

        const string endpoint = IdempotencyEndpoints.CarteraPagoCuotaWallet;
        var requestHash = IdempotencyHashHelper.ComputePagoCuotaWalletHash(idUsuario, req.IdUtilizacion, req.ValorPago);
        // Incorrect attempts commit independently of the financial transaction.
        // A backend-only proof is rechecked under a row lock before any money.
        var pin = await VerificarPinParaCarteraAsync(idUsuario, req.Pin);

        await using var tx = await db.Database.BeginTransactionAsync();
        var rolledBack = false;
        try
        {
            var idem = IdempotencyStore.NuevaReserva(idUsuario, endpoint, idempotencyKey, requestHash);
            // A financial receipt must still deduplicate a late recovery.
            // Maximum DATETIME2(3), without fractional rounding into year 10000.
            idem.FechaExpiracion = new DateTime(9999, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc);
            db.WalletIdempotencias.Add(idem);
            try { await db.SaveChangesAsync(); }
            catch (Exception ex) when (SqlExceptionHelper.IsUniqueViolation(ex))
            {
                await tx.RollbackAsync(); rolledBack = true; db.ChangeTracker.Clear();
                try
                {
                    _ = await IdempotencyStore.ResolverReplayAsync<PagoCuotaReplay>(
                        db, idUsuario, endpoint, idempotencyKey, requestHash);
                    var comprobante = await ObtenerIntentoPagoCuotaAsync(idUsuario, idempotencyKey)
                        ?? throw new InvalidOperationException("El comprobante no está disponible.");
                    return new(comprobante, Replayed: true);
                }
                catch (Exception error) when (error is System.Text.Json.JsonException or InvalidOperationException)
                { throw new IdempotencyUnavailableException("No pudimos recuperar el comprobante del pago. Conserva la misma solicitud."); }
            }
            await BloquearPinParaCarteraAsync(idUsuario, pin);
            // Lock pesimista sobre cupo y wallet — mismo patrón que ConfirmarAvanceWalletAsync.
            var cupo = await db.CarteraCuposOrdinarios
                .FromSqlInterpolated($"SELECT * FROM cartera_cupos_ordinarios WITH (UPDLOCK, ROWLOCK) WHERE id_usuario = {idUsuario}")
                .FirstOrDefaultAsync()
                ?? throw new KeyNotFoundException("No tienes un cupo ordinario asignado");
            await db.Entry(cupo).ReloadAsync();

            var utilizacion = await db.CarteraUtilizaciones
                .FromSqlInterpolated($"SELECT * FROM cartera_utilizaciones WITH (UPDLOCK, ROWLOCK) WHERE id_utilizacion = {req.IdUtilizacion} AND id_usuario = {idUsuario}")
                .FirstOrDefaultAsync() ?? throw new KeyNotFoundException("Crédito no encontrado");
            await db.Entry(utilizacion).ReloadAsync();
            if (utilizacion.Estado == "ANULADA")
                throw new InvalidOperationException("Este crédito fue anulado y no admite pagos");
            if (utilizacion.Estado == "PAGADA")
                throw new InvalidOperationException("Este crédito ya está pagado en su totalidad");

            var saldo = await db.WalletSaldos
                .FromSqlInterpolated($"SELECT * FROM wallet_saldos WITH (UPDLOCK, ROWLOCK) WHERE id_wallet = {cupo.IdWallet}")
                .FirstOrDefaultAsync()
                ?? throw new InvalidOperationException("La wallet no tiene registro de saldo");
            await db.Entry(saldo).ReloadAsync();

            // Lock pesimista sobre las cuotas pendientes/parciales de este crédito, ordenadas por
            // vencimiento — evita que dos pagos concurrentes sobre el mismo crédito se pisen.
            var cuotas = await db.CarteraCuotas
                .FromSqlInterpolated($"SELECT * FROM cartera_cuotas WITH (UPDLOCK, ROWLOCK) WHERE id_utilizacion = {req.IdUtilizacion} AND estado IN ('PENDIENTE','PARCIAL') ORDER BY fecha_vencimiento, numero_cuota")
                .ToListAsync();
            foreach (var cuota in cuotas) await db.Entry(cuota).ReloadAsync();
            if (cuotas.Count == 0)
                throw new InvalidOperationException("No hay saldo pendiente en este crédito");

            decimal saldoPendienteCredito = cuotas.Sum(c => c.SaldoCuota);
            if (req.ValorPago > saldoPendienteCredito)
                throw new InvalidOperationException($"El valor a pagar ({req.ValorPago:N0}) supera el saldo pendiente del crédito ({saldoPendienteCredito:N0})");
            if (req.ValorPago > saldo.SaldoDisponible)
                throw new InvalidOperationException($"El valor a pagar ({req.ValorPago:N0}) supera tu saldo disponible en Wallet ({saldo.SaldoDisponible:N0})");

            var now = DateTime.UtcNow;
            decimal montoRestante = req.ValorPago;
            decimal totalCapital = 0, totalInteres = 0, totalAval = 0, totalAdmin = 0, totalIva = 0;
            var detalles         = new List<CarteraPagoDetalle>();
            var cuotasAfectadas  = new List<CuotaAfectadaDto>();

            foreach (var cuota in cuotas)
            {
                if (montoRestante <= 0) break;
                decimal aplicadoCuota   = Math.Min(montoRestante, cuota.SaldoCuota);
                decimal disponibleCuota = aplicadoCuota;

                decimal AplicarConcepto(decimal valorTotalConcepto, decimal yaPagado)
                {
                    decimal pendiente = valorTotalConcepto - yaPagado;
                    decimal aplicado  = Math.Min(disponibleCuota, pendiente);
                    disponibleCuota  -= aplicado;
                    return aplicado;
                }

                // Orden de aplicación: IVA, IVA gastos cobranza, gastos cobranza, aval,
                // administración, intereses, capital. Los gastos de cobranza no están
                // implementados todavía en esta fase (siempre 0 pendiente, pasos no-op).
                decimal ivaAplicado               = AplicarConcepto(cuota.ValorIva, cuota.PagadoIva);
                decimal ivaGastosCobranzaAplicado = 0m;
                decimal gastosCobranzaAplicado    = 0m;
                decimal avalAplicado              = AplicarConcepto(cuota.ValorAval, cuota.PagadoAval);
                decimal adminAplicado             = AplicarConcepto(cuota.ValorAdmin, cuota.PagadoAdmin);
                decimal interesAplicado           = AplicarConcepto(cuota.ValorInteres, cuota.PagadoInteres);
                decimal capitalAplicado           = AplicarConcepto(cuota.ValorCapital, cuota.PagadoCapital);

                cuota.PagadoIva               += ivaAplicado;
                cuota.PagadoIvaGastosCobranza += ivaGastosCobranzaAplicado;
                cuota.PagadoGastosCobranza    += gastosCobranzaAplicado;
                cuota.PagadoAval              += avalAplicado;
                cuota.PagadoAdmin             += adminAplicado;
                cuota.PagadoInteres           += interesAplicado;
                cuota.PagadoCapital           += capitalAplicado;
                cuota.SaldoCuota              -= aplicadoCuota;
                cuota.UpdatedAt                = now;

                if (cuota.SaldoCuota <= 0)
                {
                    cuota.SaldoCuota = 0;
                    cuota.Estado     = "PAGADA";
                    cuota.FechaPago  = now;
                }
                else
                {
                    cuota.Estado = "PARCIAL";
                }

                totalCapital += capitalAplicado;
                totalInteres += interesAplicado;
                totalAval    += avalAplicado;
                totalAdmin   += adminAplicado;
                totalIva     += ivaAplicado;

                detalles.Add(new CarteraPagoDetalle
                {
                    IdCuota                        = cuota.IdCuota,
                    ValorCapital                   = capitalAplicado,
                    ValorInteres                   = interesAplicado,
                    ValorAval                      = avalAplicado,
                    ValorAdmin                     = adminAplicado,
                    ValorIva                       = ivaAplicado,
                    ValorTotal                     = aplicadoCuota,
                    ValorAplicadoAdmin             = adminAplicado,
                    ValorAplicadoIva               = ivaAplicado,
                    ValorAplicadoGastosCobranza    = gastosCobranzaAplicado,
                    ValorAplicadoIvaGastosCobranza = ivaGastosCobranzaAplicado,
                    CreatedAt                      = now,
                });

                cuotasAfectadas.Add(new CuotaAfectadaDto(
                    IdCuota:           cuota.IdCuota,
                    NumeroCuota:       cuota.NumeroCuota,
                    CapitalPagado:     capitalAplicado,
                    InteresPagado:     interesAplicado,
                    AvalPagado:        avalAplicado,
                    AdminPagado:       adminAplicado,
                    IvaPagado:         ivaAplicado,
                    ValorPagado:       aplicadoCuota,
                    SaldoCuotaDespues: cuota.SaldoCuota,
                    Estado:            cuota.Estado));

                montoRestante -= aplicadoCuota;
            }

            var ledgerTx = new LedgerTransaccion
            {
                IdUnidadNegocio  = IdUnidadNegocio,
                TipoTransaccion  = "CARTERA_PAGO_CUOTA_WALLET",
                ReferenciaTipo   = "cartera_utilizaciones",
                ReferenciaId     = utilizacion.IdUtilizacion,
                Descripcion      = $"Pago cartera ordinaria crédito #{utilizacion.IdUtilizacion} usuario #{idUsuario}",
                ValorTotal       = req.ValorPago,
                Estado           = "REGISTRADA",
                CreadoPor        = idUsuario,
                FechaTransaccion = now,
            };
            db.LedgerTransacciones.Add(ledgerTx);
            await db.SaveChangesAsync();

            var movimientos = new List<LedgerMovimiento>
            {
                new() {
                    IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                    IdCuenta       = (await GetCuentaLedgerAsync(CodObligacionWallet)).IdCuenta,
                    Naturaleza     = "D",
                    Valor          = req.ValorPago,
                    Concepto       = "CARTERA_PAGO_CUOTA",
                    ReferenciaTipo = "cartera_utilizaciones",
                    ReferenciaId   = utilizacion.IdUtilizacion,
                    Descripcion    = $"Pago cartera ordinaria crédito #{utilizacion.IdUtilizacion} — total.",
                    FechaMovimiento = now,
                },
            };

            async Task AgregarCredito(string codigo, decimal valor, string concepto, string descripcion)
            {
                if (valor <= 0) return;
                var cuenta = await GetCuentaLedgerAsync(codigo);
                movimientos.Add(new LedgerMovimiento
                {
                    IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                    IdCuenta       = cuenta.IdCuenta,
                    Naturaleza     = "C",
                    Valor          = valor,
                    Concepto       = concepto,
                    ReferenciaTipo = "cartera_utilizaciones",
                    ReferenciaId   = utilizacion.IdUtilizacion,
                    Descripcion    = descripcion,
                    FechaMovimiento = now,
                });
            }

            await AgregarCredito(CodCarteraOrdinaria, totalCapital, "CARTERA_PAGO_CAPITAL", "Abono a capital cartera ordinaria.");
            await AgregarCredito(CodIngresoInteres,   totalInteres, "CARTERA_PAGO_INTERES", "Interés cartera ordinaria pagado.");
            await AgregarCredito(CodIngresoAval,      totalAval,    "CARTERA_PAGO_AVAL",    "Aval cartera ordinaria pagado.");
            await AgregarCredito(CodIngresoAdmin,     totalAdmin,   "CARTERA_PAGO_ADMIN",   "Administración cartera ordinaria pagada.");
            await AgregarCredito(CodIvaCarteraPagar,  totalIva,     "CARTERA_PAGO_IVA",     "IVA cartera ordinaria pagado.");

            db.LedgerMovimientos.AddRange(movimientos);

            var cupoUsadoAntes      = cupo.CupoUsado;
            var cupoDisponibleAntes = cupo.CupoAprobado - cupo.CupoUsado;
            // El capital pagado nunca debería exceder el cupo_usado registrado — si ocurre,
            // es una inconsistencia real de datos (no un caso normal a esconder con un clamp).
            if (totalCapital > cupo.CupoUsado)
                throw new InvalidOperationException(
                    $"Inconsistencia de cupo: capital pagado ({totalCapital:N0}) supera el cupo usado registrado ({cupo.CupoUsado:N0}).");
            cupo.CupoUsado = cupo.CupoUsado - totalCapital;
            cupo.UpdatedAt = now;
            var cupoUsadoDespues      = cupo.CupoUsado;
            var cupoDisponibleDespues = cupo.CupoAprobado - cupo.CupoUsado;

            var saldoAntes = saldo.SaldoDisponible;
            saldo.SaldoDisponible   -= req.ValorPago;
            saldo.FechaActualizacion = now;
            var saldoDespues = saldo.SaldoDisponible;

            db.WalletMovimientos.Add(new WalletMovimiento
            {
                IdWallet            = cupo.IdWallet,
                IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                TipoMovimiento      = "CARTERA_PAGO_CUOTA",
                Naturaleza          = "D",
                Valor               = req.ValorPago,
                SaldoAntes          = saldoAntes,
                SaldoDespues        = saldoDespues,
                Descripcion         = $"Pago cartera ordinaria crédito {utilizacion.IdUtilizacion}",
                ReferenciaTipo      = "cartera_utilizaciones",
                ReferenciaId        = utilizacion.IdUtilizacion,
                Estado              = "APLICADO",
                CreadoPor           = idUsuario,
                FechaMovimiento     = now,
            });

            bool quedanPendientes = cuotas.Any(c => c.Estado == "PENDIENTE" || c.Estado == "PARCIAL");
            if (!quedanPendientes)
            {
                utilizacion.Estado    = "PAGADA";
                utilizacion.UpdatedAt = now;
            }

            var pago = new CarteraPago
            {
                IdUtilizacion         = utilizacion.IdUtilizacion,
                IdUsuario             = idUsuario,
                IdWallet              = cupo.IdWallet,
                ValorPago             = req.ValorPago,
                FechaPago             = now,
                TipoPago              = "CUOTA_NORMAL",
                Estado                = "REGISTRADO",
                CreatedAt             = now,
                CreatedByUsuario      = idUsuario,
                IdTransaccionLedger   = ledgerTx.IdTransaccionLedger,
                SaldoWalletAntes      = saldoAntes,
                SaldoWalletDespues    = saldoDespues,
                CupoUsadoAntes        = cupoUsadoAntes,
                CupoUsadoDespues      = cupoUsadoDespues,
                CupoDisponibleAntes   = cupoDisponibleAntes,
                CupoDisponibleDespues = cupoDisponibleDespues,
                MetodoPago            = "WALLET",
                PinValidadoQa         = true,
            };
            db.CarteraPagos.Add(pago);
            await db.SaveChangesAsync();

            foreach (var d in detalles) d.IdPago = pago.IdPago;
            db.CarteraPagosDetalle.AddRange(detalles);
            await db.SaveChangesAsync();

            var totalD = movimientos.Where(m => m.Naturaleza == "D").Sum(m => m.Valor);
            var totalC = movimientos.Where(m => m.Naturaleza == "C").Sum(m => m.Valor);
            if (totalD != totalC)
                throw new InvalidOperationException($"Ledger desbalanceado: DR={totalD} CR={totalC}.");

            var resultado = new PagoCuotaResultDto(
                IdPago:                pago.IdPago,
                IdTransaccionLedger:   ledgerTx.IdTransaccionLedger,
                ValorPago:             req.ValorPago,
                SaldoWalletAntes:      saldoAntes,
                SaldoWalletDespues:    saldoDespues,
                CupoUsadoAntes:        cupoUsadoAntes,
                CupoUsadoDespues:      cupoUsadoDespues,
                CupoDisponibleAntes:   cupoDisponibleAntes,
                CupoDisponibleDespues: cupoDisponibleDespues,
                CapitalPagado:         totalCapital,
                InteresesPagados:      totalInteres,
                AvalPagado:            totalAval,
                AdminPagado:           totalAdmin,
                IvaPagado:             totalIva,
                CuotasAfectadas:       cuotasAfectadas);

            // All affected cuotas before the last one are fully paid; only the
            // final cuota can be partial. Store that historical balance/state,
            // never reconstruct a past receipt from today's mutable cuota saldo.
            var ultima = cuotasAfectadas.Last();
            var snapshot = new PagoCuotaReplay(1, pago.IdPago, ultima.IdCuota, ultima.SaldoCuotaDespues, ultima.Estado);
            var replayJson = System.Text.Json.JsonSerializer.Serialize(snapshot);
            if (replayJson.Length > 1000) throw new InvalidOperationException("No pudimos conservar el comprobante del pago.");
            IdempotencyStore.MarcarCompletada(idem, 200, pago.IdPago, ledgerTx.IdTransaccionLedger, replayJson);
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return new(resultado, Replayed: false);
        }
        catch
        {
            if (!rolledBack) await tx.RollbackAsync();
            throw;
        }
    }

    // Owner-scoped, read-only recovery. Missing/uncommitted rows are not an
    // authorization to post a fresh operation. The client retains its GUID.
    public async Task<PagoCuotaResultDto?> ObtenerIntentoPagoCuotaAsync(long idUsuario, Guid key)
    {
        if (key == Guid.Empty) throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");
        var row = await db.WalletIdempotencias.AsNoTracking().SingleOrDefaultAsync(i => i.IdUsuario == idUsuario
            && i.Endpoint == IdempotencyEndpoints.CarteraPagoCuotaWallet && i.IdempotencyKey == key);
        if (row is null || row.Estado != "COMPLETADA") return null;
        try
        {
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<PagoCuotaReplay>(row.RespuestaDataJson ?? "null");
            if (snapshot is null || snapshot.IdPago != row.IdRecurso) throw new InvalidOperationException();
            var pago = await ReconstruirPagoCuotaAsync(idUsuario, snapshot);
            if (pago.IdTransaccionLedger != row.IdTransaccionLedger) throw new InvalidOperationException();
            return pago;
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        { throw new IdempotencyUnavailableException("No pudimos recuperar el comprobante del pago. Conserva la misma solicitud."); }
    }

    private sealed record PagoCuotaReplay(int Version, long IdPago, long IdUltimaCuota, decimal SaldoUltimaCuota, string EstadoUltimaCuota);

    private async Task<PagoCuotaResultDto> ReconstruirPagoCuotaAsync(long idUsuario, PagoCuotaReplay snapshot)
    {
        if (snapshot.Version != 1 || snapshot.IdPago <= 0 || snapshot.IdUltimaCuota <= 0 || snapshot.SaldoUltimaCuota < 0
            || snapshot.EstadoUltimaCuota != (snapshot.SaldoUltimaCuota == 0 ? "PAGADA" : "PARCIAL"))
            throw new InvalidOperationException("Comprobante no reconocido.");
        var p = await db.CarteraPagos.AsNoTracking().SingleOrDefaultAsync(x => x.IdPago == snapshot.IdPago && x.IdUsuario == idUsuario);
        if (p is null || p.SaldoWalletAntes is null || p.SaldoWalletDespues is null || p.CupoUsadoAntes is null
            || p.CupoUsadoDespues is null || p.CupoDisponibleAntes is null || p.CupoDisponibleDespues is null)
            throw new InvalidOperationException("Comprobante incompleto.");
        var detalles = await (from d in db.CarteraPagosDetalle.AsNoTracking()
                              join c in db.CarteraCuotas.AsNoTracking() on d.IdCuota equals c.IdCuota
                              where d.IdPago == p.IdPago && c.IdUtilizacion == p.IdUtilizacion
                              orderby c.NumeroCuota
                              select new { d, c.NumeroCuota }).ToListAsync();
        if (detalles.Count == 0 || detalles[^1].d.IdCuota != snapshot.IdUltimaCuota
            || detalles.Sum(x => x.d.ValorTotal) != p.ValorPago)
            throw new InvalidOperationException("Detalle del comprobante incompleto.");
        var afectadas = detalles.Select(x => new CuotaAfectadaDto(x.d.IdCuota, x.NumeroCuota,
            x.d.ValorCapital, x.d.ValorInteres, x.d.ValorAval, x.d.ValorAdmin, x.d.ValorIva, x.d.ValorTotal,
            x.d.IdCuota == snapshot.IdUltimaCuota ? snapshot.SaldoUltimaCuota : 0m,
            x.d.IdCuota == snapshot.IdUltimaCuota ? snapshot.EstadoUltimaCuota : "PAGADA")).ToList();
        return new(p.IdPago, p.IdTransaccionLedger, p.ValorPago, p.SaldoWalletAntes.Value, p.SaldoWalletDespues.Value,
            p.CupoUsadoAntes.Value, p.CupoUsadoDespues.Value, p.CupoDisponibleAntes.Value, p.CupoDisponibleDespues.Value,
            detalles.Sum(x => x.d.ValorCapital), detalles.Sum(x => x.d.ValorInteres), detalles.Sum(x => x.d.ValorAval),
            detalles.Sum(x => x.d.ValorAdmin), detalles.Sum(x => x.d.ValorIva), afectadas);
    }

    private sealed record PinCarteraValidado(long IdPin, string Hash, byte? Longitud)
    { public override string ToString() => "PIN proof omitted"; }

    private async Task<PinCarteraValidado> VerificarPinParaCarteraAsync(long idUsuario, string? valor)
    {
        if (db.Database.CurrentTransaction is not null)
            throw new InvalidOperationException("La verificación del PIN requiere su propia confirmación.");
        var antes = await db.PinesTransaccionales.AsNoTracking().Where(p => p.IdUsuario == idUsuario)
            .Select(p => new PinCarteraValidado(p.IdPin, p.PinHash, p.LongitudPin)).SingleOrDefaultAsync();
        var verificado = await new PinTransaccionalService(db).VerificarAsync(idUsuario, valor);
        if (verificado.Resultado != ResultadoPin.Correcto) throw new CarteraPinException(verificado);
        return antes ?? throw new CarteraPinException(new(ResultadoPin.CambiadoConcurrentemente));
    }

    private async Task BloquearPinParaCarteraAsync(long idUsuario, PinCarteraValidado proof)
    {
        var pin = await db.PinesTransaccionales
            .FromSqlInterpolated($"SELECT * FROM pin_transaccional WITH (UPDLOCK, ROWLOCK) WHERE id_usuario = {idUsuario}")
            .AsNoTracking().SingleOrDefaultAsync();
        if (pin is null || pin.Estado != EstadosPin.Activo)
            throw new CarteraPinException(new(ResultadoPin.NoConfigurado));
        if (pin.Bloqueado) throw new CarteraPinException(new(ResultadoPin.Bloqueado));
        if (pin.IdPin != proof.IdPin || pin.PinHash != proof.Hash || pin.LongitudPin != proof.Longitud)
            throw new CarteraPinException(new(ResultadoPin.CambiadoConcurrentemente));
    }

    // ── Compra QR con Cupo Ordinario ─────────────────────────────────────
    public async Task<IdempotentOperationResult<PagarQrConCupoResultDto>> PagarQrConCupoAsync(PagarQrConCupoRequest req, long idUsuario, Guid idempotencyKey)
    {
        req = req with { QrCode = req.QrCode?.Trim() ?? "", Frecuencia = req.Frecuencia?.Trim().ToUpperInvariant() ?? "" };
        if (idempotencyKey == Guid.Empty) throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");
        if (req.QrCode.Length == 0) throw new ArgumentException("El código QR es requerido.");
        if (req.ValorCompra <= 0)
            throw new ArgumentException("El valor de la compra debe ser mayor a cero");
        const string endpoint = IdempotencyEndpoints.CarteraCompraQrCupo;
        var hash = IdempotencyHashHelper.ComputeCompraQrCupoHash(idUsuario, req.QrCode, req.ValorCompra, req.PlazoMeses, req.Frecuencia);
        var pin = await VerificarPinParaCarteraAsync(idUsuario, req.Pin);

        await using var tx = exposicion is null ? await db.Database.BeginTransactionAsync() : await exposicion.ComenzarAsync();
        var rolledBack = false;
        try
        {
            var idem = IdempotencyStore.NuevaReserva(idUsuario, endpoint, idempotencyKey, hash);
            idem.FechaExpiracion = new DateTime(9999, 12, 31, 23, 59, 59, 999, DateTimeKind.Utc);
            db.WalletIdempotencias.Add(idem);
            try { await db.SaveChangesAsync(); }
            catch (Exception ex) when (SqlExceptionHelper.IsUniqueViolation(ex))
            {
                await tx.RollbackAsync(); rolledBack = true; db.ChangeTracker.Clear();
                await ValidarHashReplayOriginacionAsync(idUsuario, endpoint, idempotencyKey, hash);
                return new(await ObtenerIntentoCompraQrCupoAsync(idUsuario, idempotencyKey)
                    ?? throw new IdempotencyUnavailableException("No pudimos recuperar la compra. Conserva la misma solicitud."), true);
            }
            await BloquearPinParaCarteraAsync(idUsuario, pin);
            // Resolución QR → comercio → tienda: misma consulta que PagoQrService.PagarQrAsync,
            // sin modificarla, para no divergir del flujo de pago con Wallet ya existente.
            var qr = await db.QrComercios.FirstOrDefaultAsync(q => q.CodigoQr == req.QrCode && q.Estado == "ACTIVO")
                ?? throw new InvalidOperationException("El QR no existe o no está activo.");

            var comercio = await db.Comercios.FirstOrDefaultAsync(c => c.IdComercio == qr.IdComercio && c.Estado == "ACTIVO")
                ?? throw new InvalidOperationException("El comercio no existe o no está activo.");

            var tienda = await db.ComercioTiendas.FirstOrDefaultAsync(t => t.IdTienda == qr.IdTienda && t.Estado == "ACTIVO")
                ?? throw new InvalidOperationException("La tienda no existe o no está activa.");

            var param = await GetParametroValidadoAsync(
                new SimularUtilizacionRequest("COMPRA_COMERCIO", req.ValorCompra, req.PlazoMeses, req.Frecuencia));

            // Lock pesimista sobre el cupo del usuario — mismo patrón que ConfirmarAvanceWalletAsync
            // y PagarCuotaWalletAsync: serializa compras concurrentes contra el mismo cupo.
            var cupo = await db.CarteraCuposOrdinarios
                .FromSqlInterpolated($"SELECT * FROM cartera_cupos_ordinarios WITH (UPDLOCK, ROWLOCK) WHERE id_usuario = {idUsuario}")
                .FirstOrDefaultAsync()
                ?? throw new KeyNotFoundException("No tienes un cupo ordinario asignado");
            await db.Entry(cupo).ReloadAsync();
            if (cupo.Estado != "ACTIVO")
                throw new InvalidOperationException("Tu cupo ordinario no está activo");
            if (cupo.FechaVencimiento.HasValue && cupo.FechaVencimiento.Value < DateTime.UtcNow)
                throw new InvalidOperationException("Tu cupo ordinario está vencido");

            decimal cupoDisponible = cupo.CupoAprobado - cupo.CupoUsado;
            if (req.ValorCompra > cupoDisponible)
                throw new InvalidOperationException($"El valor de la compra supera tu cupo disponible ({cupoDisponible:N0})");

            var (frecuencia, n, cuotasSimuladas, sumInteres, totalAval, totalAdmin, totalIva, valorCuota, valorTotalPagar) =
                CalcularAmortizacion(param, req.ValorCompra, req.PlazoMeses, req.Frecuencia);

            // Aliado (si el comercio lo es) — mismo criterio que TryRegistrarDisponibilidadAsync,
            // para poblar IdComercioAliado en la utilización de forma consistente.
            var aliado = await db.ComerciosAliados
                .FirstOrDefaultAsync(a => a.IdComercioExistente == comercio.IdComercio && a.Estado == "ACTIVO");

            var now = DateTime.UtcNow;

            // Venta QR — misma forma que el pago con Wallet (Estado="CONTINGENCIA", comisión/IVA en
            // 0), salvo que no hay débito de Wallet: IdWalletUsuario apunta a la wallet real del
            // usuario solo por trazabilidad/auditoría (es NOT NULL en el modelo existente).
            var venta = new VentaQr
            {
                IdUnidadNegocio   = comercio.IdUnidadNegocio,
                IdComercio        = comercio.IdComercio,
                IdTienda          = tienda.IdTienda,
                IdQr              = qr.IdQr,
                IdWalletUsuario   = cupo.IdWallet,
                ValorBruto        = req.ValorCompra,
                ValorComision     = 0,
                ValorIvaComision  = 0,
                ValorNetoComercio = req.ValorCompra,
                Estado            = "CONTINGENCIA",
                Referencia        = req.QrCode,
                Descripcion       = "Compra QR financiada con Cupo Ordinario.",
                FechaVenta        = now,
            };
            db.VentasQr.Add(venta);
            await db.SaveChangesAsync();

            var ledgerTx = new LedgerTransaccion
            {
                IdUnidadNegocio  = comercio.IdUnidadNegocio,
                TipoTransaccion  = "COMPRA_QR_CUPO_ORDINARIO",
                ReferenciaTipo   = "ventas_qr",
                ReferenciaId     = venta.IdVentaQr,
                Descripcion      = $"Compra QR #{venta.IdVentaQr} financiada con cupo ordinario, usuario #{idUsuario}",
                ValorTotal       = req.ValorCompra,
                Estado           = "REGISTRADA",
                CreadoPor        = idUsuario,
                FechaTransaccion = now,
            };
            db.LedgerTransacciones.Add(ledgerTx);
            await db.SaveChangesAsync();

            var cuentaCartera      = await GetCuentaLedgerAsync(CodCarteraCompraComercio);
            var cuentaContingencia = await GetCuentaLedgerAsync(CodContingenciaQr);

            var movimientos = new List<LedgerMovimiento>
            {
                new() {
                    IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                    IdCuenta       = cuentaCartera.IdCuenta,
                    Naturaleza     = "D",
                    Valor          = req.ValorCompra,
                    Concepto       = "COMPRA_QR_CUPO",
                    ReferenciaTipo = "ventas_qr",
                    ReferenciaId   = venta.IdVentaQr,
                    Descripcion    = "Cartera ordinaria — compra en comercio por cobrar.",
                    FechaMovimiento = now,
                },
                new() {
                    IdTransaccionLedger = ledgerTx.IdTransaccionLedger,
                    IdCuenta       = cuentaContingencia.IdCuenta,
                    Naturaleza     = "C",
                    Valor          = req.ValorCompra,
                    Concepto       = "COMPRA_QR_CUPO",
                    ReferenciaTipo = "ventas_qr",
                    ReferenciaId   = venta.IdVentaQr,
                    Descripcion    = "Contingencia comercio por compra QR financiada con cupo.",
                    FechaMovimiento = now,
                },
            };
            db.LedgerMovimientos.AddRange(movimientos);

            var utilizacion = new CarteraUtilizacion
            {
                IdCupo               = cupo.IdCupo,
                IdUsuario            = idUsuario,
                IdWallet             = cupo.IdWallet,
                TipoUtilizacion      = "COMPRA_COMERCIO",
                IdComercioAliado     = aliado?.IdComercioAliado,
                IdVentaQr            = venta.IdVentaQr,
                ValorCapital         = req.ValorCompra,
                TasaEmv              = param.TasaEmv,
                PorcAval             = param.PorcAval,
                PorcAdmin            = param.PorcAdmin,
                AplicaIva            = param.AplicaIva,
                PorcIva              = param.PorcIva,
                PlazoMeses           = req.PlazoMeses,
                Frecuencia           = frecuencia,
                TotalCuotas          = n,
                ValorCuota           = valorCuota,
                ValorTotalAval       = totalAval,
                ValorTotalAdmin      = totalAdmin,
                ValorTotalIva        = totalIva,
                ValorTotalIntereses  = sumInteres,
                ValorTotalPagar      = valorTotalPagar,
                Estado               = "DESEMBOLSADO",
                FechaSolicitud       = now,
                FechaDesembolso      = now,
                CreatedAt            = now,
                CreatedByUsuario     = idUsuario,
            };
            db.CarteraUtilizaciones.Add(utilizacion);
            await db.SaveChangesAsync();

            var cuotas = cuotasSimuladas.Select(c => new CarteraCuota
            {
                IdUtilizacion        = utilizacion.IdUtilizacion,
                NumeroCuota          = c.NumeroCuota,
                FechaVencimiento     = DateOnly.Parse(c.FechaVencimiento),
                ValorCapital         = c.ValorCapital,
                ValorInteres         = c.ValorInteres,
                ValorAval            = c.ValorAval,
                ValorAdmin           = c.ValorAdmin,
                ValorIva             = c.ValorIva,
                ValorTotal           = c.ValorTotal,
                SaldoCapitalAntes    = c.SaldoCapitalAntes,
                SaldoCapitalDespues  = c.SaldoCapitalDespues,
                SaldoCuota           = c.ValorTotal,
                Estado               = "PENDIENTE",
                CreatedAt            = now,
            }).ToList();
            db.CarteraCuotas.AddRange(cuotas);

            venta.IdTransaccionLedger  = ledgerTx.IdTransaccionLedger;

            cupo.CupoUsado = cupo.CupoUsado + req.ValorCompra;
            cupo.UpdatedAt = now;

            await db.SaveChangesAsync();

            // Disponibilidad del comercio aliado — reutiliza exactamente la misma lógica que el
            // pago QR con Wallet (idempotente, best-effort: un fallo aquí no revierte la compra).
            try
            {
                await pagoQrService.TryRegistrarDisponibilidadAsync(comercio, venta, now);
            }
            catch (Exception ex)
            {
                // best-effort — igual que PagoQrService.PagarQrAsync: un fallo aquí no revierte la compra.
                logger.LogWarning(ex,
                    "Venta QR #{IdVenta}: no se pudo registrar disponibilidad de comercio aliado (compra con cupo). La compra continúa.",
                    venta.IdVentaQr);
            }

            // TryRegistrarDisponibilidadAsync solo hace db.Add(...) internamente, sin guardar —
            // igual que en PagoQrService.PagarQrAsync, hace falta este SaveChangesAsync para que
            // las filas de disponibilidad/contexto realmente se persistan antes del commit.
            await db.SaveChangesAsync();

            var totalD = movimientos.Where(m => m.Naturaleza == "D").Sum(m => m.Valor);
            var totalC = movimientos.Where(m => m.Naturaleza == "C").Sum(m => m.Valor);
            if (totalD != totalC)
                throw new InvalidOperationException($"Ledger desbalanceado: DR={totalD} CR={totalC}.");

            var resultado = new PagarQrConCupoResultDto(
                IdUtilizacion:        utilizacion.IdUtilizacion,
                IdVentaQr:            venta.IdVentaQr,
                IdTransaccionLedger:  ledgerTx.IdTransaccionLedger,
                ValorCompra:          req.ValorCompra,
                NuevoCupoUsado:       cupo.CupoUsado,
                NuevoCupoDisponible:  cupo.CupoAprobado - cupo.CupoUsado,
                EstadoUtilizacion:    utilizacion.Estado,
                EstadoVentaQr:        venta.Estado,
                Cuotas:               cuotasSimuladas);
            IdempotencyStore.MarcarCompletada(idem, 200, utilizacion.IdUtilizacion, ledgerTx.IdTransaccionLedger,
                System.Text.Json.JsonSerializer.Serialize(new OriginacionReplay(1, utilizacion.IdUtilizacion,
                    ledgerTx.IdTransaccionLedger, venta.IdVentaQr, now, 0m, cupo.CupoUsado, cupo.CupoAprobado - cupo.CupoUsado)));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return new(resultado, false);
        }
        catch
        {
            if (!rolledBack) await tx.RollbackAsync();
            throw;
        }
    }

    // Compact durable receipts retain original balances and timestamp. The
    // schedule comes from immutable contractual cuota fields, never its paid
    // amounts, current saldo or current state. No PIN or customer PII is stored.
    private sealed record OriginacionReplay(int Version, long IdUtilizacion, long IdLedger, long? IdVenta,
        DateTime FechaDesembolso, decimal SaldoWallet, decimal CupoUsado, decimal CupoDisponible);
    private sealed record ReciboOriginacion(CarteraUtilizacion Utilizacion, OriginacionReplay Snapshot,
        List<CuotaSimuladaDto> Cuotas, VentaQr? Venta);

    private async Task ValidarHashReplayOriginacionAsync(long usuario, string endpoint, Guid key, byte[] hash)
    {
        try { _ = await IdempotencyStore.ResolverReplayAsync<System.Text.Json.JsonElement>(db, usuario, endpoint, key, hash); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException)
        { throw new IdempotencyUnavailableException("No pudimos recuperar el comprobante. Conserva la misma solicitud."); }
    }

    public async Task<ConfirmacionUtilizacionDto?> ObtenerIntentoAvanceWalletAsync(long usuario, Guid key)
    {
        var recibo = await LeerOriginacionAsync(usuario, key, false);
        return recibo is null ? null : new(recibo.Utilizacion.IdUtilizacion, "AVANCE_WALLET", recibo.Utilizacion.ValorCapital,
            "DESEMBOLSADO", recibo.Snapshot.FechaDesembolso, recibo.Snapshot.SaldoWallet, recibo.Snapshot.CupoDisponible, recibo.Cuotas);
    }

    public async Task<PagarQrConCupoResultDto?> ObtenerIntentoCompraQrCupoAsync(long usuario, Guid key)
    {
        var recibo = await LeerOriginacionAsync(usuario, key, true);
        return recibo is null ? null : new(recibo.Utilizacion.IdUtilizacion, recibo.Venta!.IdVentaQr, recibo.Snapshot.IdLedger,
            recibo.Utilizacion.ValorCapital, recibo.Snapshot.CupoUsado, recibo.Snapshot.CupoDisponible,
            "DESEMBOLSADO", "CONTINGENCIA", recibo.Cuotas);
    }

    private async Task<ReciboOriginacion?> LeerOriginacionAsync(long usuario, Guid key, bool qr)
    {
        if (key == Guid.Empty) throw new ArgumentException("Idempotency-Key debe ser un identificador válido.");
        var endpoint = qr ? IdempotencyEndpoints.CarteraCompraQrCupo : IdempotencyEndpoints.CarteraAvanceWallet;
        var row = await db.WalletIdempotencias.AsNoTracking().SingleOrDefaultAsync(i => i.IdUsuario == usuario
            && i.Endpoint == endpoint && i.IdempotencyKey == key);
        if (row is null || row.Estado != "COMPLETADA") return null;
        try
        {
            if (row.HttpStatus != 200 || row.FechaCompletado is null || row.IdTransaccionLedger is null)
                throw new InvalidOperationException();
            using var json = System.Text.Json.JsonDocument.Parse(row.RespuestaDataJson ?? "null");
            ConfirmacionUtilizacionDto? legado = null;
            OriginacionReplay? snapshot;
            if (json.RootElement.TryGetProperty("Version", out _))
                snapshot = json.RootElement.Deserialize<OriginacionReplay>();
            else if (!qr)
            {
                legado = json.RootElement.Deserialize<ConfirmacionUtilizacionDto>() ?? throw new InvalidOperationException();
                snapshot = new(1, legado.IdUtilizacion, row.IdTransaccionLedger.Value, null, legado.FechaDesembolso,
                    legado.NuevoSaldoWallet, 0m, legado.NuevoCupoDisponible);
            }
            else throw new InvalidOperationException();
            if (snapshot is null || snapshot.Version != 1 || snapshot.IdUtilizacion <= 0 || snapshot.IdLedger <= 0
                || snapshot.IdUtilizacion != row.IdRecurso || snapshot.IdLedger != row.IdTransaccionLedger
                || snapshot.SaldoWallet < 0 || snapshot.CupoUsado < 0 || snapshot.CupoDisponible < 0
                || snapshot.FechaDesembolso == default || qr != snapshot.IdVenta.HasValue)
                throw new InvalidOperationException();
            var u = await db.CarteraUtilizaciones.AsNoTracking().SingleOrDefaultAsync(x => x.IdUtilizacion == snapshot.IdUtilizacion
                && x.IdUsuario == usuario && x.TipoUtilizacion == (qr ? "COMPRA_COMERCIO" : "AVANCE_WALLET"));
            if (u is null || u.ValorCapital <= 0 || u.TotalCuotas <= 0 || !u.FechaDesembolso.HasValue
                || !await (from w in db.Wallets.AsNoTracking() join actor in db.Usuarios.AsNoTracking() on w.IdPersona equals (long?)actor.IdPersona
                           where actor.IdUsuario == usuario && w.IdWallet == u.IdWallet && w.TipoWallet == "PERSONA" select w.IdWallet).AnyAsync())
                throw new InvalidOperationException();
            var cuotas = await db.CarteraCuotas.AsNoTracking().Where(c => c.IdUtilizacion == u.IdUtilizacion)
                .OrderBy(c => c.NumeroCuota).Select(c => new CuotaSimuladaDto(c.NumeroCuota, c.FechaVencimiento.ToString("yyyy-MM-dd"),
                    c.ValorCapital, c.ValorInteres, c.ValorAval, c.ValorAdmin, c.ValorIva, c.ValorTotal,
                    c.SaldoCapitalAntes, c.SaldoCapitalDespues)).ToListAsync();
            if (cuotas.Count != u.TotalCuotas || !cuotas.Select(c => c.NumeroCuota).SequenceEqual(Enumerable.Range(1, u.TotalCuotas))
                || cuotas.Sum(c => c.ValorTotal) != u.ValorTotalPagar)
                throw new InvalidOperationException();
            VentaQr? venta = null;
            byte[] hash;
            if (qr)
            {
                venta = await db.VentasQr.AsNoTracking().SingleOrDefaultAsync(v => v.IdVentaQr == snapshot.IdVenta
                    && v.IdVentaQr == u.IdVentaQr && v.IdWalletUsuario == u.IdWallet && v.IdTransaccionLedger == snapshot.IdLedger
                    && v.ValorBruto == u.ValorCapital);
                if (venta is null || snapshot.CupoUsado < u.ValorCapital || string.IsNullOrWhiteSpace(venta.Referencia))
                    throw new InvalidOperationException();
                hash = IdempotencyHashHelper.ComputeCompraQrCupoHash(usuario, venta.Referencia, u.ValorCapital, u.PlazoMeses, u.Frecuencia);
            }
            else
            {
                hash = IdempotencyHashHelper.ComputeAvanceWalletHash(usuario, u.TipoUtilizacion, u.ValorCapital, u.PlazoMeses, u.Frecuencia);
                if (!await db.WalletMovimientos.AsNoTracking().AnyAsync(m => m.IdWallet == u.IdWallet && m.IdTransaccionLedger == snapshot.IdLedger
                    && m.TipoMovimiento == "CARTERA_AVANCE_WALLET" && m.Naturaleza == "C" && m.Valor == u.ValorCapital
                    && m.CreadoPor == usuario && m.Estado == "APLICADO" && m.SaldoDespues == snapshot.SaldoWallet))
                    throw new InvalidOperationException();
            }
            if (!System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(hash, row.RequestHash)
                || !await db.LedgerTransacciones.AsNoTracking().AnyAsync(t => t.IdTransaccionLedger == snapshot.IdLedger && t.CreadoPor == usuario
                    && t.TipoTransaccion == (qr ? "COMPRA_QR_CUPO_ORDINARIO" : "CARTERA_AVANCE_WALLET_DESEMBOLSO")
                    && t.ReferenciaTipo == (qr ? "ventas_qr" : "cartera_utilizaciones")
                    && t.ReferenciaId == (qr ? snapshot.IdVenta : snapshot.IdUtilizacion) && t.ValorTotal == u.ValorCapital && t.Estado == "REGISTRADA"))
                throw new InvalidOperationException();
            var asientos = await db.LedgerMovimientos.AsNoTracking().Where(m => m.IdTransaccionLedger == snapshot.IdLedger).ToListAsync();
            if (asientos.Any(m => m.Valor <= 0 || m.Naturaleza is not ("D" or "C"))
                || asientos.Where(m => m.Naturaleza == "D").Sum(m => m.Valor) != u.ValorCapital
                || asientos.Where(m => m.Naturaleza == "C").Sum(m => m.Valor) != u.ValorCapital)
                throw new InvalidOperationException();
            if (legado is not null)
            {
                var esperado = new ConfirmacionUtilizacionDto(u.IdUtilizacion, "AVANCE_WALLET", u.ValorCapital, "DESEMBOLSADO",
                    snapshot.FechaDesembolso, snapshot.SaldoWallet, snapshot.CupoDisponible, cuotas);
                if ((legado with { Cuotas = cuotas }) != esperado || !legado.Cuotas.SequenceEqual(cuotas)) throw new InvalidOperationException();
            }
            return new(u, snapshot, cuotas, venta);
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException)
        { throw new IdempotencyUnavailableException("No pudimos recuperar el comprobante. Conserva la misma solicitud."); }
    }

    // ── Originación de cupo — creación segura de la solicitud (PRE-CALL) ─
    // ETAPA 3: sólo crea la solicitud inicial (estado RECIBIDA / decisión
    // PENDIENTE) y su primer intento en estado PRE-CALL (resultado_tecnico
    // NULL). NO llama a ningún proveedor (DataCrédito/MiDecisor), NO evalúa
    // elegibilidad, NO calcula edad, NO materializa cupo. El snapshot de
    // política que se persiste es sólo auditoría histórica — ninguna de sus
    // columnas se compara aquí contra datos del usuario.
    //
    // El controller (etapa posterior) resolverá idUsuario desde el JWT, la
    // Idempotency-Key desde el header HTTP y el correlationId según la
    // convención del proyecto, y los pasará como argumentos.
    public async Task<SolicitudCupoResponse> CrearSolicitudCupoAsync(
        long idUsuario,
        Guid idempotencyKey,
        string correlationId)
    {
        if (idempotencyKey == Guid.Empty)
            throw new ArgumentException("Idempotency-Key inválido");
        if (string.IsNullOrWhiteSpace(correlationId))
            throw new ArgumentException("correlationId requerido");

        var now = DateTime.UtcNow;

        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            // ── Sección crítica: serializa la creación de solicitud para este
            // usuario (mismo patrón que KycService — AppLock adquirido dentro de
            // la transacción, antes de cualquier otra consulta de la sección).
            // El AppLock es por idUsuario; la unicidad GLOBAL de la
            // Idempotency-Key y la de "una solicitud activa por usuario" siguen
            // garantizadas por los índices UNIQUE de la migración 035 (backstop
            // definitivo — ver catch de IsUniqueViolation más abajo).
            var claveLock = $"XPAY:CARTERA_SOLICITUD_CUPO:{idUsuario}";
            ValidarResultadoLockSolicitudCupo(await AppLockHelper.AdquirirAsync(db, claveLock));

            // ── Replay de Idempotency-Key ──────────────────────────────────
            // La key vive en el intento. Si ya existe un intento con esta key,
            // esta solicitud ya se creó: se devuelve la solicitud asociada sin
            // crear nada nuevo. Releído dentro del lock, nunca desde una lectura
            // previa.
            var intentoPrevio = await db.CarteraSolicitudCupoIntentos
                .FirstOrDefaultAsync(i => i.IdempotencyKey == idempotencyKey);
            if (intentoPrevio is not null)
            {
                var solicitudPrevia = await db.CarteraSolicitudesCupo
                    .FirstOrDefaultAsync(s => s.IdSolicitud == intentoPrevio.IdSolicitud)
                    ?? throw new InvalidOperationException("Intento de solicitud sin solicitud asociada — inconsistencia de datos.");
                // Sólo es replay válido si la Idempotency-Key pertenece a ESTE
                // usuario (el request no tiene parámetros funcionales). Si no,
                // es conflicto y no se expone ningún dato de la solicitud previa.
                var respuestaReplay = ReplayValidadoOConflicto(solicitudPrevia, idUsuario);
                await tx.CommitAsync();
                return respuestaReplay;
            }

            // El replay anterior sigue recuperando el resultado original.
            // Sólo una intención NUEVA se rechaza si ya existe un cupo, en
            // cualquier estado. El lock es el mismo de la materialización y
            // asignación, para no basarse en una ausencia leída en carrera.
            ValidarResultadoLockSolicitudCupo(await AppLockHelper.AdquirirAsync(db, $"XPAY:CARTERA_CUPO:{idUsuario}"));
            if (await db.CarteraCuposOrdinarios.AsNoTracking().AnyAsync(c => c.IdUsuario == idUsuario))
                throw new InvalidOperationException("Ya tienes un cupo ordinario registrado. Consulta su estado.");

            // ── Resolución de usuario y persona ────────────────────────────
            var usuario = await db.Usuarios
                .FirstOrDefaultAsync(u => u.IdUsuario == idUsuario)
                ?? throw new KeyNotFoundException("Usuario no encontrado");
            var persona = await db.Personas
                .FirstOrDefaultAsync(p => p.IdPersona == usuario.IdPersona)
                ?? throw new KeyNotFoundException("Persona asociada no encontrada");

            // ── Política activa (mismo criterio que GetPoliticaVigenteAsync) ─
            // XPAY-676B — sólo aporta id_politica_aplicada (FK de trazabilidad).
            // Sus valores NO gobiernan el motor y NO se copian como aplicados.
            var politica = await db.CarteraPoliticasCredito
                .Where(x => x.Estado == "ACTIVO")
                .OrderByDescending(x => x.VigenteDesde)
                .FirstOrDefaultAsync()
                ?? throw new InvalidOperationException("No hay una política de crédito activa");

            // ── Una solicitud activa por usuario ───────────────────────────
            var yaTieneActiva = await db.CarteraSolicitudesCupo
                .AnyAsync(s => s.IdUsuario == idUsuario && EstadosSolicitudActivos.Contains(s.EstadoSolicitud));
            if (yaTieneActiva)
                throw new InvalidOperationException("Ya tienes una solicitud de cupo en curso");

            // ── Política efectivamente aplicada (XPAY-676B) ────────────────
            // Misma fuente que usa CarteraDecisionEngine en la decisión.
            var politicaAplicada = CarteraPoliticaAplicada.Vigente();

            // ── Inserción atómica: solicitud + primer intento PRE-CALL ─────
            var solicitud = new CarteraSolicitudCupo
            {
                IdUsuario                      = idUsuario,
                IdPersona                      = persona.IdPersona,
                EstadoSolicitud                = CarteraSolicitudCupoEstados.Recibida,
                DecisionCrediticia             = CarteraDecisionCrediticia.Pendiente,
                MontoAprobado                  = null,
                CodigoMotivoDecision           = null,
                IdPoliticaAplicada             = politica.IdPolitica,
                ScoreDatacreditoMinimoAplicado = politicaAplicada.ScoreDatacreditoMinimo,
                CupoMinimoAplicado             = politicaAplicada.CupoMinimo,
                CupoMaximoAplicado             = politicaAplicada.CupoMaximo,
                EdadMinimaAplicada             = politicaAplicada.EdadMinimaElegible,
                EdadMaximaAplicada             = politicaAplicada.EdadMaximaElegible,
                EdadCalculadaAlMomento         = null,  // decisión 016 — no se calcula en PRE-CALL
                ScoreObservado                 = null,
                EstadoScore                    = null,
                ViabilidadObservada            = null,
                RatingRecaudosObservado        = null,
                MontoSugeridoObservado         = null,
                NumeroIntento                  = 1,
                IdCupoOrdinario                = null,
                CorrelationId                  = correlationId,
                FechaSolicitud                 = now,
                FechaDecision                  = null,
                FechaMaterializacionCupo       = null,
                FechaActualizacion             = now,
            };
            db.CarteraSolicitudesCupo.Add(solicitud);
            await db.SaveChangesAsync(); // genera IdSolicitud

            db.CarteraSolicitudCupoIntentos.Add(new CarteraSolicitudCupoIntento
            {
                IdSolicitud               = solicitud.IdSolicitud,
                NumeroIntento             = 1,
                IdempotencyKey            = idempotencyKey,
                FechaInicio               = now,
                FechaFin                  = null,
                ResultadoTecnico          = null,  // PRE-CALL — TX1 (etapa posterior) lo completa
                HttpStatusObservado       = null,
                ContentStatusObservado    = null,
                CorrelationId             = correlationId,
                EsIntentoConResultadoUtil = false,
            });
            await db.SaveChangesAsync();

            await tx.CommitAsync();
            return ToSolicitudResponse(solicitud);
        }
        catch (Exception ex) when (SqlExceptionHelper.IsUniqueViolation(ex))
        {
            // Carrera que el AppLock por idUsuario no cubre: otro request (p. ej.
            // de OTRO usuario) insertó primero un intento con la misma
            // Idempotency-Key global, o una solicitud activa del mismo usuario
            // ganó la carrera del índice filtrado. El índice UNIQUE de la BD es
            // el backstop definitivo; aquí se traduce a replay (si el intento
            // ganador es visible) o a conflicto de dominio.
            await tx.RollbackAsync();
            db.ChangeTracker.Clear();

            var intentoGanador = await db.CarteraSolicitudCupoIntentos
                .FirstOrDefaultAsync(i => i.IdempotencyKey == idempotencyKey);
            if (intentoGanador is not null)
            {
                var solicitudGanadora = await db.CarteraSolicitudesCupo
                    .FirstOrDefaultAsync(s => s.IdSolicitud == intentoGanador.IdSolicitud)
                    ?? throw new InvalidOperationException("Intento de solicitud sin solicitud asociada — inconsistencia de datos.");
                // Misma comprobación que el pre-check: ownership. Un usuario
                // distinto es conflicto, nunca replay.
                return ReplayValidadoOConflicto(solicitudGanadora, idUsuario);
            }
            // No hay intento con esta key → la violación fue del índice filtrado
            // de solicitud activa por usuario (u otra UNIQUE): conflicto de
            // solicitud activa, sin exponer datos.
            throw new InvalidOperationException("Ya tienes una solicitud de cupo en curso");
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
    }

    // Decide si una solicitud recuperada por Idempotency-Key puede devolverse
    // como replay. Reglas (ETAPA 3 — hardening 017):
    //   - debe pertenecer al MISMO usuario (ownership) — si no, la key se usó
    //     para otra solicitud: conflicto, sin exponer nada de la ajena;
    //   - XPAY-676B: el request no tiene parámetros funcionales (no hay monto),
    //     así que la misma key del mismo usuario identifica el mismo request.
    // El mensaje de conflicto nunca incluye idUsuario, IdSolicitud ni dato
    // personal de la solicitud previa.
    internal static SolicitudCupoResponse ReplayValidadoOConflicto(
        CarteraSolicitudCupo solicitudPrevia, long idUsuario)
    {
        if (solicitudPrevia.IdUsuario != idUsuario)
            throw new InvalidOperationException("Idempotency-Key ya utilizada para otra solicitud.");
        return ToSolicitudResponse(solicitudPrevia);
    }

    // Interpreta el código de retorno de sp_getapplock para la clave
    // XPAY:CARTERA_SOLICITUD_CUPO:{idUsuario}. Mismo criterio que
    // KycService.ValidarResultadoLockKycUsuario, pero traducido a las
    // convenciones de excepción de este service (InvalidOperationException →
    // 400 en el controller actual; cuando exista el endpoint de originación,
    // -1/-2/-3 debería mapearse a 409 con una excepción de concurrencia
    // dedicada). 0/1 = adquirido. Cualquier otro código = error técnico de la
    // llamada, se relanza sin tipar.
    private static void ValidarResultadoLockSolicitudCupo(int resultado)
    {
        switch (resultado)
        {
            case 0:
            case 1:
                return;
            case -1:
            case -2:
            case -3:
                throw new InvalidOperationException(
                    "Hay otra solicitud de cupo en proceso para este usuario. Intenta de nuevo en unos segundos.");
            default:
                throw new Exception($"sp_getapplock devolvió un código inesperado: {resultado}.");
        }
    }

    // Interpreta el código de retorno de sp_getapplock para la clave
    // XPAY:CARTERA_CUPO:{idUsuario} — compartida con
    // CarteraMaterializacionCupoStore (M2.4c). 0/1 = adquirido. -1/-2/-3 =
    // contención transitoria de otra asignación de cupo o de la materialización
    // TX2 del mismo usuario → CarteraCupoConcurrenteException, que el controller
    // mapea a 409 (misma convención que el AppLock de Caja/Cierre y el de KYC).
    // Cualquier otro código = error técnico de la llamada: se relanza sin tipar
    // (Exception plano) → 500 genérico, nunca una excepción de dominio.
    private static void ValidarResultadoLockCupo(int resultado)
    {
        switch (resultado)
        {
            case 0:
            case 1:
                return;
            case -1:
            case -2:
            case -3:
                throw new CarteraCupoConcurrenteException(
                    "Hay otra operación sobre el cupo de este usuario en curso. Intenta de nuevo en unos segundos.");
            default:
                throw new Exception($"sp_getapplock devolvió un código inesperado: {resultado}.");
        }
    }

    // ── Helpers de simulación/confirmación ──────────────────────────────
    private async Task<CarteraParametroUtilizacion> GetParametroValidadoAsync(SimularUtilizacionRequest req)
    {
        var param = await db.CarteraParametrosUtilizacion
            .FirstOrDefaultAsync(x => x.TipoUtilizacion == req.TipoUtilizacion && x.Estado == "ACTIVO")
            ?? throw new KeyNotFoundException($"No hay parámetros activos para {req.TipoUtilizacion}");

        if (req.ValorCapital < param.MontoMin || req.ValorCapital > param.MontoMax)
            throw new ArgumentException($"Monto fuera de rango [{param.MontoMin:N0} – {param.MontoMax:N0}]");
        if (req.PlazoMeses < param.PlazoMin || req.PlazoMeses > param.PlazoMax)
            throw new ArgumentException($"Plazo fuera de rango [{param.PlazoMin} – {param.PlazoMax}] meses");

        return param;
    }

    private static (string Frecuencia, int N, List<CuotaSimuladaDto> Cuotas, decimal SumInteres,
        decimal TotalAval, decimal TotalAdmin, decimal TotalIva, decimal ValorCuota, decimal ValorTotalPagar)
        CalcularAmortizacion(CarteraParametroUtilizacion param, decimal valorCapital, int plazoMeses, string frecuenciaReq)
    {
        var frecuencia = frecuenciaReq.ToUpperInvariant();
        // Total de cuotas: MENSUAL = plazo, QUINCENAL = plazo * 2
        int n = frecuencia == "QUINCENAL" ? plazoMeses * 2 : plazoMeses;
        // Tasa por periodo: EMV mensual; para quincenal dividir por 2 (approximación lineal simple)
        decimal tasaPeriodo = frecuencia == "QUINCENAL"
            ? param.TasaEmv / 2m / 100m
            : param.TasaEmv / 100m;

        // Cuota French: PV * (i*(1+i)^n) / ((1+i)^n - 1)
        double pv  = (double)valorCapital;
        double i   = (double)tasaPeriodo;
        double pot = Math.Pow(1 + i, n);
        double cuotaDouble = pv * (i * pot) / (pot - 1);
        decimal cuota = Math.Round((decimal)cuotaDouble, 0); // round to pesos

        // Distribuir aval/admin/IVA proporcional a capital en cada cuota
        decimal totalAval  = Math.Round(valorCapital * param.PorcAval  / 100m, 0);
        decimal totalAdmin = Math.Round(valorCapital * param.PorcAdmin / 100m, 0);
        decimal baseIva    = totalAval + totalAdmin;
        decimal totalIva   = param.AplicaIva ? Math.Round(baseIva * param.PorcIva / 100m, 0) : 0m;

        decimal avalPorCuota  = Math.Round(totalAval  / n, 0);
        decimal adminPorCuota = Math.Round(totalAdmin / n, 0);
        decimal ivaPorCuota   = Math.Round(totalIva   / n, 0);

        // Build amortization table
        var cuotas   = new List<CuotaSimuladaDto>();
        decimal saldo = valorCapital;
        decimal sumInteres = 0m;

        var fechaBase = DateOnly.FromDateTime(DateTime.Today);

        for (int k = 1; k <= n; k++)
        {
            // Interest for this period
            decimal interes = Math.Round(saldo * tasaPeriodo, 0);
            decimal capitalCuota;

            if (k < n)
            {
                capitalCuota = cuota - interes;
            }
            else
            {
                // last cuota: absorbs rounding difference
                capitalCuota = saldo;
                interes      = cuota - capitalCuota;
                if (interes < 0) { capitalCuota = cuota; interes = 0; }
            }

            // Adjust last period rounding for aval/admin/iva
            decimal avalK  = (k == n) ? totalAval  - avalPorCuota  * (n - 1) : avalPorCuota;
            decimal adminK = (k == n) ? totalAdmin - adminPorCuota * (n - 1) : adminPorCuota;
            decimal ivaK   = (k == n) ? totalIva   - ivaPorCuota   * (n - 1) : ivaPorCuota;

            decimal saldoAntes    = saldo;
            decimal saldoDespues  = saldo - capitalCuota;
            decimal valorTotalCuota = capitalCuota + interes + avalK + adminK + ivaK;

            // Date: MENSUAL +k months, QUINCENAL +k*15 days from base
            DateOnly fecha = frecuencia == "QUINCENAL"
                ? fechaBase.AddDays(k * 15)
                : fechaBase.AddMonths(k);

            cuotas.Add(new CuotaSimuladaDto(
                NumeroCuota:        k,
                FechaVencimiento:   fecha.ToString("yyyy-MM-dd"),
                ValorCapital:       capitalCuota,
                ValorInteres:       interes,
                ValorAval:          avalK,
                ValorAdmin:         adminK,
                ValorIva:           ivaK,
                ValorTotal:         valorTotalCuota,
                SaldoCapitalAntes:  saldoAntes,
                SaldoCapitalDespues: Math.Max(0, saldoDespues)));

            sumInteres += interes;
            saldo = Math.Max(0, saldoDespues);
        }

        decimal valorTotalPagar = valorCapital + sumInteres + totalAval + totalAdmin + totalIva;
        return (frecuencia, n, cuotas, sumInteres, totalAval, totalAdmin, totalIva, cuota, valorTotalPagar);
    }

    private async Task<LedgerCuenta> GetCuentaLedgerAsync(string codigo) =>
        await db.LedgerCuentas.FirstOrDefaultAsync(c => c.IdUnidadNegocio == IdUnidadNegocio && c.Codigo == codigo && c.Estado == "ACTIVA")
        ?? throw new InvalidOperationException($"Cuenta ledger {codigo} no encontrada o inactiva");

    // ── Helpers ────────────────────────────────────────────────────────
    private static ParametroUtilizacionDto ToDto(CarteraParametroUtilizacion x) => new(
        x.IdParametro, x.TipoUtilizacion, x.TasaEmv, x.PorcAval, x.PorcAdmin,
        x.AplicaIva, x.PorcIva, x.PlazoMin, x.PlazoMax, x.Frecuencia, x.MontoMin, x.MontoMax, x.Estado);

    private static GastosCobranzaDto ToGastoDto(CarteraParametroGastosCobranza x) => new(
        x.IdGasto, x.DiasDesde, x.DiasHasta, x.TipoCobro, x.ValorCobro, x.Descripcion, x.Estado);

    private static PoliticaCreditoDto ToPoliticaDto(CarteraPoliticaCredito x) => new(
        x.IdPolitica, x.ScoreDatacreditoMinimo, x.RequiereVeriff,
        x.CupoMinimo, x.CupoMaximo, x.EdadMinima, x.EdadMaxima,
        x.Estado, x.VigenteDesde, x.VigenteHasta);

    // Proyección pública de una solicitud de cupo — sólo los campos definidos
    // en ETAPA 2. NO expone score, edad, snapshot de política, viabilidad,
    // rating, monto sugerido, correlationId ni detalle técnico del intento.
    private static SolicitudCupoResponse ToSolicitudResponse(CarteraSolicitudCupo s) => new(
        s.IdSolicitud,
        s.EstadoSolicitud,
        s.DecisionCrediticia,
        s.MontoAprobado,
        s.CodigoMotivoDecision,
        s.FechaSolicitud,
        s.FechaDecision,
        s.IdCupoOrdinario);

    private static CupoOrdinarioDto ToCupoDto(CarteraCupoOrdinario c, string nombreUsuario) => new(
        c.IdCupo, c.IdUsuario, nombreUsuario, c.IdWallet,
        c.CupoAprobado, c.CupoUsado, c.CupoAprobado - c.CupoUsado,
        c.Estado, c.FechaAprobacion, c.FechaVencimiento, c.Observaciones);
}

public sealed class CarteraPinException(VerificacionPin verificacion) : Exception("No fue posible autorizar la operación con el PIN indicado.")
{ public VerificacionPin Verificacion { get; } = verificacion; }
