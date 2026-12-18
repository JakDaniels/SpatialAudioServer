// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

// Light or dark: the browser's own setting, unless one was chosen here. The choice is kept in this browser and shared by
// the web client and the admin pages. Loaded in the <head>, before the page is drawn, and not as a module (those run
// later), so that the page never flashes in the other colours. client.css does the rest (color-scheme, light-dark()).
(() => {
  const STORE = "sas.theme", root = document.documentElement;
  let choice = "";

  function apply(theme) {
    choice = theme === "light" || theme === "dark" ? theme : ""; // "": as the browser
    if (choice) root.dataset.theme = choice; else delete root.dataset.theme;
    for (const select of document.querySelectorAll("select[data-theme-choice]")) select.value = choice;
  }

  function stored() {
    try { return localStorage.getItem(STORE); } catch { return null; } // storage blocked
  }

  apply(stored());
  document.addEventListener("DOMContentLoaded", () => {
    apply(choice); // now the drop-downs exist
    for (const select of document.querySelectorAll("select[data-theme-choice]")) {
      select.addEventListener("change", () => {
        apply(select.value);
        try {
          if (choice) localStorage.setItem(STORE, choice); else localStorage.removeItem(STORE);
        } catch { /* it lasts until the page is left */ }
      });
    }
  });
  // Chosen in another tab (key null: all of the storage was cleared).
  addEventListener("storage", event => { if (event.key === STORE || event.key === null) apply(stored()); });
})();
