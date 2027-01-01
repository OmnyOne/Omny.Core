import assert from "node:assert/strict";
import { test } from "node:test";
import { gzipSync } from "node:zlib";
import { auditTraces, formatAudit } from "../audit.mjs";
import { startCollector } from "../collector.mjs";

let nextId = 0;
const id = () => (++nextId).toString(16).padStart(16, "0");
const request = (route, attributes = {}, duration = 5) => ({ traceId: id(), spanId: id(), parentSpanId: "", name: route, kind: 2,
    start: 0, duration, attributes: { "http.request.method": "GET", "http.route": route, ...attributes } });
const query = (parent, text, hash, { rows = 1, duration = 1 } = {}) => ({ traceId: parent.traceId, spanId: id(), parentSpanId: parent.spanId,
    name: "postgresql", kind: 3, start: 0, duration,
    attributes: { "db.query.text": text, "omny.db.parameters_hash": hash, "db.response.returned_rows": rows } });
const rules = audit => audit.findings.flatMap(item => item.operations.map(({ operation }) => `${item.rule} ${operation}`));

test("a query per row is one finding with its worst case", () => {
    const small = request("/items");
    const large = request("/items");
    const spans = [small, large, query(small, "SELECT 1", "a"), query(large, "SELECT 1", "a")];
    for (let row = 0; row < 12; row++) spans.push(query(large, "SELECT name\n  FROM owners WHERE id = @id", `owner-${row}`));
    const audit = auditTraces(spans);
    assert.deepEqual(rules(audit), ["repeated-call GET /items"]);
    assert.equal(audit.findings[0].worst, 12);
    assert.deepEqual(audit.findings[0].operations, [{ operation: "GET /items", worst: 12, occurrences: 1, traceId: large.traceId }]);
    assert.match(formatAudit(audit), /SELECT name FROM owners/);
});

test("each limit has its own finding", () => {
    const redundant = request("/redundant");
    const rows = request("/rows");
    const slow = request("/slow", {}, 1500);
    const failed = request("/failed", { "http.response.status_code": 503 });
    const many = request("/many");
    const audit = auditTraces([redundant, rows, slow, failed, many,
        ...[1, 2, 3].map(() => query(redundant, "SELECT a", "same")),
        query(rows, "SELECT b", "x", { rows: 1001 }), query(slow, "SELECT c", "x", { duration: 300 }),
        ...Array.from({ length: 31 }, (_, index) => query(many, `UPDATE t${index}`, "x"))]);
    assert.deepEqual(rules(audit).sort(), ["large-result GET /rows", "redundant-read GET /redundant", "server-error GET /failed",
        "slow-call GET /slow", "slow-operation GET /slow", "too-many-calls GET /many"]);
});

test("one statement in several operations is one finding", () => {
    const first = request("/first");
    const second = request("/second");
    const audit = auditTraces([first, second, ...[first, first, first, second, second, second, second].map(owner => query(owner, "SELECT a", "same"))]);
    assert.equal(audit.findings.length, 1);
    assert.deepEqual(audit.findings[0].operations.map(({ operation, worst }) => [operation, worst]), [["GET /second", 4], ["GET /first", 3]]);
});

test("writes are not redundant reads, and nested calls belong to their request", () => {
    const root = request("/nested");
    const inner = { ...request("/inner"), traceId: root.traceId, parentSpanId: root.spanId, kind: 1 };
    const audit = auditTraces([root, inner, ...[1, 2, 3].map(() => query(inner, "INSERT INTO t VALUES (1)", "same"))]);
    assert.deepEqual(audit.findings, []);
    assert.equal(audit.operations[0].maxCalls, 3);
});

test("reads repeated across requests are cache candidates", () => {
    const requests = Array.from({ length: 40 }, () => request("/page"));
    const audit = auditTraces([...requests, ...requests.map(item => query(item, "SELECT settings", "tenant")),
        ...requests.map((item, index) => query(item, "SELECT item", `item-${index}`))]);
    assert.deepEqual(audit.cacheCandidates, [{ subject: "SELECT settings", executions: 40, distinct: 1 }]);
    assert.deepEqual(audit.findings, []);
});

test("an empty or incomplete capture fails", () => {
    assert.throws(() => auditTraces([]), /No requests/);
    const lost = request("/lost");
    assert.throws(() => auditTraces([request("/kept"), query(lost, "SELECT 1", "a")]), /dropped/);
});

test("the collector decodes compressed OTLP protobuf", async () => {
    const collector = await startCollector();
    try {
        const attribute = (key, value) => message(9, [...text(1, key), ...message(2, value)]);
        const span = [...bytes(1, Buffer.alloc(16, 0xab)), ...bytes(2, Buffer.alloc(8, 1)), ...bytes(4, Buffer.alloc(8, 2)),
            ...text(5, "GET"), 6 << 3, 2, ...fixed(7, 1_000_000_000n), ...fixed(8, 1_012_500_000n),
            ...attribute("http.route", text(1, "/items")), ...attribute("http.response.status_code", [3 << 3, 0xc8, 1])];
        const resource = message(1, message(1, [...text(1, "service.name"), ...message(2, text(1, "api"))]));
        const body = Buffer.from(message(1, [...resource, ...message(2, message(2, span))]));
        const send = (payload, headers = {}) => fetch(collector.endpoint, { method: "POST", body: payload, headers });
        assert.equal((await send(gzipSync(body), { "content-encoding": "gzip" })).status, 200);
        assert.deepEqual(collector.spans, [{ service: "api", traceId: "ab".repeat(16), spanId: "01".repeat(8), parentSpanId: "02".repeat(8),
            name: "GET", kind: 2, start: 1000, duration: 12.5, attributes: { "http.route": "/items", "http.response.status_code": 200 } }]);
        assert.equal((await send(body.subarray(0, 40))).status, 400);
        assert.throws(() => collector.spans, /truncated/);
    } finally {
        await collector.close();
    }
});

function varint(value) {
    const result = [];
    for (; value > 127; value >>>= 7) result.push(value & 127 | 128);
    return [...result, value];
}
function bytes(field, value) { return [...varint(field << 3 | 2), ...varint(value.length), ...value]; }
function text(field, value) { return bytes(field, Buffer.from(value)); }
function message(field, value) { return bytes(field, value); }
function fixed(field, value) {
    const buffer = Buffer.alloc(8);
    buffer.writeBigUInt64LE(value);
    return [field << 3 | 1, ...buffer];
}
