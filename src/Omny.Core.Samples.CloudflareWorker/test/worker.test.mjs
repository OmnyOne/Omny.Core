import assert from "node:assert/strict";
import { after, test } from "node:test";
import { createMiniflare } from "../scripts/miniflare.mjs";

const mf = createMiniflare();
after(() => mf.dispose());
const fetch = (path, init) => mf.dispatchFetch(`https://example.com${path}`, init);

test("C# greeting route, default and UTF-8 parameter", async () => {
  for (const [path, message] of [["/api/hello", "Hello, world!"], ["/api/hello/Ada", "Hello, Ada!"], ["/api/hello/%E4%B8%96%E7%95%8C", "Hello, 世界!"]]) {
    const response = await fetch(path);
    assert.equal(response.status, 200);
    assert.match(response.headers.get("content-type"), /application\/json/);
    assert.deepEqual(await response.json(), { message, runtime: "componentize-dotnet" });
  }
});

test("constraint syntax and typed binding are executed in C#", async () => {
  const response = await fetch("/API/ADD/20/22/");
  assert.equal(response.status, 200);
  assert.deepEqual(await response.json(), { sum: 42 });
  assert.equal((await fetch("/api/add/nope/2")).status, 400);
});

test("query binding and catch-all routes", async () => {
  const response = await fetch("/api/greet/Ada?greeting=Good+morning");
  assert.equal(await response.text(), "Good morning, Ada!");
  assert.deepEqual(await (await fetch("/api/files/a/b%20c.txt")).json(), { path: "a/b c.txt" });
  assert.deepEqual(await (await fetch("/api/files")).json(), { path: "" });
});

test("POST preserves arbitrary binary request/response body and headers", async () => {
  const body = new Uint8Array([0, 255, 128, 13, 10, 65]);
  const response = await fetch("/api/echo", {
    method: "POST", body,
    headers: { "content-type": "application/octet-stream", "x-request-id": "wasm-test" },
  });
  assert.equal(response.status, 200);
  assert.equal(response.headers.get("x-request-id"), "wasm-test");
  assert.equal(response.headers.get("content-type"), "application/octet-stream");
  assert.deepEqual(new Uint8Array(await response.arrayBuffer()), body);
});

test("404, 405 with Allow, and HEAD originate from the router", async () => {
  assert.equal((await fetch("/missing")).status, 404);
  const wrongMethod = await fetch("/api/hello", { method: "POST" });
  assert.equal(wrongMethod.status, 405);
  assert.match(wrongMethod.headers.get("allow"), /GET/);
  const head = await fetch("/api/hello", { method: "HEAD" });
  assert.equal(head.status, 200);
  assert.equal(await head.text(), "");
});

test("concurrent requests preserve their data while reusing the component", async () => {
  const responses = await Promise.all(Array.from({ length: 8 }, (_, n) => fetch(`/api/add/${n}/10`)));
  for (const [n, response] of responses.entries()) {
    assert.equal(response.status, 200);
    assert.deepEqual(await response.json(), { sum: n + 10 });
  }
});


test("repeated calls reuse the initialized C# routing application", async () => {
  for (const value of [1, 2, 3]) {
    const response = await fetch("/api/counter");
    assert.equal(response.status, 200);
    assert.deepEqual(await response.json(), { value });
  }
});
