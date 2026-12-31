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
