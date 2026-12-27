import { randomUUID } from "node:crypto";
import { stat } from "node:fs/promises";
import { expect, test } from "../../../tests/e2e/fixtures.ts";
import { captureVisitDemo } from "./visit-demo.ts";

test.use({ video: "off" });

test("capture the annotated visit-book demo", async ({ page }, info) => {
    test.skip(process.env.OMNY_DEMO !== "1", "Set OMNY_DEMO=1 to create demo artifacts.");
    const screenshot = info.outputPath("visit-book.png");
    const video = info.outputPath("visit-book.webm");
    await captureVisitDemo(page, { screenshot, video }, `Demo visitor ${randomUUID().slice(0, 8)}`);
    expect((await stat(screenshot)).size).toBeGreaterThan(0);
    expect((await stat(video)).size).toBeGreaterThan(0);
    await info.attach("Annotated screenshot", { path: screenshot, contentType: "image/png" });
    await info.attach("Annotated screencast", { path: video, contentType: "video/webm" });
});
