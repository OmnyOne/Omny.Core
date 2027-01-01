import { createHash } from "node:crypto";
import { readFileSync, readdirSync } from "node:fs";
import { join, relative, sep } from "node:path";
import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";

export type FunctionPackage = { s3Bucket: pulumi.Input<string>; s3Key: pulumi.Input<string> };

/** Names a package after its contents, so functions change exactly when their code does. */
export function packageKey(name: string, directory: string) {
    const hash = createHash("sha256");
    const files = readdirSync(directory, { recursive: true, withFileTypes: true }).filter(entry => entry.isFile())
        .map(entry => join(entry.parentPath, entry.name)).sort();
    for (const file of files)
        hash.update(relative(directory, file).split(sep).join("/")).update("\0").update(readFileSync(file)).update("\0");
    return `${name}/${hash.digest("hex").slice(0, 32)}.zip`;
}

/** Keeps function packages in a private bucket. Several functions share one upload, without Lambda's inline size limit. */
export function addPackageBucket(name: string, tags: Record<string, string>, provider?: aws.Provider) {
    const bucket = new aws.s3.BucketV2(name, { bucketPrefix: `${name.slice(0, 36)}-`, forceDestroy: true, tags }, { provider });
    const access = new aws.s3.BucketPublicAccessBlock(`${name}-public-access`, {
        bucket: bucket.id, blockPublicAcls: true, blockPublicPolicy: true, ignorePublicAcls: true, restrictPublicBuckets: true
    }, { provider });
    return (backend: string, directory: string): FunctionPackage => {
        const object = new aws.s3.BucketObjectv2(`${name}-${backend}`, {
            bucket: bucket.id, key: packageKey(backend, directory), source: new pulumi.asset.FileArchive(directory),
            serverSideEncryption: "AES256"
        }, { provider, dependsOn: access });
        return { s3Bucket: object.bucket, s3Key: object.key };
    };
}
