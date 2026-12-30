using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Npgsql;

var database = Required("OMNY_DB_NAME");
if (!Regex.IsMatch(database, @"\A[a-zA-Z_][a-zA-Z0-9_]{0,62}\z"))
    throw new InvalidOperationException("OMNY_DB_NAME must be a PostgreSQL identifier of at most 63 ASCII characters.");
var scriptDirectories = Required("OMNY_DB_SCRIPTS").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
var scripts = scriptDirectories.SelectMany(directory => Directory.GetFiles(directory, "*.sql"))
    .Distinct(StringComparer.Ordinal).OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal).ToArray();
if (Environment.GetEnvironmentVariable("OMNY_DB_MIGRATIONS") is { } selection)
{
    var available = scripts.ToDictionary(path => Path.GetFileName(path), StringComparer.Ordinal);
    var names = selection.Split(',', StringSplitOptions.TrimEntries);
    if (names.Distinct(StringComparer.Ordinal).Count() != names.Length)
        throw new InvalidOperationException("OMNY_DB_MIGRATIONS contains duplicate filenames.");
    foreach (var name in names)
        if (!available.ContainsKey(name))
            throw new InvalidOperationException($"Unknown migration filename in OMNY_DB_MIGRATIONS: '{name}'.");
    scripts = names.Order(StringComparer.Ordinal).Select(name => available[name]).ToArray();
}
if (scripts.Length == 0)
    throw new InvalidOperationException("At least one SQL migration is required.");

var admin = Environment.GetEnvironmentVariable("OMNY_POSTGRES_ADMIN");
var target = new NpgsqlConnectionStringBuilder(admin ?? Environment.GetEnvironmentVariable("OMNY_MIGRATION_DATABASE") ?? Required("OMNY_DATABASE"));
if (admin is not null)
{
    await using var maintenance = new NpgsqlConnection(admin);
    await maintenance.OpenAsync();
    await using (var acquire = new NpgsqlCommand("SELECT pg_advisory_lock(1729851, hashtext(@name))", maintenance))
    {
        acquire.Parameters.AddWithValue("name", database);
        await acquire.ExecuteNonQueryAsync();
    }
    await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", maintenance);
    exists.Parameters.AddWithValue("name", database);
    if (await exists.ExecuteScalarAsync() is null)
    {
        // The identifier was validated above. PostgreSQL cannot parameterize CREATE DATABASE.
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{database}\"", maintenance);
        await create.ExecuteNonQueryAsync();
    }
    target.Database = database;
}

await using var connection = new NpgsqlConnection(target.ConnectionString);
await connection.OpenAsync();
await using var transaction = await connection.BeginTransactionAsync();
await ExecuteAsync("SELECT pg_advisory_xact_lock(1729852, 0)");
await ExecuteAsync("""
    CREATE TABLE IF NOT EXISTS omny_migrations (
        name text PRIMARY KEY, checksum text NOT NULL, applied_at timestamptz NOT NULL DEFAULT now()
    )
    """);
foreach (var script in scripts)
{
    var name = Path.GetFileName(script);
    var contents = await File.ReadAllBytesAsync(script);
    var checksum = Convert.ToHexString(SHA256.HashData(contents));
    await using var applied = new NpgsqlCommand("SELECT checksum FROM omny_migrations WHERE name = @name", connection, transaction);
    applied.Parameters.AddWithValue("name", name);
    if (await applied.ExecuteScalarAsync() is string existing)
    {
        if (existing != checksum)
            throw new InvalidOperationException($"Applied migration {name} has changed.");
        continue;
    }

    using var reader = new StreamReader(new MemoryStream(contents));
    await ExecuteAsync(await reader.ReadToEndAsync());
    await using var insert = new NpgsqlCommand(
        "INSERT INTO omny_migrations (name, checksum) VALUES (@name, @checksum)", connection, transaction);
    insert.Parameters.AddWithValue("name", name);
    insert.Parameters.AddWithValue("checksum", checksum);
    await insert.ExecuteNonQueryAsync();
    Console.WriteLine($"Applied migration {name}");
}
await transaction.CommitAsync();

static string Required(string name) => Environment.GetEnvironmentVariable(name)
    ?? throw new InvalidOperationException($"{name} is required.");

async Task ExecuteAsync(string sql)
{
    await using var command = new NpgsqlCommand(sql, connection, transaction);
    await command.ExecuteNonQueryAsync();
}
