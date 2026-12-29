namespace Xpay.Api.Services;

// Server-only, short-lived authority. A declaration is not a reconciliation.
// Created only after a coherent live bank/liability cut inside the account lock.
internal sealed record TesoreriaAsignacionAutorizada(
    long IdUsuarioActor, long IdCuentaOperativa, decimal FondosAsignados,
    long VersionEsperada, long VersionCobertura)
{
    internal void Exigir(long actor, long cuenta, decimal fondos, long version)
    {
        if (actor <= 0 || cuenta <= 0 || VersionCobertura < 0
            || actor != IdUsuarioActor || cuenta != IdCuentaOperativa
            || fondos != FondosAsignados || version != VersionEsperada)
            throw new InvalidOperationException("La autorización de asignación ya no corresponde a esta operación.");
    }
}
