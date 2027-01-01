import assert from "node:assert/strict";
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import test from "node:test";
import { packageKey } from "../packages.ts";

test("a package key follows the names and contents of its files", t => {
    const directory = mkdtempSync(join(tmpdir(), "omny-package-"));
    t.after(() => rmSync(directory, { recursive: true }));
    mkdirSync(join(directory, "migrations"));
    writeFileSync(join(directory, "bootstrap"), "one");
    writeFileSync(join(directory, "migrations", "001.sql"), "select 1");
    const first = packageKey("api", directory);
    assert.match(first, /^api\/[0-9a-f]{32}\.zip$/);
    assert.equal(packageKey("api", directory), first);
    writeFileSync(join(directory, "migrations", "001.sql"), "select 2");
    assert.notEqual(packageKey("api", directory), first);
});
