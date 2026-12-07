using Microsoft.EntityFrameworkCore;
using Xpay.Api.Models;

namespace Xpay.Api.Data;

internal static class AccesosNegocioModelConfiguration
{
    internal static void MapAccesosNegocio(this ModelBuilder model)
    {
        model.Entity<AccesoNegocio>(e =>
        {
            e.ToTable("cuentas_operativas_negocio"); e.HasKey(x => x.IdAcceso);
            e.Property(x => x.IdAcceso).HasColumnName("id_acceso");
            e.Property(x => x.IdUsuario).HasColumnName("id_usuario");
            e.Property(x => x.Tipo).HasColumnName("tipo").HasMaxLength(20).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.IdComercioAliado).HasColumnName("id_comercio_aliado");
            e.Property(x => x.IdSolicitudUsuarioComercio).HasColumnName("id_solicitud_usuario_comercio");
            e.Property(x => x.IdEstablecimiento).HasColumnName("id_establecimiento");
            e.Property(x => x.IdConvenio).HasColumnName("id_convenio");
            e.Property(x => x.Estado).HasColumnName("estado").HasMaxLength(30).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.Correo).HasColumnName("correo").HasMaxLength(200).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.Property(x => x.UpdatedAt).HasColumnName("updated_at");
            e.Property(x => x.CreatedByUsuario).HasColumnName("created_by_usuario");
            e.Property(x => x.UpdatedByUsuario).HasColumnName("updated_by_usuario");
            e.HasIndex(x => x.IdUsuario).IsUnique().HasDatabaseName("uq_con_usuario");
            e.HasIndex(x => x.IdSolicitudUsuarioComercio).IsUnique().HasFilter("[id_solicitud_usuario_comercio] IS NOT NULL").HasDatabaseName("uq_con_solicitud");
            e.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuario).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioAliado>().WithMany().HasForeignKey(x => x.IdComercioAliado).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioUsuarioSolicitado>().WithMany().HasForeignKey(x => x.IdSolicitudUsuarioComercio).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<ComercioEstablecimiento>().WithMany().HasForeignKey(x => x.IdEstablecimiento).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<LibranzaEmpresaConvenio>().WithMany().HasForeignKey(x => x.IdConvenio).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Usuario>().WithMany().HasForeignKey(x => x.CreatedByUsuario).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Usuario>().WithMany().HasForeignKey(x => x.UpdatedByUsuario).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<InvitacionAccesoNegocio>(e =>
        {
            e.ToTable("invitaciones_acceso_negocio"); e.HasKey(x => x.IdInvitacion);
            e.Property(x => x.IdInvitacion).HasColumnName("id_invitacion");
            e.Property(x => x.IdAcceso).HasColumnName("id_acceso");
            e.Property(x => x.TokenHash).HasColumnName("token_hash").HasMaxLength(32).IsFixedLength();
            e.Property(x => x.EmailDestino).HasColumnName("email_destino").HasMaxLength(200).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.FechaCreacion).HasColumnName("fecha_creacion");
            e.Property(x => x.FechaExpiracion).HasColumnName("fecha_expiracion");
            e.Property(x => x.FechaUso).HasColumnName("fecha_uso");
            e.Property(x => x.FechaInvalidacion).HasColumnName("fecha_invalidacion");
            e.Property(x => x.EstadoEnvio).HasColumnName("estado_envio").HasMaxLength(20).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.RevisionScope).HasColumnName("revision_scope").HasMaxLength(64).IsUnicode(false).UseCollation("Latin1_General_100_BIN2");
            e.Property(x => x.IdUsuarioSolicitante).HasColumnName("id_usuario_solicitante");
            e.HasIndex(x => x.TokenHash).IsUnique().HasDatabaseName("uq_ian_hash");
            e.HasIndex(x => new { x.IdAcceso, x.FechaCreacion }).HasDatabaseName("ix_ian_acceso_fecha");
            e.HasOne<AccesoNegocio>().WithMany().HasForeignKey(x => x.IdAcceso).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Usuario>().WithMany().HasForeignKey(x => x.IdUsuarioSolicitante).OnDelete(DeleteBehavior.Restrict);
        });
    }
}
