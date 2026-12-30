export type CloudFrontOrigin = { originId: string };

/**
 * Floci's read API does not round-trip a subset of CloudFront's AWS default
 * origin values. Ignore only those response-only paths in local previews.
 */
export function cloudFrontProviderDriftPaths(origins: readonly CloudFrontOrigin[],
    target: "aws" | "floci"): string[] {
    if (target === "aws") return [];
    return origins.flatMap((origin, index) => origin.originId === "ui"
        ? [`origins[${index}].s3OriginConfig`]
        : [
            `origins[${index}].originAccessControlId`,
            `origins[${index}].customOriginConfig.ipAddressType`
        ]);
}
