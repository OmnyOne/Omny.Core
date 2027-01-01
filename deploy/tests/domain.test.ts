import assert from "node:assert/strict";
import test from "node:test";
import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { addPublicDomain } from "../domain.ts";

const resources: Array<{ type: string; inputs: Record<string, unknown>; provider?: string }> = [];
pulumi.runtime.setMocks({
    newResource: args => {
        resources.push({ type: args.type, inputs: args.inputs, provider: args.provider });
        return { id: `${args.name}-id`, state: args.type === "aws:acm/certificate:Certificate" ? {
            ...args.inputs, arn: "arn:certificate",
            domainValidationOptions: [0, 1].map(() => ({
                resourceRecordName: "_check.app.example.test.", resourceRecordValue: "_answer.acm-validations.aws." }))
        } : args.inputs };
    },
    call: () => ({})
}, "omny-test", "dev", false);

const value = <T>(output: pulumi.Output<T>) => new Promise<T>(resolve => { output.apply(result => { resolve(result); return result; }); });

test("a public domain covers its subdomains and lists the DNS records it needs", async () => {
    const provider = new aws.Provider("main", { region: "ca-central-1" });
    const site = addPublicDomain("app.example.test", "sample-domain", {}, "ca-central-1", provider);
    assert.deepEqual(site.aliases, ["app.example.test", "*.app.example.test"]);
    assert.equal(await value(site.certificateArn), "arn:certificate");
    assert.equal(await value(site.domain), "app.example.test");
    assert.deepEqual(await value(site.records("edge.cloudfront.net")), [
        { name: "app.example.test", type: "CNAME", value: "edge.cloudfront.net" },
        { name: "*.app.example.test", type: "CNAME", value: "edge.cloudfront.net" },
        { name: "_check.app.example.test", type: "CNAME", value: "_answer.acm-validations.aws" }
    ]);
    const certificate = resources.find(resource => resource.type === "aws:acm/certificate:Certificate")!;
    assert.deepEqual(certificate.inputs.subjectAlternativeNames, ["*.app.example.test"]);
    assert.ok(certificate.provider?.includes("sample-domain-provider"), "CloudFront certificates must be in us-east-1");
});

test("a public domain must be a plain domain name", () => {
    const provider = new aws.Provider("plain", { region: "us-east-1" });
    for (const domain of ["https://app.example.test", "app.example.test:443", "App.example.test", "localhost", "*.example.test"])
        assert.throws(() => addPublicDomain(domain, "bad", {}, "us-east-1", provider), /domain name/);
});
