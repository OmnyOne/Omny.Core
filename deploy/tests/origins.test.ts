import assert from "node:assert/strict";
import test from "node:test";
import { apiOriginsForRoutes, cloudFrontApiRouteTarget, parseApiOriginEndpoints } from "../origins.ts";

test("origin endpoints accept secure origins and optional base paths", () => {
    assert.deepEqual(parseApiOriginEndpoints(JSON.stringify({
        typescript: "https://typescript.example.test/api"
    })), {
        typescript: { domainName: "typescript.example.test", originPath: "/api" }
    });
});

test("origin endpoints reject credentials and non-HTTPS URLs", () => {
    assert.throws(() => parseApiOriginEndpoints(JSON.stringify({ api: "http://api.example.test" })), /HTTPS/);
    assert.throws(() => parseApiOriginEndpoints(JSON.stringify({ api: "https://user:pass@api.example.test" })), /credentials/);
});

test("route origins resolve to the managed API or configured external endpoints", () => {
    const endpoints = parseApiOriginEndpoints(JSON.stringify({ typescript: "https://typescript.example.test" }));
    assert.deepEqual(apiOriginsForRoutes(["api", "typescript", "typescript"], "api", endpoints), ["api", "typescript"]);
    assert.throws(() => apiOriginsForRoutes(["api", "typescript"], "api", {}), /typescript/);
    assert.throws(() => apiOriginsForRoutes(["api"], "api", endpoints), /not present/);
});

test("CloudFront API behaviors preserve route patterns and select each origin", () => {
    const available = ["api", "typescript"];
    assert.deepEqual(cloudFrontApiRouteTarget("api", "/api/*", available), {
        pathPattern: "/api/*", targetOriginId: "omny-api-api"
    });
    assert.deepEqual(cloudFrontApiRouteTarget("typescript", "/api/sample/*", available), {
        pathPattern: "/api/sample/*", targetOriginId: "omny-api-typescript"
    });
    assert.throws(() => cloudFrontApiRouteTarget("missing", "/api/*", available), /no configured origin/);
    assert.throws(() => cloudFrontApiRouteTarget("api", "/**", available), /frontend fallback/);
});
