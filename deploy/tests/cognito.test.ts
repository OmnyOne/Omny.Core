import assert from "node:assert/strict";
import test from "node:test";
import * as pulumi from "@pulumi/pulumi";
import { addCognitoApplication, generateCognitoDomainPrefix, loginBranding, socialProviders } from "../cognito.ts";
import { createHandler } from "../pre-sign-up.mjs";

const resources: Array<{ type: string; name: string; inputs: Record<string, unknown> }> = [];
pulumi.runtime.setMocks({
    newResource: args => {
        resources.push({ type: args.type, name: args.name, inputs: args.inputs });
        return { id: `${args.name}-id`, state: args.inputs };
    },
    call: args => args.token === "aws:index/getRegion:getRegion"
        ? { name: "us-east-1", region: "us-east-1", description: "test region" }
        : args.token.includes("getCallerIdentity") ? { accountId: "123456789012" } : { json: "{}" }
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

const theme = { Page: "#F4F1E8", Button: "#1a5c3a", ButtonText: "#ffffff", Link: "#1a5c3a" };
const only = (type: string) => resources.filter(resource => resource.type === `aws:cognito/${type}`);
const settle = () => new Promise(resolve => setTimeout(resolve, 100));

test("sign-up by invitation applies to passwords, codes, Google, and Apple", async () => {
    // Earlier tests can still be registering resources.
    await settle();
    resources.length = 0;
    addCognitoApplication("book.example.test", "core-sample-dev", "dev", "core-sample", undefined, {
        displayName: "Sample", signUp: "invitation", emailFrom: "Sample <hello@example.test>", theme,
        social: {
            google: { clientId: "google-client", clientSecret: "google-secret" },
            apple: { servicesId: "test.example.login", teamId: "TEAM", keyId: "KEY", privateKey: "apple-secret" }
        }
    });
    await settle();
    const pool = only("userPool:UserPool")[0]!.inputs as any;
    assert.equal(pool.adminCreateUserConfig.allowAdminCreateUserOnly, true);
    assert.deepEqual(pool.userAttributeUpdateSettings.attributesRequireVerificationBeforeUpdates, ["email"]);
    assert.deepEqual(pool.signInPolicy.allowedFirstAuthFactors, ["PASSWORD", "EMAIL_OTP"]);
    assert.equal(pool.emailConfiguration.fromEmailAddress, "Sample <hello@example.test>");
    assert.equal(pool.emailConfiguration.sourceArn, "arn:aws:ses:us-east-1:123456789012:identity/example.test");
    assert.ok(pool.lambdaConfig);
    const guard = resources.find(resource => resource.type === "aws:lambda/function:Function")!;
    assert.deepEqual((guard.inputs as any).environment.variables, { OMNY_SIGN_UP: "invitation" });
    const providers = only("identityProvider:IdentityProvider").map(item => item.inputs as any);
    assert.deepEqual(providers.map(item => item.providerName), ["Google", "SignInWithApple"]);
    assert.ok(providers.every(item => item.attributeMapping.email_verified === "email_verified"));
    const client = only("userPoolClient:UserPoolClient")[0]!.inputs as any;
    assert.deepEqual(client.supportedIdentityProviders, ["Google", "SignInWithApple", "COGNITO"]);
    assert.ok(client.explicitAuthFlows.includes("ALLOW_USER_AUTH"));
    assert.equal(only("userPoolDomain:UserPoolDomain")[0]!.inputs.managedLoginVersion, 2);
    assert.equal(only("managedLoginBranding:ManagedLoginBranding").length, 1);
});

test("the default pool stays open, plain, and without extra functions", async () => {
    // Earlier tests can still be registering resources.
    await settle();
    resources.length = 0;
    addCognitoApplication("book.example.test", "core-sample-dev", "dev", "core-sample");
    await settle();
    assert.equal((only("userPool:UserPool")[0]!.inputs as any).adminCreateUserConfig.allowAdminCreateUserOnly, false);
    assert.deepEqual(only("userPoolClient:UserPoolClient")[0]!.inputs.supportedIdentityProviders, ["COGNITO"]);
    assert.deepEqual(resources.filter(resource => /lambda|iam|Branding/.test(resource.type)), []);
    assert.throws(() => addCognitoApplication("book.example.test", "core-sample-dev", "dev", "core-sample", undefined,
        { signUp: "invitation" }), /EmailFrom/);
});

test("sign-in page colors are checked and Google and Apple come first", () => {
    const settings = JSON.parse(loginBranding(theme).settings);
    assert.equal(settings.components.pageBackground.lightMode.color, "f4f1e8ff");
    assert.deepEqual(settings.categories.auth.authMethodOrder[0].map((item: any) => item.type), ["FEDERATED", "USERNAME_PASSWORD"]);
    assert.throws(() => loginBranding({ ...theme, Link: "green" }), /must look like/);
});

test("a provider needs all of its credentials or none", () => {
    assert.deepEqual(socialProviders({ OMNY_GOOGLE_CLIENT_ID: "" }), {});
    assert.deepEqual(socialProviders({ OMNY_GOOGLE_CLIENT_ID: "id", OMNY_GOOGLE_CLIENT_SECRET: "secret" }),
        { google: { clientId: "id", clientSecret: "secret" } });
    assert.throws(() => socialProviders({ OMNY_GOOGLE_CLIENT_ID: "id" }), /OMNY_GOOGLE_CLIENT_SECRET/);
});

test("a first Google or Apple sign-in joins the invited account or is refused", async () => {
    const calls: any[] = [];
    let users: any[] = [];
    const cognito = {
        listUsers: async (input: any) => { calls.push(input); return { Users: users }; },
        adminLinkProviderForUser: async (input: any) => { calls.push(input); }
    };
    const event = (attributes: Record<string, string>, userName = "google_12_34", triggerSource = "PreSignUp_ExternalProvider") =>
        ({ triggerSource, userPoolId: "pool", userName, request: { userAttributes: attributes }, response: {} as any });
    const verified = { email: 'a"b@example.test', email_verified: "true" };
    const invited = { Username: "owner", UserStatus: "CONFIRMED", Attributes: [{ Name: "email_verified", Value: "true" }] };
    const closed = createHandler(cognito, false);

    for (const attributes of [{ email: "a@example.test" }, { email: "a@example.test", email_verified: "false" }, { email_verified: "true" }])
        await assert.rejects(closed(event(attributes as any)), /no confirmed email/);
    assert.equal(calls.length, 0, "An unconfirmed address must not even look up an account.");
    await assert.rejects(closed(event(verified)), /by invitation/);
    assert.equal(calls[0].Filter, 'email = "a\\"b@example.test"');

    // An account whose owner never confirmed the address could belong to somebody else.
    users = [{ ...invited, UserStatus: "UNCONFIRMED" }, { ...invited, Attributes: [] }, { ...invited, UserStatus: "EXTERNAL_PROVIDER" }];
    await assert.rejects(closed(event(verified)), /by invitation/);

    for (const [userName, provider] of [["google_12_34", "Google"], ["SignInWithApple_12_34", "SignInWithApple"]]) {
        users = [invited];
        const linked = await closed(event(verified, userName));
        assert.deepEqual(calls.at(-1).SourceUser, { ProviderName: provider, ProviderAttributeName: "Cognito_Subject", ProviderAttributeValue: "12_34" });
        assert.equal(calls.at(-1).DestinationUser.ProviderAttributeValue, "owner");
        assert.deepEqual(linked.response, {});
    }
    users = [];
    assert.deepEqual((await createHandler(cognito, true)(event(verified))).response, { autoConfirmUser: true, autoVerifyEmail: true });
    // Cognito's own setting decides about these.
    assert.deepEqual((await closed(event({ email: "a@example.test" }, "a", "PreSignUp_AdminCreateUser"))).response, {});
});
