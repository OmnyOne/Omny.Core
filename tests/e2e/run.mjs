import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { readFile, unlink } from "node:fs/promises";
import { tmpdir } from "node:os";
import { delimiter, dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const apphost = process.env.OMNY_APPHOST ? resolve(process.env.OMNY_APPHOST) : fileURLToPath(new URL("../../samples/AppHost/Omny.Sample.AppHost.csproj", import.meta.url));
const aspire = process.env.ASPIRE_CLI ?? "aspire";
const runId = process.env.OMNY_TEST_RUN_ID ?? randomUUID();
const cognitoConfigFile = process.env.OMNY_COGNITO_CONFIG_FILE ?? resolve(tmpdir(), `omny-cognito-${runId}.json`);
const environment = {
    ...process.env,
    PATH: `${dirname(process.execPath)}${delimiter}${process.env.PATH ?? ""}`,
    OMNY_TEST_RUN_ID: runId,
    OMNY_GATEWAY_PORT: process.env.OMNY_GATEWAY_PORT ?? "5080",
    OMNY_COGNITO_CONFIG_FILE: cognitoConfigFile
};

let failure;
let started = false;
try {
    // Isolated mode randomizes the stable local Cognito issuer and callback ports.
    const start = ["start", "--non-interactive", "--apphost", apphost];
    if (process.env.OMNY_ASPIRE_NO_BUILD === "1") start.push("--no-build");
    await run(aspire, start);
    started = true;
    try {
        await run(aspire, ["wait", "stack-ready", "--status", "healthy", "--timeout", "180", "--apphost", apphost]);
    } catch (error) {
        try {
            const state = JSON.parse(await run(aspire, ["describe", "--format", "Json", "--apphost", apphost], true));
            const resources = state.resources.map(resource => ({
                resourceName: resource.name,
                name: resource.displayName,
                state: resource.state,
                status: resource.status,
                health: resource.healthStatus ?? resource.health,
                exitCode: resource.exitCode
            }));
            console.error("AppHost resource states at stack-ready timeout:", JSON.stringify(resources));
            const failed = state.resources.filter(resource => resource.displayName === "cognito-setup"
                || /failed|waiting|unhealthy/i.test(
                `${resource.state ?? ""} ${resource.healthStatus ?? resource.health ?? ""}`));
            for (const resource of failed) {
                const name = resource.name ?? resource.displayName;
                console.error(`Aspire logs for ${resource.displayName ?? name} (${name}):`);
                try {
                    const logs = await run(aspire, ["logs", name, "--tail", "100", "--format", "Table", "--apphost", apphost], true);
                    console.error(logs || "Aspire returned no log lines for this resource.");
                } catch (logError) {
                    console.error(`Could not retrieve logs for ${name}:`, logError);
                }
            }
        } catch (diagnosticError) {
            console.error("Could not describe AppHost resources after readiness failed:", diagnosticError);
        }
        throw error;
    }
    const description = await run(aspire, ["describe", "--format", "Json", "--apphost", apphost], true);
    const resources = JSON.parse(description).resources;
    const expectedResources = [
        "postgres", "omny-db", "db-init", "aws-local", "cognito-setup", "api", "typescript", "ui", "stack-ready",
        ...(process.env.OMNY_PLATFORM_DB_NAME ? ["omny-platform-db", "platform-db-init"] : []),
        ...(process.env.OMNY_ENABLE_CACHES === "1" ? ["redis"] : [])
    ];
    const availableResources = new Set(resources.map(resource => resource.displayName));
    const missingResources = expectedResources.filter(name => !availableResources.has(name));
    if (missingResources.length)
        throw new Error(`AppHost is missing shared graph resources: ${missingResources.join(", ")}.`);
    const endpoint = name => resources.find(resource => resource.displayName === name)
        ?.urls.find(endpoint => endpoint.name === "http")?.url;
    const url = endpoint("stack-ready");
    if (!url) throw new Error("Aspire did not publish the stack-ready HTTP endpoint.");
    environment.OMNY_BASE_URL = url;
    const localCognito = JSON.parse(await readFile(cognitoConfigFile, "utf8"));
    environment.OMNY_OIDC_URL = localCognito.issuer;
    environment.OMNY_OIDC_CLIENT_ID = localCognito.clientId;
    environment.OMNY_COGNITO_POOL_ID = localCognito.poolId;
    environment.OMNY_COGNITO_ENDPOINT = localCognito.endpoint;
    environment.OMNY_COGNITO_ALICE_SUBJECT = localCognito.aliceSubject;
    environment.OMNY_COGNITO_BOB_SUBJECT = localCognito.bobSubject;

    await run(process.execPath, ["node_modules/@playwright/test/cli.js", "test", ...process.argv.slice(2)]);
} catch (error) {
    failure = error;
} finally {
    if (started) {
        try {
            await run(aspire, ["stop", "--apphost", apphost]);
        } catch (error) {
            failure ??= error;
        }
    }
    await unlink(cognitoConfigFile).catch(() => {});
}
if (failure) throw failure;

function run(command, args, capture = false) {
    return new Promise((resolve, reject) => {
        const child = spawn(command, args, { env: environment, stdio: ["inherit", capture ? "pipe" : "inherit", "inherit"] });
        let stdout = "";
        child.stdout?.setEncoding("utf8").on("data", chunk => { stdout += chunk; });
        child.once("error", reject);
        child.once("close", (code, signal) => {
            if (code === 0) resolve(stdout);
            else reject(new Error(`${command} ${args[0]} exited with ${code ?? signal}`));
        });
    });
}
