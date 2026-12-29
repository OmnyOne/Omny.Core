import { fileURLToPath } from "node:url";
import { dirname, resolve } from "node:path";
import { tmpdir } from "node:os";
import { writeFileSync } from "node:fs";
import { createBuilder, OtlpProtocol } from "./.aspire/modules/aspire.mjs";
import { deploymentManifest, orderedRoutes, routeDeclarations, toYarpPattern } from "./routes.mts";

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
    ?? resolve(tmpdir(), `omny-cognito-${runId ?? "local"}.json`);
const oidcCallbackUrl = `http://localhost:${gatewayPort}/auth/oidc/callback`;
const databaseName = runId ? `test_visits_${runId}` : "visits";
const postgres = await builder.addPostgres("postgres").withImageTag("18.3");
const database = await postgres.addDatabase("omny-db", { databaseName });
const platformDatabaseName = process.env.OMNY_PLATFORM_DB_NAME
    ? (runId ? `test_${process.env.OMNY_PLATFORM_DB_NAME}_${runId}` : process.env.OMNY_PLATFORM_DB_NAME)
    : undefined;
if (platformDatabaseName && !/^[A-Za-z_][A-Za-z0-9_]{0,62}$/.test(platformDatabaseName))
    throw new Error("OMNY_PLATFORM_DB_NAME must resolve to a PostgreSQL identifier of at most 63 ASCII characters.");
const platformDatabase = platformDatabaseName
    ? await postgres.addDatabase("omny-platform-db", { databaseName: platformDatabaseName })
    : undefined;
const migrations = await builder.addDotnetProject("db-init", "../../src/Omny.Core.Postgres/Omny.Core.Postgres.csproj", { excludeLaunchProfile: true })
    .withEnvironment("OMNY_DB_NAME", databaseName)
    .withEnvironment("OMNY_DB_SCRIPTS", fileURLToPath(new URL("../Api/migrations", import.meta.url)))
    .withEnvironment("OMNY_DB_MIGRATIONS", platformDatabase
        ? "001_visits.sql,002_outbox.sql,003_scheduling.sql"
        : "001_visits.sql,002_outbox.sql,003_scheduling.sql,004_tenants.sql,005_auth_sessions.sql,006_session_cleanup.sql,007_revoke_auth_sessions.sql")
    .withEnvironment("OMNY_DATABASE", database)
    .waitFor(database);
const platformMigrations = platformDatabase
    ? await builder.addDotnetProject("platform-db-init", "../../src/Omny.Core.Postgres/Omny.Core.Postgres.csproj", { excludeLaunchProfile: true })
        .withEnvironment("OMNY_DB_NAME", platformDatabaseName!)
        .withEnvironment("OMNY_DB_SCRIPTS", fileURLToPath(new URL("../Api/migrations", import.meta.url)))
        .withEnvironment("OMNY_DB_MIGRATIONS", "004_tenants.sql,005_auth_sessions.sql,006_session_cleanup.sql,007_revoke_auth_sessions.sql")
        .withEnvironment("OMNY_DATABASE", platformDatabase)
        .waitFor(platformDatabase)
    : undefined;
const floci = await builder.addFlociAws("floci", { port: 4566, defaultRegion: "us-east-1" }).withImageTag("2.7.0");
await (floci as unknown as { withHttpsDeveloperCertificate(): PromiseLike<unknown> }).withHttpsDeveloperCertificate();
await floci.withHostPort({ port: 4566 });
const cognitoEndpoint = floci.getEndpoint("aws");
await floci.withEnvironment("FLOCI_BASE_URL", "https://localhost:4566")
    .withEnvironment("FLOCI_HOSTNAME", "localhost")
const cognitoSetup = await builder.addExecutable("cognito-setup", "node", "../Cognito", ["bootstrap.mjs"])
    .withEnvironment("OMNY_COGNITO_ENDPOINT", cognitoEndpoint)
    .withEnvironment("OMNY_COGNITO_CONFIG_FILE", cognitoConfig)
    .withEnvironment("OMNY_OIDC_CALLBACK_URL", oidcCallbackUrl)
    .withEnvironment("NODE_USE_SYSTEM_CA", "1")
    .withEnvironment("AWS_REGION", "us-east-1")
    .waitFor(floci);

const api = await builder.addDotnetProject("api", "../ApiHost/Omny.Sample.ApiHost.csproj", { excludeLaunchProfile: true })
    .withHttpEndpoint({ env: "ASPNETCORE_HTTP_PORTS" })
    .withHttpHealthCheck({ path: "/health/ready" })
    .withEnvironment("OMNY_TRACE_SAMPLING_RATE", String(sampling))
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf })
    .withEnvironment("ASPNETCORE_ENVIRONMENT", "Development")
    .withEnvironment("OMNY_DATABASE", database)
    .withEnvironment("AWS_ENDPOINT_URL", floci.getEndpoint("aws"))
    .withEnvironment("AWS_REGION", "us-east-1")
    .withEnvironment("OMNY_SQS_LOCAL_QUEUE_NAME", "omny-visits")
    .withEnvironment("OMNY_COGNITO_CONFIG_FILE", cognitoConfig)
    .withEnvironment("OMNY_OIDC_CALLBACK_URL", oidcCallbackUrl)
    .withEnvironment("NODE_USE_SYSTEM_CA", "1")
    .waitForCompletion(cognitoSetup)
    .waitFor(floci)
    .waitForCompletion(migrations);
if (platformDatabase && platformMigrations)
    await api.withEnvironment("OMNY_PLATFORM_DATABASE", platformDatabase).waitForCompletion(platformMigrations);
const typescript = await builder.addExecutable("typescript", "npm", "../TypeScript", ["run", "dev"])
    .withHttpEndpoint({ env: "PORT" })
    .withHttpHealthCheck({ path: "/health/ready" })
    .withEnvironment("OMNY_TRACE_SAMPLING_RATE", String(sampling))
    .withOtlpExporter({ protocol: OtlpProtocol.HttpProtobuf })
    .withEnvironment("OMNY_DATABASE_URL", await database.uriExpression())
    .withEnvironment("OMNY_TENANT_API", api.getEndpoint("http"))
    .withEnvironment("OMNY_COGNITO_CONFIG_FILE", cognitoConfig)
    .withEnvironment("NODE_USE_SYSTEM_CA", "1")
    .waitForCompletion(cognitoSetup)
    .waitFor(api);
const ui = process.env.OMNY_FRONTEND === "react"
    ? await builder.addExecutable("ui", "npm", "../React", ["run", "dev"])
        .withHttpEndpoint({ env: "PORT" }).withHttpHealthCheck({ path: "/" })
    : await builder.addDotnetProject("ui", "../Blazor/Omny.Sample.Blazor.csproj", { excludeLaunchProfile: true })
        .withHttpEndpoint({ env: "ASPNETCORE_HTTP_PORTS" }).withHttpHealthCheck({ path: "/" });

const gateway = await builder.addYarp("stack-ready").withExternalHttpEndpoints()
    .withConfiguration(async proxy => {
        const apiOrigin = await proxy.addClusterFromEndpoint(api.getEndpoint("http"));
        const nodeOrigin = await proxy.addClusterFromEndpoint(typescript.getEndpoint("http"));
        const uiOrigin = await proxy.addClusterFromEndpoint(ui.getEndpoint("http"));
        const origins = { api: apiOrigin, typescript: nodeOrigin, ui: uiOrigin };
        await proxy.addRoute("/_omny/ready", apiOrigin).withTransformPathSet("/health/ready");
        for (const route of orderedRoutes(routeDeclarations))
            await proxy.addRoute(toYarpPattern(route.Pattern), origins[route.Origin as keyof typeof origins])
                .withTransformUseOriginalHostHeader({ useOriginal: true });
    })
    .withHttpHealthCheck({ path: "/_omny/ready" })
    .waitFor(api).waitFor(typescript).waitFor(ui);
await gateway.withHostPort({ port: gatewayPort });

if (process.env.OMNY_ROUTE_MANIFEST) {
    const outputPath = resolve(dirname(fileURLToPath(import.meta.url)), process.env.OMNY_ROUTE_MANIFEST);
    writeFileSync(outputPath, JSON.stringify(deploymentManifest(routeDeclarations, sampling)));
}
if (process.env.OMNY_EXPORT_ROUTES_ONLY !== "1")
    await builder.build().run();
