import { FormEvent, useCallback, useEffect, useRef, useState } from 'react';
import { useNavigate, useSearchParams } from 'react-router-dom';
import QRCode from 'qrcode';
import { useAuth } from '../auth/AuthContext.tsx';
import { get, post, ApiError, HttpUncertainError } from '../api/client.ts';
import { actorFinanciero, prepararIntencion, intencionPendiente, finalizarIntencion, vincularIntencion, cabecerasFinancieras, type IntentoFinanciero } from '../utils/intencionFinanciera.ts';
import { fmtMoney, fmtDate } from '../utils.ts';
import { ambienteXpay, monedaVisible } from '../config/ambiente.ts';
import { SoloQa } from '../config/SoloQa.tsx';
import { HeroBalanceCard } from '../components/wallet/HeroBalanceCard.tsx';
import { BrebEnviarLlave } from '../components/wallet/BrebEnviarLlave.tsx';
import { BrebEnviosConfiguracionAviso } from '../components/wallet/BrebEnviosConfiguracionAviso.tsx';
import { useBrebEnviosConfig, useEnvioBrebPendiente } from '../hooks/useBrebEnviosConfig.ts';
import { useQrScanner } from '../hooks/useQrScanner.ts';
import { QrScannerOverlay } from '../components/wallet/QrScannerOverlay.tsx';
import { WalletRecargaBreb } from '../components/wallet/WalletRecargaBreb.tsx';
import { useWalletNotifications } from '../components/wallet/WalletNotificationsContext.tsx';
import { esPinValido, LONGITUD_PIN, MENSAJE_FORMATO_PIN, soloDigitosPin } from '../utils/pinTransaccional.ts';

// Fase 71.2-E-C: DEMO_MAP eliminado — la wallet propia se resuelve vía
// GET /api/wallets/mi-wallet (claim idPersona del JWT), no por username.

// Polling interval for automatic wallet refresh (QA/Demo phase)
// Production: replace with SignalR/WebSocket push notifications
const POLL_INTERVAL_MS = 7000;

// XPAY QR payload types — QA/Demo phase (no cryptographic signing in this phase)
// See docs/QA_QR_MONEY_FLOW.md for full specification
// `env` = ambiente del build que generó el QR (ambienteXpay()); un QR de
// otro ambiente se rechaza al leerlo.
interface XpayTransferQR {
  type: 'XPAY_TRANSFER';
  env:  string;
  version: number;
  receiverUser:     string;
  receiverWalletId: number;
  amount:   number | null;
  currency: string;
}

interface XpayMerchantQR {
  type: 'XPAY_MERCHANT_PAYMENT';
  env:  string;
  version: number;
  merchantName: string;
  qrCode:  string;
  amount:  number | null;
  currency: string;
}

// XPAY-451 §3 — respuesta de GET /api/qr/resolver (preview read-only ANTES
// del POST financiero). Espejo exacto de QrResolverResponse
// (backend/DTOs/QrResolverResponse.cs). NombreComercio/NombreTienda son la
// ÚNICA fuente confiable de esos nombres — XpayMerchantQR.merchantName
// (arriba) nunca se usa como autoridad, ni siquiera cuando viene poblado.
interface QrPreview {
  codigoQr:       string;
  idComercio:     number;
  nombreComercio: string;
  idTienda:       number;
  nombreTienda:   string;
}

// Respuesta de GET /api/wallets/destinatario/{idWallet} — espejo de
// DestinatarioWalletResponse (backend). Única fuente del destinatario que se
// muestra y se confirma en Enviar: XpayTransferQR.receiverUser nunca es
// autoridad, solo se compara con este usuario.
interface DestinatarioVerificado {
  idWallet:      number;
  usuario:       string;
  nombreVisible: string | null;
}

interface Movimiento {
  idMovimiento:   number;
  fecha:          string;
  tipoMovimiento: string;
  naturaleza:     string;
  valor:          number;
  saldoDespues:   number;
  descripcion:    string | null;
  referenciaTipo: string | null;
  referenciaId:   number | null;
  nombreContraparte?: string | null;
}

interface EstadoCuenta {
  idWallet:        number;
  nombreWallet:    string;
  estado:          string;
  saldoDisponible: number;
  // XPAY-375 — expuesto por primera vez por el backend (ReportesService).
  // Fuente de verdad es SIEMPRE el backend — nunca se calcula localmente.
  saldoRetenido:   number;
  movimientos:     Movimiento[];
}

interface MiWallet {
  idWallet:     number;
  idPersona:    number;
  nombreWallet: string;
  estado:       string;
}

type Msg = { ok: boolean; text: string };
type Tab = 'saldo' | 'recibir' | 'enviar' | 'pagar' | 'movimientos' | 'banco' | 'retirar-breb' | 'recargar-breb';
const VALID_TABS: Tab[] = ['saldo', 'recibir', 'enviar', 'pagar', 'movimientos', 'banco', 'retirar-breb', 'recargar-breb'];

// XPAY-392 — exportado para que useMyBrebKey.ts (Perfil) reutilice
// exactamente el mismo tipo, sin duplicarlo. No cambia forma ni semántica.
export interface BrebLlave {
  idBrebLlave:     number;
  tipoSujeto:      string;
  keyType:         string;
  keyValueMasked:  string;
  estado:          string;
  fechaRegistro?:  string;
  fechaValidacion?: string;
  // XPAY-375 — distingue una llave validada por Resolve real de Passport
  // (XPAY-371) de una validada sólo por el botón admin QA de simulación.
  // Ausente en respuestas de backends anteriores a XPAY-371 — por eso
  // opcional, tratado como false si falta.
  resolucionVerificadaPassport?: boolean;
}

interface BrebRetiro {
  idBrebRetiro:      number;
  tipoSujeto:        string;
  valor:             number;
  moneda:            string;
  estado:            string;
  referenciaInterna: string;
  keyValueMasked:    string;
  fechaSolicitud:    string;
  motivoRechazo?:    string;
  // XPAY-377 — presentes sólo para retiros del flujo real (XPAY-373);
  // ausentes/"ABSENT" (Fingerprint.AbsentMarker) para retiros simulados.
  paymentIdFingerprint?:    string;
  resolutionIdFingerprint?: string;
}

// XPAY-375 — flujo REAL (dinero real, cuenta operativa XPAY en Passport
// Sandbox), distinto y separado del flujo simulado (BrebLlave/BrebRetiro
// arriba). Formas exactas de MiLlaveResolveResponse/RetiroRealResponse
// (backend, XPAY-371/373) — camelCase por serialización JSON default de
// ASP.NET Core.
interface LlaveResolveResult {
  idBrebLlave:                  number;
  keyType:                      string;
  keyValueMasked:                string;
  estado:                       string;
  resolucionVerificadaPassport: boolean;
  titularNombreMasked:          string;
  titularIdentificacionTipo?:   string | null;
  titularIdentificacionMasked?: string | null;
  entidadFinanciera?:           string | null;
  tipoCuenta?:                  string | null;
  cuentaMasked?:                string | null;
  vigenteHasta?:                string | null;
}

interface RetiroReal {
  idBrebRetiro:            number;
  valor:                   number;
  moneda:                  string;
  estado:                  string;
  paymentIdFingerprint?:   string | null;
  resolutionIdFingerprint?: string | null;
  fechaSolicitud:          string;
  fechaEnvioPassport?:     string | null;
  motivoRechazo?:          string | null;
}

// XPAY-375 FASE 6 — clasificación de estados LOCALES del retiro real
// (los mismos que persiste BrebPaymentService/BrebPaymentStateMachine,
// XPAY-373) para decidir el mensaje mostrado — nunca se asume éxito sólo
// porque el POST respondió 2xx.
type RetiroRealEstadoClase = 'transitorio' | 'exitoso' | 'fallido' | 'desconocido';

function clasificarRetiroRealEstado(estado: string): RetiroRealEstadoClase {
  if (estado === 'LIQUIDADO') return 'exitoso';
  if (estado === 'RECHAZADO' || estado === 'ERROR') return 'fallido';
  if (estado === 'PENDIENTE_ENVIO_PASSPORT' || estado === 'ENVIADO_PASSPORT' || estado === 'CREADO') return 'transitorio';
  return 'desconocido';
}

function retiroRealMensaje(estado: string, motivoRechazo?: string | null): string {
  const clase = clasificarRetiroRealEstado(estado);
  if (clase === 'exitoso') return 'Retiro completado.';
  if (clase === 'fallido') {
    return motivoRechazo
      ? `El retiro fue rechazado y el dinero reservado volvió a estar disponible. Motivo: ${motivoRechazo}`
      : 'El retiro fue rechazado y el dinero reservado volvió a estar disponible.';
  }
  // transitorio/desconocido: nunca afirmar éxito ni fallo sin confirmación.
  return 'Tu retiro está siendo procesado.';
}

// XPAY-390 — valor opcional COP del QR de Recibir. Vacío → QR base sin
// amount (válido, no es un error). Si hay texto, debe ser un entero
// positivo (sin decimales, sin negativos, sin cero explícito, sin texto/
// NaN) — nunca se deja pasar un valor "raro" al payload del QR.
function parseRecValorAmount(raw: string): { amount: number | null; error: string | null } {
  const trimmed = raw.trim();
  if (trimmed === '') return { amount: null, error: null };
  const n = Number(trimmed);
  if (!Number.isFinite(n)) return { amount: null, error: 'Ingresa un valor numérico válido.' };
  if (n <= 0) return { amount: null, error: 'El valor debe ser mayor a cero.' };
  if (!Number.isInteger(n)) return { amount: null, error: 'Ingresa un valor en pesos, sin decimales.' };
  return { amount: n, error: null };
}

function kycLabel(estado: string): string {
  const labels: Record<string, string> = {
    NO_INICIADO: 'No iniciado',
    PENDIENTE:   'Pendiente',
    EN_REVISION: 'En revisión',
    APROBADO:    'Aprobado',
    RECHAZADO:   'Rechazado',
    EXPIRADO:    'Expirado',
    ERROR:       'Error',
  };
  return labels[estado] ?? estado;
}

function veriffSessionUrl(value: unknown): string | null {
  if (typeof value !== 'string') return null;
  try {
    const url = new URL(value);
    if (url.protocol !== 'https:' || url.username || url.password || url.port
      || !['magic.veriff.me', 'alchemy.veriff.com', 'saas.veriff.com'].includes(url.hostname)
      || !/^\/v\/[^/]+\/?$/.test(url.pathname)) return null;
    return url.href;
  } catch {
    return null;
  }
}

const KYC_BADGE_CLASS: Record<string, string> = {
  NO_INICIADO: 'kyc-badge kyc-badge-no-iniciado',
  PENDIENTE:   'kyc-badge kyc-badge-pendiente',
  EN_REVISION: 'kyc-badge kyc-badge-en-revision',
  APROBADO:    'kyc-badge kyc-badge-aprobado',
  RECHAZADO:   'kyc-badge kyc-badge-rechazado',
  EXPIRADO:    'kyc-badge kyc-badge-expirado',
  ERROR:       'kyc-badge kyc-badge-error',
};

function esTransferenciaWallet(m: Movimiento): boolean {
  return (m.tipoMovimiento === 'TRANSFERENCIA_SALIDA' || m.tipoMovimiento === 'TRANSFERENCIA_ENTRADA')
    && m.referenciaTipo === 'wallets' && m.referenciaId !== null && m.referenciaId > 0;
}

// El nombre procede exclusivamente del estado de cuenta autenticado, nunca
// del alias, una descripción guardada o una tabla local de usuarios.
function nombreContraparte(m: Movimiento): string | null {
  return esTransferenciaWallet(m) && typeof m.nombreContraparte === 'string'
    ? m.nombreContraparte.trim() || null
    : null;
}

// Cada carga/poll resuelve las notificaciones desde SU lote actual, sin
// conservar nombres de una respuesta ni de una sesión anterior.
function resolverContraparte(movimientos: readonly Movimiento[]) {
  return (referenciaId: number | null): string => {
    if (referenciaId === null || referenciaId <= 0) return 'Wallet desconocida';
    const movimiento = movimientos.find(m => m.referenciaId === referenciaId && nombreContraparte(m));
    return (movimiento && nombreContraparte(movimiento)) || `Wallet #${referenciaId}`;
  };
}

function descripcionVisible(m: Movimiento): string {
  if (esTransferenciaWallet(m)) {
    const nombre = nombreContraparte(m);
    if (m.tipoMovimiento === 'TRANSFERENCIA_SALIDA') {
      return nombre ? `Env. a ${nombre}` : `Enviado a Wallet #${m.referenciaId}`;
    }
    return nombre ? `Rec de ${nombre}` : `Recibido de Wallet #${m.referenciaId}`;
  }
  if (m.tipoMovimiento === 'PAGO_QR') {
    return 'Pago a Comercio Demo XPAY QA';
  }
  return m.descripcion ?? '—';
}

export function UserWalletPage() {
  const { user } = useAuth();
  const nuevoBreb = useBrebEnviosConfig(user ? String(user.idUsuario) : 'sin-sesion');
  const nuevoBrebPendiente = useEnvioBrebPendiente(user, '/api/breb/envios/usuarios');
  const brebPendienteCualquierCarril = useEnvioBrebPendiente(user, '/api/breb/envios/usuarios', true);
  const recuperarNuevoBreb = nuevoBrebPendiente || !nuevoBreb.conocido && brebPendienteCualquierCarril;
  const [legacyBreBForzado, setLegacyBreBForzado] = useState(false);
  const navigate  = useNavigate();
  // XPAY-431 (Block C v1) — pieza compartida con WalletHero.tsx (campana),
  // vía WalletNotificationsProvider montado en Layout.tsx. Fuera de ese
  // árbol (tests que montan esta página directamente) es un no-op seguro.
  const { reportMovimientos } = useWalletNotifications();
  // Tab en la URL (?tab=...) en vez de estado local puro — permite que
  // WalletHero/BottomNav (Layout.tsx) y la recarga de página abran un tab
  // específico. Sin valor o valor inválido → 'saldo' (mismo comportamiento
  // que el default anterior).
  const [searchParams, setSearchParams] = useSearchParams();
  const rawTab = searchParams.get('tab');
  const tab: Tab = VALID_TABS.includes(rawTab as Tab) ? (rawTab as Tab) : 'saldo';
  function setTab(t: Tab) {
    if (t === 'saldo') setSearchParams({});
    else setSearchParams({ tab: t });
  }

  // ── Mi wallet (Fase 71.2-E-C: resuelta vía GET /api/wallets/mi-wallet) ────
  const [miWallet,        setMiWallet]        = useState<MiWallet | null>(null);
  const [miWalletLoading, setMiWalletLoading]  = useState(true);

  // ── Account data ──────────────────────────────────────────────────────────
  const [cuenta,     setCuenta]     = useState<EstadoCuenta | null>(null);
  const [loading,    setLoading]    = useState(true);
  const [dataErr,    setDataErr]    = useState<string | null>(null);
  // Una lectura iniciada por una página/sesión anterior no vuelve a
  // reportar nombres al provider después de desmontarse o cambiar de actor.
  const cuentaScopeRef = useRef(0);
  useEffect(() => () => { cuentaScopeRef.current += 1; }, [user]);

  // ── Auto-refresh state ────────────────────────────────────────────────────
  const [refreshing,  setRefreshing]  = useState(false);
  const [lastUpdated, setLastUpdated] = useState<Date | null>(null);
  const [refreshErr,  setRefreshErr]  = useState<string | null>(null);
  const [newMovMsg,   setNewMovMsg]   = useState<string | null>(null);

  // Refs for polling: baseline movement ID, toast timer, in-progress guard
  const lastKnownMovIdRef   = useRef<number>(-1);
  const newMovToastTimerRef = useRef<number | null>(null);
  const opInProgressRef     = useRef(false); // true during financial transactions

  // ── Recibir dinero ────────────────────────────────────────────────────────
  const [recValor,    setRecValor]    = useState('');
  const [recValorErr, setRecValorErr] = useState<string | null>(null);
  const [recQrSrc,    setRecQrSrc]    = useState<string | null>(null);
  const [recQrAmount, setRecQrAmount] = useState<number | null>(null);
  const [recQrBusy,   setRecQrBusy]   = useState(false);
  // XPAY-390 — recuerda el idWallet para el que se generó el último QR, de
  // modo que si cambia la wallet activa (usuario distinto en la misma
  // instancia montada) el QR obsoleto se invalide y se regenere para la
  // wallet correcta — nunca mostrar un QR de otra wallet.
  const recQrWalletIdRef = useRef<number | null>(null);

  // ── Enviar dinero ─────────────────────────────────────────────────────────
  const [envDest,       setEnvDest]       = useState<number | null>(null);
  // Usuario que DECLARA el QR: solo se compara con el titular real, nunca
  // se muestra ni se envía.
  const [envDestUser,   setEnvDestUser]   = useState('');
  // Titular resuelto por el backend para envDest; sin él no hay valor ni PIN.
  const [envDestVerificado,  setEnvDestVerificado]  = useState<DestinatarioVerificado | null>(null);
  const [envDestVerificando, setEnvDestVerificando] = useState(false);
  const [envDestErr,         setEnvDestErr]         = useState<string | null>(null);
  const [envValor,      setEnvValor]      = useState('');
  const [envNeedValor,  setEnvNeedValor]  = useState(false);
  const [envPin,        setEnvPin]        = useState('');
  const [envBusy,       setEnvBusy]       = useState(false);
  const [envMsg,        setEnvMsg]        = useState<Msg | null>(null);
  const [envPasted,     setEnvPasted]     = useState('');
  const [envScanning,   setEnvScanning]   = useState(false);
  const [envScanErr,    setEnvScanErr]    = useState<string | null>(null);
  // Lector a pantalla completa: tras cerrarlo (o tras un error de cámara) no
  // se vuelve a abrir solo mientras el usuario siga en el tab; "Activar
  // cámara" lo reabre a mano. Se rearma al salir del tab.
  const [envAutoScanOff, setEnvAutoScanOff] = useState(false);
  const [envManual,     setEnvManual]     = useState(false);
  const [envManualDest, setEnvManualDest] = useState('');
  // XPAY-426 (Block B) — reemplaza el mensaje inline QA-WALLET-7A que
  // desaparecía solo (~1800ms) y navegaba automáticamente a Movimientos
  // (auditado en XPAY-421 como insuficiente en móvil). Ahora es un
  // modal persistente: solo se cierra con el botón "Cerrar" del usuario.
  // Guarda el monto y el destinatario YA VALIDADOS en el momento del éxito
  // (independiente de envMsg, que sigue reservado para errores).
  const [envSuccessModal, setEnvSuccessModal] = useState<{ valor: number; destino: string } | null>(null);
  // Fase 71.2-E-G: una Idempotency-Key por intento lógico de transferencia —
  // el journal durable conserva su GUID hasta confirmar el resultado.
  // Cambiar campos o cerrar el formulario nunca borra un envío incierto.
  const envEnCurso = useRef(false);
  const [envPendiente, setEnvPendiente] = useState(() => {
    try { return !!user && !!intencionPendiente(user, '/api/wallets/transferencia'); } catch { return true; }
  });
  const [envPendienteMsg, setEnvPendienteMsg] = useState<string | null>(null);
  const [recuperandoOperacion, setRecuperandoOperacion] = useState<'transferencia' | 'qr' | null>(null);

  // ── KYC state ─────────────────────────────────────────────────────────────
  const [kycEstado,     setKycEstado]     = useState<string>('NO_INICIADO');
  const [kycEstadoConocido, setKycEstadoConocido] = useState(false);
  const [kycBusy,       setKycBusy]       = useState(false);
  const [kycMsg,        setKycMsg]        = useState<Msg | null>(null);
  const [kycRefreshing, setKycRefreshing] = useState(false);
  const [fromVeriff,    setFromVeriff]    = useState(false);
  const [kycSessionUrl, setKycSessionUrl] = useState<string | null>(null);
  const [kycLoadError,  setKycLoadError]  = useState<string | null>(null);
  const kycEstadoRef = useRef<string>('NO_INICIADO');

  // ── Bre-B / Retirar a mi banco ───────────────────────────────────────────
  // XPAY-392A — brebKeyType/brebKeyValue/brebRegBusy/brebRegMsg y
  // handleRegistrarLlave (POST /api/breb/mi-llave) fueron eliminados de
  // aquí: el registro/actualización de la llave vive ahora exclusivamente
  // en Perfil → Mi llave Bre-B (useMyBrebKey.ts/BrebMyKeySection.tsx,
  // mismo endpoint). Ya no tenían ningún formulario que los invocara desde
  // XPAY-392. brebLlave/brebLlaveLoad se conservan — siguen siendo la
  // fuente de estado de la llave para este tab y para "retirar-breb".
  const [brebLlave,      setBrebLlave]      = useState<BrebLlave | null>(null);
  const [brebLlaveLoad,  setBrebLlaveLoad]  = useState(false);
  const [brebLlaveConocida, setBrebLlaveConocida] = useState(false);
  const [brebLlaveError, setBrebLlaveError] = useState<string | null>(null);
  const [brebRetiros,    setBrebRetiros]    = useState<BrebRetiro[]>([]);
  const [brebRetValor,   setBrebRetValor]   = useState('');
  const [brebRetBusy,    setBrebRetBusy]    = useState(false);
  const [brebRetMsg,     setBrebRetMsg]     = useState<Msg | null>(null);

  // ── XPAY-375 — Retirar a mi llave Bre-B (REAL, dinero real) ────────────
  // Separado deliberadamente del estado del flujo simulado de arriba — un
  // usuario nunca debe poder confundir ambos flujos.
  const [realKeyValueInput, setRealKeyValueInput] = useState('');
  const [realResolveBusy,   setRealResolveBusy]   = useState(false);
  const [realResolveMsg,    setRealResolveMsg]    = useState<Msg | null>(null);
  const [realResolveResult, setRealResolveResult] = useState<LlaveResolveResult | null>(null);
  const [realMonto,         setRealMonto]         = useState('');
  const [realMontoErr,      setRealMontoErr]      = useState<string | null>(null);
  const [realStep,          setRealStep]          = useState<'monto' | 'confirmar'>('monto');
  const [realConfirmBusy,   setRealConfirmBusy]   = useState(false);
  const [realPin,           setRealPin]           = useState('');
  const [realConfirmMsg,    setRealConfirmMsg]    = useState<Msg | null>(null);
  const [realRetiroResult,  setRealRetiroResult]  = useState<RetiroReal | null>(null);
  // XPAY-377 FASE 4 — true SÓLO tras un timeout del cliente (HttpUncertainError):
  // el servidor pudo haber recibido/procesado la operación aunque el
  // navegador no haya recibido respuesta. Nunca se presenta como éxito ni
  // como fallo — es su propio estado, con su propia UI (FASE 4/5).
  const [realUncertain,     setRealUncertain]     = useState(() => {
    try { return !!user && !!intencionPendiente(user, '/api/breb/retiros/real'); } catch { return true; }
  });
  const realEnCurso = useRef(false);
  const [realPuedeReintentar, setRealPuedeReintentar] = useState(false);
  const [realReintento, setRealReintento] = useState(false);
  const [realNecesitaReverificar, setRealNecesitaReverificar] = useState(false);
  const [realReverificar, setRealReverificar] = useState(false);
  const [realCheckBusy,     setRealCheckBusy]     = useState(false);
  const [realCheckMsg,      setRealCheckMsg]      = useState<Msg | null>(null);

  // ── Pagar comercio QR ─────────────────────────────────────────────────────
  const [pagQrCode,       setPagQrCode]       = useState('');
  const [pagValor,        setPagValor]        = useState('');
  const [pagNeedValor,    setPagNeedValor]    = useState(false);
  const [pagPin,          setPagPin]          = useState('');
  const [pagBusy,         setPagBusy]         = useState(false);
  const [pagMsg,          setPagMsg]          = useState<Msg | null>(null);
  const [pagPasted,       setPagPasted]       = useState('');
  const [pagScanning,     setPagScanning]     = useState(false);
  const [pagScanErr,      setPagScanErr]      = useState<string | null>(null);
  const [pagAutoScanOff,  setPagAutoScanOff]  = useState(false);
  const [pagMetodoPago,   setPagMetodoPago]   = useState<'wallet' | 'cupo' | null>(null);
  // Guard síncrono; la identidad del pago QR vive en el journal durable.
  const pagEnCurso = useRef(false);
  const [pagPendiente, setPagPendiente] = useState(() => {
    try { return !!user && !!intencionPendiente(user, '/api/qr/pagar'); } catch { return true; }
  });
  const [pagPendienteMsg, setPagPendienteMsg] = useState<string | null>(null);

  // XPAY-451 §3-6 (fix P4 de XPAY-450) — preview read-only del receptor
  // (Comercio + Tienda), resuelto por backend ANTES de habilitar cualquier
  // método de pago. Nunca se confía en el payload del QR escaneado.
  const [pagPreview,        setPagPreview]        = useState<QrPreview | null>(null);
  const [pagPreviewLoading, setPagPreviewLoading] = useState(false);
  const [pagPreviewErr,     setPagPreviewErr]     = useState<string | null>(null);
  // XPAY-451 §7-9 (fix P1 de XPAY-450) — estado de éxito dedicado: mientras
  // esté poblado, el formulario de pago (PIN/botón) deja de ser el estado
  // visible. idVentaQr/valor vienen SIEMPRE de response.data del propio
  // POST — nunca inventados ni derivados de estado local.
  const [pagSuccess, setPagSuccess] = useState<{ idVentaQr: number; valor: number } | null>(null);

  // XPAY-451 §3-6 — resuelve el receptor apenas se lee un QR nuevo, ANTES
  // de que el usuario pueda elegir método de pago. Se reinicia por
  // completo cada vez que cambia pagQrCode (QR nuevo, "✕ Cambiar" o
  // "Hacer otro pago" — todos pasan por resetPagar, que limpia pagQrCode).
  useEffect(() => {
    let cancelado = false;
    setPagPreview(null);
    setPagPreviewErr(null);
    if (!pagQrCode) { setPagPreviewLoading(false); return; }
    setPagPreviewLoading(true);
    void (async () => {
      try {
        const r = await get<{ success: boolean; data: QrPreview }>(
          `/api/qr/resolver?codigoQr=${encodeURIComponent(pagQrCode)}`);
        if (cancelado) return;
        setPagPreview(r.data);
      } catch (err) {
        if (!cancelado) setPagPreviewErr((err as Error).message || 'No fue posible validar este QR.');
      } finally {
        if (!cancelado) setPagPreviewLoading(false);
      }
    })();
    return () => { cancelado = true; };
  }, [pagQrCode]);

  // Verificación del destinatario de Enviar: cada vez que cambia el destino
  // (QR, QR pegado o ingreso manual) se resuelve el titular en el backend
  // ANTES de mostrar valor y PIN. Si el QR declara un usuario distinto del
  // titular real, se rechaza. La transferencia envía este usuario como
  // usuarioDestinoEsperado y el backend lo vuelve a comprobar.
  useEffect(() => {
    let cancelado = false;
    setEnvDestVerificado(null);
    setEnvDestErr(null);
    if (!envDest) { setEnvDestVerificando(false); return; }
    setEnvDestVerificando(true);
    void (async () => {
      try {
        const r = await get<{ success: boolean; data: DestinatarioVerificado }>(
          `/api/wallets/destinatario/${envDest}`);
        if (cancelado) return;
        if (envDestUser && envDestUser !== r.data.usuario) {
          setEnvDestErr('El QR no coincide con el titular de la wallet. No envíes dinero con este QR.');
          return;
        }
        setEnvDestVerificado(r.data);
      } catch (err) {
        if (!cancelado) setEnvDestErr((err as Error).message || 'No fue posible verificar el destinatario.');
      } finally {
        if (!cancelado) setEnvDestVerificando(false);
      }
    })();
    return () => { cancelado = true; };
  }, [envDest, envDestUser]);

  // ── KYC load / manual refresh ─────────────────────────────────────────────
  const loadKyc = useCallback(async (silent = false) => {
    if (!silent) setKycRefreshing(true);
    try {
      const r = await get<{ success: boolean; data: { estadoKyc: string; sessionUrl?: string } }>(
        '/api/kyc/mi-estado',
      );
      if (!r.success || !Object.prototype.hasOwnProperty.call(KYC_BADGE_CLASS, r.data?.estadoKyc)) {
        throw new Error('Estado de verificación no disponible.');
      }
      const estadoCambio = kycEstadoRef.current !== r.data.estadoKyc;
      setKycEstado(r.data.estadoKyc);
      kycEstadoRef.current = r.data.estadoKyc;
      setKycEstadoConocido(true);
      setKycSessionUrl(r.data.estadoKyc === 'PENDIENTE' ? veriffSessionUrl(r.data.sessionUrl) : null);
      setKycLoadError(null);
      if (r.data.estadoKyc === 'APROBADO') setKycMsg(null);
      if (estadoCambio) window.dispatchEvent(new Event('xpay:kyc-estado-actualizado'));
    } catch {
      // Conservar la sesión conocida; un fallo de consulta no inicia otra.
      setKycLoadError('No pudimos actualizar tu verificación. Toca Actualizar estado para volver a consultar.');
    } finally {
      if (!silent) setKycRefreshing(false);
    }
  }, []);

  // ── Bre-B load ────────────────────────────────────────────────────────────
  const loadBreb = useCallback(async () => {
    setBrebLlaveLoad(true);
    setBrebLlaveError(null);
    try {
      const [llaveResp, retirosResp] = await Promise.all([
        get<{ success: boolean; data: BrebLlave | null }>('/api/breb/mi-llave'),
        get<{ success: boolean; data: BrebRetiro[] }>('/api/breb/mis-retiros'),
      ]);
      if (!llaveResp.success || llaveResp.data === undefined || !retirosResp.success || !Array.isArray(retirosResp.data)) {
        throw new Error('Consulta de llave Bre-B no disponible.');
      }
      setBrebLlave(llaveResp.data);
      setBrebRetiros(retirosResp.data);
      setBrebLlaveConocida(true);
      return true;
    } catch {
      // Un fallo de lectura no significa que el usuario no tenga llave.
      setBrebLlaveError('No pudimos consultar tu llave Bre-B. Intenta de nuevo.');
      return false;
    } finally {
      setBrebLlaveLoad(false);
    }
  }, []);

  // ── Mi wallet load (Fase 71.2-E-C) ─────────────────────────────────────────
  const loadMiWallet = useCallback(async () => {
    if (!user) return;
    setMiWalletLoading(true);
    try {
      const r = await get<{ success: boolean; data: MiWallet }>('/api/wallets/mi-wallet');
      setMiWallet(r.data);
    } catch {
      setMiWallet(null);
    } finally {
      setMiWalletLoading(false);
    }
  }, [user]);

  // ── Initial load ──────────────────────────────────────────────────────────
  const loadCuenta = useCallback(async () => {
    if (!user) return;
    const scope = cuentaScopeRef.current;
    setLoading(true); setDataErr(null);
    try {
      const r = await get<{ success: boolean; data: EstadoCuenta }>('/api/reportes/mi-estado-cuenta');
      if (scope !== cuentaScopeRef.current) return;
      setCuenta(r.data);
      setLastUpdated(new Date());
      // Establish baseline for new-movement detection
      lastKnownMovIdRef.current = r.data.movimientos[0]?.idMovimiento ?? -1;
      // XPAY-431 (Block C v1) — reporta al contexto de notificaciones en
      // cada carga, no solo en el poll: así el badge/panel reflejan el
      // estado correcto también en la carga inicial (montaje/remount), sin
      // esperar al primer tick de 7s.
      reportMovimientos(r.data.idWallet, r.data.movimientos, resolverContraparte(r.data.movimientos));
    } catch (e) {
      if (scope === cuentaScopeRef.current) setDataErr((e as Error).message);
    } finally {
      if (scope === cuentaScopeRef.current) setLoading(false);
    }
  }, [user, reportMovimientos]);

  // ── Silent background refresh (polling) ───────────────────────────────────
  const pollRefresh = useCallback(async () => {
    if (!user) return;
    if (opInProgressRef.current) return; // skip during financial transactions
    const scope = cuentaScopeRef.current;
    setRefreshing(true);
    try {
      const r = await get<{ success: boolean; data: EstadoCuenta }>('/api/reportes/mi-estado-cuenta');
      if (scope !== cuentaScopeRef.current) return;
      const fresh = r.data;
      const latestId = fresh.movimientos[0]?.idMovimiento ?? -1;

      // Detect new movement since last known baseline
      if (lastKnownMovIdRef.current !== -1 && latestId > lastKnownMovIdRef.current) {
        const newest = fresh.movimientos[0];
        // XPAY-431 (Block C v1) — TRANSFERENCIA_ENTRADA ya NO usa este toast
        // efímero de 6s: queda cubierta por la notificación persistente
        // (WalletNotificationsContext, reportada más abajo), que no
        // desaparece sola y sobrevive refresh. El toast sigue exactamente
        // igual que antes para cualquier otro movimiento (débitos, y otros
        // créditos como recargas/anticipos) — no se toca esa rama.
        const esTransferenciaEntradaNueva = newest?.naturaleza === 'C'
          && newest.tipoMovimiento === 'TRANSFERENCIA_ENTRADA'
          && newest.referenciaTipo === 'wallets'
          && !!newest.referenciaId;
        if (!esTransferenciaEntradaNueva) {
          const msg = newest?.naturaleza === 'C'
            ? 'Recibiste dinero. Saldo actualizado.'
            : 'Movimiento realizado. Saldo actualizado.';
          setNewMovMsg(msg);
          if (newMovToastTimerRef.current) clearTimeout(newMovToastTimerRef.current);
          newMovToastTimerRef.current = window.setTimeout(() => setNewMovMsg(null), 6000);
        }
      }

      // XPAY-431 (Block C v1) — recorre TODOS los movimientos posteriores al
      // cursor de "visto" (no solo movimientos[0]) para no perder
      // recepciones múltiples entre dos polls. Se llama en cada tick,
      // independientemente de si hubo "movimiento nuevo" según el baseline
      // anterior — es idempotente (ver WalletNotificationsContext).
      reportMovimientos(fresh.idWallet, fresh.movimientos, resolverContraparte(fresh.movimientos));

      lastKnownMovIdRef.current = latestId;
      setCuenta(fresh);
      setLastUpdated(new Date());
      setRefreshErr(null);
    } catch {
      if (scope === cuentaScopeRef.current) setRefreshErr('No se pudo actualizar automáticamente. Usa "Actualizar ahora".');
    } finally {
      if (scope === cuentaScopeRef.current) setRefreshing(false);
    }
  }, [user, reportMovimientos]);

  useEffect(() => {
    void loadMiWallet(); void loadCuenta(); void loadKyc();
  }, [loadMiWallet, loadCuenta, loadKyc]);

  useEffect(() => {
    if (kycEstadoConocido && kycEstado === 'APROBADO') void loadBreb();
  }, [kycEstadoConocido, kycEstado, loadBreb]);

  // Part G: detect ?kyc=return — user returned from Veriff, refresh KYC state immediately
  useEffect(() => {
    const params = new URLSearchParams(window.location.search);
    if (params.get('kyc') === 'return') {
      setFromVeriff(true);
      window.history.replaceState({}, '', window.location.pathname);
      void loadKyc();
    }
  }, [loadKyc]);

  // ── Wallet polling every 7 seconds ────────────────────────────────────────
  useEffect(() => {
    const id = window.setInterval(() => { void pollRefresh(); }, POLL_INTERVAL_MS);
    return () => clearInterval(id);
  }, [pollRefresh]);

  // ── KYC polling while PENDIENTE — stops when a final state is reached ─────
  // Polls every 12 seconds. Stops automatically for APROBADO/RECHAZADO/EXPIRADO/ERROR.
  // Production: replace with webhook push or server-sent events.
  const KYC_FINAL_STATES = new Set(['APROBADO', 'RECHAZADO', 'EXPIRADO', 'ERROR']);
  useEffect(() => {
    if (kycEstado !== 'PENDIENTE') return;
    const id = window.setInterval(() => {
      if (KYC_FINAL_STATES.has(kycEstadoRef.current)) {
        clearInterval(id);
        return;
      }
      void loadKyc(true);
    }, 12000);
    return () => clearInterval(id);
  }, [kycEstado, loadKyc]); // eslint-disable-line react-hooks/exhaustive-deps

  // ── Cleanup on unmount ────────────────────────────────────────────────────
  // XPAY-422 D — la liberación de cámara/scanner ya no vive aquí: cada
  // `useQrScanner` (ver más abajo) gestiona su propio unmount vía el
  // cleanup de su efecto interno, encolado en su propia cadena serializada.
  // XPAY-426 — el modal de éxito de envío ya no usa timer (ver
  // envSuccessModal): no hay nada que limpiar aquí para ese caso. Este
  // efecto conserva únicamente los timers que sí son locales a esta página.
  useEffect(() => {
    return () => {
      if (newMovToastTimerRef.current) clearTimeout(newMovToastTimerRef.current);
    };
  }, []);

  // ── QR parse helpers ──────────────────────────────────────────────────────
  function parseTransferQr(raw: string): void {
    try {
      const p = JSON.parse(raw) as XpayTransferQR;
      const ambiente = ambienteXpay();
      if (p.type !== 'XPAY_TRANSFER')       { setEnvScanErr('El QR no es de tipo XPAY_TRANSFER.'); return; }
      if (p.env  !== ambiente)              { setEnvScanErr(`El QR no corresponde al ambiente ${ambiente}.`); return; }
      if (!p.receiverWalletId)              { setEnvScanErr('QR sin wallet destino.'); return; }
      if (p.receiverWalletId === miWallet?.idWallet)
                                             { setEnvScanErr('No puedes transferirte a tu propia wallet.'); return; }
      setEnvDest(p.receiverWalletId);
      setEnvDestUser(p.receiverUser ?? '');
      if (p.amount && p.amount > 0) { setEnvValor(String(p.amount)); setEnvNeedValor(false); }
      else                          { setEnvValor('');                setEnvNeedValor(true); }
      setEnvScanErr(null); setEnvMsg(null); setEnvManual(false);
    } catch { setEnvScanErr('El contenido del QR no es JSON válido XPAY_TRANSFER.'); }
  }

  function parseMerchantQr(raw: string): void {
    try {
      const p = JSON.parse(raw) as XpayMerchantQR;
      if (p.type === 'XPAY_MERCHANT_PAYMENT') {
        // El código en texto plano (más abajo) lo resuelve el backend de cada
        // ambiente; el JSON trae su ambiente y se exige que sea este.
        const ambiente = ambienteXpay();
        if (p.env !== ambiente) { setPagScanErr(`El QR no corresponde al ambiente ${ambiente}.`); return; }
        setPagQrCode(p.qrCode);
        if (p.amount && p.amount > 0) { setPagValor(String(p.amount)); setPagNeedValor(false); }
        else                          { setPagValor('');                setPagNeedValor(true); }
        setPagScanErr(null); setPagMsg(null); return;
      }
    } catch { /* not JSON — try plain text */ }
    const code = raw.trim();
    if (code) { setPagQrCode(code); setPagValor(''); setPagNeedValor(true); setPagScanErr(null); setPagMsg(null); }
    else       { setPagScanErr('No se pudo leer el contenido del QR.'); }
  }

  // Stable refs so scanner effects always call the latest parse functions
  const parseTransferQrRef = useRef(parseTransferQr);
  parseTransferQrRef.current = parseTransferQr;
  const parseMerchantQrRef = useRef(parseMerchantQr);
  parseMerchantQrRef.current = parseMerchantQr;

  // ── Scanner físico único compartido (XPAY-422B) ───────────────────────────
  // XPAY-422 Parte D introdujo `useQrScanner` con DOS llamadas separadas
  // (una por modo), cada una con su propio scannerRef/cadena de promesas
  // interna. La auditoría XPAY-422A encontró que eso NO impedía que el
  // stop() de Enviar y el start() de Comprar corrieran solapados sobre la
  // MISMA cámara física del dispositivo al cambiar de tab (dos colas
  // independientes, sin coordinación entre sí) — la misma clase de
  // condición de carrera que XPAY-421 diagnosticó, ahora entre dos hooks en
  // vez de dentro de uno solo.
  //
  // La corrección NO es una cadena global de módulo: es reconocer que en
  // esta página solo puede existir UNA sesión física de cámara a la vez, y
  // modelar eso literalmente con UNA SOLA invocación de `useQrScanner`, cuyo
  // "objetivo" (elementId + callbacks) se deriva de qué modo está deseado
  // en cada render. Al ser una única llamada, hay un único scannerRef y una
  // única cadena de promesas para TODA la página — cualquier transición,
  // incluidas las que cruzan de Enviar a Comprar o viceversa, pasa por la
  // misma serialización ya auditada (XPAY-421/422/422A) sin cambiarla ni
  // duplicarla: "cambiar de modo" es, para el hook, exactamente el mismo
  // caso ya probado de "toggle activo→inactivo→activo" (ver SCANNER TEST 3),
  // solo que el segundo "activo" apunta a otro elementId/callback.
  const scannerMode: 'enviar' | 'pagar' | null =
    envScanning && tab === 'enviar' ? 'enviar' :
    pagScanning && tab === 'pagar'  ? 'pagar'  :
    null;

  useQrScanner({
    active: scannerMode !== null,
    // Sin sesión deseada el valor es irrelevante (no se llama start()) —
    // se deja vacío en vez de un elementId "stale" de un modo ya abandonado.
    elementId: scannerMode === 'enviar' ? 'env-qr-reader' : scannerMode === 'pagar' ? 'pag-qr-reader' : '',
    // Cada callback vuelve a comprobar `scannerMode` al momento de
    // ejecutarse (no solo al momento de registrarse): un decode/error tardío
    // de una sesión ya inválida nunca llega aquí (isStillWanted() de
    // useQrScanner lo filtra antes), pero esta doble comprobación documenta
    // explícitamente la regla del punto 5 de XPAY-422B — un callback de la
    // sesión anterior jamás debe tocar el estado de la sesión nueva.
    onDecode: (text) => {
      if (scannerMode === 'enviar') { setEnvScanning(false); parseTransferQrRef.current(text); }
      else if (scannerMode === 'pagar') { setPagScanning(false); parseMerchantQrRef.current(text); }
    },
    onError: (message) => {
      if (scannerMode === 'enviar') { setEnvAutoScanOff(true); setEnvScanning(false); setEnvScanErr(message); }
      else if (scannerMode === 'pagar') { setPagAutoScanOff(true); setPagScanning(false); setPagScanErr(message); }
    },
  });

  // Cierre del lector a pantalla completa: detiene la cámara (vía
  // useQrScanner) y suspende el auto-inicio. No toca destino, monto ni PIN.
  const cerrarEscaneoEnviar = useCallback(() => {
    setEnvAutoScanOff(true);
    setEnvScanning(false);
  }, []);
  const cerrarEscaneoPagar = useCallback(() => {
    setPagAutoScanOff(true);
    setPagScanning(false);
  }, []);

  // ── Auto-inicio de escaneo al entrar a 'enviar'/'pagar', y liberación al
  //    salir (XPAY-390 R4/R5) ─────────────────────────────────────────────
  // Auto-inicio: sólo si aún no hay destino/QR resuelto y no se está
  // escaneando ya (guard evita reintentos en loop). Reutiliza exactamente
  // el mismo estado/efecto de escaneo que el botón manual usaba antes —
  // ningún handler financiero se modifica.
  useEffect(() => {
    if (tab === 'enviar' && !envDest && !envManual && !envScanning && !envAutoScanOff && !envPendiente && !envSuccessModal) {
      setEnvScanning(true);
    }
  }, [tab, envDest, envManual, envScanning, envAutoScanOff, envPendiente, envSuccessModal]);

  useEffect(() => {
    if (tab === 'pagar' && !pagQrCode && !pagScanning && !pagAutoScanOff && !pagPendiente && !pagSuccess) {
      setPagScanning(true);
    }
  }, [tab, pagQrCode, pagScanning, pagAutoScanOff, pagPendiente, pagSuccess]);

  // Liberación explícita del flag al abandonar el tab — el guard `tab !==`
  // dentro de cada efecto de scanner ya detiene la cámara real; esto sólo
  // mantiene el estado de React consistente con la realidad (no queda
  // "envScanning=true" fantasma mientras no hay cámara activa).
  useEffect(() => {
    if (tab !== 'enviar' && envScanning) setEnvScanning(false);
    if (tab !== 'enviar' && envAutoScanOff) setEnvAutoScanOff(false);
  }, [tab, envScanning, envAutoScanOff]);

  useEffect(() => {
    if (tab !== 'pagar' && pagScanning) setPagScanning(false);
    if (tab !== 'pagar' && pagAutoScanOff) setPagAutoScanOff(false);
  }, [tab, pagScanning, pagAutoScanOff]);

  // ── Auto-generación del QR base de Recibir al entrar al tab (XPAY-390 R2/
  //    R3) — SIN backend, SIN Passport: mismo `generarQr(null)` ya usado por
  //    el botón manual. Guard `!recQrSrc` evita loops/regeneraciones
  //    innecesarias — una vez generado, no se vuelve a generar solo por
  //    reentrar al tab (se conserva el QR ya mostrado).
  useEffect(() => {
    if (tab === 'recibir' && user && miWallet && !recQrSrc && !recQrBusy) {
      void generarQr(null);
    }
  }, [tab, user, miWallet, recQrSrc, recQrBusy]); // eslint-disable-line react-hooks/exhaustive-deps

  // Si la wallet activa cambia (usuario distinto en la misma instancia
  // montada), el QR ya mostrado queda obsoleto — se invalida para que el
  // efecto de arriba lo regenere para la wallet correcta.
  useEffect(() => {
    if (!miWallet) return;
    if (recQrWalletIdRef.current !== null && recQrWalletIdRef.current !== miWallet.idWallet) {
      setRecQrSrc(null);
      setRecQrAmount(null);
    }
    recQrWalletIdRef.current = miWallet.idWallet;
  }, [miWallet]);

  // ── QR generation (Recibir) ───────────────────────────────────────────────
  // XPAY-390 — separado en dos funciones: `generarQr` es la operación pura
  // (mismo payload XPAY_TRANSFER, mismos campos type/env/version/
  // receiverUser/receiverWalletId/currency que ya existían — NUNCA se
  // cambia su forma, para mantener compatibilidad total con
  // parseTransferQr() de Enviar) y se usa tanto por el auto-generado al
  // entrar al tab (amount=null, sin backend/Passport) como por el botón
  // manual "Generar QR" (amount validado desde recValor).
  async function generarQr(amount: number | null) {
    if (!user || !miWallet) return;
    setRecQrBusy(true);
    try {
      const payload: XpayTransferQR = {
        type:             'XPAY_TRANSFER',
        env:              ambienteXpay(),
        version:          1,
        receiverUser:     user.usuario,
        receiverWalletId: miWallet.idWallet,
        amount,
        currency:         'COP',
      };
      const dataUrl = await QRCode.toDataURL(JSON.stringify(payload), { width: 280, margin: 2, color: { dark: '#1a202c' } });
      setRecQrSrc(dataUrl);
      setRecQrAmount(amount);
    } finally { setRecQrBusy(false); }
  }

  async function handleGenerarQr() {
    const { amount, error } = parseRecValorAmount(recValor);
    if (error) { setRecValorErr(error); return; }
    setRecValorErr(null);
    await generarQr(amount);
  }

  function handleDescargarQr() {
    if (!recQrSrc || !user) return;
    const a = document.createElement('a');
    a.href = recQrSrc;
    a.download = `xpay-recibir-${user.usuario}.png`;
    a.click();
  }

  // ── Transfer handler ──────────────────────────────────────────────────────
  async function handleEnviar(e: FormEvent) {
    e.preventDefault();
    if (!miWallet || !user || envEnCurso.current) return;
    const destId = envManual ? Number(envManualDest) : envDest;
    if (!destId || destId < 1) { setEnvMsg({ ok: false, text: 'Wallet destino inválido.' }); return; }
    if (destId === miWallet.idWallet) { setEnvMsg({ ok: false, text: 'No puedes transferirte a tu propia wallet.' }); return; }
    if (!esPinValido(envPin)) { setEnvMsg({ ok: false, text: MENSAJE_FORMATO_PIN }); return; }
    if (!envDestVerificado || envDestVerificado.idWallet !== destId) {
      setEnvMsg({ ok: false, text: 'Verifica el destinatario antes de enviar.' }); return;
    }
    const verificado = envDestVerificado;
    // En la descripción guardada solo va el usuario verificado, no el nombre.
    const descripcion = `Enviado a ${verificado.usuario} — Wallet #${destId}`;
    // Fase 71.2-E-G: misma clave si es un reintento del mismo intento
    // (descriptor canónico sin cambios); datos distintos se bloquean si hay uno pendiente.
    let intento: IntentoFinanciero | null = null;
    envEnCurso.current = true;
    setEnvBusy(true); setEnvMsg(null); opInProgressRef.current = true;
    try {
      intento = await prepararIntencion(user, '/api/wallets/transferencia', { idWalletDestino: destId,
        valor: Number(envValor), descripcion, usuarioDestinoEsperado: verificado.usuario });
      setEnvPendiente(true);
      actorFinanciero(user);
      // Fase 71.2-E-C: idWalletOrigen/creadoPor ya no se envían — el backend
      // los resuelve desde el JWT (ver TransferenciaWalletRequest).
      const r = await post<{ success: boolean; message?: string }>('/api/wallets/transferencia', {
        idWalletDestino:        destId,
        valor:                  Number(envValor),
        descripcion,
        usuarioDestinoEsperado: verificado.usuario,
        pin:                    envPin,
      }, cabecerasFinancieras(user, intento.intencion));
      actorFinanciero(user);
      if (r.success) {
        finalizarIntencion(user, intento.intencion);
        setEnvPendiente(false); setEnvPendienteMsg(null);
        await loadCuenta();
        // XPAY-426 (Block B) — destinatario/monto capturados de variables
        // locales ya validadas antes del POST, no del `data` de la respuesta.
        // El destinatario es siempre el verificado por el backend (GET
        // /api/wallets/destinatario y de nuevo dentro de la transferencia),
        // nunca el nombre que trae el QR.
        const destinoLabel = verificado.nombreVisible
          ? `${verificado.usuario} (${verificado.nombreVisible})`
          : verificado.usuario;
        const montoTransferido = Number(envValor);
        // Limpiar el formulario para que no quede listo para repetir el
        // envío (igual que antes) — la confirmación ahora vive en el modal,
        // ya no en un mensaje inline de esta misma vista.
        setEnvDest(null); setEnvDestUser(''); setEnvValor(''); setEnvNeedValor(false);
        setEnvPasted(''); setEnvManual(false); setEnvManualDest(''); setEnvScanErr(null);
        setEnvMsg(null);
        setEnvSuccessModal({ valor: montoTransferido, destino: destinoLabel });
      } else {
        setEnvMsg({ ok: false, text: r.message ?? 'Error al transferir.' });
      }
    } catch (e) {
      try { actorFinanciero(user); } catch (sesion) { setEnvMsg({ ok: false, text: (sesion as Error).message }); return; }
      try { setEnvPendiente(!!intencionPendiente(user, '/api/wallets/transferencia')); } catch { setEnvPendiente(true); }
      // Cualquier 409 de la transferencia (destinatario que cambió o ya no
      // coincide, o conflicto de idempotencia): se conserva el journal y se descarta
      // el destino para que se vuelva a escanear o ingresar y se verifique
      // de nuevo. Se decide por el estado HTTP, no por el texto del mensaje.
      if ((e as { status?: number }).status === 409) {
        setEnvDest(null); setEnvDestUser(''); setEnvValor(''); setEnvNeedValor(false);
        setEnvPasted(''); setEnvManual(false); setEnvManualDest('');
        setEnvScanErr((e as Error).message);
      } else {
        if (intento && !intento.recuperado && e instanceof ApiError && [400, 403, 404, 422, 428].includes(e.status)) {
          finalizarIntencion(user, intento.intencion);
          setEnvPendiente(false);
        }
        setEnvMsg({ ok: false, text: (e as Error).message });
      }
    }
    finally { envEnCurso.current = false; setEnvBusy(false); setEnvPin(''); opInProgressRef.current = false; }
  }

  // XPAY-426 (Block B) — único punto de cierre del modal de éxito: no hay
  // temporizador ni cierre automático en ninguna otra ruta. `loadCuenta()`
  // ya corrió en el momento del éxito (arriba); volver a "saldo" solo
  // muestra los datos que ya están frescos en el estado `cuenta`.
  function handleCerrarEnvioExitoso() {
    setEnvSuccessModal(null);
    setTab('saldo');
  }

  // ── QR Payment handler ────────────────────────────────────────────────────
  async function handlePagarQr(e: FormEvent) {
    e.preventDefault();
    if (!miWallet || !pagQrCode || !user || pagEnCurso.current) return;
    if (!esPinValido(pagPin)) { setPagMsg({ ok: false, text: MENSAJE_FORMATO_PIN }); return; }
    // Fase 71.2-E-G: misma clave si es un reintento del mismo intento
    // (QR/importe canónicos iguales); otro pago queda bloqueado mientras hay incertidumbre.
    let intento: IntentoFinanciero | null = null;
    pagEnCurso.current = true;
    setPagBusy(true); setPagMsg(null); opInProgressRef.current = true;
    try {
      intento = await prepararIntencion(user, '/api/qr/pagar', { codigoQr: pagQrCode,
        valor: Number(pagValor), descripcion: 'Pago con QR' });
      setPagPendiente(true);
      actorFinanciero(user);
      // Fase 71.2-E-D: idWalletUsuario/creadoPor ya no se envían — el backend
      // los resuelve desde el JWT (ver PagoQrRequest).
      // XPAY-451 §8 — se tipa y consume response.data (antes se ignoraba
      // por completo): idVentaQr/valor para el comprobante SIEMPRE vienen
      // de aquí, nunca inventados ni derivados de estado local.
      const r = await post<{ success: boolean; message?: string; data?: { idVentaQr: number; valor: number } }>(
        '/api/qr/pagar', {
          codigoQr:    pagQrCode,
          valor:       Number(pagValor),
          descripcion: 'Pago con QR',
          pin:         pagPin,
        }, cabecerasFinancieras(user, intento.intencion));
      actorFinanciero(user);
      if (r.success && r.data) {
        // XPAY-451 §7/9 — solo un resultado confirmado cierra la intención
        // (un pago genuinamente nuevo después de este éxito debe generar su
        // propia clave); lo que cambia es que el formulario deja de ser el
        // estado visible: pagSuccess reemplaza al formulario por un estado
        // de éxito dedicado, y solo "Hacer otro pago" (resetPagar) puede
        // volver a habilitarlo — ver JSX de "Comprar con QR".
        finalizarIntencion(user, intento.intencion);
        setPagPendiente(false); setPagPendienteMsg(null);
        setPagSuccess({ idVentaQr: r.data.idVentaQr, valor: r.data.valor });
        await loadCuenta();
      } else {
        setPagMsg({ ok: false, text: r.message ?? 'Error al pagar QR.' });
      }
    } catch (e) {
      try { actorFinanciero(user); } catch (sesion) { setPagMsg({ ok: false, text: (sesion as Error).message }); return; }
      try { setPagPendiente(!!intencionPendiente(user, '/api/qr/pagar')); } catch { setPagPendiente(true); }
      if (intento && !intento.recuperado && e instanceof ApiError && [400, 403, 404, 422, 428].includes(e.status)) {
        finalizarIntencion(user, intento.intencion);
        setPagPendiente(false);
      }
      setPagMsg({ ok: false, text: (e as Error).message });
    }
    finally { pagEnCurso.current = false; setPagBusy(false); setPagPin(''); opInProgressRef.current = false; }
  }

  // Lectura del recibo propio por GUID: no necesita reconstruir el destino,
  // la descripción ni el QR anterior, y nunca repite el POST financiero.
  async function recuperarOperacionPendiente(tipo: 'transferencia' | 'qr') {
    if (!user || envEnCurso.current || pagEnCurso.current) return;
    const envio = tipo === 'transferencia';
    const ruta = envio ? '/api/wallets/transferencia' : '/api/qr/pagar';
    const mensaje = envio ? setEnvPendienteMsg : setPagPendienteMsg;
    envEnCurso.current = true; pagEnCurso.current = true;
    setRecuperandoOperacion(tipo); mensaje(null);
    try {
      const pendiente = intencionPendiente(user, ruta);
      if (!pendiente) throw new Error('No hay una operación pendiente para consultar.');
      const r = await get<{ success: boolean; data?: { idTransaccion?: number; idWalletDestino?: number; idVentaQr?: number; valor: number } }>(
        `/api/wallets/intentos/${tipo}/${pendiente.key}`);
      actorFinanciero(user);
      const id = envio ? r.data?.idTransaccion : r.data?.idVentaQr;
      if (!r.success || !Number.isSafeInteger(id) || Number(id) <= 0 || r.data?.valor !== pendiente.importe
        || envio && (!Number.isSafeInteger(r.data?.idWalletDestino) || Number(r.data?.idWalletDestino) <= 0))
        throw new Error('No pudimos confirmar el comprobante. Conservamos tu operación pendiente.');
      finalizarIntencion(user, pendiente);
      if (envio) {
        setEnvPendiente(false); setEnvMsg(null); setEnvPin(''); setEnvDest(null); setEnvValor('');
        setEnvSuccessModal({ valor: r.data.valor, destino: `Wallet #${r.data.idWalletDestino}` });
      } else {
        setPagPendiente(false); setPagMsg(null); setPagPin(''); setPagQrCode(''); setPagPreview(null);
        setPagSuccess({ idVentaQr: Number(id), valor: r.data.valor });
      }
      await loadCuenta();
    } catch (err) {
      mensaje(err instanceof ApiError && err.status === 404
        ? 'Aún no hay un resultado confirmado. Consulta de nuevo o reintenta con los mismos datos. Si no los tienes, contacta a XPAY antes de hacer otro pago.'
        : err instanceof Error ? err.message : 'No pudimos consultar la operación. Intenta consultar de nuevo.');
    } finally {
      envEnCurso.current = false; pagEnCurso.current = false; setRecuperandoOperacion(null);
    }
  }

  // ── KYC: iniciar verificación Veriff ─────────────────────────────────────
  async function handleIniciarVerificacion() {
    setKycBusy(true);
    setKycMsg(null);
    try {
      const r = await post<{
        success: boolean;
        data: { estadoKyc: string; sessionId: string; sessionUrl: string };
      }>('/api/kyc/veriff/session', {});
      const url = veriffSessionUrl(r.data.sessionUrl);
      if (r.success) {
        setKycEstado(r.data.estadoKyc);
        kycEstadoRef.current = r.data.estadoKyc;
        setKycSessionUrl(r.data.estadoKyc === 'PENDIENTE' ? url : null);
      }
      if (r.success && r.data.estadoKyc === 'PENDIENTE' && url) {
        setKycMsg({ ok: true, text: 'Verificación iniciada. Abriendo Veriff...' });
        window.setTimeout(() => {
          // Open Veriff in new tab so KYC polling continues on this page.
          // If browser blocks the popup, fall back to same-tab navigation.
          const tab = window.open(url, '_blank');
          if (!tab) window.location.href = url;
          else setKycBusy(false);
        }, 800);
      } else {
        setKycMsg({ ok: false, text: 'Error iniciando verificación. Intenta de nuevo.' });
        setKycBusy(false);
      }
    } catch (err) {
      setKycMsg({ ok: false, text: (err as Error).message || 'Error iniciando verificación.' });
      setKycBusy(false);
    }
  }

  // ── Bre-B handlers ────────────────────────────────────────────────────────
  async function handleSolicitarRetiro(e: FormEvent) {
    e.preventDefault();
    const val = Number(brebRetValor);
    if (!val || val <= 0) { setBrebRetMsg({ ok: false, text: 'Ingresa un valor válido.' }); return; }
    setBrebRetBusy(true); setBrebRetMsg(null);
    try {
      const r = await post<{ success: boolean; data?: BrebRetiro; message?: string }>(
        '/api/breb/retiros/simular',
        { valor: val },
      );
      if (r.success && r.data) {
        setBrebRetiros(prev => [r.data!, ...prev]);
        setBrebRetValor('');
        setBrebRetMsg({ ok: true, text: `Retiro simulado creado. Ref: ${r.data.referenciaInterna} — ${r.data.estado}` });
      } else {
        setBrebRetMsg({ ok: false, text: r.message ?? 'Error creando retiro.' });
      }
    } catch (err) {
      setBrebRetMsg({ ok: false, text: (err as Error).message || 'Error creando retiro.' });
    } finally { setBrebRetBusy(false); }
  }

  // ── XPAY-375 — Retirar a mi llave Bre-B (REAL) ─────────────────────────
  //
  // "Verificar mi llave" — llama POST /api/breb/mi-llave/resolver. El
  // backend NUNCA persiste el valor en claro de la llave (XPAY-371) — por
  // eso este formulario pide reconfirmar el mismo valor ya registrado; el
  // backend lo valida por hash contra la llave activa de la wallet del
  // usuario ANTES de llamar a Passport, y rechaza cualquier valor que no
  // coincida — esto NO es "una llave arbitraria", es la reconfirmación de
  // la llave que el propio usuario ya registró.
  async function handleVerificarLlaveReal(e: FormEvent) {
    e.preventDefault();
    if (realUncertain || realReintento && !realReverificar || realEnCurso.current) return;
    if (!realKeyValueInput.trim()) {
      setRealResolveMsg({ ok: false, text: 'Ingresa el valor de tu llave para confirmarla.' });
      return;
    }
    setRealResolveBusy(true);
    setRealResolveMsg(null);
    try {
      const r = await post<{ success: boolean; data?: LlaveResolveResult; message?: string }>(
        '/api/breb/mi-llave/resolver',
        { KeyValue: realKeyValueInput.trim() },
      );
      if (r.success && r.data) {
        setRealResolveResult(r.data);
        if (realReverificar) {
          setRealStep('confirmar'); setRealReverificar(false); setRealNecesitaReverificar(false);
        }
        setRealKeyValueInput('');
        setRealResolveMsg({ ok: true, text: 'Llave verificada con Passport.' });
        await loadBreb();
      } else {
        setRealResolveMsg({ ok: false, text: r.message ?? 'No se pudo verificar la llave.' });
      }
    } catch (err) {
      // XPAY-375 FASE 5 — un error aquí (resolución vencida, error de
      // Passport, etc.) nunca debe intentar reintentar automáticamente ni
      // avanzar al Payment. El usuario decide si vuelve a intentar.
      setRealResolveMsg({ ok: false, text: (err as Error).message || 'No se pudo verificar la llave.' });
    } finally {
      setRealResolveBusy(false);
    }
  }

  // "Continuar" — sólo valida el monto localmente y avanza a la pantalla
  // de confirmación. NUNCA llama al backend — el Payment sólo puede
  // dispararse desde "Confirmar retiro" (FASE 4: el clic financiero debe
  // ser explícito y separado).
  function handleContinuarRetiroReal(e: FormEvent) {
    e.preventDefault();
    const val = Number(realMonto);
    if (!val || val <= 0) { setRealMontoErr('Ingresa un monto válido.'); return; }
    if (cuenta && val > cuenta.saldoDisponible) {
      setRealMontoErr(`El monto no puede superar tu saldo disponible (${fmtMoney(cuenta.saldoDisponible)}).`);
      return;
    }
    setRealMontoErr(null);
    setRealStep('confirmar');
  }

  // "Confirmar retiro" — ÚNICO punto del frontend que llama
  // POST /api/breb/retiros/real. El body sólo lleva Monto — account_id,
  // resolution_id, payment_id y la llave destino se resuelven 100%
  // server-side (BrebPaymentService, XPAY-373); este formulario no tiene
  // ningún campo para ninguno de ellos.
  // XPAY-377 FASE 4 — timeout propio, mayor al default (20s): esta llamada
  // puede incluir un viaje real a Passport del lado del servidor. 45s es
  // generoso mientras no exista un valor medido en producción — preferible
  // a dejarlo sin límite (el bug original).
  const CONFIRMAR_RETIRO_TIMEOUT_MS = 45_000;

  async function handleConfirmarRetiroReal() {
    if (!user || realEnCurso.current || realUncertain || realReverificar) return;
    const val = Number(realMonto);
    if (!val || val <= 0) { setRealConfirmMsg({ ok: false, text: 'Monto inválido.' }); return; }
    if (!esPinValido(realPin)) { setRealConfirmMsg({ ok: false, text: MENSAJE_FORMATO_PIN }); return; }
    let intento: IntentoFinanciero | null = null;
    realEnCurso.current = true; setRealConfirmBusy(true);
    setRealConfirmMsg(null);
    setRealUncertain(false);
    try {
      intento = await prepararIntencion(user, '/api/breb/retiros/real', { Monto: val });
      actorFinanciero(user);
      const r = await post<{ success: boolean; data?: RetiroReal; message?: string; warning?: string }>(
        '/api/breb/retiros/real',
        { Monto: val, Pin: realPin },
        cabecerasFinancieras(user, intento.intencion),
        CONFIRMAR_RETIRO_TIMEOUT_MS,
      );
      actorFinanciero(user);
      if (r.success && r.data) {
        vincularIntencion(user, intento.intencion, r.data.idBrebRetiro);
        if (['LIQUIDADO', 'RECHAZADO', 'ERROR'].includes(r.data.estado)) finalizarIntencion(user, intento.intencion);
        setRealRetiroResult(r.data);
        setRealConfirmMsg({ ok: true, text: r.warning ?? retiroRealMensaje(r.data.estado, r.data.motivoRechazo) });
        await loadCuenta();
      } else {
        setRealUncertain(true);
        setRealConfirmMsg({ ok: false, text: r.message ?? 'No se pudo procesar el retiro.' });
      }
    } catch (err) {
      if (err instanceof HttpUncertainError) {
        // FASE 4 — REQUISITO CRÍTICO: nunca decir "el retiro falló". El
        // servidor pudo haber recibido/creado la operación. Se sale de
        // "Procesando..." pero se entra a un estado propio de
        // incertidumbre, nunca a un mensaje de error normal.
        setRealUncertain(true);
      } else {
        try { actorFinanciero(user); } catch (sesion) { setRealConfirmMsg({ ok: false, text: (sesion as Error).message }); return; }
        if (intento && err instanceof ApiError && err.status === 400 && err.codigo === 'RESOLUCION_VENCIDA') {
          setRealUncertain(true); setRealNecesitaReverificar(true); setRealPuedeReintentar(false);
        } else if (intento && !intento.recuperado && err instanceof ApiError && [400, 403, 404, 422, 428].includes(err.status))
          finalizarIntencion(user, intento.intencion);
        else if (intento) setRealUncertain(true);
        setRealConfirmMsg({ ok: false, text: (err as Error).message || 'No se pudo procesar el retiro.' });
      }
    } finally {
      realEnCurso.current = false;
      setRealConfirmBusy(false);
      setRealPin('');
    }
  }

  // Recupera el retiro por el GUID que se guardó antes del POST, sin
  // resolver la llave ni reenviar dinero. Un 404 puede ser una transacción
  // aún en curso: conserva el GUID para un reintento explícito del usuario.
  async function handleVerMisRetirosTrasIncertidumbre() {
    setRealCheckBusy(true);
    setRealCheckMsg(null);
    setRealPuedeReintentar(false);
    try {
      if (!user) throw new Error('Vuelve a ingresar.');
      const pendiente = intencionPendiente(user, '/api/breb/retiros/real');
      if (pendiente) {
        const recuperado = await get<{ success: boolean; data?: RetiroReal }>(`/api/breb/retiros/real/intentos/${pendiente.key}`);
        actorFinanciero(user);
        if (!recuperado.success || !recuperado.data) throw new Error('No pudimos confirmar tu retiro.');
        vincularIntencion(user, pendiente, recuperado.data.idBrebRetiro);
        setRealRetiroResult(recuperado.data); setRealUncertain(false);
        if (['LIQUIDADO', 'RECHAZADO', 'ERROR'].includes(recuperado.data.estado)) finalizarIntencion(user, pendiente);
      }
      if (!await loadBreb()) throw new Error('No pudimos actualizar la lista de retiros. Intenta consultar de nuevo.');
      setRealCheckMsg({ ok: true, text: 'Lista de retiros actualizada — revisa el más reciente abajo.' });
    } catch (err) {
      if (err instanceof ApiError && err.status === 404) setRealPuedeReintentar(true);
      setRealCheckMsg({ ok: false, text: (err as Error).message || 'No se pudo consultar tus retiros.' });
    } finally {
      setRealCheckBusy(false);
    }
  }

  // XPAY-377 FASE 5 — consulta el estado de UN retiro propio ya conocido
  // (por su id local, nunca por payment_id) vía el nuevo endpoint
  // user-side. Idempotente: puede llamarse tantas veces como haga falta
  // sin riesgo de doble efecto financiero (BrebPaymentStateMachine ya lo
  // garantiza del lado del backend).
  async function handleConsultarEstadoRetiro(idBrebRetiro: number) {
    setRealCheckBusy(true);
    setRealCheckMsg(null);
    try {
      const r = await post<{ success: boolean; data?: RetiroReal; message?: string }>(
        `/api/breb/mis-retiros/${idBrebRetiro}/actualizar-estado`,
        {},
      );
      if (r.success && r.data) {
        if (user && ['LIQUIDADO', 'RECHAZADO', 'ERROR'].includes(r.data.estado)) {
          const pendiente = intencionPendiente(user, '/api/breb/retiros/real');
          if (pendiente?.recurso === r.data.idBrebRetiro) finalizarIntencion(user, pendiente);
        }
        setRealRetiroResult(r.data);
        setRealCheckMsg({ ok: true, text: retiroRealMensaje(r.data.estado, r.data.motivoRechazo) });
        await loadCuenta();
        await loadBreb();
      } else {
        setRealCheckMsg({ ok: false, text: r.message ?? 'No se pudo consultar el estado.' });
      }
    } catch (err) {
      setRealCheckMsg({ ok: false, text: (err as Error).message || 'No se pudo consultar el estado.' });
    } finally {
      setRealCheckBusy(false);
    }
  }

  function resetRetiroRealFlow() {
    if (realRetiroResult && !['LIQUIDADO', 'RECHAZADO', 'ERROR'].includes(realRetiroResult.estado) || realUncertain) return;
    setLegacyBreBForzado(false);
    window.dispatchEvent(new Event('xpay:breb-intencion'));
    setRealStep('monto');
    setRealMonto('');
    setRealMontoErr(null);
    setRealConfirmMsg(null);
    setRealRetiroResult(null);
    setRealUncertain(false);
    setRealCheckMsg(null);
    setRealPuedeReintentar(false); setRealReintento(false);
    setRealNecesitaReverificar(false); setRealReverificar(false);
  }

  // ── Helpers ───────────────────────────────────────────────────────────────
  function resetEnviar() {
    if (envEnCurso.current) return;
    setEnvDest(null); setEnvDestUser(''); setEnvValor(''); setEnvNeedValor(false);
    setEnvMsg(null); setEnvScanErr(null); setEnvPasted(''); setEnvManual(false); setEnvManualDest('');
    setEnvScanning(false); setEnvAutoScanOff(false);
  }
  function resetPagar() {
    if (pagEnCurso.current) return;
    setPagQrCode(''); setPagValor(''); setPagNeedValor(false);
    setPagMsg(null); setPagScanErr(null); setPagPasted('');
    setPagScanning(false); setPagAutoScanOff(false); setPagMetodoPago(null);
    // XPAY-451 §9 — única función que puede volver a habilitar el
    // formulario tras un éxito ("Hacer otro pago"/"✕ Cambiar"). Limpia
    // también el preview y el estado de éxito — un QR/pago anterior nunca
    // debe quedar visible al iniciar un flujo nuevo.
    setPagPreview(null); setPagPreviewErr(null); setPagSuccess(null);
  }

  // ── Early return ──────────────────────────────────────────────────────────
  if (!user || miWalletLoading) {
    return (
      <div className="page">
        <h2>Mi Wallet</h2>
        <div className="loading">Cargando wallet...</div>
      </div>
    );
  }
  if (!miWallet) {
    return (
      <div className="page">
        <h2>Mi Wallet</h2>
        <div className="error-msg">No se encontró una wallet activa para tu usuario. Contacta al administrador.</div>
      </div>
    );
  }

  const brebPreparada = kycEstadoConocido && kycEstado === 'APROBADO' && brebLlaveConocida;
  const brebPreparacion = !kycEstadoConocido ? (
    <p className="breb-retiro-note">{kycLoadError
      ? 'No pudimos consultar tu verificación. Usa «Actualizar estado» para volver a intentarlo.'
      : 'Consultando tu verificación de identidad...'}</p>
  ) : kycEstado !== 'APROBADO' ? (
    <p className="breb-retiro-note">Completa la verificación de identidad en Mi Wallet antes de consultar tu llave Bre-B.</p>
  ) : !brebLlaveError ? <div className="loading">Cargando llave Bre-B...</div> : null;
  const brebErrorAviso = kycEstado === 'APROBADO' && brebLlaveError ? (
    <div className="error-msg" role="alert">
      {brebLlaveError}{' '}
      <button type="button" className="retry-button" disabled={brebLlaveLoad} onClick={() => void loadBreb()}>
        Reintentar consulta de llave
      </button>
    </div>
  ) : null;

  // ── Render ────────────────────────────────────────────────────────────────
  return (
    <div className="page">
      {/* XPAY-426 (Block B) — confirmación de transferencia exitosa para el
          EMISOR. Reemplaza el mensaje inline QA-WALLET-7A que desaparecía
          solo (~1800ms) y navegaba automáticamente a Movimientos —
          insuficiente en móvil (auditado en XPAY-421). Solo se renderiza
          tras una respuesta real success===true (envSuccessModal se
          construye únicamente dentro de esa rama de handleEnviar); no hay
          temporizador, no hay cierre automático — el único cierre es
          handleCerrarEnvioExitoso, disparado por el botón "Cerrar". No es
          un framework de modales nuevo: es un overlay fijo, propio de este
          flujo (ver .wallet-send-success-* en wallet-shell.css). */}
      {envSuccessModal && (
        <div className="wallet-send-success-overlay" role="dialog" aria-modal="true" aria-label="Transferencia exitosa">
          <div className="wallet-send-success-box">
            <h3 className="wallet-send-success-title">Transferencia exitosa</h3>
            <p className="wallet-send-success-amount">{fmtMoney(envSuccessModal.valor)}</p>
            <p className="wallet-send-success-text">
              Se envió correctamente a <strong>{envSuccessModal.destino}</strong>.
            </p>
            <button className="wallet-send-success-close-btn" onClick={handleCerrarEnvioExitoso}>
              Cerrar
            </button>
          </div>
        </div>
      )}

      <h2>Mi Wallet</h2>

      {/* XPAY-415 — el encabezado técnico (Usuario/Wallet #/QA-Demo, la barra
          de auto-refresh visible y el badge "Verificación de identidad"
          repetido) se retira de esta vista: no aporta a la operación normal
          y esa misma información (identidad, actualización) ya vive en
          Perfil. La lógica de actualización automática (polling, loadCuenta,
          useEffect) sigue intacta y corriendo en segundo plano — solo se
          quita su indicador visual. */}

      {/* XPAY-422 A3 — identificación simple del usuario, SIEMPRE visible,
          independiente del estado KYC. Reemplaza el espacio que antes ocupaba
          la franja "Aprobado" — texto plano, sin badge, sin color de estado. */}
      <p className="wallet-username-label">{user.usuario}</p>

      {/* ── KYC status section ───────────────────────────────────────────── */}
      {/* XPAY-422 A2 — el bloque completo (badge + notas + botones) deja de
          renderizarse cuando kycEstado==='APROBADO' y no hay un kycMsg
          transitorio pendiente de mostrar: en ese estado no tiene ninguna
          función más allá de repetir "Aprobado" (sin botón, sin nota — ver
          auditoría XPAY-421/422), y esa identidad ya vive en Perfil.
          Los demás estados conservan cuándo pueden iniciar o reintentar;
          PENDIENTE permite continuar la misma sesión recibida de la API,
          sin crear otra ni asumir que la información ya fue enviada. */}
      {(() => {
        const canStart   = kycEstadoConocido && ['NO_INICIADO', 'RECHAZADO', 'EXPIRADO', 'ERROR'].includes(kycEstado);
        const isPending  = kycEstadoConocido && kycEstado === 'PENDIENTE';
        const inReview   = kycEstadoConocido && kycEstado === 'EN_REVISION';
        const approved   = kycEstadoConocido && kycEstado === 'APROBADO';
        if (approved && !kycMsg && !kycLoadError) return null;
        return (
          <div className="kyc-status-bar">
            {kycEstadoConocido && !approved && (
              <span className={KYC_BADGE_CLASS[kycEstado] ?? 'kyc-badge kyc-badge-no-iniciado'}>
                {kycLabel(kycEstado)}
              </span>
            )}
            {!kycEstadoConocido && !kycLoadError && (
              <span className="kyc-nota">Consultando tu verificación...</span>
            )}
            {inReview && <span className="kyc-nota">Tu verificación está en revisión.</span>}
            {isPending && (
              <>
                <span className="kyc-nota">
                  {fromVeriff && 'Regresaste de Veriff. '}
                  {kycSessionUrl
                    ? <>Puedes continuar si no terminaste. Si ya enviaste la información, toca <strong>Actualizar estado</strong>.</>
                    : <>Tu verificación está pendiente. El enlace para continuar no está disponible. Toca <strong>Actualizar estado</strong> para volver a consultarlo.</>}
                </span>
                {kycSessionUrl && (
                  <a className="btn-kyc-start kyc-continue-link" href={kycSessionUrl} target="_blank" rel="noopener noreferrer">
                    Continuar verificación
                  </a>
                )}
              </>
            )}
            {(!kycEstadoConocido || isPending) && (
              <button
                className="btn-kyc-start"
                disabled={kycRefreshing}
                onClick={() => void loadKyc()}
              >
                {kycRefreshing ? 'Actualizando...' : 'Actualizar estado'}
              </button>
            )}
            {canStart && (
              <>
                <span className="kyc-nota">
                  En producción, esta wallet requerirá verificación de identidad aprobada.
                </span>
                <button
                  className="btn-kyc-start"
                  disabled={kycBusy}
                  onClick={() => void handleIniciarVerificacion()}
                >
                  {kycBusy ? 'Iniciando...' : 'Iniciar verificación'}
                </button>
              </>
            )}
            {kycMsg && (
              <span className={kycMsg.ok ? 'kyc-nota kyc-nota-aprobado' : 'kyc-nota kyc-nota-error'}>
                {kycMsg.text}
              </span>
            )}
            {kycLoadError && <span className="kyc-nota kyc-nota-error">{kycLoadError}</span>}
          </div>
        );
      })()}

      {/* ── SALDO ─────────────────────────────────────────────────────────── */}
      {tab === 'saldo' && (
        loading ? (
          <div className="loading">Cargando saldo...</div>
        ) : dataErr ? (
          <div className="error-msg">
            {dataErr}{' '}
            <button className="retry-button" onClick={() => void loadCuenta()}>↺ Reintentar</button>
          </div>
        ) : cuenta ? (
          <>
            <HeroBalanceCard
              saldoFormateado={fmtMoney(cuenta.saldoDisponible)}
              estado={cuenta.estado}
            />
            {miWallet && (
              <button type="button" className="wallet-receive-generate-btn" onClick={() => setTab('recargar-breb')}>
                Recargar desde mi banco
              </button>
            )}
            {/* XPAY-375 FASE 7 — saldo retenido, visible siempre que exista
                cualquier reserva en curso (retiro Bre-B real en proceso).
                Valor siempre del backend, nunca calculado localmente. */}
            {cuenta.saldoRetenido > 0 && (
              <div className="wallet-held-balance-row" data-testid="saldo-retenido">
                <span>Saldo retenido (retiro en proceso)</span>
                <strong>{fmtMoney(cuenta.saldoRetenido)}</strong>
              </div>
            )}

            {/* XPAY-415 — "Últimos movimientos": mismos datos ya cargados en
                `cuenta.movimientos` (GET /api/reportes/mi-estado-cuenta, sin
                endpoint nuevo), mismo orden que entrega el backend (más
                reciente primero) y misma función descripcionVisible()/estilo
                de fila que el tab "Movimientos" — solo recortado a 10 y con
                jerarquía visual propia, separado de la tarjeta de saldo. */}
            <div className="wallet-recent-movements">
              <div className="wallet-recent-movements-header">
                <span className="wallet-movements-title">Últimos movimientos</span>
                {cuenta.movimientos.length > 0 && (
                  <button
                    type="button"
                    className="wallet-send-link-btn"
                    onClick={() => setTab('movimientos')}
                  >
                    Ver todos los movimientos
                  </button>
                )}
              </div>
              {cuenta.movimientos.length > 0 ? (
                <ul className="wallet-movements-list">
                  {cuenta.movimientos.slice(0, 10).map(m => (
                    <li key={m.idMovimiento} className="wallet-movement-item">
                      <div className="wallet-movement-main">
                        <span className="wallet-movement-desc">{descripcionVisible(m)}</span>
                        <span className={`wallet-movement-value${m.naturaleza === 'C' ? ' wallet-movement-value--credit' : ' wallet-movement-value--debit'}`}>
                          {m.naturaleza === 'C' ? '+' : '−'}{fmtMoney(m.valor)}
                        </span>
                      </div>
                      <div className="wallet-movement-meta">
                        <span className={`wallet-movement-badge${m.naturaleza === 'C' ? ' wallet-movement-badge--credit' : ' wallet-movement-badge--debit'}`}>
                          {m.tipoMovimiento}
                        </span>
                        <span className="wallet-movement-date">{fmtDate(m.fecha)}</span>
                      </div>
                    </li>
                  ))}
                </ul>
              ) : (
                <div className="empty">Sin movimientos registrados.</div>
              )}
            </div>
          </>
        ) : null
      )}

      {tab === 'recargar-breb' && (
        <>
          <button type="button" className="wallet-send-link-btn" onClick={() => setTab('saldo')}>Volver al saldo</button>
          {miWalletLoading ? <p role="status">Cargando Wallet…</p> : miWallet ? (
            <WalletRecargaBreb key={miWallet.idWallet} onActualizarSaldo={loadCuenta} />
          ) : <p role="alert">No se encontró una Wallet activa para recargar.</p>}
        </>
      )}

      {/* ── RECIBIR ───────────────────────────────────────────────────────── */}
      {/* XPAY-390 R2/R3 — el QR base se genera automáticamente al entrar
          (ver efecto "Auto-generación del QR base de Recibir" más arriba);
          esta vista ya no requiere pulsar "Generar QR" para el caso sin
          monto. Se retira el párrafo introductorio — la jerarquía visual es
          ahora: título → QR (o estado de carga) → campo de valor opcional →
          botón. */}
      {tab === 'recibir' && (
        <div className="wallet-receive">
          <h3 className="wallet-receive-title">Recibir</h3>

          {recQrSrc ? (
            <div className="wallet-receive-qr-display">
              <img src={recQrSrc} alt="QR para recibir dinero" className="wallet-receive-qr-image" />
              <p className="wallet-receive-qr-caption">Este es tu QR para recibir dinero en XPAY</p>
              {recQrAmount != null && (
                <p className="wallet-receive-qr-subcaption">Con valor {fmtMoney(recQrAmount)}</p>
              )}
              <button className="wallet-receive-download-btn" onClick={handleDescargarQr}>
                ↓ Descargar QR PNG
              </button>
            </div>
          ) : (
            <div className="wallet-receive-qr-loading">Generando tu QR...</div>
          )}

          <label className="wallet-receive-field">
            <span className="wallet-receive-field-label">Valor opcional (COP)</span>
            <input
              type="number"
              className="wallet-receive-input"
              value={recValor}
              onChange={e => { setRecValor(e.target.value); setRecValorErr(null); }}
              placeholder="Ej. 10000 — vacío para QR sin valor fijo"
              min={0}
            />
          </label>
          {recValor && !recValorErr && Number.isFinite(Number(recValor)) && Number(recValor) > 0 && (
            <p className="wallet-receive-cop-preview">{fmtMoney(Number(recValor))}</p>
          )}
          {recValorErr && <p className="wallet-receive-error">{recValorErr}</p>}

          <button
            className="wallet-receive-generate-btn"
            onClick={() => void handleGenerarQr()}
            disabled={recQrBusy}
          >
            {recQrBusy ? 'Generando...' : 'Generar QR'}
          </button>
        </div>
      )}

      {/* ── ENVIAR DINERO ─────────────────────────────────────────────────── */}
      {tab === 'enviar' && (
        <div className="wallet-send">
          <h3 className="wallet-send-title">Enviar dinero</h3>
          {envPendiente && (!envBusy || recuperandoOperacion === 'transferencia') && (
            <section className="wallet-send-msg" aria-label="Transferencia pendiente">
              <p>Hay una transferencia pendiente de confirmar. Consulta su resultado antes de hacer otra.</p>
              <button type="button" className="wallet-send-secondary-btn" disabled={!!recuperandoOperacion || envBusy}
                onClick={() => void recuperarOperacionPendiente('transferencia')}>
                {recuperandoOperacion === 'transferencia' ? 'Consultando...' : 'Consultar transferencia pendiente'}
              </button>
              {envPendienteMsg && <p role="alert">{envPendienteMsg}</p>}
            </section>
          )}

          {/* XPAY-390 R4 — el escaneo se inicia automáticamente al entrar
              (ver efecto "Auto-inicio de escaneo" más arriba); ya no exige
              pulsar "Escanear QR" primero. Pegar contenido / ingresar
              destino manualmente se conservan íntegros (mismos handlers)
              como fallback secundario, colapsado dentro de "Otras
              opciones". */}
          {!envDest && !envManual && (
            <div className="wallet-send-scan">
              {/* Con el lector abierto, el título lo muestra QrScannerOverlay. */}
              {!envScanning && <p className="wallet-send-scan-title">Escanea el QR del receptor</p>}

              {envScanning && (
                <QrScannerOverlay
                  readerId="env-qr-reader"
                  title="Escanea el QR del receptor"
                  onClose={cerrarEscaneoEnviar}
                />
              )}
              {!envScanning && (
                <button
                  className="wallet-send-scan-btn"
                  onClick={() => { setEnvScanErr(null); setEnvScanning(true); }}
                >
                  📷 {envScanErr ? 'Reintentar escaneo' : 'Activar cámara'}
                </button>
              )}
              {envScanErr && <div className="wallet-send-error">{envScanErr}</div>}

              <details className="wallet-send-other-options">
                <summary className="wallet-send-other-options-summary">Otras opciones</summary>
                <div className="wallet-send-paste-block">
                  <label className="wallet-send-field">
                    <span className="wallet-send-field-label">Pegar contenido del QR</span>
                    <textarea
                      className="wallet-send-textarea"
                      value={envPasted}
                      onChange={e => setEnvPasted(e.target.value)}
                      placeholder={`{"type":"XPAY_TRANSFER","env":"${ambienteXpay()}","receiverWalletId":3,...}`}
                      rows={3}
                    />
                  </label>
                  <div className="wallet-send-actions-row">
                    <button className="wallet-send-secondary-btn" disabled={!envPasted.trim()} onClick={() => parseTransferQr(envPasted.trim())}>
                      Usar QR pegado
                    </button>
                    <button className="wallet-send-link-btn" onClick={() => { setEnvScanning(false); setEnvManual(true); }}>
                      Ingresar destino manualmente →
                    </button>
                  </div>
                </div>
              </details>
            </div>
          )}

          {!envDest && envManual && (
            <div className="wallet-send-manual">
              <label className="wallet-send-field">
                <span className="wallet-send-field-label">ID de wallet destino</span>
                <input
                  type="number"
                  className="wallet-send-input"
                  value={envManualDest}
                  onChange={e => setEnvManualDest(e.target.value)}
                  min={1}
                  placeholder="Ej. 3"
                />
              </label>
              <div className="wallet-send-actions-row">
                <button
                  className="wallet-send-secondary-btn"
                  onClick={() => {
                    const id = Number(envManualDest);
                    if (!id || id < 1) { setEnvScanErr('ID de wallet inválido.'); return; }
                    if (miWallet && id === miWallet.idWallet) { setEnvScanErr('No puedes transferirte a tu propia wallet.'); return; }
                    setEnvDest(id); setEnvNeedValor(true); setEnvScanErr(null);
                  }}
                  disabled={!envManualDest}
                >
                  Confirmar destino
                </button>
                <button className="wallet-send-link-btn" onClick={() => { setEnvManual(false); setEnvScanErr(null); }}>
                  ← Volver a QR
                </button>
              </div>
              {envScanErr && <div className="wallet-send-error">{envScanErr}</div>}
            </div>
          )}

          {envDest && (
            <>
              <div className="wallet-send-confirmed">
                {envDestVerificado ? (
                  <>
                    <span className="wallet-send-confirmed-badge">Destino verificado</span>
                    {' → '}{envDestVerificado.usuario}
                    {envDestVerificado.nombreVisible && (
                      <span className="wallet-send-confirmed-user">({envDestVerificado.nombreVisible})</span>
                    )}
                    {' · '}Wallet #{envDest}
                  </>
                ) : (
                  <span>{envDestVerificando ? 'Verificando destinatario…' : `Wallet #${envDest}`}</span>
                )}
                {' '}
                <button className="wallet-send-link-btn" disabled={envBusy} onClick={resetEnviar}>✕ Cambiar</button>
              </div>
              {envDestErr && <div className="wallet-send-error">{envDestErr}</div>}

              {/* Valor y PIN solo con el destinatario verificado por el backend. */}
              {envDestVerificado && (
              <form className="wallet-send-form" onSubmit={e => void handleEnviar(e)}>
                <label className="wallet-send-field">
                  <span className="wallet-send-field-label">Valor a transferir ({monedaVisible()})</span>
                  <input
                    type="number"
                    className="wallet-send-input"
                    value={envValor}
                    disabled={envBusy}
                    onChange={e => setEnvValor(e.target.value)}
                    required
                    min={1}
                    placeholder={envNeedValor ? 'El QR no trae valor — ingresa el monto' : ''}
                  />
                </label>
                <label className="wallet-send-field">
                  <span className="wallet-send-field-label">
                    PIN transaccional ({LONGITUD_PIN} dígitos)
                  </span>
                  <input
                    type="password"
                    inputMode="numeric"
                    className="wallet-send-input"
                    value={envPin}
                    onChange={e => setEnvPin(soloDigitosPin(e.target.value))}
                    required
                    placeholder="·····"
                    autoComplete="off"
                  />
                </label>
                <button
                  className="wallet-send-submit-btn"
                  type="submit"
                  disabled={envBusy || !envValor || Number(envValor) < 1 || !esPinValido(envPin)}
                >
                  {envBusy ? 'Procesando...' : 'Enviar dinero'}
                </button>
              </form>
              )}
              {envMsg && (
                <div className={`wallet-send-msg${envMsg.ok ? ' wallet-send-msg--ok' : ' wallet-send-msg--err'}`}>
                  {envMsg.text}
                  {envMsg.ok && (
                    <button className="wallet-send-link-btn wallet-send-retry-link" onClick={resetEnviar}>
                      Realizar otra transferencia
                    </button>
                  )}
                </div>
              )}
            </>
          )}
        </div>
      )}

      {/* ── COMPRAR CON QR ───────────────────────────────────────────────── */}
      {/* XPAY-390 R5 — el escaneo se inicia automáticamente al entrar (ver
          efecto "Auto-inicio de escaneo" más arriba). Handlers/endpoint
          (POST /api/qr/pagar, parseMerchantQr) sin cambios — separado por
          diseño de Enviar (ver comentario en R4/handleEnviar). */}
      {tab === 'pagar' && (
        <div className="wallet-pay">
          <h3 className="wallet-pay-title">Comprar con QR</h3>
          {pagPendiente && (!pagBusy || recuperandoOperacion === 'qr') && (
            <section className="wallet-pay-msg" aria-label="Pago QR pendiente">
              <p>Hay un pago QR pendiente de confirmar. Consulta su resultado antes de hacer otro.</p>
              <button type="button" className="wallet-pay-secondary-btn" disabled={!!recuperandoOperacion || pagBusy}
                onClick={() => void recuperarOperacionPendiente('qr')}>
                {recuperandoOperacion === 'qr' ? 'Consultando...' : 'Consultar pago QR pendiente'}
              </button>
              {pagPendienteMsg && <p role="alert">{pagPendienteMsg}</p>}
            </section>
          )}

          {!pagQrCode && !pagSuccess && (
            <div className="wallet-pay-scan">
              {/* Con el lector abierto, el título lo muestra QrScannerOverlay. */}
              {!pagScanning && <p className="wallet-pay-scan-title">Escanea el QR del comercio</p>}

              {pagScanning && (
                <QrScannerOverlay
                  readerId="pag-qr-reader"
                  title="Escanea el QR del comercio"
                  onClose={cerrarEscaneoPagar}
                />
              )}
              {!pagScanning && (
                <button
                  className="wallet-pay-scan-btn"
                  onClick={() => { setPagScanErr(null); setPagScanning(true); }}
                >
                  📷 {pagScanErr ? 'Reintentar escaneo' : 'Activar cámara'}
                </button>
              )}
              {pagScanErr && <div className="wallet-pay-error">{pagScanErr}</div>}

              <details className="wallet-pay-other-options">
                <summary className="wallet-pay-other-options-summary">Otras opciones</summary>
                <div className="wallet-pay-paste-block">
                  <label className="wallet-pay-field">
                    <span className="wallet-pay-field-label">Pegar código QR o contenido JSON</span>
                    <textarea
                      className="wallet-pay-textarea"
                      value={pagPasted}
                      onChange={e => setPagPasted(e.target.value)}
                      placeholder={ambienteXpay() === 'QA'
                        ? `QR-DEMO-XPAY-QA-001\no\n{"type":"XPAY_MERCHANT_PAYMENT","env":"QA",...}`
                        : `Código del comercio\no\n{"type":"XPAY_MERCHANT_PAYMENT","env":"${ambienteXpay()}",...}`}
                      rows={3}
                    />
                  </label>
                  <button className="wallet-pay-secondary-btn" disabled={!pagPasted.trim()} onClick={() => parseMerchantQr(pagPasted.trim())}>
                    Usar código pegado
                  </button>
                </div>
              </details>
            </div>
          )}

          {pagSuccess && (
            // XPAY-451 §7-9 (fix P1 de XPAY-450) — estado de éxito dedicado:
            // reemplaza por completo el formulario/badge/preview mientras
            // esté poblado. idVentaQr/valor vienen de response.data del
            // propio POST (§8) — nunca inventados. Solo "Hacer otro pago"
            // (resetPagar) puede volver a mostrar un formulario reutilizable.
            <div className="wallet-pay-success-overlay">
              <div className="wallet-pay-success-box">
                <p className="wallet-pay-success-title">✓ Pago realizado</p>
                <p className="wallet-pay-success-amount">{fmtMoney(pagSuccess.valor)}</p>
                {pagPreview && (
                  <>
                    <p className="wallet-pay-success-row"><span>Comercio</span><strong>{pagPreview.nombreComercio}</strong></p>
                    <p className="wallet-pay-success-row"><span>Tienda</span><strong>{pagPreview.nombreTienda}</strong></p>
                  </>
                )}
                <p className="wallet-pay-success-row"><span>Venta</span><strong>#{pagSuccess.idVentaQr}</strong></p>
                <button className="wallet-pay-success-close-btn" onClick={resetPagar}>
                  Hacer otro pago
                </button>
              </div>
            </div>
          )}

          {pagQrCode && !pagSuccess && (
            <>
              <div className="wallet-pay-confirmed">
                <span className="wallet-pay-confirmed-badge">QR comercio leído</span>
                {' → '}<code className="wallet-pay-confirmed-code">{pagQrCode}</code>
                {' '}
                <button className="wallet-pay-link-btn" disabled={pagBusy} onClick={resetPagar}>✕ Cambiar</button>
              </div>

              {/* ── Preview read-only del receptor (XPAY-451 §3-6, fix P4
                  de XPAY-450) — Comercio/Tienda SIEMPRE resueltos por
                  backend, ANTES de cualquier método/botón financiero. */}
              {pagPreviewLoading && <p className="wallet-pay-preview-loading">Validando QR...</p>}
              {pagPreviewErr && (
                <div className="wallet-pay-error">
                  {pagPreviewErr}
                  {' '}
                  <button className="wallet-pay-link-btn" onClick={resetPagar}>Escanear otro QR</button>
                </div>
              )}
              {pagPreview && (
                <div className="wallet-pay-recipient">
                  <p className="wallet-pay-recipient-label">Pagar a:</p>
                  <p className="wallet-pay-recipient-comercio">{pagPreview.nombreComercio}</p>
                  <p className="wallet-pay-recipient-tienda">{pagPreview.nombreTienda}</p>
                </div>
              )}

              {/* ── Selector de método de pago — solo con preview válido
                  (XPAY-451 §6: "Solo habilitar Pagar QR con Wallet cuando
                  QR válido + preview backend válido..."). ──────────────── */}
              {!pagMetodoPago && pagPreview && (
                <div className="wallet-pay-method">
                  <p className="wallet-pay-method-title">¿Cómo quieres pagar?</p>
                  <div className="wallet-pay-method-options">
                    <button className="wallet-pay-method-btn wallet-pay-method-btn--wallet" onClick={() => setPagMetodoPago('wallet')}>
                      💳 Pagar con Wallet
                    </button>
                    <button
                      className="wallet-pay-method-btn wallet-pay-method-btn--cupo"
                      onClick={() => {
                        const params = new URLSearchParams({
                          tipo:    'COMPRA_COMERCIO',
                          valor:   pagValor || '',
                          qrCode:  pagQrCode,
                          origen:  'QR',
                        });
                        navigate(`/mi-wallet/cartera?${params.toString()}`);
                      }}
                    >
                      📊 Pagar con Cupo Ordinario
                    </button>
                  </div>
                  <p className="wallet-pay-method-note">
                    Cupo Ordinario: financiación en cuotas · sin débito inmediato a Wallet
                  </p>
                </div>
              )}

              {/* ── Flujo pago con Wallet ──────────────────────────── */}
              {pagMetodoPago === 'wallet' && pagPreview && (
                <>
                  <form className="wallet-pay-form" onSubmit={e => void handlePagarQr(e)}>
                    <label className="wallet-pay-field">
                      <span className="wallet-pay-field-label">Valor a pagar ({monedaVisible()})</span>
                      <input
                        type="number"
                        className="wallet-pay-input"
                        value={pagValor}
                        disabled={pagBusy}
                        onChange={e => setPagValor(e.target.value)}
                        required
                        min={1}
                        placeholder={pagNeedValor ? 'El QR no trae valor — ingresa el monto' : ''}
                      />
                    </label>
                    <label className="wallet-pay-field">
                      <span className="wallet-pay-field-label">
                        PIN transaccional ({LONGITUD_PIN} dígitos)
                      </span>
                      <input
                        type="password"
                        inputMode="numeric"
                        className="wallet-pay-input"
                        value={pagPin}
                        onChange={e => setPagPin(soloDigitosPin(e.target.value))}
                        required
                        placeholder="·····"
                        autoComplete="off"
                      />
                    </label>
                    <button
                      className="wallet-pay-submit-btn"
                      type="submit"
                      disabled={pagBusy || !pagValor || Number(pagValor) < 1 || !esPinValido(pagPin) || !pagPreview}
                    >
                      {pagBusy ? 'Procesando...' : 'Pagar QR con Wallet'}
                    </button>
                    <button type="button" disabled={pagBusy} className="wallet-pay-secondary-btn wallet-pay-change-method-btn"
                      onClick={() => setPagMetodoPago(null)}>
                      ← Cambiar método
                    </button>
                  </form>
                  {/* pagMsg ahora solo se usa para errores (validación de
                      PIN, fallo del POST) — un éxito nunca lo puebla, ver
                      handlePagarQr. */}
                  {pagMsg && (
                    <div className="wallet-pay-msg wallet-pay-msg--err">
                      {pagMsg.text}
                    </div>
                  )}
                </>
              )}
            </>
          )}
        </div>
      )}

      {/* ── MOVIMIENTOS ───────────────────────────────────────────────────── */}
      {tab === 'movimientos' && (
        <div className="wallet-movements" style={{ marginTop: '1.25rem' }}>
          {loading ? (
            <div className="loading">Cargando movimientos...</div>
          ) : dataErr ? (
            <div className="error-msg">
              {dataErr}{' '}
              <button className="retry-button" onClick={() => void loadCuenta()}>↺ Reintentar</button>
            </div>
          ) : cuenta && cuenta.movimientos.length > 0 ? (
            <>
              <div className="wallet-movements-title">Movimientos ({cuenta.movimientos.length})</div>
              <ul className="wallet-movements-list">
                {cuenta.movimientos.map(m => (
                  <li key={m.idMovimiento} className="wallet-movement-item">
                    <div className="wallet-movement-main">
                      <span className="wallet-movement-desc">{descripcionVisible(m)}</span>
                      <span className={`wallet-movement-value${m.naturaleza === 'C' ? ' wallet-movement-value--credit' : ' wallet-movement-value--debit'}`}>
                        {m.naturaleza === 'C' ? '+' : '−'}{fmtMoney(m.valor)}
                      </span>
                    </div>
                    <div className="wallet-movement-meta">
                      <span className={`wallet-movement-badge${m.naturaleza === 'C' ? ' wallet-movement-badge--credit' : ' wallet-movement-badge--debit'}`}>
                        {m.tipoMovimiento}
                      </span>
                      <span className="wallet-movement-date">{fmtDate(m.fecha)}</span>
                    </div>
                    <div className="wallet-movement-balance">Saldo después: {fmtMoney(m.saldoDespues)}</div>
                  </li>
                ))}
              </ul>
            </>
          ) : (
            <div className="empty">Sin movimientos registrados.</div>
          )}
        </div>
      )}

      {/* ── RETIRAR A MI BANCO (Bre-B) ───────────────────────────────────── */}
      {tab === 'banco' && nuevoBreb.conocido && !nuevoBreb.habilitado && !recuperarNuevoBreb && (
        <div className="breb-section">
          <span className="breb-sandbox-badge">Sandbox Passport — retiro simulado, sin dinero real</span>

          {brebErrorAviso}
          {!brebPreparada ? brebPreparacion : (
            <>
              {/* Estado de la llave */}
              <div className="breb-status-card">
                <div className="breb-status-row">
                  <span className="breb-status-label">Llave Bre-B:</span>
                  {brebLlave ? (
                    <>
                      <span className={`breb-badge breb-badge-${brebLlave.estado.toLowerCase().replace(/_/g, '-')}`}>
                        {brebLlave.estado.replace(/_/g, ' ')}
                      </span>
                      <span className="breb-key-masked">{brebLlave.keyType} · {brebLlave.keyValueMasked}</span>
                    </>
                  ) : (
                    <span className="breb-badge breb-badge-no-registrada">NO REGISTRADA</span>
                  )}
                </div>
                {brebLlave?.fechaValidacion && (
                  <div style={{ fontSize: '0.75rem', color: '#718096' }}>
                    Validada: {fmtDate(brebLlave.fechaValidacion)}
                  </div>
                )}
              </div>

              {/* XPAY-392/392A — el formulario de registro/actualización de
                  la llave se movió a Perfil → Mi llave Bre-B
                  (BrebMyKeySection, mismo endpoint POST /api/breb/mi-llave
                  vía useMyBrebKey) — evita mantener dos formularios activos
                  para la misma asociación. Este tab conserva sin cambios el
                  estado (arriba) y el flujo simulado de retiro (abajo,
                  handleSolicitarRetiro). handleRegistrarLlave/brebKeyType/
                  brebKeyValue/brebRegBusy/brebRegMsg (código muerto tras la
                  extracción, sin ningún formulario que los invocara) fueron
                  eliminados de este archivo en XPAY-392A. */}
              <p className="breb-retiro-note">
                {!brebLlave ? 'Primero registra tu llave Bre-B personal para retirar a tu banco. ' : 'Gestiona el registro o la actualización de tu llave Bre-B desde '}
                <button
                  type="button"
                  className="wallet-send-link-btn"
                  onClick={() => navigate('/mi-wallet/perfil')}
                >
                  Perfil → Mi llave Bre-B
                </button>.
              </p>

              {/* Formulario retiro simulado — solo si llave VALIDADA y solo en QA
                  (POST /api/breb/retiros/simular responde 404 fuera de QA) */}
              {brebLlave?.estado === 'VALIDADA' && (
                <SoloQa>
                <form className="breb-retiro-form" onSubmit={(e) => void handleSolicitarRetiro(e)}>
                  <h4 style={{ margin: '0', fontSize: '0.88rem', color: '#2d3748' }}>Solicitar retiro</h4>
                  <p className="breb-retiro-note">
                    El retiro se enviará a: <strong>{brebLlave.keyType} · {brebLlave.keyValueMasked}</strong>
                  </p>
                  <label>
                    Valor a retirar ({monedaVisible()})
                    <input
                      type="number"
                      min="1"
                      step="1"
                      value={brebRetValor}
                      onChange={e => setBrebRetValor(e.target.value)}
                      placeholder="Ej: 50000"
                    />
                  </label>
                  <button type="submit" className="btn-breb" disabled={brebRetBusy || !brebRetValor}>
                    {brebRetBusy ? 'Procesando...' : 'Solicitar retiro simulado'}
                  </button>
                  {brebRetMsg && (
                    <span className={brebRetMsg.ok ? 'breb-msg-ok' : 'breb-msg-err'}>{brebRetMsg.text}</span>
                  )}
                </form>
                </SoloQa>
              )}

              {brebLlave && brebLlave.estado !== 'VALIDADA' && (
                <p className="breb-retiro-note" style={{ marginTop: '0.75rem' }}>
                  Solo puedes solicitar retiros una vez que tu llave esté <strong>VALIDADA</strong>.
                  <SoloQa> En QA: usa el endpoint admin <code>POST /api/breb/admin/simular-validacion-llave</code>.</SoloQa>
                </p>
              )}

              {/* Historial de retiros */}
              {brebRetiros.length > 0 && (
                <>
                  <h4 style={{ margin: '1rem 0 0.3rem', fontSize: '0.88rem', color: '#2d3748' }}>Historial de retiros</h4>
                  <table className="breb-retiros-table">
                    <thead>
                      <tr>
                        <th>Ref</th>
                        <th>Valor</th>
                        <th>Estado</th>
                        <th>Llave</th>
                        <th>Fecha</th>
                      </tr>
                    </thead>
                    <tbody>
                      {brebRetiros.map(r => (
                        <tr key={r.idBrebRetiro}>
                          <td className="mono">{r.referenciaInterna}</td>
                          <td>{fmtMoney(r.valor)}</td>
                          <td><span className={`breb-badge breb-badge-${r.estado.toLowerCase().replace(/_/g, '-')}`}>{r.estado}</span></td>
                          <td>{r.keyValueMasked}</td>
                          <td>{fmtDate(r.fechaSolicitud)}</td>
                        </tr>
                      ))}
                    </tbody>
                  </table>
                </>
              )}
            </>
          )}
        </div>
      )}

      {/* ── RETIRAR A MI LLAVE BRE-B (REAL — dinero real) ─────────────────── */}
      {/* XPAY-375 — deliberadamente separado del tab 'banco' (simulado) de
          arriba: el usuario nunca debe confundir ambos flujos. Nada aquí se
          ejecuta salvo que el propio usuario dispare cada acción. */}
      {(tab === 'retirar-breb' || tab === 'banco') && <BrebEnviosConfiguracionAviso estado={nuevoBreb} />}
      {(tab === 'retirar-breb' || tab === 'banco') && (nuevoBreb.habilitado || recuperarNuevoBreb) && !legacyBreBForzado && user && <BrebEnviarLlave
        user={user} base="/api/breb/envios/usuarios" permitirNuevo={nuevoBreb.habilitado} saldoDisponible={cuenta?.saldoDisponible}
        actualizar={loadCuenta} onAbrirLegado={() => setLegacyBreBForzado(true)}
      />}
      {tab === 'retirar-breb' && (nuevoBreb.conocido && !nuevoBreb.habilitado && !recuperarNuevoBreb || legacyBreBForzado) && (
        <div className="breb-real-section">
          {brebErrorAviso}
          {!brebPreparada ? brebPreparacion : !brebLlave ? (
            // XPAY-392 — CTA hacia Perfil (antes dirigía al tab 'banco', que
            // ya no tiene entrada en la franja verde desde XPAY-390). Aplica
            // a cualquier tipo de llave: el backend resuelve ID, PHONE,
            // EMAIL, ALPHA y BCODE (PassportKeyType); antes solo BCODE.
            <div className="breb-no-key-card">
              <p className="breb-retiro-note">Primero registra tu llave Bre-B personal para retirar a tu banco.</p>
              <button
                type="button"
                className="btn-breb"
                onClick={() => navigate('/mi-wallet/perfil')}
              >
                Registrar mi llave en Perfil
              </button>
            </div>
          ) : (
            <>
              {/* Saldo de referencia — siempre desde `cuenta` (backend), nunca calculado aquí */}
              <div className="breb-real-saldo-row">
                <span>Saldo disponible</span>
                <strong>{cuenta ? fmtMoney(cuenta.saldoDisponible) : '—'}</strong>
              </div>
              {cuenta && cuenta.saldoRetenido > 0 && (
                <div className="breb-real-saldo-row">
                  <span>Saldo retenido</span>
                  <strong>{fmtMoney(cuenta.saldoRetenido)}</strong>
                </div>
              )}

              {/* Estado de la llave propia */}
              <div className="breb-status-card">
                <div className="breb-status-row">
                  <span className="breb-status-label">Mi llave:</span>
                  <span className="breb-key-masked">{brebLlave.keyType} · {brebLlave.keyValueMasked}</span>
                  <span className={`breb-badge breb-badge-${brebLlave.estado.toLowerCase().replace(/_/g, '-')}`}>
                    {brebLlave.estado.replace(/_/g, ' ')}
                  </span>
                </div>
                <div className="breb-real-verif-row">
                  {brebLlave.resolucionVerificadaPassport ? (
                    <span className="breb-msg-ok">Verificada realmente con Passport.</span>
                  ) : (
                    <span className="breb-real-verif-pendiente">Aún no verificada con Passport (esta sesión).</span>
                  )}
                </div>
              </div>

              {/* Verificar mi llave — única acción que llama a Passport real */}
              <form className="breb-form" onSubmit={(e) => void handleVerificarLlaveReal(e)}>
                <label>
                  Ingresa tu llave Bre-B para verificarla
                  <input
                    type="text"
                    value={realKeyValueInput}
                    onChange={e => setRealKeyValueInput(e.target.value)}
                    placeholder="Escríbela igual que al registrarla"
                    autoComplete="off"
                  />
                </label>
                  <button type="submit" className="btn-breb" disabled={realUncertain || realReintento && !realReverificar || realConfirmBusy || realResolveBusy || !realKeyValueInput.trim()}>
                  {realResolveBusy ? 'Verificando con Passport...' : 'Verificar mi llave'}
                </button>
                {realResolveMsg && (
                  <span className={realResolveMsg.ok ? 'breb-msg-ok' : 'breb-msg-err'}>{realResolveMsg.text}</span>
                )}
              </form>

              {/* Resultado sanitizado de la verificación — SOLO datos reales del backend */}
              {realResolveResult && (
                <div className="breb-real-destino-card" data-testid="breb-real-destino">
                  <h4>Cuenta asociada a tu llave Bre-B</h4>
                  <dl className="breb-real-destino-list">
                    <dt>Titular</dt><dd>{realResolveResult.titularNombreMasked}</dd>
                    {realResolveResult.entidadFinanciera && (
                      <><dt>Institución</dt><dd>{realResolveResult.entidadFinanciera}</dd></>
                    )}
                    {realResolveResult.tipoCuenta && (
                      <><dt>Tipo de cuenta</dt><dd>{realResolveResult.tipoCuenta}</dd></>
                    )}
                    {realResolveResult.cuentaMasked && (
                      <><dt>Cuenta</dt><dd>{realResolveResult.cuentaMasked}</dd></>
                    )}
                    {realResolveResult.vigenteHasta && (
                      <><dt>Verificación vigente hasta</dt><dd>{fmtDate(realResolveResult.vigenteHasta)}</dd></>
                    )}
                  </dl>
                </div>
              )}

              {/* Monto — sólo visible una vez que hay una verificación de esta sesión */}
              {realResolveResult && realStep === 'monto' && !realRetiroResult && !realUncertain && !realReintento && (
                <form className="breb-form" onSubmit={handleContinuarRetiroReal}>
                  <label>
                    Monto a retirar (COP)
                    <input
                      type="number"
                      min="1"
                      step="1"
                      value={realMonto}
                      onChange={e => { setRealMonto(e.target.value); setRealMontoErr(null); }}
                      placeholder="Ej: 5000"
                    />
                  </label>
                  {realMontoErr && <span className="breb-msg-err">{realMontoErr}</span>}
                  <button type="submit" className="btn-breb" disabled={!realMonto}>
                    Continuar
                  </button>
                </form>
              )}

              {/* Confirmación explícita — separada del ingreso de monto (FASE 4) */}
              {(realResolveResult || realReintento) && realStep === 'confirmar' && !realRetiroResult && !realUncertain && (
                <div className="breb-real-confirm-card" data-testid="breb-real-confirm">
                  <h4>Confirma tu retiro</h4>
                  <dl className="breb-real-destino-list">
                    <dt>Retiras</dt><dd>{fmtMoney(Number(realMonto))}</dd>
                    <dt>Desde</dt><dd>Wallet XPAY</dd>
                    <dt>Hacia</dt><dd>Mi llave Bre-B {brebLlave.keyValueMasked}</dd>
                    {realResolveResult?.cuentaMasked && (
                      <><dt>Cuenta destino</dt><dd>{realResolveResult.cuentaMasked}</dd></>
                    )}
                    {realResolveResult?.entidadFinanciera && (
                      <><dt>Institución</dt><dd>{realResolveResult.entidadFinanciera}</dd></>
                    )}
                  </dl>
                  <p className="breb-confirm-text">
                    Esta acción moverá dinero real desde la cuenta operativa de XPAY hacia tu llave Bre-B.
                  </p>
                  <label className="wallet-send-field">
                    <span className="wallet-send-field-label">PIN transaccional ({LONGITUD_PIN} dígitos)</span>
                    <input
                      type="password"
                      inputMode="numeric"
                      className="wallet-send-input"
                      value={realPin}
                      onChange={e => setRealPin(soloDigitosPin(e.target.value))}
                      placeholder="·····"
                      autoComplete="off"
                    />
                  </label>
                  <div className="breb-real-confirm-actions">
                    <button
                      type="button"
                      className="btn-breb btn-breb--financial"
                      disabled={realConfirmBusy || !esPinValido(realPin)}
                      onClick={() => void handleConfirmarRetiroReal()}
                    >
                      {realConfirmBusy ? 'Procesando...' : 'Confirmar retiro'}
                    </button>
                    <button
                      type="button"
                      className="wallet-send-link-btn"
                      disabled={realConfirmBusy || realReintento}
                      onClick={() => setRealStep('monto')}
                    >
                      ← Cambiar monto
                    </button>
                  </div>
                  {realConfirmMsg && !realConfirmMsg.ok && (
                    <span className="breb-msg-err">
                      {realConfirmMsg.text}
                      {realConfirmMsg.text.includes('vencida') || realConfirmMsg.text.includes('resolver la llave nuevamente') ? (
                        <>
                          {' '}
                          <br />
                          Necesitamos verificar nuevamente tu llave antes de continuar.
                        </>
                      ) : null}
                    </span>
                  )}
                </div>
              )}

              {/* XPAY-377 FASE 4/5 — estado INCIERTO tras timeout del cliente.
                  Nunca "falló", nunca "tuvo éxito" — mensaje textual exigido
                  por el ticket, más la vía de reconciliación segura. */}
              {realUncertain && (
                <div className="breb-real-result-card breb-real-result--desconocido" data-testid="breb-real-uncertain">
                  <h4>No pudimos confirmar todavía el resultado de tu retiro</h4>
                  <p className="breb-confirm-text">
                    No vuelvas a intentarlo como un retiro nuevo. Consulta su estado para continuar con seguridad.
                  </p>
                  <button
                    type="button"
                    className="btn-breb"
                    disabled={realCheckBusy}
                    onClick={() => void handleVerMisRetirosTrasIncertidumbre()}
                  >
                    {realCheckBusy ? 'Consultando...' : 'Ver mis retiros'}
                  </button>
                  {realCheckMsg && (
                    <span className={realCheckMsg.ok ? 'breb-msg-ok' : 'breb-msg-err'}>{realCheckMsg.text}</span>
                  )}
                  {realPuedeReintentar && !realNecesitaReverificar && <button type="button" className="btn-breb" onClick={() => {
                    try {
                      if (!user) return;
                      const pendiente = intencionPendiente(user, '/api/breb/retiros/real');
                      if (!pendiente) return;
                      setRealMonto(String(pendiente.importe)); setRealReintento(true);
                      setRealStep('confirmar'); setRealUncertain(false); setRealPuedeReintentar(false);
                    } catch (err) { setRealCheckMsg({ ok: false, text: (err as Error).message }); }
                  }}>Reintentar el mismo retiro</button>}
                  {realNecesitaReverificar && <button type="button" className="btn-breb" onClick={() => {
                    try {
                      if (!user) return;
                      const pendiente = intencionPendiente(user, '/api/breb/retiros/real');
                      if (!pendiente) return;
                      setRealMonto(String(pendiente.importe)); setRealReintento(true); setRealReverificar(true);
                      setRealResolveResult(null); setRealConfirmMsg(null); setRealStep('monto'); setRealUncertain(false);
                    } catch (err) { setRealCheckMsg({ ok: false, text: (err as Error).message }); }
                  }}>Volver a verificar mi llave</button>}
                  {brebRetiros.length > 0 && (
                    <ul className="breb-real-uncertain-list">
                      {brebRetiros.slice(0, 3).map(r => (
                        <li key={r.idBrebRetiro}>
                          {fmtMoney(r.valor)} · {r.estado.replace(/_/g, ' ')} · {fmtDate(r.fechaSolicitud)}
                          {r.paymentIdFingerprint && r.paymentIdFingerprint !== 'ABSENT' &&
                            clasificarRetiroRealEstado(r.estado) === 'transitorio' && (
                            <button
                              type="button"
                              className="wallet-send-link-btn"
                              disabled={realCheckBusy}
                              onClick={() => void handleConsultarEstadoRetiro(r.idBrebRetiro)}
                            >
                              Consultar estado
                            </button>
                          )}
                        </li>
                      ))}
                    </ul>
                  )}
                </div>
              )}

              {/* Resultado del retiro — SIEMPRE según el estado real devuelto por backend */}
              {realRetiroResult && (
                <div
                  className={`breb-real-result-card breb-real-result--${clasificarRetiroRealEstado(realRetiroResult.estado)}`}
                  data-testid="breb-real-result"
                >
                  <h4>{retiroRealMensaje(realRetiroResult.estado, realRetiroResult.motivoRechazo)}</h4>
                  <dl className="breb-real-destino-list">
                    <dt>Monto</dt><dd>{fmtMoney(realRetiroResult.valor)}</dd>
                    <dt>Estado</dt><dd>{realRetiroResult.estado.replace(/_/g, ' ')}</dd>
                    <dt>Fecha de solicitud</dt><dd>{fmtDate(realRetiroResult.fechaSolicitud)}</dd>
                  </dl>
                  {clasificarRetiroRealEstado(realRetiroResult.estado) === 'transitorio' && (
                    <>
                      <p className="breb-retiro-note">
                        Este retiro sigue en proceso.
                      </p>
                      <button
                        type="button"
                        className="btn-breb"
                        disabled={realCheckBusy}
                        onClick={() => void handleConsultarEstadoRetiro(realRetiroResult.idBrebRetiro)}
                      >
                        {realCheckBusy ? 'Consultando...' : 'Consultar estado'}
                      </button>
                      {realCheckMsg && (
                        <span className={realCheckMsg.ok ? 'breb-msg-ok' : 'breb-msg-err'}>{realCheckMsg.text}</span>
                      )}
                    </>
                  )}
                  <button type="button" className="wallet-send-link-btn" disabled={!['LIQUIDADO', 'RECHAZADO', 'ERROR'].includes(realRetiroResult.estado)} onClick={resetRetiroRealFlow}>
                    Hacer otro retiro
                  </button>
                </div>
              )}
            </>
          )}
        </div>
      )}

      <SoloQa>
        <p className="user-wallet-footer">
          Ambiente QA/Demo · saldos y transacciones ficticios · sin dinero real · sin producción
        </p>
      </SoloQa>

      {/* ── New movement toast ─────────────────────────────────────────────── */}
      {newMovMsg && (
        <div className="wallet-toast" role="alert">
          <span>{newMovMsg}</span>
          <button
            className="wallet-toast-close"
            onClick={() => setNewMovMsg(null)}
            aria-label="Cerrar"
          >
            ✕
          </button>
        </div>
      )}
    </div>
  );
}
