using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Omny.Core.Sql;

/// <summary>Spans for statements run through <see cref="ISql"/>, using the OpenTelemetry database attribute names.</summary>
public static class SqlTracing
{
    /// <summary>Outside the "Omny.*" pattern, so that a host can leave statements out and still collect its other spans.</summary>
    public const string ActivitySourceName = "OmnyCore.Sql";

    private const int MaxQueryText = 8_000;
    private static readonly ActivitySource Source = new(ActivitySourceName);
    private static readonly byte[] HashKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Starts a span for a statement. Returns null outside a trace, so that background polling does not start one each time.
    /// </summary>
    public static Activity? Start(string system, SqlStatement statement)
    {
        if (Activity.Current is null)
            return null;
        var activity = Source.StartActivity(system, ActivityKind.Client);
        if (activity is not { IsAllDataRequested: true })
            return activity;
        return activity.SetTag("db.system.name", system)
            // A multi-row statement can run to hundreds of kilobytes.
            .SetTag("db.query.text", statement.Text.Length <= MaxQueryText ? statement.Text : statement.Text[..MaxQueryText])
            .SetTag("omny.db.parameters_hash", Hash(statement.Parameters));
    }

    public static void SetReturnedRows(this Activity? activity, int rows) =>
        activity?.SetTag("db.response.returned_rows", rows);

    // Shows that a statement repeated with the same values without exporting them. The key never leaves the process.
    private static string Hash(SqlParameter[] parameters)
    {
        var text = new StringBuilder();
        foreach (var parameter in parameters)
        {
            text.Append(parameter.Name).Append('=');
            Append(text, parameter.Value);
            text.Append('\n');
        }
        return Convert.ToHexString(HMACSHA256.HashData(HashKey, Encoding.UTF8.GetBytes(text.ToString())).AsSpan(0, 8));
    }

    private static void Append(StringBuilder text, object? value)
    {
        if (value is IEnumerable items and not string)
        {
            foreach (var item in items)
            {
                Append(text, item);
                text.Append(',');
            }
            return;
        }
        text.Append(value is IFormattable formattable ? formattable.ToString(null, CultureInfo.InvariantCulture) : value);
    }
}
