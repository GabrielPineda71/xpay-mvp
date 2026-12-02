using System.Collections.Concurrent;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xpay.Api.Common;
using Xpay.Api.Data;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Infrastructure is exclusively a local/CI disposable database and a fake
// Passport. This fixture never instantiates an HTTP client or provider token.
internal sealed class BrebContinuidadFixture(string connection) : IAsyncDisposable
{
    internal const decimal Inicial = 1_000m;
    internal long Persona { get; private set; }
    internal long Usuario { get; private set; }
    internal long Wallet { get; private set; }
    internal long Llave { get; private set; }

    internal static bool Conexion(out string connection)
    {
        connection = Environment.GetEnvironmentVariable("ConnectionStrings__XpayConnection") ?? "";
        var explicitQa = Environment.GetEnvironmentVariable("XPAY_CONTINUIDAD_QA_TESTS") == "true";
        var ci = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        if (string.IsNullOrWhiteSpace(connection))
        {
            Assert.False(explicitQa || ci, "Continuidad QA explícita/CI exige SQL efímero; no se permite un PASS sin ejecutar SQL.");
            return false;
        }
        var b = new SqlConnectionStringBuilder(connection);
        var host = b.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',')[0];
        Assert.True(host is "127.0.0.1" or "localhost" or "::1", "Continuidad solo admite SQL loopback, nunca Azure ni un proveedor real.");
        Assert.True(b.InitialCatalog.StartsWith("XPAY_CONTINUIDAD_QA", StringComparison.Ordinal)
            || ci && b.InitialCatalog == "XPAY_MVP", "Se exige una base sintética dedicada o la base efímera de CI.");
        Assert.True(explicitQa || ci, "La ejecución de SQL debe habilitarse expresamente con XPAY_CONTINUIDAD_QA_TESTS=true.");
        return true;
    }

    internal XpayDbContext Abrir() => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(connection).Options);

    internal BrebPaymentService Servicio(XpayDbContext db, IPassportPaymentClient fake)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [ControlOperacionesFinancieras.ClaveInterruptor] = "true",
            [ControlOperacionesFinancieras.ClaveUvbValor] = "11000",
            [ControlOperacionesFinancieras.ClaveUvbAnio] = ColombiaTime.DesdeUtc(DateTime.UtcNow).Year.ToString(),
            [ControlOperacionesFinancieras.ClaveTopeDiario] = "500000",
            [PassportOptions.EnvOperationalAccountId] = "synthetic-account-no-network",
        }).Build();
        return new(db, fake, config, NullLogger<BrebPaymentService>.Instance,
            new ControlOperacionesFinancieras(config, AmbienteXpayTests.Ambiente("Production")));
    }

    internal async Task SembrarAsync()
    {
        await using var db = Abrir();
        var unidad = await db.Database.SqlQueryRaw<long>("SELECT id_unidad_negocio AS Value FROM dbo.unidades_negocio WHERE codigo={0}", "XPAY_COL").SingleAsync();
        var cuentas = await db.LedgerCuentas.Where(c => c.IdUnidadNegocio == unidad && c.Estado == "ACTIVA"
            && (c.Codigo == "210101" || c.Codigo == "210204" || c.Codigo == "110102")).Select(c => c.Codigo).ToListAsync();
        Assert.Equal(3, cuentas.Distinct().Count());
        var suffix = Guid.NewGuid().ToString("N")[..12]; var ahora = DateTime.UtcNow;
        var persona = new Persona { IdUnidadNegocio = unidad, TipoDocumento = "CC", NumeroDocumento = "CONT-" + suffix,
            PrimerNombre = "CONTINUIDAD", PrimerApellido = "SINTETICA", Celular = "3000000000", Estado = "ACTIVA", FechaCreacion = ahora };
        db.Personas.Add(persona); await db.SaveChangesAsync(); Persona = persona.IdPersona;
        var usuario = new Usuario { IdPersona = Persona, NombreUsuario = "continuidad_" + suffix, PasswordHash = "synthetic",
            Estado = "ACTIVO", FechaCreacion = ahora };
        db.Usuarios.Add(usuario); await db.SaveChangesAsync(); Usuario = usuario.IdUsuario;
        var wallet = new Wallet { IdUnidadNegocio = unidad, IdPersona = Persona, TipoWallet = "PERSONA", Estado = "ACTIVA",
            NombreWallet = "Wallet sintética de continuidad", FechaCreacion = ahora };
        db.Wallets.Add(wallet); await db.SaveChangesAsync(); Wallet = wallet.IdWallet;
        db.WalletSaldos.Add(new() { IdWallet = Wallet, SaldoDisponible = Inicial, FechaActualizacion = ahora });
        var llave = new PassportBrebLlave { TipoSujeto = "USUARIO", IdUsuario = Usuario, IdWallet = Wallet,
            KeyType = "BCODE", KeyValueHash = "continuidad_" + suffix, KeyValueMasked = "****0000", OwnerNameMasked = "P*** S***",
            Estado = "VALIDADA", EsActiva = true, PassportResolutionId = "synthetic-resolution-" + suffix,
            PassportResolutionExpiresAtUtc = ahora.AddHours(1), FechaRegistro = ahora };
        db.PassportBrebLlaves.Add(llave); await db.SaveChangesAsync(); Llave = llave.IdBrebLlave;
    }

    internal async Task NuevaResolucionSinteticaAsync()
    {
        await using var db = Abrir();
        var resolucion = "synthetic-resolution-" + Guid.NewGuid().ToString("N");
        var expiracion = DateTime.UtcNow.AddHours(1);
        await db.PassportBrebLlaves.Where(l => l.IdBrebLlave == Llave).ExecuteUpdateAsync(s => s
            .SetProperty(l => l.PassportResolutionId, resolucion)
            .SetProperty(l => l.PassportResolutionExpiresAtUtc, expiracion));
    }

    internal async Task<PassportBrebRetiro> CrearEnviadoAsync(BrebContinuidadPaymentFake fake, decimal valor = 100m)
    {
        await using var db = Abrir(); var svc = Servicio(db, fake);
        var retiro = await svc.SolicitarRetiroRealAsync(Persona, Usuario, valor, Guid.NewGuid());
        return await svc.EnviarPaymentAsync(retiro.Data.IdBrebRetiro);
    }

    internal async Task<(decimal Disponible, decimal Retenido, int Liquidaciones, int Rechazos)> FotoAsync(long retiro)
    {
        await using var db = Abrir();
        var saldo = await db.WalletSaldos.AsNoTracking().SingleAsync(s => s.IdWallet == Wallet);
        var liquidaciones = await db.WalletMovimientos.CountAsync(m => m.IdWallet == Wallet && m.ReferenciaId == retiro
            && m.TipoMovimiento == "RETIRO_BREB_REAL_LIQUIDADO");
        var rechazos = await db.WalletMovimientos.CountAsync(m => m.IdWallet == Wallet && m.ReferenciaId == retiro
            && m.TipoMovimiento == "RETIRO_BREB_REAL_RECHAZADO");
        return (saldo.SaldoDisponible, saldo.SaldoRetenido, liquidaciones, rechazos);
    }

    public async ValueTask DisposeAsync()
    {
        if (Persona == 0) return;
        await using var db = Abrir();
        // Only rows created by this synthetic actor/wallet; never broad deletes.
        var ledgers = Usuario > 0
            ? await db.LedgerTransacciones.Where(t => t.CreadoPor == Usuario).Select(t => t.IdTransaccionLedger).ToArrayAsync()
            : Array.Empty<long>();
        if (Wallet > 0)
        {
            await db.WalletMovimientos.Where(m => m.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.PassportBrebRetiros.Where(r => r.IdWallet == Wallet).ExecuteUpdateAsync(s => s.SetProperty(r => r.IdTransaccionLedger, (long?)null));
        }
        if (Usuario > 0) await db.WalletIdempotencias.Where(i => i.IdUsuario == Usuario).ExecuteDeleteAsync();
        if (ledgers.Length > 0)
        {
            await db.LedgerMovimientos.Where(m => ledgers.Contains(m.IdTransaccionLedger)).ExecuteDeleteAsync();
            await db.LedgerTransacciones.Where(t => ledgers.Contains(t.IdTransaccionLedger)).ExecuteDeleteAsync();
        }
        if (Wallet > 0)
        {
            await db.PassportBrebRetiros.Where(r => r.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.PassportBrebLlaves.Where(l => l.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.WalletSaldos.Where(s => s.IdWallet == Wallet).ExecuteDeleteAsync();
            await db.Wallets.Where(w => w.IdWallet == Wallet).ExecuteDeleteAsync();
        }
        if (Usuario > 0)
        {
            await db.Auditorias.Where(a => a.IdUsuario == Usuario).ExecuteDeleteAsync();
            await db.Usuarios.Where(u => u.IdUsuario == Usuario).ExecuteDeleteAsync();
        }
        await db.Personas.Where(p => p.IdPersona == Persona).ExecuteDeleteAsync();
    }
}

internal sealed class BrebContinuidadPaymentFake : IPassportPaymentClient
{
    private readonly ConcurrentDictionary<string, PassportPaymentResponse> _porResolucion = new();
    private readonly ConcurrentDictionary<string, PassportPaymentResponse> _porId = new();
    private int _creates, _retrieves;
    internal int Creates => _creates;
    internal int Retrieves => _retrieves;
    internal int Payments => _porId.Count;
    internal string EstadoCreacion { get; set; } = "PROCESSING";
    internal bool PerderRespuestaCreacion { get; set; }
    internal Func<CancellationToken, Task>? AntesResponderCreacion { get; set; }
    internal Func<CancellationToken, Task>? AntesResponderConsulta { get; set; }
    internal Action<PassportPaymentResponse>? AlterarRespuestaConsulta { get; set; }

    public async Task<PassportPaymentResponse> CreateBrebPaymentAsync(PassportCreatePaymentRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _creates);
        // Respect the provider's documented one-payment-per-resolution contract.
        var payment = _porResolucion.GetOrAdd(request.ResolutionId,
            _ => new PassportPaymentResponse { Id = "synthetic-payment-" + Guid.NewGuid().ToString("N"), Status = EstadoCreacion });
        _porId[payment.Id!] = payment;
        if (AntesResponderCreacion is not null) await AntesResponderCreacion(ct);
        if (PerderRespuestaCreacion) throw new PassportTransportException("Respuesta perdida sintética después de crear el pago fake.");
        return Copia(payment);
    }
    public async Task<PassportPaymentResponse> RetrievePaymentAsync(string paymentId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _retrieves);
        if (!_porId.TryGetValue(paymentId, out var payment)) throw new InvalidOperationException("Payment sintético desconocido.");
        if (AntesResponderConsulta is not null) await AntesResponderConsulta(ct);
        var response = Copia(payment);
        AlterarRespuestaConsulta?.Invoke(response);
        return response;
    }
    internal void Estado(string id, string estado)
    {
        Assert.True(_porId.TryGetValue(id, out var payment)); payment!.Status = estado;
    }
    private static PassportPaymentResponse Copia(PassportPaymentResponse p) => new() { Id = p.Id, Status = p.Status };
}

internal sealed class BrebContinuidadGate(int esperados = 1)
{
    private int _llegadas;
    private readonly TaskCompletionSource _listos = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _continuar = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Listos => _listos.Task;
    internal async Task Pausar(CancellationToken ct)
    {
        if (Interlocked.Increment(ref _llegadas) == esperados) _listos.TrySetResult();
        await _continuar.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
    }
    internal void Abrir() => _continuar.TrySetResult();
}
