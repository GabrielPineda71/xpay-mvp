import { useId } from 'react';

interface HeroBalanceCardProps {
  saldoFormateado: string;
  estado: string;
  saldoVisible: boolean;
  onToggleSaldo: () => void;
  onOpenMovimientos: () => void;
}

// Los importes proceden del estado de cuenta del servidor. Al ocultarlos,
// el valor se retira también del contenido y de los nombres accesibles.
export function HeroBalanceCard({ saldoFormateado, estado, saldoVisible, onToggleSaldo, onOpenMovimientos }: HeroBalanceCardProps) {
  const activa = estado === 'ACTIVA';
  const saldoDescriptionId = useId();
  return (
    <section className="wallet-balance-card" aria-label="Mi Wallet">
      <div className="wallet-balance-top">
        <div className="wallet-balance-heading">
          <span className="wallet-balance-title">Mi Wallet</span>
          <span className={`wallet-balance-badge${activa ? '' : ' wallet-balance-badge--alert'}`}>{estado}</span>
        </div>
        <button type="button" className="wallet-balance-eye" onClick={onToggleSaldo}
          aria-label={saldoVisible ? 'Ocultar saldo' : 'Mostrar saldo'} aria-pressed={!saldoVisible}>
          <svg width="22" height="22" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.8" strokeLinecap="round" strokeLinejoin="round" aria-hidden="true">
            <path d="M2 12s3.5-7 10-7 10 7 10 7-3.5 7-10 7S2 12 2 12Z" />
            <circle cx="12" cy="12" r="3" />
            {!saldoVisible && <path d="m3 3 18 18" />}
          </svg>
        </button>
      </div>
      <button type="button" className="wallet-balance-movements" onClick={onOpenMovimientos} aria-label="Ver movimientos" aria-describedby={saldoVisible ? saldoDescriptionId : undefined}>
        <span id={saldoDescriptionId} className="wallet-balance-value">{saldoVisible ? saldoFormateado : <span aria-label="Saldo oculto">••••••</span>}</span>
        <span className="wallet-balance-sublabel">Disponible</span>
      </button>
    </section>
  );
}
