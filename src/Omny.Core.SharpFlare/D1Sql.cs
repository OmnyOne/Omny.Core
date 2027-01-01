using System.Text.Json;
using Omny.Core.Sql;
using Omny.Core.Tenancy;
using global::SharpFlare.Bindings;

namespace Omny.Core.SharpFlare;

/// <summary>Runs positional SQLite statements against a D1 binding selected by the host.</summary>
public sealed class D1Sql(Func<Tenant, CfD1Database> databaseFor) : ISql
{
    public async ValueTask<int> ExecuteAsync(Tenant tenant, SqlStatement statement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = SqlTracing.Start("sqlite", statement);
        using var database = databaseFor(tenant);
        using var unbound = database.Prepare(statement.Text);
        using var bound = Bind(unbound, statement);
        var command = bound ?? unbound;
        var result = await command.RunAsync();
        if (!result.Success)
            throw new InvalidOperationException("D1 rejected the command.");
        return (int)(result.Meta?.Changes ?? 0);
    }

    public async ValueTask<IReadOnlyList<T>> QueryAsync<T>(Tenant tenant, SqlStatement statement,
        Func<ISqlRow, T> map, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var activity = SqlTracing.Start("sqlite", statement);
        using var database = databaseFor(tenant);
        using var unbound = database.Prepare(statement.Text);
        using var bound = Bind(unbound, statement);
        var command = bound ?? unbound;
        using var json = JsonDocument.Parse(await command.RawJsonAsync());
        var rows = new List<T>();
        foreach (var record in json.RootElement.EnumerateArray())
            rows.Add(map(new Row(record)));
        activity.SetReturnedRows(rows.Count);
        return rows;
    }

    public async ValueTask ExecuteBatchAsync(Tenant tenant, SqlStatement[] statements, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var database = databaseFor(tenant);
        var commands = new CfD1PreparedStatement[statements.Length];
        var unbound = new CfD1PreparedStatement[statements.Length];
        try
        {
            for (var i = 0; i < statements.Length; i++)
            {
                unbound[i] = database.Prepare(statements[i].Text);
                commands[i] = Bind(unbound[i], statements[i]) ?? unbound[i];
            }
            var result = await database.BatchAsync(commands);
            foreach (var entry in result)
                if (!entry.Success)
                    throw new InvalidOperationException("D1 rejected the transaction.");
        }
        finally
        {
            for (var i = 0; i < statements.Length; i++)
            {
                if (!ReferenceEquals(commands[i], unbound[i]))
                    commands[i]?.Dispose();
                unbound[i]?.Dispose();
            }
        }
    }

    private static CfD1PreparedStatement? Bind(CfD1PreparedStatement command, SqlStatement statement)
    {
        if (statement.Parameters.Length == 0)
            return null;

        var values = new object?[statement.Parameters.Length];
        for (var i = 0; i < values.Length; i++)
            values[i] = statement.Parameters[i].Value;

        return command.Bind(values);
    }

    private sealed class Row(JsonElement values) : ISqlRow
    {
        public string GetString(int ordinal) => values[ordinal].GetString()
            ?? throw new InvalidOperationException("D1 returned a null string.");
        public long GetInt64(int ordinal) => values[ordinal].GetInt64();
        public Guid GetGuid(int ordinal) => values[ordinal].ValueKind == JsonValueKind.String
            && Guid.TryParse(values[ordinal].GetString(), out var value)
                ? value
                : throw new InvalidOperationException("D1 returned a value that is not a UUID string.");
        public bool GetBoolean(int ordinal) => values[ordinal].ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when values[ordinal].TryGetInt64(out var value) && value is 0 or 1 => value == 1,
            JsonValueKind.String when bool.TryParse(values[ordinal].GetString(), out var value) => value,
            JsonValueKind.String when values[ordinal].GetString() == "0" => false,
            JsonValueKind.String when values[ordinal].GetString() == "1" => true,
            _ => throw new InvalidOperationException("D1 returned a value that is not a boolean.")
        };
    }
}
