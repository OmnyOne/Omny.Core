import { defineConfig } from "@playwright/test";

export default defineConfig({
  testDir: "./tests",
  reporter: "list",
  outputDir: "test-results",
  use: {
    viewport: { width: 900, height: 600 },
    // Hosts with a preinstalled browser can use it instead of downloading Playwright's pinned build.
    launchOptions: process.env.OMNY_CHROMIUM_PATH ? { executablePath: process.env.OMNY_CHROMIUM_PATH } : {}
  }
});
