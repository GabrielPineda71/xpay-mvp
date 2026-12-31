using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.DTOs;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;

namespace Xpay.Api.Services;

public sealed class WalletRecargaBrebQrService(
    XpayDbContext db, IConfiguration config, IPassportQrClient qrClient,
    IPassportHttpClient http, IPassportCustomerAccountClient accounts,
    ControlOperacionesFinancieras control, IPasarelaQrRecoveryClient recovery)
{
    // This window only delays GET recovery. It never authorizes another POST
    // for the same row/reference after an uncertain creation.
    public static readonly TimeSpan VentanaReintento = TimeSpan.FromSeconds(60);
    private const int MaxPaginasRecuperacion = 50;

    public async Task<WalletRecargaBrebQrResponse?> ObtenerAsync(long idPersona, long idUsuario, CancellationToken ct = default)
    {
        var wallet = await ObtenerWalletAsync(idPersona, idUsuario, ct);
        var qr = await VigenteAsync(wallet.IdWallet, ct);
        if (qr is null) return null;
        ValidarDestino(qr);
        if (PuedeConsultarCreacion(qr)) qr = await RecuperarAsync(qr, ct);
        return await RespuestaAsync(qr, ct);
    }

    public async Task<WalletRecargaBrebQrResponse> GenerarAsync(long idPersona, long idUsuario, CancellationToken ct = default)
    {
        control.ExigirInterruptor();
        var wallet = await ObtenerWalletAsync(idPersona, idUsuario, ct);
        var cuentas = await db.LedgerCuentas.CountAsync(c => c.IdUnidadNegocio == wallet.IdUnidadNegocio
            && c.Estado == "ACTIVA" && (c.Codigo == "110103" || c.Codigo == "210101"), ct);
        if (cuentas != 2)
            throw new InvalidOperationException("La Wallet requiere configuración contable antes de habilitar la recarga.");
        var accountId = ConfigurarId(PassportOptions.EnvOperationalAccountId);
        var customerId = ConfigurarId(PassportOptions.EnvOperationalCustomerId);
        var keyId = ConfigurarId(PassportOptions.EnvCollectionKeyId);
        WalletRecargaBrebQr qr;
        var consultarExistente = false;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await BloquearAsync(wallet.IdWallet, ct);
            var anterior = await db.WalletRecargaBrebQrs.SingleOrDefaultAsync(q => q.IdWallet == wallet.IdWallet && q.EsVigente, ct);
            if (anterior is not null)
            {
                await db.Entry(anterior).ReloadAsync(ct);
                ValidarDestino(anterior);
                if (anterior.Estado == "ACTIVO" && CiudadPublicable(anterior.QrCodeData))
                {
                    await tx.CommitAsync(ct);
                    return await RespuestaAsync(anterior, ct);
                }
                if (anterior.Estado == "GENERANDO")
                {
                    if (!PuedeConsultarCreacion(anterior))
                        throw new InvalidOperationException("La generación del QR está en curso. Actualiza su estado en un momento.");
                    consultarExistente = true;
                }
            }
            if (consultarExistente) qr = anterior!;
            else
            {
                // Retain every old ID, reference and payload for late payments.
                // Flush the old bit before INSERT so SQL's filtered unique
                // index sees only one current row, within this same transaction.
                if (anterior is not null)
                {
                    anterior.EsVigente = false;
                    await db.SaveChangesAsync(ct);
                }
                var now = DateTime.UtcNow;
                qr = new WalletRecargaBrebQr
                {
                    IdWallet = wallet.IdWallet, IdUsuario = idUsuario, EsVigente = true,
                    Referencia = "W" + LibranzaRecaudoReferencia.Generar(), FechaCreacion = now,
                    Estado = "GENERANDO", FechaIntento = now,
                    PassportAccountId = accountId, PassportCustomerId = customerId, PassportKeyId = keyId,
                };
                db.WalletRecargaBrebQrs.Add(qr);
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        if (consultarExistente) return await RespuestaAsync(await RecuperarAsync(qr, ct), ct);

        var creacionEnviada = false;
        try
        {
            await VerificarDestinoAsync(qr, ct);
            // A new row/reference was durably reserved before this sole POST.
            creacionEnviada = true;
            var response = await EtapaAsync("CREATE", () => qrClient.CreateQrCodeAsync(new PassportCreateQrCodeRequest(
                keyId, customerId, PassportQrType.STATIC, PassportQrChannel.MPOS)
            {
                QrCodeReference = qr.Referencia,
                AdditionalInfo = new PassportQrAdditionalInfoRequest("06", Terminal(wallet.IdWallet)),
                Vat = new PassportQrVatRequest(PassportQrVatType.FIXED, "0.00", "0.00"),
                Inc = new PassportQrIncRequest(PassportQrVatType.FIXED, "0.00"),
            }, ct));
            EtapaValidacion(() => ValidarRespuesta(response, qr));
            return await RespuestaAsync(await PublicarAsync(qr, response, ct), ct);
        }
        catch (Exception ex) when (FalloDefinitivo(ex, creacionEnviada))
        {
            await LiberarIntentoAsync(qr.IdWallet, qr.IdRecargaQr, qr.FechaIntento);
            throw;
        }
    }

    private async Task<WalletRecargaBrebQr> RecuperarAsync(WalletRecargaBrebQr original, CancellationToken ct)
    {
        // Scan only authenticated GETs under one coherent, bounded snapshot.
        // No match, incomplete scans or contradictions never authorize a POST.
        var candidatos = new HashSet<string>(StringComparer.Ordinal);
        var observados = new HashSet<string>(StringComparer.Ordinal);
        int? paginas = null, elementos = null;
        string? snapshot = null;
        var leidos = 0;
        for (var pagina = 1; pagina <= (paginas ?? 1); pagina++)
        {
            var response = await EtapaAsync("RECOVERY_LIST", () => recovery.ListarAsync(original.PassportCustomerId, original.PassportKeyId, true, pagina, snapshot, ct));
            var info = response.PaginationInfo;
            var vacio = pagina == 1 && response.QrCodes?.Count == 0 && info is { CurrentPage: 0, TotalPages: 0, TotalElements: 0 };
            if (response.QrCodes is null || response.QrCodes.Count > 25 || info?.TotalPages is not int totalPaginas
                || totalPaginas < 0 || totalPaginas > MaxPaginasRecuperacion || info.TotalElements is not int totalElementos
                || totalElementos < 0 || totalElementos > MaxPaginasRecuperacion * 25
                || !vacio && info.CurrentPage != pagina || totalPaginas == 0 && !vacio
                || paginas.HasValue && paginas != totalPaginas || elementos.HasValue && elementos != totalElementos
                || pagina > 1 && snapshot != info.FirstRequestTimestamp)
                throw new PassportProtocolException("El listado QR requiere revisión antes de recuperar esta emisión.");
            if (totalPaginas > 1)
            {
                if (string.IsNullOrWhiteSpace(info.FirstRequestTimestamp))
                    throw new PassportProtocolException("El listado QR no conserva un corte verificable.");
                _ = PasarelaQrRecoveryClient.DescomponerSnapshot(info.FirstRequestTimestamp);
            }
            paginas ??= totalPaginas; elementos ??= totalElementos; snapshot ??= info.FirstRequestTimestamp;
            leidos += response.QrCodes.Count;
            foreach (var candidate in response.QrCodes)
            {
                var candidatoId = IdQr(candidate.Id);
                if (!observados.Add(candidatoId))
                    throw new PassportProtocolException("El listado QR repite identificadores y requiere revisión.");
                if (LibranzaRecaudoReferencia.ExtraerDePassport(candidate.QrCodeReference) != original.Referencia) continue;
                EtapaValidacion(() => ValidarRespuesta(candidate, original));
                candidatos.Add(candidatoId);
                if (candidatos.Count > 1)
                    throw new PassportProtocolException("La referencia QR no identifica una única emisión. Requiere revisión.");
            }
        }
        if (leidos != elementos)
            throw new PassportProtocolException("No se pudo completar el listado QR para esta referencia.");
        if (candidatos.Count == 0) return await VigenteAsync(original.IdWallet, ct)
            ?? throw new InvalidOperationException("El QR de recarga requiere revisión.");
        var id = candidatos.Single();
        var found = await EtapaAsync("RECOVERY_GET", () => recovery.ObtenerAsync(id, ct));
        EtapaValidacion(() => ValidarRespuesta(found, original));
        if (IdQr(found.Id) != id)
            throw new PassportProtocolException("La emisión QR recuperada no coincide con la referencia.");
        await VerificarDestinoAsync(original, ct);
        return await PublicarAsync(original, found, ct);
    }

    private async Task VerificarDestinoAsync(WalletRecargaBrebQr qr, CancellationToken ct)
    {
        ValidarDestino(qr);
        var key = await EtapaAsync("KEY", () => http.GetAsync<PassportKeyResponse>($"/v1/keys/{qr.PassportKeyId}", ct));
        var account = await EtapaAsync("ACCOUNT", () => accounts.RetrieveAccountAsync(qr.PassportAccountId, ct));
        if (key is null || !MismoId(key.Id, qr.PassportKeyId) || key.Status != "ACTIVE" || !MismoId(key.AccountId, qr.PassportAccountId)
            || !MismoId(account.Id, qr.PassportAccountId) || account.Status != "ACTIVE" || !MismoId(account.CustomerId, qr.PassportCustomerId))
            throw new PassportProtocolException("No se pudo verificar el destino de recaudo de XPAY.");
    }

    private static void ValidarRespuesta(PassportQrCodeResponse response, WalletRecargaBrebQr qr)
    {
        _ = IdQr(response.Id);
        if (string.IsNullOrWhiteSpace(response.QrCodeData) || response.QrCodeData.Length > 4000
            || LibranzaRecaudoReferencia.ExtraerDePassport(response.QrCodeReference) != qr.Referencia
            || response.Type != "STATIC" || response.Status != "ACTIVE" || response.Amount is not null
            || response.Channel is not null && response.Channel != "MPOS"
            || response.KeyId is not null && !MismoId(response.KeyId, qr.PassportKeyId)
            || response.CustomerId is not null && !MismoId(response.CustomerId, qr.PassportCustomerId)
            || response.AdditionalInfo is not null && (response.AdditionalInfo.TransactionPurpose != "06" || response.AdditionalInfo.TerminalLabel != Terminal(qr.IdWallet))
            || !CiudadPublicable(response.QrCodeData))
            throw new PassportProtocolException("Passport devolvió un QR distinto al solicitado o sin ciudad actualizada verificable.");
    }

    private async Task<WalletRecargaBrebQr> PublicarAsync(WalletRecargaBrebQr intento, PassportQrCodeResponse response, CancellationToken ct)
    {
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BloquearAsync(intento.IdWallet, ct);
        var actual = await db.WalletRecargaBrebQrs.SingleOrDefaultAsync(q => q.IdWallet == intento.IdWallet && q.EsVigente, ct)
            ?? throw new InvalidOperationException("El QR de recarga requiere revisión.");
        if (actual.IdRecargaQr == intento.IdRecargaQr && actual.Referencia == intento.Referencia
            && actual.Estado == "GENERANDO" && actual.FechaIntento == intento.FechaIntento)
        {
            actual.PassportQrId = response.Id;
            actual.QrCodeData = response.QrCodeData;
            actual.Estado = "ACTIVO";
            actual.FechaGeneracion = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return actual;
    }

    private static bool FalloDefinitivo(Exception error, bool creacionEnviada) =>
        !creacionEnviada || error is ArgumentException or PassportConfigurationException
            or PassportAuthenticationException
            or PassportTransportException { StatusCode: >= 400 and < 500 and not 408 };

    private async Task LiberarIntentoAsync(long idWallet, long idQr, DateTime? intento)
    {
        using var limpieza = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = limpieza.Token;
        db.ChangeTracker.Clear();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await BloquearAsync(idWallet, ct);
        var qr = await db.WalletRecargaBrebQrs.SingleAsync(q => q.IdRecargaQr == idQr && q.IdWallet == idWallet, ct);
        if (qr.EsVigente && qr.Estado == "GENERANDO" && qr.FechaIntento == intento)
        {
            qr.Estado = "PENDIENTE";
            qr.FechaIntento = null;
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }

    private Task<WalletRecargaBrebQr?> VigenteAsync(long idWallet, CancellationToken ct) =>
        db.WalletRecargaBrebQrs.AsNoTracking().SingleOrDefaultAsync(q => q.IdWallet == idWallet && q.EsVigente, ct);

    private static bool PuedeConsultarCreacion(WalletRecargaBrebQr qr) => qr.Estado == "GENERANDO"
        && qr.FechaIntento is DateTime intento && intento <= DateTime.UtcNow - VentanaReintento;
    private static bool CiudadPublicable(string? contenido) => PassportQrCityPolicy.TryObtenerCiudad(contenido, out var ciudad)
        && !string.IsNullOrWhiteSpace(ciudad) && !PassportQrCityPolicy.RequiereRenovacion(contenido);
    private static string Terminal(long idWallet) => "W" + idWallet.ToString(CultureInfo.InvariantCulture);
    private static async Task<T> EtapaAsync<T>(string etapa, Func<Task<T>> action)
    {
        try { return await action(); }
        catch (Exception error) { if (!error.Data.Contains("WalletQrStage")) error.Data["WalletQrStage"] = etapa; throw; }
    }
    private static void EtapaValidacion(Action action)
    {
        try { action(); }
        catch (Exception error) { if (!error.Data.Contains("WalletQrStage")) error.Data["WalletQrStage"] = "VALIDATE"; throw; }
    }
    private static string IdQr(string? value) => Guid.TryParse(value, out var id) && id != Guid.Empty
        ? id.ToString("D") : throw new PassportProtocolException("El identificador de la emisión QR no es verificable.");

    private async Task<Wallet> ObtenerWalletAsync(long idPersona, long idUsuario, CancellationToken ct) =>
        await db.Wallets.AsNoTracking().SingleOrDefaultAsync(w => w.IdPersona == idPersona
            && w.TipoWallet == "PERSONA" && w.Estado == "ACTIVA"
            && db.Usuarios.Any(u => u.IdUsuario == idUsuario && u.IdPersona == idPersona && u.Estado == "ACTIVO"), ct)
        ?? throw new KeyNotFoundException("No se encontró una Wallet activa.");

    private async Task<WalletRecargaBrebQrResponse> RespuestaAsync(WalletRecargaBrebQr qr, CancellationToken ct)
    {
        var recargas = await db.WalletRecargasBreb.AsNoTracking().Where(r => r.IdWallet == qr.IdWallet)
            .OrderByDescending(r => r.Fecha).ThenByDescending(r => r.IdRecarga).Take(20)
            .Select(r => new WalletRecargaBrebItemResponse(r.IdRecarga, r.Valor, r.Fecha, r.Estado)).ToListAsync(ct);
        var requiereRenovacion = qr.EsVigente && qr.Estado != "GENERANDO" && !CiudadPublicable(qr.QrCodeData)
            && qr.QrCodeData is not null;
        var estado = requiereRenovacion ? "RENOVACION_REQUERIDA" : qr.Estado;
        var contenido = qr.EsVigente && qr.Estado == "ACTIVO" && CiudadPublicable(qr.QrCodeData) ? qr.QrCodeData : null;
        return new WalletRecargaBrebQrResponse(qr.IdRecargaQr, qr.Referencia, contenido, estado, recargas);
    }

    private string ConfigurarId(string key) => Guid.TryParse(config[key], out var id) && id != Guid.Empty
        ? id.ToString("D") : throw new PassportConfigurationException($"{key} no está configurado.");

    private void ValidarDestino(WalletRecargaBrebQr qr)
    {
        if (qr.PassportAccountId != ConfigurarId(PassportOptions.EnvOperationalAccountId)
            || qr.PassportCustomerId != ConfigurarId(PassportOptions.EnvOperationalCustomerId)
            || qr.PassportKeyId != ConfigurarId(PassportOptions.EnvCollectionKeyId))
            throw new InvalidOperationException("El destino de este QR requiere revisión antes de volver a usarlo.");
    }

    private static bool MismoId(string? value, string expected) =>
        Guid.TryParse(value, out var id) && id.ToString("D") == expected;

    private async Task BloquearAsync(long idWallet, CancellationToken ct)
    {
        if (await AppLockHelper.AdquirirAsync(db, $"XPAY:WALLET_RECARGA_QR:{idWallet}", ct) < 0)
            throw new InvalidOperationException("Otra solicitud está preparando el QR. Intenta de nuevo.");
    }
}
