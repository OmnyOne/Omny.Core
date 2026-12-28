import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";
import { lambdaAlarms, queueAlarms } from "./monitoring.js";

type Handler = { events: string[]; zip?: string };

export function lambdaLogGroup(name: string) {
    return new aws.cloudwatch.LogGroup(`${name}-logs`, {
        name: `/omny/${pulumi.getProject()}/${pulumi.getStack()}/${name}`,
        retentionInDays: 7
    });
}

export function addEventDelivery(apiRole: aws.iam.Role, database: pulumi.Input<string>,
    vpcConfig: aws.types.input.lambda.FunctionVpcConfig | undefined, overrides: pulumi.Input<string>,
    telemetry: { layers: pulumi.Input<string>[]; variables: Record<string, string> },
    alarmActions: pulumi.Input<string>[] = []) {
    const artifact = process.env.OMNY_EVENT_LAMBDA_ZIP;
    if (!artifact) throw new Error("Set OMNY_EVENT_LAMBDA_ZIP to the native event handler archive.");
    const configured: Record<string, Handler> = JSON.parse(process.env.OMNY_EVENT_HANDLERS ?? "{}");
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
        const dead = new aws.sqs.Queue(`events-${name}-dead`, { messageRetentionSeconds: 1_209_600 });
        deadQueues.set(name, dead);
        queues.set(name, new aws.sqs.Queue(`events-${name}`, {
            visibilityTimeoutSeconds: 180,
            redrivePolicy: dead.arn.apply(arn => JSON.stringify({ deadLetterTargetArn: arn, maxReceiveCount: 5 }))
        }));
    }

    const defaultQueue = queues.get("default")!;
    const namedUrls = Object.fromEntries([...destinations].map(([event, name]) => [event, queues.get(name)!.url]));
    const variables = {
        OMNY_DATABASE: database,
        OMNY_TENANT_DATABASES_JSON: overrides,
        OMNY_SQS_DEFAULT_QUEUE: defaultQueue.url,
        OMNY_SQS_EVENT_QUEUES: pulumi.jsonStringify(namedUrls)
    };
    function sendPolicy(name: string, role: aws.iam.Role) {
        return new aws.iam.RolePolicy(name, {
            role: role.id,
            policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
                Effect: "Allow", Action: "sqs:SendMessage", Resource: [...queues.values()].map(queue => queue.arn)
            }] })
        });
    }

    const alarms: aws.cloudwatch.MetricAlarm[] = [];
    function createFunction(name: string, zip: string, logs: aws.cloudwatch.LogGroup, consume?: aws.sqs.Queue) {
        const role = new aws.iam.Role(`event-${name}-role`, {
            assumeRolePolicy: aws.iam.assumeRolePolicyForPrincipal({ Service: "lambda.amazonaws.com" })
        });
        const execution = new aws.iam.RolePolicyAttachment(`event-${name}-execution`, {
            role: role.name,
            policyArn: `arn:aws:iam::aws:policy/service-role/${vpcConfig ? "AWSLambdaVPCAccessExecutionRole" : "AWSLambdaBasicExecutionRole"}`
        });
        const xray = new aws.iam.RolePolicyAttachment(`event-${name}-trace`, {
            role: role.name, policyArn: "arn:aws:iam::aws:policy/AWSXRayDaemonWriteAccess"
        });
        const send = sendPolicy(`event-${name}-send`, role);
        const receive = consume ? new aws.iam.RolePolicy(`event-${name}-receive`, {
            role: role.id,
            policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
                Effect: "Allow",
                Action: ["sqs:ReceiveMessage", "sqs:DeleteMessage", "sqs:GetQueueAttributes"],
                Resource: consume.arn
            }] })
        }) : undefined;
        const fn = new aws.lambda.Function(`event-${name}`, {
            runtime: "provided.al2023", handler: "bootstrap", architectures: ["arm64"],
            code: new pulumi.asset.FileArchive(zip), role: role.arn, vpcConfig, timeout: 30, memorySize: 256,
            layers: telemetry.layers,
            tracingConfig: { mode: "Active" },
            loggingConfig: { logGroup: logs.name, logFormat: "Text" },
            environment: { variables: { ...variables, ...telemetry.variables,
                OTEL_SERVICE_NAME: `omny-event-${name}`, OMNY_EVENT_CONSUMER: name } }
        }, { dependsOn: receive ? [execution, send, receive, xray] : [execution, send, xray] });
        alarms.push(...lambdaAlarms(`event-${name}`, fn.name, alarmActions, 30_000));
        if (consume) alarms.push(...queueAlarms(`events-${name}`, consume, deadQueues.get(name)!, alarmActions));
        return fn;
    }

    const recovery = createFunction("recovery", artifact, lambdaLogGroup("event-recovery"));
    const logsRecovery = process.env.OMNY_OUTBOX_LOG_RECOVERY !== "0";
    const account = aws.getCallerIdentityOutput().accountId;
    function subscribeRecovery(name: string, source: aws.cloudwatch.LogGroup) {
        if (!logsRecovery) return;
        const permission = new aws.lambda.Permission(`${name}-recovery-logs`, {
            action: "lambda:InvokeFunction", function: recovery.name, principal: "logs.amazonaws.com",
            sourceAccount: account,
            sourceArn: pulumi.interpolate`${source.arn}:*`
        });
        new aws.cloudwatch.LogSubscriptionFilter(`${name}-recovery`, {
            logGroup: source.name, destinationArn: recovery.arn,
            filterPattern: '?OMNY_OUTBOX_RECOVERY_REQUIRED ?"Status: error" ?"Status: timeout"'
        }, { dependsOn: permission });
    }

    for (const [name, queue] of queues) {
        const logs = lambdaLogGroup(`event-${name}`);
        const consumer = createFunction(name, handlers[name].zip ?? artifact, logs, queue);
        subscribeRecovery(`event-${name}`, logs);
        new aws.lambda.EventSourceMapping(`event-${name}`, {
            eventSourceArn: queue.arn, functionName: consumer.arn, batchSize: 10,
            functionResponseTypes: ["ReportBatchItemFailures"]
        });
    }

    const scheduleGroup = new aws.scheduler.ScheduleGroup("outbox");
    const scheduler = new aws.iam.Role("outbox-scheduler", {
        assumeRolePolicy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
            Effect: "Allow", Action: "sts:AssumeRole", Principal: { Service: "scheduler.amazonaws.com" },
            Condition: { StringEquals: { "aws:SourceAccount": account, "aws:SourceArn": scheduleGroup.arn } }
        }] })
    });
    const invoke = new aws.iam.RolePolicy("outbox-scheduler-invoke", {
        role: scheduler.id,
        policy: pulumi.jsonStringify({ Version: "2012-10-17", Statement: [{
            Effect: "Allow", Action: "lambda:InvokeFunction", Resource: recovery.arn
        }] })
    });
    new aws.scheduler.Schedule("outbox-recovery", {
        groupName: scheduleGroup.name,
        scheduleExpression: "rate(1 minute)",
        flexibleTimeWindow: { mode: "OFF" },
        target: { arn: recovery.arn, roleArn: scheduler.arn, input: JSON.stringify({ recover: true }) }
    }, { dependsOn: invoke });

    return { variables, apiSend: sendPolicy("api-outbox-send", apiRole), subscribeRecovery, alarms };
}
