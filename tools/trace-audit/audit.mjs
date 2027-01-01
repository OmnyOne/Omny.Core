const server = 2;
const client = 3;
const producer = 4;
const consumer = 5;

export const defaultLimits = {
    /** The same statement or request in one operation. Loops over rows show up here. */
    repeatedCalls: 10,
    /** The same read with the same parameters in one operation. */
    redundantReads: 3,
    /** All database, cache, and HTTP calls in one operation. */
    totalCalls: 30,
    /** Rows returned by one statement. */
    rows: 1000,
    callMs: 250,
    operationMs: 1000,
    /** How often a read repeats across operations before it is listed as a cache candidate. */
    cacheRepeats: 20
};

/**
 * Groups every outbound call under the request or event that caused it and reports the operations that exceed a limit.
 * It needs every span, so a capture with gaps is an error and not a pass.
 */
export function auditTraces(spans, { limits: overrides = {}, ignore = () => false } = {}) {
    const limits = { ...defaultLimits, ...overrides };
    const byId = new Map(spans.map(span => [span.traceId + span.spanId, span]));
    const operations = new Map();
    let missingParents = 0;
    let backgroundCalls = 0;
    for (const span of spans)
        if (span.kind === server || span.kind === producer || span.kind === consumer) operations.set(span, []);
    for (const span of spans) {
        if (span.kind !== client) continue;
        let owner = span;
        while (!operations.has(owner) && owner.parentSpanId) {
            const parent = byId.get(owner.traceId + owner.parentSpanId);
            if (!parent) break;
            owner = parent;
        }
        if (operations.has(owner)) operations.get(owner).push(span);
        else if (owner.parentSpanId) missingParents++;
        else backgroundCalls++;
    }

    // One statement often causes the same finding in many operations, so a finding lists them instead of repeating.
    const findings = new Map();
    const report = (rule, operation, span, subject, value, limit) => {
        const key = subject ? rule + "\n" + subject : rule + "\n\n" + operation;
        const finding = findings.get(key) ?? { rule, subject, limit, operations: new Map() };
        const entry = finding.operations.get(operation) ?? { operation, worst: 0, occurrences: 0, traceId: "" };
        entry.occurrences++;
        if (value > entry.worst) Object.assign(entry, { worst: round(value), traceId: span.traceId });
        finding.operations.set(operation, entry);
        findings.set(key, finding);
    };
    const summaries = new Map();
    const reads = new Map();
    for (const [span, calls] of operations) {
        if (ignore(span)) continue;
        const operation = operationName(span);
        const summary = summaries.get(operation) ?? { operation, count: 0, calls: [], durations: [] };
        summary.count++;
        summary.calls.push(calls.length);
        summary.durations.push(span.duration);
        summaries.set(operation, summary);

        const status = span.attributes["http.response.status_code"];
        if (status >= 500) report("server-error", operation, span, `HTTP ${status}`, 1, 0);
        if (span.duration > limits.operationMs) report("slow-operation", operation, span, "", span.duration, limits.operationMs);
        if (calls.length > limits.totalCalls) report("too-many-calls", operation, span, "", calls.length, limits.totalCalls);

        const repeated = new Map();
        const redundant = new Map();
        for (const call of calls) {
            const subject = callName(call);
            increment(repeated, subject);
            if (call.duration > limits.callMs) report("slow-call", operation, span, subject, call.duration, limits.callMs);
            const rows = call.attributes["db.response.returned_rows"] ?? 0;
            if (rows > limits.rows) report("large-result", operation, span, subject, rows, limits.rows);
            const parameters = call.attributes["omny.db.parameters_hash"];
            if (parameters === undefined || !isRead(subject)) continue;
            increment(redundant, subject + "\n" + parameters, subject);
            const read = reads.get(subject) ?? { subject, executions: 0, parameters: new Set() };
            read.executions++;
            read.parameters.add(parameters);
            reads.set(subject, read);
        }
        for (const [subject, { count }] of repeated)
            if (count >= limits.repeatedCalls) report("repeated-call", operation, span, subject, count, limits.repeatedCalls);
        for (const { count, label } of redundant.values())
            // A loop is already reported above, where the limit says more about the cause.
            if (count >= limits.redundantReads && repeated.get(label).count < limits.repeatedCalls)
                report("redundant-read", operation, span, label, count, limits.redundantReads);
    }
    if (summaries.size === 0) throw new Error("No requests were traced, so there is nothing to audit.");
    if (missingParents > 0) throw new Error(`${missingParents} calls have no captured request. Spans were dropped, so the audit would be incomplete.`);

    return {
        limits,
        spans: spans.length,
        backgroundCalls,
        findings: [...findings.values()].map(finding => {
            const affected = [...finding.operations.values()].sort((a, b) => b.worst - a.worst);
            return { ...finding, worst: affected[0].worst, operations: affected };
        }).sort((a, b) => a.rule.localeCompare(b.rule) || b.worst - a.worst),
        operations: [...summaries.values()].map(({ operation, count, calls, durations }) => ({
            operation, count, maxCalls: Math.max(...calls), medianCalls: percentile(calls, 0.5),
            p50Ms: round(percentile(durations, 0.5)), p95Ms: round(percentile(durations, 0.95))
        })).sort((a, b) => b.maxCalls - a.maxCalls),
        cacheCandidates: [...reads.values()]
            .map(({ subject, executions, parameters }) => ({ subject, executions, distinct: parameters.size }))
            .filter(read => read.executions / read.distinct >= limits.cacheRepeats)
            .sort((a, b) => b.executions - a.executions)
    };
}

export function formatAudit(audit) {
    const cell = value => String(value).replaceAll("|", "\\|");
    const code = value => value ? "`" + cell(value.length > 220 ? value.slice(0, 217) + "..." : value).replaceAll("`", "'") + "`" : "";
    const table = (headers, rows) => [headers, headers.map(() => "---"), ...rows].map(row => `| ${row.join(" | ")} |`).join("\n");
    return [
        "# Performance audit",
        `${audit.findings.length} findings from ${audit.operations.reduce((total, item) => total + item.count, 0)} operations and ${audit.spans} spans.`,
        "## Findings",
        audit.findings.length === 0 ? "None." : table(["Rule", "Worst", "Limit", "Operations (worst, times)", "Call", "Worst trace"],
            audit.findings.map(item => [item.rule, item.worst, item.limit,
                item.operations.map(entry => `${cell(entry.operation)} (${entry.worst}, ${entry.occurrences}x)`).join("<br>"),
                code(item.subject), item.operations[0].traceId])),
        "## Cache candidates",
        "Reads that kept returning to the same few parameters across operations. These do not fail the audit.",
        audit.cacheCandidates.length === 0 ? "None." : table(["Executions", "Distinct parameters", "Call"],
            audit.cacheCandidates.map(item => [item.executions, item.distinct, code(item.subject)])),
        "## Operations",
        table(["Operation", "Count", "Median calls", "Max calls", "p50 ms", "p95 ms"],
            audit.operations.map(item => [cell(item.operation), item.count, item.medianCalls, item.maxCalls, item.p50Ms, item.p95Ms]))
    ].join("\n\n") + "\n";
}

export function operationName(span) {
    const method = span.attributes["http.request.method"];
    if (!method) return [span.name, span.attributes["omny.event.type"]].filter(Boolean).join(" ");
    return `${method} ${span.attributes["http.route"] ?? withoutIds(span.attributes["url.path"] ?? span.name)}`;
}

function callName(span) {
    const query = span.attributes["db.query.text"];
    if (query) return query.replace(/\s+/g, " ").trim();
    const url = span.attributes["url.full"];
    if (!url) return span.name;
    const { origin, pathname } = new URL(url);
    return `${span.attributes["http.request.method"] ?? ""} ${origin}${withoutIds(pathname)}`.trim();
}

function isRead(query) {
    return /^(select|with)\b/i.test(query) && !/\b(insert into|update|delete from)\b/i.test(query);
}

function withoutIds(path) {
    return path.replace(/[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/gi, "{id}").replace(/\/\d+(?=\/|$)/g, "/{id}");
}

function increment(counts, key, label) {
    const entry = counts.get(key) ?? { count: 0, label };
    entry.count++;
    counts.set(key, entry);
}

export function percentile(values, fraction) {
    const sorted = [...values].sort((a, b) => a - b);
    return sorted[Math.max(0, Math.ceil(sorted.length * fraction) - 1)];
}

function round(value) {
    return Math.round(value * 10) / 10;
}
