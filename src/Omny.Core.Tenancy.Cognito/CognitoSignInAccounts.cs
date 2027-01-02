using Amazon.CognitoIdentityProvider;
using Amazon.CognitoIdentityProvider.Model;

namespace Omny.Core.Tenancy.Cognito;

public sealed class CognitoSignInAccounts(IAmazonCognitoIdentityProvider client, string userPoolId, ITenantOidcProvider oidc)
    : ISignInAccounts
{
    public const string UserPoolVariable = "OMNY_USER_POOL_ID";

    public async ValueTask<bool> EnsureAsync(Tenant tenant, string email, CancellationToken cancellationToken)
    {
        if (await oidc.FindAsync(tenant, cancellationToken) is not { } configuration
            || configuration.Issuer.Segments[^1].Trim('/') != userPoolId)
            return false;
        try
        {
            // Without a password, the person signs in with a code sent to this address, which also proves that it is theirs.
            await client.AdminCreateUserAsync(new AdminCreateUserRequest
            {
                UserPoolId = userPoolId,
                Username = email,
                MessageAction = MessageActionType.SUPPRESS,
                UserAttributes =
                [
                    new AttributeType { Name = "email", Value = email },
                    new AttributeType { Name = "email_verified", Value = "true" }
                ]
            }, cancellationToken);
        }
        catch (UsernameExistsException) { }
        return true;
    }
}
