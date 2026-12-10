import { useBrebEnviosConfig } from '../hooks/useBrebEnviosConfig.ts';
import { Link, Navigate, Outlet, useLocation, useNavigate } from 'react-router-dom';
import { useAuth, getViewForUser } from '../auth/AuthContext.tsx';
import { WalletShell, type WalletNavItem, type WalletPrimaryAction } from './wallet/WalletShell.tsx';
import { WalletNotificationsProvider } from './wallet/WalletNotificationsContext.tsx';
import { useComercioScope } from '../auth/useComercioScope.ts';
import { CommerceNotificationsProvider } from './comercio/CommerceNotificationsContext.tsx';
import { CommerceNotificationBell } from './comercio/CommerceNotificationBell.tsx';
import { WalletPrimerIngreso } from './wallet/WalletPrimerIngreso.tsx';
import { BrandMark } from './BrandMark.tsx';
import { perfilSesionVisible } from '../auth/sessionDisplay.ts';
import { SoloQa } from '../config/SoloQa.tsx';
import { useTiendaDemoDisponible } from '../hooks/useTiendaDemoDisponible.ts';
import { usePasarelaCompleta } from '../hooks/usePasarelaCompleta.ts';
import './profile/PreparacionWalletSection.css';

function getApiLabel(): string {
  const url = import.meta.env.VITE_API_BASE_URL ?? 'http://localhost:5000';
  try {
    const { hostname } = new URL(url);
    return hostname === 'localhost' || hostname === '127.0.0.1' ? 'local' : hostname;
  } catch {
    return url;
  }
}

export function Layout() {
  const { user, logout } = useAuth();
  const navigate          = useNavigate();
  const { pathname }      = useLocation();
  const view              = user ? getViewForUser(user) : 'wallet';
  const accesoPerfil      = view === 'wallet' && user?.requierePerfil === true;
  const nuevoBreb = useBrebEnviosConfig(user ? String(user.idUsuario) : 'sin-sesion', view === 'wallet' && !accesoPerfil);
  // Fase 70.4-E: rol_comercio fino (CAJERO/ADMIN_SEDE_COMERCIO/ADMIN_COMERCIO)
  // para decidir qué enlaces de Caja/Cuadre mostrar — RequireView solo conoce
  // la vista coarse ('comercio'). enabled=false fuera de esa vista para no
  // llamar /api/comercio/mi-scope sin el rol global COMERCIO.
  const { scope: comercioScope } = useComercioScope(view === 'comercio');
  const pasarelaCompleta = usePasarelaCompleta(view === 'comercio');
  const tiendaDemoDisponible = useTiendaDemoDisponible(view === 'comercio' && comercioScope?.rolComercio === 'ADMIN_COMERCIO');

  function handleLogout() {
    logout();
    navigate('/login');
  }

  if (accesoPerfil && pathname !== '/mi-wallet/perfil') return <Navigate to="/mi-wallet/perfil" replace />;

  if (accesoPerfil) return <div className="wallet-onboarding-shell">
    <header className="onboarding-header"><BrandMark variant="logo" theme="teal" className="onboarding-brand" />
      <div><span className="onboarding-user">{user?.usuario}</span><button type="button" onClick={handleLogout}>Cerrar sesión</button></div>
    </header><main><Outlet /></main>
  </div>;

  // ── Vista wallet: shell nuevo (hero verde + bottom nav), aislado de
  // admin/comercio/empresa, que siguen usando el <div className="layout">
  // de abajo sin ningún cambio. ────────────────────────────────────────
  if (view === 'wallet' && !accesoPerfil) {
    const handleAction = (action: WalletPrimaryAction) => {
      switch (action) {
        // UserWalletPage.tsx ahora lee el tab desde ?tab= (UI-3B) — cada
        // acción navega directo al tab real correspondiente.
        case 'receive':
          navigate('/mi-wallet?tab=recibir');
          break;
        case 'send':
          navigate('/mi-wallet?tab=enviar');
          break;
        case 'pay-qr':
          navigate('/mi-wallet?tab=pagar');
          break;
        case 'withdraw-bank':
          navigate('/mi-wallet?tab=banco');
          break;
        // XPAY-375 — retiro Bre-B REAL, ruta propia y separada de 'banco'
        // (simulado) y de 'breb-key' (envío a terceros, todavía sin ruta).
        case 'withdraw-breb-real':
          navigate('/mi-wallet?tab=retirar-breb');
          break;
        case 'breb-key':
        case 'where-to-buy':
          // Sin ruta/backend real todavía. breb-key en particular NO debe
          // reutilizar el retiro Bre-B real (son funciones distintas).
          break;
      }
    };

    const handleNavigate = (item: WalletNavItem) => {
      switch (item) {
        case 'home':
          navigate('/mi-wallet');
          break;
        case 'movements':
          navigate('/mi-wallet?tab=movimientos');
          break;
        case 'qr':
          navigate('/mi-wallet?tab=pagar');
          break;
        case 'products':
          navigate('/mi-wallet/cartera');
          break;
        case 'profile':
          // WalletShell ya abre ProfileSheet internamente; nada que navegar.
          break;
      }
    };

    const activeNav: WalletNavItem | undefined =
      pathname === '/mi-wallet/cartera' || pathname === '/mi-wallet/libranza' ? 'products' :
      pathname === '/mi-wallet' ? 'home' :
      undefined;

    return (
      // XPAY-431 (Block C v1) — WalletNotificationsProvider envuelve tanto
      // WalletShell (WalletHero, donde vive la campana) como <Outlet/>
      // (UserWalletPage.tsx, donde se cargan los movimientos) para que
      // ambos compartan el mismo estado de notificaciones — son ramas
      // hermanas del árbol, sin esto no tendrían forma de comunicarse
      // (hallazgo central de la auditoría XPAY-430).
      <WalletNotificationsProvider key={user?.idUsuario}>
        <WalletPrimerIngreso key={user?.idUsuario} perfil={pathname === '/mi-wallet/perfil'} envolver={(contenido, preparando) => <WalletShell
          userName={user?.usuario}
          activeNav={activeNav}
          onLogout={handleLogout}
          onAction={handleAction}
          brebEnviosHabilitado={!nuevoBreb.conocido || nuevoBreb.habilitado}
          onNavigate={handleNavigate}
          // XPAY-392 — "Mi perfil" (ProfileSheet) deja de estar deshabilitado:
          // navega a la página real de Perfil. WalletShell ya abre el mismo
          // ProfileSheet tanto desde el ícono del hero como desde el ítem
          // "Perfil" de BottomNav (ver handleNavigate 'profile' abajo, sin
          // cambios) — un solo camino, sin comportamiento duplicado.
          onOpenProfileDetail={() => navigate('/mi-wallet/perfil')}
          preparando={preparando}
        >
          {contenido}
        </WalletShell>}>
          <Outlet />
        </WalletPrimerIngreso>
      </WalletNotificationsProvider>
    );
  }

  return (
    <div className="layout">
      <nav className="nav">
        <span className="nav-brand">{view === 'admin' ? 'XPAY Admin' : 'XPAY'}</span>

        <div className="nav-links">
          {view === 'contabilidad' && (
            <>
              <Link to="/ledger/listado">Ledger</Link>
              <Link to="/ledger">Buscar ledger</Link>
            </>
          )}
          {view === 'admin' && (
            <>
              <Link to="/dashboard">Dashboard</Link>
              <Link to="/wallets/listado">Wallets</Link>
              <Link to="/wallets">Buscar wallet</Link>
              <Link to="/comercios/listado">Comercios</Link>
              <Link to="/comercios">Buscar comercio</Link>
              <Link to="/ventas-qr/listado">Ventas QR</Link>
              <Link to="/ledger/listado">Ledger</Link>
              <Link to="/ledger">Buscar ledger</Link>
              <Link to="/retiros/listado">Retiros Manuales</Link>
              <Link to="/retiros">Buscar retiro</Link>
              <Link to="/admin/breb-llaves">Llaves Bre-B</Link>
              <Link to="/admin/breb-retiros">Retiros Bre-B</Link>
              {user?.roles.some(rol => rol === 'ADMIN_XPAY' || rol === 'SUPERUSUARIO') && <Link to="/admin/recargas-por-conciliar">Recargas por conciliar</Link>}
              <Link to="/admin/libranza-convenios">Convenios Libranza</Link>
              {user?.roles.some(rol => rol === 'ADMIN_XPAY' || rol === 'SUPERUSUARIO') && <Link to="/admin/nomina-vinculaciones">Coincidencias de nómina</Link>}
              {user?.roles.some(rol => rol === 'ADMIN_XPAY' || rol === 'SUPERUSUARIO') && <Link to="/admin/nomina-autorizaciones">Autorizaciones de anticipo</Link>}
              <Link to="/admin/comercios-aliados">Comercios Aliados</Link>
              <Link to="/admin/parametros-liquidacion-comercio">Parámetros Liquidación</Link>
              {user?.roles.some(rol => rol === 'ADMIN_XPAY' || rol === 'SUPERUSUARIO') && !user.roles.includes('CONSULTA_CONTABLE_XPAY') && <Link to="/admin/tarifas-cobro">Tarifas de cobro</Link>}
              <Link to="/admin/cartera-ordinaria">Cartera Ordinaria</Link>
              <Link to="/admin/wallet-recaudos-comercio">Liquidación Recaudos Comercio</Link>
              <Link to="/admin/wallet-cierres-comercio">Cierres Diarios Comercio</Link>
              <Link to="/admin/usuarios">Usuarios</Link>
            </>
          )}
          {view === 'comercio' && (
            <>
              <Link to="/mi-comercio">Mi Comercio</Link>
              {tiendaDemoDisponible && <Link to="/comercio/tienda-demo">Tienda demo</Link>}
              {pasarelaCompleta && <>
                <Link to="/comercio/cobrar">Cobrar con QR</Link>
                <Link to="/comercio/cobros">Mis cobros</Link>
                {comercioScope?.rolComercio === 'ADMIN_COMERCIO' && <Link to="/comercio/integraciones">Integraciones</Link>}
              </>}
              {comercioScope && ['CAJERO', 'ADMIN_SEDE_COMERCIO'].includes(comercioScope.rolComercio) && (
                <Link to="/comercio/mi-caja">Mi Caja</Link>
              )}
              {comercioScope && ['ADMIN_SEDE_COMERCIO', 'ADMIN_COMERCIO'].includes(comercioScope.rolComercio) && (
                <Link to="/comercio/cajas">Cajas</Link>
              )}
            </>
          )}
          {view === 'empresa'  && (
            <>
              <Link to="/mi-empresa">Mi Empresa</Link>
              <Link to="/mi-empresa/libranza">Empleados Libranza</Link>
            </>
          )}
        </div>

        <div className="nav-user">
          {/* XPAY-438 — campana de notificación operacional de venta QR,
              solo vista comercio. El provider vive aquí (dentro del <nav>
              persistente entre rutas /comercio/*, no dentro del <Outlet/>
              que sí cambia) para que el polling propio no se reinicie al
              navegar entre Mi Comercio/Mi Caja/Cajas. idComercioExistente
              puede llegar undefined mientras useComercioScope resuelve —
              el provider espera de forma segura (ver CommerceNotifications
              Context.tsx). */}
          {view === 'comercio' && (
            <CommerceNotificationsProvider idComercioExistente={comercioScope?.idComercioExistente ?? null}>
              <CommerceNotificationBell />
            </CommerceNotificationsProvider>
          )}
          {user && <div className="nav-session" role="group" aria-label="Usuario activo">
            <span className="nav-session-name">{user.usuario}</span>
            <span className="nav-session-profile">{perfilSesionVisible(user, comercioScope?.rolComercio)}</span>
          </div>}
          <SoloQa><span className="app-env">API: {getApiLabel()}</span></SoloQa>
          <button className="logout-button" onClick={handleLogout}>Cerrar sesión</button>
        </div>
      </nav>
      <main className="main-content">
        <Outlet />
      </main>
    </div>
  );
}
