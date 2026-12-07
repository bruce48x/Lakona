import * as THREE from "three";

const GOLD = 0xd6b36a;
const GOLD_LIGHT = 0xecd39d;
const CYAN = 0x83c7d4;
const IVORY = 0xf2f0e9;
const INK = 0x171711;

function standard(color, emissive = 0x000000, emissiveIntensity = 0) {
  return new THREE.MeshStandardMaterial({
    color,
    emissive,
    emissiveIntensity,
    metalness: 0.58,
    roughness: 0.3,
  });
}

function glass(color, opacity = 0.5) {
  return new THREE.MeshPhysicalMaterial({
    color,
    metalness: 0.28,
    roughness: 0.2,
    clearcoat: 0.7,
    clearcoatRoughness: 0.2,
    transparent: true,
    opacity,
    depthWrite: false,
  });
}

function lineMaterial(color, opacity = 0.4) {
  return new THREE.LineBasicMaterial({
    color,
    transparent: true,
    opacity,
    depthWrite: false,
  });
}

function createLine(points, color = GOLD, opacity = 0.4) {
  return new THREE.Line(
    new THREE.BufferGeometry().setFromPoints(points),
    lineMaterial(color, opacity),
  );
}

function createTextSprite(text, color = "#ecd39d", width = 1.7) {
  const canvas = document.createElement("canvas");
  canvas.width = 512;
  canvas.height = 128;
  const context = canvas.getContext("2d");
  context.clearRect(0, 0, canvas.width, canvas.height);
  context.font = "600 34px Manrope, sans-serif";
  context.textAlign = "center";
  context.textBaseline = "middle";
  context.fillStyle = color;
  context.fillText(text, canvas.width / 2, canvas.height / 2);

  const texture = new THREE.CanvasTexture(canvas);
  texture.colorSpace = THREE.SRGBColorSpace;
  texture.minFilter = THREE.LinearFilter;
  const sprite = new THREE.Sprite(new THREE.SpriteMaterial({
    map: texture,
    transparent: true,
    opacity: 0.9,
    depthWrite: false,
    depthTest: false,
  }));
  sprite.scale.set(width, width / 4, 1);
  return sprite;
}

function createPacket(color = GOLD_LIGHT, radius = 0.04) {
  return new THREE.Mesh(
    new THREE.SphereGeometry(radius, 8, 8),
    new THREE.MeshBasicMaterial({
      color,
      transparent: true,
      opacity: 0.95,
      depthWrite: false,
    }),
  );
}

function createNode(label, color = GOLD, radius = 0.34) {
  const group = new THREE.Group();
  const geometry = new THREE.IcosahedronGeometry(radius, 1);
  const core = new THREE.Mesh(geometry, standard(INK, color, 0.48));
  const shell = new THREE.LineSegments(
    new THREE.EdgesGeometry(new THREE.IcosahedronGeometry(radius * 1.55, 1)),
    lineMaterial(color, 0.62),
  );
  const text = createTextSprite(
    label,
    color === CYAN ? "#9ed9e2" : "#ecd39d",
    Math.min(2.25, Math.max(1.15, label.length * 0.12)),
  );
  text.position.y = -radius * 2.25;
  group.add(core, shell, text);
  group.userData.core = core;
  group.userData.presence = 1;
  return group;
}

function createPanel(label, color) {
  const group = new THREE.Group();
  const geometry = new THREE.BoxGeometry(1.7, 0.96, 0.16);
  const panel = new THREE.Mesh(geometry, glass(color === CYAN ? 0x213034 : 0x352b18, 0.68));
  const frame = new THREE.LineSegments(
    new THREE.EdgesGeometry(geometry),
    lineMaterial(color, 0.72),
  );
  const text = createTextSprite(label, color === CYAN ? "#9ed9e2" : "#ecd39d", 1.5);
  text.position.set(0, 0, 0.12);
  group.add(panel, frame, text);
  return group;
}

function addGrid(group, y = -2.45) {
  const grid = new THREE.GridHelper(15, 24, GOLD, GOLD);
  grid.material = lineMaterial(GOLD, 0.07);
  grid.position.y = y;
  group.add(grid);
}

function createAssemblyWorld(scene) {
  const group = new THREE.Group();
  const roles = [
    { label: "CLIENT", color: CYAN },
    { label: "SHARED C#", color: GOLD_LIGHT },
    { label: "SERVER", color: GOLD },
  ];
  const origin = new THREE.Vector3();
  const nodes = roles.map((role, index) => {
    const angle = Math.PI / 2 + (index / roles.length) * Math.PI * 2;
    const home = new THREE.Vector3(
      Math.cos(angle) * 2.65,
      Math.sin(angle) * 1.65,
      Math.sin(angle * 2) * 0.35,
    );
    const node = createPanel(role.label, role.color);
    node.position.copy(home);
    node.userData.home = home;
    node.userData.scatter = home.clone().multiplyScalar(1.28).add(new THREE.Vector3(0, 0, (index - 1) * 1.5));
    node.userData.role = role;
    group.add(node);
    return node;
  });

  const core = new THREE.Mesh(
    new THREE.IcosahedronGeometry(0.58, 2),
    standard(0x4b3616, GOLD, 0.62),
  );
  const coreWire = new THREE.LineSegments(
    new THREE.EdgesGeometry(new THREE.IcosahedronGeometry(0.82, 1)),
    lineMaterial(GOLD_LIGHT, 0.42),
  );
  const runLabel = createTextSprite("RUN", "#ecd39d", 1.05);
  runLabel.position.y = -1.05;
  group.add(core, coreWire, runLabel);

  const rings = Array.from({ length: 2 }, (_, index) => {
    const ring = new THREE.Mesh(
      new THREE.TorusGeometry(1.02 + index * 0.22, 0.009, 6, 96),
      new THREE.MeshBasicMaterial({
        color: index ? CYAN : GOLD,
        transparent: true,
        opacity: 0.28,
        depthWrite: false,
      }),
    );
    ring.rotation.set(Math.PI * (0.35 + index * 0.2), Math.PI * index * 0.22, 0);
    group.add(ring);
    return ring;
  });

  const connections = nodes.map((node) => {
    const line = createLine([origin, node.userData.home], node.userData.role.color, 0.44);
    group.add(line);
    return line;
  });
  const packets = Array.from({ length: 15 }, (_, index) => {
    const packet = createPacket(index % 3 === 0 ? CYAN : GOLD_LIGHT);
    packet.userData.node = nodes[index % nodes.length];
    packet.userData.offset = (index % 5) / 5;
    packet.userData.speed = 0.13 + (index % 3) * 0.025;
    group.add(packet);
    return packet;
  });
  addGrid(group, -2.65);
  scene.add(group);

  return {
    group,
    update({ time, delta, actionValue, pointer, mobile }) {
      const assembled = THREE.MathUtils.clamp(actionValue, 0, 1);
      group.scale.setScalar(mobile ? 0.78 : 1);
      group.rotation.y = Math.sin(time * 0.18) * 0.07 + pointer.x * 0.07;
      group.rotation.x = pointer.y * -0.035;
      core.rotation.y += delta * 0.22;
      coreWire.rotation.y -= delta * 0.12;
      core.scale.setScalar(0.72 + assembled * 0.28 + Math.sin(time * 1.3) * 0.025);
      coreWire.scale.setScalar(0.82 + assembled * 0.18);
      rings.forEach((ring, index) => {
        ring.rotation.z += delta * (0.07 + index * 0.035) * (index ? -1 : 1);
      });

      nodes.forEach((node, index) => {
        node.position.lerpVectors(node.userData.scatter, node.userData.home, assembled);
        node.rotation.y = (1 - assembled) * (index - 1) * 0.75 + Math.sin(time * 0.3 + index) * 0.045;
        node.scale.setScalar(0.8 + assembled * 0.2);
        connections[index].material.opacity = 0.08 + assembled * 0.4;
      });

      for (const packet of packets) {
        const progress = (packet.userData.offset + time * packet.userData.speed) % 1;
        packet.position.lerpVectors(origin, packet.userData.node.position, progress);
        packet.scale.setScalar(0.4 + assembled * 0.6);
      }
    },
  };
}

function createClusterWorld(scene) {
  const group = new THREE.Group();
  const roles = [
    { label: "ansible-1", minStage: 2, color: IVORY },
    { label: "gateway-1", minStage: 1, color: CYAN },
    { label: "battle-1", minStage: 1, color: CYAN },
    { label: "data-1", minStage: 1, color: GOLD },
    { label: "postgresql-1", minStage: 2, color: GOLD },
    { label: "redis-1", minStage: 2, color: GOLD },
    { label: "redis-2", minStage: 2, color: GOLD },
    { label: "redis-3", minStage: 2, color: GOLD },
    { label: "monitoring-1", minStage: 2, color: GOLD_LIGHT },
  ];
  const nodes = roles.map((role, index) => {
    const column = index % 3;
    const row = Math.floor(index / 3);
    const node = createNode(role.label, role.color, 0.31);
    node.position.set((column - 1) * 2.4, (1 - row) * 1.55, Math.sin(index * 1.7) * 0.38);
    node.userData.minStage = role.minStage;
    node.userData.presence = role.minStage === 0 ? 1 : 0;
    group.add(node);
    return node;
  });

  const single = createNode("local server", CYAN, 0.48);
  single.userData.presence = 1;
  group.add(single);

  const connections = [];
  const addConnection = (from, to, minStage, color = GOLD) => {
    const line = createLine([nodes[from].position, nodes[to].position], color, 0.3);
    line.userData.minStage = minStage;
    line.userData.presence = 0;
    group.add(line);
    connections.push(line);
  };
  addConnection(1, 2, 1, CYAN);
  addConnection(1, 3, 1, CYAN);
  addConnection(2, 3, 1, CYAN);
  addConnection(0, 1, 2, IVORY);
  addConnection(0, 2, 2, IVORY);
  addConnection(0, 3, 2, IVORY);
  addConnection(3, 4, 2);
  addConnection(3, 5, 2);
  addConnection(3, 6, 2);
  addConnection(3, 7, 2);
  addConnection(1, 8, 2, GOLD_LIGHT);
  addConnection(2, 8, 2, GOLD_LIGHT);
  addConnection(3, 8, 2, GOLD_LIGHT);

  const packets = [];
  connections.forEach((connection, connectionIndex) => {
    for (let index = 0; index < 2; index += 1) {
      const packet = createPacket(connectionIndex < 3 ? CYAN : GOLD_LIGHT, 0.038);
      packet.userData.connection = connection;
      packet.userData.offset = index * 0.5 + (connectionIndex % 3) * 0.11;
      packet.userData.speed = 0.12 + (connectionIndex % 4) * 0.018;
      group.add(packet);
      packets.push(packet);
    }
  });
  addGrid(group, -2.35);
  scene.add(group);

  const positions = connections.map((connection) => {
    const attribute = connection.geometry.getAttribute("position");
    return {
      from: new THREE.Vector3().fromBufferAttribute(attribute, 0),
      to: new THREE.Vector3().fromBufferAttribute(attribute, 1),
    };
  });

  return {
    group,
    update({ time, delta, stage, pointer, mobile }) {
      const easing = 1 - Math.exp(-delta * 8);
      group.scale.setScalar(mobile ? 0.74 : 0.94);
      group.rotation.y = Math.sin(time * 0.15) * 0.09 + pointer.x * 0.055;
      group.rotation.x = pointer.y * -0.025;

      for (const node of nodes) {
        const target = stage >= node.userData.minStage ? 1 : 0;
        node.userData.presence = THREE.MathUtils.lerp(node.userData.presence, target, easing);
        node.visible = node.userData.presence > 0.015;
        node.scale.setScalar(Math.max(0.001, node.userData.presence));
        node.userData.core.rotation.y += delta * 0.16;
      }
      const singleTarget = stage === 0 ? 1 : 0;
      single.userData.presence = THREE.MathUtils.lerp(single.userData.presence, singleTarget, easing);
      single.visible = single.userData.presence > 0.015;
      single.scale.setScalar(Math.max(0.001, single.userData.presence));
      single.rotation.y += delta * 0.16;

      connections.forEach((connection) => {
        const target = stage >= connection.userData.minStage ? 1 : 0;
        connection.userData.presence = THREE.MathUtils.lerp(connection.userData.presence, target, easing);
        connection.material.opacity = connection.userData.presence * 0.32;
      });
      packets.forEach((packet, index) => {
        const connection = packet.userData.connection;
        packet.visible = stage >= connection.userData.minStage;
        if (!packet.visible) return;
        const progress = (packet.userData.offset + time * packet.userData.speed) % 1;
        const connectionPositions = positions[Math.floor(index / 2)];
        packet.position.lerpVectors(connectionPositions.from, connectionPositions.to, progress);
      });
    },
  };
}

function createObservabilityWorld(scene) {
  const group = new THREE.Group();
  const signals = [
    { label: "METRICS", target: "PROMETHEUS", color: GOLD },
    { label: "TRACES", target: "TEMPO", color: CYAN },
    { label: "LOGS", target: "LOKI", color: GOLD_LIGHT },
  ];
  const center = new THREE.Vector3();
  const sources = [];
  const targets = [];
  const flows = [];
  const packets = [];
  const weights = [1, 0.25, 0.25];

  signals.forEach((signal, index) => {
    const y = (1 - index) * 1.65;
    const sourcePosition = new THREE.Vector3(-3.15, y, 0);
    const targetPosition = new THREE.Vector3(3.15, y, 0);
    const source = createNode(signal.label, signal.color, 0.3);
    const target = createNode(signal.target, signal.color, 0.3);
    source.position.copy(sourcePosition);
    target.position.copy(targetPosition);
    group.add(source, target);
    sources.push(source);
    targets.push(target);

    const curves = [
      new THREE.CubicBezierCurve3(
        sourcePosition,
        new THREE.Vector3(-1.75, y, 1.25),
        new THREE.Vector3(-0.9, y * 0.25, 0.75),
        center,
      ),
      new THREE.CubicBezierCurve3(
        center,
        new THREE.Vector3(0.9, y * 0.25, 0.75),
        new THREE.Vector3(1.75, y, 1.25),
        targetPosition,
      ),
    ];
    curves.forEach((curve, direction) => {
      const line = createLine(curve.getPoints(40), signal.color, 0.5);
      line.userData.signal = index;
      group.add(line);
      flows.push(line);
      for (let packetIndex = 0; packetIndex < 4; packetIndex += 1) {
        const packet = createPacket(signal.color, 0.04);
        packet.userData.curve = curve;
        packet.userData.signal = index;
        packet.userData.offset = packetIndex / 4 + direction * 0.1;
        packet.userData.speed = 0.13 + index * 0.018;
        group.add(packet);
        packets.push(packet);
      }
    });
  });

  const collector = createNode("OTLP COLLECTOR", GOLD_LIGHT, 0.52);
  collector.userData.text = collector.children[2];
  collector.userData.text.position.y = -1.18;
  group.add(collector);
  const rings = Array.from({ length: 3 }, (_, index) => {
    const ring = new THREE.Mesh(
      new THREE.TorusGeometry(0.88 + index * 0.17, 0.009, 6, 96),
      new THREE.MeshBasicMaterial({
        color: index === 1 ? CYAN : GOLD,
        transparent: true,
        opacity: 0.3,
        depthWrite: false,
      }),
    );
    ring.rotation.set(Math.PI * (0.25 + index * 0.18), Math.PI * index * 0.2, 0);
    group.add(ring);
    return ring;
  });
  addGrid(group, -2.55);
  scene.add(group);

  return {
    group,
    update({ time, delta, stage, pointer, mobile }) {
      const easing = 1 - Math.exp(-delta * 7);
      group.scale.setScalar(mobile ? 0.72 : 0.92);
      group.rotation.y = Math.sin(time * 0.16) * 0.055 + pointer.x * 0.045;
      group.rotation.x = pointer.y * -0.025;
      signals.forEach((_, index) => {
        weights[index] = THREE.MathUtils.lerp(weights[index], index === stage ? 1 : 0.22, easing);
        const scale = 0.86 + weights[index] * 0.14;
        sources[index].scale.setScalar(scale);
        targets[index].scale.setScalar(scale);
      });
      flows.forEach((flow) => {
        flow.material.opacity = 0.06 + weights[flow.userData.signal] * 0.52;
      });
      packets.forEach((packet) => {
        const weight = weights[packet.userData.signal];
        const progress = (packet.userData.offset + time * packet.userData.speed) % 1;
        packet.userData.curve.getPoint(progress, packet.position);
        packet.material.opacity = 0.16 + weight * 0.84;
        packet.scale.setScalar(0.55 + weight * 0.65);
      });
      collector.userData.core.rotation.y += delta * 0.24;
      collector.userData.core.material.emissiveIntensity = 0.38 + Math.sin(time * 1.5) * 0.1;
      rings.forEach((ring, index) => {
        ring.rotation.z += delta * (0.07 + index * 0.025) * (index % 2 ? -1 : 1);
      });
    },
  };
}

export function createGuideWorld(type, scene) {
  if (type === "agar") return createClusterWorld(scene);
  if (type === "observability") return createObservabilityWorld(scene);
  return createAssemblyWorld(scene);
}

export function disposeGuideWorld(scene, world) {
  world.group.traverse((child) => {
    child.geometry?.dispose();
    if (!child.material) return;
    const materials = Array.isArray(child.material) ? child.material : [child.material];
    for (const material of materials) {
      material.map?.dispose();
      material.dispose();
    }
  });
  scene.remove(world.group);
}
