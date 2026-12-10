import { describe, expect, it, vi } from 'vitest';
import { render, screen, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { WalletShell } from './WalletShell.tsx';
import { HeroBalanceCard } from './HeroBalanceCard.tsx';

describe('Navegación y privacidad de Wallet', () => {
  it('Perfil sólo está arriba y abre directamente el detalle, sin menú intermedio', async () => {
    const onProfile = vi.fn();
    render(<WalletShell onAction={vi.fn()} onNavigate={vi.fn()} onLogout={vi.fn()} onOpenProfileDetail={onProfile}>
      <p>Contenido de prueba</p>
    </WalletShell>);
    const nav = within(screen.getByRole('navigation', { name: 'Navegación principal' }));
    expect(nav.getAllByRole('button').map(b => b.getAttribute('aria-label'))).toEqual(['Mi Wallet', 'Movimientos', 'QR', 'Productos']);
    expect(nav.queryByRole('button', { name: /perfil/i })).not.toBeInTheDocument();
    await userEvent.click(screen.getByRole('button', { name: 'Abrir perfil' }));
    expect(onProfile).toHaveBeenCalledOnce();
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Mi perfil' })).not.toBeInTheDocument();
    expect(screen.queryByRole('button', { name: 'Cerrar sesión' })).not.toBeInTheDocument();
  });

  it('el acceso superior a Perfil sigue disponible durante la preparación de seguridad', async () => {
    const onProfile = vi.fn();
    render(<WalletShell preparando onAction={vi.fn()} onNavigate={vi.fn()} onLogout={vi.fn()} onOpenProfileDetail={onProfile}>
      <p>Preparar PIN</p>
    </WalletShell>);
    expect(screen.queryByRole('group', { name: 'Acciones principales' })).not.toBeInTheDocument();
    expect(within(screen.getByRole('navigation')).getAllByRole('button')).toHaveLength(1);
    await userEvent.click(screen.getByRole('button', { name: 'Abrir perfil' }));
    expect(onProfile).toHaveBeenCalledOnce();
  });

  it('el importe visible también está disponible como descripción accesible del saldo', () => {
    render(<HeroBalanceCard saldoFormateado="$ 738.419" estado="ACTIVA" saldoVisible
      onToggleSaldo={vi.fn()} onOpenMovimientos={vi.fn()} />);
    expect(screen.getByRole('button', { name: 'Ver movimientos' })).toHaveAccessibleDescription('$ 738.419');
  });

  it('el saldo oculto no queda en HTML ni nombres accesibles y puede abrir movimientos con teclado', async () => {
    const onOpen = vi.fn();
    const user = userEvent.setup();
    const { container } = render(<HeroBalanceCard saldoFormateado="$ 738.419" estado="ACTIVA" saldoVisible={false}
      onToggleSaldo={vi.fn()} onOpenMovimientos={onOpen} />);
    expect(container.innerHTML).not.toContain('738.419');
    expect(screen.getByRole('button', { name: 'Mostrar saldo' })).toBeEnabled();
    await user.tab();
    expect(screen.getByRole('button', { name: 'Mostrar saldo' })).toHaveFocus();
    await user.tab();
    expect(screen.getByRole('button', { name: 'Ver movimientos' })).toHaveFocus();
    await user.keyboard('{Enter}');
    expect(onOpen).toHaveBeenCalledOnce();
  });
});
