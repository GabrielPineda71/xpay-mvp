using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Xpay.Api.Common;
using Xunit;

namespace Xpay.Api.Tests.Common;

// Bloqueo financiero, fase visual — reglas de arquitectura para que ningún
// endpoint ni escritura nueva se salte el interruptor sin una decisión
// explícita:
//   · todo endpoint de escritura lleva [OperacionFinanciera] o figura aquí
//     como no financiero (con su motivo);
//   · ninguna escritura en las tablas de dinero esquiva el change tracker
//     (BloqueoFinancieroInterceptor solo ve SaveChanges).
public sealed class BloqueoFinancieroArquitecturaTests
{
    // Escrituras que NO mueven dinero ni crean obligaciones. Un endpoint nuevo
    // que no esté aquí ni lleve [OperacionFinanciera] hace fallar la prueba.
    private static readonly HashSet<string> NoFinancieros =
    [
        // Merchant server credentials and ownership handshake do not create a
        // bank QR, obligation or balance movement. Revocation stays available
        // during a financial pause; cobro creation is classified separately.
        "PasarelaIntegracionController.Crear", "PasarelaIntegracionController.Verificar",
        "PasarelaIntegracionController.Revocar",
        // Identidad, sesión, perfil y KYC (navegación y visualización).
        "AuthController.Login", "AuthController.CambiarClave", "AuthController.CambiarClaveObligatoria",
        "RecuperacionClaveController.SolicitarRecuperacion", "RecuperacionClaveController.RestablecerClave",
        "RegistroPublicoController.Registrar", "RegistroPublicoController.VerificarEmail",
        "RegistroPublicoController.ReenviarVerificacion",
        // Business operator invitations: typed login, own password, verified
        // email, scoped permissions and audit. No personal Wallet, KYC, funds,
        // movements, ledger or financial obligations are created here.
        "AdminAccesosNegocioController.InvitarComercio", "AdminAccesosNegocioController.ReenviarComercio",
        "AdminAccesosNegocioController.DesactivarComercio", "AdminAccesosNegocioController.ReactivarComercio",
        "AdminAccesosNegocioController.InvitarEmpresa", "AdminAccesosNegocioController.ReenviarEmpresa",
        "AdminAccesosNegocioController.DesactivarEmpresa", "AdminAccesosNegocioController.ReactivarEmpresa",
        "AccesosNegocioController.Consultar", "AccesosNegocioController.Aceptar",
        "UsuariosController.RegistrarInicial", "UsuariosController.RegistrarUsuarioFinal",
        "UsuariosController.ActualizarMiPerfil",
        // Declaración propia auditada: completa solo el apellido faltante,
        // sin crear solicitudes, consultar riesgo ni generar cupos.
        "UsuariosController.CompletarPrimerApellido",
        // Registro guiado: domicilio, aceptaciones A/B y sincronización
        // de identidad no mueven dinero. Activar equivale al alta piloto con
        // Wallet/saldo0: no crea movimientos, ledger, deuda ni cupo; todas las
        // operaciones monetarias conservan su interruptor independiente.
        "PreparacionWalletController.Datos",
        "PreparacionWalletController.ActualizarIdentidad", "PreparacionWalletController.Activar",
        "KycController.VeriffSession", "KycController.VeriffWebhook", "KycController.ReconciliarVeriff",
        "KycController.SimularEstadoQa",
        // Consentimiento propio separado; no crea una Wallet ni asigna cupos.
        "ConsentimientoBiometricoController.Autorizar",
        // Administración de usuarios (el alta del piloto crea una wallet con saldo 0).
        "UsuariosAdminController.AltaUsuarioPiloto", "UsuariosAdminController.Activar",
        "UsuariosAdminController.Inactivar", "UsuariosAdminController.Desbloquear",
        "UsuariosAdminController.RestablecerClave", "UsuariosAdminController.AsignarRol",
        "UsuariosAdminController.RevocarRol", "UsuariosAdminController.RestablecerPin",
        // PIN transaccional propio: crear/cambiar no mueve dinero (se crea antes de operar).
        "PinController.Crear", "PinController.Cambiar",
        // Verificación de contactos y preferencias: deben funcionar con el interruptor cerrado.
        "ContactosController.SolicitarCodigo", "ContactosController.Verificar", "ContactosController.Preferencias",
        // Solo ambientes no productivos (404 en productivo).
        "QaClientePruebaController.Crear", "QaIdentidadPruebaController.Preparar",
        "ComerciosAliadosController.BackfillDemoContexto",
        // Configuración y catálogos: no escriben ledger, saldos ni cupos.
        // Versionar una tarifa sólo guarda configuración/auditoría; simular
        // sólo calcula. Su aplicación monetaria exige el interruptor en el
        // servicio de pagos bancarios, dentro de su transacción contable.
        "ComercioTarifasController.Guardar", "ComercioTarifasController.Simular",
        // Vista previa de gastos: sólo calcula importes explícitos; no persiste,
        // reserva saldos, crea obligaciones ni envía pagos al banco.
        "TesoreriaController.Calcular",
        "CarteraOrdinariaController.CrearParametro", "CarteraOrdinariaController.UpsertParametro",
        "CarteraOrdinariaController.UpsertPolitica",
        "CarteraOrdinariaController.CreateGastoCobranza", "CarteraOrdinariaController.UpdateGastoCobranza",
        "CarteraOrdinariaController.SimularUtilizacion", "CarteraOrdinariaController.EjecutarLotePurgaB4",
        "LibranzaController.CrearConvenio", "LibranzaController.ActualizarConvenio",
        "LibranzaController.CrearParametros", "LibranzaController.ActualizarParametros",
        "LibranzaController.CrearRango", "LibranzaController.ActualizarRango",
        "LibranzaController.AsociarUsuarioEmpresa", "LibranzaController.AsociarEmpleadoUsuario",
        // Revisión manual: solo vínculo y auditoría, sin Wallet/cupo/dinero nuevos.
        "LibranzaVinculacionController.Aprobar",
        // Administración del permiso de producto: no mueve dinero ni crea
        // cupos/obligaciones. Revocar también debe funcionar con el interruptor
        // financiero cerrado; solicitar el anticipo conserva su propio control.
        "LibranzaAutorizacionAnticipoController.Autorizar",
        "LibranzaAutorizacionAnticipoController.Revocar",
        "LibranzaEmpresaController.ImportarEmpleados", "LibranzaEmpresaController.CancelarLote",
        // Manual operational setup creates only a merchant and zero-balance Wallet,
        // persisted link and audit. No ledger, movement, funds, role or KYC write.
        "ComerciosAliadosController.HabilitarOperativo",
        "ComerciosAliadosController.Crear", "ComerciosAliadosController.Actualizar",
        "ComerciosAliadosController.Activar", "ComerciosAliadosController.Inactivar",
        "ComerciosAliadosController.CrearRepresentante", "ComerciosAliadosController.ActualizarRepresentante",
        "ComerciosAliadosController.CrearEstablecimiento", "ComerciosAliadosController.ActualizarEstablecimiento",
        "ComerciosAliadosController.CrearUsuarioSolicitado", "ComerciosAliadosController.ActualizarUsuarioSolicitado",
        "ComerciosAliadosController.SubirDocumento", "ComerciosAliadosController.EliminarDocumento",
        "ComerciosAliadosController.VincularOperativo", "ComerciosAliadosController.CrearCondicion",
        "ComerciosAliadosController.ActualizarCondicion", "ComerciosAliadosController.CrearParametro",
        "ComerciosAliadosController.ActualizarParametro", "ComerciosAliadosController.CrearUsuarioOperativo",
        "ComerciosAliadosController.ActualizarUsuarioOperativo", "ComerciosAliadosController.ImportarParametros",
        "ComerciosAliadosController.CopiarGlobalAComercio",
        // Cajas y cierres de comercio: arqueos y estados, sin asientos.
        "WalletCajaComercioController.Abrir", "WalletCajaComercioController.CorregirFondoInicial",
        "WalletCajaComercioController.IniciarCuadre", "WalletCajaComercioController.Cerrar",
        "WalletCajaComercioController.Revisar", "WalletCierreDiarioComercioController.Generar",
        "AdminWalletCierresDiariosComercioController.Revisar", "AdminWalletCierresDiariosComercioController.Cerrar",
        // Webhook de Passport: SIN atributo a propósito. El evento se registra y
        // LibranzaRecaudoAplicacionService exige el interruptor antes de aplicar:
        // queda sin procesar y Passport reintenta (nunca un 200 sin procesar).
        "PassportWebhookController.Webhook",
        // Signed merchant callback updates only three isolated QA demo tables after
        // authenticating the existing payment over HTTPS. It never calls a provider
        // payment setter or writes Wallet/ledger. Creation has OperacionFinanciera.
        "QaDemoTiendaController.Webhook",
        // Scoped login ticket and sign-out do not move funds. The signed callback
        // confirms only private merchant state after authenticated payment lookup.
        "PrivatePilotAccessController.Bootstrap", "PrivatePilotStoreController.Logout", "PrivatePilotStoreController.Webhook",
    ];

    private static readonly Type[] AtributosEscritura =
        [typeof(HttpPostAttribute), typeof(HttpPutAttribute), typeof(HttpPatchAttribute), typeof(HttpDeleteAttribute)];

    private static IEnumerable<(string Nombre, MethodInfo Metodo)> EndpointsDeEscritura() =>
        typeof(OperacionFinancieraAttribute).Assembly.GetTypes()
            .Where(t => typeof(ControllerBase).IsAssignableFrom(t) && !t.IsAbstract)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>().Any(a => AtributosEscritura.Contains(a.GetType())))
            .Select(m => ($"{m.DeclaringType!.Name}.{m.Name}", m));

    [Fact]
    public void Todo_endpoint_de_escritura_esta_clasificado()
    {
        var sinClasificar = EndpointsDeEscritura()
            .Where(e => e.Metodo.GetCustomAttribute<OperacionFinancieraAttribute>() is null && !NoFinancieros.Contains(e.Nombre))
            .Select(e => e.Nombre)
            .ToList();

        Assert.True(sinClasificar.Count == 0,
            "Endpoints de escritura sin [OperacionFinanciera] ni clasificación no financiera: " + string.Join(", ", sinClasificar));
    }

    [Fact]
    public void Ningun_no_financiero_lleva_ademas_el_atributo_y_la_lista_no_tiene_restos()
    {
        var endpoints = EndpointsDeEscritura().ToDictionary(e => e.Nombre, e => e.Metodo);
        var restos = NoFinancieros.Where(n => !endpoints.ContainsKey(n)).ToList();
        var dobles = NoFinancieros.Where(n => endpoints.TryGetValue(n, out var m)
            && m.GetCustomAttribute<OperacionFinancieraAttribute>() is not null).ToList();
        Assert.True(restos.Count == 0, "Clasificados que ya no existen: " + string.Join(", ", restos));
        Assert.True(dobles.Count == 0, "Marcados a la vez como no financieros: " + string.Join(", ", dobles));
    }

    [Theory]
    [InlineData("WalletsController.Transferir")]
    [InlineData("QrController.Pagar")]
    [InlineData("WalletRecargaComercioController.Recargar")]
    [InlineData("CarteraOrdinariaController.ConfirmarAvanceWallet")]
    [InlineData("CarteraOrdinariaController.SolicitarCupo")]
    [InlineData("BrebController.RegistrarMiLlave")]
    [InlineData("BrebController.SolicitarRetiroReal")]
    [InlineData("LibranzaClienteController.SolicitarAnticipo")]
    public void Operaciones_clave_llevan_el_atributo(string nombre)
    {
        var metodo = EndpointsDeEscritura().Where(e => e.Nombre == nombre).Select(e => e.Metodo).SingleOrDefault();
        Assert.NotNull(metodo);
        Assert.NotNull(metodo.GetCustomAttribute<OperacionFinancieraAttribute>());
    }

    // SQL directo o ExecuteUpdate/ExecuteDelete sobre las tablas de dinero
    // esquivaría el interceptor: no debe existir en el código de la API.
    [Fact]
    public void Ninguna_escritura_de_dinero_esquiva_el_change_tracker()
    {
        var raiz = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Xpay.Api"));
        Assert.True(Directory.Exists(raiz), $"No se encontró el código de la API en {raiz}.");

        var sqlDirecto = new Regex(
            @"\b(UPDATE|INSERT\s+INTO|DELETE\s+FROM|MERGE)\s+(dbo\.)?(wallet_saldos|wallet_movimientos|ledger_transacciones|ledger_movimientos|cartera_cupos_ordinarios|cartera_utilizaciones)\b",
            RegexOptions.IgnoreCase);
        var masivo = new Regex(
            @"\b(WalletSaldos|WalletMovimientos|LedgerTransacciones|LedgerMovimientos|CarteraCuposOrdinarios|CarteraUtilizaciones)\b[^;]*\.Execute(Update|Delete)",
            RegexOptions.Singleline);

        var hallazgos = Directory.EnumerateFiles(raiz, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                     && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => { var t = File.ReadAllText(f); return sqlDirecto.IsMatch(t) || masivo.IsMatch(t); })
            .Select(Path.GetFileName)
            .ToList();

        Assert.True(hallazgos.Count == 0, "Escrituras de dinero fuera del change tracker en: " + string.Join(", ", hallazgos));
    }
}
