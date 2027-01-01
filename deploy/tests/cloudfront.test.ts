import assert from "node:assert/strict";
import test from "node:test";
import { cloudFrontProviderDriftPaths } from "../cloudfront.ts";

test("AWS manages every CloudFront origin field", () => {
    assert.deepEqual(cloudFrontProviderDriftPaths([
        { originId: "api-main" }, { originId: "ui" }
    ], "aws"), []);
});

test("Floci ignores only its non-round-tripping origin defaults", () => {
    assert.deepEqual(cloudFrontProviderDriftPaths([
        { originId: "api-main" }, { originId: "ui" }, { originId: "api-secondary" }
    ], "floci"), [
        "origins[0].originAccessControlId",
        "origins[0].customOriginConfig.ipAddressType",
        "origins[1].s3OriginConfig",
        "origins[2].originAccessControlId",
        "origins[2].customOriginConfig.ipAddressType"
    ]);
});
