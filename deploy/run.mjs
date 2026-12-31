import { randomBytes } from "node:crypto";
import { existsSync, mkdirSync, readFileSync, writeFileSync } from "node:fs";
import { dirname, join } from "node:path";
import { spawnSync } from "node:child_process";

const operation = process.argv[2];
if (!["preview", "up", "destroy-preview", "destroy"].includes(operation))
    throw new Error("Use preview, up, destroy-preview, or destroy.");
const backend = process.env.OMNY_PULUMI_BACKEND ?? (
    process.env.OMNY_PULUMI_STATE_BUCKET ? `s3://${process.env.OMNY_PULUMI_STATE_BUCKET}` : undefined
);
if (!backend) throw new Error("Set OMNY_PULUMI_STATE_BUCKET or OMNY_PULUMI_BACKEND.");
const stack = process.env.OMNY_PULUMI_STACK;
if (!stack) throw new Error("Set OMNY_PULUMI_STACK.");

const passphraseFile = process.env.OMNY_PULUMI_PASSPHRASE_FILE;
if (!passphraseFile) throw new Error("Set OMNY_PULUMI_PASSPHRASE_FILE to a private local state file.");
const configFile = process.env.OMNY_PULUMI_CONFIG_FILE;
if (!configFile) throw new Error("Set OMNY_PULUMI_CONFIG_FILE to the consumer-owned stack configuration file.");
const refresh = process.env.OMNY_DEPLOY_TARGET === "floci" ? ["--refresh"] : [];
mkdirSync(dirname(passphraseFile), { recursive: true });
if (!existsSync(passphraseFile))
    writeFileSync(passphraseFile, randomBytes(32).toString("base64url"), { mode: 0o600, flag: "wx" });
process.env.PULUMI_CONFIG_PASSPHRASE = readFileSync(passphraseFile, "utf8").trim();
process.env.PULUMI_HOME ??= join(dirname(passphraseFile), "pulumi-home");
mkdirSync(process.env.PULUMI_HOME, { recursive: true });

runWithoutConfig("login", backend);
const selected = spawnSync("pulumi", ["stack", "select", "--stack", stack], { stdio: "ignore" });
if (operation === "destroy-preview" || operation === "destroy") {
    if (selected.status !== 0) {
        console.log(`No state exists for stack '${stack}'; nothing can be deleted.`);
        process.exit(0);
    }
} else if (selected.status !== 0) runWithoutConfig("stack", "select", "--stack", stack, "--create");
if (operation !== "destroy-preview" && operation !== "destroy") {
    const secret = invoke(["config", "get", "--stack", stack, "originSecret"], {
        stdio: ["ignore", "ignore", "ignore"]
    });
    if (secret.status !== 0)
        run("config", "set", "--stack", stack, "--secret", "originSecret", randomBytes(32).toString("base64url"));
    if ((process.env.OMNY_DEPLOY_DATABASE_MODE ?? "managed") === "managed") {
        const databasePassword = invoke(["config", "get", "--stack", stack, "databasePassword"], {
            stdio: ["ignore", "ignore", "ignore"]
        });
        if (databasePassword.status !== 0)
            run("config", "set", "--stack", stack, "--secret", "databasePassword", randomBytes(32).toString("hex"));
    }
    if ((process.env.OMNY_DEPLOY_IDENTITY_MODE ?? "managed") === "managed") {
        const configuredBootstrapEnabled = invoke(["config", "get", "--stack", stack, "bootstrapEnabled"], {
            encoding: "utf8", stdio: ["ignore", "pipe", "ignore"]
        });
        const requestedBootstrapEnabled = process.env.OMNY_DEPLOY_BOOTSTRAP_ENABLED?.toLowerCase();
        let bootstrapEnabled = configuredBootstrapEnabled.status === 0
            ? configuredBootstrapEnabled.stdout.trim() === "true"
            : true;
        if (requestedBootstrapEnabled === "false") {
            bootstrapEnabled = false;
            run("config", "set", "--stack", stack, "bootstrapEnabled", "false");
            const existingToken = invoke(["config", "get", "--stack", stack, "bootstrapToken"], {
                stdio: ["ignore", "ignore", "ignore"]
            });
            if (existingToken.status === 0)
                run("config", "rm", "--stack", stack, "bootstrapToken");
        } else if (requestedBootstrapEnabled === "true" || configuredBootstrapEnabled.status !== 0) {
            bootstrapEnabled = true;
            run("config", "set", "--stack", stack, "bootstrapEnabled", "true");
        }

        const bootstrapToken = invoke(["config", "get", "--stack", stack, "bootstrapToken"], {
            stdio: ["ignore", "ignore", "ignore"]
        });
        if (bootstrapEnabled && bootstrapToken.status !== 0)
            run("config", "set", "--stack", stack, "--secret", "bootstrapToken", randomBytes(32).toString("base64url"));
    }
}
if (operation === "destroy") {
    const appName = process.env.OMNY_APPLICATION_NAME;
    if (!appName || process.env.OMNY_DESTROY_CONFIRM !== appName)
        throw new Error("Set OMNY_DESTROY_CONFIRM to OMNY_APPLICATION_NAME before deleting a deployment stack.");
    run("destroy", "--stack", stack, "--yes", ...refresh, ...process.argv.slice(3));
} else if (operation === "destroy-preview") {
    run("destroy", "--stack", stack, "--preview-only", "--diff", ...refresh, ...process.argv.slice(3));
} else if (operation === "up") {
    run("up", "--stack", stack, "--yes", ...refresh, ...process.argv.slice(3));
    if (process.env.OMNY_DEPLOY_TARGET === "aws"
        && (process.env.OMNY_DEPLOY_IDENTITY_MODE ?? "managed") === "managed") {
        const outputs = invoke(["stack", "output", "--json", "--stack", stack], { encoding: "utf8" });
        if (outputs.status !== 0) throw new Error("Could not read deployment outputs after the first apply.");
        const domain = new URL(JSON.parse(outputs.stdout).entrypoint).hostname;
        const current = invoke(["config", "get", "--stack", stack, "publicDomain"], {
            encoding: "utf8", stdio: ["ignore", "pipe", "ignore"]
        });
        if (current.status !== 0 || current.stdout.trim() !== domain) {
            run("config", "set", "--stack", stack, "publicDomain", domain);
            run("up", "--stack", stack, "--yes", ...refresh, ...process.argv.slice(3));
        }
    }
} else {
    run("preview", "--stack", stack, "--diff", ...refresh, ...process.argv.slice(3));
}

function run(...args) {
    const result = invoke(args, { stdio: "inherit" });
    if (result.error) throw result.error;
    if (result.status !== 0) process.exit(result.status ?? 1);
}

function runWithoutConfig(...args) {
    const result = spawnSync("pulumi", args, { stdio: "inherit" });
    if (result.error) throw result.error;
    if (result.status !== 0) process.exit(result.status ?? 1);
}

function invoke(args, options) {
    return spawnSync("pulumi", ["--config-file", configFile, ...args], options);
}
