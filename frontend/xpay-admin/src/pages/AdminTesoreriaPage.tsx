import { useEffect, useRef, useState, type FormEvent } from 'react';
import { useAuth } from '../auth/AuthContext.tsx';
import { useTesoreriaDisponible } from '../hooks/useTesoreriaDisponible.ts';
import { calcularGastoTesoreria, consultarCuentaTesoreria, MAX_LINEAS_TESORERIA, prepararLineasTesoreria, tieneAccesoTesoreria,
  type ActorTesoreria, type TesoreriaCalculo, type TesoreriaCuenta, type TesoreriaLineaFormulario } from '../api/tesoreria.ts';
import { fmtDate, fmtMoney } from '../utils.ts';
import './AdminTesoreriaPage.css';

const lineaVacia = (): TesoreriaLineaFormulario => ({ concepto: '', base: '', impuestos: '0', retenciones: '0' });
const dinero = (importe: number | null) => importe === null ? 'No informado' : `${fmtMoney(importe)} COP`;

export function AdminTesoreriaPage() {
  const { user } = useAuth();
  if (!tieneAccesoTesoreria(user)) return <p role="alert">No tienes acceso a esta sección.</p>;
  return <TesoreriaPreparacion key={`${user.idUsuario}:${user.token}`} actor={user} />;
}

function TesoreriaPreparacion({ actor }: { actor: ActorTesoreria }) {
  const { disponible, cargando, error } = useTesoreriaDisponible();
  if (cargando) return <p role="status">Consultando disponibilidad de Tesorería…</p>;
  if (!disponible) return <div className="tesoreria-page"><h1>Tesorería XPAY</h1>
    <p role={error ? 'alert' : 'status'}>{error || 'La preparación de gastos aún no está habilitada.'}</p></div>;
  return <TesoreriaFormulario actor={actor} />;
}

function TesoreriaFormulario({ actor }: { actor: ActorTesoreria }) {
  const [cuenta, setCuenta] = useState<TesoreriaCuenta | null>(null);
  const [consultando, setConsultando] = useState(false);
  const [errorCuenta, setErrorCuenta] = useState('');
  const [lineas, setLineas] = useState<TesoreriaLineaFormulario[]>([lineaVacia()]);
  const [calculo, setCalculo] = useState<TesoreriaCalculo | null>(null);
  const [calculando, setCalculando] = useState(false);
  const [errorCalculo, setErrorCalculo] = useState('');
  const activo = useRef(false), versionCuenta = useRef(0), versionCalculo = useRef(0);

  async function consultarCuenta() {
    const version = ++versionCuenta.current;
    setConsultando(true); setCuenta(null); setErrorCuenta('');
    try {
      const respuesta = await consultarCuentaTesoreria(actor);
      if (activo.current && version === versionCuenta.current) setCuenta(respuesta);
    } catch (error) {
      if (activo.current && version === versionCuenta.current)
        setErrorCuenta(error instanceof Error ? error.message : 'No pudimos consultar la información bancaria.');
    } finally { if (activo.current && version === versionCuenta.current) setConsultando(false); }
  }
  useEffect(() => {
    activo.current = true;
    void consultarCuenta();
    return () => { activo.current = false; ++versionCuenta.current; ++versionCalculo.current; };
    // El formulario se vuelve a montar al cambiar la identidad de sesión.
  }, []);

  function cambiar(nuevas: TesoreriaLineaFormulario[]) {
    ++versionCalculo.current;
    setLineas(nuevas); setCalculo(null); setCalculando(false); setErrorCalculo('');
  }
  function cambiarCampo(indice: number, campo: keyof TesoreriaLineaFormulario, valor: string) {
    cambiar(lineas.map((linea, i) => i === indice ? { ...linea, [campo]: valor } : linea));
  }
  async function calcular(evento: FormEvent) {
    evento.preventDefault();
    if (calculando) return;
    const version = ++versionCalculo.current;
    setCalculo(null); setErrorCalculo('');
    try {
      const preparadas = prepararLineasTesoreria(lineas);
      setCalculando(true);
      const respuesta = await calcularGastoTesoreria(actor, preparadas);
      if (activo.current && version === versionCalculo.current) setCalculo(respuesta);
    } catch (error) {
      if (activo.current && version === versionCalculo.current)
        setErrorCalculo(error instanceof Error ? error.message : 'No pudimos consultar el cálculo.');
    } finally { if (activo.current && version === versionCalculo.current) setCalculando(false); }
  }

  return <div className="tesoreria-page">
    <header className="tesoreria-header"><p className="tesoreria-eyebrow">Administración XPAY</p><h1>Tesorería XPAY</h1>
      <p>Prepara los conceptos de un gasto administrativo y revisa su cálculo en pesos colombianos.</p>
      <span className="tesoreria-badge">Preparación de gastos</span></header>

    <section className="tesoreria-card" aria-labelledby="tesoreria-cuenta">
      <div className="tesoreria-section-heading"><div><h2 id="tesoreria-cuenta">Cuenta operativa Coopcentral</h2>
        <p>Consulta informativa del saldo bancario.</p></div>
        <button type="button" className="tesoreria-secondary" onClick={() => void consultarCuenta()} disabled={consultando}>
          {consultando ? 'Consultando…' : 'Actualizar consulta'}</button></div>
      {errorCuenta && <p role="alert" className="tesoreria-error">{errorCuenta}</p>}
      {consultando && <p role="status">Consultando saldo bancario…</p>}
      {cuenta && <><dl className="tesoreria-metrics">
        <div><dt>Saldo disponible en banco</dt><dd>{dinero(cuenta.cuenta.saldoDisponible)}</dd></div>
        <div><dt>Saldo pendiente en banco</dt><dd>{dinero(cuenta.cuenta.saldoPendiente)}</dd></div>
        <div><dt>Estado bancario</dt><dd>{cuenta.cuenta.estado}</dd></div>
      </dl><p className="tesoreria-muted">Consulta: {cuenta.cuenta.consultadoEnUtc ? `${fmtDate(cuenta.cuenta.consultadoEnUtc)} (Colombia)` : 'Fecha no informada'}</p></>}
      <div className="tesoreria-pendiente" role="note"><strong>Fondos disponibles para gastos: Pendiente de conciliación</strong>
        <p>El saldo bancario no determina los fondos propios disponibles de XPAY. Los pagos están pendientes de conciliación y aún no están habilitados.</p></div>
    </section>

    <section className="tesoreria-card" aria-labelledby="tesoreria-preparar">
      <h2 id="tesoreria-preparar">Preparar gasto administrativo</h2>
      <p>Registra los importes de base, impuestos y retenciones de cada concepto. Los impuestos y las retenciones se ingresan como valores en COP.</p>
      <form noValidate onSubmit={evento => void calcular(evento)}>
        <div className="tesoreria-lineas">{lineas.map((linea, indice) => <fieldset key={indice} className="tesoreria-linea">
          <legend>Concepto {indice + 1}</legend><div className="tesoreria-linea-fields">
            <label className="tesoreria-concepto">Concepto {indice + 1}<input type="text" maxLength={200} value={linea.concepto}
              onChange={evento => cambiarCampo(indice, 'concepto', evento.target.value)} autoComplete="off" required /></label>
            <label>Base {indice + 1} (COP)<input type="text" inputMode="decimal" value={linea.base} maxLength={16}
              onChange={evento => cambiarCampo(indice, 'base', evento.target.value)} autoComplete="off" required /></label>
            <label>Impuestos {indice + 1} (COP)<input type="text" inputMode="decimal" value={linea.impuestos} maxLength={16}
              onChange={evento => cambiarCampo(indice, 'impuestos', evento.target.value)} autoComplete="off" required /></label>
            <label>Retenciones {indice + 1} (COP)<input type="text" inputMode="decimal" value={linea.retenciones} maxLength={16}
              onChange={evento => cambiarCampo(indice, 'retenciones', evento.target.value)} autoComplete="off" required /></label>
          </div><button type="button" className="tesoreria-secondary" disabled={lineas.length === 1}
            onClick={() => cambiar(lineas.filter((_, i) => i !== indice))}>Quitar concepto {indice + 1}</button>
        </fieldset>)}</div>
        <div className="tesoreria-actions"><button type="button" className="tesoreria-secondary" disabled={lineas.length >= MAX_LINEAS_TESORERIA}
          onClick={() => cambiar([...lineas, lineaVacia()])}>Agregar concepto</button>
          <button type="submit" className="tesoreria-primary" disabled={calculando}>{calculando ? 'Calculando…' : 'Calcular gasto'}</button></div>
        <p className="tesoreria-muted">Hasta 100 conceptos. Usa hasta dos decimales por importe. Este cálculo no guarda el gasto ni reserva fondos.</p>
        {errorCalculo && <p role="alert" className="tesoreria-error">{errorCalculo}</p>}
      </form>
    </section>

    {calculo && <section className="tesoreria-card tesoreria-resultado" aria-labelledby="tesoreria-calculo" aria-live="polite">
      <h2 id="tesoreria-calculo">Cálculo del gasto</h2>
      <div className="tesoreria-table-scroll"><table><caption>Importes calculados por concepto en COP</caption><thead><tr>
        <th scope="col">Concepto</th><th scope="col">Base</th><th scope="col">Impuestos</th><th scope="col">Retenciones</th><th scope="col">Bruto</th><th scope="col">Neto</th>
      </tr></thead><tbody>{calculo.lineas.map((linea, indice) => <tr key={indice}><th scope="row">{linea.concepto}</th>
        <td>{dinero(linea.base)}</td><td>{dinero(linea.impuestos)}</td><td>{dinero(linea.retenciones)}</td><td>{dinero(linea.bruto)}</td><td>{dinero(linea.neto)}</td>
      </tr>)}</tbody></table></div>
      <dl className="tesoreria-metrics tesoreria-totales">
        <div><dt>Total base</dt><dd>{dinero(calculo.totalBase)}</dd></div>
        <div><dt>Total impuestos</dt><dd>{dinero(calculo.totalImpuestos)}</dd></div>
        <div><dt>Total retenciones</dt><dd>{dinero(calculo.totalRetenciones)}</dd></div>
        <div className="tesoreria-total"><dt>Neto al proveedor</dt><dd>{dinero(calculo.netoProveedor)}</dd></div>
        <div className="tesoreria-total"><dt>Reserva bruta requerida</dt><dd>{dinero(calculo.reservaBruta)}</dd></div>
      </dl><p>La reserva bruta requerida incluye el neto al proveedor y las retenciones. Los fondos todavía no se han reservado.</p>
    </section>}
  </div>;
}
