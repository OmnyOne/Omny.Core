using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Npgsql;

namespace Omny.Core.Postgres;

public static class PostgresMigrationRunner
{
    public static async Task ApplyFromEnvironmentAsync(CancellationToken cancellationToken = default)
    {
        var database = Required("OMNY_DB_NAME");
        if (!Regex.IsMatch(database, @"\A[a-zA-Z_][a-zA-Z0-9_]{0,62}\z"))
            throw new InvalidOperationException("OMNY_DB_NAME must be a PostgreSQL identifier of at most 63 ASCII characters.");
        var scriptDirectories = Required("OMNY_DB_SCRIPTS").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var scripts = ResolveMigrationFiles(scriptDirectories,
            Environment.GetEnvironmentVariable("OMNY_DB_MIGRATIONS"));
        if (scripts.Length == 0)
            throw new InvalidOperationException("At least one SQL migration is required.");

        var admin = Environment.GetEnvironmentVariable("OMNY_POSTGRES_ADMIN");
        var connectionString = admin ?? Environment.GetEnvironmentVariable("OMNY_MIGRATION_DATABASE") ?? Required("OMNY_DATABASE");
        await ApplyAsync(database, scripts, connectionString, admin, cancellationToken);
    }

    public static async Task ApplyIfConfiguredAsync(CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OMNY_DB_SCRIPTS")))
            await ApplyFromEnvironmentAsync(cancellationToken);
    }

    public static string[] ResolveMigrationFiles(IEnumerable<string> scriptDirectories, string? selection = null)
    {
        var files = scriptDirectories.SelectMany(directory => Directory.GetFiles(directory, "*.sql"))
            .Distinct(StringComparer.Ordinal).ToArray();
        var duplicates = files.GroupBy(path => Path.GetFileName(path)!, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).Order(StringComparer.Ordinal).ToArray();
        if (duplicates.Length > 0)
            throw new InvalidOperationException($"Migration filenames must be unique across script directories: {string.Join(", ", duplicates)}.");

        var ordered = files.OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal).ToArray();
        if (string.IsNullOrWhiteSpace(selection))
            return ordered;

        var available = ordered.ToDictionary(path => Path.GetFileName(path)!, StringComparer.Ordinal);
        var names = selection.Split(',', StringSplitOptions.TrimEntries);
        if (names.Any(string.IsNullOrWhiteSpace))
            throw new InvalidOperationException("OMNY_DB_MIGRATIONS cannot contain an empty filename.");
        if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
            throw new InvalidOperationException("OMNY_DB_MIGRATIONS contains duplicate filenames.");
        foreach (var name in names)
            if (!available.ContainsKey(name))
                throw new InvalidOperationException($"Unknown migration filename in OMNY_DB_MIGRATIONS: '{name}'.");
        return names.Order(StringComparer.Ordinal).Select(name => available[name]).ToArray();
    }

    public static async Task ApplyAsync(string database, IReadOnlyCollection<string> scripts, string connectionString,
        string? adminConnectionString = null, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(database, @"\A[a-zA-Z_][a-zA-Z0-9_]{0,62}\z"))
            throw new InvalidOperationException("The database name must be a PostgreSQL identifier of at most 63 ASCII characters.");
        if (scripts.Count == 0)
            throw new InvalidOperationException("At least one SQL migration is required.");

        var target = new NpgsqlConnectionStringBuilder(adminConnectionString ?? connectionString);
        if (adminConnectionString is not null)
        {
            await using var maintenance = new NpgsqlConnection(adminConnectionString);
            await maintenance.OpenAsync(cancellationToken);
            await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(1729851, hashtext(@name))", maintenance))
            {
                acquire.Parameters.AddWithValue("name", database);
                await acquire.ExecuteNonQueryAsync(cancellationToken);
            }
            await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", maintenance);
            exists.Parameters.AddWithValue("name", database);
            if (await exists.ExecuteScalarAsync(cancellationToken) is null)
            {
                await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", maintenance);
                await create.ExecuteNonQueryAsync(cancellationToken);
            }
            target.Database = database;
        }

        await using var connection = new NpgsqlConnection(target.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await ExecuteAsync("SELECT pg_advisory_xact_lock(1729852, 0)");
        await ExecuteAsync("""
            CREATE TABLE IF NOT EXISTS omny_migrations (
                name text PRIMARY KEY, checksum text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now()
            )
            """);
        foreach (var script in scripts)
        {
            var name = Path.GetFileName(script);
            var contents = await File.ReadAllBytesAsync(script, cancellationToken);
            var checksum = Convert.ToHexString(SHA256.HashData(contents));
            await using var applied = new NpgsqlCommand("SELECT checksum FROM omny_migrations WHERE name = @name", connection, transaction);
            applied.Parameters.AddWithValue("name", name);
            if (await applied.ExecuteScalarAsync(cancellationToken) is string existing)
            {
                if (existing != checksum)
                    throw new InvalidOperationException($"Applied migration {name} has changed.");
                continue;
            }

            using var reader = new StreamReader(new MemoryStream(contents));
            await ExecuteAsync(await reader.ReadToEndAsync(cancellationToken));
            await using var insert = new NpgsqlCommand(
                "INSERT INTO omny_migrations (name, checksum) VALUES (@name, @checksum)", connection, transaction);
            insert.Parameters.AddWithValue("name", name);
            insert.Parameters.AddWithValue("checksum", checksum);
            await insert.ExecuteNonQueryAsync(cancellationToken);
            Console.WriteLine($"Applied migration {name}");
        }
        await transaction.CommitAsync(cancellationToken);

        async Task ExecuteAsync(string sql)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static string Required(string name) => Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"{name} is required.");
}
