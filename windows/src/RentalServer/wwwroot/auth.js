// Slotify web panel: who is using the panel. The server PC (127.0.0.1) is the
// owner. Anything else is a phone: it must be paired and signed in, and only
// sees what its permissions allow. The server checks every request again;
// this file only hides what a phone can't use.
(function () {
  "use strict";

  var h = location.hostname;
  var phone = !(h === "127.0.0.1" || h === "localhost" || h === "[::1]");

  if (phone) {
    // Owner-only links go away; coins.js won't route to owner-only pages.
    document.documentElement.classList.add("is-phone");
    document.querySelectorAll(".nav [data-owner]").forEach(function (e) { e.remove(); });
    document.querySelectorAll(".phone-only").forEach(function (e) { e.hidden = false; });
  }

  function toLogin() { location.replace("login.html"); }

  function check() {
    return fetch("/api/auth/state", { cache: "no-store" })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); });
  }

  window.SlotifyMe = { phone: phone, permissions: {} };
  window.SlotifyReady = phone
    ? check().then(function (st) {
        if (!st.signedIn) { toLogin(); return new Promise(function () { /* page is leaving */ }); }
        window.SlotifyMe = st;
        return st;
      }).catch(function () { return window.SlotifyMe; })
    : Promise.resolve(window.SlotifyMe);

  var checking = false;
  window.SlotifyRecheck = function () {
    if (!phone || checking) return;
    checking = true;
    check().then(function (st) { if (!st.signedIn) toLogin(); })
      .catch(function () { /* server unreachable: keep the banner */ })
      .then(function () { checking = false; });
  };

  function signOut() {
    fetch("/api/auth/logout", { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: "{}" })
      .catch(function () { /* signing out anyway */ })
      .then(toLogin);
  }
  ["signOutBtn", "mSignOut"].forEach(function (id) {
    var b = document.getElementById(id);
    if (b) b.addEventListener("click", signOut);
  });
})();
