import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import * as pulumi from "@pulumi/pulumi";

const resources: { type: string; name: string; inputs: Record<string, any> }[] = [];
pulumi.runtime.setMocks({
    newResource: args => {
        resources.push({ type: args.type, name: args.name, inputs: args.inputs });
        return { id: `${args.name}-id`, state: {
            ...args.inputs, arn: `arn:${args.name}`, name: args.inputs.name ?? args.name, domainName: "edge.cloudfront.net",
            bucketRegionalDomainName: "ui.s3.amazonaws.com", functionUrl: "https://api.lambda-url.us-east-1.on.aws/",
            routingEndpoint: "routing.cloudfront.net"
        } };
    },
    call: args => args.token.includes("getRegion") ? { region: "us-east-1", name: "us-east-1" } : { accountId: "123456789012", json: "{}" }
}, "omny-deployment", "sample-aws", false);
pulumi.runtime.setAllConfig({ "omny-deployment:originSecret": "secret" });

test("custom domains add a multi-tenant distribution that serves the same origins", async () => {
    const root = mkdtempSync(join(tmpdir(), "omny-deploy-"));
    try {
        for (const folder of ["ui", "api"]) {
            mkdirSync(join(root, folder));
            writeFileSync(join(root, folder, "index.html"), "sample");
        }
        process.env.OMNY_DEPLOY_MANIFEST = join(root, "manifest.json");
        writeFileSync(process.env.OMNY_DEPLOY_MANIFEST, JSON.stringify({
            ApplicationName: "sample", Region: "us-east-1", Target: "aws", TraceSamplingRate: 0.1, UiDirectory: join(root, "ui"),
            Backends: [{ Name: "api", Patterns: ["/api/*"], ArtifactDirectory: join(root, "api") }],
            Routes: [{ Origin: "api", Pattern: "/api/*", Frontend: false }, { Origin: "web", Pattern: "/**", Frontend: true }],
            BackendMemoryMb: 512, BackendTimeoutSeconds: 30, Environment: {}, EnvironmentReferences: {}, DatabaseMode: "none",
            DatabaseName: "", DatabaseScripts: [], IdentityMode: "none", Profile: "minimum-cost", CustomDomains: true
        }));
        const { customDomainTarget } = await import("../aspire.ts");
        const all = (type: string) => resources.filter(resource => resource.type === type);
        const one = (type: string) => all(type)[0]?.inputs;
        // Resources register asynchronously, after the outputs they use.
        for (let attempt = 0; attempt < 200 && !(one("aws:lambda/function:Function") && one("aws:s3/bucketPolicy:BucketPolicy")
            && one("aws:ssm/parameter:Parameter") && all("aws:iam/rolePolicy:RolePolicy").length); attempt++)
            await new Promise(resolve => setTimeout(resolve, 20));
        assert.equal(await new Promise(resolve => customDomainTarget!.apply(resolve)), "routing.cloudfront.net");

        const shared = one("aws:cloudfront/distribution:Distribution")!;
        const custom = one("aws:cloudfront/multitenantDistribution:MultitenantDistribution")!;
        assert.ok(one("aws:cloudfront/connectionGroup:ConnectionGroup"));
        assert.deepEqual((custom.origins.value ?? custom.origins).map((origin: any) => origin.id), (shared.origins.value ?? shared.origins).map((origin: any) => origin.originId));
        assert.deepEqual(custom.cacheBehaviors.map((route: any) => [route.pathPattern, route.originRequestPolicyId]),
            shared.orderedCacheBehaviors.map((route: any) => [route.pathPattern, route.originRequestPolicyId]));
        assert.deepEqual(custom.defaultCacheBehavior.functionAssociations, shared.defaultCacheBehavior.functionAssociations);

        const statement = JSON.parse(one("aws:s3/bucketPolicy:BucketPolicy")!.policy).Statement[0];
        assert.deepEqual(statement.Condition.StringEquals["AWS:SourceArn"], ["arn:sample-edge", "arn:sample-custom-domains"]);

        const environment = one("aws:lambda/function:Function")!.environment;
        const { variables } = environment.value ?? environment;
        assert.equal(variables.OMNY_CUSTOM_DOMAINS_PARAMETER, one("aws:ssm/parameter:Parameter")!.name);
        assert.ok(all("aws:iam/rolePolicy:RolePolicy").some(policy => policy.inputs.policy.includes("cloudfront:CreateDistributionTenant")));
    } finally {
        rmSync(root, { recursive: true });
    }
});
