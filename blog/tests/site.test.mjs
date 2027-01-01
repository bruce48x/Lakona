import assert from "node:assert/strict";
import { copyFile, mkdtemp, rm, writeFile } from "node:fs/promises";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { pathToFileURL } from "node:url";
import test from "node:test";

function element() {
  const listeners = new Map();
  const classes = new Set();
  return {
    dataset: {}, style: {}, isConnected: true, children: [],
    classList: {
      add: (...names) => names.forEach((name) => classes.add(name)),
      remove: (...names) => names.forEach((name) => classes.delete(name)),
      contains: (name) => classes.has(name),
    },
    addEventListener(name, callback) {
      if (!listeners.has(name)) listeners.set(name, []);
      listeners.get(name).push(callback);
    },
    async fire(name, event = {}) {
      await Promise.all((listeners.get(name) ?? []).map((handler) => handler(event)));
    },
    setAttribute() {}, removeAttribute() {},
    querySelector(key) { return this[key]; },
    querySelectorAll(key) { return this[key] ?? []; },
    appendChild(child) { this.children.push(child); },
    removeChild(child) { this.children.splice(this.children.indexOf(child), 1); },
  };
}

// Import the actual entry point. Hold the two lazy modules at their import
// boundary so completion order is independent of machine or network speed.
async function mount(t) {
  const root = await mkdtemp(join(tmpdir(), "lakona-site-"));
  const page = join(root, "site.mjs");
  await copyFile(new URL("../assets/js/site.js", import.meta.url), page);
  const motion = element();
  const timers = new Map();
  const guide = element(), home = element(), block = element();
  const canvas = guide["[data-guide-canvas]"] = element();
  const advance = guide["[data-guide-action]"] = element();
  guide["[data-guide-status]"] = element();
  guide.dataset.guideExperience = "agar";
  home["[data-runtime-canvas]"] = element();
  home["[data-runtime-story]"] = element();
  const buttons = home["[data-reload-demo]"] = [element(), element()];
  const body = element(), code = { textContent: " command ", closest: () => block };
  const document = Object.assign(element(), {
    documentElement: element(), getElementById: () => null, body,
    createElement: () => Object.assign(element(), { select() {} }),
    "[data-runtime-experience]": home,
    "[data-guide-experience]": [guide],
    ".command-card pre code, .engine-card pre code": [code],
  });
  const imports = {};
  for (const [name, factory] of [["home", "createRuntimeScene"], ["guide", "createGuideScene"]]) {
    imports[name] = Promise.withResolvers();
    await writeFile(join(root, name + "-scene.js"),
      `export const ${factory} = await window.modules.${name}.promise`);
  }
  class Observer {
    constructor(callback) { this.callback = callback; }
    disconnect() {}
    observe(target) { this.callback([{ target, isIntersecting: true }]); }
  }
  globalThis.document = document;
  globalThis.IntersectionObserver = Observer;
  globalThis.window = Object.assign(element(), {
    modules: imports, matchMedia: () => motion, IntersectionObserver: Observer,
    requestIdleCallback(callback) { callback(); },
    setTimeout(fn) { timers.set(fn, fn); return fn; },
    clearTimeout(fn) { timers.delete(fn); },
  });
  t.after(async () => {
    delete globalThis.document;
    delete globalThis.IntersectionObserver;
    delete globalThis.window;
    await rm(root, { force: true, recursive: true });
  });
  await import(pathToFileURL(page));
  async function install(name, factory) {
    imports[name].resolve(factory);
    await import(pathToFileURL(join(root, name + "-scene.js")));
    await new Promise((resolve) => setImmediate(resolve));
  }
  return {
    home, guide, canvas, advance, buttons, block, document, timers, install,
    setReduced(matches) { motion.matches = matches; return motion.fire("change", { matches }); },
    finish() { for (const fn of timers.values()) fn(); timers.clear(); },
  };
}

test("a failed animation releases both reload buttons", async (t) => {
  const page = await mount(t);
  await page.install("home", () => ({
    reload: async () => { throw Error("interrupted"); }, destroy() {},
  }));
  await page.buttons[0].fire("click");
  assert.ok(page.buttons.every((button) => !button.disabled));
  assert.equal(page.home.classList.contains("is-reloading"), false);
});

test("a late import cannot reactivate either scene after reduced motion", async (t) => {
  const page = await mount(t);
  await page.setReduced(true);
  let created = 0;
  const factory = () => { created++; return { destroy() {} }; };
  await page.install("home", factory);
  await page.install("guide", factory);
  assert.equal(created, 0);
  for (const root of [page.home, page.guide]) {
    assert.equal(root.dataset.sceneReady, undefined);
    assert.ok(root.classList.contains("is-static-scene"));
  }
  await page.setReduced(false);
  await new Promise((resolve) => setImmediate(resolve));
  assert.equal(created, 2);
  await page.setReduced(true);
});

test("context loss while loading keeps controls usable without another WebGL attempt", async (t) => {
  const page = await mount(t);
  await page.home["[data-runtime-canvas]"].fire("runtime-context-lost");
  await page.canvas.fire("guide-context-lost");
  let created = 0;
  const factory = () => { created++; return { destroy() {} }; };
  await page.install("home", factory);
  await page.install("guide", factory);
  await page.setReduced(true);
  await page.setReduced(false);
  assert.equal(created, 0);
  const reload = page.buttons[1].fire("click");
  const step = page.advance.fire("click");
  page.finish();
  await Promise.all([reload, step]);
  assert.equal(page.guide.dataset.stage, "1");
  assert.ok(page.buttons.every((button) => !button.disabled));
});

for (const late of [false, true]) {
  test(`the diagram adopts the requested stage when imported ${late ? "after" : "during"} a click`, async (t) => {
    const page = await mount(t);
    const pending = page.advance.fire("click");
    await page.advance.fire("click");
    if (late) { page.finish(); await pending; }
    await page.install("guide", ({ canvas, initialStage }) => {
      canvas.dataset.stage = String(initialStage);
      return { destroy() {} };
    });
    page.finish();
    await pending;
    assert.equal(page.guide.dataset.stage, "1");
    assert.equal(page.canvas.dataset.stage, "1");
    assert.equal(page.advance.disabled, false);
  });
}

for (const result of [true, false, "throw"]) {
  test(`fallback copy with result ${result} releases the temporary field`, async (t) => {
    const page = await mount(t);
    const [button] = page.block.children;
    page.document.execCommand = () => {
      if (result === "throw") throw Error("denied");
      return result;
    };
    await button.fire("click");
    assert.equal(page.document.body.children.length, 0);
    assert.equal(button.textContent, result === true ? "Copied" : "Failed");
    await button.fire("click");
    page.finish();
    assert.equal(button.textContent, "Copy");
  });
}

test("only the latest clipboard request may set or clear feedback", async (t) => {
  const page = await mount(t);
  const [button] = page.block.children;
  const first = Promise.withResolvers();
  let pending = first.promise;
  page.document.execCommand = assert.fail;
  window.isSecureContext = true;
  Object.defineProperty(navigator, "clipboard", {
    configurable: true,
    value: { writeText: (value) => { assert.equal(value, "command"); return pending; } },
  });
  t.after(() => { delete navigator.clipboard; });
  const old = button.fire("click");
  pending = Promise.reject(Error("denied"));
  await button.fire("click");
  assert.equal(button.textContent, "Failed");
  first.resolve();
  await old;
  assert.equal(button.textContent, "Failed");
  const [staleTimer] = page.timers.values();
  pending = Promise.resolve();
  await button.fire("click");
  staleTimer();
  assert.equal(button.textContent, "Copied");
  page.finish();
  assert.equal(button.textContent, "Copy");
});
