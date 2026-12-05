using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Xpay.Api.PrivatePilotTienda;

// Merchant application state only: this context cannot change money, identities or memberships.
public sealed class PrivatePilotDbContext(DbContextOptions<PrivatePilotDbContext> options):DbContext(options)
{
    public DbSet<PilotOrder> Pedidos=>Set<PilotOrder>();
    public DbSet<PilotReceipt> Recibos=>Set<PilotReceipt>();
    public DbSet<PilotJob> Trabajos=>Set<PilotJob>();
    protected override void OnModelCreating(ModelBuilder model)
    {
        var p=model.Entity<PilotOrder>();p.ToTable("pasarela_piloto_pedidos");p.HasKey(x=>x.Id);p.Property(x=>x.Id).ValueGeneratedNever();
        p.Property(x=>x.Monto).HasPrecision(18,2);p.Property(x=>x.Referencia).HasMaxLength(80).IsUnicode(false);
        p.Property(x=>x.Estado).HasMaxLength(24).IsUnicode(false);p.Property(x=>x.ComercioNombre).HasMaxLength(200);
        p.Property(x=>x.CheckoutProtegido).HasMaxLength(2048);p.Property(x=>x.Version).IsRowVersion();
        p.HasIndex(x=>new{x.Integracion,x.Intento}).IsUnique();p.HasIndex(x=>x.Referencia).IsUnique();
        p.HasIndex(x=>x.IdCobro).IsUnique().HasFilter("[IdCobro] IS NOT NULL");p.HasIndex(x=>x.IdPago).IsUnique().HasFilter("[IdPago] IS NOT NULL");
        p.HasIndex(x=>new{x.Integracion,x.IdUsuario,x.CreadoUtc});
        var r=model.Entity<PilotReceipt>();r.ToTable("pasarela_piloto_recibos");r.HasKey(x=>x.EventId);r.Property(x=>x.EventId).ValueGeneratedNever();
        r.Property(x=>x.BodyHash).HasMaxLength(64).IsUnicode(false);r.HasIndex(x=>x.IdPago).IsUnique();
        r.HasOne<PilotOrder>().WithMany().HasForeignKey(x=>x.PedidoId).OnDelete(DeleteBehavior.Restrict);
        var j=model.Entity<PilotJob>();j.ToTable("pasarela_piloto_outbox");j.HasKey(x=>x.Id);j.Property(x=>x.Id).ValueGeneratedNever();
        j.Property(x=>x.Tipo).HasMaxLength(24).IsUnicode(false);j.Property(x=>x.Estado).HasMaxLength(16).IsUnicode(false);
        j.HasIndex(x=>new{x.PedidoId,x.Tipo}).IsUnique();j.HasIndex(x=>new{x.Estado,x.ProximoUtc});
        j.HasOne<PilotOrder>().WithMany().HasForeignKey(x=>x.PedidoId).OnDelete(DeleteBehavior.Restrict);
        var utc=new ValueConverter<DateTime,DateTime>(v=>DateTime.SpecifyKind(v,DateTimeKind.Utc),v=>DateTime.SpecifyKind(v,DateTimeKind.Utc));
        foreach(var entity in model.Model.GetEntityTypes())
            foreach(var property in entity.GetProperties().Where(x=>x.ClrType==typeof(DateTime)||x.ClrType==typeof(DateTime?)))
                property.SetValueConverter(utc);
    }
}
public sealed class PilotOrder
{
    public Guid Id{get;set;} public Guid RunId{get;set;} public Guid Intento{get;set;} public long IdUsuario{get;set;}
    public Guid Integracion{get;set;} public long Comercio{get;set;} public string ComercioNombre{get;set;}="";
    public decimal Monto{get;set;} public string Referencia{get;set;}="";public string Estado{get;set;}="CREATING";
    public string? CheckoutProtegido{get;set;} public string? QrProtegido{get;set;} public DateTime? VenceUtc{get;set;}
    public Guid? IdCobro{get;set;} public Guid? IdPago{get;set;} public DateTime CreadoUtc{get;set;}
    public DateTime? PagadoUtc{get;set;} public DateTime? CompletadoUtc{get;set;} public byte[] Version{get;set;}=[];
}
public sealed class PilotReceipt
{public Guid EventId{get;set;}public Guid PedidoId{get;set;}public Guid IdPago{get;set;}public string BodyHash{get;set;}="";public DateTime CreadoUtc{get;set;}}
public sealed class PilotJob
{
    public Guid Id{get;set;}public Guid PedidoId{get;set;}public string Tipo{get;set;}="RECOVER";public string Estado{get;set;}="PENDING";
    public DateTime ProximoUtc{get;set;}public int Intentos{get;set;}public Guid? LeaseToken{get;set;}public DateTime? LeaseHastaUtc{get;set;}
}
