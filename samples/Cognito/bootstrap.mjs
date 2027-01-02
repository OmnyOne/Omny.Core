import { mkdir, writeFile } from "node:fs/promises";
import { dirname } from "node:path";

const endpoint = required("OMNY_COGNITO_ENDPOINT").replace(/\/$/, "");
const outputPath = required("OMNY_COGNITO_CONFIG_FILE");
const callbackUrl = required("OMNY_OIDC_CALLBACK_URL");
// Tenants on other local hosts, such as http://tenant-two.localhost:5080, sign in through their own callback.
const callbackUrls = [callbackUrl, ...(process.env.OMNY_OIDC_ADDITIONAL_CALLBACK_URLS ?? "").split(",")
    .map(url => url.trim()).filter(url => url && url !== callbackUrl)];
const logoutUrls = callbackUrls.map(url => new URL("/", url).href);
const region = process.env.AWS_REGION ?? "us-east-1";
const poolName = process.env.OMNY_COGNITO_POOL_NAME ?? "omny-local";
const clientName = process.env.OMNY_COGNITO_CLIENT_NAME ?? `${poolName}-browser`;

let pools = await retryUntilReady("Cognito API", () => cognito("ListUserPools", { MaxResults: 60 }));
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
        CallbackURLs: callbackUrls,
        LogoutURLs: logoutUrls,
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
        CallbackURLs: callbackUrls,
        LogoutURLs: logoutUrls,
        SupportedIdentityProviders: ["COGNITO"]
    });
}
if (!client?.ClientId) throw new Error("The local Cognito service did not return an app-client ID.");

const aliceSubject = await ensureUser("alice@example.test");
const bobSubject = await ensureUser("bob@example.test");
const inviteeSubject = await ensureUser("invitee@example.test");
const discovery = await retryUntilReady("Cognito discovery", async () => {
    const response = await fetch(`${endpoint}/${pool.Id}/.well-known/openid-configuration`, {
        signal: AbortSignal.timeout(5_000)
    });
    if (!response.ok) {
        const error = new Error(`Local Cognito discovery failed (${response.status}).`);
        error.retryable = response.status === 429 || response.status >= 500;
        throw error;
    }
    return response.json();
});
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
    bobSubject,
    inviteeSubject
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
    if (!response.ok) {
        const error = new Error(`${action} failed (${response.status}): ${body}`);
        error.retryable = response.status === 429 || response.status >= 500;
        throw error;
    }
    return body ? JSON.parse(body) : {};
}

async function retryUntilReady(service, operation) {
    const deadline = Date.now() + 30_000;
    let delay = 250;
    let lastError;
    while (Date.now() < deadline) {
        try {
            return await operation();
        } catch (error) {
            lastError = error;
            const retryable = error?.retryable ?? (error instanceof TypeError
                || error?.name === "TimeoutError"
                || error?.name === "AbortError");
            if (!retryable) throw error;
            await new Promise(resolve => setTimeout(resolve, delay));
            delay = Math.min(delay * 2, 2_000);
        }
    }
    throw new Error(`${service} did not become ready within 30 seconds at ${endpoint}: ${lastError?.message ?? "no response"}`, {
        cause: lastError
    });
}

function required(name) {
    const value = process.env[name];
    if (!value) throw new Error(`Set ${name}.`);
    return value;
}
