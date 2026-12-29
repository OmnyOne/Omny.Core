import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";

export type CognitoApplication = {
    pool: aws.cognito.UserPool;
    client: aws.cognito.UserPoolClient;
    domain: aws.cognito.UserPoolDomain;
    issuer: pulumi.Output<string>;
    loginUrl: pulumi.Output<string>;
};

export function addCognitoApplication(publicDomain: pulumi.Input<string>, domainPrefix: string,
    stack: string): CognitoApplication {
    if (!/^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(domainPrefix))
        throw new Error("cognitoDomainPrefix must be a lowercase DNS label of at most 63 characters.");

    const pool = new aws.cognito.UserPool("login-pool", {
        name: `omny-${stack}`,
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
    });
    const client = new aws.cognito.UserPoolClient("login-client", {
        name: `omny-${stack}-browser`,
        userPoolId: pool.id,
        generateSecret: false,
        enableTokenRevocation: true,
        explicitAuthFlows: ["ALLOW_REFRESH_TOKEN_AUTH", "ALLOW_USER_SRP_AUTH"],
        allowedOauthFlowsUserPoolClient: true,
        allowedOauthFlows: ["code"],
        allowedOauthScopes: ["email", "openid", "profile"],
        callbackUrls: [pulumi.interpolate`https://${publicDomain}/auth/oidc/callback`],
        logoutUrls: [pulumi.interpolate`https://${publicDomain}/`],
        supportedIdentityProviders: ["COGNITO"]
    });
    const domain = new aws.cognito.UserPoolDomain("login-domain", {
        domain: domainPrefix,
        userPoolId: pool.id
    });
    const region = aws.getRegionOutput().region;
    return {
        pool,
        client,
        domain,
        issuer: pulumi.interpolate`https://cognito-idp.${region}.amazonaws.com/${pool.id}`,
        loginUrl: pulumi.interpolate`https://${domainPrefix}.auth.${region}.amazoncognito.com`
    };
}
