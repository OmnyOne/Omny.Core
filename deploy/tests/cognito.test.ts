import assert from "node:assert/strict";
import test from "node:test";
import * as pulumi from "@pulumi/pulumi";
import { addCognitoApplication, generateCognitoDomainPrefix } from "../cognito.ts";

const resources: Array<{ type: string; name: string; inputs: Record<string, unknown> }> = [];
pulumi.runtime.setMocks({
    newResource: args => {
        resources.push({ type: args.type, name: args.name, inputs: args.inputs });
        return { id: `${args.name}-id`, state: args.inputs };
    },
    call: args => args.token === "aws:index/getRegion:getRegion"
        ? { name: "us-east-1", description: "test region" }
        : {}
}, "omny-test", "dev", false);

test("app-scoped Cognito provisions a PKCE public client for the public callback", () => {
    resources.length = 0;
    const application = addCognitoApplication("book.example.test", "core-sample-dev", "dev", "core-sample");

    return Promise.all([application.pool.id.promise(), application.client.id.promise(), application.domain.id.promise()])
        .then(() => {

            const pool = resources.find(resource => resource.type === "aws:cognito/userPool:UserPool");
            const client = resources.find(resource => resource.type === "aws:cognito/userPoolClient:UserPoolClient");
            const domain = resources.find(resource => resource.type === "aws:cognito/userPoolDomain:UserPoolDomain");
            assert.ok(pool);
            assert.ok(client);
            assert.ok(domain);
            assert.equal(pool.inputs.deletionProtection, "INACTIVE");
            assert.equal(client.inputs.generateSecret, false);
            assert.deepEqual(client.inputs.allowedOauthFlows, ["code"]);
            assert.deepEqual(client.inputs.allowedOauthScopes, ["email", "openid", "profile"]);
            assert.deepEqual(client.inputs.callbackUrls, ["https://book.example.test/auth/oidc/callback"]);
            assert.deepEqual(client.inputs.logoutUrls, ["https://book.example.test/", "https://book.example.test/auth/oidc/signed-out"]);
            assert.equal(domain.inputs.domain, "core-sample-dev");
            assert.equal(pool.inputs.name, "core-sample-dev-login");
            assert.equal(client.inputs.name, "core-sample-dev-browser");
        });
});

test("production Cognito pool deletion is protected and invalid domain prefixes are rejected", () => {
    resources.length = 0;
    const application = addCognitoApplication("book.example.test", "core-sample-production", "production", "core-sample");
    return application.pool.id.promise().then(() => {
        assert.equal(resources.find(resource => resource.type === "aws:cognito/userPool:UserPool")?.inputs.deletionProtection, "ACTIVE");

        const resourceCount = resources.length;
        assert.throws(() => addCognitoApplication("book.example.test", "invalid_prefix", "dev", "core-sample"), /DNS label/);
        assert.equal(resources.length, resourceCount);
    });
});

test("generated sign-in domains avoid the words that Cognito reserves", () => {
    assert.match(generateCognitoDomainPrefix("sample-app", "sample-app-aws", "123456789012"), /^sample-app-[0-9a-f]{10}$/);
    assert.match(generateCognitoDomainPrefix("cognito", "aws", "123456789012"), /^login-[0-9a-f]{10}$/);
    assert.ok(generateCognitoDomainPrefix("a".repeat(48), "b".repeat(48), "123456789012").length <= 63);
});
