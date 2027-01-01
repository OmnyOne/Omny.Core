import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { createHash } from "node:crypto";

export type CognitoApplication = {
    pool: aws.cognito.UserPool;
    client: aws.cognito.UserPoolClient;
    domain: aws.cognito.UserPoolDomain;
    issuer: pulumi.Output<string>;
    loginUrl: pulumi.Output<string>;
};

/** Builds a region-wide unique sign-in domain. Cognito rejects names that contain its reserved words. */
export function generateCognitoDomainPrefix(applicationName: string, stack: string, accountId: string) {
    const suffix = createHash("sha256").update(`${accountId}/${applicationName}/${stack}`).digest("hex").slice(0, 10);
    const stem = (stack.startsWith(applicationName) ? stack : `${applicationName}-${stack}`).toLowerCase()
        .replace(/aws|amazon|cognito/g, "").replace(/[^a-z0-9]+/g, "-").slice(0, 63 - suffix.length - 1).replace(/^-+|-+$/g, "");
    return stem ? `${stem}-${suffix}` : `login-${suffix}`;
}

export function addCognitoApplication(publicDomain: pulumi.Input<string>, domainPrefix: pulumi.Input<string>,
    stack: string, applicationName?: string, provider?: aws.Provider): CognitoApplication {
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
        deletionProtection: ["prod", "production"].includes(stack.toLowerCase()) ? "ACTIVE" : "INACTIVE"
    }, { provider });
    const client = new aws.cognito.UserPoolClient(name("login-client"), {
        name: physicalName("browser"),
        userPoolId: pool.id,
        generateSecret: false,
        enableTokenRevocation: true,
        explicitAuthFlows: ["ALLOW_REFRESH_TOKEN_AUTH", "ALLOW_USER_SRP_AUTH"],
        allowedOauthFlowsUserPoolClient: true,
        allowedOauthFlows: ["code"],
        allowedOauthScopes: ["email", "openid", "profile"],
        callbackUrls: [pulumi.interpolate`https://${publicDomain}/auth/oidc/callback`],
        // Tenant hosts share these. The second sends each person back to the host they signed out of.
        logoutUrls: [pulumi.interpolate`https://${publicDomain}/`, pulumi.interpolate`https://${publicDomain}/auth/oidc/signed-out`],
        supportedIdentityProviders: ["COGNITO"]
    }, { provider });
    const domain = new aws.cognito.UserPoolDomain(name("login-domain"), {
        domain: prefix,
        userPoolId: pool.id
    }, { provider });
    const region = aws.getRegionOutput({}, provider ? { provider } : undefined).region;
    return {
        pool,
        client,
        domain,
        issuer: pulumi.interpolate`https://cognito-idp.${region}.amazonaws.com/${pool.id}`,
        loginUrl: pulumi.interpolate`https://${prefix}.auth.${region}.amazoncognito.com`
    };
}
