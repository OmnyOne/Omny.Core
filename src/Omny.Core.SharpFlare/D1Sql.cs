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
        using var database = databaseFor(tenant);
        using var unbound = database.Prepare(statement.Text);
        using var bound = Bind(unbound, statement);
        var command = bound ?? unbound;
        using var json = JsonDocument.Parse(await command.RawJsonAsync());
        var rows = new List<T>();
        foreach (var record in json.RootElement.EnumerateArray())
            rows.Add(map(new Row(record)));
        return rows;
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
    }
}
