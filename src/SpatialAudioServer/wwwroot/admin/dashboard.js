// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The Dashboard (#/dashboard), the first page: how busy the server is now (every 2 s), what needs attention, and the
// load over time (the server records it whether or not anyone is looking: Monitoring/LoadMonitor).

import { $, dateTime, escapeHtml, poll, request, setHtml, setTitle } from "./lib.js";
import { TimeChart } from "./chart.js";

const RANGE_STORE = "sas.admin.dashboard.range";
const RANGES = ["hour", "day", "week", "month", "year"];
const MOST_PROBLEMS = 8;

const number = (value, digits = 0) => value.toLocaleString(undefined, { maximumFractionDigits: digits });
const percent = value => `${number(value, value < 10 ? 1 : 0)}%`;
const count = value => number(value, 1);
const bits = value => value >= 1e6 ? `${number(value / 1e6, value < 1e7 ? 1 : 0)} Mbit/s` : `${number(value / 1e3)} kbit/s`;
const bytes = value => value >= 2 ** 30 ? `${number(value / 2 ** 30, 1)} GB` : `${number(value / 2 ** 20)} MB`;

const CHARTS = [
  { title: "Processors", format: percent, most: 100, least: 10, series: [["machineCpu", "whole machine"], ["cpu", "this server"]] },
  { title: "People", format: count, least: 4, whole: true, series: [["people", "in rooms"], ["talking", "talking"]] },
  { title: "Voice data", format: bits, least: 1e5, series: [["netOut", "sent"], ["netIn", "received"]] },
  { title: "Rooms in use", format: count, least: 4, whole: true, series: [["rooms", "with someone in them"]] },
  { title: "Poor connections", format: percent, most: 100, least: 10, series: [["poor", "share of the people connected"]] },
  { title: "Memory of this server", format: bytes, least: 2 ** 28, binary: true, series: [["memory", "in use"]] },
];
const FORMATS = { cpu: percent, machineCpu: percent, memory: bytes, people: count, talking: count, rooms: count, netIn: bits, netOut: bits, poor: percent };
const COLUMNS = [["machineCpu", "Processors, machine"], ["cpu", "Processors, server"], ["memory", "Memory"], ["people", "People"],
  ["talking", "Talking"], ["rooms", "Rooms in use"], ["netIn", "Received"], ["netOut", "Sent"], ["poor", "Poor connections"]];

let stop = [];
let stopHistory = () => {};
let range = "hour";
let history_ = null;      // the series shown
let historyRequest = 0;   // the latest; answers to earlier ones are dropped
let charts = null;
let highest = { today: {}, week: {} };

export function show() {
  hide();
  setTitle("Dashboard");
  nextNow = 0;
  charts ??= CHARTS.map(c => new TimeChart($("charts"), c, openEvents));
  try { range = localStorage.getItem(RANGE_STORE) ?? range; } catch { /* storage blocked */ }
  if (!RANGES.includes(range)) range = "hour";
  stop = [poll(2000, loadNow), poll(60000, loadHighest), poll(10000, loadEvents)];
  showRange();
}

export function hide() {
  for (const end of stop) end();
  stop = [];
  stopHistory();
  stopHistory = () => {};
  historyRequest++;
}

// ---------------------------------------------------------------------------------------------- now

let loadingNow = false;
let nextNow = 0; // no new figures before this (performance.now())

async function loadNow() {
  if (loadingNow || performance.now() < nextNow) return;
  loadingNow = true;
  try {
    const dashboard = await request("GET", "/api/admin/dashboard");
    renderNow(dashboard);
    const slow = dashboard.secondsToNext > 2;
    nextNow = slow ? performance.now() + 4000 : 0; // often enough for the server to see that someone is looking
    $("dashboardUpdated").textContent = slow ? `The machine is busy: new figures only every ${dashboard.secondsToNext} s.` : "";
  } catch (e) {
    if (e.status !== 401) $("dashboardUpdated").textContent = "The server does not answer; these figures are old.";
  } finally {
    loadingNow = false;
  }
}

function renderNow(dashboard) {
  const { now, storedRooms, limits, problems, rooms, server: s } = dashboard;
  if (now) {
    tile("machineCpu", now.machineCpu === null ? "–" : percent(now.machineCpu), now.cpu === null ? "" : `this server ${percent(now.cpu)}`);
    tile("memory", bytes(now.memory), `the machine has ${bytes(s.machineMemory)}`);
    tile("people", count(now.people), `${count(now.talking)} talking · room for ${number(limits.maxParticipantsTotal)}`);
    tile("rooms", count(now.rooms), `of ${number(storedRooms)} · at most ${number(limits.maxRooms)}`);
    tile("netOut", bits(now.netOut ?? 0), `received ${bits(now.netIn ?? 0)}`);
    tile("poor", now.poor === null ? "–" : percent(now.poor), now.poor === null ? "nobody connected" : "lost sound or long delay");
  }

  const more = problems.length - MOST_PROBLEMS;
  setHtml($("problems"), problems.length === 0
    ? `<p class="all-well"><span class="state good" aria-hidden="true">✓</span> Nothing needs attention.</p>`
    : `<ul>${problems.slice(0, MOST_PROBLEMS).map(p => `<li><span class="state ${p.severity}">${p.severity === "bad" ? "✕ Problem" : "▲ Warning"}</span>
        <span>${p.room ? `<a href="#/rooms/${p.room}">${escapeHtml(p.roomName)}</a> · ` : ""}${p.connection
          ? `<a href="#/connections/${p.connection}">${escapeHtml(p.text)}</a>` : escapeHtml(p.text)}</span></li>`).join("")}</ul>
      ${more > 0 ? `<p class="hint">and ${more} more</p>` : ""}`);

  setHtml($("busiestRooms").tBodies[0], rooms.map(r => `<tr>
      <td><a href="#/rooms/${r.id}">${escapeHtml(r.name)}</a></td>
      <td class="num">${r.people} of ${r.maxPeople}</td><td class="num">${r.talking}</td>
      <td class="num">${r.poor ? `<span class="state poor">▲</span> ${r.poor}` : "0"}</td>
      <td class="num">${number(r.netIn / 1e3)} / ${number(r.netOut / 1e3)} kbit/s</td></tr>`).join("")
    || `<tr><td colspan="5" class="hint">Nobody is in a room.</td></tr>`);

  const facts = [
    ["Version", escapeHtml(s.version.split("+")[0])],
    ["Running since", dateTime(s.startedAt)],
    ["GStreamer", escapeHtml(s.gstreamer ?? "off")],
    ["Processors", s.processors],
    ["Disk with the database", s.diskFree === null ? "not known" : `${bytes(s.diskFree)} free of ${bytes(s.diskSize)}`],
    ["Database", bytes(s.databaseSize)],
    ["HTTPS certificate", s.certificateExpires ? `until ${new Date(s.certificateExpires).toLocaleDateString()}` : "not used"],
    ["Failed sign-ins, 24 hours", s.failedSignIns ? `<a href="#/events?kind=admin.login-failed">${number(s.failedSignIns)}</a>` : "none"],
  ];
  setHtml($("serverFacts"), facts.map(([name, value]) => `<dt>${name}</dt><dd>${value}</dd>`).join(""));
  setHtml($("keyUse").tBodies[0], s.apiKeys.map(k => `<tr><td class="detail">${escapeHtml(k.label)}</td>
      <td>${k.lastUsedAt ? dateTime(k.lastUsedAt) : "never"}</td><td>${k.expiresAt ? dateTime(k.expiresAt) : "never"}</td></tr>`).join("")
    || `<tr><td colspan="3" class="hint">None stored.</td></tr>`);
}

function tile(key, value, note) {
  const box = $("tiles").querySelector(`[data-tile="${key}"]`);
  box.querySelector(".value").textContent = value;
  box.querySelector(".note").textContent = note;
}

// ---------------------------------------------------------------------------------------------- highest values

async function loadHighest() {
  const midnight = new Date();
  midnight.setHours(0, 0, 0, 0);
  const since = time => request("GET", `/api/admin/load/highest?since=${encodeURIComponent(time.toISOString())}`);
  try {
    const [today, week] = await Promise.all([since(midnight), since(new Date(Date.now() - 7 * 86400e3))]);
    highest = { today, week };
  } catch { return; } // the next one
  for (const box of $("tiles").children) {
    const key = box.dataset.tile, line = (label, peak, when) => peak
      ? `<a href="${eventsAddress(peak.at, peak.step)}" title="Events at that time">${label} ${FORMATS[key](peak.value)}, ${when(new Date(peak.at * 1000))}</a>` : "";
    const clock = { hour: "2-digit", minute: "2-digit" };
    setHtml(box.querySelector(".highest"),
      line("Highest today", highest.today[key], d => d.toLocaleTimeString([], clock)) +
      line("7 days", highest.week[key], d => d.toLocaleString([], { weekday: "short", ...clock })));
  }
}

// ---------------------------------------------------------------------------------------------- over time

function showRange() {
  for (const input of document.querySelectorAll("[name=loadRange]")) input.checked = input.value === range;
  stopHistory();
  $("charts").classList.add("loading"); // the old graphs stay, faded, until the new ones are there
  stopHistory = poll(range === "hour" ? 10000 : 60000, loadHistory);
}

async function loadHistory() {
  const request_ = ++historyRequest;
  let series;
  try { series = await request("GET", `/api/admin/load?range=${range}`); } catch { return; }
  if (request_ !== historyRequest) return;
  history_ = series;
  $("charts").classList.remove("loading");
  for (const chart of charts) chart.update(series, range);
  renderTable();
}

/** The same figures as a table, made only while it is open. */
function renderTable() {
  if (!$("loadTable").open || !history_) return;
  const { at, metrics } = history_;
  const cell = (key, i) => {
    const average = metrics[key].average[i], most = metrics[key].highest[i], f = FORMATS[key];
    return average === null ? "–" : f(average) === f(most) ? f(average) : `${f(average)} (${f(most)})`;
  };
  setHtml($("loadRows").tHead, `<tr><th>From</th>${COLUMNS.map(c => `<th>${c[1]}</th>`).join("")}</tr>`);
  setHtml($("loadRows").tBodies[0], at.map((t, i) => `<tr><td>${dateTime(t * 1000)}</td>${COLUMNS.map(c => `<td class="num">${cell(c[0], i)}</td>`).join("")}</tr>`)
    .reverse().join(""));
}

/** The events around a point of a graph. The Events page filters by whole minutes. */
function eventsAddress(at, step) {
  const local = seconds => {
    const d = new Date(seconds * 1000);
    return new Date(d.getTime() - d.getTimezoneOffset() * 60e3).toISOString().slice(0, 16);
  };
  return `#/events?${new URLSearchParams({ from: local(at - (step < 60 ? 60 : 0)), to: local(at + step + (step < 60 ? 60 : -60)) })}`;
}

const openEvents = (at, step) => { location.hash = eventsAddress(at, step); };

// ---------------------------------------------------------------------------------------------- recent events

async function loadEvents() {
  let page;
  try { page = await request("GET", "/api/admin/events?limit=8"); } catch { return; }
  setHtml($("recentEvents").tBodies[0], page.events.map(e =>
    `<tr><td>${dateTime(e.at)}</td><td>${escapeHtml(e.kind)}</td><td class="detail">${escapeHtml(e.text)}</td></tr>`).join("")
    || `<tr><td colspan="3" class="hint">No events.</td></tr>`);
}

// ---------------------------------------------------------------------------------------------- wiring

$("loadRange").onchange = event => {
  range = event.target.value;
  try { localStorage.setItem(RANGE_STORE, range); } catch { /* until the page is left */ }
  showRange();
};
$("loadTable").ontoggle = renderTable;
