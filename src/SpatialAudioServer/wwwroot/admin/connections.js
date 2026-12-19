// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The Connections page (#/connections): the programs that use the control API with a key, now and over the last year;
// simulators under their grid. #/connections/<id> has that one opened.

import { $, dateTime, escapeHtml, poll, report, request, setHtml, setTitle } from "./lib.js";

let stop = null;
let stopEvents = () => {};
let data = null;          // GET /api/admin/connections
let opened = null;        // the id of the row that is open
let events = null;        // its latest events
let eventRequest = 0;     // the latest; answers to earlier ones are dropped

export function show({ id }) {
  setTitle("Connections");
  if (opened !== (id ?? null)) {
    opened = id ?? null;
    events = null;
    eventRequest++;
    stopEvents();
    stopEvents = opened ? poll(10000, loadEvents) : () => {};
  }
  if (stop) render(); // already shown: only another row
  else stop = poll(5000, load);
}

export function hide() {
  stop?.();
  stop = null;
  stopEvents();
  stopEvents = () => {};
  eventRequest++;
  opened = null;
}

async function load() {
  try {
    data = await request("GET", "/api/admin/connections");
    $("connectionsNote").textContent = "";
  } catch (e) {
    if (e.status !== 401) $("connectionsNote").textContent = "The server does not answer; this list is old.";
    return;
  }
  render();
}

async function loadEvents() {
  const request_ = ++eventRequest;
  let page;
  try { page = await request("GET", `/api/admin/events?connection=${encodeURIComponent(opened)}&limit=10`); } catch { return; }
  if (request_ !== eventRequest) return;
  events = page.events;
  render();
}

// ---------------------------------------------------------------------------------------------- showing

const plural = (n, one, many = `${one}s`) => `${n.toLocaleString()} ${n === 1 ? one : many}`;

function ago(iso) {
  const minutes = (Date.now() - new Date(iso)) / 60e3;
  if (minutes < 1.5) return "just now";
  if (minutes < 90) return `${Math.round(minutes)} minutes ago`;
  if (minutes < 36 * 60) return plural(Math.round(minutes / 60), "hour") + " ago";
  return plural(Math.round(minutes / 1440), "day") + " ago";
}

function statusHtml(c) {
  switch (c.status) {
    case "connected": return `<span class="state good">● Connected</span>`;
    case "lost": return `<span class="state poor">▲ Quiet</span><div class="hint">last heard ${ago(c.lastSeen)}</div>`;
    case "stopped": return `Stopped<div class="hint">${ago(c.lastSeen)}</div>`;
    default: return `<span class="hint">last request ${ago(c.lastSeen)}</span>`;
  }
}

function usingHtml(c) {
  const parts = [];
  if (c.kind === "openSim") parts.push(plural(c.regions.length, "region"));
  if (c.people) parts.push(plural(c.people, "person", "people"));
  return parts.join(", ") || "–";
}

function versionHtml(c) {
  const versions = Object.entries(c.versions).map(([part, version]) => `<div>${escapeHtml(part)} ${escapeHtml(version)}</div>`).join("");
  if (c.kind !== "openSim" || c.introduced) return versions || "–";
  return `not reported<div class="hint">Update its os-webrtc-sas module to see more.</div>`;
}

function rowHtml(c) {
  const open = c.id === opened;
  return `<tr class="clickable${open ? " open" : ""}" data-connection="${c.id}">
      <td class="detail"><a href="#/connections${open ? "" : `/${c.id}`}" data-focus="${c.id}" aria-expanded="${open}">${escapeHtml(c.name)}</a></td>
      <td>${statusHtml(c)}</td>
      <td>${usingHtml(c)}</td>
      <td class="detail">${versionHtml(c)}</td>
      <td class="detail">${escapeHtml(c.keyLabel)}<div class="id">${escapeHtml(c.address)}</div></td>
      <td>${dateTime(c.firstSeen)}<div>${dateTime(c.lastSeen)}</div></td>
      <td><button class="small" type="button" data-forget="${c.id}" data-focus="forget ${c.id}">Forget</button></td>
    </tr>${open ? `<tr class="opened"><td colspan="7">${detailsHtml(c)}</td></tr>` : ""}`;
}

function detailsHtml(c) {
  const link = (room, name) => room ? `<a href="#/rooms/${room}">${escapeHtml(name)}</a>` : escapeHtml(name);
  // Global metres, as OpenSim counts them: 256 to a place on the map.
  const place = r => r.x === null ? "" : `${r.x / 256}, ${r.y / 256} · ${r.sizeX} × ${r.sizeY} m`;
  const regions = c.regions.map(r => `<tr><td>${link(r.room, r.name)}</td><td>${place(r)}</td><td class="id">${r.id}</td></tr>`).join("");
  const rooms = c.rooms.map(r => `<tr><td>${link(r.id, r.name)}</td><td class="num">${r.people}</td></tr>`).join("");
  const log = events === null ? `<p class="hint">Loading…</p>` : events.length === 0 ? `<p class="hint">None.</p>`
    : `<table><tbody>${events.map(e => `<tr><td>${dateTime(e.at)}</td><td>${escapeHtml(e.kind)}</td><td class="detail">${escapeHtml(e.text)}</td></tr>`).join("")}</tbody></table>`;
  return `
    <p class="hint">${c.introduced
      ? "Its name, grid, versions and regions are what it says about itself; the server has checked only its API key."
      : "It has not introduced itself: this is worked out from its requests."}</p>
    <div class="connection-details">
      ${regions ? `<div><h3>Regions</h3><table><tbody>${regions}</tbody></table></div>` : ""}
      <div><h3>Rooms</h3>${rooms ? `<table><thead><tr><th>Room</th><th title="People it brought who are there now">Its people</th></tr></thead><tbody>${rooms}</tbody></table>`
        : `<p class="hint">None now.</p>`}</div>
      <div><h3>Events</h3>${log}</div>
    </div>`;
}

const REASONS = { unknown: "not a key of this server", revoked: "revoked", expired: "expired" };

function render() {
  if (!data) return;
  const { connections, browsers, refused } = data;
  const byName = (a, b) => a.localeCompare(b, undefined, { numeric: true, sensitivity: "base" });
  const groups = new Map(); // title → rows
  const add = (title, c) => groups.set(title, [...(groups.get(title) ?? []), c]);
  const simulators = connections.filter(c => c.kind === "openSim").sort((a, b) => byName(a.name, b.name));
  for (const grid of [...new Set(simulators.filter(c => c.grid).map(c => c.grid))].sort(byName)) {
    for (const c of simulators) if (c.grid === grid) add(`Grid: ${grid}`, c);
  }
  for (const c of simulators) if (!c.grid) add("OpenSim, grid not known", c);
  for (const c of connections) if (c.kind !== "openSim") add("Other programs", c); // the latest first

  // A refresh must not take the keyboard's place away.
  const focus = document.activeElement?.closest("#connections") ? document.activeElement.dataset.focus : null;
  setHtml($("connections").tBodies[0], [...groups].map(([title, rows]) =>
    `<tr class="group"><th colspan="7" scope="rowgroup">${escapeHtml(title)}</th></tr>${rows.map(rowHtml).join("")}`).join("")
    || `<tr><td colspan="7" class="hint">No program has used the control API yet.</td></tr>`);
  if (focus && !document.activeElement?.closest("#connections")) $("connections").querySelector(`[data-focus="${CSS.escape(focus)}"]`)?.focus();

  setHtml($("browsers"), `Web browsers: ${plural(browsers.now, "person", "people")} now, joined ${plural(browsers.joinsInWeek, "time")} in the last 7 days.` +
    (browsers.rooms.length ? ` In ${browsers.rooms.map(r => `<a href="#/rooms/${r.id}">${escapeHtml(r.name)}</a> (${r.people})`).join(", ")}.` : ""));

  $("refusedKeys").hidden = refused.length === 0;
  setHtml($("refused").tBodies[0], refused.map(r => `<tr><td class="id">${escapeHtml(r.address)}</td>
      <td>${REASONS[r.reason] ?? escapeHtml(r.reason)}</td><td class="detail">${escapeHtml(r.keyLabel)}</td>
      <td class="num">${r.requests.toLocaleString()}</td><td>${dateTime(r.firstAt)}</td><td>${dateTime(r.lastAt)}</td></tr>`).join(""));
}

// ---------------------------------------------------------------------------------------------- wiring

async function forget(id) {
  const c = data.connections.find(c => c.id === id);
  if (!confirm(`Forget "${c?.name ?? id}"? Its API key goes on working: if the program is still about, it comes back here with its next request.`)) return;
  try {
    await request("DELETE", `/api/admin/connections/${id}`);
    if (opened === id) location.hash = "#/connections";
    await load();
  } catch (e) { report(e); }
}

$("connections").onclick = event => {
  const button = event.target.closest("[data-forget]");
  if (button) { forget(button.dataset.forget); return; }
  const row = event.target.closest("tr[data-connection]");
  // Anywhere in the row; the name is a real link, for the keyboard.
  if (row && !event.target.closest("a") && !String(getSelection())) row.querySelector("a").click();
};

$("clearRefused").onclick = async () => {
  try {
    await request("DELETE", "/api/admin/connections/refused");
    await load();
  } catch (e) { report(e); }
};
