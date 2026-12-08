namespace Xpay.Api.Exceptions;

// Emitted only before reserving the NEW intent. It lets the POS stop retrying
// that intent while retaining the invoice and opening its original collection.
public sealed class PasarelaPedidoExistenteException(string message) : IdempotencyConflictException(message);
