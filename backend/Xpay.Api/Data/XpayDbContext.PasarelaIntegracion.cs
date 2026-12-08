using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

public partial class XpayDbContext
{
    public DbSet<PasarelaIntegracion> PasarelaIntegraciones => Set<PasarelaIntegracion>();
    public DbSet<PasarelaNotificacion> PasarelaNotificaciones => Set<PasarelaNotificacion>();

    partial void ConfigurarPasarelaIntegraciones(ModelBuilder modelBuilder)
    {
        var i = modelBuilder.Entity<PasarelaIntegracion>();
        i.ToTable("pasarela_integraciones");
        i.HasKey(x => x.IdIntegracion);
        i.Property(x => x.IdIntegracion).HasColumnName("id_integracion");
        i.Property(x => x.IdPublico).HasColumnName("id_publico");
        i.Property(x => x.IdComercioAliado).HasColumnName("id_comercio_aliado");
        i.Property(x => x.IdComercio).HasColumnName("id_comercio");
        i.Property(x => x.IdEstablecimiento).HasColumnName("id_establecimiento");
        i.Property(x => x.IdActorUsuario).HasColumnName("id_actor_usuario");
        i.Property(x => x.Nombre).HasColumnName("nombre").HasMaxLength(100);
        i.Property(x => x.TiendaOrigen).HasColumnName("tienda_origen").HasMaxLength(500);
        i.Property(x => x.CallbackPath).HasColumnName("callback_path").HasMaxLength(500);
        i.Property(x => x.ApiKeyHash).HasColumnName("api_key_hash").HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
        i.Property(x => x.WebhookSecretProtected).HasColumnName("webhook_secret_protected").HasMaxLength(2048);
        i.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(20).IsUnicode(false);
        i.Property(x => x.FechaCreacionUtc).HasColumnName("fecha_creacion_utc");
        i.Property(x => x.FechaVerificacionUtc).HasColumnName("fecha_verificacion_utc");
        i.Property(x => x.FechaRevocacionUtc).HasColumnName("fecha_revocacion_utc");
        i.HasIndex(x => x.IdPublico).IsUnique();
        i.HasIndex(x => x.ApiKeyHash).IsUnique();
        i.HasIndex(x => new { x.IdComercio, x.Estado });
        i.HasOne<Comercio>().WithMany().HasForeignKey(x => x.IdComercio).OnDelete(DeleteBehavior.Restrict);
        i.HasOne<ComercioAliado>().WithMany().HasForeignKey(x => x.IdComercioAliado).OnDelete(DeleteBehavior.Restrict);
        i.HasOne<ComercioEstablecimiento>().WithMany().HasForeignKey(x => x.IdEstablecimiento).OnDelete(DeleteBehavior.Restrict);
        i.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdActorUsuario).OnDelete(DeleteBehavior.Restrict);
        modelBuilder.Entity<PasarelaCobro>().HasOne<PasarelaIntegracion>().WithMany().HasForeignKey(x => x.IdIntegracion).OnDelete(DeleteBehavior.Restrict);

        var n = modelBuilder.Entity<PasarelaNotificacion>();
        n.ToTable("pasarela_notificaciones");
        n.HasKey(x => x.IdNotificacion);
        n.Property(x => x.IdNotificacion).HasColumnName("id_notificacion");
        n.Property(x => x.IdIntegracion).HasColumnName("id_integracion");
        n.Property(x => x.IdCobro).HasColumnName("id_cobro");
        n.Property(x => x.IdEvento).HasColumnName("id_evento");
        n.Property(x => x.TipoEvento).HasColumnName("tipo_evento").HasMaxLength(50).IsUnicode(false);
        n.Property(x => x.CuerpoJson).HasColumnName("cuerpo_json").HasMaxLength(4000);
        n.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(20).IsUnicode(false);
        n.Property(x => x.Intentos).HasColumnName("intentos");
        n.Property(x => x.ProximoIntentoUtc).HasColumnName("proximo_intento_utc");
        n.Property(x => x.LeaseToken).HasColumnName("lease_token");
        n.Property(x => x.LeaseHastaUtc).HasColumnName("lease_hasta_utc");
        n.Property(x => x.UltimoCodigo).HasColumnName("ultimo_codigo").HasMaxLength(64).IsUnicode(false);
        n.Property(x => x.FechaCreacionUtc).HasColumnName("fecha_creacion_utc");
        n.Property(x => x.FechaEntregaUtc).HasColumnName("fecha_entrega_utc");
        n.HasIndex(x => x.IdEvento).IsUnique();
        n.HasIndex(x => new { x.IdIntegracion, x.IdCobro, x.TipoEvento }).IsUnique();
        n.HasIndex(x => new { x.Estado, x.ProximoIntentoUtc, x.LeaseHastaUtc });
        n.HasOne<PasarelaIntegracion>().WithMany().HasForeignKey(x => x.IdIntegracion).OnDelete(DeleteBehavior.Restrict);
        n.HasOne<PasarelaCobro>().WithMany().HasForeignKey(x => x.IdCobro).OnDelete(DeleteBehavior.Restrict);
    }
}
