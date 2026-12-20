// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The map's heat map: how long people spent in each place, over the Recorded view's period (replay.js) and for the people
// chosen there. Worked out here, from the paths the page has anyway; map.js puts it on the map.

import { escapeHtml } from "./lib.js";

const MAX_CELLS = 64; // along a side
const CLASSES = 5;    // colours (admin.css .heat-1 …)
const BUSIEST = 10;
const STEPS = [1, 2, 5, 10, 20, 30, 60, 120, 300, 600, 1200, 1800, 3600, 7200, 10800, 21600, 43200, 86400, 172800, 432000, 864000, 1728000]; // seconds

/** Metres along the side of a square: 4, a region's parcel squares, for a whole 256 m region. */
export const cellFor = view => { let cell = 1; while (Math.max(view.width, view.height) / cell > MAX_CELLS) cell *= 2; return cell; };

/**
 * stays: [{ key, name, left (ms), points: [[when, x, y, z], …] }]; somebody is where their last point was until the next.
 * Returns the squares with any time spent in them, by "column,row" from the origin, and who was never in the region.
 */
export function heatOf({ stays, from, to, spacing, jump }, cell, origin, inside) {
  const cells = new Map(), within = new Set(), names = new Map();
  for (const { key, name, left, points } of stays) {
    names.set(key, name);
    const add = (x, y, ms) => {
      if (!inside({ x, y })) return;
      within.add(key);
      const column = Math.floor((x - origin.x) / cell), row = Math.floor((y - origin.y) / cell), id = `${column},${row}`;
      let found = cells.get(id);
      if (!found) cells.set(id, found = { column, row, ms: 0, people: new Set() });
      found.ms += ms;
      found.people.add(key);
    };
    for (let i = 0; i < points.length; i++) {
      const [when, x, y] = points[i], next = points[i + 1];
      const ms = Math.min(next ? next[0] : left, to) - Math.max(when, from);
      if (ms <= 0) continue;
      const distance = next ? Math.hypot(next[1] - x, next[2] - y) : 0;
      if (!next || next[0] - when > 2500 + spacing * 2000 || distance > jump) { add(x, y, ms); continue; }
      const parts = Math.max(1, Math.ceil(distance / (cell / 2))); // walking: spread along the way
      for (let part = 0; part < parts; part++) {
        const along = (part + .5) / parts;
        add(x + (next[1] - x) * along, y + (next[2] - y) * along, ms / parts);
      }
    }
  }
  const longest = Math.max(0, ...[...cells.values()].map(c => c.ms)) / 1000;
  return { cells, cell, origin, limits: limitsFor(longest), outside: [...names].filter(([key]) => !within.has(key)).map(([, name]) => name) };
}

/** Where each colour but the first begins, in seconds: each about four times the one before, since a few places get most of the time. */
function limitsFor(longest) {
  const limits = [];
  for (let below = longest / 2; limits.length < CLASSES - 1; below = limits[0] / 4) {
    const limit = STEPS.findLast(s => s <= below);
    if (!limit) break;
    limits.unshift(limit);
  }
  return limits;
}

const classOf = (heat, ms) => 1 + CLASSES - 1 - heat.limits.length + heat.limits.filter(l => ms >= l * 1000).length;

export function drawHeat(heat, px, py) {
  const paths = Array(CLASSES + 1).fill("");
  for (const { column, row, ms } of heat.cells.values()) {
    const x = heat.origin.x + column * heat.cell, y = heat.origin.y + row * heat.cell;
    paths[classOf(heat, ms)] += `M${px(x)} ${py(y)}H${px(x + heat.cell)}V${py(y + heat.cell)}H${px(x)}Z`;
  }
  return `<g class="heat" clip-path="url(#mapClip)">${paths.map((d, i) => d && `<path class="heat-${i}" d="${d}"/>`).join("")}</g>`;
}

export function duration(seconds) {
  if (seconds < 59.5) return `${seconds < 1 ? "under 1" : Math.round(seconds)} s`;
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} min`;
  const hours = Math.floor(minutes / 60);
  if (hours < 24) return `${hours} h${minutes % 60 ? ` ${minutes % 60} min` : ""}`;
  const days = Math.floor(hours / 24);
  return `${days} day${days === 1 ? "" : "s"}${hours % 24 ? ` ${hours % 24} h` : ""}`;
}

export function heatKey({ limits }) {
  if (!limits.length) return "";
  const first = CLASSES - limits.length;
  const labels = [`under ${duration(limits[0])}`, ...limits.map((l, i) => i === limits.length - 1 ? `${duration(l)} or more` : `${duration(l)} to ${duration(limits[i + 1])}`)];
  return `Time spent, everyone's added up: ${labels.map((label, i) => `<span class="heat-label"><svg width="14" height="14" aria-hidden="true"><rect class="heat-${first + i}" width="14" height="14" rx="2"/></svg> ${label}</span>`).join(" ")}.`;
}

/** The square at a place in the room, as "column,row". */
export const squareAt = ({ cell, origin }, x, y) => `${Math.floor((x - origin.x) / cell)},${Math.floor((y - origin.y) / cell)}`;

const placeOf = (heat, c, corner) => `${+(heat.origin.x - corner.x + (c.column + .5) * heat.cell).toFixed(1)}, ${+(heat.origin.y - corner.y + (c.row + .5) * heat.cell).toFixed(1)}`;
const peopleIn = c => `${c.people.size} ${c.people.size === 1 ? "person" : "people"}`;

export function describeSquare(heat, id, corner) {
  if (!heat.cells.size) return "";
  const c = heat.cells.get(id);
  return c ? `Around ${placeOf(heat, c, corner)}: <strong>${duration(c.ms / 1000)}</strong>, ${peopleIn(c)}`
    : `<span class="hint">Point at a square (${heat.cell} × ${heat.cell} m) to see how long was spent there.</span>`;
}

/** The same in numbers: the squares with the most time. */
export function busiest(heat, corner) {
  return [...heat.cells.values()].sort((a, b) => b.ms - a.ms).slice(0, BUSIEST).map(c =>
    `<tr><td class="num">${escapeHtml(placeOf(heat, c, corner))}</td><td class="num">${duration(c.ms / 1000)}</td><td class="num">${c.people.size}</td></tr>`).join("");
}
