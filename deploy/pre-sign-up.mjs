// Runs when someone signs in through Google or Apple for the first time. Cognito's own sign-up setting does not cover
// them: it would create an account for anyone. An existing account with the same email gets the new sign-in method
// instead of a second account.
const closed = "Sign-up is by invitation.";

export function createHandler(cognito, openSignUp) {
    return async event => {
        if (event.triggerSource !== "PreSignUp_ExternalProvider") return event;
        const { email, email_verified: verified } = event.request.userAttributes;
        // Linking by an address that nobody proved would give away the account that owns it.
        if (!email || String(verified).toLowerCase() !== "true") throw new Error("This account has no confirmed email address.");
        const { Users = [] } = await cognito.listUsers({
            UserPoolId: event.userPoolId, Filter: `email = "${email.replace(/[\\"]/g, "\\$&")}"`
        });
        const owner = Users.find(user => user.UserStatus !== "EXTERNAL_PROVIDER" && user.UserStatus !== "UNCONFIRMED"
            && user.Attributes?.some(attribute => attribute.Name === "email_verified" && attribute.Value === "true"));
        if (owner) {
            // The user name is the provider's name and the person's ID there, such as google_1234.
            const separator = event.userName.indexOf("_");
            const provider = { google: "Google", signinwithapple: "SignInWithApple" }[event.userName.slice(0, separator).toLowerCase()];
            if (!provider) throw new Error("This sign-in provider is not supported.");
            await cognito.adminLinkProviderForUser({
                UserPoolId: event.userPoolId,
                DestinationUser: { ProviderName: "Cognito", ProviderAttributeValue: owner.Username },
                SourceUser: {
                    ProviderName: provider, ProviderAttributeName: "Cognito_Subject",
                    ProviderAttributeValue: event.userName.slice(separator + 1)
                }
            });
            return event;
        }
        if (!openSignUp) throw new Error(closed);
        event.response.autoConfirmUser = true;
        event.response.autoVerifyEmail = true;
        return event;
    };
}

let running;
export async function handler(event) {
    running ??= import("@aws-sdk/client-cognito-identity-provider").then(({ CognitoIdentityProvider }) =>
        createHandler(new CognitoIdentityProvider({}), process.env.OMNY_SIGN_UP === "open"));
    return (await running)(event);
}
