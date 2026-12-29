using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Xpay.Api.Services;
using Xunit;

namespace Xpay.Api.Tests.Services;

public sealed class TesoreriaEnforcementLatchTests
{
    private static TesoreriaConexionInterceptor Guard(bool configured, TesoreriaEnforcementLatch latch) => new(
        new ConfigurationManager { [TesoreriaCoberturaService.ClaveCobertura] = configured ? "true" : "false" }, latch);

    [Fact]
    public async Task Never_enabled_installation_with_closed_flag_can_open_before_the_migration()
    {
        using var connection = new Connection(DBNull.Value, false); var latch = new TesoreriaEnforcementLatch();
        await Guard(false, latch).VerificarAsync(connection, default);
        Assert.False(latch.Active); Assert.Equal(2, connection.Commands.Count);
    }

    [Fact]
    public async Task Opening_with_enabled_flag_requires_the_persistent_migration()
    {
        using var connection = new Connection(DBNull.Value, false); var latch = new TesoreriaEnforcementLatch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard(true, latch).VerificarAsync(connection, default));
        Assert.False(latch.Active);
    }

    [Fact]
    public async Task Existing_table_with_missing_singleton_is_never_treated_as_closed()
    {
        using var connection = new Connection((object?)null); var latch = new TesoreriaEnforcementLatch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard(false, latch).VerificarAsync(connection, default));
        Assert.False(latch.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Persisted_active_state_protects_a_new_process_independent_of_the_current_flag(bool configured)
    {
        using var connection = new Connection(true); var latch = new TesoreriaEnforcementLatch();
        await Guard(configured, latch).VerificarAsync(connection, default);
        Assert.True(latch.Active); Assert.Single(connection.Commands);
    }

    [Fact]
    public async Task Existing_commitment_infers_and_persists_protection_even_after_a_flag_is_closed()
    {
        using var connection = new Connection(false, true, true); var latch = new TesoreriaEnforcementLatch();
        await Guard(false, latch).VerificarAsync(connection, default);
        Assert.True(latch.Active); Assert.Equal(3, connection.Commands.Count);
        Assert.Contains("fondos_asignados>0", connection.Commands[1]);
        Assert.Contains("tesoreria_reservas", connection.Commands[1]);
        Assert.Contains("tesoreria_retenciones", connection.Commands[1]);
        Assert.Contains("UPDATE dbo.tesoreria_enforcement", connection.Commands[2]);
    }

    [Fact]
    public async Task New_process_with_closed_flag_refuses_missing_latch_when_old_commitments_exist()
    {
        using var connection = new Connection(DBNull.Value, true); var latch = new TesoreriaEnforcementLatch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard(false, latch).VerificarAsync(connection, default));
        Assert.False(latch.Active); Assert.Equal(2, connection.Commands.Count);
        Assert.Contains("fondos_asignados>0", connection.Commands[1]);
    }

    [Fact]
    public async Task Unknown_old_commitment_query_is_never_assumed_to_mean_zero()
    {
        using var connection = new Connection(DBNull.Value, DBNull.Value); var latch = new TesoreriaEnforcementLatch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard(false, latch).VerificarAsync(connection, default));
        Assert.False(latch.Active);
    }

    [Fact]
    public async Task A_fresh_closed_installation_without_commitments_does_not_gain_spending_permission()
    {
        using var connection = new Connection(false, false); var latch = new TesoreriaEnforcementLatch();
        await Guard(false, latch).VerificarAsync(connection, default);
        Assert.False(latch.Active); Assert.Equal(2, connection.Commands.Count);
    }

    [Fact]
    public async Task Failed_persistence_does_not_activate_an_in_memory_only_guard()
    {
        using var connection = new Connection(false, false, false); var latch = new TesoreriaEnforcementLatch();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard(true, latch).VerificarAsync(connection, default));
        Assert.False(latch.Active);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Previously_active_process_refuses_a_missing_or_reset_persistent_guard(bool missingTable)
    {
        using var connection = missingTable ? new Connection(DBNull.Value, false) : new Connection(false, false);
        var latch = new TesoreriaEnforcementLatch(); latch.Activar();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Guard(false, latch).VerificarAsync(connection, default));
        Assert.True(latch.Active);
    }

    private sealed class Connection(params object?[] results) : DbConnection
    {
        public List<string> Commands { get; } = [];
        private readonly Queue<object?> values = new(results);
        [AllowNull] public override string ConnectionString { get; set; } = "";
        public override string Database => "ADO_SYNTHETIC_ONLY";
        public override string DataSource => "fake";
        public override string ServerVersion => "fake";
        public override ConnectionState State => ConnectionState.Open;
        public override void Open() { }
        public override void Close() { }
        public override void ChangeDatabase(string databaseName) => throw new NotSupportedException();
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
        protected override DbCommand CreateDbCommand() => new Command(this);
        public object? Next(string sql) { Commands.Add(sql); return values.Dequeue(); }
    }

    private sealed class Command(Connection connection) : DbCommand
    {
        private readonly SqlCommand parameters = new();
        [AllowNull] public override string CommandText { get; set; } = "";
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; } = connection;
        protected override DbTransaction? DbTransaction { get; set; }
        protected override DbParameterCollection DbParameterCollection => parameters.Parameters;
        public override void Cancel() { }
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new SqlParameter();
        public override object? ExecuteScalar() => connection.Next(CommandText);
        public override int ExecuteNonQuery() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }
}
