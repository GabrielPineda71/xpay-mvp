using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Integrations.Passport;
using Xpay.Api.Common;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

// Exercises the real barrier, command routing and snapshot parser with an ADO
// fake. These tests do not replace SQL Server lock/race tests.
public sealed class TesoreriaTransaccionControlTests
{
    private const string Account = "10000000-0000-4000-8000-000000000001";
    private const string Customer = "20000000-0000-4000-8000-000000000001";
    private static (TesoreriaTransaccionControl Control, ConfigurationManager Config, Bank Client) Create(bool enabled = true)
    {
        var config = new ConfigurationManager
        {
            [TesoreriaCoberturaService.ClaveCobertura] = enabled ? "true" : "false",
            [PassportOptions.EnvOperationalAccountId] = Account,
            [PassportOptions.EnvOperationalCustomerId] = Customer,
            [PassportOptions.EnvBaseUrl] = "https://api.paas.sandbox.co.passportfintech.com/"
        };
        var bank = new Bank(); return (new(config, bank), config, bank);
    }
    private static DbCommand Write(Connection connection, Transaction? transaction, string table = "wallet_saldos")
    {
        var cmd = connection.CreateCommand(); cmd.Transaction = transaction;
        cmd.CommandText = $"UPDATE [dbo].[{table}] SET value=@value"; return cmd;
    }

    [Fact]
    public async Task Feature_closed_leaves_existing_flow_without_database_or_bank_queries()
    {
        var (control, _, bank) = Create(false); using var c = new Connection(); using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default);
        await control.AntesComandoAsync(Write(c, null), default);
        await control.ConfirmarAsync(tx, default);
        Assert.Equal(0, c.Locks + c.Cuts + c.Generations); Assert.Equal(0, bank.Reads);
    }

    [Fact]
    public async Task Source_or_money_write_without_protected_transaction_is_rejected()
    {
        var (control, _, bank) = Create(); using var c = new Connection();
        foreach (var table in new[] { "wallet_saldos", "passport_webhook_events", "wallet_recargas_breb_inbox", "cuentas_operativas" })
            await Assert.ThrowsAsync<InvalidOperationException>(() => control.AntesComandoAsync(Write(c, null, table), default));
        Assert.Equal(0, c.Cuts); Assert.Equal(0, bank.Reads);
    }

    [Theory]
    [InlineData("wallet_recargas_breb_inbox")]
    [InlineData("passport_webhook_events")]
    [InlineData("passport_inbound_asignaciones")]
    [InlineData("comercio_pasarela_pagos")]
    [InlineData("wallet_recargas_breb")]
    [InlineData("libranza_lotes_recaudo")]
    public async Task Unknown_evidence_is_kept_under_exclusion_and_advances_generation_without_authorizing_money(string table)
    {
        var (control, _, bank) = Create(); using var c = new Connection { Unknown = true }; using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default);
        await control.AntesComandoAsync(Write(c, tx, table), default);
        await control.ConfirmarAsync(tx, default);
        Assert.Equal(1, c.Locks); Assert.Equal(1, c.Generations);
        Assert.Equal(0, c.Cuts); Assert.Equal(0, bank.Reads);
    }

    [Fact]
    public async Task Funded_receipt_is_applied_despite_an_unrelated_unknown_case_without_network_under_the_lock()
    {
        var (control, _, bank) = Create(); using var c = new Connection { Unknown = true, Obligations = 500m, Received = 20m }; using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default); await control.AntesComandoAsync(Write(c, tx), default);
        c.Obligations = 800m; c.Received = 320m;
        await control.ConfirmarAsync(tx, default);
        Assert.Equal(2, c.Cuts); Assert.Equal(0, bank.Reads); Assert.Equal(1, c.Generations);
    }

    [Fact]
    public async Task Unfunded_positive_liability_requires_an_outside_bank_admission_instead_of_fetching_under_the_lock()
    {
        var (control, _, bank) = Create(); using var c = new Connection { Unknown = true }; using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default); await control.AntesComandoAsync(Write(c, tx), default);
        c.Obligations = 0.01m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ConfirmarAsync(tx, default));
        Assert.Equal(0, c.Generations); Assert.Equal(0, bank.Reads);
    }

    [Fact]
    public async Task Treasury_admission_still_requires_complete_final_coverage()
    {
        var (control, _, bank) = Create(); using var c = new Connection { Unknown = true }; using var tx = new Transaction(c);
        using var admission = TesoreriaAdmisiones.Marcar(c, new(7, 1000m, Fingerprint.Compute(Account), "SANDBOX"));
        await control.IniciarAsync(c, tx, default); await control.AntesComandoAsync(Write(c, tx), default);
        c.Obligations = 800m;
        await Assert.ThrowsAsync<TesoreriaCoberturaDesconocidaException>(() => control.ConfirmarAsync(tx, default));
        Assert.Equal(0, bank.Reads); Assert.Equal(0, c.Generations);
    }

    [Fact]
    public async Task A_new_credit_cannot_consume_the_unspent_company_budget()
    {
        var (control, _, bank) = Create(); using var c = new Connection { Obligations = 500m, Unspent = 600m }; using var tx = new Transaction(c);
        using var admission = TesoreriaAdmisiones.Marcar(c, new(7, 1000m, Fingerprint.Compute(Account), "SANDBOX"));
        await control.IniciarAsync(c, tx, default); await control.AntesComandoAsync(Write(c, tx), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ConfirmarAsync(tx, default));
        Assert.Equal(0, bank.Reads); Assert.Equal(0, c.Generations);
    }

    [Fact]
    public async Task Internal_transfer_needs_no_bank_read_even_if_another_receipt_is_unknown()
    {
        var (control, _, bank) = Create(); using var c = new Connection { Obligations = 500m, Unknown = true }; using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default); await control.AntesComandoAsync(Write(c, tx), default);
        await control.ConfirmarAsync(tx, default);
        Assert.Equal(0, bank.Reads); Assert.Equal(1, c.Generations);
    }

    [Fact]
    public async Task A_stale_or_differently_bound_bank_cut_is_rejected_before_business_dml()
    {
        var (control, _, bank) = Create(); using var c = new Connection();
        using (var marker = TesoreriaAdmisiones.Marcar(c, new(6, 1000m, Fingerprint.Compute(Account), "SANDBOX")))
        using (var tx = new Transaction(c)) await Assert.ThrowsAsync<TesoreriaCorteCambiadoException>(() => control.IniciarAsync(c, tx, default));
        using (var marker = TesoreriaAdmisiones.Marcar(c, new(7, 1000m, "OTHER", "SANDBOX")))
        using (var tx = new Transaction(c)) await Assert.ThrowsAsync<TesoreriaCorteCambiadoException>(() => control.IniciarAsync(c, tx, default));
        Assert.Equal(0, c.Generations); Assert.Equal(0, bank.Reads);
    }

    [Fact]
    public async Task Read_only_transaction_does_not_change_the_financial_generation()
    {
        var (control, _, bank) = Create(); using var c = new Connection(); using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default); await control.ConfirmarAsync(tx, default);
        Assert.Equal(0, c.Generations); Assert.Equal(0, c.Cuts); Assert.Equal(0, bank.Reads);
    }

    [Fact]
    public async Task Persistent_latch_prevents_new_transactions_from_becoming_unprotected_when_flag_is_closed()
    {
        var (_, config, bank) = Create(false); var latch = new TesoreriaEnforcementLatch(); latch.Activar();
        var control = new TesoreriaTransaccionControl(config, bank, latch);
        using var c = new Connection(); using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default); await control.AntesComandoAsync(Write(c, tx), default); c.Obligations = 1m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ConfirmarAsync(tx, default));
        Assert.Equal(1, c.Locks); Assert.Equal(0, bank.Reads);
    }

    [Fact]
    public async Task Query_failure_is_not_swallowed_as_an_unknown_data_case()
    {
        var (control, _, bank) = Create(); using var c = new Connection { FailRead = true }; using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default);
        await Assert.ThrowsAsync<IOException>(() => control.AntesComandoAsync(Write(c, tx), default));
        Assert.Equal(0, bank.Reads); Assert.Equal(0, c.Generations);
    }

    [Fact]
    public async Task Protected_transaction_cannot_escape_guard_after_configuration_refresh()
    {
        var (control, config, bank) = Create(); using var c = new Connection(); using var tx = new Transaction(c);
        await control.IniciarAsync(c, tx, default); config[TesoreriaCoberturaService.ClaveCobertura] = "false";
        await control.AntesComandoAsync(Write(c, tx), default); c.Obligations = 1000.01m;
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.ConfirmarAsync(tx, default));
        Assert.Equal(0, bank.Reads); Assert.Equal(0, c.Generations);
    }

    [Theory]
    [InlineData("SELECT * FROM wallet_saldos", false, false)]
    [InlineData("UPDATE [w] SET [saldo_disponible]=@p FROM [wallet_saldos] AS [w]", true, true)]
    [InlineData("INSERT INTO dbo.passport_webhook_events(value) VALUES(@p)", true, false)]
    [InlineData("DELETE FROM [dbo].[tesoreria_reservas] WHERE id=@id", true, true)]
    [InlineData("MERGE dbo.cuentas_operativas AS t USING @s AS s ON 1=0 WHEN NOT MATCHED THEN INSERT(id) VALUES(s.id);", true, false)]
    [InlineData("UPDATE dbo.usuarios SET email=@email WHERE id_usuario=@id", false, false)]
    public void Classifies_all_coverage_sources_and_separates_evidence_from_money(string sql, bool protectedWrite, bool money)
    {
        Assert.Equal(protectedWrite, TesoreriaTransaccionControl.EsEscrituraFinanciera(sql));
        Assert.Equal(money, TesoreriaTransaccionControl.EsEscrituraMonetaria(sql));
    }

    private sealed class Bank : IPassportCustomerAccountClient
    {
        public int Reads;
        public Task<PassportAccountResponse> RetrieveAccountAsync(string id, CancellationToken cancellationToken = default)
        {
            Reads++; Assert.Equal(Account, id);
            return Task.FromResult(new PassportAccountResponse { Id = Account, CustomerId = Customer, Status = "ACTIVE",
                AvailableBalance = new() { Value = 1000m, Currency = "COP" }, PendingBalance = new() { Value = 0m, Currency = "COP" } });
        }
        public Task<PassportCustomerResponse> LinkMerchantAsync(PassportLinkMerchantRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PassportCustomerResponse> RetrieveCustomerAsync(string id, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<PassportAccountResponse> LinkAccountAsync(PassportLinkAccountRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    private sealed class Connection : DbConnection
    {
        public bool Unknown, FailRead; public decimal Obligations, Received, Unspent; public int Cuts, Locks, Generations;
        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "ADO_TEST_ONLY"; public override string DataSource => "fake";
        public override string ServerVersion => "fake"; public override ConnectionState State => ConnectionState.Open;
        public override void Open() { } public override void Close() { } public override void ChangeDatabase(string name) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new Transaction(this);
        protected override DbCommand CreateDbCommand() => new Command(this);
        internal DbDataReader Exposure()
        {
            Cuts++; if (FailRead) throw new IOException("Synthetic database read failure.");
            var table = new DataTable(); table.Columns.Add("scope_count", typeof(int)); table.Columns.Add("exposure", typeof(decimal));
            table.Columns.Add("authenticated_applied", typeof(decimal)); table.Columns.Add("duplicate_receipts", typeof(long)); table.Columns.Add("invalid_budget", typeof(long));
            table.Rows.Add(1, Obligations, Received, 0L, 0L); return table.CreateDataReader();
        }
        internal DbDataReader Cut()
        {
            Cuts++; if (FailRead) throw new IOException("Synthetic database read failure.");
            var table = new DataTable();
            foreach (var col in new[] { ("bucket", typeof(string)), ("wallet_type", typeof(string)), ("wallet_status", typeof(string)),
                ("items", typeof(long)), ("available", typeof(decimal)), ("held", typeof(decimal)), ("amount", typeof(decimal)),
                ("first_utc", typeof(DateTime)), ("last_utc", typeof(DateTime)) }) table.Columns.Add(col.Item1, col.Item2);
            foreach (var name in TesoreriaObligacionesConsulta.CategoriasObligatorias)
            {
                var unknown = Unknown && name == "INBOUND_SETTLED_UNAPPLIED_UNKNOWN";
                table.Rows.Add(name, DBNull.Value, DBNull.Value, name == "UNIT_SCOPE" || unknown ? 1L : 0L,
                    0m, 0m, unknown ? DBNull.Value : 0m, DBNull.Value, DBNull.Value);
            }
            if (Obligations != 0) table.Rows.Add("WALLETS", "PERSONA", "ACTIVA", 1L, Obligations, 0m, Obligations, DBNull.Value, DBNull.Value);
            return table.CreateDataReader();
        }
    }
    private sealed class Transaction(Connection connection) : DbTransaction
    {
        protected override DbConnection DbConnection => connection;
        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;
        public override void Commit() { } public override void Rollback() { }
    }
    private sealed class Command(Connection connection) : DbCommand
    {
        private readonly SqlCommand parameters = new();
        [AllowNull] public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; } public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; } public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => parameters.Parameters;
        public override void Cancel() { } public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SqlParameter();
        public override object? ExecuteScalar()
        {
            if (CommandText.Contains("sp_getapplock", StringComparison.Ordinal)) { connection.Locks++; return 0; }
            if (CommandText.StartsWith("SELECT version", StringComparison.Ordinal)) return 7L;
            if (CommandText.StartsWith("SELECT COALESCE(SUM(x.amount)", StringComparison.Ordinal)) return connection.Unspent;
            throw new NotSupportedException(CommandText);
        }
        public override int ExecuteNonQuery()
        {
            if (CommandText.StartsWith("UPDATE dbo.tesoreria_control_cuenta", StringComparison.Ordinal)) { connection.Generations++; return 1; }
            throw new NotSupportedException(CommandText);
        }
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => CommandText.Contains("Delta-only journal view", StringComparison.Ordinal) ? connection.Exposure() : connection.Cut();
    }
}
