import { resolve } from "node:path";
import { tmpdir } from "node:os";
import {
    CacheType,
    createBuilder,
    OmnyApplicationRuntime,
    TestDbNameApproach,
    type OmnyAppHostDefinition,
    type OmnyApplicationDefinition
} from "./.aspire/modules/aspire.mjs";
import { routeDeclarations } from "./routes.mts";

const builder = await createBuilder();
const sampling = Number(process.env.OMNY_TRACE_SAMPLING_RATE ?? "0.1");
if (!Number.isFinite(sampling) || sampling < 0 || sampling > 1)
    throw new Error("OMNY_TRACE_SAMPLING_RATE must be between 0 and 1.");
const runId = process.env.OMNY_TEST_RUN_ID?.replaceAll("-", "");
if (runId && !/^[a-f0-9]{32}$/i.test(runId)) throw new Error("OMNY_TEST_RUN_ID must be a UUID");
const gatewayPort = Number(process.env.OMNY_GATEWAY_PORT ?? "5080");
if (!Number.isInteger(gatewayPort) || gatewayPort < 1 || gatewayPort > 65535)
    throw new Error("OMNY_GATEWAY_PORT must be a valid TCP port.");
const cognitoConfig = process.env.OMNY_COGNITO_CONFIG_FILE
    ?? resolve(tmpdir(), `omny-cognito-${process.env.OMNY_TEST_RUN_ID ?? "local"}.json`);
const oidcCallbackUrl = `http://localhost:${gatewayPort}/auth/oidc/callback`;
const applications: OmnyApplicationDefinition[] = [
    {
        name: "api",
        runtime: OmnyApplicationRuntime.Dotnet,
        patterns: routeDeclarations.filter(route => route.Origin === "api").map(route => route.Pattern),
        projectPath: "../ApiHost/Omny.Sample.ApiHost.csproj",
        usesPlatformDatabase: process.env.OMNY_PLATFORM_DB_NAME !== undefined,
        environment: {
            OMNY_COGNITO_CONFIG_FILE: cognitoConfig,
            OMNY_OIDC_CALLBACK_URL: oidcCallbackUrl,
            NODE_USE_SYSTEM_CA: "1",
            OMNY_SQS_LOCAL_QUEUE_NAME: "omny-visits"
        }
    }
];

if (process.env.OMNY_ENABLE_TYPESCRIPT !== "0"
    && (process.env.OMNY_EXPORT_ROUTES_ONLY !== "1" || process.env.OMNY_EXPORT_TYPESCRIPT === "1")) {
    applications.push({
        name: "typescript",
        runtime: OmnyApplicationRuntime.TypeScript,
        patterns: routeDeclarations.filter(route => route.Origin === "typescript").map(route => route.Pattern),
        projectPath: "../TypeScript",
        usesPlatformDatabase: process.env.OMNY_PLATFORM_DB_NAME !== undefined,
        environment: {
            OMNY_COGNITO_CONFIG_FILE: cognitoConfig,
            NODE_USE_SYSTEM_CA: "1"
        },
        environmentReferences: { OMNY_TENANT_API: "api" }
    });
}

const useReact = process.env.OMNY_FRONTEND === "react";
applications.push({
    name: "ui",
    runtime: useReact ? OmnyApplicationRuntime.TypeScript : OmnyApplicationRuntime.Dotnet,
    patterns: routeDeclarations.filter(route => route.Origin === "ui").map(route => route.Pattern),
    projectPath: useReact ? "../React" : "../Blazor/Omny.Sample.Blazor.csproj",
    isFrontend: true
});

const definition: OmnyAppHostDefinition = {
    gatewayPort,
    traceSamplingRate: sampling,
    awsEmulator: {
        bootstrap: {
            name: "cognito-setup",
            command: "node",
            workingDirectory: "../Cognito",
            arguments: ["bootstrap.mjs"],
            region: "us-east-1",
            endpointEnvironmentVariable: "OMNY_COGNITO_ENDPOINT",
            environment: {
                OMNY_COGNITO_CONFIG_FILE: cognitoConfig,
                OMNY_OIDC_CALLBACK_URL: oidcCallbackUrl,
                NODE_USE_SYSTEM_CA: "1"
            }
        }
    },
    postgres: {
        dbName: "visits",
        platformDbName: process.env.OMNY_PLATFORM_DB_NAME,
        domainMigrationFiles: ["001_visits.sql", "002_outbox.sql", "003_scheduling.sql"],
        platformMigrationFiles: ["004_tenants.sql", "005_auth_sessions.sql", "006_session_cleanup.sql", "007_revoke_auth_sessions.sql"],
        testDbNameApproach: TestDbNameApproach.Test_Prefix_Then_Per_Run_Guid,
        migrationProject: "../../src/Omny.Core.Postgres/Omny.Core.Postgres.csproj",
        scriptsDirectory: "../Api/migrations"
    },
    cache: process.env.OMNY_ENABLE_CACHES === "1"
        ? { persistentCache: CacheType.DynamoDB, temporaryCache: CacheType.Redis }
        : undefined,
    applications
};

await builder.addOmnyApplication(definition);
if (process.env.OMNY_EXPORT_ROUTES_ONLY !== "1")
    await builder.build().run();
