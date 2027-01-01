document.documentElement.classList.add("js");

const header = document.getElementById("site-header");
const updateHeader = () => {
  header?.classList.toggle("scrolled", window.scrollY > 20);
};

window.addEventListener("scroll", updateHeader, { passive: true });
updateHeader();

const observer = new IntersectionObserver(
  (entries) => {
    for (const entry of entries) {
      if (entry.isIntersecting) entry.target.classList.add("visible");
    }
  },
  { threshold: 0.15 },
);

for (const element of document.querySelectorAll(
  ".feature-card, .guide-card, .code-window",
)) {
  observer.observe(element);
}

async function copyText(text) {
  if (navigator.clipboard && window.isSecureContext) {
    await navigator.clipboard.writeText(text);
    return;
  }

  const textarea = document.createElement("textarea");
  textarea.value = text;
  textarea.setAttribute("readonly", "");
  textarea.style.position = "fixed";
  textarea.style.left = "-9999px";
  document.body.appendChild(textarea);
  try {
    textarea.select();
    if (!document.execCommand("copy")) throw new Error("The browser declined to copy the command.");
  } finally {
    document.body.removeChild(textarea);
  }
}

for (const code of document.querySelectorAll(
  ".command-card pre code, .engine-card pre code",
)) {
  const block = code.closest(".command-card, .engine-card");
  if (!block || block.querySelector(".copy-button")) continue;

  const button = document.createElement("button");
  button.type = "button";
  button.className = "copy-button";
  const label = "Copy";
  button.textContent = label;
  button.setAttribute("aria-label", "Copy command");
  let attempt = 0;
  let restore;

  button.addEventListener("click", async () => {
    const current = ++attempt;
    window.clearTimeout(restore);
    button.textContent = label;
    let message;
    try {
      await copyText(code.textContent.trim());
      message = "Copied";
    } catch {
      message = "Failed";
    }
    if (current !== attempt) return;
    button.textContent = message;
    restore = window.setTimeout(() => {
      if (current === attempt) button.textContent = label;
    }, 1400);
  });

  block.appendChild(button);
}

const experience = document.querySelector("[data-runtime-experience]");

if (experience) {
  const canvas = experience.querySelector("[data-runtime-canvas]");
  const story = experience.querySelector("[data-runtime-story]");
  const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
  const reloadButtons = experience.querySelectorAll("[data-reload-demo]");
  const reloadStatuses = experience.querySelectorAll("[data-reload-status]");
  const reloadLive = experience.querySelector("[data-reload-live]");
  const stageLabel = experience.querySelector("[data-scene-current]");
  const progressBar = experience.querySelector("[data-runtime-progress]");
  let controller;
  let loading = false;
  let failed = false;
  let reloading = false;

  const setReloadStatus = (message) => {
    for (const status of reloadStatuses) status.textContent = message;
    if (reloadLive) reloadLive.textContent = message;
  };

  const runReload = async () => {
    if (reloading) return;
    reloading = true;
    for (const button of reloadButtons) button.disabled = true;
    experience.classList.add("is-reloading");
    setReloadStatus("Replacing behavior · state remains online");

    const scene = controller;
    try {
      let completed = true;
      if (scene) {
        completed = await scene.reload();
      } else {
        await new Promise((resolve) =>
          window.setTimeout(resolve, reducedMotion.matches ? 180 : 1100),
        );
      }
      setReloadStatus(completed ? "Behavior online · state preserved" : "Demo interrupted · try again");
    } catch {
      setReloadStatus("Demo unavailable · try again");
      if (scene && scene === controller) {
        failed = true;
        showFallback();
      }
    } finally {
      experience.classList.remove("is-reloading");
      for (const button of reloadButtons) button.disabled = false;
      reloading = false;
    }
  };

  for (const button of reloadButtons) {
    button.addEventListener("click", runReload);
  }

  const showFallback = () => {
    const scene = controller;
    controller = undefined;
    delete experience.dataset.sceneReady;
    experience.classList.remove("is-webgl-ready", "is-scene-loading");
    experience.classList.add("is-static-scene");
    scene?.destroy();
  };

  const loadScene = async () => {
    if (loading || controller || failed || reducedMotion.matches || !canvas || !story) return;
    loading = true;
    experience.classList.add("is-scene-loading");

    try {
      const { createRuntimeScene } = await import("./home-scene.js");
      if (failed || reducedMotion.matches || !canvas.isConnected || !story.isConnected) return;
      controller = createRuntimeScene({
        canvas,
        story,
        onStageChange: (label) => {
          if (stageLabel) stageLabel.textContent = label;
        },
        onProgress: (progress) => {
          if (progressBar) {
            progressBar.style.transform = `scaleX(${progress})`;
          }
        },
      });
      experience.classList.add("is-webgl-ready");
      experience.classList.remove("is-static-scene");
      experience.dataset.sceneReady = "true";
    } catch (error) {
      failed = true;
      console.warn("Lakona 3D scene unavailable; using the static composition.", error);
      showFallback();
    } finally {
      experience.classList.remove("is-scene-loading");
      loading = false;
    }
  };

  if (reducedMotion.matches) {
    showFallback();
  } else if ("requestIdleCallback" in window) {
    window.requestIdleCallback(loadScene, { timeout: 900 });
  } else {
    window.setTimeout(loadScene, 120);
  }

  reducedMotion.addEventListener("change", (event) => {
    if (event.matches) {
      showFallback();
    } else if (!failed) {
      loadScene();
    }
  });

  canvas?.addEventListener("runtime-context-lost", () => {
    failed = true;
    showFallback();
  });
}

const guideStates = {
  assembly: [
    { status: "Three parts · one shared C# contract", action: "Assemble project" },
    { status: "Workspace connected · ready to run", action: "Replay assembly" },
  ],
  agar: [
    { status: "Single node · the fastest first run", action: "Split into three roles" },
    { status: "Three nodes · gateway, data and battle", action: "Create nine-node cluster" },
    { status: "Nine nodes · full development environment", action: "Return to single node" },
  ],
  observability: [
    { status: "Metrics → Prometheus", action: "Highlight traces" },
    { status: "Traces → Tempo", action: "Highlight logs" },
    { status: "Logs → Loki", action: "Highlight metrics" },
  ],
};

const guidePending = {
  assembly: { status: "Connecting client, contracts and server…", action: "Assembling…" },
  agar: { status: "Reconfiguring the topology…", action: "Switching…" },
  observability: { status: "Routing the selected signal…", action: "Routing…" },
};

for (const guide of document.querySelectorAll("[data-guide-experience]")) {
  const type = guide.dataset.guideExperience;
  const states = guideStates[type] ?? guideStates.assembly;
  const pending = guidePending[type] ?? guidePending.assembly;
  const canvas = guide.querySelector("[data-guide-canvas]");
  const button = guide.querySelector("[data-guide-action]");
  const status = guide.querySelector("[data-guide-status]");
  const reducedMotion = window.matchMedia("(prefers-reduced-motion: reduce)");
  let controller;
  let observer;
  let loading = false;
  let failed = false;
  let busy = false;
  let stage = 0;

  const updateStage = (nextStage) => {
    stage = nextStage;
    guide.dataset.stage = String(stage);
    if (status) status.textContent = states[stage].status;
    if (button) button.textContent = states[stage].action;
  };

  const showFallback = () => {
    guide.classList.remove("is-webgl-ready", "is-scene-loading");
    guide.classList.add("is-static-scene");
    guide.dataset.loadState = "fallback";
    delete guide.dataset.sceneReady;
  };

  const loadScene = async () => {
    if (loading || controller || failed || reducedMotion.matches || !canvas) return;
    loading = true;
    guide.classList.add("is-scene-loading");
    guide.dataset.loadState = "loading";
    try {
      const { createGuideScene } = await import("./guide-scene.js");
      if (failed || reducedMotion.matches || !canvas.isConnected) return;
      controller = createGuideScene({ canvas, type, initialStage: stage });
      guide.classList.add("is-webgl-ready");
      guide.classList.remove("is-static-scene");
      guide.dataset.sceneReady = "true";
      guide.dataset.loadState = "ready";
      observer?.disconnect();
    } catch (error) {
      failed = true;
      console.warn("Lakona guide diagram unavailable; using the static composition.", error);
      showFallback();
    } finally {
      guide.classList.remove("is-scene-loading");
      loading = false;
    }
  };

  const observeScene = () => {
    if (controller || failed || reducedMotion.matches) return;
    if (!("IntersectionObserver" in window)) {
      loadScene();
      return;
    }
    if (!observer) {
      observer = new IntersectionObserver(
        (entries) => {
          if (!entries.some((entry) => entry.isIntersecting)) return;
          observer.disconnect();
          loadScene();
        },
        { rootMargin: "320px 0px", threshold: 0.01 },
      );
    }
    guide.dataset.loadState = "waiting";
    observer.observe(guide);
  };

  button?.addEventListener("click", async () => {
    if (busy) return;
    busy = true;
    button.disabled = true;
    guide.setAttribute("aria-busy", "true");
    status.textContent = pending.status;
    button.textContent = pending.action;
    // A scene that arrives during the static transition must start at the
    // same target as the text, even before the button is enabled again.
    stage = type === "assembly" ? 1 : (stage + 1) % states.length;
    const scene = controller;

    try {
      if (scene) {
        await scene.activate(stage);
      } else {
        await new Promise((resolve) => window.setTimeout(resolve, reducedMotion.matches ? 120 : 420));
      }
    } catch {
      if (scene && scene === controller) {
        controller = undefined;
        failed = true;
        showFallback();
        scene.destroy();
      }
    } finally {
      updateStage(stage);
      guide.removeAttribute("aria-busy");
      button.disabled = false;
      busy = false;
    }
  });

  if (reducedMotion.matches) showFallback();
  else observeScene();

  reducedMotion.addEventListener("change", (event) => {
    if (event.matches) {
      observer?.disconnect();
      controller?.destroy();
      controller = undefined;
      showFallback();
    } else if (!failed) {
      observeScene();
    }
  });

  canvas?.addEventListener("guide-context-lost", () => {
    controller?.destroy();
    controller = undefined;
    failed = true;
    showFallback();
  });
}
