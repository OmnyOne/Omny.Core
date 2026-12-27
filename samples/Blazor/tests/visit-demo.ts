import type { Page } from "../../../tests/e2e/fixtures.ts";
import { openVisitBook, signVisitBook } from "./visit-scenario.ts";

export async function captureVisitDemo(page: Page, files: { screenshot: string; video: string }, name: string) {
    await openVisitBook(page);
    await page.screencast.start({ path: files.video, size: { width: 1280, height: 720 } });
    const annotations = await page.screencast.showActions({ position: "top-right" });
    try {
        await page.screencast.showChapter("Visit book", {
            description: "Sign the book and see the saved entry.", duration: 1_300
        });
        await signVisitBook(page, name);
        const caption = await page.screencast.showOverlay(
            '<p style="position:absolute;bottom:24px;left:24px;margin:0;background:#202f44;color:white;padding:12px;font:16px system-ui">This visit has been saved.</p>'
        );
        try {
            await page.screenshot({ path: files.screenshot });
            await new Promise(resolve => setTimeout(resolve, 800));
        } finally {
            await caption.dispose();
        }
    } finally {
        await annotations.dispose();
        await page.screencast.stop();
    }
}
