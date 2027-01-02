import { existsSync, readFileSync, statSync } from "node:fs";
import { expect, test, type Page } from "@playwright/test";
import { annotationsEnabled, plain, pointerPath, record, toWebVtt, type Presenter } from "../demo.ts";

const form = `<!doctype html><title>Sample</title><body style="font-family:sans-serif;height:1600px">
<h1>Sample form</h1>
<label>Name <input id="name"></label>
<label>Size <select id="size"><option value="">Choose</option><option value="s">Small</option><option value="l">Large</option></select></label>
<label>Day <input id="day" type="date"></label>
<div style="margin-top:900px"><button onclick="this.textContent = 'Saved'">Save</button></div>`;

/** One flow, as a consumer would share it between a test and a demo. */
async function fillForm(actor: Presenter) {
  const { page } = actor;
  await actor.chapter("Sample", "Filling a form");
  await actor.say("Enter a name & choose a <size>.");
  await actor.type(page.locator("#name"), "Sam Rivers");
  await actor.select(page.locator("#size"), { label: "Large" });
  await actor.fill(page.locator("#day"), "2030-04-05");
  await actor.note(page.locator("#day"), "Any day works");
  await actor.click(page.getByRole("button", { name: "Save" }));
}

async function expectFilled(page: Page) {
  await expect(page.locator("#name")).toHaveValue("Sam Rivers");
  await expect(page.locator("#size")).toHaveValue("l");
  await expect(page.locator("#day")).toHaveValue("2030-04-05");
  await expect(page.getByRole("button", { name: "Saved" })).toBeVisible();
  await expect(page.locator("#omny-demo-choices")).toHaveCount(0);
}

test("a plain presenter runs a flow without drawing anything", async ({ page }) => {
  await page.setContent(form);
  await fillForm(plain(page));
  await expectFilled(page);
  await expect(page.locator("#omny-demo-pointer")).toHaveCount(0);
});

test("a recording shows the pointer and writes a video with a separate caption file", async ({ page }, testInfo) => {
  await page.setContent(form);
  const recording = await record(page, { video: testInfo.outputPath("demo.webm"), annotations: true, pace: 0.3 });
  await fillForm(recording);
  await expectFilled(page);

  const pointer = await page.locator("#omny-demo-pointer").boundingBox();
  const button = await page.getByRole("button", { name: "Saved" }).boundingBox();
  // The pointer is still over what it clicked.
  expect(pointer!.x).toBeGreaterThan(button!.x - 30);
  expect(pointer!.y).toBeLessThan(button!.y + button!.height);

  const saved = await recording.stop();
  expect(statSync(saved.video).size).toBeGreaterThan(10_000);
  const subtitles = readFileSync(saved.subtitles!, "utf8");
  expect(subtitles).toContain("WEBVTT");
  // A title card is already words on screen, so it is not a caption as well.
  expect(subtitles).not.toContain("Filling a form");
  expect(subtitles).toContain("choose a &lt;size&gt;.");
  expect(recording.cues.every(cue => cue.end > cue.start)).toBeTruthy();
});

test("a recording without annotations keeps the pointer and writes no subtitles", async ({ page }, testInfo) => {
  await page.setContent(form);
  const recording = await record(page, { video: testInfo.outputPath("quiet.webm"), annotations: false, pace: 0.2 });
  await fillForm(recording);
  await expectFilled(page);
  await expect(page.locator("#omny-demo-pointer")).toHaveCount(1);
  const saved = await recording.stop();
  expect(saved.subtitles).toBeNull();
  expect(existsSync(testInfo.outputPath("quiet.vtt"))).toBeFalsy();
  expect(recording.cues).toHaveLength(0);
});

test("a click lands on a button that is still moving when it is reached for", async ({ page }, testInfo) => {
  await page.setContent(`<body style="height:2000px;margin:0">
<button style="position:absolute;top:900px;left:200px;width:120px;height:30px" onclick="this.textContent = 'Hit'">Go</button>
<script>
  // Content above arrives late and pushes the button, in steps.
  for (const at of [500, 700, 900]) setTimeout(() => {
    const button = document.querySelector("button");
    button.style.top = (parseFloat(button.style.top) - 40) + "px";
  }, at);
</script>`);
  const recording = await record(page, { video: testInfo.outputPath("moving.webm"), annotations: false, pace: 0.5 });
  await recording.click(page.getByRole("button"));
  await expect(page.getByRole("button", { name: "Hit" })).toBeVisible();
  await recording.stop();
});

test("work behind a title card runs with or without anything drawn", async ({ page }, testInfo) => {
  await page.setContent("<h1>First</h1>");
  const next = () => page.setContent("<h1>Next</h1>");
  await plain(page).chapter("Title", undefined, next);
  await expect(page.getByRole("heading")).toHaveText("Next");
  for (const annotations of [true, false]) {
    await page.setContent("<h1>First</h1>");
    const recording = await record(page, { video: testInfo.outputPath(`${annotations}.webm`), annotations, pace: 0.2 });
    await recording.chapter("Title", "Details", next);
    await expect(page.getByRole("heading")).toHaveText("Next");
    await recording.stop();
  }
});

test("an opening card covers the page from the start and is not repeated as a caption", async ({ page }, testInfo) => {
  await page.setContent("<h1>Behind</h1>");
  const opening = { title: "Opening", description: "Before anything else", eyebrow: "Sample" };
  const recording = await record(page, { video: testInfo.outputPath("open.webm"), annotations: true, pace: 0.2, opening,
    theme: { background: "#123456" } });
  await recording.chapter("Next");
  await recording.say("Back to the page");
  await recording.stop();
  expect(recording.cues.map(cue => cue.text)).toEqual(["Back to the page"]);
});

test("a caption is never drawn into the page", async ({ page }, testInfo) => {
  await page.setContent("<h1>Only this</h1>");
  const recording = await record(page, { video: testInfo.outputPath("caption.webm"), pace: 0.1 });
  let overlays = 0;
  const show = page.screencast.showOverlay.bind(page.screencast);
  page.screencast.showOverlay = (...input) => { overlays++; return show(...input); };
  await recording.say("Read in the player");
  await recording.stop();
  expect(overlays).toBe(0);
  expect(recording.cues.map(cue => cue.text)).toEqual(["Read in the player"]);
});

test("an environment variable turns annotations off", () => {
  expect(annotationsEnabled({})).toBeTruthy();
  expect(annotationsEnabled({ OMNY_DEMO_ANNOTATIONS: "1" })).toBeTruthy();
  for (const value of ["0", "false", "OFF", " no "]) expect(annotationsEnabled({ OMNY_DEMO_ANNOTATIONS: value })).toBeFalsy();
});

test("subtitle times and pointer paths", () => {
  expect(toWebVtt([{ start: 61_005, end: 3_600_000, text: "Hi" }])).toBe("WEBVTT\n\n1\n00:01:01.005 --> 01:00:00.000\nHi\n");
  const path = pointerPath({ x: 0, y: 0 }, { x: 300, y: 100 }, () => 0.9);
  expect(path(0)).toEqual({ x: 0, y: 0 });
  expect(path(1)).toEqual({ x: 300, y: 100 });
  // The path curves away from the straight line.
  expect(Math.abs(path(0.5).y - 50)).toBeGreaterThan(5);
});

test("a page loaded behind a title card draws the card before its own content", async ({ page }, testInfo) => {
  await page.setContent("<p>First</p>");
  const recording = await record(page, { video: testInfo.outputPath("behind.webm"), pace: 0.05 });
  const next = "data:text/html,<script>window.covered = !!document.querySelector('[id^=omny-demo-card]')</script><p>Next</p>";
  await recording.chapter("Meanwhile", undefined, async () => {
    await page.goto(next);
    expect(await page.evaluate(() => (window as unknown as { covered: boolean }).covered)).toBe(true);
  });
  // Nothing is left behind once the page is shown, on this page or the next one.
  await recording.say("There it is");
  await expect(page.locator("[id^=omny-demo-card]")).toHaveCount(0);
  await page.goto(next);
  expect(await page.evaluate(() => (window as unknown as { covered: boolean }).covered)).toBe(false);
  await recording.stop();
});
