using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

public static class WalletRecargaBrebInboxMapping
{
    public static void MapWalletRecargaBrebInbox(this ModelBuilder b)
    {
        b.Entity<WalletRecargaBrebInbox>(e =>
        {
            e.ToTable("wallet_recargas_breb_inbox");e.HasKey(x=>x.IdInbox);
            e.Property(x=>x.IdInbox).HasColumnName("id_inbox");
            e.Property(x=>x.PassportPaymentId).HasColumnName("passport_payment_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x=>x.PassportAccountId).HasColumnName("passport_account_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x=>x.ReferenciaQr).HasColumnName("referencia_qr").HasMaxLength(100);
            e.Property(x=>x.Valor).HasColumnName("valor").HasPrecision(18,2);
            e.Property(x=>x.Moneda).HasColumnName("moneda").HasMaxLength(3).IsUnicode(false);
            e.Property(x=>x.Direccion).HasColumnName("direccion").HasMaxLength(16).IsUnicode(false);
            e.Property(x=>x.EstadoPassport).HasColumnName("estado_passport").HasMaxLength(24).IsUnicode(false);
            e.Property(x=>x.Fuente).HasColumnName("fuente").HasMaxLength(24).IsUnicode(false);
            e.Property(x=>x.Estado).HasColumnName("estado").HasMaxLength(24).IsUnicode(false);
            e.Property(x=>x.Motivo).HasColumnName("motivo").HasMaxLength(80).IsUnicode(false);
            e.Property(x=>x.Conflicto).HasColumnName("conflicto");
            e.Property(x=>x.IdWallet).HasColumnName("id_wallet");e.Property(x=>x.IdRecarga).HasColumnName("id_recarga");
            e.Property(x=>x.IdEventoFirmado).HasColumnName("id_evento_firmado");
            e.Property(x=>x.FechaCreacion).HasColumnName("fecha_creacion");e.Property(x=>x.FechaUltimaConsulta).HasColumnName("fecha_ultima_consulta");e.Property(x=>x.FechaActualizacion).HasColumnName("fecha_actualizacion");
            e.Property(x=>x.FechaLiquidacionPassport).HasColumnName("fecha_liquidacion_passport");
            e.Property(x=>x.FechaUltimoIntento).HasColumnName("fecha_ultimo_intento");
            e.Property(x=>x.IdUsuarioAsignado).HasColumnName("id_usuario_asignado");e.Property(x=>x.AsignadoPor).HasColumnName("asignado_por");e.Property(x=>x.ReferenciaSoporte).HasColumnName("referencia_soporte").HasMaxLength(200);
            e.HasIndex(x=>x.PassportPaymentId).IsUnique().HasDatabaseName("uq_wrbi_pago");
        });
        b.Entity<WalletRecargaBrebCursor>(e =>
        {
            e.ToTable("wallet_recargas_breb_cursor");e.HasKey(x=>x.PassportAccountId);
            e.Property(x=>x.PassportAccountId).HasColumnName("passport_account_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x=>x.DesdeUtc).HasColumnName("desde_utc");e.Property(x=>x.VentanaHastaUtc).HasColumnName("ventana_hasta_utc");
            e.Property(x=>x.Pagina).HasColumnName("pagina");e.Property(x=>x.PrimerTimestamp).HasColumnName("primer_timestamp").HasMaxLength(60).IsUnicode(false);
            e.Property(x=>x.LeaseHastaUtc).HasColumnName("lease_hasta_utc");e.Property(x=>x.LeaseId).HasColumnName("lease_id");e.Property(x=>x.ProximaConsultaUtc).HasColumnName("proxima_consulta_utc");
            e.Property(x=>x.UltimoError).HasColumnName("ultimo_error").HasMaxLength(80).IsUnicode(false);e.Property(x=>x.FechaActualizacion).HasColumnName("fecha_actualizacion");
        });
    }
}
