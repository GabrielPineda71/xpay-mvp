namespace Xpay.Api.Common;

// Only after a correct password and a currently valid, approved legacy business
// membership. Not a signal for unknown users or typed pending invitations.
public sealed class CorreoNegocioPendienteException : Exception
{
    public const string MensajePublico = "Confirma tu correo. Usa No recibiste el correo de verificación.";
    public CorreoNegocioPendienteException() : base(MensajePublico) { }
}
