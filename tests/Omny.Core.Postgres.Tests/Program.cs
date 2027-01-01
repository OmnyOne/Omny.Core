using Omny.Core.Postgres;

var root = Path.Combine(Path.GetTempPath(), $"omny-postgres-tests-{Guid.NewGuid():N}");
var first = Path.Combine(root, "first");
var second = Path.Combine(root, "second");
Directory.CreateDirectory(first);
Directory.CreateDirectory(second);
try
{
    var firstMigration = Path.Combine(first, "001_platform.sql");
    var secondMigration = Path.Combine(second, "002_application.sql");
    await File.WriteAllTextAsync(firstMigration, "SELECT 1;");
    await File.WriteAllTextAsync(secondMigration, "SELECT 2;");

    var ordered = PostgresMigrationRunner.ResolveMigrationFiles([second, first]);
    Equal([firstMigration, secondMigration], ordered, "migration files are ordered by filename across directories");

    var selected = PostgresMigrationRunner.ResolveMigrationFiles([first, second], "002_application.sql");
    Equal([secondMigration], selected, "a migration selection resolves only the named script");

    Throws(() => PostgresMigrationRunner.ResolveMigrationFiles([first, second], "missing.sql"),
        "unknown migration names are rejected");
    Throws(() => PostgresMigrationRunner.ResolveMigrationFiles([first, second], "001_platform.sql,001_platform.sql"),
        "duplicate migration selections are rejected");
    Throws(() => PostgresMigrationRunner.ResolveMigrationFiles([first, second], "001_platform.sql,"),
        "empty migration selections are rejected");

    var collision = Path.Combine(second, "001_platform.sql");
    await File.WriteAllTextAsync(collision, "SELECT 3;");
    Throws(() => PostgresMigrationRunner.ResolveMigrationFiles([first, second]),
        "duplicate migration filenames across directories are rejected");

    Console.WriteLine("PASS migration discovery is ordered, explicitly selectable, and rejects ambiguous names");
}
finally
{
    Directory.Delete(root, recursive: true);
}

static void Equal(string[] expected, string[] actual, string name)
{
    if (!expected.SequenceEqual(actual, StringComparer.Ordinal))
        throw new InvalidOperationException($"FAIL {name}: expected [{string.Join(", ", expected)}], received [{string.Join(", ", actual)}].");
    Console.WriteLine($"PASS {name}");
}

static void Throws(Action action, string name)
{
    try
    {
        action();
    }
    catch (InvalidOperationException)
    {
        Console.WriteLine($"PASS {name}");
        return;
    }
    throw new InvalidOperationException($"FAIL {name}: expected InvalidOperationException.");
}
