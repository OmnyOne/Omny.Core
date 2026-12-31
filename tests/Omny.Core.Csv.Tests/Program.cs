using System.Text;
using Omny.Core.Csv;

string?[] difficult = ["plain", "comma, inside", "quote \" inside", "line\r\nbreak", null];
var text = new StringBuilder("\uFEFF");
CsvText.AppendRow(text, "A", "B", "C", "D", "E");
CsvText.AppendRow(text, difficult);
var rows = CsvText.ReadRows(text.ToString());
Check(rows.Count == 2 && rows[0][0] == "A", "The byte order mark became part of the first header.");
Check(rows[1].SequenceEqual(difficult.Select(value => value ?? "")), "Written values did not survive a round trip.");
Console.WriteLine("PASS quoted values round trip");

var records = CsvText.ReadRecords("E-mail, Name \r\n\r\na@example.test , Ada\n b@example.test",
    header => header.Trim().Replace("-", "").ToLowerInvariant());
Check(records.Count == 2 && records[0]["email"] == "a@example.test" && records[0]["NAME"] == "Ada" && records[1]["name"] == "",
    "Records do not use canonical headers, trimmed values, and empty missing values.");
Check(CsvText.ReadRecords("\r\n").Count == 0, "Blank text produced a record.");
Console.WriteLine("PASS records by header");

foreach (var malformed in new[] { "a,b\n\"open", "a,b\n\"x\"y,z", "a,A\n1,2", "a,\n1,2", "a\n1,2" })
    try
    {
        CsvText.ReadRecords(malformed);
        throw new InvalidOperationException($"Malformed text was accepted: {malformed}");
    }
    catch (FormatException) { }
Console.WriteLine("PASS malformed text is rejected");

static void Check(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
