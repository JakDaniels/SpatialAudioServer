// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The map's Recorded view: how people moved in a period of the past, with a time slider and playback, or where
// they spent their time (heat.js). map.js draws what
// scene() returns, each time changed() is called.

import { $, dateTime, escapeHtml, request, setHtml } from "./lib.js";

const replay = {
  room: null,
  changed: () => {},
  asked: 0,
  searched: false,    // the first period shown was empty, and the last one with people was looked for
  reply: null,        // GET /api/admin/rooms/{id}/paths
  people: [],         // the reply's, with joined and left in ms and the key of the person: the same when they come back
  hidden: new Set(),  // keys
  extent: null,       // every point of those shown; another object when it changes
  from: 0, to: 0, at: 0, // ms
  frame: 0,           // requestAnimationFrame's; 0: not playing
};

const HOUR = 3_600_000;
const span = () => Number($("replaySpan").value) * 60_000;

export function open(room, changed) {
  Object.assign(replay, { room, changed, searched: false, reply: null, people: [], hidden: new Set(), extent: null });
  load(Date.now() - span());
}

export function close() {
  pause();
  replay.asked++;
  replay.room = replay.reply = null;
}

async function load(from) {
  if (!Number.isFinite(from)) return;
  pause();
  const asked = ++replay.asked;
  from = Math.floor(Math.min(Math.max(from, 0), Date.now() - 60_000));
  const to = Math.min(from + span(), Date.now());
  const local = new Date(from - new Date(from).getTimezoneOffset() * 60_000).toISOString();
  $("replayFrom").value = local.slice(0, 16);
  setHtml($("replayNote"), "Loading…");
  let reply;
  try {
    reply = await request("GET", `/api/admin/rooms/${encodeURIComponent(replay.room)}/paths?from=${from}&to=${to}`);
  } catch (e) {
    if (asked === replay.asked) setHtml($("replayNote"), escapeHtml(e.message));
    return;
  }
  if (asked !== replay.asked) return;
  if (!reply.people.length && reply.earlier && !replay.searched) {
    replay.searched = true;
    return load(endingAt(reply.earlier));
  }
  replay.searched = true;
  Object.assign(replay, { reply, from: reply.from, to: reply.to, at: reply.to });
  replay.people = reply.people.map(p => ({ ...p, key: p.externalId ?? p.id, joined: Date.parse(p.joinedAt), left: p.leftAt ? Date.parse(p.leftAt) : Infinity }));
  $("replayTime").min = replay.from;
  $("replayTime").max = replay.to;
  renderPeople();
  setExtent();
  moveTo(replay.to);
}

const endingAt = when => Date.parse(when) + 60_000 - span();

/** Whose paths to show: one tick box for each person, however often they came. */
function renderPeople() {
  const people = new Map(replay.people.map(p => [p.key, p.displayName]));
  setHtml($("replayPeople"), people.size === 0 ? "" : [...people].sort((a, b) => a[1].localeCompare(b[1])).map(([key, name]) =>
    `<label class="check"><input type="checkbox" value="${escapeHtml(key)}"${replay.hidden.has(key) ? "" : " checked"}> ${escapeHtml(name)}</label>`).join(""));
  $("replayWho").hidden = people.size === 0;
  const { reply } = replay, notes = [];
  if (!people.size) {
    notes.push("Nobody was recorded here in this period.");
    if (reply.earlier) notes.push(`<button class="small" type="button" data-from="${endingAt(reply.earlier)}">Before it: ${escapeHtml(dateTime(reply.earlier))}</button>`);
    if (reply.later) notes.push(`<button class="small" type="button" data-from="${Date.parse(reply.later) - 1000}">After it: ${escapeHtml(dateTime(reply.later))}</button>`);
  }
  if (reply.spacingSeconds) notes.push(`A lot of movement: shown to the nearest ${reply.spacingSeconds} seconds.`);
  if (!reply.recording) notes.push("Paths are not being recorded now (Storage:RecordPaths is off).");
  setHtml($("replayNote"), notes.join(" "));
}

function setExtent() {
  replay.extent = replay.people.filter(p => !replay.hidden.has(p.key)).flatMap(p => p.points);
}

// ---------------------------------------------------------------------------------------------- a moment in time

/** How many points are no later than a time. */
function countUntil(points, time) {
  let low = 0, high = points.length;
  while (low < high) {
    const middle = (low + high) >> 1;
    if (points[middle][0] <= time) low = middle + 1; else high = middle;
  }
  return low;
}

const isHeat = () => $("replayShow").value === "heat";
const jumpFor = spacing => 50 + 20 * spacing; // thinned out, a walk has longer steps

/** Who was where at the chosen moment, or where they all spent the period, for map.js to draw; null before anything has loaded. */
export function scene() {
  if (!replay.reply) return null;
  if (isHeat()) {
    const { from, to, extent } = replay, spacing = replay.reply.spacingSeconds;
    const stays = replay.people.filter(p => !replay.hidden.has(p.key)).map(p => ({ key: p.key, name: p.displayName, left: p.left, points: p.points }));
    return { people: [], extent, heat: { stays, from, to, spacing, jump: jumpFor(spacing) } };
  }
  const { at } = replay, minutes = Number($("replayTrail").value), keep = minutes ? minutes * 60_000 : Math.max(1, replay.to - replay.from);
  const spacing = replay.reply.spacingSeconds, jump = jumpFor(spacing);
  const people = [];
  for (const p of replay.people) {
    const count = countUntil(p.points, at), gone = at > p.left;
    if (count === 0 || at < p.joined - 1000 || replay.hidden.has(p.key) || (gone && at - p.left > keep)) continue;
    const here = p.points[count - 1], next = p.points[count];
    let [, x, y, z] = here;
    // Between two points of a walk: part of the way, so that they do not hop.
    if (!gone && next && next[0] - here[0] <= 2500 + spacing * 2000 && Math.hypot(next[1] - x, next[2] - y) <= jump) {
      const part = (at - here[0]) / (next[0] - here[0]);
      x += (next[1] - x) * part; y += (next[2] - y) * part; z += (next[3] - z) * part;
    }
    people.push({
      id: p.id, displayName: p.displayName, externalId: p.externalId, position: { x, y, z }, facing: null, talking: false, muted: false, gone,
      trail: p.points.slice(countUntil(p.points, at - keep - 1), count),
    });
  }
  return { people, now: at, keep, jump, extent: replay.extent };
}

function moveTo(time) {
  replay.at = Math.min(Math.max(time, replay.from), replay.to);
  $("replayTime").value = replay.at;
  const text = new Date(replay.at).toLocaleString(undefined, replay.to - replay.from > 12 * HOUR
    ? { weekday: "short", hour: "2-digit", minute: "2-digit", second: "2-digit" } : { hour: "2-digit", minute: "2-digit", second: "2-digit" });
  $("replayNow").textContent = text;
  $("replayTime").setAttribute("aria-valuetext", text);
  replay.changed();
}

// ---------------------------------------------------------------------------------------------- playing

function play() {
  if (!replay.reply || replay.from >= replay.to) return;
  if (replay.at >= replay.to) replay.at = replay.from;
  $("replayPlay").textContent = "Pause";
  let last = performance.now(), due = 0;
  const step = now => {
    replay.frame = requestAnimationFrame(step);
    if (now < due) return;
    // Not more than half a second at once: the browser tab was in the background.
    const passed = Math.min(now - last, 500), started = performance.now();
    last = now;
    moveTo(replay.at + passed * Number($("replaySpeed").value));
    due = now + Math.max(40, (performance.now() - started) * 3); // long trails take longer to draw: leave time for the rest
    if (replay.at >= replay.to) pause();
  };
  replay.frame = requestAnimationFrame(step);
}

function pause() {
  cancelAnimationFrame(replay.frame);
  replay.frame = 0;
  $("replayPlay").textContent = "Play";
}

// ---------------------------------------------------------------------------------------------- wiring

$("replayPlay").onclick = () => replay.frame ? pause() : play();
$("replayTime").oninput = () => { const time = Number($("replayTime").value); pause(); if (replay.reply) moveTo(time); };
$("replayFrom").onchange = () => load(new Date($("replayFrom").value).getTime());
$("replaySpan").onchange = () => load(replay.reply ? replay.from : Date.now() - span());
$("replayEarlier").onclick = () => load((replay.reply ? replay.from : Date.now()) - span());
$("replayLater").onclick = () => load((replay.reply ? replay.from : Date.now()) + span());
$("replayShow").onchange = () => {
  pause();
  $("replayControls").hidden = isHeat();
  replay.changed();
};
$("replayTrail").onchange = () => replay.changed();
$("replayNote").onclick = event => { const button = event.target.closest("[data-from]"); if (button) load(Number(button.dataset.from)); };

function showHidden() {
  setExtent();
  replay.changed();
}
$("replayPeople").onchange = event => {
  if (event.target.checked) replay.hidden.delete(event.target.value); else replay.hidden.add(event.target.value);
  showHidden();
};
for (const [id, checked] of [["replayAll", true], ["replayNone", false]]) {
  $(id).onclick = () => {
    for (const box of $("replayPeople").querySelectorAll("input")) box.checked = checked;
    replay.hidden = new Set(checked ? [] : replay.people.map(p => p.key));
    showHidden();
  };
}
