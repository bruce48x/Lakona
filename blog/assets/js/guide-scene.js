import * as THREE from "three";
import { createGuideWorld, disposeGuideWorld } from "./guide-geometry.js";

const easeInOut = (value) => value * value * (3 - 2 * value);

export function createGuideScene({ canvas, type, initialStage = 0 }) {
  const scene = new THREE.Scene();
  const camera = new THREE.PerspectiveCamera(34, 1, 0.1, 60);
  const renderer = new THREE.WebGLRenderer({
    canvas,
    alpha: true,
    antialias: true,
    powerPreference: "high-performance",
  });
  renderer.setClearColor(0x0b0b0a, 0);
  renderer.outputColorSpace = THREE.SRGBColorSpace;
  renderer.toneMapping = THREE.ACESFilmicToneMapping;
  renderer.toneMappingExposure = 1.02;
  renderer.info.autoReset = false;

  scene.add(new THREE.AmbientLight(0xd8c9a8, 0.75));
  const keyLight = new THREE.DirectionalLight(0xffd78c, 2.4);
  keyLight.position.set(4, 5, 7);
  scene.add(keyLight);
  const rimLight = new THREE.PointLight(0x83c7d4, 18, 24, 1.8);
  rimLight.position.set(-5, 1, 4);
  scene.add(rimLight);
  const fillLight = new THREE.PointLight(0xecd39d, 12, 20, 1.8);
  fillLight.position.set(4, -3, 4);
  scene.add(fillLight);

  const world = createGuideWorld(type, scene);
  const clock = new THREE.Clock();
  const pointer = new THREE.Vector2();
  const pointerTarget = new THREE.Vector2();
  const pointerSurface = canvas.parentElement;
  let stage = initialStage;
  let actionValue = 1;
  let tween;
  let running = true;
  let inView = true;
  let destroyed = false;
  let mobile = false;
  let frameCount = 0;
  let metricStartedAt = performance.now();

  const onPointerMove = (event) => {
    const bounds = pointerSurface.getBoundingClientRect();
    pointerTarget.set(
      ((event.clientX - bounds.left) / Math.max(bounds.width, 1)) * 2 - 1,
      -(((event.clientY - bounds.top) / Math.max(bounds.height, 1)) * 2 - 1),
    );
  };
  const onPointerLeave = () => pointerTarget.set(0, 0);

  const resize = () => {
    const width = canvas.clientWidth || pointerSurface.clientWidth;
    const height = canvas.clientHeight || pointerSurface.clientHeight;
    if (!width || !height) return;
    mobile = width < 520;
    renderer.setPixelRatio(Math.min(window.devicePixelRatio || 1, mobile ? 1.25 : 1.5));
    renderer.setSize(width, height, false);
    camera.aspect = width / height;
    camera.position.set(0, 0.15, type === "assembly" ? 9.3 : 10.8);
    camera.lookAt(0, 0, 0);
    camera.updateProjectionMatrix();
  };

  const updateTween = () => {
    if (!tween) return;
    const progress = Math.min((performance.now() - tween.startedAt) / tween.duration, 1);
    tween.update(easeInOut(progress));
    if (progress < 1) return;
    const resolve = tween.resolve;
    tween = undefined;
    resolve(stage);
  };

  const animate = () => {
    if (destroyed) return;
    const delta = Math.min(clock.getDelta(), 0.05);
    const time = clock.elapsedTime;
    updateTween();
    pointer.lerp(pointerTarget, 0.07);
    world.update({ time, delta, stage, actionValue, pointer, mobile });
    canvas.dataset.stage = String(stage);
    renderer.info.reset();
    renderer.render(scene, camera);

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
    canvas.dispatchEvent(new CustomEvent("guide-context-lost"));
  };
  const intersectionObserver = new IntersectionObserver(
    ([entry]) => {
      inView = entry.isIntersecting;
      syncAnimation();
    },
    { threshold: 0.01 },
  );
  intersectionObserver.observe(canvas);

  const resizeObserver = new ResizeObserver(resize);
  resizeObserver.observe(pointerSurface);
  pointerSurface.addEventListener("pointermove", onPointerMove, { passive: true });
  pointerSurface.addEventListener("pointerleave", onPointerLeave);
  document.addEventListener("visibilitychange", onVisibilityChange);
  canvas.addEventListener("webglcontextlost", onContextLost);

  resize();
  animate();
  syncAnimation();

  return {
    activate(targetStage) {
      if (destroyed) return Promise.resolve(targetStage);
      if (tween) return tween.promise;
      stage = targetStage;
      canvas.dataset.stage = String(stage);
      const duration = type === "assembly" ? 1150 : 420;
      if (type === "assembly") actionValue = 0;
      let resolveTween;
      const promise = new Promise((resolve) => {
        resolveTween = resolve;
      });
      tween = {
        startedAt: performance.now(),
        duration,
        resolve: resolveTween,
        promise,
        update: (amount) => {
          if (type === "assembly") actionValue = amount;
        },
      };
      syncAnimation();
      return promise;
    },
    destroy() {
      if (destroyed) return;
      destroyed = true;
      renderer.setAnimationLoop(null);
      if (tween) {
        tween.resolve(stage);
        tween = undefined;
      }
      intersectionObserver.disconnect();
      resizeObserver.disconnect();
      pointerSurface.removeEventListener("pointermove", onPointerMove);
      pointerSurface.removeEventListener("pointerleave", onPointerLeave);
      document.removeEventListener("visibilitychange", onVisibilityChange);
      canvas.removeEventListener("webglcontextlost", onContextLost);
      disposeGuideWorld(scene, world);
      renderer.dispose();
    },
  };
}
