using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

public partial class XpayDbContext
{
    public DbSet<TesoreriaAporte> TesoreriaAportes => Set<TesoreriaAporte>();
    private static void ConfigurarTesoreriaAportes(ModelBuilder b)
    {
        b.Entity<TesoreriaAporte>(e => {
            e.ToTable("tesoreria_aportes", t => t.HasTrigger("TR_tes_aporte_inmutable")); e.HasKey(x => x.IdAporte);
            e.Property(x => x.IdAporte).HasColumnName("id_aporte").ValueGeneratedOnAdd();
            e.Property(x => x.IdOperacion).HasColumnName("id_operacion");
            e.Property(x => x.IdInbox).HasColumnName("id_inbox");
            e.Property(x => x.IdCuentaOperativa).HasColumnName("id_cuenta_operativa");
            e.Property(x => x.IdUsuarioActor).HasColumnName("id_usuario_actor");
            e.Property(x => x.RequestHash).HasColumnName("request_hash").HasColumnType("binary(32)");
            e.Property(x => x.PassportPaymentId).HasColumnName("passport_payment_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.AccountIdFingerprint).HasColumnName("account_id_fingerprint").HasMaxLength(12);
            e.Property(x => x.Ambiente).HasColumnName("ambiente").HasMaxLength(20);
            e.Property(x => x.Origen).HasColumnName("origen").HasMaxLength(30);
            e.Property(x => x.Valor).HasColumnName("valor").HasColumnType("decimal(18,2)");
            e.Property(x => x.Moneda).HasColumnName("moneda").HasMaxLength(3);
            e.Property(x => x.ReferenciaSoporte).HasColumnName("referencia_soporte").HasMaxLength(200);
            e.Property(x => x.IdTransaccionLedger).HasColumnName("id_transaccion_ledger");
            e.Property(x => x.FechaAplicacion).HasColumnName("fecha_aplicacion").HasColumnType("datetime2(7)");
            e.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(20);
            e.HasIndex(x => x.IdOperacion).IsUnique(); e.HasIndex(x => x.IdInbox).IsUnique();
            e.HasIndex(x => x.PassportPaymentId).IsUnique(); e.HasIndex(x => x.IdTransaccionLedger).IsUnique();
            e.HasOne<WalletRecargaBrebInbox>().WithMany().HasForeignKey(x => x.IdInbox).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<CuentaOperativa>().WithMany().HasForeignKey(x => x.IdCuentaOperativa).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuarioActor).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<LedgerTransaccion>().WithMany().HasForeignKey(x => x.IdTransaccionLedger).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PassportInboundAsignacion>().WithMany().HasForeignKey(x => x.PassportPaymentId).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
