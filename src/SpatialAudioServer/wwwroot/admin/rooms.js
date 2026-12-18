// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The Rooms page (#/rooms): every room, and the form that makes one.

import { $, dateTime, escapeHtml, poll, report, request, server, setHtml, setTitle, whenStatus } from "./lib.js";

let rooms = [];
let stop = () => {};

export function show() {
  setTitle("Rooms");
  stop = poll(3000, load);
}

export function hide() { stop(); }

// An external id that may wrap after each ":" and nowhere else (a UUID stays whole): "parcel:<uuid>:<uuid>" on one line
// makes the table wider than the page and hides the Delete buttons.
function externalIdHtml(id) {
  return (id ?? "").split(/(?<=:)/).map(part => `<span>${escapeHtml(part)}</span>`).join("<wbr>");
}

async function load() {
  try { rooms = await request("GET", "/api/rooms"); } catch { return; }
  setHtml($("rooms").tBodies[0], rooms.length === 0
    ? `<tr><td colspan="6" class="hint">No rooms yet.</td></tr>`
    : rooms.map(r => `
      <tr class="clickable" data-room="${r.id}">
        <td><a href="#/rooms/${r.id}">${escapeHtml(r.name)}</a>${r.spatial ? `<span class="tag">spatial</span>` : ""}<div class="id">${r.id}</div></td>
        <td>${escapeHtml(r.inUse?.engine ?? r.engine)}${r.inUse && r.inUse.engine !== r.engine
          ? `<div class="hint">→ ${escapeHtml(r.engine)} when empty</div>` : ""}</td>
        <td class="num">${r.participantCount} / ${r.maxParticipants}</td>
        <td class="id external">${externalIdHtml(r.externalId)}</td>
        <td class="created">${dateTime(r.createdAt)}</td>
        <td><button class="small danger" type="button" data-delete="${r.id}">Delete</button></td>
      </tr>`).join(""));
}

async function create(event) {
  event.preventDefault();
  const body = { name: $("newName").value.trim(), engine: $("newEngine").value, spatial: $("newSpatial").checked };
  if ($("newMax").value) body.maxParticipants = Number($("newMax").value);
  try {
    const room = await request("POST", "/api/rooms", body);
    $("newName").value = "";
    location.hash = `#/rooms/${room.id}`;
  } catch (e) { report(e); }
}

async function remove(id) {
  if (!confirm(`Delete room "${rooms.find(r => r.id === id)?.name ?? id}"? Everyone in it is disconnected.`)) return;
  try {
    await request("DELETE", `/api/rooms/${id}`);
    await load();
  } catch (e) { report(e); }
}

whenStatus(s => {
  $("newEngine").innerHTML = s.engines.map(e =>
    `<option value="${escapeHtml(e.name)}" title="${escapeHtml(e.description)}"${e.name === s.defaultEngine ? " selected" : ""}>${escapeHtml(e.name)}</option>`).join("");
});

$("newSpatial").onchange = () => {
  const s = server.status;
  if (s) $("newEngine").value = $("newSpatial").checked ? (s.defaultSpatialEngine ?? s.defaultEngine) : s.defaultEngine;
};

$("createForm").onsubmit = create;

$("rooms").onclick = event => {
  const button = event.target.closest("[data-delete]");
  if (button) { remove(button.dataset.delete); return; }
  const row = event.target.closest("tr[data-room]");
  // Anywhere in the row; the name is a real link, for the keyboard and for opening it in a new tab.
  if (row && !event.target.closest("a") && !String(getSelection())) location.hash = `#/rooms/${row.dataset.room}`;
};
