import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import type { FunctionPackage } from "./packages.ts";
import { lambdaAlarms, queueAlarms, sweepAlarm } from "./monitoring.ts";

type Handler = { events: string[]; zip?: string };
const maxAttempts = 5;

export function lambdaLogGroup(name: string, prefix = "", options: pulumi.CustomResourceOptions = {}) {
    return new aws.cloudwatch.LogGroup(`${prefix}${name}-logs`, {
        name: `/omny/${prefix ? prefix.replace(/-$/, "") : pulumi.getProject()}/${pulumi.getStack()}/${name}`,
        retentionInDays: 7
    }, options);
}

export type EventDeliveryOptions = {
    apiRole: aws.iam.Role;
    /** Archive or directory holding a bootstrap that consumes events when OMNY_EVENT_CONSUMER is set. */
    artifact: pulumi.asset.Archive | string | FunctionPackage;
    handlers?: Record<string, Handler>;
    /** Settings every consumer needs, such as its database connection. */
    variables: Record<string, pulumi.Input<string>>;
    layers?: pulumi.Input<string>[];
    architecture?: "arm64" | "x86_64";
    memoryMb?: number;
    vpcConfig?: aws.types.input.lambda.FunctionVpcConfig;
    alarmActions?: pulumi.Input<string>[];
    /** Off keeps only the alarms that mean lost or stuck work: dead letters, failed recovery, and sweep finds. */
    detailedAlarms?: boolean;
    /** When to sweep for events that delivery and log recovery both missed. Defaults to once a day. */
    sweepSchedule?: string;
    /** Prepended to every resource name so several applications can share one account. */
    namePrefix?: string;
    tags?: Record<string, string>;
    provider?: aws.Provider;
    /** Extra permissions for functions that run application handlers. */
    handlerPolicies?: Record<string, pulumi.Input<string>>;
    /** Turn off for emulators without CloudWatch, Scheduler, or X-Ray integrations. */
    operations?: boolean;
};

export function addEventDelivery(options: EventDeliveryOptions) {
    const { apiRole, vpcConfig, provider, tags, alarmActions = [], layers = [], operations = true,
        detailedAlarms = true, sweepSchedule = "cron(0 9 * * ? *)" } = options;
    const prefix = options.namePrefix ?? "";
    const scoped = { provider };
    const source = (value: pulumi.asset.Archive | string | FunctionPackage) =>
        typeof value === "string" ? { code: new pulumi.asset.FileArchive(value) }
            : pulumi.asset.Archive.isInstance(value) ? { code: value } : value;
    const configured = options.handlers ?? {};
    const handlers: Record<string, Handler> = { ...configured, default: configured.default ?? { events: [] } };
    const destinations = new Map<string, string>();
    const queues = new Map<string, aws.sqs.Queue>();
    const deadQueues = new Map<string, aws.sqs.Queue>();
    for (const [name, handler] of Object.entries(handlers)) {
        if (!/^[a-z][a-z0-9-]{0,39}$/.test(name) || name === "recovery" || !Array.isArray(handler.events))
            throw new Error(`Invalid event handler configuration: ${name}`);
        for (const event of handler.events) {
            if (typeof event !== "string" || !event.trim() || destinations.has(event))
                throw new Error(`An event name is empty or mapped more than once: ${event}`);
            destinations.set(event, name);
        }
        const dead = new aws.sqs.Queue(`${prefix}events-${name}-dead`, { messageRetentionSeconds: 1_209_600, tags }, scoped);
        deadQueues.set(name, dead);
        queues.set(name, new aws.sqs.Queue(`${prefix}events-${name}`, {
            visibilityTimeoutSeconds: 180,
            redrivePolicy: dead.arn.apply(arn => JSON.stringify({ deadLetterTargetArn: arn, maxReceiveCount: maxAttempts })),
            tags
        }, scoped));
    }

    const defaultQueue = queues.get("default")!;
    const namedUrls = Object.fromEntries([...destinations].map(([event, name]) => [event, queues.get(name)!.url]));
    // The publisher needs only the queues. Consumers also receive the caller's settings.
    const queueVariables = {
        OMNY_SQS_DEFAULT_QUEUE: defaultQueue.url,
        OMNY_SQS_EVENT_QUEUES: pulumi.jsonStringify(namedUrls)
    };
    function sendPolicy(name: string, role: aws.iam.Role) {
        return new aws.iam.RolePolicy(`${prefix}${name}`, {
            role: role.id,
            policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
                Effect: "Allow", Action: "sqs:SendMessage", Resource: [...queues.values()].map(queue => queue.arn)
            }] })
        }, scoped);
    }

    const alarms: aws.cloudwatch.MetricAlarm[] = [];
    function createFunction(name: string, code: pulumi.asset.Archive | string | FunctionPackage, logs?: aws.cloudwatch.LogGroup,
        consume?: aws.sqs.Queue) {
        const role = new aws.iam.Role(`${prefix}event-${name}-role`, {
            assumeRolePolicy: aws.iam.assumeRolePolicyForPrincipal({ Service: "lambda.amazonaws.com" }), tags
        }, scoped);
        const dependencies: pulumi.Resource[] = [new aws.iam.RolePolicyAttachment(`${prefix}event-${name}-execution`, {
            role: role.name,
            policyArn: `arn:aws:iam::aws:policy/service-role/${vpcConfig ? "AWSLambdaVPCAccessExecutionRole" : "AWSLambdaBasicExecutionRole"}`
        }, scoped), sendPolicy(`event-${name}-send`, role)];
        if (operations) dependencies.push(new aws.iam.RolePolicyAttachment(`${prefix}event-${name}-trace`, {
            role: role.name, policyArn: "arn:aws:iam::aws:policy/AWSXRayDaemonWriteAccess"
        }, scoped));
        if (consume) {
            dependencies.push(new aws.iam.RolePolicy(`${prefix}event-${name}-receive`, {
                role: role.id,
                policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
                    Effect: "Allow",
                    Action: ["sqs:ReceiveMessage", "sqs:DeleteMessage", "sqs:GetQueueAttributes"],
                    Resource: consume.arn
                }] })
            }, scoped));
            for (const [policyName, policy] of Object.entries(options.handlerPolicies ?? {}))
                dependencies.push(new aws.iam.RolePolicy(`${prefix}event-${name}-${policyName}`, { role: role.id, policy }, scoped));
        }
        const fn = new aws.lambda.Function(`${prefix}event-${name}`, {
            runtime: "provided.al2023", handler: "bootstrap", architectures: [options.architecture ?? "arm64"],
            ...source(code), role: role.arn, vpcConfig, timeout: 30, memorySize: options.memoryMb ?? 256,
            layers,
            tracingConfig: { mode: operations ? "Active" : "PassThrough" },
            loggingConfig: { ...(logs ? { logGroup: logs.name } : {}), logFormat: "Text" },
            environment: { variables: { ...options.variables, ...queueVariables,
                OTEL_SERVICE_NAME: `${prefix || "omny-"}event-${name}`, OMNY_EVENT_CONSUMER: name,
                OMNY_EVENT_MAX_ATTEMPTS: String(maxAttempts) } },
            tags
        }, { ...scoped, dependsOn: dependencies });
        if (operations) {
            // A failing consumer ends in its dead-letter alarm. Recovery has no queue behind it, so its errors always count.
            if (detailedAlarms || !consume)
                alarms.push(...lambdaAlarms(`${prefix}event-${name}`, fn.name, alarmActions, 30_000, scoped, detailedAlarms));
            if (consume) alarms.push(...queueAlarms(`${prefix}events-${name}`, consume, deadQueues.get(name)!, alarmActions,
                scoped, detailedAlarms));
        }
        return fn;
    }

    const recoveryLogs = operations ? lambdaLogGroup("event-recovery", prefix, scoped) : undefined;
    const recovery = createFunction("recovery", options.artifact, recoveryLogs);
    if (recoveryLogs) alarms.push(sweepAlarm(`${prefix}outbox-sweep`, recoveryLogs, alarmActions, scoped));
    const logsRecovery = operations && process.env.OMNY_OUTBOX_LOG_RECOVERY !== "0";
    const account = operations ? aws.getCallerIdentityOutput({}, { provider }).accountId : undefined;
    function subscribeRecovery(name: string, source: aws.cloudwatch.LogGroup) {
        if (!logsRecovery) return;
        const permission = new aws.lambda.Permission(`${prefix}${name}-recovery-logs`, {
            action: "lambda:InvokeFunction", function: recovery.name, principal: "logs.amazonaws.com",
            sourceAccount: account,
            sourceArn: pulumi.interpolate`${source.arn}:*`
        }, scoped);
        new aws.cloudwatch.LogSubscriptionFilter(`${prefix}${name}-recovery`, {
            logGroup: source.name, destinationArn: recovery.arn,
            filterPattern: '?OMNY_OUTBOX_RECOVERY_REQUIRED ?"Status: error" ?"Status: timeout"'
        }, { ...scoped, dependsOn: permission });
    }

    for (const [name, queue] of queues) {
        const logs = operations ? lambdaLogGroup(`event-${name}`, prefix, scoped) : undefined;
        const consumer = createFunction(name, handlers[name].zip ?? options.artifact, logs, queue);
        if (logs) subscribeRecovery(`event-${name}`, logs);
        new aws.lambda.EventSourceMapping(`${prefix}event-${name}`, {
            eventSourceArn: queue.arn, functionName: consumer.arn, batchSize: 10,
            functionResponseTypes: ["ReportBatchItemFailures"]
        }, scoped);
    }

    if (operations) {
        const scheduleGroup = new aws.scheduler.ScheduleGroup(`${prefix}outbox`, { tags }, scoped);
        const scheduler = new aws.iam.Role(`${prefix}outbox-scheduler`, {
            assumeRolePolicy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
                Effect: "Allow", Action: "sts:AssumeRole", Principal: { Service: "scheduler.amazonaws.com" },
                Condition: { StringEquals: { "aws:SourceAccount": account, "aws:SourceArn": scheduleGroup.arn } }
            }] }),
            tags
        }, scoped);
        const invoke = new aws.iam.RolePolicy(`${prefix}outbox-scheduler-invoke`, {
            role: scheduler.id,
            policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
                Effect: "Allow", Action: "lambda:InvokeFunction", Resource: recovery.arn
            }] })
        }, scoped);
        new aws.scheduler.Schedule(`${prefix}outbox-recovery`, {
            groupName: scheduleGroup.name,
            scheduleExpression: sweepSchedule,
            flexibleTimeWindow: { mode: "OFF" },
            target: { arn: recovery.arn, roleArn: scheduler.arn, input: JSON.stringify({ recover: true }) }
        }, { ...scoped, dependsOn: invoke });
    }

    return { defaultQueue, variables: queueVariables, apiSend: sendPolicy("api-outbox-send", apiRole), subscribeRecovery, alarms };
}
