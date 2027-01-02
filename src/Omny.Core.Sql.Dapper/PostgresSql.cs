using System.Data.Common;
using global::Dapper;
using Npgsql;
using Omny.Core.Tenancy;

namespace Omny.Core.Sql.Dapper;

/// <summary>Executes parameterized SQL with explicit row mapping for dynamic statements.</summary>
public sealed class PostgresSql(TenantDatabases databases) : ITransactionalSql
{
    public async ValueTask<int> ExecuteAsync(Tenant tenant, SqlStatement statement, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(tenant, cancellationToken);
        return await ExecuteAsync(connection, null, statement, cancellationToken);
    }

    public async ValueTask<IReadOnlyList<T>> QueryAsync<T>(Tenant tenant, SqlStatement statement,
        Func<ISqlRow, T> map, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(tenant, cancellationToken);
        return await QueryAsync(connection, null, statement, map, cancellationToken);
    }

    public async ValueTask InTransactionAsync(Tenant tenant, Func<ISql, CancellationToken, ValueTask> work,
        CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(tenant, cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await work(new Session(connection, transaction, tenant), cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static async ValueTask<int> ExecuteAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        SqlStatement statement, CancellationToken token)
    {
        using var activity = SqlTracing.Start("postgresql", statement);
        await using var command = CreateCommand(connection, transaction, statement);
        return await command.ExecuteNonQueryAsync(token);
    }

    private static async ValueTask<IReadOnlyList<T>> QueryAsync<T>(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        SqlStatement statement, Func<ISqlRow, T> map, CancellationToken token)
    {
        using var activity = SqlTracing.Start("postgresql", statement);
        await using var command = CreateCommand(connection, transaction, statement);
        await using var reader = await command.ExecuteReaderAsync(token);
        var result = new List<T>();
        var row = new Row(reader);
        while (await reader.ReadAsync(token))
            result.Add(map(row));
        activity.SetReturnedRows(result.Count);
        return result;
    }

    private sealed class Session(NpgsqlConnection connection, NpgsqlTransaction transaction, Tenant tenant) : ISql
    {
        public ValueTask<int> ExecuteAsync(Tenant target, SqlStatement statement, CancellationToken cancellationToken)
        {
            Check(target);
            return PostgresSql.ExecuteAsync(connection, transaction, statement, cancellationToken);
        }

        public ValueTask<IReadOnlyList<T>> QueryAsync<T>(Tenant target, SqlStatement statement, Func<ISqlRow, T> map,
            CancellationToken cancellationToken)
        {
            Check(target);
            return PostgresSql.QueryAsync(connection, transaction, statement, map, cancellationToken);
        }

        private void Check(Tenant target)
        {
            if (!string.Equals(target.Id, tenant.Id, StringComparison.Ordinal))
                throw new InvalidOperationException("The SQL transaction belongs to another tenant.");
        }
    }

    public async ValueTask CheckAsync(string readinessSql, CancellationToken cancellationToken)
    {
        // Keep this command on the explicit ADO path because the host owns its SQL.
        await using var connection = await OpenAsync(databases.Primary, cancellationToken);
        await using var command = new NpgsqlCommand(readinessSql, connection);
        await command.ExecuteScalarAsync(cancellationToken);
    }

    [DapperAot]
    public async ValueTask<bool> HasMigrationAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(databases.Primary, cancellationToken);
        var found = await connection.QuerySingleAsync<int>(
            "SELECT count(*)::int FROM omny_migrations WHERE name = @Name", new { Name = name });
        return found == 1;
    }

    private async ValueTask<NpgsqlConnection> OpenAsync(Tenant tenant, CancellationToken cancellationToken) =>
        await OpenAsync(await databases.ForAsync(tenant, cancellationToken), cancellationToken);

    private static async ValueTask<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static NpgsqlCommand CreateCommand(NpgsqlConnection connection, NpgsqlTransaction? transaction, SqlStatement statement)
    {
        var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = statement.Text;
        foreach (var parameter in statement.Parameters)
            command.Parameters.AddWithValue(parameter.Name, parameter.Value ?? DBNull.Value);
        return command;
    }

    private sealed class Row(DbDataReader reader) : ISqlRow
    {
        public string GetString(int ordinal) => reader.GetString(ordinal);
        public long GetInt64(int ordinal) => reader.GetInt64(ordinal);
        public Guid GetGuid(int ordinal) => reader.GetGuid(ordinal);
        public bool GetBoolean(int ordinal) => reader.GetBoolean(ordinal);
    }
}
