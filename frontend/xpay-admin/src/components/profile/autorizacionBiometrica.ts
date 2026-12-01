// El servidor valida la versión y la huella del documento aprobado. La UI
// solo permite abrir su PDF oficial, sin aceptar URLs enviadas arbitrariamente.
export function urlDocumentoAutorizacionBiometrica(value: string | undefined, version: string | undefined): string | null {
  try {
    const url = new URL(value ?? '');
    return url.protocol === 'https:' && !url.username && !url.password && !url.port
      && ['app.xpaycol.com', 'app-qa.xpaycol.com'].includes(url.hostname)
      && (version === '1.2' || version === '1.3') && url.pathname === `/legal/v${version}/autorizaciones.pdf`
      && !url.search && !url.hash ? url.href : null;
  } catch { return null; }
}
