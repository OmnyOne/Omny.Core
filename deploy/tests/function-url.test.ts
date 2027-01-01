import assert from "node:assert/strict";
import test from "node:test";
import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { addFunctionUrl } from "../function-url.ts";

pulumi.runtime.setMocks({
    newResource: args => ({ id: `${args.name}-id`, state: { ...args.inputs, name: args.name,
        ...(args.type.endsWith("FunctionUrl") ? { functionUrl: "https://abc.lambda-url.us-east-1.on.aws/", urlId: "abc" } : {}) } }),
    call: () => ({})
});

test("a function URL replaces API Gateway as the CloudFront origin", async () => {
    const fn = new aws.lambda.Function("api", { role: "arn:role", runtime: "provided.al2023", handler: "bootstrap" });
    const read = <T>(value: pulumi.Input<T>) => new Promise<unknown>(resolve => pulumi.output(value).apply(resolve));
    const live = addFunctionUrl("sample-api", fn, "aws");
    assert.equal(await read(live.domainName), "abc.lambda-url.us-east-1.on.aws");
    assert.equal(live.originPath, undefined);
    const emulated = addFunctionUrl("sample-local", fn, "floci");
    assert.deepEqual([await read(emulated.domainName), await read(emulated.originPath!)], ["localhost", "/lambda-url/abc"]);
});
