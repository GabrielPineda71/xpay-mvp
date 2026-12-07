using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;
namespace Xpay.Api.Data;

internal static class BrebDestinoOperacionMapping
{
    internal static void Configure(ModelBuilder b)
    {
        var e=b.Entity<PassportBrebDestinoOperacion>();
        e.ToTable("passport_breb_destinos_operacion", t => t.UseSqlOutputClause(false));e.HasKey(x=>x.IdDestinoOperacion);
        e.Property(x=>x.IdDestinoOperacion).HasColumnName("id_destino_operacion").ValueGeneratedNever();
        e.Property(x=>x.IdUsuarioActor).HasColumnName("id_usuario_actor");
        e.Property(x=>x.IdWallet).HasColumnName("id_wallet");
        e.Property(x=>x.TipoSujeto).HasColumnName("tipo_sujeto").HasMaxLength(10);
        e.Property(x=>x.IdComercio).HasColumnName("id_comercio");
        e.Property(x=>x.Monto).HasColumnName("monto").HasColumnType("decimal(18,2)");
        e.Property(x=>x.Moneda).HasColumnName("moneda").HasMaxLength(3);
        e.Property(x=>x.KeyType).HasColumnName("key_type").HasMaxLength(10);
        e.Property(x=>x.KeyValueHash).HasColumnName("key_value_hash").HasMaxLength(64);
        e.Property(x=>x.KeyValueMasked).HasColumnName("key_value_masked").HasMaxLength(100);
        e.Property(x=>x.TitularNombreMasked).HasColumnName("titular_nombre_masked").HasMaxLength(100);
        e.Property(x=>x.EntidadFinanciera).HasColumnName("entidad_financiera").HasMaxLength(150);
        e.Property(x=>x.CuentaMasked).HasColumnName("cuenta_masked").HasMaxLength(50);
        e.Property(x=>x.PassportResolutionId).HasColumnName("passport_resolution_id").HasMaxLength(100);
        e.Property(x=>x.FechaCreacion).HasColumnName("fecha_creacion");
        e.Property(x=>x.FechaExpiracion).HasColumnName("fecha_expiracion");
        e.Property(x=>x.FechaConsumo).HasColumnName("fecha_consumo");
    }
}
