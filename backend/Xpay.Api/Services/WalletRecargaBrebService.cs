using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;

namespace Xpay.Api.Services;

public sealed record ResultadoRecargaBreb(string Resultado, long? IdRecarga);

public sealed class WalletRecargaBrebService(
    XpayDbContext db, IConfiguration config, ControlOperacionesFinancieras control,
    IPassportPaymentClient passport, ILogger<WalletRecargaBrebService> logger,
    WalletRecargaBrebInboxService? inbox = null)
{
    public async Task<ResultadoRecargaBreb?> ProcesarEventoEntranteAsync(
        PassportInboundEventKind kind, string paymentId, bool signatureValid, long idEvento,
        CancellationToken ct = default)
    {
        if (!PassportInboundEventClassifier.IsInbound(kind)) return null;
        if (!signatureValid) return new ResultadoRecargaBreb("FIRMA_NO_VALIDA_SIN_EFECTO", null);
        if (!Guid.TryParseExact(paymentId, "D", out var guid) || guid == Guid.Empty) return null;
        paymentId = guid.ToString("D");
        var aplicada = await db.WalletRecargasBreb.AsNoTracking().SingleOrDefaultAsync(r => r.PassportPaymentId == paymentId, ct);
        if (aplicada is not null) return new ResultadoRecargaBreb("YA_APLICADA", aplicada.IdRecarga);
        var datos = await RecolectarAsync(paymentId, ct);
        if (!datos.TieneLiquidacion) return new ResultadoRecargaBreb("PENDIENTE_DATOS", null);
        var motor = inbox ?? new WalletRecargaBrebInboxService(db, config, control, passport,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<WalletRecargaBrebInboxService>.Instance);
        var pago = new PassportPaymentResponse
        {
            Id = paymentId, Status = "SETTLED", Direction = "INBOUND",
            QrCodeReference = datos.Referencias.FirstOrDefault(), AccountId = datos.Cuentas.FirstOrDefault(),
            Amount = datos.Montos.Count == 0 && datos.Monedas.Count == 0 ? null : new PassportPaymentAmountResponse
            { Value = datos.Montos.Count == 0 ? null : datos.Montos.First(), Currency = datos.Monedas.FirstOrDefault() },
        };
        var resultado = await motor.RegistrarWebhookAsync(paymentId, pago, datos.IdEventoSettled!.Value, datos.Conflicto, ct);
        if (!datos.Completos && !datos.Conflicto && resultado.IdRecarga is null)
        {
            resultado = await motor.ConciliarPagoAutenticadoAsync(paymentId, ct);
            var caso = await motor.ObtenerCasoAsync(resultado.IdCaso, ct);
            if (caso?.Motivo is "DATOS_INCOMPLETOS" or "PAGO_NO_LIQUIDADO"
                or "PASARELA_DATOS_PENDIENTES" or "PASARELA_LIQUIDACION_PENDIENTE")
                throw new InvalidOperationException("Passport aún está completando los datos de la recarga. Se reintentará la notificación.");
        }
        logger.LogInformation("RECARGA_BREB_WEBHOOK caso={Caso} estado={Estado}",resultado.IdCaso,resultado.Estado);
        return new ResultadoRecargaBreb(resultado.Estado, resultado.IdRecarga);
    }

    private async Task<DatosPago> RecolectarAsync(string paymentId, CancellationToken ct)
    {
        var eventos = await db.PassportWebhookEvents.AsNoTracking()
            .Where(e => e.PassportPaymentId == paymentId && e.SignatureValid)
            .OrderBy(e => e.IdEvent).ToListAsync(ct);
        var datos = new DatosPago();
        foreach (var evento in eventos)
        {
            var settled = string.Equals(evento.EventType, PassportInboundEventClassifier.EventInboundSettled,
                StringComparison.OrdinalIgnoreCase);
            if (settled) datos.IdEventoSettled ??= evento.IdEvent;
            if (string.IsNullOrWhiteSpace(evento.PayloadSanitizedJson)) continue;
            try
            {
                using var doc = JsonDocument.Parse(evento.PayloadSanitizedJson);
                var o = doc.RootElement;
                datos.Agregar(Str(o, "qr_code_reference"), Str(o, "account_id"),
                    Str(o, "amount_value"), Str(o, "amount_currency"));
                if (settled && Str(o, "status") is { } status && status != "SETTLED") datos.Invalido = true;
                if (string.Equals(evento.EventType, PassportInboundEventClassifier.EventInboundRejected,
                    StringComparison.OrdinalIgnoreCase)) datos.Rechazado = true;
            }
            catch (JsonException) { datos.Invalido = true; }
        }
        return datos;
    }

    private static string? Str(JsonElement root, string key) => root.TryGetProperty(key, out var value)
        && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()) ? value.GetString() : null;

    private static bool EsReferenciaWallet(string value) => value.Length == 17 && value[0] == 'W'
        && LibranzaRecaudoReferencia.EsValida(value);

    private sealed class DatosPago
    {
        public HashSet<string> Referencias { get; } = [];
        public HashSet<string> Cuentas { get; } = [];
        public HashSet<decimal> Montos { get; } = [];
        public HashSet<string> Monedas { get; } = [];
        public long? IdEventoSettled { get; set; }
        public bool Invalido { get; set; }
        public bool Rechazado { get; set; }
        public bool TieneLiquidacion => IdEventoSettled is not null;
        public bool Conflicto => Invalido || Rechazado && TieneLiquidacion
            || Referencias.Count > 1 || Cuentas.Count > 1 || Montos.Count > 1 || Monedas.Count > 1;
        public bool Completos => Referencias.Count == 1 && Cuentas.Count == 1 && Montos.Count == 1 && Monedas.Count == 1;

        public void Agregar(string? referencia, string? cuenta, string? monto, string? moneda)
        {
            if (!string.IsNullOrWhiteSpace(referencia))
                Referencias.Add(LibranzaRecaudoReferencia.ExtraerDePassport(referencia) ?? referencia);
            if (!string.IsNullOrWhiteSpace(cuenta))
            {
                if (Guid.TryParse(cuenta, out var id) && id != Guid.Empty) Cuentas.Add(id.ToString("D"));
                else Invalido = true;
            }
            if (!string.IsNullOrWhiteSpace(monto))
            {
                if (decimal.TryParse(monto, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var valor))
                    Montos.Add(valor);
                else Invalido = true;
            }
            if (!string.IsNullOrWhiteSpace(moneda)) Monedas.Add(moneda);
        }
    }
}
