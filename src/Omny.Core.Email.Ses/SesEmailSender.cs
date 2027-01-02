using Amazon;
using Amazon.SimpleEmailV2;
using Amazon.SimpleEmailV2.Model;

namespace Omny.Core.Email.Ses;

public sealed class SesEmailSender(IAmazonSimpleEmailServiceV2 client, string from, string? configurationSet = null)
    : IEmailSender
{
    public const string FromVariable = "OMNY_EMAIL_FROM";
    public const string RegionVariable = "OMNY_EMAIL_REGION";
    public const string ConfigurationSetVariable = "OMNY_EMAIL_CONFIGURATION_SET";

    public async ValueTask<EmailOutcome> SendAsync(EmailMessage message, CancellationToken cancellationToken)
    {
        var body = new Body { Text = new Content { Data = message.TextBody, Charset = "UTF-8" } };
        if (message.HtmlBody is not null)
            body.Html = new Content { Data = message.HtmlBody, Charset = "UTF-8" };
        try
        {
            await client.SendEmailAsync(new SendEmailRequest
            {
                FromEmailAddress = from,
                ConfigurationSetName = string.IsNullOrWhiteSpace(configurationSet) ? null : configurationSet,
                EmailTags = message.Reference is { } reference ? SesFeedback.Tags(reference) : null,
                Destination = new Destination { ToAddresses = [message.To] },
                ReplyToAddresses = message.ReplyTo is null ? null : [message.ReplyTo],
                Content = new EmailContent
                {
                    Simple = new Message { Subject = new Content { Data = message.Subject, Charset = "UTF-8" }, Body = body }
                }
            }, cancellationToken);
        }
        catch (AmazonSimpleEmailServiceV2Exception error) when (error is MessageRejectedException
            or MailFromDomainNotVerifiedException or AccountSuspendedException or SendingPausedException
            or BadRequestException or NotFoundException)
        {
            throw new EmailRejectedException(error.Message, error);
        }
        return EmailOutcome.Sent;
    }

    /// <summary>Creates a sender. The mail region can differ from the region the host runs in.</summary>
    public static SesEmailSender Create(string from, string? region, string? configurationSet = null) => new(
        string.IsNullOrWhiteSpace(region)
            ? new AmazonSimpleEmailServiceV2Client()
            : new AmazonSimpleEmailServiceV2Client(RegionEndpoint.GetBySystemName(region)), from, configurationSet);
}
