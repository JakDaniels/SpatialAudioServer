// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The Acoustics tab of a room's page (room.js).

import { $, escapeHtml, poll, report, request } from "./lib.js";

// The room's acoustic parameters (GET/PATCH /api/rooms/{id}/acoustics, acousticParameters): a row per parameter, built
// from the server's descriptions. A row shows the value in effect; changing it overrides the preset (sliders while
// dragging, a few times a second), ↺ goes back to the preset's (or the dimensions', or the distance curve's).

const ACOUSTIC_GROUPS = {
  dimensions: ["Room dimensions", "With width, depth and height, these give the reflections and reverb instead of the preset."],
  reflections: ["Early reflections", ""],
  reverb: ["Reverb", ""],
  distance: ["Distance and direction", "Overrides of the room's distance curve."],
};
const timers = new Map();   // key → the timer of a change about to be sent
const sending = new Map();  // key → how many changes of it are on their way

let roomId = null;
let shown = null;           // GET /api/rooms/{id}/acoustics
let builtFor = null;        // the room the rows were made for
let asked = 0;              // the latest load; answers to earlier ones are dropped

/** Shows a room's parameters and keeps them up to date (a script in-world may change them). Returns what stops it. */
export function show(id) {
  roomId = id;
  if (builtFor !== id) $("acousticsGroups").innerHTML = $("acousticsNote").textContent = "";
  const stop = poll(5000, load);
  return () => { stop(); roomId = null; };
}

export async function load() {
  const id = roomId, request_ = ++asked;
  let a;
  try { a = await request("GET", `/api/rooms/${encodeURIComponent(id)}/acoustics`); } catch { return; }
  if (id !== roomId || request_ !== asked) return;
  shown = a;
  if (builtFor !== id) buildAcoustics(a);
  showAcoustics(a);
}

const label = key => key.replace(/([A-Z])/g, " $1").replace(/^./, c => c.toUpperCase());

function buildAcoustics(a) {
  builtFor = roomId;
  $("acousticsGroups").innerHTML = Object.entries(ACOUSTIC_GROUPS).map(([group, [title, note]]) => `
    <div class="acoustic-group">
      <h3>${escapeHtml(title)}</h3>${note ? `<p class="hint">${escapeHtml(note)}</p>` : ""}
      ${a.parameters.filter(p => p.group === group).map(acousticRow).join("")}
    </div>`).join("");
}

function acousticRow(p) {
  const unit = p.unit ? ` (${p.unit})` : "";
  const title = `${p.description}${unit}. In-world notecard key: ${p.property}`;
  let control;
  if (p.kind === "number") {
    control = `<input type="range" min="${p.min}" max="${p.sliderMax}" step="${p.step}" data-acoustic="${p.key}">` +
      `<input type="number" min="${p.min}" max="${p.max}" step="${p.step}" data-acoustic="${p.key}">`;
  } else if (p.kind === "list") {
    control = `<input type="text" placeholder="e.g. ${p.maxCount === 2 ? "0.1, 0.6" : "12, 20, 33"}" data-acoustic="${p.key}">`;
  } else {
    control = `<select data-acoustic="${p.key}">${p.choices.map(c => `<option value="${escapeHtml(c)}">${escapeHtml(c)}</option>`).join("")}</select>`;
  }
  return `
    <div class="acoustic-row inherited" data-row="${p.key}" title="${escapeHtml(title)}">
      <label>${escapeHtml(label(p.key))}${escapeHtml(unit)}</label>
      <span class="control">${control}</span>
      <span class="source"></span>
      <button class="small" type="button" data-reset="${p.key}" title="Back to the preset's or default value">↺</button>
    </div>`;
}

const formatList = v => Array.isArray(v) ? v.join(", ") : (v ?? "");

function showAcoustics(a) {
  const values = a.values ?? {};
  const set = a.acousticParameters ?? {};
  const derived = new Set(values.derived ?? []);
  $("acousticsNote").textContent = !a.values
    ? "Values in effect need the acousticmultimixer plugin on the server; changes are still stored."
    : !a.rendered ? "This room's engine is not acoustic: these are stored, but heard only with the acoustic engine."
    : values.reverbRoomLevel != null ? `The room's own reverb level: ${values.reverbRoomLevel} dB.` : "No reverb (outdoors).";
  for (const p of a.parameters) {
    const row = document.querySelector(`[data-row="${p.key}"]`);
    if (!row) continue;
    const overridden = p.key in set;
    const value = overridden ? set[p.key] : values[p.key];
    row.classList.toggle("overridden", overridden);
    row.classList.toggle("inherited", !overridden);
    // Where an unset value comes from: the preset (reflections, reverb), else the server's default or the room's curve.
    const fromPreset = (p.group === "reflections" || p.group === "reverb") && p.key !== "reverbLevel";
    row.querySelector(".source").textContent = overridden ? "set" : derived.has(p.key) ? "from size"
      : value == null || (Array.isArray(value) && value.length === 0 && fromPreset) ? "none" : fromPreset ? "preset" : "default";
    row.querySelector("[data-reset]").disabled = !overridden;
    for (const input of row.querySelectorAll("[data-acoustic]")) {
      if (input === document.activeElement || timers.has(p.key) || sending.has(p.key)) continue;
      input.value = p.kind === "list" ? formatList(value) : (value ?? "");
    }
  }
}

function sendAcoustic(key, value, delay) {
  const id = roomId; // the page may have moved on before it is sent
  clearTimeout(timers.get(key));
  timers.set(key, setTimeout(async () => {
    timers.delete(key);
    sending.set(key, (sending.get(key) ?? 0) + 1);
    try {
      await request("PATCH", `/api/rooms/${id}`, { acousticParameters: { [key]: value } });
    } catch (e) { report(e); }
    if (sending.get(key) === 1) sending.delete(key); else sending.set(key, sending.get(key) - 1);
    if (id === roomId) load();
  }, delay));
}

function acousticValue(p, input) {
  if (p.kind === "number") return input.value === "" ? null : Number(input.value);
  if (p.kind === "list") return input.value.trim() === "" ? null : input.value;
  return input.value;
}

$("acousticsGroups").addEventListener("input", event => {
  const input = event.target.closest("[data-acoustic]");
  const p = input && shown?.parameters.find(x => x.key === input.dataset.acoustic);
  if (!p || p.kind !== "number") return;
  // Keep the slider and the number box together; send while dragging, at most every 200 ms.
  for (const other of input.closest(".acoustic-row").querySelectorAll("[data-acoustic]")) if (other !== input) other.value = input.value;
  sendAcoustic(p.key, acousticValue(p, input), 200);
});

$("acousticsGroups").addEventListener("change", event => {
  const input = event.target.closest("[data-acoustic]");
  const p = input && shown?.parameters.find(x => x.key === input.dataset.acoustic);
  if (p) sendAcoustic(p.key, acousticValue(p, input), 0);
});

$("acousticsGroups").addEventListener("click", event => {
  const reset = event.target.closest("[data-reset]");
  if (reset) sendAcoustic(reset.dataset.reset, null, 0);
});
