import { spawnSync } from "node:child_process";

const operation = process.argv[2];
if (!["preview", "up"].includes(operation)) throw new Error("Use preview or up.");
const backend = process.env.OMNY_PULUMI_BACKEND ?? (
    process.env.OMNY_PULUMI_STATE_BUCKET ? `s3://${process.env.OMNY_PULUMI_STATE_BUCKET}` : undefined
);
if (!backend) throw new Error("Set OMNY_PULUMI_STATE_BUCKET or OMNY_PULUMI_BACKEND.");
const stack = process.env.OMNY_PULUMI_STACK;
if (!stack) throw new Error("Set OMNY_PULUMI_STACK.");

run("login", backend);
run(operation, "--stack", stack, ...process.argv.slice(3));

function run(...args) {
    const result = spawnSync("pulumi", args, { stdio: "inherit" });
    if (result.error) throw result.error;
    if (result.status !== 0) process.exit(result.status ?? 1);
}
