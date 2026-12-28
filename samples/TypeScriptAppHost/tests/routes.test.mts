import assert from "node:assert/strict";
import test from "node:test";
import { deploymentManifest, orderedRoutes, routeDeclarations, toYarpPattern } from "../routes.mts";

test("TypeScript AppHost exports the same ordered route graph as the C# AppHost", () => {
    const manifest = deploymentManifest(routeDeclarations, 0.1);
    assert.deepEqual(manifest.Routes.map(({ Origin, Pattern, Frontend }) => [Origin, Pattern, Frontend]), [
        ["typescript", "/api/sample/*", false],
        ["typescript", "/typescript/*", false],
        ["typescript", "/api/sample", false],
        ["api", "/auth/*", false],
        ["api", "/api/*", false],
        ["api", "/auth", false],
        ["api", "/api", false],
        ["ui", "/**", true]
    ]);
    assert.equal(manifest.TraceSamplingRate, 0.1);
});

test("prefix and frontend fallback routes map to YARP catch-alls", () => {
    assert.equal(toYarpPattern("/api/sample/*"), "/api/sample/{**remaining}");
    assert.equal(toYarpPattern("/**"), "/{**remaining}");
    assert.equal(toYarpPattern("/auth"), "/auth");
});

test("route export rejects duplicate routes and sampling rates outside the supported range", () => {
    assert.throws(() => orderedRoutes([...routeDeclarations, routeDeclarations[0]!]), /unique/);
    assert.throws(() => deploymentManifest(routeDeclarations, 1.1), /sampling rate/);
});
