import assert from "node:assert/strict";
import test from "node:test";
import { listSql, purgeSql, replaySql } from "../tools/outbox.mjs";

test("manual replay only releases an explicitly selected dead-letter UUID", () => {
    const sql = replaySql("E3B0C442-98FC-1C14-9AFB-4C8996FB9242");
    assert.match(sql, /attempts = 0/);
    assert.match(sql, /dead_lettered_at = NULL/);
    assert.match(sql, /sent_at IS NULL AND dead_lettered_at IS NOT NULL/);
    assert.match(sql, /e3b0c442-98fc-1c14-9afb-4c8996fb9242/);
    assert.throws(() => replaySql("poison-event"), /UUID/);
});

test("retention only removes completed or dead-lettered rows older than a bounded age", () => {
    const sql = purgeSql(90);
    assert.match(sql, /created_at < datetime\('now', '-90 days'\)/);
    assert.match(sql, /sent_at IS NOT NULL OR dead_lettered_at IS NOT NULL/);
    assert.throws(() => purgeSql(0), /between 1 and 3650/);
    assert.throws(() => purgeSql(3651), /between 1 and 3650/);
});

test("operator listing is bounded and includes delivery failure state", () => {
    assert.match(listSql, /last_error, dead_lettered_at/);
    assert.match(listSql, /LIMIT 100/);
});
