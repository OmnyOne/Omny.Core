import { randomBytes } from "node:crypto";
import { existsSync, readFileSync, writeFileSync } from "node:fs";
import { Agent } from "node:https";

// The AWS SDK creates its own agent, which ignores HTTPS_PROXY unless told to read it.
const connection = () => ({ requestHandler: { httpsAgent: new Agent({ keepAlive: true, proxyEnv: process.env }) } });

/**
 * Keeps an S3-backed stack recoverable from any machine. Pulumi stores the state itself. The passphrase that
 * decrypts its secrets lives in SSM Parameter Store, away from the state, and the stack configuration sits beside it.
 */
export function remoteState({ bucket, application, stack, passphraseFile, configFile }, client) {
    const parameter = `/omny/${application}/${stack}/pulumi-passphrase`;
    const configKey = `${application}/config/${stack}.yaml`;
    return {
        backend: region => `s3://${bucket}/${application}${region ? `?region=${encodeURIComponent(region)}` : ""}`,

        async restore() {
            let passphrase = await client.readParameter(parameter);
            if (passphrase === undefined) {
                // Never replace an existing value: that would make the stored secrets unreadable.
                await client.createParameter(parameter, existsSync(passphraseFile)
                    ? readFileSync(passphraseFile, "utf8").trim() : randomBytes(32).toString("base64url"));
                passphrase = await client.readParameter(parameter);
                if (passphrase === undefined) throw new Error(`The stack passphrase '${parameter}' could not be read back.`);
            }
            writeFileSync(passphraseFile, passphrase, { mode: 0o600 });
            const config = await client.readObject(bucket, configKey);
            if (config !== undefined) writeFileSync(configFile, config, { mode: 0o600 });
        },

        async save() {
            if (existsSync(configFile)) await client.writeObject(bucket, configKey, readFileSync(configFile, "utf8"));
        }
    };
}

export async function awsStateClient(region) {
    const { S3Client, GetObjectCommand, PutObjectCommand } = await import("@aws-sdk/client-s3");
    const { SSMClient, GetParameterCommand, PutParameterCommand } = await import("@aws-sdk/client-ssm");
    const s3 = new S3Client({ region, ...connection() });
    const ssm = new SSMClient({ region, ...connection() });
    const optional = async (names, action) => {
        try { return await action(); }
        catch (error) {
            if (names.includes(error.name)) return undefined;
            throw error;
        }
    };
    return {
        readParameter: name => optional(["ParameterNotFound"], async () =>
            (await ssm.send(new GetParameterCommand({ Name: name, WithDecryption: true }))).Parameter.Value),
        // Another run can create the value first. The caller reads back whichever value was stored.
        createParameter: (name, value) => optional(["ParameterAlreadyExists"], () =>
            ssm.send(new PutParameterCommand({ Name: name, Value: value, Type: "SecureString", Overwrite: false }))),
        readObject: (bucket, key) => optional(["NoSuchKey"], async () =>
            (await s3.send(new GetObjectCommand({ Bucket: bucket, Key: key }))).Body.transformToString()),
        writeObject: (bucket, key, body) => s3.send(new PutObjectCommand({
            Bucket: bucket, Key: key, Body: body, ServerSideEncryption: "AES256", ContentType: "application/yaml"
        }))
    };
}

/** Creates the private, versioned state bucket. An existing bucket in this account is left as it is. */
export async function createStateBucket(bucket, region) {
    const { S3Client, CreateBucketCommand, HeadBucketCommand, PutBucketVersioningCommand, PutPublicAccessBlockCommand } =
        await import("@aws-sdk/client-s3");
    const s3 = new S3Client({ region, ...connection() });
    try {
        await s3.send(new HeadBucketCommand({ Bucket: bucket }));
        console.log(`State bucket '${bucket}' already exists.`);
        return;
    } catch (error) {
        if (error.$metadata?.httpStatusCode !== 404) throw error;
    }
    await s3.send(new CreateBucketCommand({ Bucket: bucket,
        ...(region === "us-east-1" ? {} : { CreateBucketConfiguration: { LocationConstraint: region } }) }));
    await s3.send(new PutPublicAccessBlockCommand({ Bucket: bucket, PublicAccessBlockConfiguration: {
        BlockPublicAcls: true, IgnorePublicAcls: true, BlockPublicPolicy: true, RestrictPublicBuckets: true } }));
    await s3.send(new PutBucketVersioningCommand({ Bucket: bucket, VersioningConfiguration: { Status: "Enabled" } }));
    console.log(`Created private, versioned state bucket '${bucket}'.`);
}
