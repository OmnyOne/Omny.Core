using Omny.Core.Tenancy;

namespace Omny.Core.Sql;

public sealed record SqlParameter(string Name, object? Value);
public sealed record SqlStatement(string Text, params SqlParameter[] Parameters);

public interface ISqlRow
{
    string GetString(int ordinal);
    long GetInt64(int ordinal);
    Guid GetGuid(int ordinal);
    bool GetBoolean(int ordinal);
}

public interface ISql
{
    ValueTask<int> ExecuteAsync(Tenant tenant, SqlStatement statement, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<T>> QueryAsync<T>(Tenant tenant, SqlStatement statement, Func<ISqlRow, T> map,
        CancellationToken cancellationToken = default);
}

public interface ITransactionalSql : ISql
{
    ValueTask InTransactionAsync(Tenant tenant, Func<ISql, CancellationToken, ValueTask> work,
        CancellationToken cancellationToken = default);
}
