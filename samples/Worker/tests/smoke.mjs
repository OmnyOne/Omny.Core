import assert from "node:assert/strict";
import { spawn } from "node:child_process";
import { mkdtemp, rm } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { setTimeout as delay } from "node:timers/promises";

const state = await mkdtemp(join(tmpdir(), "omny-worker-"));
const wrangler = process.platform === "win32" ? "node_modules/.bin/wrangler.cmd" : "node_modules/.bin/wrangler";
const port = process.env.OMNY_WORKER_TEST_PORT ?? "18897";
let worker;
try {
    await run(["d1", "migrations", "apply", "DB", "--local", "--persist-to", state]);
    worker = spawn(wrangler, ["dev", "--port", port, "--persist-to", state], { stdio: "inherit" });
    const origin = "http://localhost:" + port;
    let response;
    for (let attempt = 0; attempt < 60; attempt++) {
        if (worker.exitCode !== null) throw new Error("Wrangler exited with " + worker.exitCode);
        try {
            response = await fetch(origin + "/api/tenant", { signal: AbortSignal.timeout(2000) });
            break;
        } catch {
            await delay(1000);
        }
    }
    assert.ok(response, "Worker did not become ready");
    assert.equal(response.status, 200);
    assert.equal(response.headers.get("cache-control"), "no-store");
    assert.equal((await response.json()).timeZone, "America/Toronto");
    assert.equal((await fetch(origin + "/api/visits?limit=1")).status, 200);
    assert.equal((await fetch(origin + "/api/visits?limit=invalid")).status, 400);
    const created = await fetch(origin + "/api/visits", { method: "POST", body: "Worker test" });
    assert.equal(created.status, 201);
    const visit = await created.json();
    const receipt = await fetch(origin + "/api/visits/" + visit.id + "/receipt");
    assert.equal(receipt.status, 200);
    assert.equal((await receipt.json()).sourceId, created.headers.get("x-request-id"));
    const preview = await fetch(origin + "/api/scheduling/courts/2027-01-15");
    assert.equal((await preview.json()).open, false);
    console.log("PASS Worker tenant, D1 visits, receipt and scheduling");
} finally {
    if (worker && worker.exitCode === null) {
        worker.kill("SIGTERM");
        await Promise.race([new Promise(resolve => worker.once("exit", resolve)), delay(5000)]);
    }
    await rm(state, { recursive: true, force: true });
}

function run(args) {
    return new Promise((resolve, reject) => {
        const child = spawn(wrangler, args, { stdio: "inherit", env: { ...process.env, CI: "1" } });
        child.once("error", reject);
        child.once("exit", code => code === 0 ? resolve() : reject(new Error("Wrangler exited with " + code)));
    });
}
