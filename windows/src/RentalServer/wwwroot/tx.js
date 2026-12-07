// Slotify web panel: "Transactions" page (audit log). Payloads and station ids
// come from devices, so all text goes in via textContent.
(function () {
  "use strict";

  var LABEL = {
    coin_credit: ["Coin", "t-amber"], admin_credit: ["Admin, added", "t-violet"], admin_remove_time: ["Admin, removed", "t-orange"],
    claim_granted: ["Coin slot opened", "t-slate"], claim_ended: ["Coin slot closed", "t-slate"],
    claim_cancelled: ["Claim cancelled", "t-slate"], claim_expired: ["Claim expired", "t-slate"],
    session_locked: ["Locked", "t-red"], rate_published: ["Rates", "t-green"], pc_policy_published: ["PC policy", "t-green"]
  };
  var loaded = false;

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) { var e = document.createElement(tag); if (cls) e.className = cls; if (text != null) e.textContent = text; return e; }
  function iso(d) { return d.getFullYear() + "-" + String(d.getMonth() + 1).padStart(2, "0") + "-" + String(d.getDate()).padStart(2, "0"); }
  function dur(sec) { var h = Math.floor(sec / 3600), m = Math.floor(sec % 3600 / 60); return h ? h + "h " + m + "m" : m + "m"; }

  function params() {
    var q = new URLSearchParams();
    ["txFrom:from", "txTo:to", "txType:type", "txStation:station"].forEach(function (p) {
      var kv = p.split(":"), v = $(kv[0]).value.trim();
      if (v) q.set(kv[1], v);
    });
    return q.toString();
  }

  function load() {
    var q = params();
    $("txCsv").href = "/api/transactions.csv" + (q ? "?" + q : "");
    $("txTotals").textContent = "Loading…";
    fetch("/api/transactions" + (q ? "?" + q : "")).then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
      .then(render)
      .catch(function () { $("txTotals").textContent = "Couldn't load records."; });
  }

  function render(d) {
    var sel = $("txType");
    if (sel.options.length === 1) {
      d.types.forEach(function (t) { var o = el("option", null, (LABEL[t] || [t])[0]); o.value = t; sel.appendChild(o); });
    }
    $("txTotals").textContent = d.total + " records" + (d.truncated ? " (showing the newest 1,000; the CSV has all)" : "") +
      ". Total ₱" + d.totalPesos + ", time added " + dur(d.totalSeconds) + ".";
    var body = $("txRows");
    body.textContent = "";
    d.rows.slice().reverse().forEach(function (r) { // newest first on screen; CSV keeps id order
      var l = LABEL[r.eventType] || [r.eventType, "t-slate"];
      var tr = el("tr");
      tr.appendChild(el("td", "num muted", String(r.id)));
      tr.appendChild(el("td", "num", r.local));
      var t = el("td"); t.appendChild(el("span", "tag " + l[1], l[0])); tr.appendChild(t);
      tr.appendChild(el("td", null, r.stationId || r.acceptorId || "—"));
      tr.appendChild(el("td", "r num", r.amountPesos != null ? String(r.amountPesos) : ""));
      tr.appendChild(el("td", "r num", r.secondsCredited ? dur(r.secondsCredited) : ""));
      var pl = el("td", "payload", r.payload);
      pl.title = "Click to see all";
      pl.addEventListener("click", function () { pl.classList.toggle("open"); });
      tr.appendChild(pl);
      body.appendChild(tr);
    });
    $("txEmpty").hidden = d.rows.length > 0;
  }

  $("txForm").addEventListener("submit", function (e) { e.preventDefault(); load(); });
  $("txVerify").addEventListener("click", function () {
    var b = this;
    b.disabled = true;
    b.textContent = "Checking…";
    fetch("/api/transactions/verify", { method: "POST", headers: { "Content-Type": "application/json", "X-Slotify-Panel": "1" }, body: "{}" })
      .then(function (r) { return r.json(); })
      .then(function (res) {
        var t = $("toast");
        t.textContent = "";
        t.className = "toast on " + (res.ok ? "ok" : "err");
        t.appendChild(el("span", "ic", res.ok ? "✓" : "!"));
        t.appendChild(el("span", null, res.message));
        setTimeout(function () { t.className = "toast"; }, 7000);
      })
      .then(function () { b.disabled = false; b.textContent = "Verify chain"; });
  });

  document.addEventListener("slotify:view", function (e) {
    if (e.detail !== "tx") return;
    if (!loaded) { var d = new Date(); $("txFrom").value = iso(d); $("txTo").value = iso(d); loaded = true; }
    load();
  });
})();
