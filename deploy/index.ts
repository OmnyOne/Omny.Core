import { readFileSync } from "node:fs";
import * as aws from "@pulumi/aws";
import * as cloudflare from "@pulumi/cloudflare";
import * as pulumi from "@pulumi/pulumi";
import { addEventDelivery, lambdaLogGroup } from "./events.js";
import { lambdaAlarms } from "./monitoring.js";
import { defaultNeonPgVersion, NeonDatabase, npgsqlConnectionString } from "./neon.js";
import { addCognitoApplication } from "./cognito.js";
import { apiOriginId, apiOriginsForRoutes, cloudFrontApiRouteTarget, parseApiOriginEndpoints } from "./origins.js";

const config = new pulumi.Config();
const target = process.env.OMNY_DEPLOY_TARGET ?? "aws";
if (target !== "aws" && target !== "cloudflare") throw new Error("OMNY_DEPLOY_TARGET must be aws or cloudflare.");

type Route = { Origin: string; Pattern: string; Frontend: boolean };
const manifest = JSON.parse(readFileSync(required("OMNY_ROUTE_MANIFEST"), "utf8")) as
    Route[] | { Routes: Route[]; TraceSamplingRate: number };
const routes = Array.isArray(manifest) ? manifest : manifest.Routes;
const samplingRate = Array.isArray(manifest) ? 0.1 : manifest.TraceSamplingRate;
const fallback = routes.find(route => route.Pattern === "/**" && route.Frontend);
const apiRoutes = routes.filter(route => !route.Frontend);
if (!fallback || !apiRoutes.length || routes.some(route => route.Frontend && route !== fallback)) {
    throw new Error("Deployment requires one /** frontend and at least one API route.");
}

const accountId = required("CLOUDFLARE_ACCOUNT_ID");
const pagesName = required("OMNY_PAGES_PROJECT");
const pages = new cloudflare.PagesProject("ui", { accountId, name: pagesName, productionBranch: "main" });
const pagesDomain = pages.name.apply(name => `${name}.pages.dev`);
const publicDomain = required("OMNY_PUBLIC_DOMAIN");
const stack = pulumi.getStack();
const cognitoPrefix = config.get("cognitoDomainPrefix") ??
    `${pagesName}-${stack}`.toLowerCase().replace(/[^a-z0-9-]+/g, "-").replace(/^-+|-+$/g, "").slice(0, 63).replace(/-+$/g, "");
const cognito = addCognitoApplication(publicDomain, cognitoPrefix, stack);
const cloud = target === "aws" ? deployAws() : deployCloudflare();
export const entrypoint = cloud.entrypoint;
export const databaseId = cloud.databaseId;
export const dnsTarget = cloud.target;
export const pagesProject = pages.name;
export const cognitoUserPoolId = cognito.pool.id;
export const cognitoClientId = cognito.client.id;
export const cognitoIssuer = cognito.issuer;
export const cognitoLoginUrl = cognito.loginUrl;
export const neonProjectId = "neonProjectId" in cloud ? cloud.neonProjectId : undefined;
export const neonBranchId = "neonBranchId" in cloud ? cloud.neonBranchId : undefined;
export const alarmNames = "alarmNames" in cloud ? cloud.alarmNames : [];

function deployAws() {
    const domain = publicDomain;
    const certificate = required("OMNY_ACM_CERTIFICATE_ARN");
    const adapter = required("OMNY_LAMBDA_ADAPTER_LAYER_ARN");
    const artifact = required("OMNY_LAMBDA_ZIP");
    const subnetIds = commaSeparated(process.env.OMNY_VPC_SUBNET_IDS);
    const securityGroupIds = commaSeparated(process.env.OMNY_VPC_SECURITY_GROUP_IDS);
    if (Boolean(subnetIds.length) !== Boolean(securityGroupIds.length)) {
        throw new Error("Set both OMNY_VPC_SUBNET_IDS and OMNY_VPC_SECURITY_GROUP_IDS for VPC access.");
    }
    const vpcConfig = subnetIds.length ? { subnetIds, securityGroupIds } : undefined;
    const originSecret = config.requireSecret("originSecret");
    const alarmTopicArn = config.get("alarmTopicArn");
    if (alarmTopicArn && !/^arn:[^:]+:sns:[^:]+:\d{12}:.+$/.test(alarmTopicArn))
        throw new Error("alarmTopicArn must be an SNS topic ARN in an AWS region.");
    const alarmActions = alarmTopicArn ? [alarmTopicArn] : [];
    let database = config.getSecret("database");
    let neonDatabase: NeonDatabase | undefined;
    if (!database) {
        neonDatabase = provisionNeonDatabase();
        database = pulumi.secret(neonDatabase.connectionString.apply(npgsqlConnectionString));
    }
    const tenantConfiguration = config.getSecret("tenants") ?? pulumi.secret("{}");
    const managedOriginName = process.env.OMNY_MANAGED_API_ORIGIN ?? "api";
    const externalOrigins = parseApiOriginEndpoints(process.env.OMNY_API_ORIGINS_JSON ?? "{}");
    const originNames = apiOriginsForRoutes(apiRoutes.map(route => route.Origin), managedOriginName, externalOrigins);

    const role = new aws.iam.Role("api-role", {
        assumeRolePolicy: aws.iam.assumeRolePolicyForPrincipal({ Service: "lambda.amazonaws.com" })
    });
    const executionPolicy = new aws.iam.RolePolicyAttachment("api-execution", {
        role: role.name,
        policyArn: vpcConfig
            ? "arn:aws:iam::aws:policy/service-role/AWSLambdaVPCAccessExecutionRole"
            : "arn:aws:iam::aws:policy/service-role/AWSLambdaBasicExecutionRole"
    });
    const region = aws.getRegionOutput().region;
    const layer = process.env.OMNY_ADOT_COLLECTOR_LAYER_ARN ??
        pulumi.interpolate`arn:aws:lambda:${region}:901920570463:layer:aws-otel-collector-arm64-ver-1-166-0:1`;
    const telemetry = {
        layers: [layer],
        variables: {
            OMNY_TRACE_SAMPLING_RATE: String(samplingRate),
            OTEL_EXPORTER_OTLP_ENDPOINT: "http://127.0.0.1:4318",
            OTEL_EXPORTER_OTLP_PROTOCOL: "http/protobuf",
            OPENTELEMETRY_COLLECTOR_CONFIG_URI: "/var/task/collector.yaml"
        }
    };
    const tracePolicy = new aws.iam.RolePolicyAttachment("api-tracing", {
        role: role.name, policyArn: "arn:aws:iam::aws:policy/AWSXRayDaemonWriteAccess"
    });
    const eventArtifact = process.env.OMNY_EVENT_LAMBDA_ZIP;
    if (!eventArtifact) throw new Error("Set OMNY_EVENT_LAMBDA_ZIP to the native event handler archive.");
    const databases = {
        OMNY_DATABASE: database,
        OMNY_TENANT_DATABASES_JSON: config.getSecret("tenantDatabases") ?? "{}"
    };
    const outbox = addEventDelivery({
        apiRole: role, artifact: eventArtifact, handlers: JSON.parse(process.env.OMNY_EVENT_HANDLERS ?? "{}"),
        variables: { ...databases, ...telemetry.variables }, layers: telemetry.layers, vpcConfig, alarmActions
    });
    const apiLogs = lambdaLogGroup("api");
    outbox.subscribeRecovery("api", apiLogs);
    const lambda = new aws.lambda.Function("api", {
        role: role.arn,
        runtime: "dotnet10",
        handler: "run.sh",
        architectures: ["arm64"],
        code: new pulumi.asset.FileArchive(artifact),
        layers: [adapter, ...telemetry.layers],
        tracingConfig: { mode: "Active" },
        loggingConfig: { logGroup: apiLogs.name, logFormat: "Text" },
        timeout: 15,
        memorySize: 512,
        vpcConfig,
        environment: { variables: {
            AWS_LAMBDA_EXEC_WRAPPER: "/opt/bootstrap",
            AWS_LWA_PORT: "8080",
            AWS_LWA_READINESS_CHECK_PATH: "/_omny/lambda",
            ASPNETCORE_HTTP_PORTS: "8080",
            ...databases,
            ...outbox.variables,
            ...telemetry.variables,
            OTEL_SERVICE_NAME: "omny-api",
            OMNY_ORIGIN_SECRET: originSecret,
            OMNY_DEFAULT_OIDC_ISSUER: cognito.issuer,
            OMNY_DEFAULT_OIDC_AUDIENCE: cognito.client.id,
            OMNY_OIDC_CLIENT_ID: cognito.client.id,
            OMNY_OIDC_CALLBACK_URL: pulumi.interpolate`https://${domain}/auth/oidc/callback`,
            OMNY_OIDC_LOGIN_URL: cognito.loginUrl,
            OMNY_OIDC_LOGOUT_URL: pulumi.interpolate`https://${domain}/`,
            OMNY_TENANTS_JSON: tenantConfiguration
        } }
    }, { dependsOn: [executionPolicy, outbox.apiSend, tracePolicy] });
    const alarms = [...lambdaAlarms("api", lambda.name, alarmActions), ...outbox.alarms];

    const api = new aws.apigatewayv2.Api("api-http", { protocolType: "HTTP" });
    const integration = new aws.apigatewayv2.Integration("api-integration", {
        apiId: api.id,
        integrationType: "AWS_PROXY",
        integrationUri: lambda.invokeArn,
        payloadFormatVersion: "2.0"
    });
    new aws.apigatewayv2.Route("api-default", {
        apiId: api.id, routeKey: "$default", target: pulumi.interpolate`integrations/${integration.id}`
    });
    new aws.apigatewayv2.Stage("api-default", { apiId: api.id, name: "$default", autoDeploy: true });
    new aws.lambda.Permission("api-invoke", {
        action: "lambda:InvokeFunction",
        function: lambda.name,
        principal: "apigateway.amazonaws.com",
        sourceArn: pulumi.interpolate`${api.executionArn}/*/*`
    });

    const viewerHost = new aws.cloudfront.Function("tenant-domain", {
        runtime: "cloudfront-js-2.0",
        publish: true,
        code: `function handler(event) {
            var request = event.request;
            request.headers["x-omny-tenant-domain"] = { value: request.headers.host.value };
            delete request.headers["x-omny-origin-secret"];
            return request;
        }`
    });
    const pagesOrigin = "pages";
    const httpsOrigin = { httpPort: 80, httpsPort: 443, originProtocolPolicy: "https-only", originSslProtocols: ["TLSv1.2"] };
    const apiOriginDefinitions = originNames.map(name => name === managedOriginName
        ? { originId: apiOriginId(name), domainName: api.apiEndpoint.apply(endpoint => new URL(endpoint).hostname),
            customOriginConfig: httpsOrigin, customHeaders: [{ name: "X-Omny-Origin-Secret", value: originSecret }] }
        : { originId: apiOriginId(name), domainName: externalOrigins[name]!.domainName,
            ...(externalOrigins[name]!.originPath ? { originPath: externalOrigins[name]!.originPath } : {}),
            customOriginConfig: httpsOrigin, customHeaders: [{ name: "X-Omny-Origin-Secret", value: originSecret }] });
    const cachingDisabled = "4135ea2d-6df8-44a3-9df3-4b5a84be39ad";
    const cdn = new aws.cloudfront.Distribution("entrypoint", {
        enabled: true,
        aliases: [domain],
        defaultRootObject: "index.html",
        origins: [
            { originId: pagesOrigin, domainName: pagesDomain, customOriginConfig: httpsOrigin },
            ...apiOriginDefinitions
        ],
        defaultCacheBehavior: {
            targetOriginId: pagesOrigin, viewerProtocolPolicy: "redirect-to-https",
            allowedMethods: ["GET", "HEAD", "OPTIONS"], cachedMethods: ["GET", "HEAD"], compress: true,
            cachePolicyId: cachingDisabled
        },
        orderedCacheBehaviors: apiRoutes.map(route => ({
            ...cloudFrontApiRouteTarget(route.Origin, route.Pattern, originNames),
            viewerProtocolPolicy: "redirect-to-https",
            allowedMethods: ["GET", "HEAD", "OPTIONS", "PUT", "POST", "PATCH", "DELETE"],
            cachedMethods: ["GET", "HEAD"],
            cachePolicyId: cachingDisabled,
            originRequestPolicyId: "b689b0a8-53d0-40ab-baf2-68738e2966ac",
            functionAssociations: [{ eventType: "viewer-request", functionArn: viewerHost.arn }]
        })),
        restrictions: { geoRestriction: { restrictionType: "none" } },
        viewerCertificate: { acmCertificateArn: certificate, sslSupportMethod: "sni-only", minimumProtocolVersion: "TLSv1.2_2021" }
    });
    return {
        entrypoint: `https://${domain}`, target: cdn.domainName, databaseId: undefined,
        alarmNames: alarms.map(alarm => alarm.name),
        ...(neonDatabase ? { neonProjectId: neonDatabase.projectId, neonBranchId: neonDatabase.branchId } : {})
    };
}

function provisionNeonDatabase() {
    const stack = pulumi.getStack();
    const projectName = config.require("neonProjectName");
    const branchName = config.get("neonBranchName") ?? `omny-${stack.toLowerCase().replace(/[^a-z0-9-]+/g, "-").replace(/^-+|-+$/g, "")}`;
    return new NeonDatabase("neon-database", {
        apiKey: config.requireSecret("neonApiKey"),
        orgId: config.require("neonOrgId"),
        regionId: config.require("neonRegionId"),
        projectName,
        branchName,
        databaseName: config.get("neonDatabaseName") ?? "neondb",
        roleName: config.get("neonRoleName") ?? "neondb_owner",
        pgVersion: config.getNumber("neonPgVersion") ?? defaultNeonPgVersion,
        pooled: true,
        minCu: config.getNumber("neonMinCu") ?? 0.25,
        maxCu: config.getNumber("neonMaxCu") ?? 2,
        suspendTimeoutSeconds: config.getNumber("neonSuspendTimeoutSeconds") ?? 300,
        deleteProjectOnDestroy: config.getBoolean("deleteNeonProjectOnDestroy") ?? true
    }, {
        protect: config.getBoolean("protectNeonProject") ?? ["prod", "production"].includes(stack.toLowerCase())
    });
}

function deployCloudflare() {
    const database = new cloudflare.D1Database("db", { accountId, name: required("OMNY_D1_DATABASE") });
    const domain = publicDomain;
    const zoneId = required("CLOUDFLARE_ZONE_ID");
    const dns = new cloudflare.DnsRecord("ui-dns", {
        zoneId, name: domain, type: "CNAME", content: pagesDomain, proxied: true, ttl: 1
    });
    new cloudflare.PagesDomain("ui-domain", { accountId, projectName: pages.name, name: domain }, { dependsOn: dns });
    const worker = process.env.OMNY_WORKER_NAME;
    if (worker) {
        for (const route of apiRoutes) {
            new cloudflare.WorkersRoute(`worker-${route.Pattern}`, {
                zoneId, pattern: domain + route.Pattern, script: worker
            }, { dependsOn: dns });
        }
    }
    return { entrypoint: `https://${domain}`, target: pagesDomain, databaseId: database.id };
}

function commaSeparated(value?: string): string[] {
    return (value ?? "").split(",").map(part => part.trim()).filter(Boolean);
}

function required(name: string): string {
    const value = process.env[name];
    if (!value) throw new Error(`Set ${name}.`);
    return value;
}
