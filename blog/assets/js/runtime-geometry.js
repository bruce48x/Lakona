import * as THREE from "three";

const GOLD = 0xd6b36a;
const GOLD_LIGHT = 0xecd39d;
const CYAN = 0x83c7d4;
const INK = 0x151510;

export const stageKeyframes = [
  { cameraZ: 9.2, cameraY: 0.5, worldX: 2.55, worldY: 0, scale: 1, actor: 1, workspace: 0, contracts: 0, database: 0, cluster: 0, grid: 0.12 },
  { cameraZ: 11.2, cameraY: 0.9, worldX: 2.35, worldY: 0, scale: 0.95, actor: 0.72, workspace: 1, contracts: 0, database: 0, cluster: 0, grid: 0.16 },
  { cameraZ: 10.6, cameraY: 0.4, worldX: -2.35, worldY: 0, scale: 0.94, actor: 0.4, workspace: 0, contracts: 1, database: 0, cluster: 0, grid: 0.1 },
  { cameraZ: 8.2, cameraY: 0.25, worldX: 2.45, worldY: 0, scale: 1.08, actor: 1, workspace: 0, contracts: 0, database: 0, cluster: 0, grid: 0.14 },
  { cameraZ: 11.4, cameraY: 0.9, worldX: -2.2, worldY: 0, scale: 0.92, actor: 0.65, workspace: 0, contracts: 0, database: 1, cluster: 0, grid: 0.18 },
  { cameraZ: 14.8, cameraY: 1.8, worldX: 1.7, worldY: 0.2, scale: 1, actor: 0.08, workspace: 0, contracts: 0, database: 0, cluster: 1, grid: 0.22 },
];

const smooth = (value) => value * value * (3 - 2 * value);

export function interpolateKeyframes(stage) {
  const bounded = THREE.MathUtils.clamp(stage, 0, stageKeyframes.length - 1);
  const lower = Math.floor(bounded);
  const upper = Math.min(lower + 1, stageKeyframes.length - 1);
  const amount = smooth(bounded - lower);
  const result = {};

  for (const key of Object.keys(stageKeyframes[lower])) {
    result[key] = THREE.MathUtils.lerp(
      stageKeyframes[lower][key],
      stageKeyframes[upper][key],
      amount,
    );
  }

  return result;
}

function seededRandom(seed = 4816) {
  return () => {
    seed |= 0;
    seed = (seed + 0x6d2b79f5) | 0;
    let value = Math.imul(seed ^ (seed >>> 15), 1 | seed);
    value = (value + Math.imul(value ^ (value >>> 7), 61 | value)) ^ value;
    return ((value ^ (value >>> 14)) >>> 0) / 4294967296;
  };
}

function material(materialInstance, opacity = 1) {
  materialInstance.transparent = true;
  materialInstance.opacity = opacity;
  materialInstance.userData.baseOpacity = opacity;
  return materialInstance;
}

function physical(parameters, opacity = 1) {
  return material(new THREE.MeshPhysicalMaterial({
    color: INK,
    metalness: 0.55,
    roughness: 0.24,
    clearcoat: 0.7,
    clearcoatRoughness: 0.22,
    depthWrite: false,
    ...parameters,
  }), opacity);
}

function basic(color, opacity = 1) {
  return material(new THREE.MeshBasicMaterial({ color, depthWrite: false }), opacity);
}

function lineMaterial(color, opacity = 1) {
  return material(new THREE.LineBasicMaterial({ color, depthWrite: false }), opacity);
}

function createLine(points, color = GOLD, opacity = 0.3) {
  const geometry = new THREE.BufferGeometry().setFromPoints(points);
  return new THREE.Line(geometry, lineMaterial(color, opacity));
}

function createTextSprite(text, color = "#ecd39d", width = 2.3) {
  const canvas = document.createElement("canvas");
  canvas.width = 512;
  canvas.height = 128;
  const context = canvas.getContext("2d");
  context.clearRect(0, 0, canvas.width, canvas.height);
  context.font = "600 38px Manrope, sans-serif";
  context.textAlign = "center";
  context.textBaseline = "middle";
  context.fillStyle = color;
  context.fillText(text, canvas.width / 2, canvas.height / 2);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.minFilter = THREE.LinearFilter;
  const spriteMaterial = material(new THREE.SpriteMaterial({
    map: texture,
    depthWrite: false,
    depthTest: false,
  }), 0.9);
  const sprite = new THREE.Sprite(spriteMaterial);
  sprite.scale.set(width, width / 4, 1);
  return sprite;
}

function setGroupOpacity(group, opacity) {
  group.visible = opacity > 0.006;
  group.traverse((child) => {
    if (!child.material) return;
    const materials = Array.isArray(child.material) ? child.material : [child.material];
    for (const item of materials) {
      const baseOpacity = item.userData.baseOpacity ?? 1;
      item.opacity = baseOpacity * opacity;
    }
  });
}

function createActor() {
  const actor = new THREE.Group();
  const coreGroup = new THREE.Group();
  const shellGroup = new THREE.Group();
  const rings = [];
  const packets = [];

  const coreMaterial = physical({
    color: 0x493515,
    emissive: GOLD,
    emissiveIntensity: 0.38,
    metalness: 0.42,
    roughness: 0.28,
    flatShading: true,
  }, 0.96);
  const core = new THREE.Mesh(new THREE.IcosahedronGeometry(1.04, 2), coreMaterial);
  coreGroup.add(core);

  const inner = new THREE.Mesh(
    new THREE.IcosahedronGeometry(0.58, 1),
    basic(GOLD_LIGHT, 0.18),
  );
  inner.material.blending = THREE.AdditiveBlending;
  coreGroup.add(inner);

  const coreWire = new THREE.LineSegments(
    new THREE.EdgesGeometry(new THREE.IcosahedronGeometry(1.24, 1)),
    lineMaterial(GOLD_LIGHT, 0.24),
  );
  coreGroup.add(coreWire);

  const shellSurface = new THREE.Mesh(
    new THREE.IcosahedronGeometry(1.58, 2),
    physical({
      color: 0x7c683e,
      metalness: 0.15,
      roughness: 0.12,
      transmission: 0.45,
      thickness: 0.35,
      side: THREE.DoubleSide,
    }, 0.16),
  );
  shellGroup.add(shellSurface);

  const shellWire = new THREE.LineSegments(
    new THREE.EdgesGeometry(new THREE.IcosahedronGeometry(1.62, 1)),
    lineMaterial(GOLD, 0.32),
  );
  shellGroup.add(shellWire);

  const shards = [];
  const shardGeometry = new THREE.OctahedronGeometry(0.27, 0);
  for (let index = 0; index < 10; index += 1) {
    const y = 1 - (index / 9) * 2;
    const radius = Math.sqrt(Math.max(0, 1 - y * y));
    const theta = index * Math.PI * (3 - Math.sqrt(5));
    const direction = new THREE.Vector3(
      Math.cos(theta) * radius,
      y,
      Math.sin(theta) * radius,
    ).normalize();
    const shard = new THREE.Mesh(
      shardGeometry,
      physical({ color: 0x8a7549, transmission: 0.25, roughness: 0.18 }, 0.55),
    );
    shard.position.copy(direction).multiplyScalar(1.78);
    shard.scale.set(1, 1.65, 0.5);
    shard.lookAt(direction.clone().multiplyScalar(3));
    shard.userData.home = shard.position.clone();
    shard.userData.direction = direction;
    shards.push(shard);
    shellGroup.add(shard);
  }

  for (let index = 0; index < 3; index += 1) {
    const ring = new THREE.Mesh(
      new THREE.TorusGeometry(1.95 + index * 0.17, 0.009, 6, 160),
      basic(index === 1 ? CYAN : GOLD, index === 1 ? 0.2 : 0.25),
    );
    ring.rotation.set(
      Math.PI * (0.18 + index * 0.21),
      Math.PI * (0.1 + index * 0.27),
      Math.PI * index * 0.16,
    );
    rings.push(ring);
    actor.add(ring);
  }

  const packetGeometry = new THREE.SphereGeometry(0.035, 8, 8);
  for (let index = 0; index < 18; index += 1) {
    const packet = new THREE.Mesh(
      packetGeometry,
      basic(index % 4 === 0 ? CYAN : GOLD_LIGHT, 0.95),
    );
    packet.userData.angle = (index / 18) * Math.PI * 2;
    packet.userData.radius = 2.05 + (index % 3) * 0.2;
    packet.userData.speed = 0.16 + (index % 5) * 0.025;
    packet.userData.tilt = (index % 6) * 0.31;
    packets.push(packet);
    actor.add(packet);
  }

  actor.add(coreGroup, shellGroup);
  return { actor, coreGroup, coreMaterial, inner, coreWire, shellGroup, shellSurface, shellWire, shards, rings, packets };
}

function createWorkspace() {
  const group = new THREE.Group();
  const labels = ["CONTRACTS", "SERVER", "HOTFIX", "UNITY", "GODOT", "HUB"];
  const moduleGeometry = new THREE.BoxGeometry(1.05, 0.68, 0.16);

  for (let index = 0; index < labels.length; index += 1) {
    const angle = (index / labels.length) * Math.PI * 2;
    const position = new THREE.Vector3(
      Math.cos(angle) * 3.15,
      Math.sin(angle * 2) * 1.35,
      Math.sin(angle) * 1.45,
    );
    const module = new THREE.Mesh(
      moduleGeometry,
      physical({ color: 0x27241a, transmission: 0.18 }, 0.6),
    );
    module.position.copy(position);
    module.lookAt(0, 0, 0);
    group.add(module);

    const frame = new THREE.LineSegments(
      new THREE.EdgesGeometry(moduleGeometry),
      lineMaterial(index % 2 ? CYAN : GOLD, 0.42),
    );
    frame.position.copy(position);
    frame.quaternion.copy(module.quaternion);
    group.add(frame);

    const label = createTextSprite(labels[index], index % 2 ? "#9ed9e2" : "#ecd39d", 1.45);
    label.position.copy(position).add(new THREE.Vector3(0, 0.68, 0));
    group.add(label);
    group.add(createLine([new THREE.Vector3(), position], index % 2 ? CYAN : GOLD, 0.18));
  }

  return group;
}

function createContracts() {
  const group = new THREE.Group();
  const panelGeometry = new THREE.PlaneGeometry(2.15, 2.75);

  for (let index = 0; index < 2; index += 1) {
    const side = index === 0 ? -1 : 1;
    const panel = new THREE.Mesh(
      panelGeometry,
      physical({ color: index === 0 ? 0x273234 : 0x342b19, transmission: 0.2 }, 0.38),
    );
    panel.position.set(side * 2.45, 0, 0);
    panel.rotation.y = side * -0.28;
    group.add(panel);

    const frame = new THREE.LineSegments(
      new THREE.EdgesGeometry(panelGeometry),
      lineMaterial(index === 0 ? CYAN : GOLD, 0.65),
    );
    frame.position.copy(panel.position);
    frame.rotation.copy(panel.rotation);
    group.add(frame);

    const label = createTextSprite(index === 0 ? "CLIENT" : "SERVER", index === 0 ? "#9ed9e2" : "#ecd39d", 2.1);
    label.position.set(side * 2.45, 1.72, 0.1);
    group.add(label);

    for (let row = 0; row < 5; row += 1) {
      const y = 0.82 - row * 0.38;
      group.add(createLine([
        new THREE.Vector3(side * 2.45 - 0.68, y, 0.04),
        new THREE.Vector3(side * 2.45 + 0.68 - (row % 2) * 0.3, y, 0.04),
      ], index === 0 ? CYAN : GOLD, 0.25));
    }
  }

  const shared = createTextSprite("SHARED C# CONTRACT", "#ecd39d", 3.2);
  shared.position.set(0, 2.45, 0);
  group.add(shared);
  group.add(createLine([new THREE.Vector3(-1.3, 0, 0), new THREE.Vector3(1.3, 0, 0)], GOLD_LIGHT, 0.6));
  return group;
}

function createDatabases() {
  const group = new THREE.Group();
  const labels = ["POSTGRES", "MYSQL", "MONGODB", "YOUR DATA"];
  const cylinderGeometry = new THREE.CylinderGeometry(0.48, 0.48, 1.15, 28, 1, true);

  for (let index = 0; index < labels.length; index += 1) {
    const angle = (index / labels.length) * Math.PI * 2 + Math.PI / 4;
    const position = new THREE.Vector3(Math.cos(angle) * 3.35, -0.35, Math.sin(angle) * 2.1);
    const cylinder = new THREE.Mesh(
      cylinderGeometry,
      physical({ color: index % 2 ? 0x233033 : 0x362c19, transmission: 0.2 }, 0.52),
    );
    cylinder.position.copy(position);
    group.add(cylinder);

    const wire = new THREE.LineSegments(
      new THREE.EdgesGeometry(cylinderGeometry),
      lineMaterial(index % 2 ? CYAN : GOLD, 0.45),
    );
    wire.position.copy(position);
    group.add(wire);

    const label = createTextSprite(labels[index], index % 2 ? "#9ed9e2" : "#ecd39d", 1.8);
    label.position.copy(position).add(new THREE.Vector3(0, 1.05, 0));
    group.add(label);
    group.add(createLine([new THREE.Vector3(), position], index % 2 ? CYAN : GOLD, 0.22));
  }

  return group;
}

function createCluster() {
  const group = new THREE.Group();
  const nodes = [];
  const packets = [];
  const nodeGeometry = new THREE.IcosahedronGeometry(0.36, 2);
  const nodeMaterial = physical({ color: 0x5f441c, emissive: GOLD, emissiveIntensity: 0.45 }, 0.9);

  for (let index = 0; index < 9; index += 1) {
    const column = index % 3;
    const row = Math.floor(index / 3);
    const position = new THREE.Vector3(
      (column - 1) * 2.25,
      (1 - row) * 1.72,
      Math.sin(index * 1.7) * 0.55,
    );
    nodes.push(position);

    const node = new THREE.Mesh(nodeGeometry, nodeMaterial);
    node.position.copy(position);
    group.add(node);

    const shell = new THREE.LineSegments(
      new THREE.EdgesGeometry(new THREE.IcosahedronGeometry(0.56, 1)),
      lineMaterial(index === 4 ? CYAN : GOLD, index === 4 ? 0.8 : 0.45),
    );
    shell.position.copy(position);
    group.add(shell);

    const label = createTextSprite(index === 4 ? "ACTOR" : `NODE ${index + 1}`, index === 4 ? "#9ed9e2" : "#d8c79e", 1.25);
    label.position.copy(position).add(new THREE.Vector3(0, -0.75, 0));
    group.add(label);
  }

  const addConnection = (from, to) => {
    group.add(createLine([nodes[from], nodes[to]], from === 4 || to === 4 ? CYAN : GOLD, from === 4 || to === 4 ? 0.4 : 0.2));
  };

  for (let index = 0; index < 9; index += 1) {
    if (index % 3 < 2) addConnection(index, index + 1);
    if (index < 6) addConnection(index, index + 3);
    if (index !== 4) addConnection(4, index);
  }

  const packetGeometry = new THREE.SphereGeometry(0.045, 8, 8);
  for (let index = 0; index < 14; index += 1) {
    const packet = new THREE.Mesh(packetGeometry, basic(index % 3 ? GOLD_LIGHT : CYAN, 1));
    packet.userData.from = index % 9;
    packet.userData.to = (index * 4 + 1) % 9;
    packet.userData.offset = index / 14;
    packet.userData.speed = 0.1 + (index % 4) * 0.025;
    packets.push(packet);
    group.add(packet);
  }

  return { group, packets, nodes };
}

function createParticleField() {
  const random = seededRandom();
  const positions = new Float32Array(520 * 3);
  for (let index = 0; index < 520; index += 1) {
    const radius = 7 + random() * 15;
    const theta = random() * Math.PI * 2;
    const phi = Math.acos(2 * random() - 1);
    positions[index * 3] = radius * Math.sin(phi) * Math.cos(theta);
    positions[index * 3 + 1] = radius * Math.cos(phi) * 0.65;
    positions[index * 3 + 2] = radius * Math.sin(phi) * Math.sin(theta) - 5;
  }
  const geometry = new THREE.BufferGeometry();
  geometry.setAttribute("position", new THREE.BufferAttribute(positions, 3));
  const points = new THREE.Points(
    geometry,
    material(new THREE.PointsMaterial({
      color: GOLD,
      size: 0.026,
      sizeAttenuation: true,
      depthWrite: false,
      blending: THREE.AdditiveBlending,
    }), 0.48),
  );
  return points;
}

export function createRuntimeWorld(scene) {
  const world = new THREE.Group();
  const actorParts = createActor();
  const workspace = createWorkspace();
  const contracts = createContracts();
  const database = createDatabases();
  const clusterParts = createCluster();
  const particleField = createParticleField();
  const grid = new THREE.GridHelper(28, 36, GOLD, GOLD);
  grid.material = lineMaterial(GOLD, 0.08);
  grid.position.y = -2.8;

  world.add(actorParts.actor, workspace, contracts, database, clusterParts.group, grid);
  scene.add(world, particleField);

  const update = (time, delta, frame, pointer, reloadAmount, mobile) => {
    world.position.x = mobile ? 0 : frame.worldX;
    world.position.y = mobile ? 2.65 : frame.worldY;
    world.scale.setScalar(frame.scale * (mobile ? 0.55 : 1));

    setGroupOpacity(actorParts.actor, frame.actor);
    setGroupOpacity(workspace, frame.workspace);
    setGroupOpacity(contracts, frame.contracts);
    setGroupOpacity(database, frame.database);
    setGroupOpacity(clusterParts.group, frame.cluster);
    setGroupOpacity(grid, frame.grid);

    actorParts.actor.rotation.y = time * 0.055 + pointer.x * 0.12;
    actorParts.actor.rotation.x = pointer.y * -0.06;
    actorParts.coreGroup.position.y = Math.sin(time * 0.75) * 0.08;
    actorParts.coreGroup.rotation.y += delta * 0.09;
    actorParts.inner.rotation.y -= delta * 0.3;
    actorParts.coreMaterial.emissiveIntensity = 0.38 + reloadAmount * 1.2;

    const shellOpacity = frame.actor * (1 - reloadAmount * 0.92);
    actorParts.shellSurface.material.opacity = 0.16 * shellOpacity;
    actorParts.shellWire.material.opacity = 0.32 * shellOpacity;
    actorParts.shellSurface.scale.setScalar(1 + reloadAmount * 0.52);
    actorParts.shellWire.scale.setScalar(1 + reloadAmount * 0.62);
    actorParts.shellSurface.rotation.y = reloadAmount * Math.PI * 0.7;

    for (const shard of actorParts.shards) {
      shard.position.copy(shard.userData.home).addScaledVector(shard.userData.direction, reloadAmount * 2.1);
      shard.scale.set(1 + reloadAmount, 1.65 + reloadAmount, 0.5 + reloadAmount * 0.3);
      shard.material.opacity = 0.55 * shellOpacity;
      shard.rotation.y += delta * (0.2 + reloadAmount * 4);
    }

    actorParts.rings.forEach((ring, index) => {
      ring.rotation.z += delta * (0.035 + index * 0.015) * (index % 2 ? -1 : 1);
    });

    for (const packet of actorParts.packets) {
      const angle = packet.userData.angle + time * packet.userData.speed;
      const radius = packet.userData.radius;
      packet.position.set(
        Math.cos(angle) * radius,
        Math.sin(angle * 1.7 + packet.userData.tilt) * 0.85,
        Math.sin(angle) * radius,
      );
    }

    workspace.rotation.y = Math.sin(time * 0.15) * 0.12;
    contracts.rotation.y = Math.sin(time * 0.22) * 0.08;
    database.rotation.y = time * 0.035;
    clusterParts.group.rotation.y = Math.sin(time * 0.12) * 0.12;

    for (const packet of clusterParts.packets) {
      const progress = (packet.userData.offset + time * packet.userData.speed) % 1;
      packet.position.lerpVectors(
        clusterParts.nodes[packet.userData.from],
        clusterParts.nodes[packet.userData.to],
        progress,
      );
    }

    particleField.rotation.y = time * 0.004;
    particleField.rotation.x = pointer.y * 0.015;
  };

  const dispose = () => {
    world.traverse((child) => {
      child.geometry?.dispose();
      if (!child.material) return;
      const materials = Array.isArray(child.material) ? child.material : [child.material];
      for (const item of materials) {
        item.map?.dispose();
        item.dispose();
      }
    });
    particleField.geometry.dispose();
    particleField.material.dispose();
    scene.remove(world, particleField);
  };

  return { world, update, dispose };
}
