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
            domainValidationOptions: [{ resourceRecordName: "_check.app.example.test.", resourceRecordValue: "_answer.acm-validations.aws." }]
        } };
    },
    call: args => args.token.includes("getRegion") ? { region: "us-east-1", name: "us-east-1" } : { accountId: "123456789012", json: "{}" }
}, "omny-deployment", "sample-aws", false);
pulumi.runtime.setAllConfig({ "omny-deployment:originSecret": "secret", "omny-deployment:publicDomain": "edge.cloudfront.net" });

test("a deployment with its own domain serves, certifies, and signs in there", async () => {
    const root = mkdtempSync(join(tmpdir(), "omny-deploy-"));
    try {
        for (const folder of ["ui", "api"]) {
            mkdirSync(join(root, folder));
            writeFileSync(join(root, folder, "index.html"), "sample");
        }
        process.env.OMNY_DEPLOY_MANIFEST = join(root, "manifest.json");
        writeFileSync(process.env.OMNY_DEPLOY_MANIFEST, JSON.stringify({
            ApplicationName: "sample", Region: "us-east-1", Target: "aws", TraceSamplingRate: 0.1, UiDirectory: join(root, "ui"),
            Backends: [{ Name: "api", Patterns: ["/api/*", "/auth/*"], ArtifactDirectory: join(root, "api") }],
            Routes: [{ Origin: "api", Pattern: "/api/*", Frontend: false }, { Origin: "api", Pattern: "/auth/*", Frontend: false },
                { Origin: "web", Pattern: "/**", Frontend: true }],
            BackendMemoryMb: 512, BackendTimeoutSeconds: 30, Environment: {}, EnvironmentReferences: {}, DatabaseMode: "none",
            DatabaseName: "", DatabaseScripts: [], IdentityMode: "managed", Profile: "minimum-cost", PublicDomain: "app.example.test"
        }));
        const { entrypoint, dnsRecords } = await import("../aspire.ts");
        const value = <T>(output: pulumi.Output<T>) => new Promise<T>(resolve => { output.apply(resolve); });
        assert.equal(await value(entrypoint), "https://app.example.test");
        assert.deepEqual((await value(dnsRecords!)).map(record => `${record.name} ${record.value}`), [
            "app.example.test edge.cloudfront.net", "*.app.example.test edge.cloudfront.net",
            "_check.app.example.test _answer.acm-validations.aws"]);
        // Resources register asynchronously, after the outputs they use.
        for (let attempt = 0; attempt < 100 && !(resources.has("aws:lambda/function:Function")
            && resources.has("aws:cloudfront/distribution:Distribution")); attempt++)
            await new Promise(resolve => setTimeout(resolve, 20));
        const distribution = resources.get("aws:cloudfront/distribution:Distribution")!;
        assert.deepEqual(distribution.aliases, ["app.example.test", "*.app.example.test"]);
        assert.equal(distribution.viewerCertificate.acmCertificateArn, "arn:sample-domain");
        assert.equal(distribution.viewerCertificate.minimumProtocolVersion, "TLSv1.2_2021");
        assert.deepEqual(resources.get("aws:cognito/userPoolClient:UserPoolClient")!.callbackUrls,
            ["https://app.example.test/auth/oidc/callback"]);
        // The environment holds secrets, so the mock receives it wrapped.
        const environment = resources.get("aws:lambda/function:Function")!.environment;
        const { variables } = environment.value ?? environment;
        assert.equal(variables.OMNY_PUBLIC_DOMAIN, "app.example.test");
        assert.equal(variables.OMNY_OIDC_CALLBACK_URL, "https://app.example.test/auth/oidc/callback");
        assert.equal(variables.OMNY_OIDC_LOGOUT_URL, "https://app.example.test/auth/oidc/signed-out");
    } finally {
        rmSync(root, { recursive: true });
    }
});
