// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The room's Map tab (#/rooms/<id>/map): where everyone is, which way they face, and where they have been in the last few
// minutes. room.js refreshes the people once a second and calls draw; only the trails are fetched here. Positions are
// metres, x east and y north. A region's room knows its corner and size, a parcel's room its shape (the room's metadata,
// written by the OpenSim module: os-webrtc-sas SasParcelMaps); other rooms are scaled to the people in them. The Recorded
// view draws the same map from what replay.js says about a time in the past.

import { $, escapeHtml, poll, report, request, setHtml } from "./lib.js";
import { statusText, shownUrl } from "./sources.js";
import * as replay from "./replay.js";
import { busiest, cellFor, describeSquare, drawHeat, heatKey, heatOf, squareAt } from "./heat.js";

const JUMP = 50;          // metres between two points a trail does not join up: a teleport
const FADES = 5;          // steps a trail fades in
const SMALLEST_VIEW = 20; // metres
const MARGIN = { left: 38, right: 16, top: 10, bottom: 22 };
const maxSize = () => Math.min(720, Math.max(320, innerHeight * .75)); // px: all of it in view at once

const map = {
  room: null,
  details: null,
  talking: new Set(),
  at: null,              // the server's time of the newest trail points
  keep: 300_000,         // ms
  trails: new Map(),     // participant id → [[when, x, y, z], …]
  selected: null,        // participant id
  sources: [],           // the room's audio sources
  source: null,          // the id of the one chosen
  moving: null,          // which side of it the next press on the map places: "left", "right" or "both"
  recorded: false,       // the past, not now
  bounds: null,          // { extent, region, box } of the recorded period
  heat: null,            // what heat.js made of it
  toRoom: null,          // turns a point of the SVG into a place in the room
  pointed: null,         // the last place pointed at
};
let asked = 0;

export function show(roomId) {
  Object.assign(map, { room: roomId, details: null, at: null, trails: new Map(), selected: null, sources: [], source: null, moving: null });
  setRecorded(false);
  asked++;
  for (const id of ["mapGround", "mapSources", "mapPeople", "mapPerson", "mapSource", "mapKey", "mapOff"]) setHtml($(id), "");
  const stop = poll(1000, loadTrails), stopSources = poll(1000, loadSources);
  return () => { stop(); stopSources(); replay.close(); map.room = null; };
}

function setRecorded(recorded) {
  map.recorded = recorded;
  map.moving = null;
  map.bounds = map.heat = map.pointed = null;
  $("mapLive").setAttribute("aria-pressed", !recorded);
  $("mapRecorded").setAttribute("aria-pressed", recorded);
  $("replay").hidden = !recorded;
  if (recorded) replay.open(map.room, render);
  else { replay.close(); $("replayWho").hidden = true; }
  render();
}

export function draw(details, talking) {
  map.details = details;
  map.talking = talking;
  render();
}

async function loadTrails() {
  if (map.recorded || (map.details && !map.details.spatial)) return;
  const request_ = ++asked, room = map.room;
  let reply;
  try {
    reply = await request("GET", `/api/admin/rooms/${encodeURIComponent(room)}/trails${map.at === null ? "" : `?after=${map.at}`}`);
  } catch { return; }
  if (request_ !== asked || room !== map.room) return;
  if (map.at !== null && reply.at < map.at) { map.at = null; map.trails.clear(); return; } // the server's clock went back: start again
  map.at = reply.at;
  map.keep = reply.keepSeconds * 1000;
  const trails = new Map();
  for (const { id, points } of reply.participants) {
    trails.set(id, [...(map.trails.get(id) ?? []), ...points].filter(p => p[0] >= reply.at - map.keep));
  }
  map.trails = trails;
}

let askedSources = 0;

async function loadSources() {
  if (map.recorded || !map.details?.spatial) return; // recordings have people only
  const request_ = ++askedSources, room = map.room;
  let sources;
  try { sources = await request("GET", `/api/rooms/${encodeURIComponent(room)}/sources`); } catch { return; }
  if (request_ !== askedSources || room !== map.room) return;
  map.sources = sources;
  render();
}

// ---------------------------------------------------------------------------------------------- what is on the map

/** The region from the room's metadata, or null. Metadata is whatever the API's user wrote. */
export function regionOf(details) {
  const r = details.metadata?.region;
  const region = { x: Number(r?.x), y: Number(r?.y), sizeX: Number(r?.sizeX), sizeY: Number(r?.sizeY) };
  return r && Object.values(region).every(Number.isFinite) && region.sizeX > 0 && region.sizeY > 0 ? region : null;
}

/** Ground on the parcel grid: tells whether the cell (x, y), counted from the south-west corner, is in it. */
function cellsOf(shape) {
  const width = Number(shape?.width), height = Number(shape?.height), cell = Number(shape?.cell);
  if (!Number.isInteger(width) || !Number.isInteger(height) || !(width > 0 && height > 0 && cell > 0) || width * height > 1 << 20) return null;
  let bits;
  try { bits = atob(shape.bitmap); } catch { return null; }
  const has = (x, y) => {
    const k = y * width + x;
    return x >= 0 && y >= 0 && x < width && y < height && (bits.charCodeAt(k >> 3) >> (k & 7) & 1) === 1;
  };
  return { width, height, cell, has };
}

/** The smallest box around some points [when, x, y, …]; null if there are none (in the region). */
function boxOf(region, points) {
  let [left, bottom, right, top] = [Infinity, Infinity, -Infinity, -Infinity];
  for (const [, x, y] of points) {
    if (!inside(region, { x, y })) continue;
    left = Math.min(left, x); right = Math.max(right, x);
    bottom = Math.min(bottom, y); top = Math.max(top, y);
  }
  return left <= right ? { left, bottom, right, top } : null;
}

/** The part of the world to show, in room coordinates. */
function viewOf(region, box) {
  if (region && !$("mapZoom").checked) return { x: region.x, y: region.y, width: region.sizeX, height: region.sizeY };
  if (!box) return region ? { x: region.x, y: region.y, width: region.sizeX, height: region.sizeY }
    : { x: -SMALLEST_VIEW / 2, y: -SMALLEST_VIEW / 2, width: SMALLEST_VIEW, height: SMALLEST_VIEW };
  const { left, bottom, right, top } = box;
  // Square, with room around the edge, and in steps: so that it does not slide about with every footstep.
  const size = Math.max(SMALLEST_VIEW, Math.ceil(Math.max(right - left, top - bottom) * 1.25 / 10) * 10 + 10);
  const start = (from, to) => Math.round((from + to - size) / 2 / 5) * 5;
  return { x: start(left, right), y: start(bottom, top), width: size, height: size };
}

const inside = (region, p) => !region ||
  (p.x >= region.x && p.y >= region.y && p.x <= region.x + region.sizeX && p.y <= region.y + region.sizeY);

/** Who is where now, in the form replay.js gives the past. */
function liveScene() {
  const people = map.details.participants.filter(p => p.position).map(p => ({
    ...p, facing: facingOf(p), talking: map.talking.has(p.id), trail: map.trails.get(p.id) ?? [],
  }));
  return { people, now: map.at ?? 0, keep: map.keep, jump: JUMP, extent: null };
}

// ---------------------------------------------------------------------------------------------- drawing

function render() {
  const d = map.details;
  if (!d || map.room === null) return;
  $("mapNone").hidden = d.spatial;
  $("mapBody").hidden = !d.spatial;
  if (!d.spatial) return;

  const region = regionOf(d);
  $("mapZoomLabel").hidden = !region;
  const scene = (map.recorded ? replay.scene() : liveScene()) ?? { people: [], now: 0, keep: 1, jump: JUMP, extent: [] };
  const people = scene.people.filter(p => inside(region, p.position))
    .map(p => ({ ...p, trail: p.trail.filter(([, x, y]) => inside(region, { x, y })) }));
  const sources = scene.extent ? [] : map.sources;
  // Without a region the map is as large as what is on it.
  const places = region ? [] : sources.flatMap(s => [s.position, s.rightPosition]).filter(Boolean).map(p => [0, p.x, p.y]);
  const view = viewOf(region, !scene.extent ? boxOf(region, [...people.flatMap(p => [[0, p.position.x, p.position.y], ...p.trail]), ...places]) : recordedBox(region, scene.extent));

  const room = $("mapPlot").clientWidth - MARGIN.left - MARGIN.right;
  if (room <= 0) return;
  const scale = Math.min(room, maxSize()) / Math.max(view.width, view.height);
  const width = view.width * scale, height = view.height * scale;
  const px = x => +(MARGIN.left + (x - view.x) * scale).toFixed(1), py = y => +(MARGIN.top + height - (y - view.y) * scale).toFixed(1);
  $("map").setAttribute("width", width + MARGIN.left + MARGIN.right);
  $("map").setAttribute("height", height + MARGIN.top + MARGIN.bottom);

  const frame = { left: MARGIN.left, top: MARGIN.top, right: MARGIN.left + width, bottom: MARGIN.top + height };
  // Playback draws many times a second: the ground only when it has changed.
  const { parcel, voiceOff } = d.metadata ?? {}, looks = JSON.stringify([view, scale, region, parcel, voiceOff]);
  if ($("mapGround").looks !== looks || !$("mapGround").firstChild) {
    $("mapGround").looks = looks;
    setHtml($("mapGround"), ground({ view, region, parcel: region && cellsOf(parcel), voiceOff: region && cellsOf(voiceOff), px, py, frame }));
  }

  map.toRoom = (x, y) => ({ x: view.x + (x - MARGIN.left) / scale, y: view.y + (MARGIN.top + height - y) / scale });
  $("map").classList.toggle("with-heat", !!scene.heat);
  $("heatBusiest").hidden = !scene.heat;
  if (!sources.some(s => s.id === map.source)) map.source = map.moving = null;
  $("map").classList.toggle("placing", map.moving !== null);
  const onSource = document.activeElement?.closest?.("#mapSources [data-source]")?.dataset.source;
  setHtml($("mapSources"), drawSources(sources, region, px, py));
  if (onSource && !$("mapSources").contains(document.activeElement)) $("mapSources").querySelector(`[data-source="${CSS.escape(onSource)}"]`)?.focus();
  setHtml($("mapSource"), describeSource(sources.find(s => s.id === map.source), region));
  if (scene.heat) return renderHeat(scene, region, view, px, py, parcel, voiceOff);

  if (!people.some(p => p.id === map.selected)) map.selected = null;
  const focused = document.activeElement?.closest?.("#mapPeople [data-person]")?.dataset.person;
  setHtml($("mapPeople"), `<g clip-path="url(#mapClip)">${people.map(p => trail(p, scene, px, py)).join("")}</g>${dots(people, px, py, frame, sourceSpace(sources, region, px, py))}`);
  if (focused && !$("mapPeople").contains(document.activeElement)) $("mapPeople").querySelector(`[data-person="${CSS.escape(focused)}"]`)?.focus();

  const key = [map.recorded ? "Hollow: has left."
    : `Trails: the last ${Math.round(map.keep / 60000)} minutes. Ringed: talking. The line from a dot is the way that person faces.`];
  if (sources.length) key.push("Diamonds: audio sources.");
  if (region && parcel) key.push("Shaded: this room's parcel.");
  if (region && voiceOff) key.push("Striped: no voice.");
  setHtml($("mapKey"), key.join(" "));
  setHtml($("mapPerson"), describe(people.find(p => p.id === map.selected), region, people.length > 0));

  const names = list => escapeHtml(list.map(p => p.displayName).join(", "));
  const unplaced = map.recorded ? [] : d.participants.filter(p => !p.position), outside = scene.people.filter(p => !inside(region, p.position));
  setHtml($("mapOff"), [
    !map.recorded && d.participants.length === 0 ? "Nobody here." : "",
    unplaced.length ? `Without a position: ${names(unplaced)}.` : "",
    outside.length ? `Outside the region: ${names(outside)}.` : "",
  ].filter(Boolean).join(" "));
}

function renderHeat(scene, region, view, px, py, parcel, voiceOff) {
  const cell = cellFor(view), origin = region ?? { x: 0, y: 0 }, of = JSON.stringify([region, cell]);
  if (map.heat?.extent !== scene.extent || map.heat.of !== of) {
    map.heat = { extent: scene.extent, of, result: heatOf(scene.heat, cell, origin, p => inside(region, p)) };
  }
  const heat = map.heat.result;
  setHtml($("mapPeople"), drawHeat(heat, px, py));
  const key = [heatKey(heat)];
  if (region && parcel) key.push("Outlined: this room's parcel.");
  if (region && voiceOff) key.push("Striped: no voice.");
  setHtml($("mapKey"), key.join(" "));
  setHtml($("heatBusiest").querySelector("tbody"), busiest(heat, origin));
  setHtml($("mapOff"), heat.outside.length ? `Outside the region: ${escapeHtml(heat.outside.join(", "))}.` : "");
  describePointed();
}

function describePointed() {
  if (!map.heat || !$("map").classList.contains("with-heat")) return;
  const heat = map.heat.result;
  setHtml($("mapPerson"), describeSquare(heat, map.pointed && squareAt(heat, map.pointed.x, map.pointed.y), heat.origin));
}

function recordedBox(region, extent) {
  const of = JSON.stringify(region);
  if (map.bounds?.extent !== extent || map.bounds.region !== of) map.bounds = { extent, region: of, box: boxOf(region, extent) };
  return map.bounds.box;
}

function ground({ view, region, parcel, voiceOff, px, py, frame }) {
  const origin = region ?? { x: 0, y: 0 };
  // Regions are multiples of 256 m, so theirs goes in powers of two: 64 m for a 256 m region, 128 m for one of 512 m.
  const size = Math.max(view.width, view.height);
  const step = region ? 2 ** Math.max(0, Math.ceil(Math.log2(size / 6)))
    : [1, 2, 5, 10, 20, 50, 100, 200, 500, 1000, 2000, 5000].find(s => size / s <= 8) ?? size / 5;
  let grid = "", labels = "";
  // Numbered from the region's corner, as viewers show positions.
  for (let x = Math.ceil((view.x - origin.x) / step) * step; x <= view.x - origin.x + view.width; x += step) {
    const at = px(origin.x + x);
    grid += `M${at} ${frame.top}V${frame.bottom}`;
    labels += `<text x="${at}" y="${frame.bottom + 15}" text-anchor="middle">${+x.toFixed(2)}</text>`;
  }
  for (let y = Math.ceil((view.y - origin.y) / step) * step; y <= view.y - origin.y + view.height; y += step) {
    const at = py(origin.y + y);
    grid += `M${frame.left} ${at}H${frame.right}`;
    labels += `<text x="${frame.left - 6}" y="${at + 4}" text-anchor="end">${+y.toFixed(2)}</text>`;
  }
  const w = frame.right - frame.left, h = frame.bottom - frame.top;
  return `
    <defs>
      <clipPath id="mapClip"><rect x="${frame.left}" y="${frame.top}" width="${w}" height="${h}"/></clipPath>
      <pattern id="mapHatch" width="8" height="8" patternUnits="userSpaceOnUse" patternTransform="rotate(45)"><path d="M0 0V8"/></pattern>
    </defs>
    <path class="grid" d="${grid}"/>
    <g clip-path="url(#mapClip)">
      ${parcel ? `<path class="parcel" d="${fill(parcel, region, px, py)}"/><path class="parcel-edge" d="${edge(parcel, region, px, py)}"/>` : ""}
      ${voiceOff ? `<path class="voice-off" d="${fill(voiceOff, region, px, py)}"/>` : ""}
    </g>
    <rect class="frame" x="${frame.left}" y="${frame.top}" width="${w}" height="${h}"/>${labels}`;
}

/** The cells as rectangles, one for each run along a row. */
function fill({ width, height, cell, has }, region, px, py) {
  let d = "";
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      if (!has(x, y)) continue;
      const from = x;
      while (has(x + 1, y)) x++;
      d += `M${px(region.x + from * cell)} ${py(region.y + y * cell)}H${px(region.x + (x + 1) * cell)}V${py(region.y + (y + 1) * cell)}H${px(region.x + from * cell)}Z`;
    }
  }
  return d;
}

/** The sides where a cell meets one that is not in the shape. */
function edge({ width, height, cell, has }, region, px, py) {
  let d = "";
  for (let y = 0; y < height; y++) {
    for (let x = 0; x < width; x++) {
      if (!has(x, y)) continue;
      const left = px(region.x + x * cell), right = px(region.x + (x + 1) * cell), bottom = py(region.y + y * cell), top = py(region.y + (y + 1) * cell);
      if (!has(x - 1, y)) d += `M${left} ${bottom}V${top}`;
      if (!has(x + 1, y)) d += `M${right} ${bottom}V${top}`;
      if (!has(x, y - 1)) d += `M${left} ${bottom}H${right}`;
      if (!has(x, y + 1)) d += `M${left} ${top}H${right}`;
    }
  }
  return d;
}

const emphasis = p => map.selected === null ? "" : p.id === map.selected ? " selected" : " other";

/** The way someone came, the older the fainter, up to where they are now. */
function trail(p, { now, keep, jump }, px, py) {
  const points = [...p.trail, [p.gone ? p.trail.at(-1)?.[0] ?? now : now, p.position.x, p.position.y, p.position.z]];
  const steps = Array(FADES).fill("");
  let last = -1;
  for (let i = 1; i < points.length; i++) {
    const [, x0, y0] = points[i - 1], [when, x, y] = points[i];
    const distance = Math.hypot(x - x0, y - y0);
    if (distance === 0) continue;
    if (distance > jump) { last = -1; continue; }
    const age = (now - when) / keep;
    const step = Math.max(0, Math.min(FADES - 1, Math.floor((1 - age) * FADES)));
    steps[step] += `${step === last ? "" : `M${px(x0)} ${py(y0)}`}L${px(x)} ${py(y)}`;
    last = step;
  }
  return `<g class="trail${emphasis(p)}">${steps.map((d, i) => d && `<path d="${d}" opacity="${((i + 1) / FADES).toFixed(1)}"/>`).join("")}</g>`;
}

/** Degrees anticlockwise from east, as on the Participants tab; null when not known. */
function facingOf(p) {
  const q = p.listenerOrientation ?? p.orientation;
  return q ? 2 * Math.atan2(q.z, q.w) : null;
}

function dots(people, px, py, frame, others) {
  const taken = [...others, ...people.map(p => ({ left: px(p.position.x) - 6, right: px(p.position.x) + 6, top: py(p.position.y) - 6, bottom: py(p.position.y) + 6 }))];
  const first = p => p.id === map.selected ? 0 : p.talking ? 1 : 2; // who gets a label when there is not room for all
  const labels = new Map();
  for (const p of [...people].sort((a, b) => first(a) - first(b))) {
    const name = p.displayName.length > 24 ? `${p.displayName.slice(0, 23)}…` : p.displayName;
    const x = px(p.position.x), y = py(p.position.y), w = name.length * 6.6 + 4;
    const places = [[x + 11, y + 4], [x - 11 - w, y + 4], [x - w / 2, y - 12], [x - w / 2, y + 20]];
    const at = places.find(([lx, ly]) => lx >= frame.left && lx + w <= frame.right && ly - 10 >= frame.top && ly + 3 <= frame.bottom &&
      !taken.some(t => lx < t.right && lx + w > t.left && ly - 10 < t.bottom && ly + 3 > t.top)) ?? (first(p) === 0 ? places[0] : null);
    if (!at) continue;
    taken.push({ left: at[0], right: at[0] + w, top: at[1] - 10, bottom: at[1] + 3 });
    labels.set(p.id, `<text x="${at[0].toFixed(1)}" y="${at[1].toFixed(1)}">${escapeHtml(name)}</text>`);
  }
  return people.map(p => {
    const x = px(p.position.x), y = py(p.position.y), { facing, talking } = p;
    return `<g class="person${talking ? " talking" : ""}${p.gone ? " gone" : ""}${emphasis(p)}" data-person="${escapeHtml(p.id)}" role="button" tabindex="0"
      aria-pressed="${p.id === map.selected}" aria-label="${escapeHtml(p.displayName)}${talking ? ", talking" : ""}${p.gone ? ", left" : ""}">
      <circle class="hit" cx="${x}" cy="${y}" r="14"/>
      ${facing === null ? "" : `<path class="facing" d="M${x} ${y}l${(13 * Math.cos(facing)).toFixed(1)} ${(-13 * Math.sin(facing)).toFixed(1)}"/>`}
      ${talking ? `<circle class="ring" cx="${x}" cy="${y}" r="9"/>` : ""}
      <circle class="dot" cx="${x}" cy="${y}" r="5"/>${labels.get(p.id) ?? ""}</g>`;
  }).join("");
}

/** Diamonds; a stereo source's two sides are joined. Those outside the region are left out, as people are. */
function drawSources(sources, region, px, py) {
  return sources.map(s => {
    const sides = [s.position, s.rightPosition].filter(p => p && inside(region, p)).map(p => [px(p.x), py(p.y)]);
    if (!sides.length) return "";
    // The way each side faces, unless it sounds the same all round (null: east; stereo sides turned in by toeIn);
    // straight up or down shows no line.
    const facing = side => {
      const d = s.direction ?? { x: 1, y: 0 }, turn = s.rightPosition ? (side ? 1 : -1) * (s.toeIn ?? 0) * Math.PI / 180 : 0;
      const dx = d.x * Math.cos(turn) - d.y * Math.sin(turn), dy = d.x * Math.sin(turn) + d.y * Math.cos(turn), p0 = s.position;
      const ex = px(p0.x + dx) - px(p0.x), ey = py(p0.y + dy) - py(p0.y), length = Math.hypot(ex, ey);
      return s.shape === "everywhere" || length < 1e-6 ? null : [ex * 20 / length, ey * 20 / length];
    };
    const name = sourceLabel(s), [[x, y]] = sides;
    return `<g class="source ${s.status === "playing" ? "" : " quiet"}${s.id === map.source ? " selected" : ""}" data-source="${s.id}" role="button" tabindex="0"
      aria-pressed="${s.id === map.source}" aria-label="Audio source ${escapeHtml(s.name)}, ${escapeHtml(statusText(s))}">
      ${sides.length === 2 ? `<path class="join" d="M${sides[0]}L${sides[1]}"/>` : ""}
      ${sides.map(([sx, sy], i) => {
        const face = facing(sides.length === 2 ? i : s.rightPosition && !inside(region, s.position) ? 1 : 0);
        return face ? `<path class="face" d="M${sx} ${sy}l${face[0].toFixed(1)} ${face[1].toFixed(1)}"/>` : "";
      }).join("")}
      ${sides.map(([sx, sy], i) => `<circle class="hit" cx="${sx}" cy="${sy}" r="14"/><path class="mark" d="M${sx} ${sy - 9}l9 9l-9 9l-9 -9Z"/>${
        s.rightPosition ? `<text class="side" x="${sx}" y="${sy + 21}" text-anchor="middle">${sides.length === 2 && i || !inside(region, s.position) ? "R" : "L"}</text>` : ""}`).join("")}
      <text x="${x + 13}" y="${y + 4}">${escapeHtml(name)}</text></g>`;
  }).join("");
}

const sourceLabel = s => s.name.length > 24 ? `${s.name.slice(0, 23)}…` : s.name;

/** Where the sources' marks and names are, for the people's names to keep clear of. */
function sourceSpace(sources, region, px, py) {
  return sources.flatMap(s => [s.position, s.rightPosition].filter(p => p && inside(region, p)).map((p, i) => {
    const x = px(p.x), y = py(p.y);
    return { left: x - 9, right: x + (i ? 9 : 13 + sourceLabel(s).length * 6.6), top: y - 9, bottom: y + (s.rightPosition ? 22 : 9) };
  }));
}

function describeSource(s, region) {
  if (!s) return "";
  const at = p => `${(p.x - (region?.x ?? 0)).toFixed(1)}, ${(p.y - (region?.y ?? 0)).toFixed(1)}, height ${p.z.toFixed(1)} m`;
  const move = (side, label) => ` <button class="small" type="button" data-move="${side}" aria-pressed="${map.moving === side}">${label}</button>`;
  return `<strong>${escapeHtml(s.name)}</strong> <span class="id">${escapeHtml(shownUrl(s.url))}</span> ${escapeHtml(statusText(s))}, volume ${s.volume}, at ` +
    (s.rightPosition ? `${at(s.position)} (left) and ${at(s.rightPosition)} (right)` + move("left", "Move left") + move("right", "Move right") + move("both", "Move both")
      : at(s.position) + move("left", "Move")) +
    (map.moving ? ` <span class="hint">Press on the map where it should be, or Esc to leave it.</span>` : "");
}

/** Puts the chosen source where the map was pressed, at the height it had. */
async function place({ x, y }) {
  const s = map.sources.find(o => o.id === map.source), side = map.moving, room = map.room;
  map.moving = null;
  if (!s) return render();
  const body = { id: s.id };
  if (side !== "right") body.position = { x, y, z: s.position.z };
  if (side === "right") body.rightPosition = { x, y, z: s.rightPosition.z };
  if (side === "both") body.rightPosition = { x: x + s.rightPosition.x - s.position.x, y: y + s.rightPosition.y - s.position.y, z: s.rightPosition.z };
  render();
  try { await request("POST", `/api/rooms/${encodeURIComponent(room)}/sources/positions`, { sources: [body] }); }
  catch (e) { report(e); }
  if (room === map.room) loadSources();
}

function describe(p, region, any) {
  if (!p) return any ? `<span class="hint">Choose a dot to see who it is and to follow their trail.</span>` : "";
  const at = p.position, { facing } = p, degrees = facing === null ? null : (Math.round(facing * 180 / Math.PI) % 360 + 360) % 360;
  return `<strong>${escapeHtml(p.displayName)}</strong>${p.externalId ? ` <span class="id">${escapeHtml(p.externalId)}</span>` : ""}
    at ${(at.x - (region?.x ?? 0)).toFixed(1)}, ${(at.y - (region?.y ?? 0)).toFixed(1)}, height ${at.z.toFixed(1)} m` +
    `${degrees === null ? "" : `, facing ${degrees}° from east`}${p.gone ? ", then left" : p.muted ? ", muted" : p.talking ? ", talking" : ""}`;
}

// ---------------------------------------------------------------------------------------------- wiring

function choose(event) {
  if (map.moving && event.type === "pointerdown") {
    const box = $("map").getBoundingClientRect(), to = map.toRoom(event.clientX - box.left, event.clientY - box.top);
    if (inside(regionOf(map.details), to)) place(to);
    return;
  }
  // A source may be where someone stands: a press chooses both.
  const under = event.type === "pointerdown" ? document.elementsFromPoint(event.clientX, event.clientY) : [event.target];
  const source = under.map(e => e.closest("#map [data-source]")).find(Boolean)?.dataset.source ?? null;
  map.source = source === map.source ? null : source;
  const person = under.map(e => e.closest("#map [data-person]")).find(Boolean)?.dataset.person ?? null;
  map.selected = person === map.selected ? null : person;
  render();
}

$("map").onpointerdown = choose; // not click: the dots may be drawn again before the button comes up
$("map").onpointermove = event => {
  if (!map.toRoom) return;
  const box = $("map").getBoundingClientRect();
  map.pointed = map.toRoom(event.clientX - box.left, event.clientY - box.top);
  describePointed();
};
$("map").onkeydown = event => {
  if (event.key === "Enter" || event.key === " ") { event.preventDefault(); choose(event); }
  else if (event.key === "Escape") {
    if (map.moving) map.moving = null; else map.selected = map.source = null;
    render();
  }
};
$("mapSource").onclick = event => {
  const side = event.target.closest("[data-move]")?.dataset.move;
  if (!side) return;
  map.moving = side === map.moving ? null : side;
  render();
  $("mapSource").querySelector(`[data-move="${side}"]`)?.focus();
};
$("mapSource").onkeydown = event => { if (event.key === "Escape") { map.moving = null; render(); } };
$("mapZoom").onchange = render;
$("mapLive").onclick = () => { if (map.recorded) { setRecorded(false); loadTrails(); } };
$("mapRecorded").onclick = () => { if (!map.recorded) setRecorded(true); };
new ResizeObserver(() => render()).observe($("mapPlot"));
