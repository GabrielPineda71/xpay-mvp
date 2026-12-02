using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Xpay.Api.Common;

// Fase 71.2-E-G: construye el request_hash normalizado documentado en
// docs/security/FASE_71.2_E_B_AUTORIZACION_IDOR.md §16.8 — SortedDictionary
// con StringComparer.Ordinal garantiza orden alfabético fijo e
// independiente de la cultura del servidor (nunca se depende del orden de
// inserción ni de reflection sobre un tipo anónimo). Los valores resueltos
// por el servidor (idUsuario, idWalletOrigen/idWalletPagadora) nunca
// provienen de un campo que el cliente pudiera enviar — esos campos ya no
// existen en TransferenciaWalletRequest/PagoQrRequest desde 71.2-E-C/D.
public static class IdempotencyHashHelper
{
    // v2: incluye el destinatario confirmado — repetir la clave con otro
    // destinatario esperado es un payload distinto, nunca un replay.
    public static byte[] ComputeTransferenciaHash(long idUsuario, long idWalletOrigen, long idWalletDestino, decimal valor, string? descripcion, string usuarioDestinoEsperado) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "wallets.transferencia.v2",
            ["idUsuario"] = idUsuario,
            ["idWalletOrigen"] = idWalletOrigen,
            ["idWalletDestino"] = idWalletDestino,
            ["valor"] = NormalizarValorExacto(valor),
            ["descripcion"] = NormalizarTexto(descripcion),
            ["usuarioDestinoEsperado"] = NormalizarTexto(usuarioDestinoEsperado),
        });

    public static byte[] ComputePagoQrHash(long idUsuario, long idWalletPagadora, string codigoQr, decimal valor, string? descripcion) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "qr.pagar.v1",
            ["idUsuario"] = idUsuario,
            ["idWalletPagadora"] = idWalletPagadora,
            ["codigoQr"] = codigoQr,
            ["valor"] = NormalizarValorExacto(valor),
            ["descripcion"] = NormalizarTexto(descripcion),
        });

    // XPAY-712 - desembolso AVANCE_WALLET. idUsuario lo resuelve el servidor
    // desde el JWT; tipo/monto/plazo/frecuencia son la intencion del cliente.
    public static byte[] ComputeAvanceWalletHash(long idUsuario, string tipoUtilizacion, decimal valorCapital, int plazoMeses, string? frecuencia) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "cartera.avance_wallet.v1",
            ["idUsuario"] = idUsuario,
            ["tipoUtilizacion"] = NormalizarTexto(tipoUtilizacion)?.ToUpperInvariant(),
            ["valorCapital"] = NormalizarValor(valorCapital),
            ["plazoMeses"] = plazoMeses,
            ["frecuencia"] = NormalizarTexto(frecuencia)?.ToUpperInvariant(),
        });

    // P0 anticipo - desembolso de anticipo de sueldo. idUsuario lo resuelve el
    // servidor desde el JWT; valor y fecha simulada (solo no productivo, ya
    // normalizada a ISO por el controller) son la intencion del cliente.
    public static byte[] ComputeAnticipoLibranzaHash(long idUsuario, decimal valorSolicitado, string? fechaSimulada) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "libranza.anticipo_desembolso.v1",
            ["idUsuario"] = idUsuario,
            ["valorSolicitado"] = NormalizarValorExacto(valorSolicitado),
            ["fechaSimulada"] = NormalizarTexto(fechaSimulada),
        });

    // La identidad de la intención no incluye PIN, token ni resolución bancaria.
    // Antes de guardar decimal(18,2), rechaza precisión que SQL redondearía.
    public static byte[] ComputeRetiroBrebHash(long idUsuario, decimal monto) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "breb.retiro_real.v1",
            ["idUsuario"] = idUsuario,
            ["monto"] = NormalizarValorExacto(monto),
        });

    public static byte[] ComputePagoCuotaWalletHash(long idUsuario, long idUtilizacion, decimal valorPago) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "cartera.pago_cuota_wallet.v1",
            ["idUsuario"] = idUsuario,
            ["idUtilizacion"] = idUtilizacion,
            ["valorPago"] = NormalizarValorExacto(valorPago),
        });

    public static byte[] ComputeCompraQrCupoHash(long idUsuario, string codigoQr, decimal valor, int plazoMeses, string? frecuencia) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "cartera.compra_qr_cupo.v1",
            ["idUsuario"] = idUsuario,
            ["codigoQr"] = NormalizarTexto(codigoQr),
            ["valor"] = NormalizarValorExacto(valor),
            ["plazoMeses"] = plazoMeses,
            ["frecuencia"] = NormalizarTexto(frecuencia)?.ToUpperInvariant(),
        });

    public static byte[] ComputeRecargaEfectivoComercioHash(long idUsuarioCajero, long idUsuarioWallet, decimal valor, string? observaciones) =>
        ComputeHash(new SortedDictionary<string, object?>(StringComparer.Ordinal)
        {
            ["op"] = "wallets.recarga_efectivo_comercio.v1",
            ["idUsuarioCajero"] = idUsuarioCajero,
            ["idUsuarioWallet"] = idUsuarioWallet,
            ["valor"] = NormalizarValorExacto(valor),
            ["observaciones"] = NormalizarTexto(observaciones),
        });

    private static string NormalizarValorExacto(decimal valor)
    {
        if (decimal.Round(valor, 2) != valor)
            throw new ArgumentException("El monto admite como máximo dos decimales.");
        return NormalizarValor(valor);
    }

    // Formato invariante, dos decimales fijos — evita que variaciones de
    // cultura/formato produzcan hashes distintos para el mismo valor.
    private static string NormalizarValor(decimal valor) => valor.ToString("F2", CultureInfo.InvariantCulture);

    // Trim explícito; null se preserva como null (nunca colapsa a cadena
    // vacía) para que "sin descripción" y "descripción vacía enviada
    // explícitamente" produzcan hashes distintos.
    private static string? NormalizarTexto(string? valor) => valor?.Trim();

    private static byte[] ComputeHash(SortedDictionary<string, object?> payload)
    {
        var json = JsonSerializer.Serialize(payload);
        var bytes = Encoding.UTF8.GetBytes(json);
        return SHA256.HashData(bytes);
    }
}
