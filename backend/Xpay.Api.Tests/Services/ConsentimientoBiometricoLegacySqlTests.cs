using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Data;
using Xpay.Api.Models;
using Xpay.Api.Services;
using Xpay.Api.Tests.Common;
using Xunit;

namespace Xpay.Api.Tests.Services;

// SQL efímero/local y personas sintéticas. Estas cuentas nacen como legacy:
// nunca se insertan ni borran A/B/C para convertir un autorregistro existente.
// Ningún test realiza llamadas a Veriff, MiDecisor o una operación de dinero.
[Collection("SqlIntegration")]
public sealed class ConsentimientoBiometricoLegacySqlTests
{
    [Fact]
    public async Task Legacy_sin_AB_C_puede_aceptar_C_expresamente_sin_repetir_Veriff_ni_crear_credito()
    {
        if (!ConexionLocal(out var cs)) return;
        await using var datos = new Datos(cs); var cuenta = await datos.LegacyListaAsync();
        await using var db = Contexto(cs); var config = Configuracion(); var c = Consentimiento(db, config);
        Assert.False(await RegistroPublicoService.EsAutorregistroAsync(db, cuenta.Usuario));
        Assert.False(await db.Auditorias.AnyAsync(a => a.IdUsuario == cuenta.Usuario));
        var antes = await c.ObtenerEstadoAsync(cuenta.Usuario);
        Assert.True(antes.Habilitado); Assert.False(antes.Aceptado); Assert.Equal("1.3", antes.Documento!.Version);
        Assert.False(await c.PuedeIniciarKycAsync(cuenta.Usuario));
        Assert.Equal("AUTORIZACION_BIOMETRICA_REQUERIDA", (await Piloto(db, config).ObtenerDisponibilidadAsync(cuenta.Usuario)).Estado);
        var sesiones = await db.KycVerificaciones.CountAsync(k => k.IdUsuario == cuenta.Usuario);
        var plazas = await PreparacionWalletService.ContarPlazasAsync(db);

        var aceptado = await c.AutorizarAsync(cuenta.Usuario, new(true, "1.3"), "203.0.113.40");
        Assert.True(aceptado.Habilitado); Assert.True(aceptado.Aceptado);
        Assert.False(await c.PuedeIniciarKycAsync(cuenta.Usuario));
        var disponible = await Piloto(db, config).ObtenerDisponibilidadAsync(cuenta.Usuario);
        Assert.True(disponible.Disponible); Assert.False(disponible.Habilitado);
        Assert.Equal("DISPONIBLE", disponible.Estado);
        var evidencia = Assert.Single(await db.Auditorias.AsNoTracking().Where(a => a.IdUsuario == cuenta.Usuario).ToListAsync());
        Assert.Equal(ConsentimientoBiometricoService.AccionAutorizar, evidencia.Accion);
        Assert.Equal(cuenta.Persona, evidencia.IdPersona);
        using var json = JsonDocument.Parse(evidencia.ValorNuevo!); var e = json.RootElement;
        Assert.Equal("PERFIL_WEB", e.GetProperty("canal").GetString());
        Assert.True(e.GetProperty("autorizaBiometria").GetBoolean());
        Assert.Equal("1.3", e.GetProperty("version").GetString());
        Assert.Equal(PreparacionWalletConfiguracion.AutorizacionSha256, e.GetProperty("sha256").GetString());
        Assert.Equal(ConsentimientoBiometricoService.ShaTextoCasilla, e.GetProperty("textoCasillaSha256").GetString());
        Assert.Equal("https://app.xpaycol.com/legal/v1.3/autorizaciones.pdf", e.GetProperty("urlDocumento").GetString());
        Assert.Equal(sesiones, await db.KycVerificaciones.CountAsync(k => k.IdUsuario == cuenta.Usuario));
        Assert.Equal(plazas, await PreparacionWalletService.ContarPlazasAsync(db));
        Assert.Equal(1, await db.Wallets.CountAsync(w => w.IdPersona == cuenta.Persona));
        await SinCreditoAsync(db, cuenta.Usuario);
    }

    [Theory]
    [InlineData(false, "1.3")]
    [InlineData(true, "1.2")]
    [InlineData(true, null)]
    public async Task Legacy_no_registra_C_sin_casilla_y_version_actual(bool acepta, string? version)
    {
        if (!ConexionLocal(out var cs)) return;
        await using var datos = new Datos(cs); var cuenta = await datos.LegacyListaAsync();
        await using var db = Contexto(cs); var c = Consentimiento(db, Configuracion());
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.AutorizarAsync(cuenta.Usuario, new(acepta, version), null));
        Assert.False(await c.TieneConsentimientoVigenteAsync(cuenta.Usuario));
        Assert.False(await db.Auditorias.AnyAsync(a => a.IdUsuario == cuenta.Usuario));
        await SinCreditoAsync(db, cuenta.Usuario);
    }

    [Theory]
    [InlineData("correo")]
    [InlineData("email_vacio")]
    [InlineData("usuario_inactivo")]
    [InlineData("persona_inactiva")]
    [InlineData("clave")]
    [InlineData("rol_empresa")]
    [InlineData("dos_roles")]
    [InlineData("usuario_empresa")]
    [InlineData("cuenta_compartida")]
    [InlineData("kyc_pendiente")]
    [InlineData("kyc_simulado")]
    [InlineData("kyc_decision")]
    [InlineData("kyc_no_actual")]
    [InlineData("identidad_no_consolidada")]
    [InlineData("identidad_fecha_ausente")]
    [InlineData("wallet_inactiva")]
    [InlineData("wallet_empresa")]
    public async Task Legacy_con_requisito_invalido_no_ofrece_ni_escribe_autorizacion(string caso)
    {
        if (!ConexionLocal(out var cs)) return;
        await using var datos = new Datos(cs); var cuenta = await datos.LegacyListaAsync();
        await datos.InvalidarAsync(cuenta, caso);
        await using var db = Contexto(cs); var c = Consentimiento(db, Configuracion());
        var estado = await c.ObtenerEstadoAsync(cuenta.Usuario);
        Assert.False(estado.Habilitado); Assert.False(estado.Aceptado);
        Assert.False(await c.PuedeIniciarKycAsync(cuenta.Usuario));
        await Assert.ThrowsAsync<InvalidOperationException>(() => c.AutorizarAsync(cuenta.Usuario, new(true, "1.3"), null));
        Assert.False(await db.Auditorias.AnyAsync(a => a.IdUsuario == cuenta.Usuario));
        await SinCreditoAsync(db, cuenta.Usuario);
    }

    [Fact]
    public async Task Revocacion_no_rescata_C_anterior_y_renovacion_explicita_concurrente_es_idempotente()
    {
        if (!ConexionLocal(out var cs)) return;
        await using var datos = new Datos(cs); var cuenta = await datos.LegacyListaAsync(); var config = Configuracion();
        await using var db = Contexto(cs); var c = Consentimiento(db, config);
        await c.AutorizarAsync(cuenta.Usuario, new(true, "1.3"), null);
        await c.AutorizarAsync(cuenta.Usuario, new(true, "1.3"), null);
        Assert.Equal(1, await ContarCAsync(db, cuenta.Usuario));
        var primera = await db.Auditorias.AsNoTracking().SingleAsync(a => a.IdUsuario == cuenta.Usuario);
        db.Auditorias.Add(new Auditoria { IdUsuario = cuenta.Usuario, IdPersona = cuenta.Persona, Modulo = "USUARIOS",
            Accion = ConsentimientoBiometricoService.AccionAutorizar, Entidad = "usuarios", IdEntidad = cuenta.Usuario.ToString(CultureInfo.InvariantCulture),
            Resultado = "REVOCADO", ValorNuevo = primera.ValorNuevo, FechaEvento = DateTime.UtcNow });
        await db.SaveChangesAsync();
        Assert.False(await c.TieneConsentimientoVigenteAsync(cuenta.Usuario));
        Assert.False((await c.ObtenerEstadoAsync(cuenta.Usuario)).Aceptado);
        Assert.Equal("AUTORIZACION_BIOMETRICA_REQUERIDA", (await Piloto(db, config).ObtenerDisponibilidadAsync(cuenta.Usuario)).Estado);
        Assert.Equal(2, await ContarCAsync(db, cuenta.Usuario));
        async Task Aceptar()
        {
            await using var nuevo = Contexto(cs);
            Assert.True((await Consentimiento(nuevo, config).AutorizarAsync(cuenta.Usuario, new(true, "1.3"), null)).Aceptado);
        }
        await Task.WhenAll(Aceptar(), Aceptar());
        Assert.Equal(3, await ContarCAsync(db, cuenta.Usuario));
        Assert.True(await c.TieneConsentimientoVigenteAsync(cuenta.Usuario));
        Assert.False(await c.PuedeIniciarKycAsync(cuenta.Usuario));
        await SinCreditoAsync(db, cuenta.Usuario);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Aceptar_C_NoCreaV1SolicitudNiHabilitacion_YRespetaPoliticaCapacidad(bool sinLimite)
    {
        if (!ConexionLocal(out var cs)) return;
        await using var datos = new Datos(cs); var cuenta = await datos.LegacyListaAsync(); var config = Configuracion();
        config[CapacidadUsuariosPiloto.ClaveSinLimite] = sinLimite ? "true" : "false";
        await datos.Cuentas.OcuparHastaAsync(50, cuenta.Usuario);
        await using var db = Contexto(cs);
        await Consentimiento(db, config).AutorizarAsync(cuenta.Usuario, new(true, "1.3"), null);
        var servicio = Piloto(db, config);
        var disponible = await servicio.ObtenerDisponibilidadAsync(cuenta.Usuario);
        if (sinLimite)
        {
            Assert.True(disponible.Disponible);
            Assert.False(disponible.Habilitado);
            Assert.Equal(50, await PreparacionWalletService.ContarPlazasAsync(db));
            await SinCreditoAsync(db, cuenta.Usuario);
            return;
        }
        Assert.Equal("PILOTO_LLENO", disponible.Estado); Assert.False(disponible.Disponible);
        var intento = await servicio.AsegurarHabilitacionAsync(cuenta.Usuario);
        Assert.Equal("PILOTO_LLENO", intento.Estado); Assert.False(intento.Habilitado);
        Assert.Equal(50, await PreparacionWalletService.ContarPlazasAsync(db));
        await SinCreditoAsync(db, cuenta.Usuario);
    }

    private static Task<int> ContarCAsync(XpayDbContext db, long id) => db.Auditorias.CountAsync(a => a.IdUsuario == id
        && a.Accion == ConsentimientoBiometricoService.AccionAutorizar);
    private static async Task SinCreditoAsync(XpayDbContext db, long id)
    {
        Assert.False(await db.CarteraSolicitudesCupo.AnyAsync(s => s.IdUsuario == id));
        Assert.False(await db.CarteraCuposOrdinarios.AnyAsync(s => s.IdUsuario == id));
        Assert.False(await db.CarteraAutorizacionesConsultaRiesgo.AnyAsync(s => s.IdUsuario == id));
        Assert.Equal(0, await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM dbo.cartera_piloto_habilitaciones WHERE id_usuario={0}", id).SingleAsync());
    }
    private static IConfigurationRoot Configuracion()
    {
        var config = ConsentimientoBiometricoCompatibilidadTests.Configuracion("1.3");
        config["MIDECISOR_PRODUCTION_ENABLED"] = "true";
        config[AltaUsuarioPilotoService.ClaveHabilitada] = "true";
        config[AltaUsuarioPilotoService.ClaveMaxUsuarios] = "50";
        return config;
    }
    private static ConsentimientoBiometricoService Consentimiento(XpayDbContext db, IConfiguration config) =>
        new(db, config, AmbienteXpayTests.Ambiente("Production"), TimeProvider.System);
    private static CarteraPilotoService Piloto(XpayDbContext db, IConfiguration config) =>
        new(db, config, Consentimiento(db, config), new(db), TimeProvider.System);
    private static XpayDbContext Contexto(string cs) => new(new DbContextOptionsBuilder<XpayDbContext>().UseSqlServer(cs).Options);
    private static bool ConexionLocal(out string cs)
    {
        cs = Environment.GetEnvironmentVariable("ConnectionStrings__XpayConnection") ?? "";
        if (string.IsNullOrWhiteSpace(cs))
        {
            Assert.False(!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"))
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("GITHUB_ACTIONS")), "CI exige SQL efímero para consentimiento legacy.");
            return false;
        }
        var host = new SqlConnectionStringBuilder(cs).DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',')[0];
        Assert.True(host is "127.0.0.1" or "localhost" or "::1", "Estas pruebas solo admiten SQL local.");
        return true;
    }

    private sealed class Datos(string cs) : IAsyncDisposable
    {
        internal PreparacionWalletSqlTests.Semillero Cuentas { get; } = new(cs);
        private readonly List<long> _convenios = [];
        public async Task<PreparacionWalletSqlTests.Cuenta> LegacyListaAsync()
        {
            var cuenta = await Cuentas.CuentaAsync(publica: false);
            await Cuentas.ConfirmarCorreoAsync(cuenta);
            await Cuentas.AprobarIdentidadAsync(cuenta);
            await using var db = Contexto(cs);
            var persona = await db.Personas.SingleAsync(p => p.IdPersona == cuenta.Persona);
            persona.PrimerApellido = "PRUEBA"; persona.ApellidoVerificadoCompleto = "PRUEBA SINTETICA";
            db.Wallets.Add(new Wallet { IdPersona = cuenta.Persona, IdUnidadNegocio = persona.IdUnidadNegocio,
                TipoWallet = "PERSONA", Estado = "ACTIVA", NombreWallet = "Wallet legacy sintética", FechaCreacion = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return cuenta;
        }
        public async Task InvalidarAsync(PreparacionWalletSqlTests.Cuenta cuenta, string caso)
        {
            await using var db = Contexto(cs);
            switch (caso)
            {
                case "correo": await db.Usuarios.Where(u => u.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailVerificado, false)); break;
                case "email_vacio": await db.Personas.Where(p => p.IdPersona == cuenta.Persona).ExecuteUpdateAsync(s => s.SetProperty(p => p.Email, "")); break;
                case "usuario_inactivo": await db.Usuarios.Where(u => u.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(u => u.Estado, "INACTIVO")); break;
                case "persona_inactiva": await db.Personas.Where(p => p.IdPersona == cuenta.Persona).ExecuteUpdateAsync(s => s.SetProperty(p => p.Estado, "INACTIVA")); break;
                case "clave": await db.Usuarios.Where(u => u.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(u => u.RequiereCambioClave, true)); break;
                case "rol_empresa":
                case "dos_roles":
                    var rol = await db.Roles.Where(r => r.Codigo == "ADMIN_XPAY" && r.Estado == "ACTIVO").Select(r => r.IdRol).SingleAsync();
                    if (caso == "rol_empresa") await db.UsuarioRoles.Where(ur => ur.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(ur => ur.Estado, "INACTIVO"));
                    db.UsuarioRoles.Add(new() { IdUsuario = cuenta.Usuario, IdRol = rol, Estado = "ACTIVO", FechaAsignacion = DateTime.UtcNow });
                    break;
                case "usuario_empresa":
                    var convenio = new LibranzaEmpresaConvenio { NombreEmpresa = "Convenio sintético C legacy", Nit = Guid.NewGuid().ToString("N")[..15],
                        Estado = "ACTIVO", PeriodicidadPago = "MENSUAL", PorcentajeMaximoCupo = 30m, FechaInicio = DateTime.UtcNow, CreatedAt = DateTime.UtcNow };
                    db.LibranzaEmpresasConvenio.Add(convenio); await db.SaveChangesAsync(); _convenios.Add(convenio.IdConvenio);
                    db.LibranzaUsuariosEmpresa.Add(new() { IdUsuario = cuenta.Usuario, IdConvenio = convenio.IdConvenio, Estado = "ACTIVO", CreatedAt = DateTime.UtcNow });
                    break;
                case "cuenta_compartida":
                    var otra = await Cuentas.CuentaAsync(publica: false);
                    await db.Usuarios.Where(u => u.IdUsuario == otra.Usuario).ExecuteUpdateAsync(s => s.SetProperty(u => u.IdPersona, cuenta.Persona)); break;
                case "kyc_pendiente": await db.Usuarios.Where(u => u.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(u => u.EstadoKycActual, "PENDIENTE")); break;
                case "kyc_simulado": await db.KycVerificaciones.Where(k => k.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(k => k.Proveedor, "SIMULACION_QA")); break;
                case "kyc_decision": await db.KycVerificaciones.Where(k => k.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(k => k.Decision, "declined")); break;
                case "kyc_no_actual": await db.KycVerificaciones.Where(k => k.IdUsuario == cuenta.Usuario).ExecuteUpdateAsync(s => s.SetProperty(k => k.EsActual, false)); break;
                case "identidad_no_consolidada": await db.Personas.Where(p => p.IdPersona == cuenta.Persona).ExecuteUpdateAsync(s => s.SetProperty(p => p.IdentidadVerificada, false)); break;
                case "identidad_fecha_ausente": await db.Personas.Where(p => p.IdPersona == cuenta.Persona).ExecuteUpdateAsync(s => s.SetProperty(p => p.IdentidadVerificadaFecha, (DateTime?)null)); break;
                case "wallet_inactiva": await db.Wallets.Where(w => w.IdPersona == cuenta.Persona).ExecuteUpdateAsync(s => s.SetProperty(w => w.Estado, "INACTIVA")); break;
                case "wallet_empresa": await db.Wallets.Where(w => w.IdPersona == cuenta.Persona).ExecuteUpdateAsync(s => s.SetProperty(w => w.TipoWallet, "COMERCIO")); break;
                default: throw new InvalidOperationException("Caso sintético desconocido.");
            }
            await db.SaveChangesAsync();
        }
        public async ValueTask DisposeAsync()
        {
            await using var db = Contexto(cs);
            await db.LibranzaUsuariosEmpresa.Where(u => _convenios.Contains(u.IdConvenio)).ExecuteDeleteAsync();
            await db.LibranzaEmpresasConvenio.Where(c => _convenios.Contains(c.IdConvenio)).ExecuteDeleteAsync();
            await Cuentas.DisposeAsync();
        }
    }
}
