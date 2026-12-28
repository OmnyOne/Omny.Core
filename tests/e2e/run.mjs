import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import { resolve } from "node:path";
import { fileURLToPath } from "node:url";

const apphost = process.env.OMNY_APPHOST ? resolve(process.env.OMNY_APPHOST) : fileURLToPath(new URL("../../samples/AppHost/Omny.Sample.AppHost.csproj", import.meta.url));
const aspire = process.env.ASPIRE_CLI ?? "aspire";
const environment = {
    ...process.env,
    OMNY_TEST_RUN_ID: process.env.OMNY_TEST_RUN_ID ?? randomUUID(),
    OMNY_ENABLE_TEST_OIDC: process.env.OMNY_ENABLE_TEST_OIDC ?? "1"
};

let failure;
let started = false;
try {
    const start = ["start", "--isolated", "--non-interactive", "--apphost", apphost];
    if (process.env.OMNY_ASPIRE_NO_BUILD === "1") start.push("--no-build");
    await run(aspire, start);
    started = true;
    await run(aspire, ["wait", "stack-ready", "--status", "healthy", "--timeout", "180", "--apphost", apphost]);
    const description = await run(aspire, ["describe", "--format", "Json", "--apphost", apphost], true);
    const resources = JSON.parse(description).resources;
    const endpoint = name => resources.find(resource => resource.displayName === name)
        ?.urls.find(endpoint => endpoint.name === "http")?.url;
    const url = endpoint("stack-ready");
    if (!url) throw new Error("Aspire did not publish the stack-ready HTTP endpoint.");
    environment.OMNY_BASE_URL = url;
    if (environment.OMNY_ENABLE_TEST_OIDC === "1") {
        const issuer = endpoint("test-oidc");
        if (!issuer) throw new Error("Aspire did not publish the test OIDC endpoint.");
        environment.OMNY_OIDC_URL = issuer;
    }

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
