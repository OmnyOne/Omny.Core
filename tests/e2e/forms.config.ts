import { defineConfig } from "@playwright/test";
import { fileURLToPath } from "node:url";

// Runs samples/Forms with each backend and frontend pair. Build the frontends and the C# host first; see docs/forms.md.
const sample = (path: string) => fileURLToPath(new URL(`../../samples/Forms/${path}`, import.meta.url));
const sites = {
    react: sample("React/dist"),
    blazor: sample("Blazor/bin/Release/net10.0/publish/wwwroot")
};
const backends = {
    typescript: { command: "node server.ts", cwd: sample("TypeScript") },
    csharp: { command: "dotnet run --no-build --configuration Release --no-launch-profile", cwd: sample("CSharp") }
};
const all = Object.keys(backends).flatMap(backend => Object.keys(sites).map(frontend => `${backend}-${frontend}`));
const selected = process.env.OMNY_FORMS_TARGETS?.split(",") ?? all;
const targets = all.map((name, index) => ({ name, port: 5181 + index, url: `http://127.0.0.1:${5181 + index}` }))
    .filter(target => selected.includes(target.name));
if (!targets.length) throw new Error(`OMNY_FORMS_TARGETS must name one or more of ${all.join(", ")}.`);

export default defineConfig({
    testDir: "../../samples/Forms/tests",
    testMatch: "*.e2e.ts",
    outputDir: "./test-results/forms",
    timeout: 60_000,
    metadata: { targets },
    use: { trace: "retain-on-failure" },
    projects: targets.map(({ name, url }) => ({ name, use: { baseURL: url } })),
    webServer: targets.map(({ name, port, url }) => {
        const [backend, frontend] = name.split("-") as [keyof typeof backends, keyof typeof sites];
        return { ...backends[backend], url: `${url}/health`, timeout: 180_000, env: { PORT: String(port), OMNY_SITE: sites[frontend] } };
    })
});
