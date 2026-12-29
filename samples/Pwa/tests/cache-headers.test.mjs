import assert from "node:assert/strict";
import test from "node:test";
import { readFile } from "node:fs/promises";

const headers = await readFile(new URL("../_headers", import.meta.url), "utf8");

test("Pages revalidates the root and keeps fingerprinted assets immutable", () => {
    assert.match(headers, /^\/\*\n  Cache-Control: no-store$/m);
    assert.match(headers, /^\/tenant-ui\/\*\n  ! Cache-Control\n  Cache-Control: public, max-age=31536000, immutable$/m);
    assert.match(headers, /^\/assets\/\*\n  ! Cache-Control\n  Cache-Control: public, max-age=31536000, immutable$/m);
});
