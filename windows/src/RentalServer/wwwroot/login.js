// Slotify web panel: phone sign-in. First visit pairs the phone (code from
// the server PC + name + PIN); later visits only need the PIN.
(function () {
  "use strict";

  function $(id) { return document.getElementById(id); }
  function post(path, body) {
    return fetch(path, { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: JSON.stringify(body) })
      .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); });
  }
  function fail(box, text) { box.textContent = text; box.hidden = false; }
  function show(form) {
    $("pinForm").hidden = form !== "pin";
    $("pairForm").hidden = form !== "pair";
    var first = form === "pin" ? $("pin") : $("code");
    if (first) first.focus();
  }
  function busy(form, on) {
    form.querySelectorAll("button, input").forEach(function (e) { e.disabled = on; });
  }

  fetch("/api/auth/state", { cache: "no-store" })
    .then(function (r) { if (!r.ok) throw new Error("HTTP " + r.status); return r.json(); })
    .then(function (st) {
      if (!st.phone || st.signedIn) { location.replace("/"); return; }
      show(st.paired ? "pin" : "pair");
    })
    .catch(function () { fail($("offErr"), "Can't reach the Slotify Server. Is phone access on, and is this phone on the shop network?"); });

  $("toPair").addEventListener("click", function (e) { e.preventDefault(); show("pair"); });

  $("pinForm").addEventListener("submit", function (e) {
    e.preventDefault();
    var form = this, err = $("pinErr");
    err.hidden = true;
    var pin = $("pin").value.trim();
    if (!/^[0-9]{6,12}$/.test(pin)) { fail(err, "The PIN is 6 to 12 digits."); return; }
    busy(form, true);
    post("/api/auth/login", { pin: pin }).then(function (res) {
      if (res.ok) { location.replace("/"); return; }
      $("pin").value = "";
      fail(err, res.message);
    }).catch(function (ex) { fail(err, "Couldn't sign in (" + ex.message + ")."); })
      .then(function () { busy(form, false); });
  });

  $("pairForm").addEventListener("submit", function (e) {
    e.preventDefault();
    var form = this, err = $("pairErr");
    err.hidden = true;
    var code = $("code").value.replace(/\D/g, ""), pin = $("pairPin").value.trim();
    if (code.length !== 6) { fail(err, "The pairing code has 6 digits."); return; }
    if (!/^[0-9]{6,12}$/.test(pin)) { fail(err, "The PIN is 6 to 12 digits."); return; }
    busy(form, true);
    post("/api/auth/pair", { code: code, name: $("name").value, pin: pin }).then(function (res) {
      if (res.ok) { location.replace("/"); return; }
      $("pairPin").value = "";
      fail(err, res.message);
    }).catch(function (ex) { fail(err, "Couldn't pair (" + ex.message + ")."); })
      .then(function () { busy(form, false); });
  });
})();
