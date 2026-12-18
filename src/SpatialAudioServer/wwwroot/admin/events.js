// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The Events page (#/events).

import { $, dateTime, escapeHtml, poll, request, setHtml, setTitle, short } from "./lib.js";

// A page of the event log, filtered by the server (GET /api/admin/events). The newest page refreshes every few seconds;
// on any other page the rows stay put while they are read and only the position is brought up to date.

const EVENTS_STORE = "sas.admin.events"; // the filters and the page size, kept in this browser
const NO_FILTERS = { range: "", from: "", to: "", room: "", kinds: [], participant: "", text: "" };

const events = {
  filters: { ...NO_FILTERS }, // room: "" = all, else a room id
  linked: false,              // opened by a link to certain events (#/events?room=…): the remembered filters are left as they are
  pageSize: 25,
  page: null,                 // the page shown: { events, newer, total }
  newest: true,               // showing the newest page
  request: 0,                 // the latest request; answers to earlier ones are dropped
  abort: null,                // gives it up, so that the server stops searching
  loading: false,             // it has not been answered yet
  choices: { kinds: [], rooms: [] },
};

let stop = [];
let eventTyping = null;

/** With ?room=<id>, ?from= and ?to= (local times, to the minute) or ?kind= in the address: those events, whatever filters are remembered. */
export function show(params) {
  hide();
  setTitle("Events");
  events.linked = ["room", "from", "to", "kind"].some(name => params.has(name));
  const saved = readStore();
  if ([25, 50, 100, 200].includes(saved.pageSize)) events.pageSize = saved.pageSize;
  const from = params.get("from") ?? "", to = params.get("to") ?? "";
  events.filters = { ...NO_FILTERS, range: from || to ? "custom" : "", from, to, room: params.get("room") ?? "", kinds: params.getAll("kind") };
  if (!events.linked) restoreFilters(saved);
  events.page = null;
  events.newest = true;
  events.loading = false;
  events.request++;
  setHtml($("events").tBodies[0], "");
  $("eventPosition").textContent = "";
  showFilters();
  stop = [poll(30000, loadEventChoices), poll(5000, () => loadEvents())];
}

export function hide() {
  for (const end of stop) end();
  stop = [];
  clearTimeout(eventTyping);
  events.request++;
  events.abort?.abort();
  $("eventKinds").open = false;
}

function readStore() {
  try {
    const saved = JSON.parse(localStorage.getItem(EVENTS_STORE) ?? "null");
    if (typeof saved === "object" && saved !== null) return saved;
  } catch { /* blocked or damaged */ }
  return {};
}

function storeEvents() {
  try {
    localStorage.setItem(EVENTS_STORE, JSON.stringify({ ...(events.linked ? readStore() : events.filters), pageSize: events.pageSize }));
  } catch { /* storage blocked: the filters last until the page is left */ }
}

function restoreFilters(saved) {
  const f = events.filters;
  for (const key of ["range", "from", "to", "participant", "text"]) if (typeof saved[key] === "string") f[key] = saved[key];
  if (typeof saved.room === "string") f.room = saved.room;
  if (Array.isArray(saved.kinds)) f.kinds = saved.kinds.filter(k => typeof k === "string");
}

/** Puts the filters in their controls. */
function showFilters() {
  const f = events.filters;
  $("eventRange").value = f.range;
  if ($("eventRange").selectedIndex < 0) $("eventRange").value = f.range = "";
  $("eventFrom").value = f.from;
  $("eventTo").value = f.to;
  $("eventParticipant").value = f.participant;
  $("eventText").value = f.text;
  $("eventPageSize").value = events.pageSize;
  showEventRooms();
  showEventKinds();
  showFiltered();
}

/** Whether any filter narrows the list. */
function activeFilters() {
  const f = events.filters;
  return [f.range && (f.range !== "custom" || f.from || f.to), f.room, f.kinds.length, f.participant.trim(), f.text.trim()].some(Boolean);
}

function showFiltered() {
  const f = events.filters, on = activeFilters();
  $("eventFiltered").hidden = !on;
  $("clearEventFilters").disabled = !on && f.range === "";
  for (const label of $("eventFilters").querySelectorAll("[data-custom]")) label.hidden = f.range !== "custom";
  for (const [id, set] of [["eventRange", f.range], ["eventFrom", f.from], ["eventTo", f.to], ["eventRoom", f.room],
    ["eventKindsLabel", f.kinds.length], ["eventParticipant", f.participant.trim()], ["eventText", f.text.trim()]]) {
    $(id).classList.toggle("on", Boolean(set));
  }
  $("eventScope").textContent = f.room ? `· ${eventRoomName(f.room)}` : "· all rooms";
}

const eventRoomName = id => events.choices.rooms.find(r => r.id === id)?.name ?? short(id);

function showEventRooms() {
  const rooms = [...events.choices.rooms];
  const chosen = events.filters.room;
  if (chosen && !rooms.some(r => r.id === chosen)) rooms.unshift({ id: chosen, name: short(chosen), deleted: false }); // not in the log (yet)
  // Rooms may share a name (a web room made again and again): those also show the start of their id.
  const names = new Map();
  for (const r of rooms) names.set(r.name, (names.get(r.name) ?? 0) + 1);
  const option = r => `<option value="${escapeHtml(r.id)}">${escapeHtml(r.name)}${names.get(r.name) > 1 ? ` (${short(r.id)})` : ""}</option>`;
  const gone = rooms.filter(r => r.deleted);
  $("eventRoom").innerHTML = `<option value="">all rooms</option>${rooms.filter(r => !r.deleted).map(option).join("")}` +
    (gone.length ? `<optgroup label="Deleted rooms">${gone.map(option).join("")}</optgroup>` : "");
  $("eventRoom").value = chosen;
}

function showEventKinds() {
  const chosen = new Set(events.filters.kinds);
  const kinds = [...new Set([...events.choices.kinds, ...events.filters.kinds.filter(k => k.includes("."))])].sort();
  const groups = [...new Set([...kinds.map(k => k.split(".")[0]), ...events.filters.kinds.filter(k => !k.includes("."))])].sort();
  const box = (value, label, inGroup) => `<label${inGroup === undefined ? ` class="group"` : ""}><input type="checkbox" value="${escapeHtml(value)}"` +
    `${chosen.has(value) || inGroup ? " checked" : ""}${inGroup ? " disabled" : ""}> ${escapeHtml(label)}</label>`;
  $("eventKindList").innerHTML = groups.map(g => box(g, `${g}: all`) +
    kinds.filter(k => k.startsWith(`${g}.`)).map(k => box(k, k.slice(g.length + 1), chosen.has(g))).join("")).join("");
  const names = events.filters.kinds;
  $("eventKindsLabel").textContent = names.length === 0 ? "all types" : names.length === 1 ? names[0] + (names[0].includes(".") ? "" : ": all") : `${names.length} types`;
}

/** The types and rooms to choose from; new ones appear, but not under someone using the filters. */
async function loadEventChoices() {
  let choices;
  try { choices = await request("GET", "/api/admin/events/choices"); } catch { return; }
  if (JSON.stringify(choices) === JSON.stringify(events.choices)) return;
  if ($("eventKinds").open || $("eventRoom") === document.activeElement) return; // next time
  events.choices = choices;
  showEventRooms();
  showEventKinds();
  showFiltered();
  if (events.page) renderEvents(); // deleted rooms now have names
}

/** The time range as the server takes it: from that moment on, and before the other. */
function eventTimes() {
  const f = events.filters, ago = ms => new Date(Date.now() - ms);
  const at = text => { const d = new Date(text); return text && !isNaN(d) ? d : null; };
  switch (f.range) {
    case "hour": return { from: ago(3600e3) };
    case "day": return { from: ago(24 * 3600e3) };
    case "week": return { from: ago(7 * 24 * 3600e3) };
    case "today": { const d = new Date(); d.setHours(0, 0, 0, 0); return { from: d }; }
    case "custom": { const to = at(f.to); return { from: at(f.from), to: to && new Date(to.getTime() + 60e3) }; } // its whole minute
    default: return {};
  }
}

/** Loads a page: "newest", "newer", "older" or "oldest"; without one, refreshes the page shown. */
async function loadEvents(page) {
  const shown = events.page?.events ?? [];
  if (!page && events.loading) return; // a slow answer: do not pile refreshes up behind it
  if (!page && events.newest) page = "newest";
  if (shown.length === 0) page = "newest";
  const f = events.filters, { from, to } = eventTimes(), params = new URLSearchParams({ limit: events.pageSize });
  if (f.room) params.set("room", f.room);
  if (from) params.set("from", from.toISOString());
  if (to) params.set("to", to.toISOString());
  for (const kind of f.kinds) params.append("kind", kind);
  if (f.participant.trim()) params.set("participant", f.participant.trim());
  if (f.text.trim()) params.set("text", f.text.trim());
  if (page === "newer") params.set("after", shown[0].id);
  else if (page === "older") params.set("before", shown[shown.length - 1].id);
  else if (page === "oldest") params.set("oldest", "true");
  else if (!page) params.set("before", shown[0].id + 1); // the same rows again
  const request_ = ++events.request;
  events.abort?.abort();
  events.abort = new AbortController();
  events.loading = true;
  let result;
  try {
    result = await request("GET", `/api/admin/events?${params}`, undefined, events.abort.signal);
  } catch (e) {
    if (request_ === events.request && e.status !== 401) $("eventPosition").textContent = `Could not load the events: ${e.message}`;
    return;
  } finally {
    if (request_ === events.request) events.loading = false;
  }
  if (request_ !== events.request) return; // the filters or the page changed meanwhile
  if (page) {
    events.page = result;
    events.newest = result.newer === 0;
    renderEvents();
  } else if (result.events[0]?.id === shown[0].id) {
    events.page = { events: shown, newer: result.newer, total: result.total };
  }
  showEventPosition();
}

function renderEvents() {
  setHtml($("events").tBodies[0], events.page.events.map(e => `
    <tr>
      <td>${dateTime(e.at)}</td>
      <td>${escapeHtml(e.kind)}</td>
      <td>${e.roomId ? escapeHtml(eventRoomName(e.roomId)) : ""}</td>
      <td class="id" title="${e.participantId ?? ""}">${short(e.participantId)}</td>
      <td class="detail">${escapeHtml(e.text)}</td>
    </tr>`).join("") || `<tr><td colspan="5" class="hint">${activeFilters() ? "No events match the filters." : "No events."}</td></tr>`);
}

function showEventPosition() {
  const { events: shown, newer, total } = events.page;
  const last = newer + shown.length, n = value => value.toLocaleString();
  $("eventPosition").textContent = total === 0 ? "" : `${n(newer + 1)}–${n(last)} of ${n(total)}`;
  for (const button of document.querySelectorAll("[data-page]")) {
    button.disabled = button.dataset.page.startsWith("new") ? newer === 0 : last >= total;
  }
}

/** The filters or the page size changed: back to the newest page. */
function eventsChanged() {
  storeEvents();
  showAddress();
  showFiltered();
  events.newest = true;
  loadEvents("newest");
}

function onEventFilter(event) {
  const f = events.filters, control = event.target;
  if (control.closest("#eventKindList")) {
    const group = !control.value.includes(".");
    f.kinds = control.checked
      ? [...f.kinds.filter(k => !group || !k.startsWith(`${control.value}.`)), control.value].sort()
      : f.kinds.filter(k => k !== control.value);
    showEventKinds();
    $("eventKindList").querySelector(`input[value="${CSS.escape(control.value)}"]`)?.focus();
  } else {
    const changed = { eventRange: "range", eventFrom: "from", eventTo: "to", eventParticipant: "participant", eventText: "text" }[control.id];
    if (changed) f[changed] = control.value;
    else if (control.id === "eventRoom") f.room = control.value;
  }
  showFiltered();
  clearTimeout(eventTyping);
  eventTyping = setTimeout(eventsChanged, control.matches("input:not([type=checkbox])") ? 300 : 0); // once typing pauses
}

/** After a link, the address goes on saying what is shown (but for the two text filters). */
function showAddress() {
  if (!events.linked) return;
  const f = events.filters, params = new URLSearchParams({ room: f.room });
  if (f.range === "custom") for (const key of ["from", "to"]) if (f[key]) params.set(key, f[key]);
  for (const kind of f.kinds) params.append("kind", kind);
  history.replaceState(null, "", `#/events?${params}`);
}

function clearEventFilters() {
  clearTimeout(eventTyping);
  events.filters = { ...NO_FILTERS, kinds: [] };
  showFilters();
  eventsChanged();
}

// ---------------------------------------------------------------------------------------------- wiring

$("eventFilters").oninput = onEventFilter;
$("eventFilters").onsubmit = event => event.preventDefault();
$("clearEventFilters").onclick = clearEventFilters;
$("eventPageSize").onchange = () => { events.pageSize = Number($("eventPageSize").value); eventsChanged(); };
for (const button of document.querySelectorAll("[data-page]")) button.onclick = () => loadEvents(button.dataset.page);
// The types menu closes on a click elsewhere or Esc, like a drop-down.
document.addEventListener("click", event => { if (!event.target.closest("#eventKinds")) $("eventKinds").open = false; });
$("eventKinds").onkeydown = event => { if (event.key === "Escape") { $("eventKinds").open = false; $("eventKindsLabel").focus(); } };
