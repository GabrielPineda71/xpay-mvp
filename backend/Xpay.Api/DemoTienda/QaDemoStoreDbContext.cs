using Microsoft.EntityFrameworkCore;

namespace Xpay.Api.DemoTienda;

// Independent merchant state. It has no navigation or DbSet to Wallet/ledger/core.
public sealed class QaDemoStoreDbContext(DbContextOptions<QaDemoStoreDbContext> options) : DbContext(options)
{
    public DbSet<QaDemoPedido> Pedidos => Set<QaDemoPedido>();
    public DbSet<QaDemoRecibo> Recibos => Set<QaDemoRecibo>();
    public DbSet<QaDemoTrabajo> Trabajos => Set<QaDemoTrabajo>();
    protected override void OnModelCreating(ModelBuilder model)
    {
        var p=model.Entity<QaDemoPedido>(); p.ToTable("qa_demo_tienda_pedidos"); p.HasKey(x=>x.Id);
        p.Property(x=>x.Id).ValueGeneratedNever(); p.Property(x=>x.SessionHash).HasMaxLength(64).IsUnicode(false);
        p.Property(x=>x.TokenHash).HasMaxLength(64).IsUnicode(false); p.Property(x=>x.TokenProtegido).HasMaxLength(2048);
        p.Property(x=>x.CheckoutProtegido).HasMaxLength(2048); p.Property(x=>x.Referencia).HasMaxLength(80).IsUnicode(false);
        p.Property(x=>x.Estado).HasMaxLength(24).IsUnicode(false); p.Property(x=>x.Version).IsRowVersion();
        p.Property(x=>x.Monto).HasPrecision(18,2); p.HasIndex(x=>new{x.RunId,x.SessionHash}).IsUnique();
        p.HasIndex(x=>new{x.RunId,x.Intento}).IsUnique(); p.HasIndex(x=>x.TokenHash).IsUnique();
        p.HasIndex(x=>x.Referencia).IsUnique(); p.HasIndex(x=>x.IdCobro).IsUnique().HasFilter("[IdCobro] IS NOT NULL");
        p.HasIndex(x=>x.IdPago).IsUnique().HasFilter("[IdPago] IS NOT NULL");
        var r=model.Entity<QaDemoRecibo>();r.ToTable("qa_demo_tienda_recibos");r.HasKey(x=>x.EventId);
        r.Property(x=>x.EventId).ValueGeneratedNever();r.Property(x=>x.BodyHash).HasMaxLength(64).IsUnicode(false);
        r.HasIndex(x=>x.IdPago).IsUnique();r.HasOne<QaDemoPedido>().WithMany().HasForeignKey(x=>x.PedidoId).OnDelete(DeleteBehavior.Restrict);
        var j=model.Entity<QaDemoTrabajo>();j.ToTable("qa_demo_tienda_outbox");j.HasKey(x=>x.Id);j.Property(x=>x.Id).ValueGeneratedNever();
        j.Property(x=>x.Tipo).HasMaxLength(24).IsUnicode(false);j.Property(x=>x.Estado).HasMaxLength(16).IsUnicode(false);
        j.HasIndex(x=>new{x.PedidoId,x.Tipo}).IsUnique();j.HasIndex(x=>new{x.Estado,x.ProximoUtc});
        j.HasOne<QaDemoPedido>().WithMany().HasForeignKey(x=>x.PedidoId).OnDelete(DeleteBehavior.Restrict);
    }
}
public sealed class QaDemoPedido
{
    public Guid Id {get;set;} public Guid RunId {get;set;} public Guid Intento {get;set;}
    public string SessionHash {get;set;}=""; public string TokenHash {get;set;}=""; public string TokenProtegido {get;set;}="";
    public Guid Integracion {get;set;} public long Comercio {get;set;} public string Referencia {get;set;}="";
    public decimal Monto {get;set;} public string Estado {get;set;}="CREATING";
    public Guid? IdCobro {get;set;} public Guid? IdPago {get;set;} public string? CheckoutProtegido {get;set;}
    public DateTime CreadoUtc {get;set;} public DateTime? PagadoUtc {get;set;} public DateTime? CompletadoUtc {get;set;}
    public byte[] Version {get;set;}=[];
}
public sealed class QaDemoRecibo
{
    public Guid EventId {get;set;} public Guid PedidoId {get;set;} public Guid IdPago {get;set;}
    public string BodyHash {get;set;}=""; public DateTime CreadoUtc {get;set;}
}
public sealed class QaDemoTrabajo
{
    public Guid Id {get;set;} public Guid PedidoId {get;set;} public string Tipo {get;set;}="RECOVER";
    public string Estado {get;set;}="PENDING"; public DateTime ProximoUtc {get;set;} public int Intentos {get;set;}
    public Guid? LeaseToken {get;set;} public DateTime? LeaseHastaUtc {get;set;}
}
