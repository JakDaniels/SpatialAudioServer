// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// One room's page (#/rooms/<id>, …/map, …/sources, …/acoustics, …/history). The head stays in view above the tabs: what the room is, and who
// is talking now, so a change of the acoustics can be watched without leaving that tab.

import { $, copyText, dateTime, escapeHtml, flash, poll, report, request, setHtml, setTitle, short, whenStatus } from "./lib.js";
import * as acoustics from "./acoustics.js";
import * as map from "./map.js";
import * as sources from "./sources.js";

const TABS = ["participants", "map", "sources", "acoustics", "history"];
const TALKING_DB = -50;   // louder than this counts as talking: the server's own default (Media:VadThresholdDb)
const TALKING_HOLD = 2000; // ms a talker stays shown after falling quiet, so that names do not flicker between words
const TALKERS_SHOWN = 8;

const room = {
  id: null,
  tab: null,
  details: null,        // GET /api/rooms/{id}
  live: null,           // GET /api/admin/rooms/{id}/live
  rates: new Map(),     // participant id → { at, bytesIn, bytesOut, kbpsIn, kbpsOut }
  talked: new Map(),    // participant id → when last heard talking
  loading: false,
  stop: () => {},       // stops refreshing the head and the participants
  stopTab: () => {},    // stops what only the open tab needs
};

export function show({ id, tab }) {
  if (id !== room.id) open(id);
  showTab(TABS.includes(tab) ? tab : TABS[0]);
}

export function hide() {
  room.stop();
  room.stopTab();
  room.id = room.tab = null;
}

function open(id) {
  hide();
  room.id = id;
  room.details = room.live = null;
  room.loading = false;
  room.rates.clear();
  room.talked.clear();
  setTitle("Room");
  $("roomName").textContent = "Room";
  $("roomMeta").textContent = $("counters").textContent = $("roomPeople").textContent = $("roomSound").textContent = "";
  setHtml($("talking"), "");
  setHtml($("participants").tBodies[0], "");
  setHtml($("historyTable").tBodies[0], "");
  $("inviteLink").hidden = true;
  $("roomGone").hidden = true;
  $("roomBody").hidden = false;
  $("tab-sources").hidden = true; // until the room is known to be spatial
  const path = encodeURIComponent(id);
  $("graphView").href = `graph.html?room=${path}`;
  $("graphDot").href = `/api/admin/rooms/${path}/graph.dot`;
  $("roomEvents").href = `#/events?room=${path}`;
  for (const t of TABS) $(`tab-${t}`).href = `#/rooms/${path}${t === TABS[0] ? "" : `/${t}`}`;
  room.stop = poll(1000, refresh);
}

function showTab(tab) {
  if (tab === room.tab) return;
  room.stopTab();
  room.tab = tab;
  for (const t of TABS) {
    $(`tab-${t}`).setAttribute("aria-selected", t === tab);
    $(`tab-${t}`).tabIndex = t === tab ? 0 : -1;
    $(`panel-${t}`).hidden = t !== tab;
  }
  if (tab === "map") { room.stopTab = map.show(room.id); drawMap(); }
  else if (tab === "sources") { room.stopTab = sources.show(room.id); if (room.details) sources.draw(room.details); }
  else if (tab === "acoustics") room.stopTab = acoustics.show(room.id);
  else if (tab === "history") room.stopTab = poll(5000, loadHistory);
  else { room.stopTab = () => {}; renderParticipants(); }
}

async function refresh() {
  if (room.loading) return; // a slow answer: do not pile requests up behind it
  const id = room.id, path = encodeURIComponent(id);
  room.loading = true;
  try {
    const [details, live] = await Promise.all([
      request("GET", `/api/rooms/${path}`),
      request("GET", `/api/admin/rooms/${path}/live`).catch(e => e.status === 404 ? null : Promise.reject(e)),
    ]);
    if (id !== room.id) return;
    room.details = details;
    room.live = live;
    renderHead();
    renderParticipants();
    drawMap();
    if (room.tab === "sources") sources.draw(details);
  } catch (e) {
    if (e.status === 404 && id === room.id) gone();
  } finally {
    if (id === room.id) room.loading = false;
  }
}

function drawMap() {
  if (room.tab !== "map" || !room.details) return;
  map.draw(room.details, new Set(room.details.participants.filter(isTalking).map(p => p.id)));
}

/** Deleted, here or elsewhere, or an address that never was a room's. */
function gone() {
  room.stop();
  room.stopTab();
  if ($("metadataDialog").open) $("metadataDialog").close();
  setTitle("Room not found");
  $("roomName").textContent = room.details?.name ?? "Room not found";
  $("roomBody").hidden = true;
  $("roomGone").hidden = false;
}

// ---------------------------------------------------------------------------------------------- the head

function renderHead() {
  const d = room.details, live = room.live;
  setTitle(d.name);
  $("roomName").textContent = d.name;
  $("tab-sources").hidden = !d.spatial;
  $("roomMeta").textContent = d.id + (d.externalId ? ` · external id ${d.externalId}` : "");
  $("roomPeople").textContent = `${d.participantCount} of ${d.maxParticipants} people`;
  // What the room's media is running; a change made while people are in it waits until the room is empty.
  const sound = r => `${r.engine}${d.spatial ? `, spatial, ${r.spatialProfile ?? "default curve"}` : ""}`;
  $("roomSound").textContent = sound(d.inUse ?? d) + (d.inUse ? ` (changes to ${sound(d)} when the room is empty)` : "");
  if (document.activeElement !== $("roomAcoustics")) $("roomAcoustics").value = d.acoustics ?? "outdoor";
  const changed = Object.keys(d.acousticParameters ?? {}).length;
  $("acousticsChanged").textContent = changed ? `${changed} changed` : "";
  $("counters").textContent = !live ? "No media statistics (media disabled)."
    : !live.media.running ? "Media idle: the pipeline starts when someone joins."
    : `Mixing ${live.media.mixedPairs} source→listener pairs · ` +
      Object.entries(live.media.counters).map(([k, v]) => `${k} ${v}`).join(", ");
  renderTalking();
}

const levelWidth = db => db == null ? 0 : Math.max(0, Math.min(100, (db + 60) / 60 * 100));

const isTalking = p => !p.muted && performance.now() - (room.talked.get(p.id) ?? -Infinity) < TALKING_HOLD;

function renderTalking() {
  const now = performance.now(), levels = new Map((room.live?.participants ?? []).map(p => [p.id, p.levelDb]));
  for (const p of room.details.participants) if (!p.muted && (levels.get(p.id) ?? -Infinity) > TALKING_DB) room.talked.set(p.id, now);
  const talkers = room.details.participants
    .filter(isTalking)
    .sort((a, b) => a.displayName.localeCompare(b.displayName));
  setHtml($("talking"), talkers.length === 0 ? `<span class="hint">nobody</span>`
    : talkers.slice(0, TALKERS_SHOWN).map(p => `<span class="talker">${escapeHtml(p.displayName)} <span class="level"><i style="width:${levelWidth(levels.get(p.id)).toFixed(0)}%"></i></span></span>`).join("") +
      (talkers.length > TALKERS_SHOWN ? `<span class="hint">and ${talkers.length - TALKERS_SHOWN} more</span>` : ""));
}

async function copyId() {
  const ok = await copyText(room.id);
  flash($("copyId"), ok ? "Copied" : "Copy failed");
  if (!ok) prompt("Room UUID", room.id);
}

// The room's metadata as it is now, in a popup that does not change while open (so it can be selected and copied).
async function showMetadata() {
  const id = room.id;
  try {
    const details = await request("GET", `/api/rooms/${id}`);
    if (id !== room.id) return;
    $("metadataRoom").textContent = details.name + (details.externalId ? ` · ${details.externalId}` : "");
    $("metadataText").textContent = details.metadata && Object.keys(details.metadata).length
      ? JSON.stringify(details.metadata, null, 2) : "This room has no metadata.";
    $("copyMetadata").disabled = !details.metadata;
    $("metadataDialog").showModal();
  } catch (e) { report(e); }
}

async function copyMetadata() {
  const ok = await copyText($("metadataText").textContent);
  flash($("copyMetadata"), ok ? "Copied" : "Copy failed");
}

async function invite() {
  const id = room.id;
  try {
    // Spatial rooms: the guest stands at the centre facing east (and can turn in the client); otherwise unplaced.
    // The guest chooses its own name when it joins (clientNamed).
    const body = room.details?.spatial
      ? { displayName: "Guest", clientNamed: true, position: { x: 0, y: 0, z: 0 }, orientation: { x: 0, y: 0, z: 0, w: 1 } }
      : { displayName: "Guest", clientNamed: true };
    const join = await request("POST", `/api/rooms/${id}/participants`, body);
    if (id !== room.id) return;
    const url = `${location.origin}/client/?participant=${join.participantId}&token=${encodeURIComponent(join.joinToken)}` +
      `&room=${encodeURIComponent(room.details?.name ?? "")}`;
    $("inviteLink").hidden = false;
    $("inviteLink").textContent = url;
    flash($("invite"), await copyText(url) ? "Link copied" : "Link below");
  } catch (e) { report(e); }
}

// ---------------------------------------------------------------------------------------------- participants

function renderParticipants() {
  if (room.tab !== "participants" || !room.details) return;
  const table = $("participants"), focused = table.contains(document.activeElement) ? document.activeElement : null;
  if (focused?.dataset.gain) return; // don't fight someone typing a gain
  const stats = new Map((room.live?.participants ?? []).map(p => [p.id, p])), now = performance.now();
  setHtml(table.tBodies[0], room.details.participants.length === 0
    ? `<tr><td colspan="11" class="hint">Nobody here.</td></tr>`
    : room.details.participants.map(p => participantRow(p, stats.get(p.id), now)).join(""));
  if (focused && !focused.isConnected) { // the same button in the new rows
    const key = focused.dataset.mute ? "mute" : "kick";
    table.querySelector(`[data-${key}="${focused.dataset[key]}"]`)?.focus();
  }
}

function participantRow(p, s, now) {
  const c = s?.connection;
  const rate = updateRate(p.id, c, now);
  const level = s?.levelDb;
  const lossIn = c?.packetsLost != null && c?.packetsReceived ? (100 * c.packetsLost / (c.packetsReceived + Math.max(0, c.packetsLost))) : null;
  const lossOut = c?.remoteFractionLost != null ? 100 * c.remoteFractionLost : null;
  const stateClass = { connected: "connected", connecting: "connecting", failed: "failed", disconnected: "failed" }[p.state] ?? "";
  // In a region's room from the region's corner, as viewers and the map show it; the room's own coordinates in the tooltip.
  const corner = map.regionOf(room.details) ?? { x: 0, y: 0 }, at = p.position;
  const pos = at ? `${(at.x - corner.x).toFixed(1)}, ${(at.y - corner.y).toFixed(1)}, ${at.z.toFixed(1)}` : "–";
  const where = at ? `In the room's coordinates: ${at.x.toFixed(1)}, ${at.y.toFixed(1)}, ${at.z.toFixed(1)}` : "";
  // Facing: turn about z from east (SL axes), from the listener orientation if it has one.
  const q = p.listenerOrientation ?? p.orientation;
  const facing = q ? `${Math.round(2 * Math.atan2(q.z, q.w) * 180 / Math.PI)}°` : null;
  return `
    <tr>
      <td class="who">${escapeHtml(p.displayName)}${p.clientNamed ? `<span class="tag" title="Chose its own name (invited guest)">guest</span>` : ""}<div class="id" title="${p.id}">${short(p.id)}${p.externalId ? ` · ${escapeHtml(p.externalId)}` : ""}</div></td>
      <td><span class="badge ${stateClass}">${escapeHtml(p.state)}</span></td>
      <td>${p.muted ? `<span class="warn">muted</span>`
        : `<span class="level"><i style="width:${levelWidth(level).toFixed(0)}%"></i></span><span class="level-db">${level == null ? "–" : `${level.toFixed(0)} dB`}</span>`}</td>
      <td class="num">${rate ? `${rate.kbpsIn.toFixed(0)} / ${rate.kbpsOut.toFixed(0)}` : "–"}</td>
      <td class="num">${lossIn == null ? "–" : `${lossIn.toFixed(1)}%`}${lossOut == null ? "" : ` / ${lossOut.toFixed(1)}%`}</td>
      <td class="num">${c?.jitterSeconds == null ? "–" : `${(c.jitterSeconds * 1000).toFixed(0)} ms`}</td>
      <td class="num">${c?.roundTripSeconds == null ? "–" : `${(c.roundTripSeconds * 1000).toFixed(0)} ms`}</td>
      <td>${escapeHtml(c?.icePath ?? "–")}</td>
      <td class="num" title="${where}">${pos}${facing ? `<div class="id" title="Facing: degrees anticlockwise from east">facing ${facing}</div>` : ""}</td>
      <td><input class="gain" type="number" min="0" max="4" step="0.1" value="${p.gain}" data-gain="${p.id}" title="Gain (1 = unity)"></td>
      <td>
        <button class="small" type="button" data-mute="${p.id}" aria-pressed="${p.muted}">${p.muted ? "Unmute" : "Mute"}</button>
        <button class="small danger" type="button" data-kick="${p.id}">Kick</button>
      </td>
    </tr>`;
}

/** kbit/s in and out from the change in byte counters since the previous poll (kept for ~a second). */
function updateRate(id, c, now) {
  if (!c || c.bytesReceived == null || c.bytesSent == null) return null;
  const previous = room.rates.get(id);
  if (!previous || now - previous.at < 700) {
    if (!previous) room.rates.set(id, { at: now, bytesIn: c.bytesReceived, bytesOut: c.bytesSent, kbpsIn: 0, kbpsOut: 0 });
    return previous ?? null;
  }
  const seconds = (now - previous.at) / 1000;
  const next = {
    at: now, bytesIn: c.bytesReceived, bytesOut: c.bytesSent,
    kbpsIn: Math.max(0, c.bytesReceived - previous.bytesIn) * 8 / 1000 / seconds,
    kbpsOut: Math.max(0, c.bytesSent - previous.bytesOut) * 8 / 1000 / seconds,
  };
  room.rates.set(id, next);
  return next;
}

async function updateParticipant(id, body) {
  try {
    await request("PATCH", `/api/rooms/${room.id}/participants/${id}`, body);
    refresh();
  } catch (e) { report(e); }
}

async function kick(id) {
  const p = room.details?.participants.find(x => x.id === id);
  if (!confirm(`Remove ${p?.displayName ?? id} from the room?`)) return;
  try {
    await request("DELETE", `/api/rooms/${room.id}/participants/${id}`);
    refresh();
  } catch (e) { report(e); }
}

// ---------------------------------------------------------------------------------------------- history

async function loadHistory() {
  const id = room.id;
  let sessions;
  try { sessions = await request("GET", `/api/admin/rooms/${encodeURIComponent(id)}/sessions`); } catch { return; }
  if (id !== room.id) return;
  setHtml($("historyTable").tBodies[0], sessions.length === 0
    ? `<tr><td colspan="5" class="hint">Nobody has been here yet.</td></tr>`
    : sessions.reverse().map(s => `
      <tr>
        <td>${escapeHtml(s.displayName)}<div class="id" title="${s.participantId}">${short(s.participantId)}</div></td>
        <td class="id">${escapeHtml(s.externalId ?? "")}</td>
        <td>${dateTime(s.joinedAt)}</td>
        <td>${s.leftAt ? dateTime(s.leftAt) : `<span class="badge connected">in the room</span>`}</td>
        <td>${escapeHtml(s.leaveReason ?? "")}</td>
      </tr>`).join(""));
}

// ---------------------------------------------------------------------------------------------- wiring

whenStatus(s => {
  $("roomAcoustics").innerHTML = (s.acoustics ?? ["outdoor"]).map(a =>
    `<option value="${escapeHtml(a)}">${escapeHtml(a)}</option>`).join("");
  if (room.details) renderHead();
});

$("roomAcoustics").onchange = async () => {
  try {
    await request("PATCH", `/api/rooms/${room.id}`, { acoustics: $("roomAcoustics").value });
    $("roomAcoustics").blur();
    refresh();
    if (room.tab === "acoustics") acoustics.load();
  } catch (e) { report(e); }
};

$("copyId").onclick = copyId;
$("showMetadata").onclick = showMetadata;
$("copyMetadata").onclick = copyMetadata;
$("closeMetadata").onclick = () => $("metadataDialog").close();
$("metadataDialog").onclick = event => { if (event.target === $("metadataDialog")) $("metadataDialog").close(); };
$("invite").onclick = invite;

$("participants").onclick = event => {
  const mute = event.target.closest("[data-mute]");
  if (mute) updateParticipant(mute.dataset.mute, { muted: mute.getAttribute("aria-pressed") !== "true" });
  const kicked = event.target.closest("[data-kick]");
  if (kicked) kick(kicked.dataset.kick);
};

$("participants").onchange = event => {
  const gain = event.target.closest("[data-gain]");
  if (gain) updateParticipant(gain.dataset.gain, { gain: Number(gain.value) });
};

// Arrow keys move between the tabs, Home and End to the first and last.
$("roomTabs").onkeydown = event => {
  const shown = TABS.filter(t => !$(`tab-${t}`).hidden), at = shown.indexOf(room.tab), last = shown.length - 1;
  const to = { ArrowRight: at === last ? 0 : at + 1, ArrowLeft: at === 0 ? last : at - 1, Home: 0, End: last }[event.key];
  if (to === undefined) return;
  event.preventDefault();
  location.hash = $(`tab-${shown[to]}`).getAttribute("href");
  $(`tab-${shown[to]}`).focus();
};
