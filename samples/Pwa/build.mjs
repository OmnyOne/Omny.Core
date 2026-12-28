import { createHash } from "node:crypto";
import { access, cp, mkdir, readFile, readdir, rm, writeFile } from "node:fs/promises";
import { join, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const [directory, app] = process.argv.slice(2);
if (!directory || !["blazor", "react"].includes(app))
    throw new Error("Usage: node build.mjs <published web root> <blazor|react>");

const output = resolve(directory);
const source = fileURLToPath(new URL("../Blazor/wwwroot/", import.meta.url));
const generated = new Set(["tenant-ui.json", "pwa-release.json", "service-worker.js", "_headers"]);
const hash = value => createHash("sha256").update(value).digest("hex").slice(0, 24);

const index = await readFile(join(output, "index.html"), "utf8");
if (app === "blazor") {
    const references = [
        index.match(/(?:src|href)="([^" ]*assets\/tenant-ui\.[a-z0-9]+\.mjs)"/)?.[1],
        index.match(/src="([^" ]*_framework\/blazor\.webassembly\.[a-z0-9]+\.js)"/)?.[1]
    ];
    if (references.some(reference => !reference))
        throw new Error("The published Blazor index must reference fingerprinted PWA and WebAssembly scripts.");
    for (const reference of references)
        await access(join(output, reference));

    const frameworkAssets = await files(join(output, "_framework"));
    if (frameworkAssets.length === 0)
        throw new Error("The published Blazor app must contain fingerprinted WebAssembly framework assets.");
    const unhashedAssets = frameworkAssets.filter(asset => !/^.+\.[a-z0-9]{10}\.[^.]+$/.test(asset));
    if (unhashedAssets.length > 0)
        throw new Error(`Blazor framework assets must be fingerprinted: ${unhashedAssets.join(", ")}`);
}

if (app === "react") {
    for (const asset of ["manifest.webmanifest", "app-icon-192.png", "app-icon-512.png"])
        await cp(join(source, asset), join(output, asset));
}

await rm(join(output, "tenant-ui"), { recursive: true, force: true });
const modules = {};
for (const name of (await readdir(join(source, "tenant-ui-source"))).sort()) {
    if (!/^[a-z0-9-]+\.mjs$/.test(name)) continue;
    const bytes = await readFile(join(source, "tenant-ui-source", name));
    const version = hash(bytes);
    await mkdir(join(output, "tenant-ui", version), { recursive: true });
    await writeFile(join(output, "tenant-ui", version, name), bytes);
    modules[name.slice(0, -4)] = `/tenant-ui/${version}/${name}`;
}

const shell = await files(output);
const fingerprints = await Promise.all(shell.map(async asset => [asset, hash(await readFile(join(output, asset)))]));
const template = await readFile(new URL("service-worker.js", import.meta.url), "utf8");
const release = hash(JSON.stringify({ modules, fingerprints, worker: hash(template) }));
for (const asset of generated) {
    await rm(join(output, asset + ".br"), { force: true });
    await rm(join(output, asset + ".gz"), { force: true });
}
await rm(join(output, "tenant-ui-source"), { recursive: true, force: true });
const config = { cachePrefix: `omny-${app}-`, release, shell: shell.map(asset => "/" + asset), modules: Object.values(modules) };
await writeFile(join(output, "service-worker.js"), `const configuration = ${JSON.stringify(config)};\n${template}`);
await writeFile(join(output, "tenant-ui.json"), JSON.stringify({ modules }));
await writeFile(join(output, "pwa-release.json"), JSON.stringify({ release }));
await cp(new URL("_headers", import.meta.url), join(output, "_headers"));
for (const assets of ["assets", "tenant-ui"]) {
    const folder = join(output, assets);
    await mkdir(folder, { recursive: true });
    await writeFile(join(folder, "404.html"), "<!doctype html><title>Asset unavailable</title>");
}

async function files(directory, prefix = "") {
    const result = [];
    for (const entry of await readdir(directory, { withFileTypes: true })) {
        if (!prefix && (generated.has(entry.name) || ["tenant-ui", "tenant-ui-source"].includes(entry.name))) continue;
        if (entry.name === "404.html" || entry.name.endsWith(".br") || entry.name.endsWith(".gz") || entry.name.endsWith(".map")) continue;
        const path = prefix + entry.name;
        if (entry.isDirectory()) result.push(...await files(join(directory, entry.name), path + "/"));
        else if (entry.isFile()) result.push(path);
    }
    return result.sort();
}
