interface Props { estado: { conocido: boolean; error: boolean; reintentar: () => void }; }

// Un fallo de configuración no equivale a deshabilitación explícita y nunca
// debe volver a pedir la llave propia ni elegir un carril financiero distinto.
export function BrebEnviosConfiguracionAviso({ estado }: Props) {
  if (estado.conocido) return null;
  return <section role="status" aria-label="Configuración de envíos Bre-B">
    <p>{estado.error ? 'No pudimos consultar la disponibilidad de los envíos Bre-B.' : 'Consultando disponibilidad de envíos Bre-B…'}</p>
    {estado.error && <button type="button" onClick={estado.reintentar}>Consultar disponibilidad</button>}
  </section>;
}
