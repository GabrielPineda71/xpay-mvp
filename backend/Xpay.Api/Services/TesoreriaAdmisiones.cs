using System.Data.Common;
using System.Runtime.CompilerServices;

namespace Xpay.Api.Services;

internal sealed record TesoreriaAdmision(long Version, decimal SaldoBancario, string AccountFingerprint, string Ambiente);

// A server-only admission exists only while the factory opens one transaction.
// It is neither HTTP input nor durable permission to send a payment.
internal static class TesoreriaAdmisiones
{
    private static readonly ConditionalWeakTable<DbConnection, TesoreriaAdmision> Pending = new();
    internal static TesoreriaAdmision? Obtener(DbConnection c) => Pending.TryGetValue(c, out var value) ? value : null;
    internal static IDisposable Marcar(DbConnection c, TesoreriaAdmision value)
    {
        if (Pending.TryGetValue(c, out _)) throw new InvalidOperationException("La cuenta ya tiene una comprobación pendiente.");
        Pending.Add(c, value); return new Release(c, value);
    }
    private sealed class Release(DbConnection c, TesoreriaAdmision value) : IDisposable
    {
        public void Dispose() { if (Pending.TryGetValue(c, out var current) && ReferenceEquals(current, value)) Pending.Remove(c); }
    }
}

internal sealed class TesoreriaCorteCambiadoException() : InvalidOperationException("La cuenta cambió durante la comprobación bancaria. Actualiza antes de confirmar.");
