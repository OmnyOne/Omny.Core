import { Miniflare } from "miniflare";
import { readFileSync, readdirSync } from "node:fs";
import { fileURLToPath } from "node:url";

export function createMiniflare(options = {}) {
  const dist = new URL("../dist/", import.meta.url);
  const modules = { "worker.js": { type: "esm", contents: readFileSync(new URL("worker.js", dist), "utf8") } };
  for (const name of readdirSync(new URL("component/", dist)).filter(name => name.endsWith(".wasm"))) {
    modules[`component/${name}`] = { type: "wasm", contents: new Uint8Array(readFileSync(new URL(`component/${name}`, dist))) };
  }
  return new Miniflare({
    workers: [{ config: {
      name: "omny-core-api",
      compatibilityDate: "2026-10-01",
      manifest: { mainModule: "worker.js", modulesRoot: fileURLToPath(dist), modules },
    } }],
    ...options,
  });
}
