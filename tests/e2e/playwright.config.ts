import { defineConfig } from "@playwright/test";

export default defineConfig({
    use: { baseURL: process.env.OMNY_BASE_URL ?? "http://localhost:5080" },
    testDir: ".",
    testMatch: "*.spec.ts",
    timeout: 30_000
});
