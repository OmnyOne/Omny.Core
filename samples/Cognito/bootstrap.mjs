import { mkdir, writeFile } from "node:fs/promises";
import { dirname } from "node:path";

const endpoint = required("OMNY_COGNITO_ENDPOINT").replace(/\/$/, "");
const outputPath = required("OMNY_COGNITO_CONFIG_FILE");
const callbackUrl = required("OMNY_OIDC_CALLBACK_URL");
const region = process.env.AWS_REGION ?? "us-east-1";
const poolName = "omny-local";
const clientName = "omny-local-browser";

let pools = await cognito("ListUserPools", { MaxResults: 60 });
let pool = pools.UserPools?.find(candidate => candidate.Name === poolName);
if (!pool) {
    const created = await cognito("CreateUserPool", {
        PoolName: poolName,
        UsernameAttributes: ["email"],
        AutoVerifiedAttributes: ["email"],
        Policies: { PasswordPolicy: { MinimumLength: 12, RequireLowercase: true, RequireNumbers: true,
            RequireSymbols: true, RequireUppercase: true, TemporaryPasswordValidityDays: 7 } },
        AccountRecoverySetting: { RecoveryMechanisms: [{ Name: "verified_email", Priority: 1 }] }
    });
    pool = created.UserPool;
}
if (!pool?.Id) throw new Error("The local Cognito service did not return a user-pool ID.");

const clients = await cognito("ListUserPoolClients", { UserPoolId: pool.Id, MaxResults: 60 });
let client = clients.UserPoolClients?.find(candidate => candidate.ClientName === clientName);
if (!client) {
    const created = await cognito("CreateUserPoolClient", {
        UserPoolId: pool.Id,
        ClientName: clientName,
        GenerateSecret: false,
        EnableTokenRevocation: true,
        AllowedOAuthFlowsUserPoolClient: true,
        AllowedOAuthFlows: ["code"],
        AllowedOAuthScopes: ["email", "openid", "profile"],
        CallbackURLs: [callbackUrl],
        LogoutURLs: [new URL("/", callbackUrl).href],
        SupportedIdentityProviders: ["COGNITO"]
    });
    client = created.UserPoolClient;
} else {
    await cognito("UpdateUserPoolClient", {
        UserPoolId: pool.Id,
        ClientId: client.ClientId,
        ClientName: clientName,
        GenerateSecret: false,
        EnableTokenRevocation: true,
        AllowedOAuthFlowsUserPoolClient: true,
        AllowedOAuthFlows: ["code"],
        AllowedOAuthScopes: ["email", "openid", "profile"],
        CallbackURLs: [callbackUrl],
        LogoutURLs: [new URL("/", callbackUrl).href],
        SupportedIdentityProviders: ["COGNITO"]
    });
}
if (!client?.ClientId) throw new Error("The local Cognito service did not return an app-client ID.");

const aliceSubject = await ensureUser("alice@example.test");
const bobSubject = await ensureUser("bob@example.test");
const discoveryResponse = await fetch(`${endpoint}/${pool.Id}/.well-known/openid-configuration`, {
    signal: AbortSignal.timeout(5_000)
});
if (!discoveryResponse.ok) throw new Error(`Local Cognito discovery failed (${discoveryResponse.status}).`);
const discovery = await discoveryResponse.json();
const issuerUrl = typeof discovery.issuer === "string" ? new URL(discovery.issuer) : undefined;
const endpointUrl = new URL(endpoint);
if (!issuerUrl || !["http:", "https:"].includes(issuerUrl.protocol)
    || !["localhost", "127.0.0.1"].includes(issuerUrl.hostname) || issuerUrl.origin !== endpointUrl.origin)
    throw new Error(`Local Cognito advertised an unexpected issuer: ${discovery.issuer}`);
const configuration = {
    poolId: pool.Id,
    clientId: client.ClientId,
    endpoint,
    issuer: discovery.issuer,
    loginUrl: `${endpointUrl.origin}/cognito-idp`,
    logoutUrl: new URL("/", callbackUrl).href,
    audience: client.ClientId,
    aliceSubject,
    bobSubject
};
await mkdir(dirname(outputPath), { recursive: true });
await writeFile(outputPath, JSON.stringify(configuration), { mode: 0o600 });

async function ensureUser(email) {
    try {
        await cognito("AdminCreateUser", {
            UserPoolId: pool.Id,
            Username: email,
            MessageAction: "SUPPRESS",
            UserAttributes: [{ Name: "email", Value: email }, { Name: "email_verified", Value: "true" }]
        });
    } catch (error) {
        if (!String(error.message).includes("UsernameExistsException")) throw error;
    }
    await cognito("AdminSetUserPassword", {
        UserPoolId: pool.Id, Username: email, Password: "OmnyLocal!2026", Permanent: true
    });
    const user = await cognito("AdminGetUser", { UserPoolId: pool.Id, Username: email });
    const subject = user.UserAttributes?.find(attribute => attribute.Name === "sub")?.Value;
    if (!subject) throw new Error(`The local Cognito service did not return the subject for ${email}.`);
    return subject;
}

async function cognito(action, payload) {
    const response = await fetch(endpoint, {
        method: "POST",
        headers: { "content-type": "application/x-amz-json-1.1", "x-amz-target": `AWSCognitoIdentityProviderService.${action}`,
            "x-amz-user-agent": `aws-sdk-js/3 omny-cognito-bootstrap` },
        body: JSON.stringify(payload),
        signal: AbortSignal.timeout(10_000)
    });
    const body = await response.text();
    if (!response.ok) throw new Error(`${action} failed (${response.status}): ${body}`);
    return body ? JSON.parse(body) : {};
}

function required(name) {
    const value = process.env[name];
    if (!value) throw new Error(`Set ${name}.`);
    return value;
}
