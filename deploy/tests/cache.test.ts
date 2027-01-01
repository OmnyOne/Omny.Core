import assert from "node:assert/strict";
import test from "node:test";
import { uiCacheControl } from "../cache.ts";

test("only content-hashed UI files are cached permanently", () => {
    for (const key of ["_framework/App.fyxw3toerg.wasm", "_framework/App.fyxw3toerg.wasm.br", "assets/index-B1x_9aZQ.js"])
        assert.match(uiCacheControl(key), /immutable/, key);
    for (const key of ["index.html", "css/app.css", "_framework/blazor.webassembly.js", "service-worker.js", "icon-something.png"])
        assert.equal(uiCacheControl(key), "no-cache", key);
});
