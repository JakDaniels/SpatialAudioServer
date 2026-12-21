// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The Sources tab of a room's page (room.js): the files played into the room, and adding one. Places are shown from the
// region's corner, as on the map and in viewers; the API's are the room's own.

import { $, escapeHtml, flash, poll, report, request, setHtml } from "./lib.js";
import { regionOf } from "./map.js";

const STATUS = { // what to say, and how it looks
  playing: ["playing", "connected"], paused: ["paused", ""], waiting: ["waiting for people", ""], starting: ["starting", "connecting"],
  ended: ["ended", ""], fileNotFound: ["file not found", "failed"], failed: ["cannot be played", "failed"], notHeard: ["not heard", "failed"],
  buffering: ["buffering", "connecting"], reconnecting: ["reconnecting", "connecting"], refused: ["address refused", "failed"],
};
/** The file list's entry for a web stream is marked data-web (a value could also be a file's name). */
const webChosen = () => $("sourceFile").selectedOptions[0]?.dataset.web === "1";
export const statusText = source => STATUS[source.status]?.[0] ?? source.status;

/** A source's url as shown: a web address without its query (which may hold a key), shortened. */
export function shownUrl(url) {
  if (!/^https?:/i.test(url)) return url;
  const plain = url.replace(/[?#].*$/, "");
  return plain.length > 60 ? `${plain.slice(0, 57)}…` : plain;
}

const tab = { room: null, details: null, sources: null, choices: null, filled: false };
let asked = 0;

export function show(roomId) {
  if (tab.room !== roomId) Object.assign(tab, { room: roomId, sources: null, filled: false });
  tab.details = null;
  setHtml($("sources").tBodies[0], "");
  $("sourcesNote").textContent = "";
  $("addSource").open = false;
  loadChoices();
  const stop = poll(1000, load);
  return () => { stop(); tab.room = null; };
}

/** The room's details, from room.js, once a second. */
export function draw(details) {
  tab.details = details;
  const engine = (details.inUse ?? details).engine;
  $("sourcesNote").textContent = !details.spatial ? "This room is not spatial, so it plays no sources."
    : tab.choices && !tab.choices.enabled ? "Audio sources are turned off on this server (Media:Sources:Enabled)."
    : engine !== "acoustic" ? `This room uses the ${engine} engine. Only the acoustic engine plays sources, so nobody hears these.`
    : tab.sources?.some(s => s.status === "notHeard") ? "This server cannot play sources: its log says what it lacks." : "";
  const people = details.participants.filter(p => p.position);
  if (document.activeElement !== $("sourceAt")) {
    setHtml($("sourceAt"), `<option value="">choose a person…</option>` +
      people.map(p => `<option value="${p.id}">${escapeHtml(p.displayName)}</option>`).join(""));
  }
  if (!tab.filled) {
    tab.filled = true;
    const region = regionOf(details);
    fill($("sourcePlace"), region ? { x: region.sizeX / 2, y: region.sizeY / 2, z: 25 } : { x: 0, y: 0, z: 0 });
  }
  render();
}

async function load() {
  const room = tab.room, request_ = ++asked;
  let sources;
  try { sources = await request("GET", `/api/rooms/${encodeURIComponent(room)}/sources`); } catch { return; }
  if (room !== tab.room || request_ !== asked) return;
  tab.sources = sources;
  render();
}

async function loadChoices() {
  try { tab.choices = await request("GET", "/api/admin/source-files"); } catch { return; }
  const { files, folder, maxPerRoom, maxTotal, streams } = tab.choices, was = $("sourceFile").value;
  $("sourceFile").innerHTML = files.map(f => `<option>${escapeHtml(f)}</option>`).join("") +
    (streams ? `<option value="(web)" data-web="1">A web stream (address)…</option>` : "");
  if (files.includes(was) || (streams && was === "(web)")) $("sourceFile").value = was;
  $("sourceFolder").textContent = (files.length ? "" : "There are no files to play yet. ") +
    `Put WAV, Ogg, FLAC or MP3 files in ${folder} on the server.` +
    (streams ? " Web streams: an http or https address of a stream or playlist (.m3u, .pls) on the internet." : "") +
    ` At most ${maxPerRoom} sources in a room, and ${maxTotal} on this server.`;
  showUrl();
}

// ---------------------------------------------------------------------------------------------- places

const corner = () => (tab.details && regionOf(tab.details)) ?? { x: 0, y: 0 };
const round = v => +v.toFixed(2);
const shown = p => ({ x: round(p.x - corner().x), y: round(p.y - corner().y), z: round(p.z) });
const stored = p => ({ x: p.x + corner().x, y: p.y + corner().y, z: p.z });

function fill(place, { x, y, z }) {
  [x, y, z].forEach((v, i) => { place.querySelectorAll("input")[i].value = round(v); });
}

/** What is typed in, or null if a number is missing. */
function read(place) {
  const [x, y, z] = [...place.querySelectorAll("input")].map(i => i.value === "" ? NaN : Number(i.value));
  return [x, y, z].every(Number.isFinite) ? { x, y, z } : null;
}

// ---------------------------------------------------------------------------------------------- direction

/** A compass bearing (0 north, 90 east) from a direction in room axes (x east, y north); null means east. */
const bearing = d => d ? round(((Math.atan2(d.x, d.y) * 180 / Math.PI) + 360) % 360) : 90;
const facing = b => ({ x: round(Math.sin(b * Math.PI / 180)), y: round(Math.cos(b * Math.PI / 180)), z: 0 });
const SHAPES = ["everywhere", "speaker", "tight-speaker", "horn", "custom"];

/** A custom shape's four numbers from a prompt: inner and outer angles, the level outside, the low-pass outside (Hz). */
function askCone(name, cone) {
  const was = cone ? `${cone.inner} ${cone.outer} ${cone.outerGain} ${cone.outerCutoff}` : "90 220 0.3 3000";
  const typed = prompt(`${name}'s shape: the inner angle (full level), the outer angle (degrees, up to 360), the level outside it ` +
    `(0 to 1) and the low-pass outside it (Hz; 20000 for none)`, was)?.trim();
  if (!typed) return null;
  const [inner, outer, outerGain, outerCutoff] = typed.split(/[\s,]+/).map(Number);
  if (![inner, outer, outerGain, outerCutoff].every(Number.isFinite)) { alert("That needs four numbers."); return null; }
  return { inner, outer, outerGain, outerCutoff };
}

// ---------------------------------------------------------------------------------------------- the list

function render() {
  if (!tab.sources || !tab.details) return;
  const table = $("sources"), focused = table.contains(document.activeElement) ? document.activeElement : null;
  if (focused?.matches("input[type=number], select")) return; // don't fight someone typing or choosing
  setHtml(table.tBodies[0], tab.sources.map(row).join("") || `<tr><td colspan="7" class="hint">No sources in this room.</td></tr>`);
  if (focused && !focused.isConnected) table.querySelector(`[data-focus="${CSS.escape(focused.dataset.focus)}"]`)?.focus();
}

const time = s => `${Math.floor(s / 60)}:${String(Math.floor(s % 60)).padStart(2, "0")}`;

function row(s) {
  const [text, look] = STATUS[s.status] ?? [s.status, ""], name = escapeHtml(s.name);
  const at = s.positionSeconds != null && !["fileNotFound", "failed", "notHeard"].includes(s.status)
    ? `<div class="id">${time(s.positionSeconds)}${s.durationSeconds != null ? ` of ${time(s.durationSeconds)}` : ""}</div>` : "";
  const place = (p, side) => { // side: what the API calls it
    const label = s.rightPosition ? side === "position" ? "left" : "right" : "";
    const values = shown(p);
    return `<div class="place" data-side="${side}">${["x", "y", "z"].map((k, i) =>
      `<input type="number" step="any" value="${values[k]}" data-was="${values[k]}" aria-label="${name}: ${label} ${["east", "north", "height"][i]}" data-focus="${s.id}${side}${k}">`).join("")}${label && ` <span class="hint">${label}</span>`}</div>`;
  };
  const button = (act, label, more = "") => `<button class="small ${more}" type="button" data-act="${act}" data-focus="${s.id}${act}" aria-label="${label} ${name}">${label}</button>`;
  return `
    <tr data-source="${s.id}">
      <td class="who">${name}${s.rightPosition ? `<span class="tag">stereo</span>` : ""}<div class="id">${escapeHtml(shownUrl(s.url))} ${button("url", "Change")}</div>${
        s.owner ? `<div class="hint">Belongs to <span class="id">${escapeHtml(s.owner)}</span>, which may change it again.</div>` : ""}</td>
      <td><span class="badge ${look}">${escapeHtml(text)}</span>${at}</td>
      <td>${place(s.position, "position")}${s.rightPosition ? place(s.rightPosition, "rightPosition") : ""}</td>
      <td>${sound(s, name)}</td>
      <td><input class="gain" type="number" min="0" max="4" step="0.1" value="${s.volume}" data-was="${s.volume}" data-volume data-focus="${s.id}volume" aria-label="Volume of ${name}" title="1 = as recorded"></td>
      <td><input type="checkbox" data-loop data-focus="${s.id}loop" aria-label="Loop ${name}"${s.loop ? " checked" : ""}></td>
      <td>${button("play", s.playing && s.status !== "ended" ? "Pause" : "Play")} ${button("restart", "Restart")} ${button("stereo", s.rightPosition ? "Mono" : "Stereo")} ${button("remove", "Remove", "danger")}</td>
    </tr>`;
}

/** The shape, the facing (unless it sounds the same all round) and the range. */
function sound(s, name) {
  const options = SHAPES.map(k => `<option${k === s.shape ? " selected" : ""}>${k}</option>`).join("");
  const cone = s.shape === "custom" && s.cone ? ` <button class="small" type="button" data-act="cone" data-focus="${s.id}cone" aria-label="Change the shape of ${name}">${s.cone.inner}°/${s.cone.outer}°</button>` : "";
  const turned = s.shape === "everywhere" ? "" : `<div class="place"><input type="number" min="0" max="360" step="any" value="${bearing(s.direction)}" data-was="${bearing(s.direction)}" data-facing data-focus="${s.id}facing" aria-label="${name} faces (compass bearing)" title="Facing: 0 north, 90 east, 180 south, 270 west${s.direction?.z ? "; it also points up or down, which this would end" : ""}"> <span class="hint">°</span></div>`;
  return `<div class="place"><select data-shape data-focus="${s.id}shape" aria-label="Shape of ${name}">${options}</select>${cone}</div>${turned}` +
    (s.rightPosition ? `<div class="place"><input type="number" min="-90" max="90" step="any" value="${s.toeIn ?? 0}" data-was="${s.toeIn ?? 0}" data-toe data-focus="${s.id}toe" aria-label="Toe-in of ${name} in degrees" title="Stereo: degrees each side turns towards the middle (negative: outwards)"> <span class="hint">° in</span></div>` : "") +
    `<div class="place"><input type="number" min="1" max="100000" step="any" value="${s.range ?? ""}" data-was="${s.range ?? ""}" placeholder="room's" data-range data-focus="${s.id}range" aria-label="Range of ${name} in metres (empty: the room's)"> <span class="hint">m</span></div>`;
}

async function send(method, path, body) {
  const room = tab.room;
  try { await request(method, `/api/rooms/${encodeURIComponent(room)}/sources${path}`, body); }
  catch (e) { report(e); return false; }
  finally { if (room === tab.room) await load(); }
  return true;
}

$("sources").onclick = event => {
  const button = event.target.closest("[data-act]");
  if (!button) return;
  const s = tab.sources.find(x => x.id === button.closest("tr").dataset.source), path = `/${s.id}`;
  switch (button.dataset.act) {
    case "play": send("PATCH", path, s.status === "ended" ? { playing: true, restart: true } : { playing: !s.playing }); break;
    case "restart": send("PATCH", path, { restart: true, playing: true }); break;
    case "url": { // another file or stream in its place: played from its beginning (a stream joined afresh)
      const url = prompt(`What ${s.name} plays: file:NAME (a file in the media folder) or a web stream's address`, s.url)?.trim();
      if (url && url !== s.url) send("PATCH", path, { url });
      break;
    }
    case "stereo": // the right side starts 4 m to the east
      send("PATCH", path, s.rightPosition ? { stereo: false } : { rightPosition: { ...s.position, x: s.position.x + 4 } }); break;
    case "cone": { const cone = askCone(s.name, s.cone); if (cone) send("PATCH", path, { cone }); break; }
    case "remove": if (confirm(`Remove ${s.name} from the room?`)) send("DELETE", path); break;
  }
};

$("sources").onchange = event => {
  const input = event.target, path = `/${input.closest("tr").dataset.source}`;
  if (input.matches("[data-loop]")) send("PATCH", path, { loop: input.checked });
  else if (input.matches("[data-shape]")) {
    const s = tab.sources.find(x => x.id === input.closest("tr").dataset.source);
    if (input.value !== "custom") { send("PATCH", path, { shape: input.value }); return; }
    const cone = askCone(s.name, s.cone);
    if (cone) send("PATCH", path, { cone }); else render();
  } else if (input.matches("[data-facing]")) {
    if (input.value === "" || !input.reportValidity()) { input.value = input.dataset.was; return; }
    send("PATCH", path, { direction: facing(Number(input.value)) });
  } else if (input.matches("[data-toe]")) {
    if (input.value === "" || !input.reportValidity()) { input.value = input.dataset.was; return; }
    send("PATCH", path, { toeIn: Number(input.value) });
  } else if (input.matches("[data-range]")) {
    if (!input.reportValidity()) { input.value = input.dataset.was; return; }
    send("PATCH", path, { range: input.value === "" ? 0 : Number(input.value) });
  }
  else if (input.matches("[data-volume]")) {
    if (input.value === "" || !input.reportValidity()) { input.value = input.dataset.was; return; }
    send("PATCH", path, { volume: Number(input.value) });
  } else {
    const place = input.closest("[data-side]"), to = read(place);
    if (!to) { input.value = input.dataset.was; return; }
    send("PATCH", path, { [place.dataset.side]: stored(to) });
  }
};
$("sources").addEventListener("focusout", () => setTimeout(render)); // what arrived while someone was typing
$("sources").onkeydown = event => { if (event.key === "Enter" && event.target.matches("input[type=number]")) event.target.blur(); };

// ---------------------------------------------------------------------------------------------- adding

let suggested = "";

/** The address field, for a web stream only. */
function showUrl() {
  const web = webChosen();
  $("sourceUrlField").hidden = !web;
  $("sourceUrl").required = web;
  suggestName();
}

/** The file's name without its ending (a stream's host), numbered if the room has that one; unless something else has been typed. */
function suggestName() {
  if ($("sourceName").value && $("sourceName").value !== suggested) return;
  let host = "";
  try { host = new URL($("sourceUrl").value).hostname; } catch { /* not an address yet */ }
  const file = $("sourceFile").value, name = webChosen() ? host : file.replace(/\.[^.]+$/, "");
  if (!name) { $("sourceName").value = suggested = ""; return; }
  const taken = new Set((tab.sources ?? []).map(s => s.name.toLowerCase()));
  for (let i = 1; ; i++) {
    suggested = i === 1 ? name : `${name} ${i}`;
    if (!taken.has(suggested.toLowerCase())) break;
  }
  $("sourceName").value = suggested;
}

$("sourceFile").onchange = showUrl;
$("sourceUrl").oninput = suggestName;
$("addSource").ontoggle = () => { if ($("addSource").open) loadChoices(); };
$("sourceAt").onchange = () => {
  const person = tab.details?.participants.find(p => p.id === $("sourceAt").value);
  if (person?.position) fill($("sourcePlace"), shown(person.position));
  $("sourceAt").value = "";
};
$("sourceShape").onchange = () => { $("sourceFacingField").hidden = $("sourceShape").value === "everywhere"; };
$("sourceStereo").onchange = () => {
  const on = $("sourceStereo").checked, left = read($("sourcePlace"));
  $("sourceRightField").hidden = !on;
  if (on && left && !read($("sourceRight"))) fill($("sourceRight"), { ...left, x: left.x + 4 });
};
$("sourceForm").onsubmit = async event => {
  event.preventDefault();
  const left = read($("sourcePlace")), right = $("sourceStereo").checked ? read($("sourceRight")) : null;
  if (!left || ($("sourceStereo").checked && !right)) { alert("The place needs three numbers: east, north and height."); return; }
  const added = await send("POST", "", {
    name: $("sourceName").value, position: stored(left),
    url: webChosen() ? $("sourceUrl").value.trim() : `file:${$("sourceFile").value}`,
    rightPosition: right && stored(right), volume: Number($("sourceVolume").value), loop: $("sourceLoop").checked,
    toeIn: right ? Number($("sourceToeIn").value || 0) : undefined,
    shape: $("sourceShape").value, range: $("sourceRange").value === "" ? null : Number($("sourceRange").value),
    direction: $("sourceShape").value === "everywhere" ? null : facing(Number($("sourceFacing").value)),
  });
  if (!added) return;
  $("sourceName").value = "";
  suggestName();
  flash(event.submitter ?? $("sourceForm").querySelector("button"), "Added");
};
