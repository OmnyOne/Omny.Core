using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amazon.SimpleEmailV2.Model;
using Omny.Core.Events;

namespace Omny.Core.Email.Ses;

/// <summary>
/// Tags outgoing messages with what they were sent for, and reads the events SES publishes to EventBridge about them.
/// </summary>
public static class SesFeedback
{
    private const string Tenant = "omny_tenant", Kind = "omny_kind", Id = "omny_id", Member = "omny_member";

    // Tag values allow only letters, digits, underscores and dashes, so the tenant ID is encoded.
    internal static List<MessageTag> Tags(EmailReference reference) =>
    [
        new() { Name = Tenant, Value = Base64Url.EncodeToString(Encoding.UTF8.GetBytes(reference.TenantId)) },
        new() { Name = Kind, Value = reference.Kind },
        new() { Name = Id, Value = reference.Id.ToString("N") },
        new() { Name = Member, Value = reference.MemberId.ToString("N") }
    ];

    /// <returns>Null when the message is not from SES. Empty when there is nothing to record.</returns>
    public static IReadOnlyList<EventEnvelope>? Read(string body)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (Text(root, "source") != "aws.ses") return null;
        if (!root.TryGetProperty("detail", out var detail) || !detail.TryGetProperty("mail", out var mail)
            || !mail.TryGetProperty("tags", out var tags) || Reference(tags) is not { } reference)
            return [];

        var type = Text(detail, "eventType") switch
        {
            "Bounce" => EmailFailureType.Bounced,
            "Complaint" => EmailFailureType.Complained,
            "Reject" => EmailFailureType.Rejected,
            _ => (EmailFailureType?)null
        };
        if (type is not { } failure) return [];

        var occurred = Text(root, "time");
        var reason = "";
        string? recipient = null;
        var (section, list) = failure switch
        {
            EmailFailureType.Bounced => ("bounce", "bouncedRecipients"),
            EmailFailureType.Complained => ("complaint", "complainedRecipients"),
            _ => ("reject", "")
        };
        if (detail.TryGetProperty(section, out var about))
        {
            occurred = Text(about, "timestamp") ?? occurred;
            if (list.Length > 0 && about.TryGetProperty(list, out var recipients) && recipients.GetArrayLength() > 0)
            {
                recipient = Text(recipients[0], "emailAddress");
                reason = Text(recipients[0], "diagnosticCode") ?? "";
            }
            if (reason.Length == 0)
                reason = failure switch
                {
                    EmailFailureType.Bounced => $"{Text(about, "bounceType")} {Text(about, "bounceSubType")}".Trim(),
                    EmailFailureType.Complained => Text(about, "complaintFeedbackType") ?? "",
                    _ => Text(about, "reason") ?? ""
                };
        }
        recipient ??= mail.TryGetProperty("destination", out var sent) && sent.GetArrayLength() > 0 ? sent[0].GetString() : "";
        var subject = mail.TryGetProperty("commonHeaders", out var headers) ? Text(headers, "subject") ?? "" : "";

        var feedback = new EmailFeedback(reference, recipient ?? "", subject, failure,
            reason.Length > 500 ? reason[..500] : reason,
            DateTimeOffset.TryParse(occurred, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? at : DateTimeOffset.UtcNow);
        // The same report delivered twice gets the same ID, so a consumer records it once.
        var identity = $"{Text(mail, "messageId")}|{failure}|{feedback.Recipient}";
        var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 16));
        var envelope = DurableEvents.Create(EmailFeedback.EventType, id.ToString("N"), reference.TenantId, feedback,
            SesFeedbackJson.Default.EmailFeedback);
        return [envelope with { Id = id }];
    }

    private static EmailReference? Reference(JsonElement tags)
    {
        string? Tag(string name) => tags.TryGetProperty(name, out var values) && values.ValueKind == JsonValueKind.Array
            && values.GetArrayLength() > 0 ? values[0].GetString() : null;
        return Tag(Tenant) is { } tenant && Base64Url.IsValid(tenant) && Tag(Kind) is { } kind
            && Guid.TryParse(Tag(Id), out var id) && Guid.TryParse(Tag(Member), out var member)
            ? new EmailReference(Encoding.UTF8.GetString(Base64Url.DecodeFromChars(tenant)), kind, id, member)
            : null;
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(EmailFeedback))]
internal partial class SesFeedbackJson : JsonSerializerContext;
