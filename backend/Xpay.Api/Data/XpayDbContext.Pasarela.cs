using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

public partial class XpayDbContext
{
    public DbSet<PasarelaCobro> PasarelaCobros => Set<PasarelaCobro>();
    public DbSet<PasarelaPago> PasarelaPagos => Set<PasarelaPago>();
    public DbSet<PasarelaQrFijo> PasarelaQrsFijos => Set<PasarelaQrFijo>();
    public DbSet<PassportInboundAsignacion> PassportInboundAsignaciones => Set<PassportInboundAsignacion>();
    public DbSet<PasarelaQrRecuperacion> PasarelaQrRecuperaciones => Set<PasarelaQrRecuperacion>();

    private static void ConfigurarPasarela(ModelBuilder b)
    {
        b.Entity<PasarelaQrRecuperacion>(e=>
        {
            e.ToTable("comercio_pasarela_qr_recuperaciones");e.HasKey(x=>x.IdRecuperacion);
            e.Property(x=>x.IdRecuperacion).HasColumnName("id_recuperacion");
            e.Property(x=>x.IdCobro).HasColumnName("id_cobro");e.Property(x=>x.IdQrFijo).HasColumnName("id_qr_fijo");
            e.Property(x=>x.Pagina).HasColumnName("pagina");e.Property(x=>x.Snapshot).HasColumnName("snapshot").HasMaxLength(64).IsUnicode(false);
            e.Property(x=>x.TotalPaginas).HasColumnName("total_paginas");e.Property(x=>x.TotalElementos).HasColumnName("total_elementos");
            e.Property(x=>x.CandidatoId).HasColumnName("candidato_id").HasMaxLength(128).IsUnicode(false);
            e.Property(x=>x.Coincidencias).HasColumnName("coincidencias");e.Property(x=>x.Estado).HasColumnName("estado").HasMaxLength(16).IsUnicode(false);
            e.Property(x=>x.RecorridosVacios).HasColumnName("recorridos_vacios");
            e.Property(x=>x.LeaseId).HasColumnName("lease_id");e.Property(x=>x.LeaseHastaUtc).HasColumnName("lease_hasta_utc");
            e.Property(x=>x.ProximaConsultaUtc).HasColumnName("proxima_consulta_utc");e.Property(x=>x.ActualizadoUtc).HasColumnName("actualizado_utc");
            e.HasIndex(x=>x.IdCobro).IsUnique().HasFilter("[id_cobro] IS NOT NULL");
            e.HasIndex(x=>x.IdQrFijo).IsUnique().HasFilter("[id_qr_fijo] IS NOT NULL");
            e.HasOne<PasarelaCobro>().WithMany().HasForeignKey(x=>x.IdCobro).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PasarelaQrFijo>().WithMany().HasForeignKey(x=>x.IdQrFijo).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<PasarelaCobro>(e =>
        {
            e.ToTable("comercio_pasarela_cobros"); e.HasKey(x => x.IdCobro);
            e.Property(x => x.IdCobro).HasColumnName("id_cobro");
            e.Property(x => x.IdPublico).HasColumnName("id_publico");
            e.Property(x => x.IdComercio).HasColumnName("id_comercio");
            e.Property(x => x.IdComercioAliado).HasColumnName("id_comercio_aliado");
            e.Property(x => x.IdEstablecimiento).HasColumnName("id_establecimiento");
            e.Property(x => x.IdUsuarioCreador).HasColumnName("id_usuario_creador");
            e.Property(x => x.IdWallet).HasColumnName("id_wallet");
            e.Property(x => x.IdIntegracion).HasColumnName("id_integracion");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
            e.Property(x => x.RequestHash).HasColumnName("request_hash").HasColumnType("binary(32)");
            e.Property(x => x.ReferenciaPedido).HasColumnName("referencia_pedido").HasMaxLength(80).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.ReferenciaQr).HasColumnName("referencia_qr").HasMaxLength(17).IsUnicode(false);
            e.Property(x => x.Descripcion).HasColumnName("descripcion").HasMaxLength(200);
            e.Property(x => x.Monto).HasColumnName("monto").HasPrecision(18,2);
            e.Property(x => x.Moneda).HasColumnName("moneda").HasMaxLength(3).IsUnicode(false);
            e.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(32).IsUnicode(false);
            e.Property(x => x.TokenHash).HasColumnName("token_hash").HasColumnType("binary(32)");
            e.Property(x => x.TokenProtegido).HasColumnName("token_protegido").HasMaxLength(1024);
            e.Property(x => x.ComercioNombre).HasColumnName("comercio_nombre").HasMaxLength(200);
            e.Property(x => x.CompradorNombre).HasColumnName("comprador_nombre").HasMaxLength(160);
            e.Property(x => x.CompradorEmail).HasColumnName("comprador_email").HasMaxLength(254);
            e.Property(x => x.RetornoUrl).HasColumnName("retorno_url").HasMaxLength(1000);
            e.Property(x => x.PassportAccountId).HasColumnName("passport_account_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.PassportCustomerId).HasColumnName("passport_customer_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.PassportKeyId).HasColumnName("passport_key_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.PassportQrId).HasColumnName("passport_qr_id").HasMaxLength(128).IsUnicode(false);
            e.Property(x => x.QrData).HasColumnName("qr_data").HasColumnType("nvarchar(max)").HasMaxLength(8192);
            e.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.IdPago).HasColumnName("id_pago");
            e.Property(x => x.CreadoUtc).HasColumnName("creado_utc");
            e.Property(x => x.ActualizadoUtc).HasColumnName("actualizado_utc");
            e.Property(x => x.VenceUtc).HasColumnName("vence_utc");
            e.HasIndex(x => x.IdPublico).IsUnique(); e.HasIndex(x => x.ReferenciaQr).IsUnique();
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.IdComercio, x.IdUsuarioCreador, x.IdIntegracion, x.IdempotencyKey }).IsUnique().HasFilter(null);
            e.HasIndex(x=>new{x.IdIntegracion,x.ReferenciaPedido}).IsUnique().HasFilter("[id_integracion] IS NOT NULL");
            e.HasIndex(x => new { x.IdComercio, x.IdEstablecimiento, x.ReferenciaPedido }).IsUnique()
                .HasDatabaseName("uq_pasarela_cobro_pedido_pos").HasFilter("[id_integracion] IS NULL");
            e.HasOne<Comercio>().WithMany().HasForeignKey(x => x.IdComercio).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioAliado>().WithMany().HasForeignKey(x => x.IdComercioAliado).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioEstablecimiento>().WithMany().HasForeignKey(x => x.IdEstablecimiento).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuarioCreador).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Wallet>().WithMany().HasForeignKey(x => x.IdWallet).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<PasarelaQrFijo>(e =>
        {
            e.ToTable("comercio_pasarela_qrs_fijos"); e.HasKey(x => x.IdQrFijo);
            e.Property(x => x.IdQrFijo).HasColumnName("id_qr_fijo");
            e.Property(x => x.IdPublico).HasColumnName("id_publico");
            e.Property(x => x.IdComercio).HasColumnName("id_comercio");
            e.Property(x => x.IdComercioAliado).HasColumnName("id_comercio_aliado");
            e.Property(x => x.IdEstablecimiento).HasColumnName("id_establecimiento");
            e.Property(x => x.IdUsuarioCreador).HasColumnName("id_usuario_creador");
            e.Property(x => x.IdWallet).HasColumnName("id_wallet");
            e.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key");
            e.Property(x => x.RequestHash).HasColumnName("request_hash").HasColumnType("binary(32)");
            e.Property(x => x.Nombre).HasColumnName("nombre").HasMaxLength(120);
            e.Property(x => x.ReferenciaQr).HasColumnName("referencia_qr").HasMaxLength(17).IsUnicode(false);
            e.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(32).IsUnicode(false);
            e.Property(x => x.PassportAccountId).HasColumnName("passport_account_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.PassportCustomerId).HasColumnName("passport_customer_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.PassportKeyId).HasColumnName("passport_key_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.PassportQrId).HasColumnName("passport_qr_id").HasMaxLength(128).IsUnicode(false);
            e.Property(x => x.QrData).HasColumnName("qr_data").HasColumnType("nvarchar(max)").HasMaxLength(8192);
            e.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.CreadoUtc).HasColumnName("creado_utc");
            e.Property(x => x.ActualizadoUtc).HasColumnName("actualizado_utc");
            e.HasIndex(x => x.IdPublico).IsUnique(); e.HasIndex(x => x.ReferenciaQr).IsUnique();
            e.HasIndex(x => new { x.IdComercio, x.IdUsuarioCreador, x.IdempotencyKey }).IsUnique();
            e.HasOne<Comercio>().WithMany().HasForeignKey(x => x.IdComercio).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioAliado>().WithMany().HasForeignKey(x => x.IdComercioAliado).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioEstablecimiento>().WithMany().HasForeignKey(x => x.IdEstablecimiento).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Wallet>().WithMany().HasForeignKey(x => x.IdWallet).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<PasarelaPago>(e =>
        {
            e.ToTable("comercio_pasarela_pagos"); e.HasKey(x => x.IdPago);
            e.Property(x => x.IdPago).HasColumnName("id_pago");
            e.Property(x => x.IdPublico).HasColumnName("id_publico");
            e.Property(x => x.PassportPaymentId).HasColumnName("passport_payment_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.IdCobro).HasColumnName("id_cobro");
            e.Property(x => x.IdQrFijo).HasColumnName("id_qr_fijo");
            e.Property(x => x.IdComercio).HasColumnName("id_comercio");
            e.Property(x => x.IdComercioAliado).HasColumnName("id_comercio_aliado");
            e.Property(x => x.IdEstablecimiento).HasColumnName("id_establecimiento");
            e.Property(x => x.IdWallet).HasColumnName("id_wallet");
            e.Property(x => x.ReferenciaQr).HasColumnName("referencia_qr").HasMaxLength(17).IsUnicode(false);
            e.Property(x => x.PassportAccountId).HasColumnName("passport_account_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.Monto).HasColumnName("monto").HasPrecision(18,2);
            e.Property(x => x.Moneda).HasColumnName("moneda").HasMaxLength(3).IsUnicode(false);
            e.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(32).IsUnicode(false);
            e.Property(x => x.Fuente).HasColumnName("fuente").HasMaxLength(32).IsUnicode(false);
            e.Property(x => x.FondosRecibidosCop).HasColumnName("fondos_recibidos_cop");
            e.Property(x => x.Motivo).HasColumnName("motivo").HasMaxLength(64).IsUnicode(false);
            e.Property(x => x.IdEventoFirmado).HasColumnName("id_evento_firmado");
            e.Property(x => x.IdTransaccionLedger).HasColumnName("id_transaccion_ledger");
            e.Property(x => x.Fecha).HasColumnName("fecha");
            e.Property(x => x.CreadoUtc).HasColumnName("creado_utc");
            e.HasIndex(x => x.IdPublico).IsUnique(); e.HasIndex(x => x.PassportPaymentId).IsUnique();
            e.HasIndex(x => x.IdCobro).IsUnique().HasFilter("[id_cobro] IS NOT NULL AND [estado] = 'PAID'");
            e.HasIndex(x => x.IdTransaccionLedger).IsUnique().HasFilter("[id_transaccion_ledger] IS NOT NULL");
            e.HasOne<PasarelaCobro>().WithMany().HasForeignKey(x => x.IdCobro).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PasarelaQrFijo>().WithMany().HasForeignKey(x => x.IdQrFijo).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Wallet>().WithMany().HasForeignKey(x => x.IdWallet).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<LedgerTransaccion>().WithMany().HasForeignKey(x => x.IdTransaccionLedger).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PassportWebhookEvent>().WithMany().HasForeignKey(x => x.IdEventoFirmado).OnDelete(DeleteBehavior.Restrict);
        });
        b.Entity<PassportInboundAsignacion>(e =>
        {
            e.ToTable("passport_inbound_asignaciones",t=>t.HasTrigger("TR_tes_aporte_propietario_inmutable")); e.HasKey(x => x.PassportPaymentId);
            e.Property(x => x.PassportPaymentId).HasColumnName("passport_payment_id").HasMaxLength(36).IsUnicode(false);
            e.Property(x => x.Producto).HasColumnName("producto").HasMaxLength(32).IsUnicode(false);
            e.Property(x => x.IdRecurso).HasColumnName("id_recurso");
            e.Property(x => x.CreadoUtc).HasColumnName("creado_utc");
        });
    }
}
