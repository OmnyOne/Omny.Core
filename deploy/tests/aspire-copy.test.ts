import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import * as pulumi from "@pulumi/pulumi";

const resources = new Map<string, Record<string, any>>();
pulumi.runtime.setMocks({
    newResource: args => {
        resources.set(args.type, args.inputs);
        return { id: `${args.name}-id`, state: {
            ...args.inputs, arn: `arn:${args.name}`, name: args.inputs.name ?? args.name, domainName: "edge.cloudfront.net",
            bucketRegionalDomainName: "ui.s3.amazonaws.com", functionUrl: "https://api.lambda-url.us-east-1.on.aws/",
            connectionString: "postgresql://role:secret@db.example.test/neondb"
        } };
    },
    call: args => args.token.includes("getRegion") ? { region: "us-east-1", name: "us-east-1" } : { accountId: "123456789012", json: "{}" }
}, "omny-deployment", "sample-copy-aws", false);
pulumi.runtime.setAllConfig({ "omny-deployment:originSecret": "secret", "omny-deployment:publicDomain": "edge.cloudfront.net" });

test("a copy of another stack's data branches from it and cannot email the people in it", async () => {
    const root = mkdtempSync(join(tmpdir(), "omny-deploy-"));
    try {
        for (const folder of ["ui", "api"]) {
            mkdirSync(join(root, folder));
            writeFileSync(join(root, folder, "index.html"), "sample");
        }
        process.env.OMNY_DEPLOY_MANIFEST = join(root, "manifest.json");
        writeFileSync(process.env.OMNY_DEPLOY_MANIFEST, JSON.stringify({
            ApplicationName: "sample-copy", Region: "us-east-1", Target: "aws", TraceSamplingRate: 0.1, UiDirectory: join(root, "ui"),
            Backends: [{ Name: "api", Patterns: ["/api/*"], ArtifactDirectory: join(root, "api") }],
            Routes: [{ Origin: "api", Pattern: "/api/*", Frontend: false }, { Origin: "web", Pattern: "/**", Frontend: true }],
            BackendMemoryMb: 512, BackendTimeoutSeconds: 30, Environment: {}, EnvironmentReferences: {}, DatabaseMode: "neon",
            DatabaseName: "app", DatabaseScripts: [], IdentityMode: "managed", Profile: "minimum-cost",
            EmailFrom: "hello@example.test", SignUp: "invitation"
        }));
        Object.assign(process.env, { NEON_API_KEY: "test-key", OMNY_NEON_ORG_ID: "org", OMNY_NEON_PROJECT: "sample",
            OMNY_NEON_PARENT_BRANCH_ID: "br_original", OMNY_DEPLOY_APPLICATION_EMAIL: "off" });
        await import("../aspire.ts");
        for (let attempt = 0; attempt < 100 && !(resources.has("aws:lambda/function:Function")
            && resources.has("aws:cognito/userPool:UserPool")); attempt++)
            await new Promise(resolve => setTimeout(resolve, 20));
        const database = [...resources].find(([type]) => type.includes("NeonDatabase"))![1];
        assert.equal(database.projectName, "sample");
        assert.equal(database.parentBranchId, "br_original");
        const environment = resources.get("aws:lambda/function:Function")!.environment;
        const { variables } = environment.value ?? environment;
        assert.equal(variables.OMNY_EMAIL_FROM, undefined);
        assert.equal(variables.OMNY_USER_POOL_ID, undefined);
        // Cognito still sends sign-in codes.
        assert.equal(resources.get("aws:cognito/userPool:UserPool")!.emailConfiguration.emailSendingAccount, "DEVELOPER");
    } finally {
        rmSync(root, { recursive: true });
    }
});
