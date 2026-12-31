import * as aws from "@pulumi/aws";
import * as pulumi from "@pulumi/pulumi";

export function lambdaAlarms(name: string, functionName: pulumi.Input<string>, actions: pulumi.Input<string>[] = [],
    timeoutMs = 15_000, options: pulumi.CustomResourceOptions = {}, detailed = true) {
    const dimensions = { FunctionName: functionName };
    const common = { namespace: "AWS/Lambda", dimensions, period: 60, evaluationPeriods: 1,
        comparisonOperator: "GreaterThanThreshold", threshold: 0, treatMissingData: "notBreaching",
        actionsEnabled: actions.length > 0, alarmActions: actions } as const;
    const errors = new aws.cloudwatch.MetricAlarm(`${name}-errors`, {
        ...common, alarmDescription: `${name} Lambda reported an execution error.`, metricName: "Errors", statistic: "Sum"
    }, options);
    if (!detailed) return [errors];
    return [
        errors,
        new aws.cloudwatch.MetricAlarm(`${name}-throttles`, {
            ...common, alarmDescription: `${name} Lambda was throttled.`, metricName: "Throttles", statistic: "Sum"
        }, options),
        new aws.cloudwatch.MetricAlarm(`${name}-latency`, {
            ...common, alarmDescription: `${name} Lambda exceeded ${timeoutMs * 0.8}ms, 80% of its ${timeoutMs}ms timeout.`,
            metricName: "Duration", statistic: "Maximum", threshold: timeoutMs * 0.8
        }, options)
    ];
}

export function queueAlarms(name: string, queue: aws.sqs.Queue, deadLetter: aws.sqs.Queue,
    actions: pulumi.Input<string>[] = [], options: pulumi.CustomResourceOptions = {}, detailed = true) {
    const common = { namespace: "AWS/SQS", period: 60, evaluationPeriods: 1,
        comparisonOperator: "GreaterThanThreshold", threshold: 0, treatMissingData: "notBreaching",
        actionsEnabled: actions.length > 0, alarmActions: actions } as const;
    const age = () => new aws.cloudwatch.MetricAlarm(`${name}-age`, {
        ...common, alarmDescription: `${name} queue has a message older than five minutes.`,
        dimensions: { QueueName: queue.name }, metricName: "ApproximateAgeOfOldestMessage", statistic: "Maximum", threshold: 300
    }, options);
    return [
        ...(detailed ? [age()] : []),
        new aws.cloudwatch.MetricAlarm(`${name}-dead-letter`, {
            ...common, alarmDescription: `${name} dead-letter queue contains a visible message.`,
            dimensions: { QueueName: deadLetter.name }, metricName: "ApproximateNumberOfMessagesVisible", statistic: "Maximum"
        }, options)
    ];
}

/** Alerts when the scheduled sweep publishes events that every earlier delivery attempt missed. */
export function sweepAlarm(name: string, logs: aws.cloudwatch.LogGroup, actions: pulumi.Input<string>[] = [],
    options: pulumi.CustomResourceOptions = {}) {
    const metric = new aws.cloudwatch.LogMetricFilter(`${name}-recovered`, {
        logGroupName: logs.name, pattern: '"OMNY_OUTBOX_SWEEP_RECOVERED"',
        metricTransformation: { namespace: "Omny/Events", name: pulumi.interpolate`${logs.name}/sweep-recovered`, value: "1" }
    }, options);
    return new aws.cloudwatch.MetricAlarm(`${name}-recovered`, {
        alarmDescription: "The daily outbox sweep found events that normal delivery and log recovery missed. "
            + "It has tried to deliver them. Check the recovery function's log for the count, then find out why they were missed.",
        namespace: "Omny/Events", metricName: metric.metricTransformation.name, statistic: "Sum",
        period: 60, evaluationPeriods: 1, comparisonOperator: "GreaterThanThreshold", threshold: 0,
        treatMissingData: "notBreaching", actionsEnabled: actions.length > 0, alarmActions: actions
    }, options);
}
