using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

public partial class XpayDbContext
{
    public DbSet<TesoreriaPresupuesto> TesoreriaPresupuestos => Set<TesoreriaPresupuesto>();
    public DbSet<TesoreriaPresupuestoRevision> TesoreriaPresupuestoRevisiones => Set<TesoreriaPresupuestoRevision>();
    public DbSet<TesoreriaGasto> TesoreriaGastos => Set<TesoreriaGasto>();
    public DbSet<TesoreriaGastoLinea> TesoreriaGastoLineas => Set<TesoreriaGastoLinea>();
    public DbSet<TesoreriaDestino> TesoreriaDestinos => Set<TesoreriaDestino>();
    public DbSet<TesoreriaIntentoPago> TesoreriaIntentosPago => Set<TesoreriaIntentoPago>();
    public DbSet<TesoreriaReserva> TesoreriaReservas => Set<TesoreriaReserva>();
    public DbSet<TesoreriaRetencion> TesoreriaRetenciones => Set<TesoreriaRetencion>();

    private static void ConfigurarTesoreria(ModelBuilder b)
    {
        var p = b.Entity<TesoreriaPresupuesto>();
        p.ToTable("tesoreria_presupuestos", t => t.UseSqlOutputClause(false)); p.HasKey(x => x.IdCuentaOperativa);
        p.Property(x => x.IdCuentaOperativa).ValueGeneratedNever();
        p.Property(x => x.Version).IsConcurrencyToken();
        p.HasOne<CuentaOperativa>().WithMany().HasForeignKey(x => x.IdCuentaOperativa).OnDelete(DeleteBehavior.Restrict);

        var r = b.Entity<TesoreriaPresupuestoRevision>();
        r.ToTable("tesoreria_presupuesto_revisiones", t => t.UseSqlOutputClause(false)); r.HasKey(x => x.IdOperacion);
        r.Property(x => x.IdOperacion).ValueGeneratedNever();
        r.Property(x => x.RequestHash).HasColumnType("binary(32)");
        r.Property(x => x.Tipo).HasMaxLength(20); r.Property(x => x.Origen).HasMaxLength(30); r.Property(x => x.Observacion).HasMaxLength(1000);
        r.HasIndex(x => new { x.IdCuentaOperativa, x.VersionResultante }).IsUnique();
        r.HasOne<TesoreriaPresupuesto>().WithMany().HasForeignKey(x => x.IdCuentaOperativa).OnDelete(DeleteBehavior.Restrict);
        r.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuarioActor).OnDelete(DeleteBehavior.Restrict);

        var g = b.Entity<TesoreriaGasto>();
        g.ToTable("tesoreria_gastos", t => t.UseSqlOutputClause(false)); g.HasKey(x => x.IdGasto);
        g.Property(x => x.IdGasto).ValueGeneratedNever();
        g.Property(x => x.RequestHash).HasColumnType("binary(32)");
        g.Property(x => x.Version).IsConcurrencyToken();
        g.Property(x => x.Estado).HasMaxLength(40); g.Property(x => x.Moneda).HasMaxLength(3);
        g.HasAlternateKey(x => new { x.IdGasto, x.IdCuentaOperativa });
        g.HasOne<TesoreriaPresupuesto>().WithMany().HasForeignKey(x => x.IdCuentaOperativa).OnDelete(DeleteBehavior.Restrict);
        g.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuarioActor).OnDelete(DeleteBehavior.Restrict);
        g.HasIndex(x => new { x.IdCuentaOperativa, x.FechaCreacion });

        var l = b.Entity<TesoreriaGastoLinea>();
        l.ToTable("tesoreria_gasto_lineas", t => t.UseSqlOutputClause(false)); l.HasKey(x => new { x.IdGasto, x.Orden });
        l.Property(x => x.Concepto).HasMaxLength(200);
        l.HasOne<TesoreriaGasto>().WithMany().HasForeignKey(x => x.IdGasto).OnDelete(DeleteBehavior.Restrict);

        var d = b.Entity<TesoreriaDestino>();
        d.ToTable("tesoreria_destinos", t => t.UseSqlOutputClause(false)); d.HasKey(x => x.IdPreparacion);
        d.Property(x => x.IdPreparacion).ValueGeneratedNever();
        d.HasAlternateKey(x => new { x.IdPreparacion, x.IdGasto, x.IdUsuarioActor });
        d.Property(x => x.Moneda).HasMaxLength(3); d.Property(x => x.KeyType).HasMaxLength(10);
        d.Property(x => x.KeyValueHash).HasMaxLength(64); d.Property(x => x.KeyValueMasked).HasMaxLength(100);
        d.Property(x => x.TitularNombreMasked).HasMaxLength(100); d.Property(x => x.EntidadFinanciera).HasMaxLength(150);
        d.Property(x => x.CuentaMasked).HasMaxLength(50); d.Property(x => x.PassportResolutionId).HasMaxLength(100);
        d.HasIndex(x => x.PassportResolutionId).IsUnique();
        d.HasOne<TesoreriaGasto>().WithMany().HasForeignKey(x => x.IdGasto).OnDelete(DeleteBehavior.Restrict);
        d.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuarioActor).OnDelete(DeleteBehavior.Restrict);

        var i = b.Entity<TesoreriaIntentoPago>();
        i.ToTable("tesoreria_intentos_pago", t => t.UseSqlOutputClause(false)); i.HasKey(x => x.IdIntento);
        i.Property(x => x.IdIntento).ValueGeneratedNever(); i.Property(x => x.RequestHash).HasColumnType("binary(32)");
        i.Property(x => x.Estado).HasMaxLength(40); i.Property(x => x.Moneda).HasMaxLength(3);
        i.Property(x => x.PassportResolutionId).HasMaxLength(100); i.Property(x => x.AccountIdFingerprint).HasMaxLength(12);
        i.Property(x => x.ConfigKeyReference).HasMaxLength(100); i.Property(x => x.Ambiente).HasMaxLength(20);
        i.Property(x => x.PassportPaymentId).HasMaxLength(100); i.Property(x => x.CodigoError).HasMaxLength(100);
        i.HasAlternateKey(x => new { x.IdIntento, x.IdCuentaOperativa });
        i.HasIndex(x => x.IdOperacion).IsUnique(); i.HasIndex(x => x.IdGasto).IsUnique();
        i.HasIndex(x => x.IdPreparacion).IsUnique(); i.HasIndex(x => x.PassportResolutionId).IsUnique();
        i.HasIndex(x => x.PassportPaymentId).IsUnique().HasFilter("[passport_payment_id] IS NOT NULL");
        i.HasIndex(x => new { x.Estado, x.FechaCreacion });
        i.HasOne<TesoreriaGasto>().WithMany().HasForeignKey(x => new { x.IdGasto, x.IdCuentaOperativa })
            .HasPrincipalKey(x => new { x.IdGasto, x.IdCuentaOperativa }).OnDelete(DeleteBehavior.Restrict);
        i.HasOne<TesoreriaDestino>().WithMany().HasForeignKey(x => new { x.IdPreparacion, x.IdGasto, x.IdUsuarioActor })
            .HasPrincipalKey(x => new { x.IdPreparacion, x.IdGasto, x.IdUsuarioActor }).OnDelete(DeleteBehavior.Restrict);
        i.HasOne<LedgerTransaccion>().WithMany().HasForeignKey(x => x.IdTransaccionLedger).OnDelete(DeleteBehavior.Restrict);

        var s = b.Entity<TesoreriaReserva>();
        s.ToTable("tesoreria_reservas", t => t.UseSqlOutputClause(false)); s.HasKey(x => x.IdIntento);
        s.Property(x => x.IdIntento).ValueGeneratedNever(); s.Property(x => x.Estado).HasMaxLength(20);
        s.HasOne<TesoreriaIntentoPago>().WithOne().HasForeignKey<TesoreriaReserva>(x => new { x.IdIntento, x.IdCuentaOperativa })
            .HasPrincipalKey<TesoreriaIntentoPago>(x => new { x.IdIntento, x.IdCuentaOperativa }).OnDelete(DeleteBehavior.Restrict);
        s.HasIndex(x => new { x.IdCuentaOperativa, x.Estado });

        var h = b.Entity<TesoreriaRetencion>();
        h.ToTable("tesoreria_retenciones", t => t.UseSqlOutputClause(false)); h.HasKey(x => x.IdIntento);
        h.Property(x => x.IdIntento).ValueGeneratedNever(); h.Property(x => x.Estado).HasMaxLength(20);
        h.HasOne<TesoreriaIntentoPago>().WithOne().HasForeignKey<TesoreriaRetencion>(x => new { x.IdIntento, x.IdCuentaOperativa })
            .HasPrincipalKey<TesoreriaIntentoPago>(x => new { x.IdIntento, x.IdCuentaOperativa }).OnDelete(DeleteBehavior.Restrict);
        h.HasIndex(x => new { x.IdCuentaOperativa, x.Estado });

        foreach (var entity in new[] { p.Metadata, r.Metadata, g.Metadata, l.Metadata, d.Metadata, i.Metadata, s.Metadata, h.Metadata })
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(Regex.Replace(property.Name, "([a-z0-9])([A-Z])", "$1_$2").ToLowerInvariant());
                if (property.ClrType == typeof(decimal)) property.SetColumnType("decimal(18,2)");
            }
    }
}
