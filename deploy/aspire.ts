import { createHash } from "node:crypto";
import { readFileSync, readdirSync } from "node:fs";
import { extname, join, relative, resolve, sep } from "node:path";
import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { uiCacheControl } from "./cache.ts";
import { cloudFrontProviderDriftPaths } from "./cloudfront.ts";
import { addCustomDomainDistribution, publishCustomDomains } from "./custom-domains.ts";
import { addCognitoApplication, generateCognitoDomainPrefix, socialProviders, type LoginTheme } from "./cognito.ts";
import { addManagedPostgres } from "./database.ts";
import { checkCloudflareNames } from "./cloudflare-dns.ts";
import { addPublicDomain } from "./domain.ts";
import { addEventDelivery, lambdaLogGroup } from "./events.ts";
import { lambdaAlarms } from "./monitoring.ts";
import { addFunctionUrl } from "./function-url.ts";
import { addPackageBucket } from "./packages.ts";
import { defaultNeonPgVersion, NeonDatabase, npgsqlConnectionString } from "./neon.ts";

type DeploymentRoute = { Origin: string; Pattern: string; Frontend: boolean };
type DeploymentBackend = { Name: string; Patterns: string[]; ArtifactDirectory: string };
type DeploymentManifest = {
    ApplicationName: string;
    Region: string;
    Target: "floci" | "aws";
    TraceSamplingRate: number;
    UiDirectory: string;
    Backends: DeploymentBackend[];
    Routes: DeploymentRoute[];
    BackendMemoryMb: number;
    BackendTimeoutSeconds: number;
    Environment: Record<string, string>;
    EnvironmentReferences: Record<string, string>;
    DatabaseMode: "managed" | "neon" | "external" | "none";
    DatabaseName: string;
    DatabaseScripts: string[];
    IdentityMode: "managed" | "external" | "none";
    CognitoDomainPrefix?: string;
    Architecture?: "arm64" | "x86_64";
    EventBackend?: string;
    EmailFrom?: string;
    EmailRegion?: string;
    AlertEmail?: string;
    Profile?: "standard" | "minimum-cost";
    PublicDomain?: string;
    Dns?: "manual" | "cloudflare";
    DisplayName?: string;
    SignUp?: "open" | "invitation";
    LoginTheme?: LoginTheme;
    CacheTable?: boolean;
    CustomDomains?: boolean;
};

const manifestPath = required("OMNY_DEPLOY_MANIFEST");
const manifest = JSON.parse(readFileSync(manifestPath, "utf8")) as DeploymentManifest;
const target = manifest.Target;
if (manifest.Target !== "aws" && manifest.Target !== "floci")
    throw new Error("The deployment manifest target must be aws or floci.");
if (!/^[a-z0-9]+(?:-[a-z0-9]+)*$/.test(manifest.ApplicationName) || manifest.ApplicationName.length > 48)
    throw new Error("The application name must be a lowercase DNS-style name of at most 48 characters.");
if (manifest.Backends.length < 1 || manifest.Routes.filter(route => route.Frontend).length !== 1)
    throw new Error("The deployment manifest must contain at least one backend and exactly one frontend.");
if (!["managed", "neon", "external", "none"].includes(manifest.DatabaseMode))
    throw new Error("The deployment manifest DatabaseMode must be managed, neon, external, or none.");
if (manifest.DatabaseMode === "neon" && target !== "aws")
    throw new Error("Neon databases are available for AWS deployments; use a managed database for emulators.");
if (!(manifest.IdentityMode === "managed" || manifest.IdentityMode === "external" || manifest.IdentityMode === "none"))
    throw new Error("The deployment manifest IdentityMode must be managed, external, or none.");
if (manifest.IdentityMode === "managed" && target !== "aws")
    throw new Error("Managed Cognito identity is available for AWS deployments; use an external identity for emulators.");
if (manifest.DatabaseMode !== "none" && !/^[a-zA-Z_][a-zA-Z0-9_]{0,62}$/.test(manifest.DatabaseName))
    throw new Error("The deployment database name must be a PostgreSQL identifier of at most 63 characters.");
const minimumCost = manifest.Profile === "minimum-cost";
if (manifest.Profile && manifest.Profile !== "standard" && !minimumCost)
    throw new Error("The deployment manifest Profile must be standard or minimum-cost.");
const architecture = manifest.Architecture ?? "arm64";
if (architecture !== "arm64" && architecture !== "x86_64")
    throw new Error("The deployment manifest Architecture must be arm64 or x86_64.");
if (manifest.EventBackend && !manifest.Backends.some(backend => backend.Name === manifest.EventBackend))
    throw new Error(`EventBackend '${manifest.EventBackend}' is not a deployed backend.`);
if (manifest.EventBackend && manifest.DatabaseMode === "none")
    throw new Error("Durable events need a deployment database.");

const region = manifest.Region;
const appName = manifest.ApplicationName;
const stackName = pulumi.getStack();
const bucketSuffix = process.env.OMNY_DEPLOY_BUCKET_SUFFIX ?? createHash("sha256")
    .update(`${appName}/${stackName}`).digest("hex").slice(0, 10);
const bucketName = `${appName}-${bucketSuffix}-ui`.slice(0, 63).replace(/-+$/g, "");
const originSecret = target === "aws"
    ? new pulumi.Config().requireSecret("originSecret")
    : pulumi.secret(createHash("sha256").update(`local-origin/${appName}/${stackName}`).digest("hex"));

const provider = target === "floci"
    ? new aws.Provider(`${appName}-provider`, {
        region,
        accessKey: process.env.AWS_ACCESS_KEY_ID ?? "test",
        secretKey: process.env.AWS_SECRET_ACCESS_KEY ?? "test",
        endpoints: [{
            apigateway: "https://localhost:4566",
            apigatewayv2: "https://localhost:4566",
            cloudfront: "https://localhost:4566",
            dynamodb: "https://localhost:4566",
            ec2: "https://localhost:4566",
            iam: "https://localhost:4566",
            lambda: "https://localhost:4566",
            logs: "https://localhost:4566",
            rds: "https://localhost:4566",
            s3: "https://localhost:4566",
            s3control: "https://localhost:4566",
            sqs: "https://localhost:4566",
            sts: "https://localhost:4566",
            xray: "https://localhost:4566"
        }],
        insecure: true,
        skipCredentialsValidation: true,
        skipMetadataApiCheck: true,
        skipRegionValidation: true,
        skipRequestingAccountId: true,
        s3UsePathStyle: true
    })
    : new aws.Provider(`${appName}-provider`, { region });

const config = new pulumi.Config();
const managedDatabase = manifest.DatabaseMode === "managed"
    ? addManagedPostgres(appName, target, manifest.DatabaseName, config.get("databaseUsername") ?? "omny",
        config.requireSecret("databasePassword"), provider)
    : undefined;
const neonDatabase = manifest.DatabaseMode === "neon" ? new NeonDatabase(`${appName}-database`, {
    apiKey: pulumi.secret(process.env.NEON_API_KEY ?? required("NEON_API_KEY")),
    orgId: required("OMNY_NEON_ORG_ID"),
    regionId: process.env.OMNY_NEON_REGION_ID ?? `aws-${region}`,
    projectName: process.env.OMNY_NEON_PROJECT ?? appName,
    branchName: stackName,
    // A stack that starts from another stack's data branches from it. Unset, the branch starts from the project's default.
    parentBranchId: process.env.OMNY_NEON_PARENT_BRANCH_ID || undefined,
    databaseName: "neondb",
    roleName: "neondb_owner",
    pgVersion: Number(process.env.OMNY_NEON_PG_VERSION ?? defaultNeonPgVersion),
    pooled: true,
    minCu: 0.25,
    maxCu: 1,
    // Zero keeps the plan's own idle timeout; free plans do not accept a custom one.
    suspendTimeoutSeconds: 0,
    deleteProjectOnDestroy: true
}, { protect: config.getBoolean("protectNeonProject") ?? true }) : undefined;
const managedIdentity = manifest.IdentityMode === "managed";
// A copy of real data must not write to the people in it. Sign-in codes still arrive, because Cognito sends those.
const applicationEmail = process.env.OMNY_DEPLOY_APPLICATION_EMAIL === "off" ? undefined : manifest.EmailFrom;
const dnsZone = target === "aws" && manifest.PublicDomain && manifest.Dns === "cloudflare"
    ? { apiToken: required("CLOUDFLARE_API_TOKEN"), zoneId: required("CLOUDFLARE_ZONE_ID") }
    : undefined;
// Stop here, before any change, if the domain is used for something else.
if (dnsZone) await checkCloudflareNames(dnsZone.apiToken, dnsZone.zoneId, [manifest.PublicDomain!, `*.${manifest.PublicDomain}`]);
// Emulators have no public DNS, so only the backend learns the domain there.
const site = target === "aws" && manifest.PublicDomain
    ? addPublicDomain(manifest.PublicDomain, `${appName}-domain`, { application: appName, managedBy: "omny-core-aspire", target }, region, provider, dnsZone)
    : undefined;
// Sign-in moves to the domain only once its certificate is issued, so a missing DNS record cannot break a running site.
const publicDomain: pulumi.Input<string> = site?.domain ?? config.get("publicDomain") ?? `${appName}.invalid`;
const configuredCognitoPrefix = manifest.CognitoDomainPrefix ?? config.get("cognitoDomainPrefix");
const generatedCognitoPrefix = managedIdentity && !configuredCognitoPrefix
    ? aws.getCallerIdentityOutput({}, { provider }).accountId.apply(accountId =>
        generateCognitoDomainPrefix(appName, stackName, accountId))
    : undefined;
const cognito = managedIdentity
    ? addCognitoApplication(publicDomain, configuredCognitoPrefix ?? generatedCognitoPrefix!, stackName, appName, provider, {
        displayName: manifest.DisplayName, signUp: manifest.SignUp, emailFrom: manifest.EmailFrom, emailRegion: manifest.EmailRegion,
        theme: manifest.LoginTheme, social: socialProviders(process.env)
    })
    : undefined;
const bootstrapToken = managedIdentity ? config.getSecret("bootstrapToken") : undefined;

const name = (value: string) => `${appName}-${value}`;
const alerts = target === "aws" && manifest.AlertEmail
    ? new aws.sns.Topic(name("alerts"), { tags: { application: appName, managedBy: "omny-core-aspire", target } }, { provider })
    : undefined;
if (alerts) new aws.sns.TopicSubscription(name("alerts-email"), {
    topic: alerts.arn, protocol: "email", endpoint: manifest.AlertEmail!
}, { provider });
const alarmActions = alerts ? [alerts.arn] : [];
const uploadPackage = addPackageBucket(name("packages"),
    { application: appName, managedBy: "omny-core-aspire", target }, provider);
const s3Bucket = new aws.s3.BucketV2(name("ui"), {
    bucket: bucketName,
    forceDestroy: true,
    tags: { application: appName, managedBy: "omny-core-aspire", target }
}, { provider });
new aws.s3.BucketPublicAccessBlock(name("ui-public-access"), {
    bucket: s3Bucket.id,
    blockPublicAcls: true,
    blockPublicPolicy: true,
    ignorePublicAcls: true,
    restrictPublicBuckets: true
}, { provider });
new aws.s3.BucketServerSideEncryptionConfigurationV2(name("ui-encryption"), {
    bucket: s3Bucket.id,
    rules: [{ applyServerSideEncryptionByDefault: { sseAlgorithm: "AES256" } }]
}, { provider });

const originAccess = new aws.cloudfront.OriginAccessControl(name("ui-origin-access"), {
    description: `${appName} private UI bucket`,
    originAccessControlOriginType: "s3",
    signingBehavior: "always",
    signingProtocol: "sigv4"
}, { provider });

// Shared by every backend, so that a role change in one is seen by the others.
const cacheTable = manifest.CacheTable ? new aws.dynamodb.Table(name("cache"), {
    billingMode: "PAY_PER_REQUEST",
    hashKey: "pk",
    attributes: [{ name: "pk", type: "S" }],
    ttl: { attributeName: "expires", enabled: true },
    tags: { application: appName, managedBy: "omny-core-aspire", target }
}, { provider }) : undefined;
const cachePolicy = cacheTable && pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
    Effect: "Allow", Action: ["dynamodb:GetItem", "dynamodb:PutItem"], Resource: cacheTable.arn
}] });

// SES reports bounces and complaints to the default event bus in its own region, which is where the rule has to be.
const emailRegion = manifest.EmailRegion ?? region;
const emailFeedback = !!(applicationEmail && target === "aws" && manifest.EventBackend && emailRegion === region);
if (applicationEmail && target === "aws" && manifest.EventBackend && !emailFeedback)
    pulumi.log.warn(`Email bounces are not recorded: SES is in ${emailRegion} and the application is in ${region}.`);
const emailEvents = emailFeedback ? new aws.sesv2.ConfigurationSet(name("email"), {
    configurationSetName: `${appName}-${stackName}-email`.replace(/[^A-Za-z0-9_-]/g, "-").slice(0, 64),
    tags: { application: appName, managedBy: "omny-core-aspire", target }
}, { provider }) : undefined;
if (emailEvents) new aws.sesv2.ConfigurationSetEventDestination(name("email-feedback"), {
    configurationSetName: emailEvents.configurationSetName,
    eventDestinationName: "feedback",
    eventDestination: {
        enabled: true,
        matchingEventTypes: ["BOUNCE", "COMPLAINT", "REJECT"],
        eventBridgeDestination: { eventBusArn: aws.getCallerIdentityOutput({}, { provider }).accountId
            .apply(account => `arn:aws:events:${region}:${account}:event-bus/default`) }
    }
}, { provider });

// Emulators have no SaaS Manager, and no public DNS to prove a domain with.
const customDomains = target === "aws" && !!manifest.CustomDomains;
const customDomainParameter = `/omny/custom-domains/${appName}-${stackName}`;
const backendRoles: aws.iam.Role[] = [];
const backendResources = manifest.Backends.map(backend => createBackend(backend));
const apiRoutes = manifest.Routes.filter(route => !route.Frontend);
const originByBackend = new Map(backendResources.map(item => [item.name, item]));
for (const route of apiRoutes) {
    if (!originByBackend.has(route.Origin))
        throw new Error(`Route '${route.Pattern}' references unknown backend '${route.Origin}'.`);
}

const viewerFunction = new aws.cloudfront.Function(name("edge-routing"), {
    runtime: "cloudfront-js-2.0",
    publish: true,
    code: `function handler(event) {
        var request = event.request;
        var uri = request.uri;
        if (uri === "/api" || uri.indexOf("/api/") === 0 || uri === "/auth" || uri.indexOf("/auth/") === 0) {
            request.headers["x-omny-tenant-domain"] = { value: request.headers.host.value };
            delete request.headers["x-omny-origin-secret"];
        } else if (uri.indexOf(".") < 0) {
            request.uri = "/index.html";
        }
        return request;
    }`
}, { provider });

const apiOrigins = backendResources.map(item => ({
    originId: `api-${item.name}`,
    domainName: item.domainName,
    originPath: item.originPath ?? "",
    customOriginConfig: {
        httpPort: target === "floci" ? 4566 : 80,
        httpsPort: 443,
        originProtocolPolicy: target === "floci" ? "http-only" as const : "https-only" as const,
        originSslProtocols: ["TLSv1.2"],
        originReadTimeout: 30,
        originKeepaliveTimeout: 5
    },
    connectionAttempts: 3,
    connectionTimeout: 10,
    responseCompletionTimeout: 0,
    customHeaders: originSecret ? [{ name: "X-Omny-Origin-Secret", value: originSecret }] : []
}));
const origins = [
    {
        originId: "ui",
        domainName: s3Bucket.bucketRegionalDomainName,
        originPath: "",
        connectionAttempts: 3,
        connectionTimeout: 10,
        responseCompletionTimeout: 0,
        customHeaders: [],
        originAccessControlId: originAccess.id,
        s3OriginConfig: { originAccessIdentity: "" }
    },
    ...apiOrigins
].sort((left, right) => left.originId.localeCompare(right.originId));
const providerDriftPaths = cloudFrontProviderDriftPaths(origins, target);

const cacheDisabled = "4135ea2d-6df8-44a3-9df3-4b5a84be39ad";
const defaultCacheBehavior = {
    targetOriginId: "ui",
    viewerProtocolPolicy: "redirect-to-https",
    allowedMethods: ["GET", "HEAD", "OPTIONS"],
    cachedMethods: ["GET", "HEAD"],
    compress: true,
    cachePolicyId: cacheDisabled,
    functionAssociations: [{ eventType: "viewer-request", functionArn: viewerFunction.arn }]
};
const orderedCacheBehaviors = apiRoutes.map(route => ({
    pathPattern: route.Pattern,
    targetOriginId: `api-${route.Origin}`,
    viewerProtocolPolicy: "redirect-to-https",
    allowedMethods: ["GET", "HEAD", "OPTIONS", "PUT", "POST", "PATCH", "DELETE"],
    cachedMethods: ["GET", "HEAD"],
    compress: true,
    cachePolicyId: cacheDisabled,
    originRequestPolicyId: "b689b0a8-53d0-40ab-baf2-68738e2966ac",
    functionAssociations: [{ eventType: "viewer-request", functionArn: viewerFunction.arn }]
}));
const distribution = new aws.cloudfront.Distribution(name("edge"), {
    enabled: true,
    comment: `${appName} application edge`,
    ...(site ? { aliases: site.aliases } : {}),
    defaultRootObject: "index.html",
    origins,
    defaultCacheBehavior,
    orderedCacheBehaviors,
    restrictions: { geoRestriction: { restrictionType: "none" } },
    viewerCertificate: site
        ? { acmCertificateArn: site.certificateArn, sslSupportMethod: "sni-only", minimumProtocolVersion: "TLSv1.2_2021" }
        : { cloudfrontDefaultCertificate: true }
}, { provider, ignoreChanges: providerDriftPaths });

const customDomainTags = { application: appName, managedBy: "omny-core-aspire", target };
const custom = customDomains ? addCustomDomainDistribution(name("custom-domains"), {
    comment: `${appName} custom domains`, origins, defaultCacheBehavior, orderedCacheBehaviors
}, customDomainTags, provider) : undefined;
if (custom) publishCustomDomains(name("custom-domains"), customDomainParameter, custom, backendRoles, customDomainTags,
    region, provider);

new aws.s3.BucketPolicy(name("ui-policy"), {
    bucket: s3Bucket.id,
    policy: pulumi.all([s3Bucket.arn, distribution.arn, custom?.distribution.arn])
        .apply(([bucketArn, distributionArn, customArn]) => JSON.stringify({
        Version: "2012-10-17",
        Statement: [{
            Sid: "AllowCloudFrontReadOnly",
            Effect: "Allow",
            Principal: { Service: "cloudfront.amazonaws.com" },
            Action: ["s3:GetObject"],
            Resource: `${bucketArn}/*`,
            Condition: { StringEquals: { "AWS:SourceArn": customArn ? [distributionArn, customArn] : distributionArn } }
        }]
    }))
}, { provider });

for (const file of walk(manifest.UiDirectory)) {
    const key = relative(manifest.UiDirectory, file).split(sep).join("/");
    new aws.s3.BucketObjectv2(`${name("ui-object")}-${createHash("sha1").update(key).digest("hex").slice(0, 12)}`, {
        bucket: s3Bucket.id,
        key,
        source: new pulumi.asset.FileAsset(file),
        contentType: contentType(file),
        cacheControl: uiCacheControl(key)
    }, { provider });
}

export const applicationName = appName;
export const deploymentTarget = target;
export const deploymentRegion = region;
export const uiBucketName = s3Bucket.bucket;
export const entrypoint = site ? pulumi.interpolate`https://${site.domain}` : pulumi.interpolate`https://${distribution.domainName}`;
/** The records that the domain's DNS provider needs, without a proxy in front of them. */
export const dnsRecords = site?.connect(distribution.domainName);
export const apiOriginsOutput = Object.fromEntries(backendResources.map(item => [item.name, item.url]));
export const backendNames = backendResources.map(item => item.function.name);
export const customDomainTarget = custom?.connections.routingEndpoint;
export const neonProjectId = neonDatabase?.projectId;
export const cognitoUserPoolId = cognito?.pool.id;
export const cognitoClientId = cognito?.client.id;
export const cognitoIssuer = cognito?.issuer;
export const cognitoLoginUrl = cognito?.loginUrl;
export const cognitoDomainPrefix = cognito?.domain.domain;

function createBackend(backend: DeploymentBackend) {
    const safe = backend.Name.toLowerCase().replace(/[^a-z0-9-]/g, "-").replace(/-+/g, "-").replace(/^-|-$/g, "");
    if (!safe) throw new Error("Backend names must contain at least one letter or digit.");
    const role = new aws.iam.Role(name(`${safe}-execution`), {
        assumeRolePolicy: aws.iam.assumeRolePolicyForPrincipal({ Service: "lambda.amazonaws.com" }),
        tags: { application: appName, managedBy: "omny-core-aspire" }
    }, { provider });
    backendRoles.push(role);
    new aws.iam.RolePolicyAttachment(name(`${safe}-logs`), {
        role: role.name,
        policyArn: "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
    }, { provider });
    const xrayPolicy = target === "aws"
        ? new aws.iam.RolePolicyAttachment(name(`${safe}-xray`), {
            role: role.name,
            policyArn: "arn:aws:iam::aws:policy/AWSXRayDaemonWriteAccess"
        }, { provider })
        : undefined;
    const vpcPolicy = managedDatabase
        ? new aws.iam.RolePolicyAttachment(name(`${safe}-network-access`), {
            role: role.name,
            policyArn: "arn:aws:iam::aws:policy/service-role/AWSLambdaVPCAccessExecutionRole"
        }, { provider })
        : undefined;
    const collectorLayer = target === "aws"
        ? (process.env.OMNY_ADOT_COLLECTOR_LAYER_ARN ??
            pulumi.interpolate`arn:aws:lambda:${region}:901920570463:layer:aws-otel-collector-${architecture === "arm64" ? "arm64" : "amd64"}-ver-1-166-0:1`)
        : undefined;
    const environment: Record<string, pulumi.Input<string>> = {
        ...manifest.Environment,
        ASPNETCORE_ENVIRONMENT: manifest.Environment.ASPNETCORE_ENVIRONMENT ?? "Production",
        ...(originSecret ? { OMNY_ORIGIN_SECRET: originSecret } : {}),
        OMNY_TRACE_SAMPLING_RATE: String(manifest.TraceSamplingRate),
        OTEL_SERVICE_NAME: name(safe),
        ...(target === "aws" ? {
            OPENTELEMETRY_COLLECTOR_CONFIG_URI: "/var/task/collector.yaml",
            OTEL_EXPORTER_OTLP_ENDPOINT: "http://127.0.0.1:4318",
            OTEL_EXPORTER_OTLP_PROTOCOL: "http/protobuf"
        } : {
            // Containers cannot reach the emulator through localhost. This is its alias on the shared Docker network.
            AWS_ENDPOINT_URL_SQS: "http://aws-local:4566",
            AWS_ENDPOINT_URL_DYNAMODB: "http://aws-local:4566"
        })
    };
    if (manifest.PublicDomain) environment.OMNY_PUBLIC_DOMAIN = manifest.PublicDomain;
    if (customDomains) environment.OMNY_CUSTOM_DOMAINS_PARAMETER = customDomainParameter;
    if (cognito) {
        environment.OMNY_DEFAULT_OIDC_ISSUER = cognito.issuer;
        environment.OMNY_DEFAULT_OIDC_AUDIENCE = cognito.client.id;
        environment.OMNY_OIDC_CLIENT_ID = cognito.client.id;
        environment.OMNY_OIDC_CALLBACK_URL = pulumi.interpolate`https://${publicDomain}/auth/oidc/callback`;
        environment.OMNY_OIDC_LOGIN_URL = cognito.loginUrl;
        environment.OMNY_OIDC_LOGOUT_URL = pulumi.interpolate`https://${publicDomain}/auth/oidc/signed-out`;
        // The application adds invited people to this pool. They sign in with a code, so email has to work.
        if (applicationEmail) environment.OMNY_USER_POOL_ID = cognito.pool.id;
        if (bootstrapToken) environment.OMNY_INITIAL_TENANT_BOOTSTRAP_TOKEN = bootstrapToken;
    }
    if (managedDatabase) {
        environment.OMNY_DATABASE = managedDatabase.connectionString;
    } else if (neonDatabase) {
        environment.OMNY_DATABASE = pulumi.secret(neonDatabase.connectionString.apply(npgsqlConnectionString));
    }
    if (manifest.DatabaseMode !== "none" && manifest.DatabaseScripts.length > 0) {
        environment.OMNY_DB_NAME = manifest.DatabaseName;
        environment.OMNY_DB_SCRIPTS = "/var/task/migrations";
    }
    for (const [key, sourceName] of Object.entries(manifest.EnvironmentReferences)) {
        if ((managedDatabase || neonDatabase) && key === "OMNY_DATABASE") continue;
        const value = process.env[sourceName];
        if (value === undefined)
            throw new Error(`Backend environment '${key}' references missing host variable '${sourceName}'.`);
        environment[key] = pulumi.secret(value);
    }
    if (applicationEmail) {
        environment.OMNY_EMAIL_FROM = applicationEmail;
        environment.OMNY_EMAIL_REGION = manifest.EmailRegion ?? region;
    }
    if (emailEvents) environment.OMNY_EMAIL_CONFIGURATION_SET = emailEvents.configurationSetName;
    if (cacheTable && cachePolicy) {
        environment.OMNY_CACHE_TABLE = cacheTable.name;
        new aws.iam.RolePolicy(name(`${safe}-cache`), { role: role.id, policy: cachePolicy }, { provider });
    }
    const tags = { application: appName, managedBy: "omny-core-aspire", target };
    const code = uploadPackage(safe, resolve(backend.ArtifactDirectory));
    const layers = collectorLayer ? [collectorLayer] : [];
    const emailPolicy = applicationEmail && target === "aws" ? sendEmailPolicy(applicationEmail) : undefined;
    if (emailPolicy) new aws.iam.RolePolicy(name(`${safe}-email`), { role: role.id, policy: emailPolicy }, { provider });
    const accountsPolicy = cognito && applicationEmail ? pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
        Effect: "Allow", Action: "cognito-idp:AdminCreateUser", Resource: cognito.pool.arn
    }] }) : undefined;
    if (accountsPolicy) new aws.iam.RolePolicy(name(`${safe}-accounts`), { role: role.id, policy: accountsPolicy }, { provider });
    const logs = target === "aws" ? lambdaLogGroup(safe, `${appName}-`, { provider }) : undefined;
    // The event functions reuse this backend's archive and settings. OMNY_EVENT_CONSUMER selects their role.
    const events = manifest.EventBackend === backend.Name ? addEventDelivery({
        apiRole: role, artifact: code, variables: environment, layers, architecture, memoryMb: 512,
        vpcConfig: managedDatabase?.vpcConfig, namePrefix: `${appName}-`, tags, provider,
        handlerPolicies: { ...(emailPolicy ? { email: emailPolicy } : {}), ...(accountsPolicy ? { accounts: accountsPolicy } : {}),
            ...(cachePolicy ? { cache: cachePolicy } : {}) },
        operations: target === "aws",
        alarmActions, detailedAlarms: !minimumCost
    }) : undefined;
    if (logs) events?.subscribeRecovery(safe, logs);
    if (events && emailEvents) routeEmailFeedback(events.defaultQueue, emailEvents);
    // Generated names cannot collide with functions that this stack does not own.
    const lambda = new aws.lambda.Function(name(safe), {
        role: role.arn,
        runtime: "provided.al2023",
        handler: "bootstrap",
        architectures: [architecture],
        ...code,
        layers,
        tracingConfig: { mode: target === "aws" ? "Active" : "PassThrough" },
        loggingConfig: { ...(logs ? { logGroup: logs.name } : {}), logFormat: "Text" },
        timeout: manifest.BackendTimeoutSeconds,
        memorySize: manifest.BackendMemoryMb,
        ...(managedDatabase ? { vpcConfig: managedDatabase.vpcConfig } : {}),
        environment: { variables: { ...environment, ...events?.variables } },
        tags
    }, { provider, dependsOn: [xrayPolicy, vpcPolicy, events?.apiSend].filter(item => item !== undefined) });
    if (logs) lambdaAlarms(name(safe), lambda.name, alarmActions, manifest.BackendTimeoutSeconds * 1000,
        { provider }, !minimumCost);
    if (minimumCost) return { name: safe, function: lambda, ...addFunctionUrl(name(safe), lambda, target, provider) };
    const api = new aws.apigatewayv2.Api(name(`${safe}-http`), {
        name: name(`${safe}-http`),
        protocolType: "HTTP"
    }, { provider });
    const integration = new aws.apigatewayv2.Integration(name(`${safe}-integration`), {
        apiId: api.id,
        integrationType: "AWS_PROXY",
        integrationUri: lambda.invokeArn,
        payloadFormatVersion: "2.0",
        timeoutMilliseconds: 29000
    }, { provider });
    new aws.apigatewayv2.Route(name(`${safe}-default-route`), {
        apiId: api.id,
        routeKey: "$default",
        target: pulumi.interpolate`integrations/${integration.id}`
    }, { provider });
    new aws.apigatewayv2.Stage(name(`${safe}-default-stage`), {
        apiId: api.id,
        name: "$default",
        autoDeploy: true
    }, { provider });
    new aws.lambda.Permission(name(`${safe}-invoke`), {
        action: "lambda:InvokeFunction",
        function: lambda.name,
        principal: "apigateway.amazonaws.com",
        sourceArn: pulumi.interpolate`${api.executionArn}/*/*`
    }, { provider });
    const endpoint = api.apiEndpoint.apply(value => new URL(value));
    return {
        name: safe,
        function: lambda,
        url: api.apiEndpoint,
        domainName: endpoint.apply(value => value.hostname),
        originPath: endpoint.apply(value => value.pathname === "/" ? undefined : value.pathname)
    };
}

// Feedback joins the event queue, so it has the same retries and dead-letter alarm as other events.
function routeEmailFeedback(queue: aws.sqs.Queue, configurationSet: aws.sesv2.ConfigurationSet) {
    const rule = new aws.cloudwatch.EventRule(name("email-feedback"), {
        eventPattern: configurationSet.configurationSetName.apply(set => JSON.stringify({
            source: ["aws.ses"],
            "detail-type": ["Email Bounced", "Email Complaint Received", "Email Rejected"],
            detail: { mail: { tags: { "ses:configuration-set": [set] } } }
        }))
    }, { provider });
    new aws.sqs.QueuePolicy(name("email-feedback"), {
        queueUrl: queue.url,
        policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
            Effect: "Allow", Principal: { Service: "events.amazonaws.com" }, Action: "sqs:SendMessage",
            Resource: queue.arn, Condition: { ArnEquals: { "aws:SourceArn": rule.arn } }
        }] })
    }, { provider });
    new aws.cloudwatch.EventTarget(name("email-feedback"), { rule: rule.name, arn: queue.arn }, { provider });
}

function sendEmailPolicy(from: string) {
    const account = aws.getCallerIdentityOutput({}, { provider }).accountId;
    // The identity can be the address or its domain, so limit the sender instead of the identity.
    return pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
        Effect: "Allow", Action: "ses:SendEmail",
        Resource: [pulumi.interpolate`arn:aws:ses:${manifest.EmailRegion ?? region}:${account}:identity/*`,
            pulumi.interpolate`arn:aws:ses:${manifest.EmailRegion ?? region}:${account}:configuration-set/*`],
        Condition: { StringEquals: { "ses:FromAddress": from.match(/<([^>]+)>/)?.[1] ?? from } }
    }] });
}

function walk(directory: string): string[] {
    return readdirSync(directory, { withFileTypes: true }).flatMap(entry => {
        const path = join(directory, entry.name);
        return entry.isDirectory() ? walk(path) : [path];
    });
}

function contentType(file: string): string {
    const extension = extname(file).toLowerCase();
    const types: Record<string, string> = {
        ".css": "text/css; charset=utf-8",
        ".html": "text/html; charset=utf-8",
        ".ico": "image/x-icon",
        ".js": "text/javascript; charset=utf-8",
        ".json": "application/json; charset=utf-8",
        ".png": "image/png",
        ".svg": "image/svg+xml",
        ".wasm": "application/wasm",
        ".webp": "image/webp",
        ".woff": "font/woff",
        ".woff2": "font/woff2"
    };
    return types[extension] ?? "application/octet-stream";
}

function required(name: string): string {
    const value = process.env[name];
    if (!value) throw new Error(`Set ${name}.`);
    return value;
}
