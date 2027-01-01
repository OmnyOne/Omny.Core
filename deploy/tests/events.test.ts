import assert from "node:assert/strict";
import test from "node:test";
import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { addEventDelivery, lambdaLogGroup } from "../events.ts";

const resources: Array<{ type: string; name: string; inputs: Record<string, any> }> = [];
pulumi.runtime.setMocks({
    newResource: args => {
        resources.push({ type: args.type, name: args.name, inputs: args.inputs });
        return { id: `${args.name}-id`, state: { ...args.inputs, arn: `arn:${args.name}`, url: `https://queue/${args.name}`, name: args.inputs.name ?? args.name } };
    },
    call: () => ({ accountId: "123456789012" })
}, "omny-test", "dev", false);

function role() {
    return new aws.iam.Role("api", { assumeRolePolicy: "{}" });
}

async function settle() {
    for (let round = 0; round < 20; round++) await new Promise(resolve => setImmediate(resolve));
}

const ofType = (type: string) => resources.filter(resource => resource.type === type);

test("events share one artifact between a scoped consumer and recovery function", async () => {
    resources.length = 0;
    const delivery = addEventDelivery({
        apiRole: role(), artifact: ".", variables: { OMNY_DATABASE: "db", FEATURE: "on" }, namePrefix: "sample-",
        architecture: "x86_64", tags: { application: "sample" }, handlerPolicies: { mail: "{}" }
    });
    delivery.subscribeRecovery("api", lambdaLogGroup("api", "sample-"));
    await settle();

    assert.ok(resources.filter(resource => resource.name !== "api").every(resource => resource.name.startsWith("sample-")),
        "every resource is scoped to its application");
    const functions = ofType("aws:lambda/function:Function");
    assert.deepEqual(functions.map(item => item.name).sort(), ["sample-event-default", "sample-event-recovery"]);
    for (const item of functions) {
        const variables = item.inputs.environment.variables;
        assert.equal(variables.OMNY_EVENT_CONSUMER, item.name.replace("sample-event-", ""));
        assert.equal(variables.OMNY_DATABASE, "db");
        assert.equal(variables.FEATURE, "on");
        assert.equal(variables.OMNY_SQS_DEFAULT_QUEUE, "https://queue/sample-events-default");
        assert.deepEqual(item.inputs.architectures, ["x86_64"]);
    }
    assert.deepEqual(Object.keys(delivery.variables).sort(), ["OMNY_SQS_DEFAULT_QUEUE", "OMNY_SQS_EVENT_QUEUES"]);
    assert.ok(resources.some(resource => resource.name === "sample-event-default-mail"));
    assert.ok(!resources.some(resource => resource.name === "sample-event-recovery-mail"),
        "recovery does not run handlers, so it does not receive their permissions");
    assert.deepEqual(ofType("aws:scheduler/schedule:Schedule").map(item => item.inputs.scheduleExpression), ["cron(0 9 * * ? *)"]);
    assert.deepEqual(ofType("aws:cloudwatch/logSubscriptionFilter:LogSubscriptionFilter").map(item => item.name).sort(),
        ["sample-api-recovery", "sample-event-default-recovery"]);
    assert.ok(ofType("aws:lambda/eventSourceMapping:EventSourceMapping")[0].inputs.functionResponseTypes
        .includes("ReportBatchItemFailures"));
});

test("essential alarms cover lost work and tell the alert topic when the daily sweep finds events", async () => {
    resources.length = 0;
    addEventDelivery({ apiRole: role(), artifact: ".", variables: {}, namePrefix: "sample-",
        alarmActions: ["arn:alerts"], detailedAlarms: false });
    await settle();
    const alarms = ofType("aws:cloudwatch/metricAlarm:MetricAlarm");
    assert.deepEqual(alarms.map(item => item.name).sort(),
        ["sample-event-recovery-errors", "sample-events-default-dead-letter", "sample-outbox-sweep-recovered"]);
    assert.ok(alarms.every(item => item.inputs.actionsEnabled && item.inputs.alarmActions[0] === "arn:alerts"));
    const [filter] = ofType("aws:cloudwatch/logMetricFilter:LogMetricFilter");
    const sweep = alarms.find(item => item.name === "sample-outbox-sweep-recovered")!;
    assert.equal(filter.inputs.pattern, '"OMNY_OUTBOX_SWEEP_RECOVERED"');
    assert.equal(sweep.inputs.metricName, filter.inputs.metricTransformation.name);
    assert.equal(sweep.inputs.namespace, filter.inputs.metricTransformation.namespace);
});

test("emulators get queues and consumers without AWS operations resources", async () => {
    resources.length = 0;
    addEventDelivery({ apiRole: role(), artifact: ".", variables: {}, namePrefix: "sample-", operations: false });
    await settle();
    assert.equal(ofType("aws:sqs/queue:Queue").length, 2);
    assert.equal(ofType("aws:lambda/function:Function").length, 2);
    for (const type of ["aws:scheduler/schedule:Schedule", "aws:cloudwatch/metricAlarm:MetricAlarm",
        "aws:cloudwatch/logGroup:LogGroup", "aws:cloudwatch/logSubscriptionFilter:LogSubscriptionFilter"])
        assert.equal(ofType(type).length, 0, type);
});

test("an event can only be routed to one named handler", () => {
    assert.throws(() => addEventDelivery({ apiRole: role(), artifact: ".", variables: {},
        handlers: { first: { events: ["a.v1"] }, second: { events: ["a.v1"] } } }), /mapped more than once/);
});
