using System.Globalization;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Exceptions;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Integrations.Pasarela;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed class PasarelaNoDisponibleException() : Exception("Los cobros QR no están disponibles en este momento.");

public sealed class ComercioPasarelaCobrosService(
    XpayDbContext db, IConfiguration config, WalletCajaComercioService cajas,
    IPassportQrClient qr, IPassportHttpClient http, IPassportCustomerAccountClient accounts,
    ControlOperacionesFinancieras control, IDataProtectionProvider protection,
    ILogger<ComercioPasarelaCobrosService> logger, ComercioPasarelaQrRecoveryService? recovery=null)
{
    public const string FeatureFlag = "XPAY_PASARELA_QR_ENABLED";
    public const string AdministradoresAprobadosFlag = "XPAY_PASARELA_ADMINISTRADORES_APROBADOS_ENABLED";
    public const string MontoMaximoFlag = "XPAY_PASARELA_MONTO_MAXIMO_COP";
    public const string QrFijoFlag = "XPAY_PASARELA_QR_FIJO_ENABLED";
    public const decimal Maximo = 9999999999999999.99m;
    private readonly IDataProtector tokens = protection.CreateProtector("XPAY.Pasarela.CheckoutToken.v1");

    public void ExigirHabilitada()
    {
        if (!bool.TryParse(config[FeatureFlag], out var enabled) || !enabled) throw new PasarelaNoDisponibleException();
    }

    public void ExigirPuedeCrearCobros(ComercioScope scope)
    {
        ExigirHabilitada();
        _ = MontoMaximoConfigurado(config);
        if (scope.RolComercio is not ("ADMIN_COMERCIO" or "ADMIN_SEDE_COMERCIO" or "CAJERO"))
            throw new UnauthorizedAccessException("Tu perfil no permite crear cobros.");
        ExigirComercioHabilitado(scope);
    }

    public void ExigirPuedeConfigurarIntegracion(ComercioScope scope)
    {
        ExigirPuedeCrearCobros(scope);
        PasarelaPilotoEmisionPolicy.ExigirActor(config, scope);
    }

    public bool GatewayCompletoDisponible(ComercioScope scope) => PuedeEmitirCobros(scope);

    public bool PuedeCrearQrFijos(ComercioScope scope) => PuedeEmitirCobros(scope)
        && bool.TryParse(config[QrFijoFlag], out var enabled) && enabled;

    public void ExigirPuedeCrearQrFijos(ComercioScope scope)
    {
        ExigirPuedeCrearCobros(scope);
        PasarelaPilotoEmisionPolicy.ExigirQrFijoPermitido(config);
        if (!bool.TryParse(config[QrFijoFlag], out var enabled) || !enabled) throw new PasarelaNoDisponibleException();
    }

    private void ExigirComercioHabilitado(ComercioScope scope)
    {
        // A valid numeric allowlist remains mandatory. The optional policy only
        // extends a currently revalidated ADMIN_COMERCIO scope; it never grants
        // a role, approves an account or changes the legacy POS permissions.
        var merchants=ComerciosHabilitados(config);
        if(scope.IdComercioExistente is >0 && (merchants.Contains(scope.IdComercioExistente.Value)
            || AdministradoresAprobadosHabilitados(config) && scope.RolComercio=="ADMIN_COMERCIO"))return;
        throw new PasarelaNoDisponibleException();
    }

    internal static bool AdministradoresAprobadosHabilitados(IConfiguration configuration) =>
        string.Equals(configuration[AdministradoresAprobadosFlag],"true",StringComparison.Ordinal);

    internal static long[] ComerciosHabilitados(IConfiguration configuration)
    {
        var values=(configuration["XPAY_PASARELA_COMERCIOS_HABILITADOS"]??"").Split(',',StringSplitOptions.TrimEntries);
        if(values.Length==0||values.Any(x=>!long.TryParse(x,NumberStyles.None,CultureInfo.InvariantCulture,out var id)||id<=0))
            throw new PasarelaNoDisponibleException();
        return values.Select(x=>long.Parse(x,CultureInfo.InvariantCulture)).Distinct().ToArray();
    }

    internal static decimal? MontoMaximoConfigurado(IConfiguration configuration)
    {
        var text = configuration[MontoMaximoFlag];
        if (string.IsNullOrEmpty(text)) return null;
        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var maximum)
            || maximum <= 0 || maximum > Maximo || decimal.Round(maximum, 2) != maximum)
            throw new PasarelaNoDisponibleException();
        return maximum;
    }

    private void ExigirMontoPermitido(decimal monto)
    {
        if (MontoMaximoConfigurado(config) is decimal maximum && monto > maximum)
            throw new ArgumentException("El monto supera el máximo habilitado para cobros QR.");
    }

    public async Task<ComercioScope> ResolverScopeAsync(long uid, CancellationToken ct = default)
    {
        // Prove the current email-confirmed business identity and immutable
        // approval marker even when called by an API key rather than MVC.
        // This boundary never requires Veriff or a personal Wallet.
        if (await SeguridadAccesoNegocio.ComprobarAsync(db, uid, ct) is not { Tipo: "COMERCIO" })
            throw new UnauthorizedAccessException("No tienes acceso al comercio.");
        if (await (from ur in db.UsuarioRoles join r in db.Roles on ur.IdRol equals r.IdRol
                   where ur.IdUsuario == uid && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO" && r.Codigo == "CONSULTA_CONTABLE_XPAY"
                   select r.IdRol).AnyAsync(ct)) throw new UnauthorizedAccessException("La consulta contable no permite operar comercios.");
        if (!await (from u in db.Usuarios join ur in db.UsuarioRoles on u.IdUsuario equals ur.IdUsuario
                    join r in db.Roles on ur.IdRol equals r.IdRol
                    where u.IdUsuario == uid && u.Estado == "ACTIVO" && !u.FechaBloqueo.HasValue
                        && !u.RequiereCambioClave && ur.Estado == "ACTIVO" && r.Estado == "ACTIVO" && r.Codigo == "COMERCIO"
                    select u.IdUsuario).AnyAsync(ct)) throw new UnauthorizedAccessException("No tienes acceso al comercio.");
        var scope = await cajas.ResolverScopeUnicoAsync(uid);
        if (scope.RolComercio is not ("ADMIN_COMERCIO" or "ADMIN_SEDE_COMERCIO" or "CAJERO")
            || scope.IdComercioExistente is not long comercioId) throw new UnauthorizedAccessException("No tienes acceso al comercio.");
        var hoy = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(-5));
        var aliado = await db.ComerciosAliados.AsNoTracking().SingleOrDefaultAsync(x => x.IdComercioAliado == scope.IdComercioAliado, ct);
        var comercio = await db.Comercios.AsNoTracking().SingleOrDefaultAsync(x => x.IdComercio == comercioId, ct);
        if (aliado is null || aliado.Estado != "ACTIVO" || aliado.IdComercioExistente != comercioId
            || aliado.FechaInicioConvenio > hoy || aliado.FechaFinConvenio < hoy || comercio?.Estado != "ACTIVO"
            || comercio.IdWalletComercio is not long walletId
            || !await db.Wallets.AsNoTracking().AnyAsync(x => x.IdWallet == walletId && x.IdComercio == comercioId
                && x.TipoWallet == "COMERCIO" && x.Estado == "ACTIVA", ct))
            throw new UnauthorizedAccessException("El comercio requiere habilitación de XPAY.");
        return scope;
    }

    private async Task<ComercioScope> RevalidarAsync(ComercioScope supplied, CancellationToken ct)
    {
        var actual = await ResolverScopeAsync(supplied.IdUsuario, ct);
        if (actual.IdComercioAliado != supplied.IdComercioAliado || actual.IdComercioExistente != supplied.IdComercioExistente
            || actual.IdEstablecimiento != supplied.IdEstablecimiento || actual.RolComercio != supplied.RolComercio)
            throw new UnauthorizedAccessException("Tu acceso al comercio cambió. Vuelve a ingresar.");
        return actual;
    }

    public async Task<IReadOnlyList<object>> EstablecimientosAsync(ComercioScope scope, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct);
        return await db.ComercioEstablecimientos.AsNoTracking().Where(x => x.IdComercioAliado == scope.IdComercioAliado
            && x.Estado == "ACTIVO" && (scope.RolComercio == "ADMIN_COMERCIO" || x.IdEstablecimiento == scope.IdEstablecimiento))
            .OrderBy(x => x.NombreEstablecimiento).Select(x => (object)new { x.IdEstablecimiento, Nombre = x.NombreEstablecimiento }).ToListAsync(ct);
    }

    public async Task<CobroPasarelaResponse> CrearAsync(ComercioScope scope, CrearCobroPasarelaRequest req,
        Guid idempotencyKey, long? idIntegracion = null, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct); control.ExigirInterruptor();
        ExigirPuedeCrearCobros(scope);
        PasarelaPilotoEmisionPolicy.ExigirActor(config, scope);
        var normalized = Normalizar(req);
        ExigirMontoPermitido(normalized.Monto);
        if (idempotencyKey == Guid.Empty) throw new ArgumentException("Conserva un identificador de solicitud válido.");
        var sede = await ResolverSedeAsync(scope, normalized.IdEstablecimiento, ct);
        normalized = normalized with { IdEstablecimiento = sede, RetornoUrl = await ValidarRetornoAsync(normalized.RetornoUrl,
            scope.IdComercioExistente!.Value,scope.IdComercioAliado,scope.IdUsuario,sede,idIntegracion,ct) };
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(normalized));
        var account = ConfigId(PassportOptions.EnvOperationalAccountId);
        var customer = ConfigId(PassportOptions.EnvOperationalCustomerId);
        var key = ConfigId(PassportOptions.EnvCollectionKeyId);
        _ = CheckoutBase();
        PasarelaCobro row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (await AppLockHelper.AdquirirAsync(db, SeguridadAccesoNegocio.ClaveLock, ct) < 0)
                throw new IdempotencyUnavailableException("Estamos comprobando el acceso al comercio.");
            // One lock for the dedicated integration bounds direct API calls across orders/instances.
            // Historical intent replays below return before the new-emission switch/quota check.
            if (await RequiereCupoPilotoAsync(idIntegracion,ct))
            {
                if (await AppLockHelper.AdquirirAsync(db, $"XPAY:PASARELA:PILOTO:{config[PasarelaPilotoEmisionPolicy.Prefix + "INTEGRATION_ID"]}", ct) < 0)
                    throw new IdempotencyUnavailableException("La prueba está preparando un pedido.");
            }
            if(idIntegracion.HasValue)
            {
                var orderHash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ReferenciaPedido)));
                if(await AppLockHelper.AdquirirAsync(db,$"XPAY:PASARELA:PEDIDO:{idIntegracion}:{orderHash}",ct)<0)
                    throw new IdempotencyUnavailableException("El pedido está siendo preparado. Conserva la misma solicitud.");
            }
            else
            {
                var referenceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ReferenciaPedido)));
                if (await AppLockHelper.AdquirirAsync(db, $"XPAY:PASARELA:PEDIDO:POS:{scope.IdComercioExistente}:{sede}:{referenceHash}", ct) < 0)
                    throw new IdempotencyUnavailableException("La factura está siendo preparada. Conserva la misma solicitud.");
            }
            await LockSolicitudAsync(scope, idempotencyKey, idIntegracion, false, ct);
            row = await db.PasarelaCobros.SingleOrDefaultAsync(x => x.IdComercio == scope.IdComercioExistente
                && x.IdUsuarioCreador == scope.IdUsuario && x.IdIntegracion == idIntegracion && x.IdempotencyKey == idempotencyKey, ct)
                ?? new PasarelaCobro();
            if (row.IdCobro != 0)
            {
                if (!CryptographicOperations.FixedTimeEquals(row.RequestHash, hash)) throw new IdempotencyConflictException("La solicitud ya se utilizó con otros datos.");
                await tx.CommitAsync(ct); return await RespuestaAsync(row, ct);
            }
            var maximoPiloto = await ExigirSolicitudPilotoAsync(scope, normalized, idIntegracion, idempotencyKey, ct);
            if (maximoPiloto > 0 && await db.PasarelaCobros.CountAsync(x => x.IdIntegracion == idIntegracion, ct) >= maximoPiloto)
                throw new PasarelaNoDisponibleException();
            if(idIntegracion.HasValue&&await db.PasarelaCobros.AsNoTracking().AnyAsync(x=>x.IdIntegracion==idIntegracion
                && x.ReferenciaPedido==normalized.ReferenciaPedido,ct))
                throw new PasarelaPedidoExistenteException("El pedido ya tiene un cobro. Consulta la solicitud original antes de continuar.");
            if (!idIntegracion.HasValue && await db.PasarelaCobros.AsNoTracking().AnyAsync(x => x.IdIntegracion == null
                && x.IdComercio == scope.IdComercioExistente && x.IdEstablecimiento == sede
                && x.ReferenciaPedido == normalized.ReferenciaPedido, ct))
                throw new PasarelaPedidoExistenteException("La factura ya tiene un cobro. Consulta el original en Cobros.");
            await RevalidarAsync(scope, ct);
            var comercio = await db.Comercios.AsNoTracking().SingleAsync(x => x.IdComercio == scope.IdComercioExistente, ct);
            var token = NuevoToken(); var now = DateTime.UtcNow;
            row = new PasarelaCobro
            {
                IdPublico = Guid.NewGuid(), IdComercio = comercio.IdComercio, IdComercioAliado = scope.IdComercioAliado,
                IdEstablecimiento = sede, IdUsuarioCreador = scope.IdUsuario, IdWallet = comercio.IdWalletComercio!.Value,
                IdIntegracion = idIntegracion, IdempotencyKey = idempotencyKey, RequestHash = hash,
                ReferenciaPedido = normalized.ReferenciaPedido, ReferenciaQr = "C" + LibranzaRecaudoReferencia.Generar(),
                Descripcion = normalized.Descripcion, Monto = normalized.Monto, TokenHash = HashToken(token), TokenProtegido = tokens.Protect(token),
                ComercioNombre = Texto(comercio.NombreComercial, 200, true)!, CompradorNombre = normalized.CompradorNombre,
                CompradorEmail = normalized.CompradorEmail, RetornoUrl = normalized.RetornoUrl,
                PassportAccountId = account, PassportCustomerId = customer, PassportKeyId = key,
                CreadoUtc = now, ActualizadoUtc = now, VenceUtc = now.AddMinutes(30), Estado = "CREATING"
            };
            // Freeze the merchant fee in the same durable reservation as the
            // original gross order. A lost provider response never re-prices it.
            var tarifa = await new ComercioTarifaService(db).ResolverAsync(scope.IdComercioAliado,
                comercio.IdUnidadNegocio, now, ct: ct);
            _ = ComercioTarifaCalculador.Calcular(row.Monto, tarifa.Formula);
            db.PasarelaCobros.Add(row); await db.SaveChangesAsync(ct);
            var liquidacion = ComercioTarifaService.CrearAplicacion(tarifa, row.Monto, idCobro: row.IdCobro, creadoUtc: now);
            db.PasarelaTarifasAplicadas.Add(liquidacion); await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        // Durable reservation commits BEFORE any provider HTTP. Replays never
        // issue another POST, including a lost response or cancellation.
        await GenerarCobroAsync(row.IdCobro, ct);
        return await RespuestaAsync(await db.PasarelaCobros.AsNoTracking().SingleAsync(x => x.IdCobro == row.IdCobro, ct), ct);
    }

    public async Task<CobroPasarelaResponse?> ObtenerIntentoAsync(ComercioScope scope, Guid key,
        long? idIntegracion = null, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct);
        var row = await FiltrarCobros(scope, idIntegracion).SingleOrDefaultAsync(x => x.IdempotencyKey == key
            && x.IdUsuarioCreador == scope.IdUsuario, ct);
        if(row is not null&&recovery is not null)
        {await recovery.RecuperarAsync(row.IdCobro,null,ct);row=await FiltrarCobros(scope,idIntegracion).SingleAsync(x=>x.IdCobro==row.IdCobro,ct);}
        return row is null ? null : await RespuestaAsync(row, ct);
    }

    public async Task<CobroPasarelaResponse?> ObtenerAsync(ComercioScope scope, Guid idPublico,
        long? idIntegracion = null, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct);
        var row = await FiltrarCobros(scope, idIntegracion).SingleOrDefaultAsync(x => x.IdPublico == idPublico, ct);
        if(row is not null&&recovery is not null)
        {await recovery.RecuperarAsync(row.IdCobro,null,ct);row=await FiltrarCobros(scope,idIntegracion).SingleAsync(x=>x.IdCobro==row.IdCobro,ct);}
        return row is null ? null : await RespuestaAsync(row, ct);
    }

    public async Task<CobroPasarelaPublicoResponse?> PublicoAsync(string token, CancellationToken ct = default)
    {
        if (token.Length != 43 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))) return null;
        var hash = HashToken(token);
        var row = await db.PasarelaCobros.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (row is null) return null;
        // The private order is committed before creating its bank QR. This durable
        // boundary survives flag changes, run rotation, and an exposed merchant CheckoutUrl.
        // Missing migration 065 must fail closed; never catch it and expose the QR.
        if (row.IdIntegracion.HasValue && await db.Database.SqlQuery<int>($"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM dbo.pasarela_piloto_pedidos p
                JOIN dbo.pasarela_integraciones i ON i.id_publico=p.Integracion
                WHERE i.id_integracion={row.IdIntegracion.Value} AND i.id_comercio={row.IdComercio}
                  AND p.Comercio={row.IdComercio} AND p.Referencia={row.ReferenciaPedido}
            ) THEN 1 ELSE 0 END AS int) AS [Value]
            """).SingleAsync(ct) == 1) return null;
        var pago = await ObtenerPagoAsync(row.IdPago, ct); var estado = EstadoVisible(row);
        return new(row.IdPublico, row.ComercioNombre, row.ReferenciaPedido, row.Descripcion,
            row.Monto, row.Moneda, estado, estado == "PENDING" && !QrRequiereRenovacion(row) ? row.QrData : null, Utc(row.VenceUtc), pago,
            estado == "PAID" ? await RetornoPersistidoValidoAsync(row, ct) : null, QrRequiereRenovacion(row));
    }

    public async Task<PaginaCobrosPasarelaResponse> ListarAsync(ComercioScope scope, int pagina = 1, int tamano = 25,
        CancellationToken ct = default, FiltrosCobrosPasarela? filtros = null)
    {
        scope = await RevalidarAsync(scope, ct); pagina = Math.Max(1, pagina); tamano = Math.Clamp(tamano, 1, 100);
        var query = AplicarFiltros(FiltrarCobros(scope),scope,filtros); var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(x => x.IdCobro).Skip((pagina - 1) * tamano).Take(tamano).ToListAsync(ct);
        var data = new List<CobroPasarelaResponse>(); foreach (var row in rows) data.Add(await RespuestaAsync(row, ct));
        return new(data, pagina, tamano, total);
    }

    public async Task<ResumenPasarelaResponse> ResumenAsync(ComercioScope scope, CancellationToken ct = default,
        FiltrosCobrosPasarela? filtros = null)
    {
        scope = await RevalidarAsync(scope, ct);
        var puedeCrearCobros=PuedeEmitirCobros(scope);
        var pagos = FiltrarPagos(scope); var cobros = AplicarFiltros(FiltrarCobros(scope),scope,filtros); var now = DateTime.UtcNow;
        var (desde,hasta) = Rango(filtros);
        if(desde.HasValue)pagos=pagos.Where(x=>x.Fecha>=desde.Value);
        if(hasta.HasValue)pagos=pagos.Where(x=>x.Fecha<hasta.Value);
        var netos = from p in pagos.Where(x => x.Estado == "PAID")
                    join t in db.PasarelaTarifasAplicadas.AsNoTracking() on p.IdPago equals t.IdPago into ts
                    from t in ts.DefaultIfEmpty()
                    select new { Comision = t == null ? 0m : t.Comision,
                        Iva = t == null ? 0m : t.ValorIva, Descuento = t == null ? 0m : t.TotalDescuento,
                        Neto = t == null ? p.Monto : t.Neto };
        return new(await pagos.CountAsync(x => x.IdCobro != null && x.Estado == "PAID", ct),
            await pagos.Where(x => x.IdCobro != null && x.Estado == "PAID").SumAsync(x => (decimal?)x.Monto, ct) ?? 0m,
            await pagos.CountAsync(x => x.IdQrFijo != null && x.Estado == "PAID", ct),
            await pagos.Where(x => x.IdQrFijo != null && x.Estado == "PAID").SumAsync(x => (decimal?)x.Monto, ct) ?? 0m,
            await pagos.CountAsync(x => x.Estado == "REVIEW", ct),
            await pagos.Where(x => x.Estado == "REVIEW"&&x.FondosRecibidosCop).SumAsync(x => (decimal?)x.Monto, ct) ?? 0m,
            await cobros.CountAsync(x => (x.Estado == "PENDING" || x.Estado == "CREATING" || x.Estado == "GENERATION_UNCERTAIN") && x.VenceUtc > now, ct),
            await cobros.Where(x => (x.Estado == "PENDING" || x.Estado == "CREATING" || x.Estado == "GENERATION_UNCERTAIN") && x.VenceUtc > now).SumAsync(x => (decimal?)x.Monto, ct) ?? 0m,
            PuedeCrearCobros:puedeCrearCobros, PuedeCrearQrFijos:PuedeCrearQrFijos(scope),
            TotalComisiones: await netos.SumAsync(x => (decimal?)x.Comision, ct) ?? 0m,
            TotalIva: await netos.SumAsync(x => (decimal?)x.Iva, ct) ?? 0m,
            TotalDescuentos: await netos.SumAsync(x => (decimal?)x.Descuento, ct) ?? 0m,
            TotalNeto: await netos.SumAsync(x => (decimal?)x.Neto, ct) ?? 0m);
    }

    private bool PuedeEmitirCobros(ComercioScope scope)
    {
        // The caller already revalidated DB scope. Gates affect new issuance,
        // never historical totals or receipts, and require no provider lookup.
        try
        {
            if (PasarelaPilotoEmisionPolicy.EsPrivado(config)) return false;
            ExigirPuedeCrearCobros(scope);
            if(!control.EstaHabilitado())return false;
            _=CheckoutBase();return true;
        }
        catch(PasarelaNoDisponibleException){return false;}
        catch(UnauthorizedAccessException){return false;}
    }

    public async Task<IReadOnlyList<IngresoPasarelaResponse>> IngresosAsync(ComercioScope scope, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct);
        var rows=await (from p in FiltrarPagos(scope)
                      join c in db.PasarelaCobros on p.IdCobro equals c.IdCobro into cs from c in cs.DefaultIfEmpty()
                      join f in db.PasarelaQrsFijos on p.IdQrFijo equals f.IdQrFijo into fs from f in fs.DefaultIfEmpty()
                      join t in db.PasarelaTarifasAplicadas.AsNoTracking() on p.IdPago equals t.IdPago into ts from t in ts.DefaultIfEmpty()
                      orderby p.IdPago descending
                      select new IngresoPasarelaResponse(p.IdPublico, c == null ? null : c.IdPublico,
                          f == null ? null : f.IdPublico, p.Estado, p.Monto, p.Moneda, p.Fecha, p.Motivo,
                          p.Estado != "PAID" ? null : t == null
                              ? new LiquidacionPasarelaResponse(0, 0, 0, p.Monto, "LEGADO", null)
                              : new LiquidacionPasarelaResponse(t.Comision, t.ValorIva, t.TotalDescuento, t.Neto, t.Origen, t.IdVersion)))
                      .Take(100).ToListAsync(ct);
        return rows.Select(x=>x with{Fecha=Utc(x.Fecha)}).ToArray();
    }

    public async Task<QrFijoPasarelaResponse> CrearQrFijoAsync(ComercioScope scope, CrearQrFijoPasarelaRequest req,
        Guid key, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct); control.ExigirInterruptor();
        ExigirPuedeCrearQrFijos(scope);
        if (key == Guid.Empty) throw new ArgumentException("Conserva un identificador de solicitud válido.");
        var nombre = Texto(req.Nombre, 120, true)!; var sede = await ResolverSedeAsync(scope, req.IdEstablecimiento, ct);
        var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Nombre = nombre, IdEstablecimiento = sede }));
        var account = ConfigId(PassportOptions.EnvOperationalAccountId); var customer = ConfigId(PassportOptions.EnvOperationalCustomerId);
        var collectionKey = ConfigId(PassportOptions.EnvCollectionKeyId); PasarelaQrFijo row;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            if (await AppLockHelper.AdquirirAsync(db, SeguridadAccesoNegocio.ClaveLock, ct) < 0)
                throw new IdempotencyUnavailableException("Estamos comprobando el acceso al comercio.");
            await LockSolicitudAsync(scope, key, null, true, ct);
            row = await db.PasarelaQrsFijos.SingleOrDefaultAsync(x => x.IdComercio == scope.IdComercioExistente
                && x.IdUsuarioCreador == scope.IdUsuario && x.IdempotencyKey == key, ct) ?? new();
            if (row.IdQrFijo != 0)
            {
                if (!CryptographicOperations.FixedTimeEquals(row.RequestHash, hash)) throw new IdempotencyConflictException("La solicitud ya se utilizó con otros datos.");
                await tx.CommitAsync(ct); return FijoResponse(row);
            }
            await RevalidarAsync(scope, ct);
            var comercio = await db.Comercios.SingleAsync(x => x.IdComercio == scope.IdComercioExistente, ct);
            var now = DateTime.UtcNow;
            // A reusable QR resolves its price separately for each settlement,
            // but new issuance still requires an explicit configured tariff.
            _ = await new ComercioTarifaService(db).ResolverAsync(scope.IdComercioAliado,
                comercio.IdUnidadNegocio, now, ct: ct);
            row = new PasarelaQrFijo { IdPublico = Guid.NewGuid(), IdComercio = comercio.IdComercio,
                IdComercioAliado = scope.IdComercioAliado, IdEstablecimiento = sede, IdUsuarioCreador = scope.IdUsuario,
                IdWallet = comercio.IdWalletComercio!.Value, IdempotencyKey = key, RequestHash = hash,
                Nombre = nombre, ReferenciaQr = "F" + LibranzaRecaudoReferencia.Generar(), PassportAccountId = account,
                PassportCustomerId = customer, PassportKeyId = collectionKey, CreadoUtc = now, ActualizadoUtc = now };
            db.PasarelaQrsFijos.Add(row); await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        await GenerarFijoAsync(row.IdQrFijo, ct);
        return FijoResponse(await db.PasarelaQrsFijos.AsNoTracking().SingleAsync(x => x.IdQrFijo == row.IdQrFijo, ct));
    }

    public async Task<IReadOnlyList<QrFijoPasarelaResponse>> ListarQrsFijosAsync(ComercioScope scope, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct);
        return (await FiltrarFijos(scope).OrderByDescending(x => x.IdQrFijo).Take(100).ToListAsync(ct)).Select(FijoResponse).ToList();
    }
    public async Task<QrFijoPasarelaResponse?> ObtenerIntentoQrFijoAsync(ComercioScope scope, Guid key, CancellationToken ct = default)
    {
        scope = await RevalidarAsync(scope, ct);
        var row = await FiltrarFijos(scope).SingleOrDefaultAsync(x => x.IdempotencyKey == key && x.IdUsuarioCreador == scope.IdUsuario, ct);
        if(row is not null&&recovery is not null)
        {await recovery.RecuperarAsync(null,row.IdQrFijo,ct);row=await FiltrarFijos(scope).SingleAsync(x=>x.IdQrFijo==row.IdQrFijo,ct);}
        return row is null ? null : FijoResponse(row);
    }

    private async Task GenerarCobroAsync(long id, CancellationToken ct)
    {
        var row = await db.PasarelaCobros.AsNoTracking().SingleAsync(x => x.IdCobro == id, ct);
        try
        {
            var actor = await ResolverScopeAsync(row.IdUsuarioCreador, ct);
            ExigirPropietario(actor, row.IdComercio, row.IdComercioAliado, row.IdEstablecimiento);
            control.ExigirInterruptor();
            ExigirPuedeCrearCobros(actor);
            ExigirMontoPermitido(row.Monto);
            var request = new CrearCobroPasarelaRequest(row.Monto, row.ReferenciaPedido, RetornoUrl: row.RetornoUrl);
            await ExigirSolicitudPilotoAsync(actor, request, row.IdIntegracion, row.IdempotencyKey, ct);
            var destination=await VerificarDestinoAsync(http,accounts,row.PassportKeyId, row.PassportAccountId, row.PassportCustomerId, ct);
            await RevalidarAsync(actor, ct);
            control.ExigirInterruptor();
            ExigirPuedeCrearCobros(actor);
            ExigirMontoPermitido(row.Monto);
            await ExigirSolicitudPilotoAsync(actor, request, row.IdIntegracion, row.IdempotencyKey, ct);
            var result = await qr.CreateQrCodeAsync(RequestQr(row.ReferenciaQr, row.PassportKeyId, row.PassportCustomerId, row.Monto,row.IdIntegracion.HasValue), ct);
            ValidarQr(result, row.ReferenciaQr, row.PassportKeyId, row.PassportCustomerId, row.Monto,row.IdIntegracion.HasValue);
            await ValidarContenidoQrAsync(qr,result,row.ReferenciaQr,row.PassportCustomerId,row.Monto,destination,ct,row.IdIntegracion.HasValue);
            db.ChangeTracker.Clear(); await using var tx = await db.Database.BeginTransactionAsync(ct);
            var actual = await db.PasarelaCobros.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_cobros WITH(UPDLOCK,ROWLOCK) WHERE id_cobro={id}").SingleAsync(ct);
            actual.PassportQrId = result.Id; actual.QrData = result.QrCodeData;
            if (actual.Estado == "CREATING") actual.Estado = "PENDING";
            actual.ActualizadoUtc = DateTime.UtcNow; await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // A remote POST may already have succeeded. Preserve the intent and
            // never generate a replacement QR on a retry, even after a timeout.
            logger.LogWarning("PASARELA_QR_INCIERTO cobro={Cobro} tipo={Tipo}", id, ex.GetType().Name);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            var actual = await db.PasarelaCobros.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_cobros WITH(UPDLOCK,ROWLOCK) WHERE id_cobro={id}").SingleAsync(timeout.Token);
            if (actual.Estado == "CREATING") { actual.Estado = "GENERATION_UNCERTAIN"; actual.Motivo = "QR_CREACION_NO_CONFIRMADA"; }
            actual.ActualizadoUtc = DateTime.UtcNow; await db.SaveChangesAsync(timeout.Token); await tx.CommitAsync(timeout.Token);
            if (ct.IsCancellationRequested) throw;
        }
    }

    private async Task<bool> RequiereCupoPilotoAsync(long? integrationId,CancellationToken ct)
    {
        if(PasarelaPilotoEmisionPolicy.EsPrivado(config))return true;
        if(!integrationId.HasValue||string.IsNullOrEmpty(config[PasarelaPilotoEmisionPolicy.Prefix+"INLINE_ENABLED"]))return false;
        var id=await db.PasarelaIntegraciones.AsNoTracking().Where(x=>x.IdIntegracion==integrationId)
            .Select(x=>(Guid?)x.IdPublico).SingleOrDefaultAsync(ct);
        return PasarelaPilotoEmisionPolicy.EsIntegracionInlineAdministrada(config,id);
    }

    private async Task<int> ExigirSolicitudPilotoAsync(ComercioScope scope, CrearCobroPasarelaRequest request,
        long? integrationId, Guid intento, CancellationToken ct)
    {
        var integration = integrationId.HasValue
            ? await db.PasarelaIntegraciones.AsNoTracking().SingleOrDefaultAsync(x => x.IdIntegracion == integrationId, ct) : null;
        var maximum = PasarelaPilotoEmisionPolicy.ExigirSolicitud(config, scope, request, integration, DateTimeOffset.UtcNow);
        if(maximum==0)return 0;
        // Direct API-key holders cannot mint a public checkout merely by inventing
        // a PILOT-shaped reference. The private store must have committed this order first.
        var owned = await db.Database.SqlQuery<int>($"""
            SELECT CAST(CASE WHEN EXISTS (SELECT 1 FROM dbo.pasarela_piloto_pedidos p
                WHERE p.Integracion={integration!.IdPublico} AND p.Comercio={scope.IdComercioExistente!.Value}
                  AND p.RunId={Guid.Parse(config[PasarelaPilotoEmisionPolicy.Prefix + "RUN_ID"]!)}
                  AND p.IdUsuario={scope.IdUsuario} AND p.Referencia={request.ReferenciaPedido}
                  AND p.Monto={request.Monto} AND p.Intento={intento} AND p.Estado='CREATING'
            ) THEN 1 ELSE 0 END AS int) AS [Value]
            """).SingleAsync(ct);
        if (owned != 1) throw new UnauthorizedAccessException("El pedido privado no fue autorizado por la tienda.");
        return maximum;
    }

    private async Task GenerarFijoAsync(long id, CancellationToken ct)
    {
        var row = await db.PasarelaQrsFijos.AsNoTracking().SingleAsync(x => x.IdQrFijo == id, ct);
        try
        {
            var actor = await ResolverScopeAsync(row.IdUsuarioCreador, ct);
            ExigirPropietario(actor, row.IdComercio, row.IdComercioAliado, row.IdEstablecimiento);
            control.ExigirInterruptor();
            ExigirPuedeCrearQrFijos(actor);
            var destination=await VerificarDestinoAsync(http,accounts,row.PassportKeyId, row.PassportAccountId, row.PassportCustomerId, ct);
            await RevalidarAsync(actor, ct);
            control.ExigirInterruptor();
            ExigirPuedeCrearQrFijos(actor);
            var result = await qr.CreateQrCodeAsync(RequestQr(row.ReferenciaQr, row.PassportKeyId, row.PassportCustomerId, null), ct);
            ValidarQr(result, row.ReferenciaQr, row.PassportKeyId, row.PassportCustomerId, null);
            await ValidarContenidoQrAsync(qr,result,row.ReferenciaQr,row.PassportCustomerId,null,destination,ct);
            db.ChangeTracker.Clear(); await using var tx = await db.Database.BeginTransactionAsync(ct);
            var actual = await db.PasarelaQrsFijos.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_qrs_fijos WITH(UPDLOCK,ROWLOCK) WHERE id_qr_fijo={id}").SingleAsync(ct);
            actual.PassportQrId = result.Id; actual.QrData = result.QrCodeData; actual.Estado = "ACTIVE"; actual.ActualizadoUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogWarning("PASARELA_QR_FIJO_INCIERTO qr={Qr} tipo={Tipo}", id, ex.GetType().Name);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)); db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(timeout.Token);
            var actual = await db.PasarelaQrsFijos.FromSqlInterpolated($"SELECT * FROM comercio_pasarela_qrs_fijos WITH(UPDLOCK,ROWLOCK) WHERE id_qr_fijo={id}").SingleAsync(timeout.Token);
            if (actual.Estado == "CREATING") { actual.Estado = "GENERATION_UNCERTAIN"; actual.Motivo = "QR_CREACION_NO_CONFIRMADA"; }
            actual.ActualizadoUtc = DateTime.UtcNow; await db.SaveChangesAsync(timeout.Token); await tx.CommitAsync(timeout.Token);
            if (ct.IsCancellationRequested) throw;
        }
    }

    internal static PassportCreateQrCodeRequest RequestQr(string reference, string key, string customer, decimal? amount,bool ecommerce=false) =>
        new(key, customer, amount.HasValue ? PassportQrType.DYNAMIC : PassportQrType.STATIC,ecommerce?PassportQrChannel.ECOMM:PassportQrChannel.MPOS)
        {
            QrCodeReference = reference,
            AdditionalInfo=new PassportQrAdditionalInfoRequest("00",ecommerce?"XPAY-ECOMM":"XPAY-POS"),
            Amount = amount.HasValue ? new PassportQrAmountRequest(amount.Value.ToString("F2", CultureInfo.InvariantCulture)) { Currency = "COP" } : null,
            Vat = new PassportQrVatRequest(PassportQrVatType.FIXED, "0.00", "0.00"),
            Inc = new PassportQrIncRequest(PassportQrVatType.FIXED, "0.00")
        };
    internal static void ValidarQr(PassportQrCodeResponse result, string reference, string key, string customer, decimal? amount,bool ecommerce=false)
    {
        if (string.IsNullOrWhiteSpace(result.Id) || result.Id.Length > 128 || string.IsNullOrWhiteSpace(result.QrCodeData)
            || result.QrCodeData.Length > 8192 || result.Type != (amount.HasValue ? "DYNAMIC" : "STATIC") || result.Status != "ACTIVE"
            || result.Channel is not null && result.Channel!=(ecommerce?"ECOMM":"MPOS")
            || LibranzaRecaudoReferencia.ExtraerDePassport(result.QrCodeReference) != reference
            || result.KeyId is not null && !MismoId(result.KeyId, key) || result.CustomerId is not null && !MismoId(result.CustomerId, customer)
            || (amount.HasValue ? LibranzaRecaudoQrRequestBuilder.ParsearMonto(result.Amount?.Value) != amount || result.Amount?.Currency != "COP" : result.Amount is not null))
            throw new PassportProtocolException("El QR bancario recibido requiere revisión.");
        // Passport must issue the corrected QR. Never rewrite signed bank data
        // locally or accept an old-city result recovered after a lost response.
        PassportQrCityPolicy.ExigirCiudadActualizada(result.QrCodeData);
    }
    internal static async Task<PassportKeyResponseDetail> VerificarDestinoAsync(IPassportHttpClient http,
        IPassportCustomerAccountClient accounts,string keyId, string accountId, string customerId, CancellationToken ct)
    {
        var key = await http.GetAsync<PassportKeyResponse>($"/v1/keys/{keyId}", ct);
        var account = await accounts.RetrieveAccountAsync(accountId, ct);
        if (key is null || !MismoId(key.Id,keyId) || key.Status != "ACTIVE" || !MismoId(key.AccountId,accountId)
            || !MismoId(account.Id,accountId) || account.Status != "ACTIVE" || !MismoId(account.CustomerId,customerId)
            || string.IsNullOrWhiteSpace(key.Key?.KeyType) || key.Key.KeyType.Length>32
            || string.IsNullOrWhiteSpace(key.Key.KeyValue) || key.Key.KeyValue.Length>300)
            throw new PassportProtocolException("No se pudo verificar el destino bancario de XPAY.");
        return key.Key;
    }
    internal static async Task ValidarContenidoQrAsync(IPassportQrClient qr,PassportQrCodeResponse result,
        string reference,string customer,decimal? amount,PassportKeyResponseDetail destination,CancellationToken ct,bool ecommerce=false)
    {
        // Authenticated decoding checks the actual EMV content, rather than
        // trusting metadata fields that might describe a different QR.
        var decoded=await qr.DecodeQrCodeAsync(new PassportDecodeQrCodeRequest(customer,result.QrCodeData!),ct);
        if(decoded.Type!=(amount.HasValue?"DYNAMIC":"STATIC") || decoded.Status!="ACTIVE"
            || decoded.Channel is not null && decoded.Channel!=(ecommerce?"ECOMM":"MPOS")
            || decoded.QrCodeData is not null && decoded.QrCodeData!=result.QrCodeData
            || LibranzaRecaudoReferencia.ExtraerDePassport(decoded.QrCodeReference)!=reference
            || !string.Equals(decoded.Key?.KeyType,destination.KeyType,StringComparison.Ordinal)
            || !string.Equals(decoded.Key?.KeyValue,destination.KeyValue,StringComparison.Ordinal)
            || (amount.HasValue?LibranzaRecaudoQrRequestBuilder.ParsearMonto(decoded.Amount?.Value)!=amount
                || decoded.Amount?.Currency!="COP":decoded.Amount is not null))
            throw new PassportProtocolException("El contenido del QR bancario requiere revisión.");
    }
    private async Task<long> ResolverSedeAsync(ComercioScope scope, long? requested, CancellationToken ct)
    {
        var id = scope.RolComercio == "ADMIN_COMERCIO" ? requested : scope.IdEstablecimiento;
        if (id is not > 0 || scope.RolComercio != "ADMIN_COMERCIO" && requested.HasValue && requested != id
            || !await db.ComercioEstablecimientos.AsNoTracking().AnyAsync(x => x.IdEstablecimiento == id
                && x.IdComercioAliado == scope.IdComercioAliado && x.Estado == "ACTIVO", ct))
            throw new ArgumentException("Selecciona una sede activa de tu comercio.");
        return id.Value;
    }
    private IQueryable<PasarelaCobro> FiltrarCobros(ComercioScope scope, long? integration = null)
    {
        var q = db.PasarelaCobros.AsNoTracking().Where(x => x.IdComercio == scope.IdComercioExistente && x.IdComercioAliado == scope.IdComercioAliado);
        if (scope.RolComercio != "ADMIN_COMERCIO") q = q.Where(x => x.IdEstablecimiento == scope.IdEstablecimiento);
        if (scope.RolComercio == "CAJERO") q = q.Where(x => x.IdUsuarioCreador == scope.IdUsuario);
        if (integration.HasValue) q = q.Where(x => x.IdIntegracion == integration);
        return q;
    }
    private IQueryable<PasarelaQrFijo> FiltrarFijos(ComercioScope scope)
    {
        var q = db.PasarelaQrsFijos.AsNoTracking().Where(x => x.IdComercio == scope.IdComercioExistente && x.IdComercioAliado == scope.IdComercioAliado);
        if (scope.RolComercio != "ADMIN_COMERCIO") q = q.Where(x => x.IdEstablecimiento == scope.IdEstablecimiento);
        if (scope.RolComercio == "CAJERO") q = q.Where(x => x.IdUsuarioCreador == scope.IdUsuario);
        return q;
    }
    private IQueryable<PasarelaPago> FiltrarPagos(ComercioScope scope)
    {
        var cobros = FiltrarCobros(scope).Select(x => x.IdCobro); var fijos = FiltrarFijos(scope).Select(x => x.IdQrFijo);
        return db.PasarelaPagos.AsNoTracking().Where(x => x.IdCobro.HasValue && cobros.Contains(x.IdCobro.Value)
            || x.IdQrFijo.HasValue && fijos.Contains(x.IdQrFijo.Value));
    }
    private async Task<CobroPasarelaResponse> RespuestaAsync(PasarelaCobro row, CancellationToken ct) =>
        new(row.IdPublico, row.ReferenciaPedido, row.Descripcion, row.Monto, row.Moneda, EstadoVisible(row),
            CheckoutBase() + "/pagar/" + tokens.Unprotect(row.TokenProtegido),
            EstadoVisible(row) == "PENDING" && !QrRequiereRenovacion(row) ? row.QrData : null, Utc(row.VenceUtc), Utc(row.CreadoUtc),
            row.CompradorNombre, row.CompradorEmail, await ObtenerPagoAsync(row.IdPago, ct),
            row.IdIntegracion.HasValue ? "API" : "POS",row.IdEstablecimiento,
            await db.ComercioEstablecimientos.AsNoTracking().Where(x=>x.IdEstablecimiento==row.IdEstablecimiento).Select(x=>x.NombreEstablecimiento).SingleOrDefaultAsync(ct),
            await ObtenerLiquidacionAsync(row, ct), QrRequiereRenovacion(row));
    private async Task<LiquidacionPasarelaResponse?> ObtenerLiquidacionAsync(PasarelaCobro row, CancellationToken ct)
    {
        if (row.Estado == "REVIEW") return null;
        var tarifa = await db.PasarelaTarifasAplicadas.AsNoTracking().SingleOrDefaultAsync(x => x.IdCobro == row.IdCobro, ct);
        if (tarifa is null) return row.Estado == "PAID"
            ? new(0, 0, 0, row.Monto, "LEGADO", null) : null;
        return new(tarifa.Comision, tarifa.ValorIva, tarifa.TotalDescuento, tarifa.Neto, tarifa.Origen, tarifa.IdVersion);
    }
    private async Task<PagoPasarelaResponse?> ObtenerPagoAsync(long? id, CancellationToken ct)
    {
        if (id is null) return null;
        var payment=await db.PasarelaPagos.AsNoTracking().Where(x => x.IdPago == id).Select(x => new PagoPasarelaResponse(x.IdPublico,x.Estado,x.Monto,x.Moneda,x.Fecha,x.Motivo)).SingleOrDefaultAsync(ct);
        return payment is null?null:payment with{Fecha=Utc(payment.Fecha)};
    }
    internal static string EstadoVisible(PasarelaCobro row) => row.Estado is "PENDING" or "CREATING" or "GENERATION_UNCERTAIN"
        && row.VenceUtc <= DateTime.UtcNow ? "EXPIRED" : row.Estado;
    internal static bool QrRequiereRenovacion(PasarelaCobro row) => EstadoVisible(row) == "PENDING"
        && PassportQrCityPolicy.RequiereRenovacion(row.QrData);
    internal static QrFijoPasarelaResponse FijoResponse(PasarelaQrFijo row)
    {
        var renovar = row.Estado == "ACTIVE" && PassportQrCityPolicy.RequiereRenovacion(row.QrData);
        return new(row.IdPublico,row.Nombre,row.Estado,
            row.Estado == "ACTIVE" && !renovar ? row.QrData : null,row.IdEstablecimiento,Utc(row.CreadoUtc),renovar);
    }
    // SQL datetime2 stores UTC ticks without a timezone suffix. Mark the
    // outgoing value only; never shift stored ticks or Colombia cutoff dates.
    private static DateTime Utc(DateTime value)=>DateTime.SpecifyKind(value,DateTimeKind.Utc);
    internal static CrearCobroPasarelaRequest Normalizar(CrearCobroPasarelaRequest req)
    {
        if(req.Moneda!="COP")throw new ArgumentException("Los cobros deben realizarse en COP.");
        if (req.Monto <= 0 || req.Monto > Maximo || decimal.Round(req.Monto,2) != req.Monto) throw new ArgumentException("El monto debe ser positivo y tener máximo dos decimales.");
        var email = Texto(req.CompradorEmail,254,false);
        if (email is not null && (!MailAddress.TryCreate(email,out var parsed) || parsed.Address != email)) throw new ArgumentException("Revisa el correo del comprador.");
        return req with { ReferenciaPedido = Texto(req.ReferenciaPedido,80,true)!, Descripcion = Texto(req.Descripcion,200,false),
            CompradorNombre = Texto(req.CompradorNombre,160,false), CompradorEmail = email, RetornoUrl = Texto(req.RetornoUrl,1000,false) };
    }
    private async Task<string?> ValidarRetornoAsync(string? url,long comercio,long aliado,long actor,long sede,
        long? integration,CancellationToken ct)
    {
        if (integration is long id)
        {
            var i = await db.PasarelaIntegraciones.AsNoTracking().SingleOrDefaultAsync(x => x.IdIntegracion == id && x.IdComercio == comercio
                && x.IdComercioAliado == aliado && x.Estado == "ACTIVE", ct)
                ?? throw new UnauthorizedAccessException("La integración no está activa.");
            if (i.IdEstablecimiento is null || i.IdEstablecimiento != sede || i.IdActorUsuario != actor)
                throw new UnauthorizedAccessException("La integración no corresponde a esta sede o usuario.");
            if (url is null) return null;
            if (!PasarelaCallbackPolicy.ValidReturnUrl(i.TiendaOrigen,url) || !Uri.TryCreate(url,UriKind.Absolute,out var uri))
                throw new ArgumentException("La URL de retorno debe pertenecer a la tienda registrada.");
            return uri!.AbsoluteUri;
        }
        if (url is null) return null;
        if (!UrlHttps(url,out var u) || !(config["XPAY_PASARELA_RETURN_ORIGINS"] ?? "").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries)
            .Any(x => Uri.TryCreate(x,UriKind.Absolute,out var origin) && MismoOrigen(u!,origin)))
            throw new ArgumentException("La URL de retorno no está autorizada para este comercio.");
        return u!.AbsoluteUri;
    }
    private async Task<string?> RetornoPersistidoValidoAsync(PasarelaCobro row, CancellationToken ct)
    {
        if (row.RetornoUrl is null) return null;
        // Return links are revalidated against the current registered origin.
        try { return await ValidarRetornoAsync(row.RetornoUrl,row.IdComercio,row.IdComercioAliado,row.IdUsuarioCreador,
            row.IdEstablecimiento,row.IdIntegracion,ct); }
        catch (Exception e) when (e is ArgumentException or UnauthorizedAccessException) { return null; }
    }
    internal static bool UrlHttps(string? url,out Uri? uri) => Uri.TryCreate(url,UriKind.Absolute,out uri)
        && uri.Scheme == "https" && string.IsNullOrEmpty(uri.UserInfo) && uri.HostNameType == UriHostNameType.Dns
        && !uri.Host.EndsWith(".localhost",StringComparison.OrdinalIgnoreCase) && !uri.Host.Equals("localhost",StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrEmpty(uri.Fragment) && string.IsNullOrEmpty(uri.Query);
    private static bool MismoOrigen(Uri a, Uri b) => a.Scheme == b.Scheme && a.IdnHost.Equals(b.IdnHost,StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;
    private string CheckoutBase() => UrlHttps(config["XPAY_PASARELA_CHECKOUT_BASE_URL"],out var uri) && uri!.AbsolutePath == "/"
        ? uri.GetLeftPart(UriPartial.Authority) : throw new PasarelaNoDisponibleException();
    private string ConfigId(string key) => Guid.TryParse(config[key],out var id) && id != Guid.Empty ? id.ToString("D") : throw new PasarelaNoDisponibleException();
    private static bool MismoId(string? a,string b) => Guid.TryParse(a,out var x) && Guid.TryParse(b,out var y) && x == y;
    private static string NuevoToken() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+','-').Replace('/','_');
    private static byte[] HashToken(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));
    private static string? Texto(string? text,int max,bool required)
    {
        text = text?.Trim();
        if (text is { Length: > 0 } && text.Length <= max && !text.Any(char.IsControl)) return text;
        if (!required && string.IsNullOrEmpty(text)) return null;
        throw new ArgumentException("Revisa los datos del cobro.");
    }
    private async Task LockSolicitudAsync(ComercioScope scope,Guid key,long? integration,bool fijo,CancellationToken ct)
    {
        if (await AppLockHelper.AdquirirAsync(db,$"XPAY:PASARELA:{scope.IdComercioExistente}:{scope.IdUsuario}:{integration}:{fijo}:{key:D}",ct) < 0)
            throw new IdempotencyUnavailableException("Estamos preparando el cobro. Conserva la misma solicitud.");
    }

    private static void ExigirPropietario(ComercioScope scope, long merchant, long ally, long location)
    {
        if (scope.IdComercioExistente != merchant || scope.IdComercioAliado != ally
            || scope.RolComercio != "ADMIN_COMERCIO" && scope.IdEstablecimiento != location)
            throw new UnauthorizedAccessException("El acceso al comercio cambió.");
    }

    private static (DateTime? Desde,DateTime? Hasta) Rango(FiltrosCobrosPasarela? f)
    {
        if(f?.Desde>f?.Hasta)throw new ArgumentException("Revisa el rango de fechas.");
        if(f?.Hasta==DateOnly.MaxValue)throw new ArgumentException("Revisa la fecha final.");
        return(f?.Desde is DateOnly a?DateTime.SpecifyKind(a.ToDateTime(TimeOnly.MinValue).AddHours(5),DateTimeKind.Utc):null,
            f?.Hasta is DateOnly b?DateTime.SpecifyKind(b.AddDays(1).ToDateTime(TimeOnly.MinValue).AddHours(5),DateTimeKind.Utc):null);
    }
    private static IQueryable<PasarelaCobro> AplicarFiltros(IQueryable<PasarelaCobro> q,ComercioScope scope,FiltrosCobrosPasarela? f)
    {
        if(f is null)return q;
        var (desde,hasta)=Rango(f);
        if(desde.HasValue)q=q.Where(x=>x.CreadoUtc>=desde.Value);
        if(hasta.HasValue)q=q.Where(x=>x.CreadoUtc<hasta.Value);
        if(f.IdEstablecimiento is long sede)
        {
            if(sede<=0||scope.RolComercio!="ADMIN_COMERCIO"&&scope.IdEstablecimiento!=sede)throw new UnauthorizedAccessException();
            q=q.Where(x=>x.IdEstablecimiento==sede);
        }
        if(f.Canal is not null)
        {
            if(f.Canal is not ("POS" or "API"))throw new ArgumentException("Canal inválido.");
            q=f.Canal=="API"?q.Where(x=>x.IdIntegracion!=null):q.Where(x=>x.IdIntegracion==null);
        }
        if(f.ReferenciaPedido is not null)
        {
            var reference=Texto(f.ReferenciaPedido,80,true)!;q=q.Where(x=>x.ReferenciaPedido.Contains(reference));
        }
        if(f.Estado is not null)
        {
            if(f.Estado is not ("CREATING" or "PENDING" or "PAID" or "EXPIRED" or "CANCELLED" or "REVIEW" or "GENERATION_UNCERTAIN"))throw new ArgumentException("Estado inválido.");
            var now=DateTime.UtcNow;
            if(f.Estado=="EXPIRED")q=q.Where(x=>x.Estado=="EXPIRED"||(x.Estado=="PENDING"||x.Estado=="CREATING"||x.Estado=="GENERATION_UNCERTAIN")&&x.VenceUtc<=now);
            else if(f.Estado is "PENDING" or "CREATING" or "GENERATION_UNCERTAIN")q=q.Where(x=>x.Estado==f.Estado&&x.VenceUtc>now);
            else q=q.Where(x=>x.Estado==f.Estado);
        }
        return q;
    }
}
