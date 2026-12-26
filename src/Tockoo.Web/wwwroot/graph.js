// Layered drawing of a job graph: one shared box per job, solid lines for hard and dashed lines for soft dependencies.
const W = 190, H = 58, GAP_X = 90, GAP_Y = 26;
const NS = 'http://www.w3.org/2000/svg';
export const el = (tag, attrs = {}, ...kids) => {
  const e = document.createElementNS(NS, tag);
  for (const [k, v] of Object.entries(attrs)) if (v != null) e.setAttribute(k, v);
  e.append(...kids);
  return e;
};

export function layout(jobs) {
  const byId = new Map(jobs.map(j => [j.id, j]));
  const depth = new Map();
  const level = id => {
    if (!depth.has(id)) depth.set(id, Math.max(-1, ...byId.get(id).dependsOn.map(d => level(d.jobId))) + 1);
    return depth.get(id);
  };
  const layers = [];
  const put = (l, n) => (layers[l] ??= []).push(n);
  const nodes = new Map(), edges = [];
  for (const j of jobs) { const n = { id: j.id, up: [], down: [] }; nodes.set(j.id, n); put(level(j.id), n); }
  for (const j of jobs) for (const d of j.dependsOn) {
    // Long edges pass through a placeholder in every layer they cross, so they do not run behind other boxes.
    const chain = [nodes.get(d.jobId)];
    for (let l = level(d.jobId) + 1; l < level(j.id); l++) { const p = { up: [], down: [], dummy: true }; put(l, p); chain.push(p); }
    chain.push(nodes.get(j.id));
    for (let i = 1; i < chain.length; i++) { chain[i - 1].down.push(chain[i]); chain[i].up.push(chain[i - 1]); }
    edges.push({ from: d.jobId, to: j.id, type: d.type, chain });
  }
  const index = () => layers.forEach(l => l.forEach((n, i) => { n.i = i; }));
  index();
  for (let pass = 0; pass < 8; pass++) {
    const side = pass % 2 ? 'down' : 'up';
    for (const l of pass % 2 ? [...layers].reverse() : layers) {
      for (const n of l) n.w = n[side].length ? n[side].reduce((s, x) => s + x.i, 0) / n[side].length : n.i;
      l.sort((a, b) => a.w - b.w || a.i - b.i);
      l.forEach((n, i) => { n.i = i; });
    }
  }
  const size = n => n.dummy ? 14 : H;
  const height = l => l.reduce((s, n) => s + size(n) + GAP_Y, -GAP_Y);
  const tallest = Math.max(...layers.map(height));
  layers.forEach((l, x) => {
    let y = (tallest - height(l)) / 2;
    for (const n of l) { n.x = x * (W + GAP_X); n.y = y; n.h = size(n); y += n.h + GAP_Y; }
  });
  return { nodes, edges, width: layers.length * (W + GAP_X) - GAP_X, height: tallest };
}

function edgePath(chain) {
  const mid = n => n.y + n.h / 2;
  let d = `M${chain[0].x + W},${mid(chain[0])}`;
  for (let i = 1; i < chain.length; i++) {
    const a = chain[i - 1], b = chain[i], x0 = a.x + W, x1 = b.dummy ? b.x : b.x - 7;
    d += `C${x0 + GAP_X / 2},${mid(a)} ${x1 - GAP_X / 2},${mid(b)} ${x1},${mid(b)}`;
    if (b.dummy) d += `L${b.x + W},${mid(b)}`;
  }
  return d;
}

const clip = (s, n) => s.length > n ? s.slice(0, n - 1) + '…' : s;

export class Graph {
  constructor(host, jobs, onSelect) {
    this.jobs = jobs;
    this.l = layout(jobs);
    this.view = el('g');
    this.svg = el('svg', { role: 'group', 'aria-label': 'Job graph' },
      el('defs', {}, el('marker', { id: 'arrow', viewBox: '0 0 8 8', refX: 1, refY: 4, markerWidth: 7, markerHeight: 7, markerUnits: 'userSpaceOnUse', orient: 'auto' }, el('path', { d: 'M0,0L8,4L0,8z', class: 'arrow' }))), this.view);
    this.edges = this.l.edges.map(e => {
      const path = el('path', { class: `edge ${e.type}`, d: edgePath(e.chain), 'marker-end': 'url(#arrow)' }, el('title', {}, `${e.from} to ${e.to}: ${e.type}`));
      this.view.append(path);
      return { ...e, path };
    });
    this.boxes = new Map(jobs.map(j => {
      const n = this.l.nodes.get(j.id);
      const sub = el('text', { class: 'sub', x: 16, y: 43 });
      const g = el('g', { transform: `translate(${n.x},${n.y})`, tabindex: 0, role: 'button' },
        el('rect', { width: W, height: H, rx: 5 }), el('rect', { class: 'bar', width: 6, height: H, rx: 3 }), el('text', { x: 16, y: 23 }, clip(j.id, 22)), sub, el('title', {}, j.id));
      const pick = () => { if (!this.moved) onSelect(j.id); };
      g.addEventListener('click', pick);
      g.addEventListener('keydown', e => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); onSelect(j.id); } });
      this.view.append(g);
      return [j.id, { g, sub, node: j.node }];
    }));
    host.append(this.svg);
    this.pan();
    requestAnimationFrame(() => this.fit());
  }

  pan() {
    let from = null;
    this.svg.addEventListener('pointerdown', e => { from = { x: e.clientX - this.x, y: e.clientY - this.y, sx: e.clientX, sy: e.clientY }; this.moved = false; });
    this.svg.addEventListener('pointermove', e => {
      if (!from || (!this.moved && Math.hypot(e.clientX - from.sx, e.clientY - from.sy) < 4)) return;
      if (!this.moved) this.svg.setPointerCapture(e.pointerId);
      this.moved = true;
      this.x = e.clientX - from.x; this.y = e.clientY - from.y; this.apply();
    });
    for (const t of ['pointerup', 'pointercancel']) this.svg.addEventListener(t, () => { from = null; });
    this.svg.addEventListener('wheel', e => {
      e.preventDefault();
      const r = this.svg.getBoundingClientRect();
      this.zoom(Math.exp(-e.deltaY / 500), e.clientX - r.left, e.clientY - r.top);
    }, { passive: false });
  }

  zoom(f, cx = this.svg.clientWidth / 2, cy = this.svg.clientHeight / 2) {
    const k = Math.min(2.5, Math.max(0.08, this.k * f));
    this.x = cx - (cx - this.x) * k / this.k; this.y = cy - (cy - this.y) * k / this.k; this.k = k;
    this.apply();
  }

  fit() {
    const w = this.svg.clientWidth, h = this.svg.clientHeight;
    this.k = Math.min(1.1, (w - 48) / this.l.width, (h - 100) / this.l.height);
    this.x = (w - this.l.width * this.k) / 2; this.y = (h - this.l.height * this.k) / 2;
    this.apply();
  }

  apply() { this.view.setAttribute('transform', `translate(${this.x},${this.y}) scale(${this.k})`); }

  /** states: Map(jobId -> {cls, label}); shown: Set of matching jobs, or null for all. */
  update(states, selected, shown, hardOnly) {
    const up = new Set();
    const climb = id => { if (!up.has(id)) { up.add(id); this.edges.filter(e => e.to === id).forEach(e => climb(e.from)); } };
    if (selected) climb(selected);
    for (const [id, b] of this.boxes) {
      const s = states.get(id);
      b.g.setAttribute('class', `job ${s?.cls ?? 'idle'}${id === selected ? ' sel' : ''}${shown && !shown.has(id) ? ' faded' : ''}`);
      const text = clip([b.node, s?.label].filter(Boolean).join(' · '), 30);
      if (b.sub.textContent !== text) b.sub.textContent = text;
      b.g.setAttribute('aria-label', `${id}, ${b.node}${s ? ', ' + s.label : ''}`);
    }
    for (const e of this.edges) {
      e.path.classList.toggle('hot', up.has(e.to));
      e.path.classList.toggle('faded', !!shown && !(shown.has(e.from) && shown.has(e.to)));
      e.path.style.display = hardOnly && e.type !== 'hard' ? 'none' : '';
    }
  }
}
