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
  textarea.select();
  document.execCommand("copy");
  document.body.removeChild(textarea);
}

for (const code of document.querySelectorAll(
  ".command-card pre code, .engine-card pre code",
)) {
  const block = code.closest(".command-card, .engine-card");
  if (!block || block.querySelector(".copy-button")) continue;

  const button = document.createElement("button");
  button.type = "button";
  button.className = "copy-button";
  button.textContent = "Copy";
  button.setAttribute("aria-label", "Copy command");

  button.addEventListener("click", async () => {
    const original = button.textContent;
    try {
      await copyText(code.textContent.trim());
      button.textContent = "Copied";
    } catch {
      button.textContent = "Failed";
    }
    window.setTimeout(() => {
      button.textContent = original;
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

    if (controller) {
      await controller.reload();
    } else {
      await new Promise((resolve) =>
        window.setTimeout(resolve, reducedMotion.matches ? 180 : 1100),
      );
    }

    experience.classList.remove("is-reloading");
    setReloadStatus("Behavior online · state preserved");
    for (const button of reloadButtons) button.disabled = false;
    reloading = false;
  };

  for (const button of reloadButtons) {
    button.addEventListener("click", runReload);
  }

  const showFallback = () => {
    experience.classList.remove("is-webgl-ready");
    experience.classList.add("is-static-scene");
  };

  const loadScene = async () => {
    if (loading || controller || reducedMotion.matches || !canvas || !story) return;
    loading = true;
    experience.classList.add("is-scene-loading");

    try {
      const { createRuntimeScene } = await import("./home-scene.js");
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
      controller?.destroy();
      controller = undefined;
      delete experience.dataset.sceneReady;
      showFallback();
    } else {
      experience.classList.remove("is-static-scene");
      loadScene();
    }
  });

  canvas?.addEventListener("runtime-context-lost", () => {
    controller?.destroy();
    controller = undefined;
    delete experience.dataset.sceneReady;
    showFallback();
  });
}
