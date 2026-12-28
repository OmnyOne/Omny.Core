import { readFileSync } from "node:fs";
import * as aws from "@pulumi/aws";
import * as cloudflare from "@pulumi/cloudflare";
import * as pulumi from "@pulumi/pulumi";
import { addEventDelivery, lambdaLogGroup } from "./events.js";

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
if (!fallback || !apiRoutes.length || routes.some(route => route.Frontend && route !== fallback)
    || new Set(apiRoutes.map(route => route.Origin)).size !== 1) {
    throw new Error("Deployment currently supports one /** frontend and one API origin.");
}

const accountId = required("CLOUDFLARE_ACCOUNT_ID");
const pagesName = required("OMNY_PAGES_PROJECT");
const pages = new cloudflare.PagesProject("ui", { accountId, name: pagesName, productionBranch: "main" });
const pagesDomain = pages.name.apply(name => `${name}.pages.dev`);
const cloud = target === "aws" ? deployAws() : deployCloudflare();
export const entrypoint = cloud.entrypoint;
export const databaseId = cloud.databaseId;
export const dnsTarget = cloud.target;
export const pagesProject = pages.name;

function deployAws() {
    const domain = required("OMNY_PUBLIC_DOMAIN");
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
    const database = config.requireSecret("database");
    const tenantConfiguration = config.getSecret("tenants") ?? pulumi.secret(JSON.stringify({ [domain]: { id: "sample" } }));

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
    const outbox = addEventDelivery(role, database, vpcConfig, config.getSecret("tenantDatabases") ?? "{}", telemetry);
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
            ...outbox.variables,
            ...telemetry.variables,
            OTEL_SERVICE_NAME: "omny-api",
            OMNY_ORIGIN_SECRET: originSecret,
            OMNY_TENANTS_JSON: tenantConfiguration
        } }
    }, { dependsOn: [executionPolicy, outbox.apiSend, tracePolicy] });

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
    const apiOrigin = "api";
    const pagesOrigin = "pages";
    const httpsOrigin = { httpPort: 80, httpsPort: 443, originProtocolPolicy: "https-only", originSslProtocols: ["TLSv1.2"] };
    const cdn = new aws.cloudfront.Distribution("entrypoint", {
        enabled: true,
        aliases: [domain],
        defaultRootObject: "index.html",
        origins: [
            { originId: pagesOrigin, domainName: pagesDomain, customOriginConfig: httpsOrigin },
            { originId: apiOrigin, domainName: api.apiEndpoint.apply(endpoint => new URL(endpoint).hostname),
                customOriginConfig: httpsOrigin, customHeaders: [{ name: "X-Omny-Origin-Secret", value: originSecret }] }
        ],
        defaultCacheBehavior: {
            targetOriginId: pagesOrigin, viewerProtocolPolicy: "redirect-to-https",
            allowedMethods: ["GET", "HEAD", "OPTIONS"], cachedMethods: ["GET", "HEAD"], compress: true,
            cachePolicyId: "658327ea-f89d-4fab-a63d-7e88639e58f6"
        },
        orderedCacheBehaviors: apiRoutes.map(route => ({
            pathPattern: route.Pattern,
            targetOriginId: apiOrigin, viewerProtocolPolicy: "redirect-to-https",
            allowedMethods: ["GET", "HEAD", "OPTIONS", "PUT", "POST", "PATCH", "DELETE"],
            cachedMethods: ["GET", "HEAD"],
            cachePolicyId: "4135ea2d-6df8-44a3-9df3-4b5a84be39ad",
            originRequestPolicyId: "b689b0a8-53d0-40ab-baf2-68738e2966ac",
            functionAssociations: [{ eventType: "viewer-request", functionArn: viewerHost.arn }]
        })),
        restrictions: { geoRestriction: { restrictionType: "none" } },
        viewerCertificate: { acmCertificateArn: certificate, sslSupportMethod: "sni-only", minimumProtocolVersion: "TLSv1.2_2021" }
    });
    return { entrypoint: `https://${domain}`, target: cdn.domainName, databaseId: undefined };
}

function deployCloudflare() {
    const database = new cloudflare.D1Database("db", { accountId, name: required("OMNY_D1_DATABASE") });
    const domain = required("OMNY_PUBLIC_DOMAIN");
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
