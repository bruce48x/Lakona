import * as THREE from "three";
import { EffectComposer } from "three/addons/postprocessing/EffectComposer.js";
import { RenderPass } from "three/addons/postprocessing/RenderPass.js";
import { UnrealBloomPass } from "three/addons/postprocessing/UnrealBloomPass.js";
import { OutputPass } from "three/addons/postprocessing/OutputPass.js";
import { gsap } from "gsap";
import { ScrollTrigger } from "gsap/ScrollTrigger";
import { createRuntimeWorld, interpolateKeyframes } from "./runtime-geometry.js";

gsap.registerPlugin(ScrollTrigger);

export function createRuntimeScene({ canvas, story, onStageChange, onProgress }) {
  const mobileQuery = window.matchMedia("(max-width: 760px)");
  const scene = new THREE.Scene();
  scene.fog = new THREE.FogExp2(0x0b0b0a, 0.047);

  const camera = new THREE.PerspectiveCamera(35, 1, 0.1, 80);
  camera.position.set(0, 0.5, 9.2);

  const renderer = new THREE.WebGLRenderer({
    canvas,
    alpha: true,
    antialias: true,
    powerPreference: "high-performance",
  });
  renderer.setClearColor(0x0b0b0a, 0);
  renderer.outputColorSpace = THREE.SRGBColorSpace;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 0.9;
  renderer.info.autoReset = false;

  const composer = new EffectComposer(renderer);
  composer.addPass(new RenderPass(scene, camera));
  const bloom = new UnrealBloomPass(new THREE.Vector2(1, 1), 0.45, 0.48, 0.8);
  composer.addPass(bloom);
  composer.addPass(new OutputPass());

  scene.add(new THREE.AmbientLight(0xd8c9a8, 0.38));
  const keyLight = new THREE.PointLight(0xffd78c, 14, 24, 1.8);
  keyLight.position.set(4, 5, 6);
  scene.add(keyLight);
  const rimLight = new THREE.PointLight(0x7cc9d8, 12, 22, 1.8);
  rimLight.position.set(-5, 1, -2);
  scene.add(rimLight);
  const topLight = new THREE.DirectionalLight(0xfff1d2, 0.9);
  topLight.position.set(0, 6, 2);
  scene.add(topLight);

  const world = createRuntimeWorld(scene);
  const clock = new THREE.Clock();
  const scrollState = { stage: 0 };
  const reloadState = { amount: 0 };
  const pointer = new THREE.Vector2();
  const pointerTarget = new THREE.Vector2();
  const sections = [...story.querySelectorAll("[data-runtime-stage]")];
  let currentLabel = "";
  let mobile = mobileQuery.matches;
  let running = true;
  let inView = true;
  let destroyed = false;
  let reloadTimeline;
  let frameCount = 0;
  let metricStartedAt = performance.now();

  const timeline = gsap.timeline({
    scrollTrigger: {
      trigger: story,
      start: "top top",
      end: "bottom bottom",
      scrub: 0.65,
      invalidateOnRefresh: true,
      onUpdate: (self) => {
        onProgress?.(self.progress);
      },
    },
  });

  for (let index = 1; index < sections.length; index += 1) {
    timeline.to(scrollState, { stage: index, duration: 1, ease: "none" });
  }

  const onPointerMove = (event) => {
    pointerTarget.set(
      (event.clientX / window.innerWidth) * 2 - 1,
      -((event.clientY / window.innerHeight) * 2 - 1),
    );
  };

  const onPointerLeave = () => pointerTarget.set(0, 0);

  const resize = () => {
    const width = canvas.clientWidth || window.innerWidth;
    const height = canvas.clientHeight || window.innerHeight;
    mobile = mobileQuery.matches;
    const pixelRatioCap = mobile ? 1.25 : 1.65;
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, pixelRatioCap));
    renderer.setSize(width, height, false);
    composer.setPixelRatio(Math.min(window.devicePixelRatio || 1, pixelRatioCap));
    composer.setSize(width, height);
    camera.aspect = width / Math.max(height, 1);
    camera.updateProjectionMatrix();
    bloom.strength = mobile ? 0.28 : 0.45;
  };

  const animate = () => {
    if (destroyed) return;
    const delta = Math.min(clock.getDelta(), 0.05);
    const time = clock.elapsedTime;
    const frame = interpolateKeyframes(scrollState.stage);
    pointer.lerp(pointerTarget, 0.055);

    const stageIndex = Math.round(scrollState.stage);
    const section = sections[stageIndex];
    const label = section?.dataset.sceneName ?? "";
    if (label !== currentLabel) {
      currentLabel = label;
      onStageChange?.(label);
    }
    canvas.dataset.stage = String(stageIndex);
    canvas.dataset.stageValue = scrollState.stage.toFixed(2);

    camera.position.x = pointer.x * (mobile ? 0.08 : 0.22);
    camera.position.y = frame.cameraY + pointer.y * (mobile ? 0.05 : 0.14);
    camera.position.z = frame.cameraZ;
    camera.lookAt(0, mobile ? 0.8 : 0, 0);

    world.update(time, delta, frame, pointer, reloadState.amount, mobile);
    renderer.info.reset();
    if (mobile) {
      renderer.render(scene, camera);
    } else {
      composer.render();
    }

    frameCount += 1;
    const now = performance.now();
    if (now - metricStartedAt >= 1200) {
      canvas.dataset.fps = String(Math.round((frameCount * 1000) / (now - metricStartedAt)));
      canvas.dataset.drawCalls = String(renderer.info.render.calls);
      frameCount = 0;
      metricStartedAt = now;
    }
  };

  const syncAnimation = () => {
    if (destroyed) return;
    const shouldRun = running && inView && !document.hidden;
    renderer.setAnimationLoop(shouldRun ? animate : null);
    if (shouldRun) clock.getDelta();
  };

  const onVisibilityChange = () => syncAnimation();
  const onContextLost = (event) => {
    event.preventDefault();
    running = false;
    syncAnimation();
    canvas.dispatchEvent(new CustomEvent("runtime-context-lost"));
  };

  const intersectionObserver = new IntersectionObserver(
    ([entry]) => {
      inView = entry.isIntersecting;
      syncAnimation();
    },
    { threshold: 0 },
  );
  intersectionObserver.observe(story);

  window.addEventListener("pointermove", onPointerMove, { passive: true });
  document.documentElement.addEventListener("pointerleave", onPointerLeave);
  window.addEventListener("resize", resize, { passive: true });
  document.addEventListener("visibilitychange", onVisibilityChange);
  canvas.addEventListener("webglcontextlost", onContextLost);

  resize();
  animate();
  syncAnimation();
  document.fonts?.ready.then(() => ScrollTrigger.refresh());

  return {
    reload() {
      if (destroyed) return Promise.resolve(false);
      reloadTimeline?.kill();
      return new Promise((resolve) => {
        const finish = (completed) => {
          reloadState.amount = 0;
          resolve(completed);
        };
        reloadTimeline = gsap.timeline({
          onComplete: () => finish(true),
          onInterrupt: () => finish(false),
        });
        reloadTimeline
          .to(reloadState, { amount: 1, duration: 0.55, ease: "power2.inOut" })
          .to(reloadState, { amount: 0, duration: 0.8, ease: "power3.out" }, "+=0.08");
      });
    },
    destroy() {
      if (destroyed) return;
      destroyed = true;
      reloadTimeline?.kill();
      renderer.setAnimationLoop(null);
      timeline.scrollTrigger?.kill();
      timeline.kill();
      intersectionObserver.disconnect();
      window.removeEventListener("pointermove", onPointerMove);
      document.documentElement.removeEventListener("pointerleave", onPointerLeave);
      window.removeEventListener("resize", resize);
      document.removeEventListener("visibilitychange", onVisibilityChange);
      canvas.removeEventListener("webglcontextlost", onContextLost);
      world.dispose();
      composer.dispose();
      renderer.dispose();
    },
  };
}
