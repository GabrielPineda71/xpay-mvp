import type { ReactNode } from 'react';
import { WalletHero } from './WalletHero.tsx';
import { BottomNav, type WalletNavItem } from './BottomNav.tsx';
import type { WalletPrimaryAction } from './UserPrimaryActions.tsx';
import '../../wallet-shell.css';

export type { WalletNavItem, WalletPrimaryAction };

interface WalletShellProps {
  children: ReactNode;
  userName?: string;
  activeNav?: WalletNavItem;
  onLogout: () => void;
  onAction: (action: WalletPrimaryAction) => void;
  onNavigate: (item: WalletNavItem) => void;
  onOpenProfileDetail?: () => void;
  preparando?: boolean;
  brebEnviosHabilitado?: boolean;
}

// Shell visual del usuario final. El icono superior navega directamente a
// Perfil; el cierre de sesión vive al final de esa página.
export function WalletShell({
  children,
  activeNav,
  onAction,
  onNavigate,
  onOpenProfileDetail,
  preparando = false,
  brebEnviosHabilitado = false,
}: WalletShellProps) {
  function openProfile() {
    if (onOpenProfileDetail) onOpenProfileDetail();
    else onNavigate('profile');
  }

  return (
    <div className="wallet-shell-v2">
      <WalletHero
        onOpenProfile={openProfile}
        onAction={onAction}
        mostrarAcciones={!preparando}
        brebEnviosHabilitado={brebEnviosHabilitado}
      />

      <div className="wallet-shell-content">
        {children}
      </div>

      <BottomNav activeItem={activeNav} onNavigate={onNavigate} soloPreparacion={preparando} />
    </div>
  );
}
