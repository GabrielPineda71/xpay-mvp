using System.Data;
using System.Data.Common;

namespace Xpay.Api.Services;

// This is a conservative sum of known protected obligations at the caller's
// operational-account cut. It does not certify reconciliation, identify own
// funds, assign a budget or treat either bank ledger control as a funding source.
public static class TesoreriaObligacionesConsulta
{
    private const int MaxFilas = 128;
    private const long MaxItems = 1_000_000_000_000;
    private const decimal MaxImporte = 1_000_000_000_000_000m;
    private const string ErrorCobertura = "La cobertura de obligaciones no está completa. Conserva la reserva y vuelve a consultar.";
    private static readonly string[] Obligatorias =
    [
        "UNIT_SCOPE", "ALERT_WALLET_MISSING_BALANCE", "ALERT_WALLET_NEGATIVE_BALANCE",
        "ALERT_WALLET_NONSTANDARD_COMPONENTS", "ALERT_WALLET_UNKNOWN_CLASS", "ALERT_WALLET_DUPLICATE_BALANCE",
        "ALERT_PERSONA_MULTIPLE_WALLETS", "ALERT_COMERCIO_MULTIPLE_WALLETS", "BREB_CREATED_NO_ADDITIONAL_HOLD",
        "BREB_HELD_PENDING_IN_WALLET", "BREB_HELD_SENT_ID_IN_WALLET", "BREB_HELD_SENT_NOID_IN_WALLET",
        "ALERT_BREB_HELD_SHORTFALL", "ALERT_BREB_HELD_EXCESS", "BREB_LEGACY_CONFIRMED_EXTRA",
        "ALERT_BREB_UNKNOWN_STATE", "ALERT_BREB_DUPLICATE_PAYMENT", "ALERT_BREB_DUPLICATE_RESOLUTION", "ALERT_BREB_NON_COP",
        "MERCHANT_WITHDRAWAL_PENDING_EXTRA", "ALERT_MERCHANT_WITHDRAWAL_UNKNOWN_STATE", "QR_CONTINGENCY_EXTRA",
        "ALERT_QR_INCONSISTENT", "LEDGER_BANK_REAL_CONTROL", "LEDGER_BANK_LEGACY_CONTROL", "ALERT_LEDGER_BANK_UNKNOWN_NATURE",
        "INBOUND_SETTLED_UNAPPLIED_KNOWN", "INBOUND_SETTLED_UNAPPLIED_UNKNOWN", "INBOUND_PENDING_EVIDENCE",
        "INBOUND_ACCOUNT_UNRESOLVED", "INBOUND_APPLIED_CONFLICT", "INBOUND_ACCOUNT_SCOPE_INVALID",
        "TAX_PENDING", "TESORERIA_ACTIVE_GROSS", "TESORERIA_WITHHOLDING"
    ];
    private static readonly HashSet<string> Nombres = new(Obligatorias.Append("WALLETS"), StringComparer.Ordinal);
    private static readonly HashSet<string> Adicionales = new(StringComparer.Ordinal)
    {
        "BREB_LEGACY_CONFIRMED_EXTRA", "MERCHANT_WITHDRAWAL_PENDING_EXTRA", "QR_CONTINGENCY_EXTRA",
        "INBOUND_SETTLED_UNAPPLIED_KNOWN", "TAX_PENDING", "TESORERIA_ACTIVE_GROSS", "TESORERIA_WITHHOLDING"
    };
    private static readonly HashSet<string> InboundBloqueantes = new(StringComparer.Ordinal)
    {
        "INBOUND_SETTLED_UNAPPLIED_UNKNOWN", "INBOUND_PENDING_EVIDENCE", "INBOUND_ACCOUNT_UNRESOLVED",
        "INBOUND_APPLIED_CONFLICT", "INBOUND_ACCOUNT_SCOPE_INVALID"
    };
    private static readonly HashSet<string> TiposWallet = new(StringComparer.Ordinal) { "PERSONA", "COMERCIO", "EMPRESA" };
    private static readonly HashSet<string> EstadosWallet = new(StringComparer.Ordinal) { "ACTIVA", "INACTIVA", "BLOQUEADA", "CERRADA" };
    private static readonly string[] Columnas = ["bucket", "wallet_type", "wallet_status", "items", "available", "held", "amount", "first_utc", "last_utc"];
    private static readonly Type[] TiposColumnas = [typeof(string), typeof(string), typeof(string), typeof(long), typeof(decimal), typeof(decimal), typeof(decimal), typeof(DateTime), typeof(DateTime)];
    private static readonly Lazy<string> Consulta = new(LeerConsulta);
    internal static IReadOnlyList<string> CategoriasObligatorias => Obligatorias;
    internal sealed record Fila(string Bucket, string? WalletType, string? WalletStatus, long Items,
        decimal? Available, decimal? Held, decimal? Amount, DateTime? FirstUtc = null, DateTime? LastUtc = null);

    // The caller supplies the already opened connection and its shared-lock
    // transaction. No connection, transaction, retry or bank request is created.
    public static async Task<decimal> ObtenerAsync(DbConnection connection, DbTransaction? transaction,
        string ambiente, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (connection.State != ConnectionState.Open || transaction is not null && !ReferenceEquals(transaction.Connection, connection)
            || ambiente is not ("SANDBOX" or "PRODUCCION")) throw Bloqueo();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandType = CommandType.Text;
        command.CommandText = Consulta.Value;
        command.CommandTimeout = 15;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@Ambiente"; parameter.DbType = DbType.String; parameter.Size = 20; parameter.Value = ambiente;
        command.Parameters.Add(parameter);
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        ValidarEsquema(reader);
        var filas = new List<Fila>();
        while (await reader.ReadAsync(ct))
        {
            if (filas.Count >= MaxFilas) throw Bloqueo();
            filas.Add(new Fila(reader.IsDBNull(0) ? "" : reader.GetString(0), Texto(reader, 1), Texto(reader, 2),
                reader.IsDBNull(3) ? -1 : reader.GetInt64(3), Importe(reader, 4), Importe(reader, 5), Importe(reader, 6),
                reader.IsDBNull(7) ? null : reader.GetDateTime(7), reader.IsDBNull(8) ? null : reader.GetDateTime(8)));
        }
        if (await reader.NextResultAsync(ct)) throw Bloqueo();
        return SumarConCoberturaConocida(filas);
    }

    internal static decimal SumarConCoberturaConocida(IReadOnlyCollection<Fila> filas)
    {
        if (filas is null || filas.Count is < 1 or > MaxFilas) throw Bloqueo();
        var presentes = new HashSet<(string, string?, string?)>();
        var metricas = new HashSet<string>(StringComparer.Ordinal);
        var total = 0m;
        foreach (var fila in filas)
        {
            if (fila is null || !Nombres.Contains(fila.Bucket) || fila.Items is < 0 or > MaxItems
                || !presentes.Add((fila.Bucket, fila.WalletType, fila.WalletStatus)) || fila.FirstUtc is not null || fila.LastUtc is not null)
                throw Bloqueo();
            if (fila.Bucket != "WALLETS" && (fila.WalletType is not null || fila.WalletStatus is not null || !metricas.Add(fila.Bucket))) throw Bloqueo();
            if (fila.Available is null || fila.Held is null || !Dinero(fila.Available.Value) || !Dinero(fila.Held.Value)) throw Bloqueo();
            if (fila.Bucket == "WALLETS")
            {
                if (fila.WalletType is null || !TiposWallet.Contains(fila.WalletType) || fila.WalletStatus is null || !EstadosWallet.Contains(fila.WalletStatus)
                    || fila.Items == 0 || fila.Amount is null || !Dinero(fila.Amount.Value)
                    || fila.Amount.Value != Sumar(fila.Available.Value, fila.Held.Value)) throw Bloqueo();
                total = Sumar(total, fila.Amount.Value);
                continue;
            }
            if (fila.Available != 0m || fila.Held != 0m) throw Bloqueo();
            if (fila.Bucket == "UNIT_SCOPE")
            {
                if (fila.Items != 1 || fila.Amount is not (null or 0m)) throw Bloqueo();
                continue;
            }
            if (fila.Bucket.StartsWith("ALERT_", StringComparison.Ordinal))
            {
                if (fila.Items != 0 || fila.Amount is not (null or 0m)) throw Bloqueo();
                continue;
            }
            if (InboundBloqueantes.Contains(fila.Bucket))
            {
                if (fila.Items != 0 || fila.Amount != 0m) throw Bloqueo();
                continue;
            }
            if (fila.Bucket is "LEDGER_BANK_REAL_CONTROL" or "LEDGER_BANK_LEGACY_CONTROL")
            {
                if (fila.Amount is null || !Dinero(fila.Amount.Value, firmado: true) || fila.Items == 0 && fila.Amount != 0m) throw Bloqueo();
                continue;
            }
            if (fila.Amount is null || !Dinero(fila.Amount.Value) || fila.Items == 0 && fila.Amount != 0m) throw Bloqueo();
            if (Adicionales.Contains(fila.Bucket)) total = Sumar(total, fila.Amount.Value);
            // *_IN_WALLET is already included in Wallet held balances; CREATED
            // is a non-monetary preparation. Neither creates another commitment.
        }
        if (Obligatorias.Any(nombre => !metricas.Contains(nombre))) throw Bloqueo();
        return total;
    }
    private static decimal Sumar(decimal a, decimal b)
    {
        try { return checked(a + b); } catch (OverflowException) { throw Bloqueo(); }
    }
    private static bool Dinero(decimal value, bool firmado = false) => value >= (firmado ? -MaxImporte : 0m)
        && value <= MaxImporte && decimal.Round(value, 2) == value;
    private static TesoreriaCoberturaDesconocidaException Bloqueo() => new(ErrorCobertura);
    private static string? Texto(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);
    private static decimal? Importe(DbDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetDecimal(column);
    private static void ValidarEsquema(DbDataReader reader)
    {
        if (reader.FieldCount != Columnas.Length) throw Bloqueo();
        for (var i = 0; i < Columnas.Length; ++i)
            if (reader.GetName(i) != Columnas[i] || reader.GetFieldType(i) != TiposColumnas[i]) throw Bloqueo();
    }
    private static string LeerConsulta()
    {
        using var stream = typeof(TesoreriaObligacionesConsulta).Assembly.GetManifestResourceStream("Xpay.Api.Services.Sql.TesoreriaObligaciones.sql");
        if (stream is null || stream.Length is <= 0 or > 65536) throw Bloqueo();
        using var reader = new StreamReader(stream);
        var sql = reader.ReadToEnd();
        if (!sql.Contains("@Ambiente", StringComparison.Ordinal)) throw Bloqueo();
        return sql;
    }
}

// A data-coverage failure, distinct from a SQL/network failure. Only this
// specific case may be resolved by the monetary transaction's complete final
// cut. SQL failures are never swallowed as an incomplete snapshot.
public sealed class TesoreriaCoberturaDesconocidaException(string message) : InvalidOperationException(message);
