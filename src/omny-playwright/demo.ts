/**
 * Drives a page the way a person would and records it with Playwright's screencast: a visible pointer that travels to
 * what it clicks, typed text, optional on-screen annotations, and subtitles that are also saved beside the video.
 *
 * Write a page flow once against {@link Presenter}. A test runs it with a plain presenter, which acts at full speed and
 * shows nothing. A demo runs the same flow with a recording one.
 *
 * Only types come from `@playwright/test`, so the consuming project's installed Playwright is the one that runs.
 */
import { mkdirSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";
import type { Locator, Page } from "@playwright/test";

export type Size = { width: number; height: number };
export type Choice = string | { label?: string; value?: string };
export type Cue = { start: number; end: number; text: string };

/** What a title card carries besides its words. */
export type CardLook = {
  /** A short line above the title. */
  eyebrow?: string;
  /** An image above the words, as a URL that needs no request, such as a `data:` URL. */
  image?: string;
};

export type Card = CardLook & { title: string; description?: string };

export type Theme = { background?: string; text?: string; muted?: string; accent?: string };

export interface Presenter {
  readonly page: Page;
  readonly recording: boolean;
  goto(url: string): Promise<void>;
  click(target: Locator): Promise<void>;
  /** Enters text key by key. */
  type(target: Locator, text: string): Promise<void>;
  /** Sets a value that has no believable key sequence, such as a date or time input. */
  fill(target: Locator, value: string): Promise<void>;
  select(target: Locator, choice: Choice): Promise<void>;
  /** Moves the pointer to something and rests there, without acting. */
  point(target: Locator): Promise<void>;
  /** A subtitle. It stays until the next one, or until {@link hush}. */
  say(text: string): Promise<void>;
  hush(): Promise<void>;
  /** A short label beside an element. */
  note(target: Locator, text: string, milliseconds?: number): Promise<void>;
  /**
   * A title card that covers the page until the next action that shows it, or the next card. Work given as `meanwhile`, such as going to the next page and waiting for it,
   * happens behind the card, so a viewer does not watch it load. It runs even when nothing is drawn.
   */
  chapter(title: string, description?: string, meanwhile?: () => Promise<void>, look?: CardLook): Promise<void>;
  /** Waits so a viewer can look. A test does not wait. */
  pause(milliseconds: number): Promise<void>;
}

export type RecordingOptions = {
  /** Where the video goes. Subtitles are written beside it with the `.vtt` extension. */
  video: string;
  /** The video's size. The default is the page's viewport. */
  size?: Size;
  /**
   * On-screen text: title cards, labels and subtitles, and the subtitle file. `false` records only the pages and the
   * pointer. The default comes from {@link annotationsEnabled}.
   */
  annotations?: boolean;
  /** Multiplies every wait and movement. Below 1 is faster. */
  pace?: number;
  /** Makes the pointer's paths and typing rhythm repeatable. */
  seed?: number;
  /**
   * A title card that is already up at the first frame, so the video does not open on whatever the page shows. It stays
   * until the next title card covers it.
   */
  opening?: Card;
  /** The title cards' colors. */
  theme?: Theme;
};

export interface Recording extends Presenter {
  readonly annotations: boolean;
  readonly cues: readonly Cue[];
  stop(): Promise<{ video: string; subtitles: string | null }>;
}

/** Annotations are on unless `OMNY_DEMO_ANNOTATIONS` is `0`, `false`, `off` or `no`. */
export function annotationsEnabled(environment: Record<string, string | undefined> = process.env): boolean {
  return !/^(0|false|off|no)$/i.test(environment.OMNY_DEMO_ANNOTATIONS?.trim() ?? "");
}

/** The same actions with no pointer, waits or text, for tests. */
export function plain(page: Page): Presenter {
  const nothing = async () => {};
  return {
    page,
    recording: false,
    goto: async url => { await page.goto(url); },
    click: target => target.click(),
    type: (target, text) => target.fill(text),
    fill: (target, value) => target.fill(value),
    select: async (target, choice) => { await target.selectOption(choice); },
    point: nothing,
    say: nothing,
    hush: nothing,
    note: nothing,
    chapter: async (_title, _description, meanwhile) => { await meanwhile?.(); },
    pause: nothing
  };
}

export async function record(page: Page, options: RecordingOptions): Promise<Recording> {
  const viewport = page.viewportSize() ?? { width: 1280, height: 720 };
  const size = options.size ?? viewport;
  const annotations = options.annotations ?? annotationsEnabled();
  const pace = options.pace ?? 1;
  const random = generator(options.seed ?? 1);
  const cues: Cue[] = [];
  let pointer = { x: viewport.width * 0.62, y: viewport.height * 0.55 };
  let open: { start: number; text: string; overlay: { dispose(): Promise<void> } } | undefined;

  await page.addInitScript(installPointer);
  await page.evaluate(installPointer);
  mkdirSync(dirname(options.video), { recursive: true });
  const theme = { background: "#10141b", text: "#fff", muted: "#c3cad6", accent: "#ffd54a", ...options.theme };
  /** The title card that is up, if one is. */
  let cover: { start: number; text: string; overlay: { dispose(): Promise<void> } } | undefined;
  let cards = 0;
  /**
   * Puts a card over the page. An overlay is drawn again only after a new document has painted, so each new document
   * also draws the card itself before its first paint. Without that the page shows through for a frame.
   */
  async function coverWith(content: Card) {
    const markup = card(content, theme);
    const id = `omny-demo-card-${++cards}`;
    const underlay = await page.addInitScript(drawUnderCard, { id, markup });
    const overlay = await page.screencast.showOverlay(markup);
    return { async dispose() {
      await underlay.dispose();
      await page.evaluate(id => document.getElementById(id)?.remove(), id);
      await overlay.dispose();
    } };
  }
  if (annotations && options.opening) {
    const { title, description } = options.opening;
    cover = { start: 0, text: cardText(title, description),
      overlay: await coverWith(options.opening) };
    // Drawn before the first frame is taken.
    await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
  }
  await page.screencast.start({ path: options.video, size });
  const started = Date.now();
  await page.mouse.move(pointer.x, pointer.y);

  const wait = (milliseconds: number) => page.waitForTimeout(Math.round(milliseconds * pace));
  /** Long enough to read a title card. */
  const reading = (title: string, description?: string) =>
    Math.max(2200, (title.length + (description?.length ?? 0)) * 40) * pace;

  async function uncover() {
    if (!cover) return;
    const { start, text, overlay } = cover;
    cover = undefined;
    cues.push({ start, end: Date.now() - started, text });
    await overlay.dispose();
  }

  async function glide(to: { x: number; y: number }) {
    const from = pointer;
    const path = pointerPath(from, to, random);
    const distance = Math.hypot(to.x - from.x, to.y - from.y);
    // Fitts's law: longer reaches take longer, but not in proportion.
    const duration = (260 + 170 * Math.log2(1 + distance / 40)) * pace;
    const begun = Date.now();
    for (let progress = 0; progress < 1;) {
      progress = Math.min(1, (Date.now() - begun) / duration);
      const point = path(progress);
      await page.mouse.move(point.x, point.y);
      await page.waitForTimeout(12);
    }
    pointer = to;
  }

  async function reach(target: Locator) {
    await uncover();
    await target.waitFor({ state: "visible" });
    await target.evaluate(element => {
      const box = element.getBoundingClientRect();
      if (box.top < 70 || box.bottom > innerHeight - 110)
        element.scrollIntoView({ behavior: "smooth", block: "center", inline: "nearest" });
    });
    // Aim again if the page moved while the pointer was on its way.
    for (let attempt = 0; ; attempt++) {
      const box = await settled(target);
      // People do not hit the exact center.
      await glide({
        x: box.x + box.width * (0.5 + (random() - 0.5) * 0.3),
        y: box.y + box.height * (0.5 + (random() - 0.5) * 0.3)
      });
      const now = await target.boundingBox();
      if (now && Math.abs(now.x - box.x) < 1 && Math.abs(now.y - box.y) < 1 || attempt === 3) return now ?? box;
    }
  }

  /**
   * The element's box once it holds still. Smooth scrolling and late content take as long as they take, whatever the
   * pace, and a scroll may not have started yet at the first look.
   */
  async function settled(target: Locator) {
    let last = await target.boundingBox();
    let still = 0;
    for (let attempt = 0; attempt < 50 && still < 3; attempt++) {
      await page.waitForTimeout(80);
      const box = await target.boundingBox();
      still = box && last && Math.abs(box.x - last.x) < 0.5 && Math.abs(box.y - last.y) < 0.5 ? still + 1 : 0;
      last = box;
    }
    if (!last) throw new Error("The element to point at has no box on screen.");
    return last;
  }

  async function press(target: Locator) {
    await reach(target);
    await wait(140);
    await target.click({ position: await within(target, pointer) });
  }

  async function endCue() {
    if (!open) return;
    const { start, text, overlay } = open;
    open = undefined;
    cues.push({ start, end: Date.now() - started, text });
    await overlay.dispose();
  }

  if (cover && options.opening) {
    const { title, description } = options.opening;
    await page.waitForTimeout(Math.round(reading(title, description)));
  }

  return {
    page,
    recording: true,
    annotations,
    cues,
    async goto(url) {
      await page.goto(url);
      // A new document has a new pointer element, which appears at the first movement.
      await page.mouse.move(pointer.x + 1, pointer.y);
      await page.mouse.move(pointer.x, pointer.y);
    },
    async click(target) {
      await press(target);
      await wait(380);
    },
    async type(target, text) {
      await press(target);
      await target.fill("");
      for (const key of text) {
        await target.pressSequentially(key);
        await wait(45 + random() * 90 + (key === " " ? 60 : 0));
      }
      await wait(300);
    },
    async fill(target, value) {
      await reach(target);
      await wait(250);
      await target.fill(value);
      await wait(500);
    },
    async select(target, choice) {
      await reach(target);
      await wait(150);
      // A native drop-down is drawn by the operating system, so it is not in the video. Draw one that is.
      const index = await target.evaluate(showChoices, typeof choice === "string" ? { value: choice } : choice);
      if (index >= 0) {
        await wait(350);
        const row = page.locator(`#omny-demo-choices [data-index="${index}"]`);
        await reach(row);
        await wait(200);
      }
      await page.evaluate(() => document.getElementById("omny-demo-choices")?.remove());
      await target.selectOption(choice);
      await wait(450);
    },
    async point(target) {
      await reach(target);
      await wait(500);
    },
    async say(text) {
      if (!annotations) {
        await wait(600);
        return;
      }
      const overlay = await page.screencast.showOverlay(subtitle(text));
      await endCue();
      await uncover();
      open = { start: Date.now() - started, text, overlay };
      await wait(Math.max(1600, text.length * 45));
    },
    hush: endCue,
    async note(target, text, milliseconds = 2200) {
      if (!annotations) return;
      const box = await reach(target);
      const below = box.y < 90;
      const overlay = await page.screencast.showOverlay(label(text, {
        left: Math.max(12, Math.min(box.x, viewport.width - 340)),
        top: below ? box.y + box.height + 10 : box.y - 52
      }));
      await wait(milliseconds);
      await overlay.dispose();
    },
    async chapter(title, description, meanwhile, look) {
      if (!annotations) {
        await endCue();
        await meanwhile?.();
        await wait(500);
        return;
      }
      const start = Date.now() - started;
      await endCue();
      // The new card goes up before the old one comes down.
      const overlay = await coverWith({ ...look, title, description });
      await uncover();
      cover = { start, text: cardText(title, description), overlay };
      await meanwhile?.();
      await page.waitForTimeout(Math.round(Math.max(600 * pace, reading(title, description) - (Date.now() - started - start))));
    },
    async pause(milliseconds) {
      await uncover();
      await wait(milliseconds);
    },
    async stop() {
      await endCue();
      await uncover();
      await page.screencast.stop();
      const subtitles = annotations ? options.video.replace(/\.[^./\\]*$/, "") + ".vtt" : null;
      if (subtitles) writeFileSync(subtitles, toWebVtt(cues), "utf8");
      return { video: options.video, subtitles };
    }
  };
}

export function toWebVtt(cues: readonly Cue[]): string {
  const time = (milliseconds: number) => new Date(Math.max(0, Math.round(milliseconds))).toISOString().slice(11, 23);
  const escape = (text: string) => text.replaceAll("&", "&amp;").replaceAll("<", "&lt;").replaceAll(">", "&gt;");
  return "WEBVTT\n" + cues.map((cue, index) =>
    `\n${index + 1}\n${time(cue.start)} --> ${time(cue.end)}\n${escape(cue.text)}\n`).join("");
}

type Point = { x: number; y: number };

/** A curved reach that starts slowly, is fastest in the middle, and settles on the target. */
export function pointerPath(from: Point, to: Point, random: () => number): (progress: number) => Point {
  const dx = to.x - from.x, dy = to.y - from.y;
  const bow = (random() - 0.5) * 0.35;
  const first = { x: from.x + dx * 0.3 - dy * bow, y: from.y + dy * 0.3 + dx * bow };
  const second = { x: from.x + dx * 0.75 - dy * bow * 0.5, y: from.y + dy * 0.75 + dx * bow * 0.5 };
  return progress => {
    const t = progress < 0.5 ? 4 * progress ** 3 : 1 - (-2 * progress + 2) ** 3 / 2;
    const u = 1 - t;
    return {
      x: u ** 3 * from.x + 3 * u * u * t * first.x + 3 * u * t * t * second.x + t ** 3 * to.x,
      y: u ** 3 * from.y + 3 * u * u * t * first.y + 3 * u * t * t * second.y + t ** 3 * to.y
    };
  };
}

function generator(seed: number): () => number {
  let state = seed >>> 0;
  return () => {
    state = (state + 0x6D2B79F5) >>> 0;
    let value = Math.imul(state ^ (state >>> 15), state | 1);
    value ^= value + Math.imul(value ^ (value >>> 7), value | 61);
    return ((value ^ (value >>> 14)) >>> 0) / 4294967296;
  };
}

/** Where to click inside the element so that the click lands under the drawn pointer. */
async function within(target: Locator, pointer: Point) {
  const box = await target.boundingBox();
  if (!box) return undefined;
  const inside = (value: number, size: number) => Math.max(1, Math.min(size - 1, value));
  return { x: inside(pointer.x - box.x, box.width), y: inside(pointer.y - box.y, box.height) };
}

/** Runs in the page. Screencasts do not include the system pointer, so this draws one that follows the mouse events. */
function installPointer() {
  const state = window as unknown as { omnyDemoPointer?: boolean };
  if (state.omnyDemoPointer) return;
  state.omnyDemoPointer = true;
  let pointer: HTMLElement | undefined;
  const place = (event: MouseEvent) => {
    if (!pointer || !pointer.isConnected) {
      pointer = document.createElement("div");
      pointer.id = "omny-demo-pointer";
      pointer.setAttribute("aria-hidden", "true");
      pointer.style.cssText = "position:fixed;left:0;top:0;z-index:2147483647;pointer-events:none;width:24px;height:30px";
      pointer.innerHTML = '<svg width="24" height="30" viewBox="0 0 24 30" style="display:block;filter:drop-shadow(0 2px 2px rgba(0,0,0,.35))">'
        + '<path d="M2 1.5v22.3l5.6-5.2 3.6 8.6 4-1.7-3.6-8.4h7.8z" fill="#111" stroke="#fff" stroke-width="1.8" stroke-linejoin="round"/></svg>';
      document.documentElement.appendChild(pointer);
    }
    pointer.style.transform = `translate(${event.clientX - 2}px,${event.clientY - 2}px)`;
  };
  addEventListener("mousemove", place, true);
  addEventListener("mousedown", event => {
    place(event);
    const ring = document.createElement("div");
    ring.setAttribute("aria-hidden", "true");
    ring.style.cssText = `position:fixed;left:${event.clientX - 18}px;top:${event.clientY - 18}px;width:36px;height:36px;`
      + "border-radius:50%;border:3px solid #ffb000;z-index:2147483646;pointer-events:none;box-sizing:border-box";
    document.documentElement.appendChild(ring);
    ring.animate([{ transform: "scale(.3)", opacity: 1 }, { transform: "scale(1.25)", opacity: 0 }],
      { duration: 450, easing: "ease-out" }).onfinish = () => ring.remove();
  }, true);
}

/** Runs in the page. Draws the options of a select and returns the index of the one that will be chosen. */
function showChoices(element: Element, choice: { label?: string; value?: string }): number {
  const select = element as HTMLSelectElement;
  const options = [...select.options];
  const index = options.findIndex(option => choice.label !== undefined
    ? option.label.trim() === choice.label
    : option.value === choice.value || option.label.trim() === choice.value);
  if (index < 0) return -1;
  const box = select.getBoundingClientRect();
  const first = Math.max(0, Math.min(index - 3, options.length - 7));
  const shown = options.slice(first, first + 7);
  const list = document.createElement("div");
  list.id = "omny-demo-choices";
  list.setAttribute("aria-hidden", "true");
  const height = shown.length * 34 + 8;
  const top = box.bottom + height > innerHeight ? Math.max(4, box.top - height - 2) : box.bottom + 2;
  list.style.cssText = `position:fixed;left:${box.left}px;top:${top}px;min-width:${box.width}px;z-index:2147483645;`
    + "background:#fff;color:#111;border:1px solid #c9c9c9;border-radius:8px;padding:4px 0;"
    + "box-shadow:0 10px 28px rgba(0,0,0,.18);font:15px/34px system-ui,sans-serif;white-space:nowrap";
  shown.forEach((option, offset) => {
    const row = document.createElement("div");
    row.dataset.index = String(first + offset);
    row.textContent = option.label;
    row.style.cssText = "padding:0 14px" + (first + offset === index ? ";background:#e8eefc" : "");
    list.appendChild(row);
  });
  document.body.appendChild(list);
  return index;
}

const font = "system-ui,-apple-system,'Segoe UI',Roboto,sans-serif";

function html(text: string): string {
  return text.replace(/[&<>"']/g, character => `&#${character.charCodeAt(0)};`);
}

function subtitle(text: string): string {
  return '<div style="position:fixed;left:0;right:0;bottom:28px;display:flex;justify-content:center;pointer-events:none">'
    + `<div style="max-width:78%;background:rgba(12,14,18,.86);color:#fff;border-radius:10px;padding:10px 20px;`
    + `font:500 22px/1.4 ${font};text-align:center">${html(text)}</div></div>`;
}

const cardText = (title: string, description?: string) => description ? `${title}\n${description}` : title;

/** Runs in the page, before it paints. */
function drawUnderCard({ id, markup }: { id: string; markup: string }) {
  if (window !== window.top) return;
  const under = document.createElement("div");
  under.id = id;
  under.setAttribute("aria-hidden", "true");
  under.style.cssText = "position:fixed;inset:0;z-index:2147483646;pointer-events:none";
  under.innerHTML = markup;
  if (document.documentElement) {
    document.documentElement.append(under);
    return;
  }
  // This early a new document can have no root element yet.
  new MutationObserver((_, observer) => {
    if (!document.documentElement) return;
    observer.disconnect();
    document.documentElement.append(under);
  }).observe(document, { childList: true });
}

function card({ title, description, eyebrow, image }: Card, theme: Required<Theme>): string {
  return '<div style="position:fixed;inset:0;display:flex;flex-direction:column;align-items:center;justify-content:center;'
    + `gap:18px;padding:0 8%;background:${html(theme.background)};color:${html(theme.text)};text-align:center;`
    + `font-family:${font};pointer-events:none">`
    + (image ? `<img src="${html(image)}" alt="" style="width:76px;height:76px">` : "")
    + (eyebrow ? `<div style="font-size:16px;font-weight:700;letter-spacing:.16em;text-transform:uppercase;`
      + `color:${html(theme.accent)}">${html(eyebrow)}</div>` : "")
    + `<div style="max-width:1000px;font-size:52px;font-weight:750;line-height:1.12;text-wrap:balance">${html(title)}</div>`
    + (description ? `<div style="max-width:820px;font-size:25px;color:${html(theme.muted)};line-height:1.4;`
      + `text-wrap:balance">${html(description)}</div>` : "")
    + "</div>";
}

function label(text: string, at: { left: number; top: number }): string {
  return `<div style="position:fixed;left:${Math.round(at.left)}px;top:${Math.round(at.top)}px;max-width:320px;`
    + `background:#ffd54a;color:#1b1b1b;border-radius:8px;padding:8px 14px;font:600 16px/1.35 ${font};`
    + `box-shadow:0 6px 18px rgba(0,0,0,.25);pointer-events:none">${html(text)}</div>`;
}
