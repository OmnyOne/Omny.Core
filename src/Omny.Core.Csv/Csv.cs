using System.Text;

namespace Omny.Core.Csv;

/// <summary>Reads and writes comma-separated text with quoted fields, as spreadsheets produce it.</summary>
public static class CsvText
{
    /// <summary>Reads the non-empty rows. Malformed quoting throws <see cref="FormatException"/>.</summary>
    public static List<List<string>> ReadRows(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var quoteClosed = false;
        for (var index = text.StartsWith('\uFEFF') ? 1 : 0; index < text.Length; index++)
        {
            var character = text[index];
            if (quoted)
            {
                if (character == '"' && index + 1 < text.Length && text[index + 1] == '"') { field.Append('"'); index++; }
                else if (character == '"') { quoted = false; quoteClosed = true; }
                else field.Append(character);
                continue;
            }
            if (character == '"' && field.Length == 0 && !quoteClosed) { quoted = true; continue; }
            if (character == ',') { row.Add(field.ToString()); field.Clear(); quoteClosed = false; continue; }
            if (character is '\r' or '\n')
            {
                if (character == '\r' && index + 1 < text.Length && text[index + 1] == '\n') index++;
                EndRow();
                continue;
            }
            if (quoteClosed && !char.IsWhiteSpace(character)) throw new FormatException("The CSV contains characters after a quoted field.");
            if (!quoteClosed) field.Append(character);
        }
        if (quoted) throw new FormatException("The CSV contains an unterminated quoted field.");
        EndRow();
        return rows;

        void EndRow()
        {
            row.Add(field.ToString());
            field.Clear();
            quoteClosed = false;
            if (row.Any(value => value.Length > 0)) rows.Add(row);
            row = [];
        }
    }

    /// <summary>
    /// Reads rows keyed by their header, with trimmed values and an empty string for each missing one.
    /// <paramref name="canonicalHeader"/> maps the spellings that an application accepts to its own names.
    /// </summary>
    public static List<Dictionary<string, string>> ReadRecords(string text, Func<string, string>? canonicalHeader = null)
    {
        var rows = ReadRows(text);
        if (rows.Count == 0) return [];
        var headers = rows[0].Select(header => canonicalHeader?.Invoke(header) ?? header.Trim()).ToArray();
        if (headers.Any(string.IsNullOrEmpty) || headers.Length != headers.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new FormatException("CSV headers must be non-empty and unique.");

        var records = new List<Dictionary<string, string>>();
        foreach (var values in rows.Skip(1))
        {
            if (values.Count > headers.Length) throw new FormatException($"CSV row {records.Count + 2} contains more values than headers.");
            var record = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < headers.Length; index++)
                record[headers[index]] = index < values.Count ? values[index].Trim() : string.Empty;
            records.Add(record);
        }
        return records;
    }

    public static void AppendRow(StringBuilder builder, params string?[] values) =>
        builder.AppendLine(string.Join(',', values.Select(Escape)));

    private static string Escape(string? value)
    {
        value ??= string.Empty;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? $"\"{value.Replace("\"", "\"\"")}\"" : value;
    }
}
