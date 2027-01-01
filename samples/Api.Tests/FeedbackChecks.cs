using System.Text.Json;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;
using Amazon.Runtime;
using Omny.Core.Email;
using Omny.Core.Email.Ses;

/// <summary>A report in the shape SES publishes to EventBridge, built from the tags a real send would carry.</summary>
internal static class FeedbackChecks
{
    public static async Task<string> ReportAsync(EmailReference reference, string recipient, string type)
    {
        var client = new RecordingSes();
        await new SesEmailSender(client, "club@example.test", "feedback").SendAsync(
            new EmailMessage(recipient, "Hello", "Body", Reference: reference), default);
        var sent = client.Sent!;
        if (sent.ConfigurationSetName != "feedback"
            || sent.EmailTags.Any(tag => tag.Value.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            throw new InvalidOperationException("The message was not tagged as SES requires.");

        var tags = string.Join(",", sent.EmailTags.Select(tag => $"\"{tag.Name}\":[\"{tag.Value}\"]"));
        var detail = type == "Bounce"
            ? $$"""
              "bounce":{"bounceType":"Permanent","timestamp":"2027-01-01T00:00:00Z",
                "bouncedRecipients":[{"emailAddress":"{{recipient}}","diagnosticCode":"550 no such user"}]}
              """
            : $$"""
              "complaint":{"timestamp":"2027-01-01T00:00:00Z","complainedRecipients":[{"emailAddress":"{{recipient}}"}]}
              """;
        return "{\"source\":\"aws.ses\",\"time\":\"2027-01-01T00:00:00Z\",\"detail\":{\"eventType\":\"" + type + "\","
            + "\"mail\":{\"messageId\":\"" + reference.Id + "\",\"commonHeaders\":{\"subject\":\"Hello\"},"
            + "\"tags\":{" + tags + "}}," + detail + "}}";
    }

    private sealed class RecordingSes() : AmazonSimpleEmailServiceV2Client(new BasicAWSCredentials("test", "test"),
        new AmazonSimpleEmailServiceV2Config { ServiceURL = "http://localhost:1" })
    {
        public SendEmailRequest? Sent { get; private set; }

        public override Task<SendEmailResponse> SendEmailAsync(SendEmailRequest request,
            CancellationToken cancellationToken = default)
        {
            Sent = request;
            return Task.FromResult(new SendEmailResponse());
        }
    }
}
