using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Omny.Core.Events.Sqs;

public static class LambdaOutboxRecovery
{
    public const string Signal = "OMNY_OUTBOX_RECOVERY_REQUIRED";

    public static string Message(string sourceId, string reason) =>
        $"{Signal} source_id={sourceId} reason={reason}";

    public static async ValueTask<IReadOnlyCollection<string>> ReadSourceIdsAsync(string data, CancellationToken token)
    {
        using var compressed = new MemoryStream(Convert.FromBase64String(data));
        using var log = new GZipStream(compressed, CompressionMode.Decompress);
        var batch = await JsonSerializer.DeserializeAsync(log, RecoveryLogJson.Default.RecoveryLogBatch, token)
            ?? throw new JsonException("CloudWatch Logs subscription payload is empty.");
        if (batch.MessageType == "CONTROL_MESSAGE")
            return [];
        if (batch.MessageType != "DATA_MESSAGE")
            throw new JsonException("Unexpected CloudWatch Logs subscription message type.");

        var sources = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in batch.LogEvents ?? [])
        {
            var message = entry.Message.AsSpan().Trim();
            var marker = message.IndexOf($"{Signal} source_id=", StringComparison.Ordinal);
            var tokenStart = marker >= 0 ? marker + Signal.Length + " source_id=".Length : -1;
            if (tokenStart < 0 && message.StartsWith("REPORT RequestId:", StringComparison.Ordinal)
                && (message.Contains("Status: error", StringComparison.Ordinal)
                    || message.Contains("Status: timeout", StringComparison.Ordinal)))
                tokenStart = "REPORT RequestId:".Length;
            if (tokenStart < 0)
                continue;

            var value = message[tokenStart..].TrimStart();
            var end = value.IndexOfAny(' ', '\t', '\n');
            if (end >= 0)
                value = value[..end];

            // Keep the original spelling because it is the key written by the originating Lambda.
            if (Guid.TryParseExact(value, "D", out _))
                sources.Add(value.ToString());
        }
        return sources;
    }
}

internal sealed record RecoveryLogBatch(
    [property: JsonPropertyName("messageType")] string MessageType,
    [property: JsonPropertyName("logEvents")] RecoveryLogEntry[]? LogEvents);
internal sealed record RecoveryLogEntry([property: JsonPropertyName("message")] string Message);

[JsonSerializable(typeof(RecoveryLogBatch))]
internal partial class RecoveryLogJson : JsonSerializerContext;
