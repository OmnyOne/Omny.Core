import { createMiniflare } from "./miniflare.mjs";

const mf = createMiniflare({ host: "127.0.0.1", port: 8787 });
console.log(`Omny WASM API listening at ${await mf.ready}`);
for (const signal of ["SIGINT", "SIGTERM"]) {
  process.once(signal, async () => { await mf.dispose(); process.exit(0); });
}
