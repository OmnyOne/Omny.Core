import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { createHash } from "node:crypto";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";

export type CognitoApplication = {
    pool: aws.cognito.UserPool;
    client: aws.cognito.UserPoolClient;
    domain: aws.cognito.UserPoolDomain;
    issuer: pulumi.Output<string>;
    loginUrl: pulumi.Output<string>;
};

/** Colors are #rrggbb. */
export type LoginTheme = { Page: string; Button: string; ButtonText: string; Link: string; LogoPath?: string; IconPath?: string };

export type SocialProviders = {
    google?: { clientId: string; clientSecret: string };
    apple?: { servicesId: string; teamId: string; keyId: string; privateKey: string };
};

export type CognitoOptions = {
    /** The name that people see in emails. */
    displayName?: string;
    /** "invitation" leaves account creation to the application. */
    signUp?: "open" | "invitation";
    /** Verified SES sender. It also lets people sign in with a code instead of a password. */
    emailFrom?: string;
    emailRegion?: string;
    theme?: LoginTheme;
    social?: SocialProviders;
};

/** Reads the sign-in providers whose credentials are present. Half of a credential is a mistake. */
export function socialProviders(environment: Record<string, string | undefined>): SocialProviders {
    const read = <K extends string>(names: Record<K, string>) => {
        const entries = Object.entries<string>(names).map(([key, variable]) => [key, variable, environment[variable]] as const);
        if (entries.every(([, , value]) => !value)) return undefined;
        const missing = entries.filter(([, , value]) => !value).map(([, variable]) => variable);
        if (missing.length) throw new Error(`Set ${missing.join(", ")} too, or remove the rest of that provider's settings.`);
        return Object.fromEntries(entries.map(([key, , value]) => [key, value])) as Record<K, string>;
    };
    const google = read({ clientId: "OMNY_GOOGLE_CLIENT_ID", clientSecret: "OMNY_GOOGLE_CLIENT_SECRET" });
    const apple = read({ servicesId: "OMNY_APPLE_SERVICES_ID", teamId: "OMNY_APPLE_TEAM_ID", keyId: "OMNY_APPLE_KEY_ID", privateKey: "OMNY_APPLE_PRIVATE_KEY" });
    return { ...(google ? { google } : {}), ...(apple ? { apple } : {}) };
}

/** Builds a region-wide unique sign-in domain. Cognito rejects names that contain its reserved words. */
export function generateCognitoDomainPrefix(applicationName: string, stack: string, accountId: string) {
    const suffix = createHash("sha256").update(`${accountId}/${applicationName}/${stack}`).digest("hex").slice(0, 10);
    const stem = (stack.startsWith(applicationName) ? stack : `${applicationName}-${stack}`).toLowerCase()
        .replace(/aws|amazon|cognito/g, "").replace(/[^a-z0-9]+/g, "-").slice(0, 63 - suffix.length - 1).replace(/^-+|-+$/g, "");
    return stem ? `${stem}-${suffix}` : `login-${suffix}`;
}

export function addCognitoApplication(publicDomain: pulumi.Input<string>, domainPrefix: pulumi.Input<string>,
    stack: string, applicationName?: string, provider?: aws.Provider, options: CognitoOptions = {}): CognitoApplication {
    const { displayName, signUp = "open", emailFrom, theme, social = {} } = options;
    if (signUp === "invitation" && !emailFrom)
        throw new Error("Sign-up by invitation needs EmailFrom, because invited people sign in with a code sent by email.");
    const validateDomainPrefix = (prefix: string) => {
        if (!/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(prefix))
            throw new Error("cognitoDomainPrefix must be a lowercase DNS label of at most 63 characters.");
        return prefix;
    };
    const prefix = typeof domainPrefix === "string"
        ? validateDomainPrefix(domainPrefix)
        : pulumi.output(domainPrefix).apply(validateDomainPrefix);
    const name = (suffix: string) => applicationName ? `${applicationName}-${suffix}` : suffix;
    const physicalName = (suffix: string) => (applicationName
        ? `${applicationName}-${stack}-${suffix}`
        : `omny-${stack}${suffix === "browser" ? "-browser" : ""}`)
        .slice(0, 128).replace(/-+$/g, "");

    const region = aws.getRegionOutput({}, provider ? { provider } : undefined).region;
    const account = emailFrom ? aws.getCallerIdentityOutput({}, provider ? { provider } : undefined).accountId : undefined;
    const sender = emailFrom?.match(/<([^>]+)>/)?.[1] ?? emailFrom;
    const providers: { id: string; details: Pick<aws.cognito.IdentityProviderArgs, "providerName" | "providerType" | "providerDetails"> }[] = [
        ...(social.google ? [{ id: "google", details: {
            providerName: "Google", providerType: "Google", providerDetails: {
                client_id: social.google.clientId, client_secret: pulumi.secret(social.google.clientSecret), authorize_scopes: "openid email profile"
            }
        } }] : []),
        ...(social.apple ? [{ id: "apple", details: {
            providerName: "SignInWithApple", providerType: "SignInWithApple", providerDetails: {
                client_id: social.apple.servicesId, team_id: social.apple.teamId, key_id: social.apple.keyId,
                // Cognito wants the key from the .p8 file without its first and last line.
                private_key: pulumi.secret(social.apple.privateKey.replace(/-----[^-]+-----|\s/g, "")), authorize_scopes: "email name"
            }
        } }] : [])
    ];
    const guard = providers.length ? addSignUpGuard(name("sign-up-guard"), signUp, provider) : undefined;

    const pool = new aws.cognito.UserPool(name("login-pool"), {
        name: physicalName("login"),
        usernameAttributes: ["email"],
        autoVerifiedAttributes: ["email"],
        accountRecoverySetting: { recoveryMechanisms: [{ name: "verified_email", priority: 1 }] },
        passwordPolicy: {
            minimumLength: 12,
            requireLowercase: true,
            requireNumbers: true,
            requireSymbols: true,
            requireUppercase: true,
            temporaryPasswordValidityDays: 7
        },
        // Cognito blocks unconfirmed sign-ups by itself. This keeps the address proven when someone changes it later.
        userAttributeUpdateSettings: { attributesRequireVerificationBeforeUpdates: ["email"] },
        adminCreateUserConfig: { allowAdminCreateUserOnly: signUp === "invitation" },
        ...(displayName ? { verificationMessageTemplate: {
            defaultEmailOption: "CONFIRM_WITH_CODE",
            emailSubject: `Your ${displayName} code`,
            emailMessage: `Your ${displayName} code is {####}. If you did not ask for it, you can ignore this email.`
        } } : {}),
        ...(sender ? {
            emailConfiguration: {
                emailSendingAccount: "DEVELOPER",
                fromEmailAddress: displayName ? `${displayName} <${sender}>` : sender,
                sourceArn: pulumi.interpolate`arn:aws:ses:${options.emailRegion ?? region}:${account!}:identity/${sender.split("@")[1]!}`
            },
            signInPolicy: { allowedFirstAuthFactors: ["PASSWORD", "EMAIL_OTP"] }
        } : {}),
        ...(guard ? { lambdaConfig: { preSignUp: guard.arn } } : {}),
        deletionProtection: ["prod", "production"].includes(stack.toLowerCase()) ? "ACTIVE" : "INACTIVE"
    }, { provider });
    guard?.allow(pool);
    const identityProviders = providers.map(({ id, details }) => new aws.cognito.IdentityProvider(name(`login-${id}`), {
        ...details, userPoolId: pool.id,
        attributeMapping: { username: "sub", email: "email", email_verified: "email_verified", name: "name" }
    }, { provider }));
    const client = new aws.cognito.UserPoolClient(name("login-client"), {
        name: physicalName("browser"),
        userPoolId: pool.id,
        generateSecret: false,
        enableTokenRevocation: true,
        explicitAuthFlows: ["ALLOW_REFRESH_TOKEN_AUTH", "ALLOW_USER_SRP_AUTH", ...(sender ? ["ALLOW_USER_AUTH"] : [])],
        // A wrong address and a wrong password look the same, so nobody can test who has an account.
        preventUserExistenceErrors: "ENABLED",
        allowedOauthFlowsUserPoolClient: true,
        allowedOauthFlows: ["code"],
        allowedOauthScopes: ["email", "openid", "profile"],
        callbackUrls: [pulumi.interpolate`https://${publicDomain}/auth/oidc/callback`],
        // Tenant hosts share these. The second sends each person back to the host they signed out of.
        logoutUrls: [pulumi.interpolate`https://${publicDomain}/`, pulumi.interpolate`https://${publicDomain}/auth/oidc/signed-out`],
        supportedIdentityProviders: [...providers.map(item => item.details.providerName), "COGNITO"]
    }, { provider, dependsOn: identityProviders });
    const domain = new aws.cognito.UserPoolDomain(name("login-domain"), {
        domain: prefix,
        userPoolId: pool.id,
        ...(theme ? { managedLoginVersion: 2 } : {})
    }, { provider });
    if (theme) new aws.cognito.ManagedLoginBranding(name("login-branding"), {
        userPoolId: pool.id, clientId: client.id, ...loginBranding(theme)
    }, { provider, dependsOn: [domain] });
    return {
        pool,
        client,
        domain,
        issuer: pulumi.interpolate`https://cognito-idp.${region}.amazonaws.com/${pool.id}`,
        loginUrl: pulumi.interpolate`https://${prefix}.auth.${region}.amazoncognito.com`
    };
}

/** Every setting that is left out keeps Cognito's default. */
export function loginBranding(theme: LoginTheme) {
    const color = (value: string) => {
        if (!/^#[0-9a-f]{6}$/i.test(value)) throw new Error(`Sign-in page color '${value}' must look like #1a2b3c.`);
        return value.slice(1).toLowerCase() + "ff";
    };
    const button = { backgroundColor: color(theme.Button), textColor: color(theme.ButtonText) };
    const image = (category: string, path: string) => ({
        category, colorMode: "LIGHT", extension: "SVG", bytes: readFileSync(path).toString("base64")
    });
    return {
        settings: JSON.stringify({
            categories: {
                // Google and Apple come before the email form.
                auth: { authMethodOrder: [[{ display: "BUTTON", type: "FEDERATED" }, { display: "INPUT", type: "USERNAME_PASSWORD" }]] },
                global: { colorSchemeMode: "LIGHT" }
            },
            componentClasses: {
                buttons: { borderRadius: 6 },
                input: { borderRadius: 6 },
                focusState: { lightMode: { borderColor: color(theme.Link) } },
                link: { lightMode: { defaults: { textColor: color(theme.Link) }, hover: { textColor: color(theme.Link) } } }
            },
            components: {
                form: { borderRadius: 6, logo: { enabled: Boolean(theme.LogoPath), formInclusion: "IN", location: "START", position: "TOP" } },
                pageBackground: { image: { enabled: false }, lightMode: { color: color(theme.Page) } },
                primaryButton: { lightMode: { defaults: button, hover: button, active: button } }
            }
        }),
        assets: [
            ...(theme.LogoPath ? [image("FORM_LOGO", theme.LogoPath)] : []),
            ...(theme.IconPath ? [image("FAVICON_SVG", theme.IconPath)] : [])
        ]
    };
}

function addSignUpGuard(name: string, signUp: "open" | "invitation", provider?: aws.Provider) {
    const role = new aws.iam.Role(name, {
        assumeRolePolicy: aws.iam.assumeRolePolicyForPrincipal({ Service: "lambda.amazonaws.com" })
    }, { provider });
    new aws.iam.RolePolicyAttachment(`${name}-logs`, {
        role: role.name, policyArn: "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
    }, { provider });
    const lambda = new aws.lambda.Function(name, {
        role: role.arn, runtime: "nodejs24.x", handler: "index.handler", timeout: 5, memorySize: 256,
        code: new pulumi.asset.AssetArchive({
            "index.mjs": new pulumi.asset.FileAsset(resolve(import.meta.dirname, "pre-sign-up.mjs"))
        }),
        environment: { variables: { OMNY_SIGN_UP: signUp } }
    }, { provider });
    return {
        arn: lambda.arn,
        allow(pool: aws.cognito.UserPool) {
            new aws.iam.RolePolicy(`${name}-accounts`, { role: role.id, policy: pulumi.jsonStringify({
                Version: "2012-10-17", Statement: [{
                    Effect: "Allow", Action: ["cognito-idp:ListUsers", "cognito-idp:AdminLinkProviderForUser"], Resource: pool.arn
                }]
            }) }, { provider });
            new aws.lambda.Permission(`${name}-invoke`, {
                function: lambda.name, action: "lambda:InvokeFunction", principal: "cognito-idp.amazonaws.com", sourceArn: pool.arn
            }, { provider });
        }
    };
}
