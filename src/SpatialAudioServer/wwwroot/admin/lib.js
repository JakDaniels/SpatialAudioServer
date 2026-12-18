// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// What every admin page uses: requests, regular refreshing, and small helpers. See admin.js for how the pages fit
// together. No build step, no libraries.

export const $ = id => document.getElementById(id);
export const escapeHtml = s => String(s ?? "").replace(/[&<>"']/g, c => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" })[c]);
export const dateTime = iso => iso ? new Date(iso).toLocaleString() : "";
export const short = id => id ? String(id).slice(0, 8) : "";

/** Sets an element's content only when it differs, so a refresh does not disturb focus, a selection or a click. */
export function setHtml(element, html) {
  if (element.renderedHtml === html) return;
  element.renderedHtml = html;
  element.innerHTML = html;
}

export const setTitle = page => { document.title = `${page} · Spatial Audio Admin`; };

// ---------------------------------------------------------------------------------------------- requests

export class HttpError extends Error {
  constructor(status, message) { super(message); this.status = status; }
}

/** What admin.js does when the server says the session has ended. */
export const session = { ended: () => {} };

/** signal: an AbortSignal, to give the request up (it then throws an AbortError). */
export async function request(method, path, body, signal) {
  const response = await fetch(path, {
    method,
    headers: body === undefined ? {} : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
    credentials: "same-origin",
    signal,
  });
  if (response.status === 401 && !path.startsWith("/api/admin/login")) {
    session.ended();
    throw new HttpError(401, "Not signed in.");
  }
  if (!response.ok) {
    let text = await response.text();
    try { const problem = JSON.parse(text); text = problem.detail ?? problem.title ?? text; } catch { /* plain text */ }
    throw new HttpError(response.status, text || `${method} ${path}: ${response.status}`);
  }
  return response.status === 204 ? null : response.json();
}

/** Tells the user that something they asked for failed (the sign-in form says enough about an ended session). */
export const report = e => { if (e.status !== 401) alert(e.message); };

// ---------------------------------------------------------------------------------------------- refreshing

const polls = new Set();

/** Runs fn now and every ms, except while the browser tab is in the background. Returns the function that stops it. */
export function poll(ms, fn) {
  const run = () => { if (!document.hidden) fn(); };
  const timer = setInterval(run, ms);
  polls.add(run);
  fn();
  return () => { clearInterval(timer); polls.delete(run); };
}

document.addEventListener("visibilitychange", () => { if (!document.hidden) polls.forEach(run => run()); });

// ---------------------------------------------------------------------------------------------- the server

export const server = { status: null }; // GET /api/status, kept up to date by admin.js

/** Calls fn with the server's status, once it is known. */
export function whenStatus(fn) {
  if (server.status) fn(server.status);
  else document.addEventListener("server-status", () => fn(server.status), { once: true });
}

// ---------------------------------------------------------------------------------------------- copying

// The Clipboard API needs a secure context (HTTPS or localhost); over plain HTTP on the LAN fall back to a
// hidden text area and execCommand("copy").
export async function copyText(text) {
  try {
    if (navigator.clipboard && window.isSecureContext) { await navigator.clipboard.writeText(text); return true; }
  } catch { /* fall through */ }
  const area = document.createElement("textarea");
  area.value = text;
  area.setAttribute("readonly", "");
  area.style.position = "fixed";
  area.style.opacity = "0";
  // Inside an open modal dialog, since the rest of the page is inert then.
  (document.querySelector("dialog[open]") ?? document.body).appendChild(area);
  area.select();
  let ok = false;
  try { ok = document.execCommand("copy"); } catch { ok = false; }
  area.remove();
  return ok;
}

/** Briefly shows the outcome on the button itself, then puts its label back. */
export function flash(button, text) {
  clearTimeout(button.flashTimer);
  button.flashLabel ??= button.textContent;
  button.textContent = text;
  button.flashTimer = setTimeout(() => { button.textContent = button.flashLabel; }, 1500);
}
