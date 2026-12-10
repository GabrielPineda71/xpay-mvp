using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

public partial class XpayDbContext
{
    public DbSet<ComercioTarifaVersion> ComercioTarifaVersiones => Set<ComercioTarifaVersion>();
    public DbSet<PasarelaTarifaAplicada> PasarelaTarifasAplicadas => Set<PasarelaTarifaAplicada>();
    private static void ConfigurarComercioTarifas(ModelBuilder b)
    {
        b.Entity<ComercioTarifaVersion>(e =>
        {
            e.ToTable("comercio_tarifa_versiones"); e.HasKey(v => v.IdVersion);
            e.Property(v => v.IdVersion).HasColumnName("id_version");
            e.Property(v => v.IdUnidadNegocio).HasColumnName("id_unidad_negocio");
            e.Property(v => v.IdComercioAliado).HasColumnName("id_comercio_aliado");
            e.Property(v => v.VigenteDesdeUtc).HasColumnName("vigente_desde_utc");
            e.Property(v => v.VigenteHastaUtc).HasColumnName("vigente_hasta_utc");
            e.Property(v => v.HeredarGeneral).HasColumnName("heredar_general");
            e.Property(v => v.TipoTarifa).HasColumnName("tipo_tarifa").HasMaxLength(12).IsUnicode(false);
            e.Property(v => v.ValorFijo).HasColumnName("valor_fijo").HasPrecision(18, 2);
            e.Property(v => v.Porcentaje).HasColumnName("porcentaje").HasPrecision(9, 4);
            e.Property(v => v.ModoIva).HasColumnName("modo_iva").HasMaxLength(12).IsUnicode(false);
            e.Property(v => v.PorcentajeIva).HasColumnName("porcentaje_iva").HasPrecision(9, 4);
            e.Property(v => v.CreadoPorUsuario).HasColumnName("creado_por_usuario");
            e.Property(v => v.CreadoUtc).HasColumnName("creado_utc");
            e.HasIndex(v => v.IdUnidadNegocio).IsUnique().HasFilter("[id_comercio_aliado] IS NULL AND [vigente_hasta_utc] IS NULL")
                .HasDatabaseName("uq_ctv_general_actual");
            e.HasIndex(v => new { v.IdUnidadNegocio, v.IdComercioAliado }).IsUnique()
                .HasFilter("[id_comercio_aliado] IS NOT NULL AND [vigente_hasta_utc] IS NULL").HasDatabaseName("uq_ctv_comercio_actual");
            e.HasOne<ComercioAliado>().WithMany().HasForeignKey(v => v.IdComercioAliado).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Usuario>().WithMany().HasForeignKey(v => v.CreadoPorUsuario).OnDelete(DeleteBehavior.Restrict);
            foreach (var property in e.Metadata.GetProperties().Where(p => p.Name != nameof(ComercioTarifaVersion.VigenteHastaUtc)))
                property.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });
        b.Entity<PasarelaTarifaAplicada>(e =>
        {
            e.ToTable("pasarela_tarifas_aplicadas"); e.HasKey(v => v.IdTarifaAplicada);
            e.Property(v => v.IdTarifaAplicada).HasColumnName("id_tarifa_aplicada");
            e.Property(v => v.IdCobro).HasColumnName("id_cobro"); e.Property(v => v.IdPago).HasColumnName("id_pago");
            e.Property(v => v.IdVersion).HasColumnName("id_version");
            e.Property(v => v.Origen).HasColumnName("origen").HasMaxLength(12).IsUnicode(false);
            e.Property(v => v.TipoTarifa).HasColumnName("tipo_tarifa").HasMaxLength(12).IsUnicode(false);
            e.Property(v => v.ValorFijo).HasColumnName("valor_fijo").HasPrecision(18, 2);
            e.Property(v => v.Porcentaje).HasColumnName("porcentaje").HasPrecision(9, 4);
            e.Property(v => v.ModoIva).HasColumnName("modo_iva").HasMaxLength(12).IsUnicode(false);
            e.Property(v => v.PorcentajeIva).HasColumnName("porcentaje_iva").HasPrecision(9, 4);
            e.Property(v => v.MontoBruto).HasColumnName("monto_bruto").HasPrecision(18, 2);
            e.Property(v => v.Comision).HasColumnName("comision").HasPrecision(18, 2);
            e.Property(v => v.ValorIva).HasColumnName("valor_iva").HasPrecision(18, 2);
            e.Property(v => v.TotalDescuento).HasColumnName("total_descuento").HasPrecision(18, 2);
            e.Property(v => v.Neto).HasColumnName("neto").HasPrecision(18, 2);
            e.Property(v => v.CreadoUtc).HasColumnName("creado_utc");
            e.HasIndex(v => v.IdCobro).IsUnique().HasFilter("[id_cobro] IS NOT NULL").HasDatabaseName("uq_pta_cobro");
            e.HasIndex(v => v.IdPago).IsUnique().HasFilter("[id_pago] IS NOT NULL").HasDatabaseName("uq_pta_pago");
            e.HasOne<PasarelaCobro>().WithMany().HasForeignKey(v => v.IdCobro).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PasarelaPago>().WithMany().HasForeignKey(v => v.IdPago).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioTarifaVersion>().WithMany().HasForeignKey(v => v.IdVersion).OnDelete(DeleteBehavior.Restrict);
            foreach (var property in e.Metadata.GetProperties().Where(p => p.Name != nameof(PasarelaTarifaAplicada.IdPago)))
                property.SetAfterSaveBehavior(Microsoft.EntityFrameworkCore.Metadata.PropertySaveBehavior.Throw);
        });
    }
}
