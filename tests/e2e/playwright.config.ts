import { defineConfig } from "@playwright/test";

const requested = process.env.OMNY_VIDEO ?? "off";
if (!["all", "failure", "off"].includes(requested))
    throw new Error("OMNY_VIDEO must be all, failure, or off.");
const video = requested === "all" ? "on" : requested === "failure" ? "retain-on-failure" : "off";

export default defineConfig({
    use: { baseURL: process.env.OMNY_BASE_URL ?? "http://localhost:5080", video, ignoreHTTPSErrors: true },
    testDir: "../../samples",
    testMatch: "**/tests/*.spec.ts",
    outputDir: "./test-results",
    timeout: 30_000
});
