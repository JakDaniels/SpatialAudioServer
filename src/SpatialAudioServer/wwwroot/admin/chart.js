// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// A line graph over time, in SVG: per series the average as a line and, above it, a light band up to the highest value.
// Times without readings (the server was off) are gaps; small marks on the axis show when the server started.

const NS = "http://www.w3.org/2000/svg";
const HEIGHT = 190, TOP = 12, BOTTOM = 22, LEFT = 66, RIGHT = 10;

function svg(name, attributes, parent) {
  const element = document.createElementNS(NS, name);
  for (const [key, value] of Object.entries(attributes)) element.setAttribute(key, value);
  parent?.append(element);
  return element;
}

function html(name, className, parent, text) {
  const element = document.createElement(name);
  if (className) element.className = className;
  if (text !== undefined) element.textContent = text;
  parent?.append(element);
  return element;
}

export class TimeChart {
  /**
   * options: title; series [[key, label]…]; format(value); least: the smallest top of the scale; most: never above it;
   * whole: whole numbers on the scale; binary: round in powers of two (bytes). pick(at, step): a point was chosen.
   */
  constructor(parent, options, pick) {
    this.options = options;
    this.pick = pick;
    this.point = null; // index of the point under the pointer or chosen by the keyboard
    const box = html("figure", "chart", parent);
    const head = html("figcaption", "", box);
    html("strong", "", head, options.title);
    const legend = html("span", "legend", head);
    if (options.series.length > 1) {
      options.series.forEach(([, label], i) => { html("i", `key s${i + 1}`, legend); html("span", "", legend, label); });
    }
    this.plot = html("div", "plot", box);
    this.svg = svg("svg", { height: HEIGHT, tabindex: 0, role: "img" }, this.plot);
    this.tip = html("div", "chart-tip", this.plot);
    this.tip.hidden = true;
    this.svg.onpointermove = event => this.#select(this.#nearest(event));
    this.svg.onpointerleave = () => this.#select(null);
    this.svg.onblur = () => this.#select(null);
    this.svg.onclick = event => this.#choose(this.#nearest(event));
    this.svg.onkeydown = event => this.#key(event);
    new ResizeObserver(() => this.#draw()).observe(this.plot);
  }

  update(data, range) {
    const time = this.point === null ? null : this.data?.at[this.point];
    this.data = data;
    this.range = range;
    this.point = time === null ? null : this.#index(time); // the same moment, where it is now
    this.#draw();
  }

  #index(time) {
    const { at } = this.data;
    let best = null;
    for (let i = 0; i < at.length; i++) if (best === null || Math.abs(at[i] - time) < Math.abs(at[best] - time)) best = i;
    return best;
  }

  #nearest(event) {
    if (!this.data || !this.scale) return null;
    const { from, to } = this.data, x = event.clientX - this.svg.getBoundingClientRect().left;
    const time = from + (x - LEFT) / (this.width - LEFT - RIGHT) * (to - from);
    const point = this.#index(time - this.data.step / 2);
    // In a gap there is nothing to show.
    return point !== null && Math.abs(this.scale.x(point) - x) <= Math.max(12, this.data.step / (to - from) * this.width) ? point : null;
  }

  #key(event) {
    const last = (this.data?.at.length ?? 0) - 1;
    if (last < 0) return;
    const now = this.point ?? last;
    const to = { ArrowLeft: Math.max(0, now - (this.point === null ? 0 : 1)), ArrowRight: Math.min(last, now + 1), Home: 0, End: last }[event.key];
    if (to !== undefined) { event.preventDefault(); this.#select(to); }
    else if (event.key === "Enter") this.#choose(this.point);
    else if (event.key === "Escape") this.#select(null);
  }

  #choose(point) { if (point !== null) this.pick(this.data.at[point], this.data.step); }

  #draw() {
    const { data, options } = this;
    this.width = this.plot.clientWidth;
    if (!data || this.width < 120) return; // hidden, or nothing yet
    const { at, step, from, to, metrics, starts } = data, right = this.width - RIGHT, bottom = HEIGHT - BOTTOM;
    let most = options.least;
    for (const [key] of options.series) for (const value of metrics[key].highest) if (value > most) most = value;
    const { top, ticks } = scaleFor(most, options);
    const xAt = time => LEFT + (time - from) / (to - from) * (right - LEFT);
    const y = value => bottom - Math.min(value, top) / top * (bottom - TOP);
    this.scale = { x: i => Math.min(right, Math.max(LEFT, xAt(at[i] + step / 2))), y };

    this.svg.setAttribute("width", this.width);
    this.svg.setAttribute("viewBox", `0 0 ${this.width} ${HEIGHT}`);
    this.svg.replaceChildren();
    for (const tick of ticks) {
      svg("line", { x1: LEFT, x2: right, y1: y(tick), y2: y(tick), class: tick === 0 ? "axis" : "grid" }, this.svg);
      svg("text", { x: LEFT - 8, y: y(tick) + 4, "text-anchor": "end" }, this.svg).textContent = options.format(tick);
    }
    let free = LEFT;
    for (const [time, label] of timeTicks(this.range, from, to)) {
      const x = xAt(time), half = label.length * 3.4;
      if (x - half < free || x + half > this.width) continue; // no room for it
      svg("text", { x, y: HEIGHT - 5, "text-anchor": "middle" }, this.svg).textContent = label;
      svg("line", { x1: x, x2: x, y1: bottom, y2: bottom + 4, class: "axis" }, this.svg);
      free = x + half + 5;
    }

    options.series.forEach(([key], s) => {
      const { average, highest } = metrics[key], x = this.scale.x;
      for (const run of runs(at, average, step)) {
        const line = run.map(i => `${x(i).toFixed(1)},${y(average[i]).toFixed(1)}`);
        const over = run.map(i => `${x(i).toFixed(1)},${y(highest[i]).toFixed(1)}`).reverse();
        if (run.length > 1) {
          svg("path", { d: `M${line.join("L")}L${over.join("L")}Z`, class: `band s${s + 1}` }, this.svg);
          svg("path", { d: `M${over.join("L")}`, class: `edge s${s + 1}` }, this.svg); // a short spike's band is too thin to see
        }
        else svg("path", { d: `M${line[0]}L${over[0]}`, class: `band-one s${s + 1}` }, this.svg);
        svg("path", { d: `M${line.join("L")}${run.length === 1 ? "h0.01" : ""}`, class: `line s${s + 1}` }, this.svg);
      }
    });

    let previous = -10;
    for (const start of starts) {
      const x = xAt(start);
      if (x - previous < 6) continue;
      const mark = svg("path", { d: `M${x} ${bottom - 7}l4 7h-8z`, class: "start" }, this.svg);
      svg("title", {}, mark).textContent = `Server started ${new Date(start * 1000).toLocaleString()}`;
      previous = x;
    }
    if (at.length === 0) svg("text", { x: (LEFT + right) / 2, y: HEIGHT / 2, "text-anchor": "middle" }, this.svg).textContent = "Nothing recorded yet.";
    this.cross = svg("g", { class: "cross" }, this.svg);
    this.svg.setAttribute("aria-label", this.#describe());
    this.#select(this.point);
  }

  #describe() {
    const { data, options } = this, parts = options.series.map(([key, label]) => {
      const values = data.metrics[key].highest.filter(v => v !== null);
      return values.length ? `${label}: highest ${options.format(Math.max(...values))}` : `${label}: no readings`;
    });
    return `${options.title}, last ${this.range}. ${parts.join("; ")}. Arrow keys read the points, Enter shows the events then.`;
  }

  #select(point) {
    this.point = point;
    if (!this.cross) return;
    this.cross.replaceChildren();
    this.tip.hidden = point === null;
    if (point === null) return;
    const { data, options } = this, x = this.scale.x(point);
    svg("line", { x1: x, x2: x, y1: TOP, y2: HEIGHT - BOTTOM }, this.cross);
    this.tip.replaceChildren();
    html("div", "when", this.tip, spanText(data.at[point], data.step));
    options.series.forEach(([key, label], s) => {
      const average = data.metrics[key].average[point], highest = data.metrics[key].highest[point];
      const row = html("div", "", this.tip);
      html("i", `key s${s + 1}`, row);
      if (average === null) { html("span", "", row, `${label}: not known`); return; }
      svg("circle", { cx: x, cy: this.scale.y(average), r: 4, class: `dot s${s + 1}` }, this.cross);
      html("strong", "", row, options.format(average));
      html("span", "", row, options.format(highest) === options.format(average) ? label : `${label}, highest ${options.format(highest)}`);
    });
    const wide = this.tip.offsetWidth;
    this.tip.style.left = `${Math.max(0, x + 12 + wide > this.width ? x - 12 - wide : x + 12)}px`;
  }
}

/** The points in stretches without a gap. */
function runs(at, values, step) {
  const found = [];
  let run = [];
  for (let i = 0; i < at.length; i++) {
    if (run.length && (values[i] === null || at[i] - at[i - 1] > step)) { found.push(run); run = []; }
    if (values[i] !== null) run.push(i);
  }
  if (run.length) found.push(run);
  return found;
}

/** A round top for the scale and the values to mark: 1, 2 or 5 times a power of ten (of two, for bytes). */
function scaleFor(most, { most: limit, whole, binary }) {
  const rough = most / 4;
  let step;
  if (binary) step = 2 ** Math.ceil(Math.log2(rough));
  else {
    const power = 10 ** Math.floor(Math.log10(rough));
    step = [1, 2, 2.5, 5, 10].map(m => m * power).find(s => s >= rough * 0.999 && !(whole && s % 1)) ?? Math.ceil(rough);
  }
  let top = Math.ceil(most / step - 1e-9) * step;
  if (limit) top = Math.min(top, limit);
  const ticks = [];
  for (let value = 0; value <= top + step / 1e6; value += step) ticks.push(value);
  return { top, ticks };
}

/** Round local times to mark on the time axis, with their labels. */
function timeTicks(range, from, to) {
  const clock = d => d.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
  const day = d => d.toLocaleDateString([], { day: "numeric", month: "short" });
  const [unit, every, label] = {
    hour: ["minutes", 10, clock], day: ["hours", 3, clock], week: ["days", 1, d => d.toLocaleDateString([], { weekday: "short", day: "numeric" })],
    month: ["days", 4, day], year: ["months", 1, d => d.toLocaleDateString([], { month: "short" })],
  }[range];
  const d = new Date(from * 1000), ticks = [];
  d.setSeconds(0, 0);
  if (unit === "minutes") d.setMinutes(Math.floor(d.getMinutes() / every) * every);
  else if (unit === "hours") d.setHours(Math.floor(d.getHours() / every) * every, 0);
  else if (unit === "days") d.setHours(0, 0);
  else { d.setDate(1); d.setHours(0, 0); }
  while (d.getTime() / 1000 <= to) {
    if (d.getTime() / 1000 >= from) ticks.push([d.getTime() / 1000, label(d)]);
    if (unit === "minutes") d.setMinutes(d.getMinutes() + every);
    else if (unit === "hours") d.setHours(d.getHours() + every);
    else if (unit === "days") d.setDate(d.getDate() + every);
    else d.setMonth(d.getMonth() + every);
  }
  return ticks;
}

/** The time a point covers: "Tue 18 Nov, 14:05 – 14:10". */
function spanText(at, step) {
  const from = new Date(at * 1000), to = new Date((at + step) * 1000), date = { weekday: "short", day: "numeric", month: "short" };
  if (step >= 86400) return from.toLocaleDateString([], { ...date, year: "numeric" });
  const clock = { hour: "2-digit", minute: "2-digit", ...(step < 60 ? { second: "2-digit" } : {}) };
  return `${from.toLocaleDateString([], date)}, ${from.toLocaleTimeString([], clock)} – ${to.toLocaleTimeString([], clock)}`;
}
