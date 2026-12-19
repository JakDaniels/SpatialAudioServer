// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// The admin pages: one HTML page that swaps its content. The part of the address after "#" says which page is shown
// (#/dashboard, #/rooms/<id>/acoustics, #/events…), so Back, reload and bookmarks work. Here: signing in, the menu, the
// status line and choosing the page. Each page is a module with show(parameters) and hide(), and refreshes what it shows
// only while it is shown; they use the control API (/api/rooms…) and the admin-only endpoints (/api/admin/…).
//
// To add a page: a <section class="page" id="page-…"> and a menu entry in index.html, a module, and its address in find().

import { $, poll, request, server, session } from "./lib.js";
import * as connections from "./connections.js";
import * as dashboard from "./dashboard.js";
import * as events from "./events.js";
import * as room from "./room.js";
import * as rooms from "./rooms.js";

let signedIn = false;
let current = null;       // the address shown: { page, section, menu, key, params }
let stopStatus = () => {};

// ---------------------------------------------------------------------------------------------- pages

/** The page for an address, or null for one that means nothing. */
function find(hash) {
  const [path, query] = hash.replace(/^#\/?/, "").split("?");
  let parts;
  try { parts = path.split("/").filter(Boolean).map(decodeURIComponent); } catch { return null; }
  const [first, id, tab] = parts;
  if (first === "dashboard" && parts.length === 1) return { page: dashboard, section: "dashboard", menu: "dashboard", key: "dashboard" };
  if (first === "rooms" && parts.length === 1) return { page: rooms, section: "rooms", menu: "rooms", key: "rooms" };
  if (first === "rooms" && parts.length <= 3) return { page: room, section: "room", menu: "rooms", key: `room ${id}`, params: { id, tab } };
  if (first === "connections" && parts.length <= 2) {
    return { page: connections, section: "connections", menu: "connections", key: "connections", params: { id } };
  }
  if (first === "events" && parts.length === 1) {
    return { page: events, section: "events", menu: "events", key: "events", params: new URLSearchParams(query ?? "") };
  }
  return null;
}

function navigate() {
  if (!signedIn) return; // the address is kept, and opened after signing in
  const next = find(location.hash);
  if (!next) { location.replace("#/dashboard"); return; }
  const previous = current;
  if (previous && previous.page !== next.page) previous.page.hide();
  current = next;
  for (const section of document.querySelectorAll(".page")) section.hidden = section.id !== `page-${next.section}`;
  for (const link of $("menu").querySelectorAll("a")) {
    if (link.dataset.menu === next.menu) link.setAttribute("aria-current", "page"); else link.removeAttribute("aria-current");
  }
  openMenu(false);
  next.page.show(next.params);
  if (previous && previous.key !== next.key) { // another page, not another tab of the same one
    scrollTo(0, 0);
    $(`page-${next.section}`).querySelector("h2").focus({ preventScroll: true }); // the keyboard and screen readers follow
  }
}

/** On a narrow window the menu is folded away behind a button. */
function openMenu(open) {
  $("menu").classList.toggle("open", open);
  $("menuButton").setAttribute("aria-expanded", open);
}

// ---------------------------------------------------------------------------------------------- sign-in

function showLogin(hint) {
  signedIn = false;
  stopStatus();
  current?.page.hide();
  current = null;
  for (const dialog of document.querySelectorAll("dialog[open]")) dialog.close();
  $("app").hidden = $("logout").hidden = $("menuButton").hidden = true;
  $("login").hidden = false;
  $("loginHint").textContent = hint ?? "";
  $("serverLine").textContent = "Not signed in";
  document.title = "Spatial Audio Admin";
  $("password").focus();
}

function start() {
  signedIn = true;
  $("login").hidden = true;
  $("app").hidden = $("logout").hidden = $("menuButton").hidden = false;
  stopStatus = poll(5000, loadStatus);
  navigate();
}

async function signIn(event) {
  event.preventDefault();
  try {
    await request("POST", "/api/admin/login", { password: $("password").value });
    $("password").value = "";
    start();
  } catch (e) {
    $("loginHint").textContent = e.message;
  }
}

async function signOut() {
  await request("POST", "/api/admin/logout").catch(() => {});
  showLogin("Signed out.");
}

// Several requests may find out at once; the first one counts.
session.ended = () => { if (signedIn) showLogin("Your session has ended; sign in again."); };

// ---------------------------------------------------------------------------------------------- status line

let cpuBefore = null; // { at, seconds } for the CPU percentage

async function loadStatus() {
  let s;
  try { s = await request("GET", "/api/status"); } catch { return; } // the next one says more
  if (!signedIn) return;
  server.status = s;
  document.dispatchEvent(new Event("server-status"));
  let cpu = "";
  const now = performance.now();
  if (cpuBefore) {
    const share = (s.process.cpuSeconds - cpuBefore.seconds) / ((now - cpuBefore.at) / 1000);
    cpu = ` · CPU ${(share * 100).toFixed(0)}% of a core (${(share * 100 / s.process.processorCount).toFixed(0)}% of ${s.process.processorCount})`;
  }
  cpuBefore = { at: now, seconds: s.process.cpuSeconds };
  $("serverLine").textContent =
    `Server ${s.version.split("+")[0]} · ${s.gstreamer.version ?? "GStreamer off"} · up ${formatUptime(s.uptimeSeconds)} · ` +
    `${s.rooms} rooms, ${s.participants} participants · ${(s.process.workingSetBytes / 1048576).toFixed(0)} MB${cpu}`;
}

function formatUptime(seconds) {
  const h = Math.floor(seconds / 3600), m = Math.floor(seconds % 3600 / 60);
  return h > 0 ? `${h} h ${m} min` : `${m} min`;
}

// ---------------------------------------------------------------------------------------------- start

$("loginForm").onsubmit = signIn;
$("logout").onclick = signOut;
$("menuButton").onclick = () => openMenu($("menuButton").getAttribute("aria-expanded") !== "true");
document.addEventListener("click", event => { if (!event.target.closest("#menu, #menuButton")) openMenu(false); });
document.addEventListener("keydown", event => {
  if (event.key === "Escape" && $("menu").classList.contains("open")) { openMenu(false); $("menuButton").focus(); }
});
addEventListener("hashchange", navigate);

try {
  const s = await request("GET", "/api/admin/session");
  if (s.loggedIn) start();
  else showLogin(s.passwordSet ? "" : "No admin password is set yet: run 'SpatialAudioServer admin set-password' on the server.");
} catch (e) {
  showLogin(e.message);
}
