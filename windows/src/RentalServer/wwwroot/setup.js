// Slotify web panel: "Check Setup" page. Same SetupChecker rules as the old window.
// Station names can appear in details, so everything goes in via textContent.
(function () {
  "use strict";

  var report = "", running = false, RING = 2 * Math.PI * 17;
  var ICON = { fail: "✕", warn: "!", info: "i", pass: "✓" };
  var TONE = { fail: "t-red", warn: "t-amber", info: "t-violet", pass: "t-green" };

  function $(id) { return document.getElementById(id); }
  function el(tag, cls, text) {
    var e = document.createElement(tag);
    if (cls) e.className = cls;
    if (text != null) e.textContent = text;
    return e;
  }

  function row(r) {
    var c = el("div", "chk" + (r.status === "fail" ? " bad" : ""));
    var s = el("div", "s " + TONE[r.status], ICON[r.status]);
    s.setAttribute("aria-hidden", "true");
    c.appendChild(s);
    var body = el("div", "chk-body");
    body.appendChild(el("div", "t", r.title));
    body.appendChild(el("div", "d", r.area + " · " + r.detail));
    if (r.fix) {
      var fix = el("div", "fix");
      fix.appendChild(el("b", null, "Paano ayusin: "));
      fix.appendChild(document.createTextNode(r.fix));
      body.appendChild(fix);
    }
    c.appendChild(body);
    return c;
  }

  function render(results) {
    var fails = results.filter(function (r) { return r.status === "fail"; });
    var warns = results.filter(function (r) { return r.status === "warn"; });
    var ok = results.filter(function (r) { return r.status === "pass" || r.status === "info"; });
    var passCount = results.filter(function (r) { return r.status === "pass"; }).length;
    var scored = results.filter(function (r) { return r.status !== "info"; }).length || 1;

    $("setupScore").textContent = passCount + "/" + scored;
    $("setupRing").setAttribute("stroke-dasharray", (RING * passCount / scored).toFixed(1) + " " + RING.toFixed(1));
    $("setupHero").className = "hero-check " + (fails.length ? "is-bad" : warns.length ? "is-warn" : "is-ok");
    $("setupTitle").textContent = fails.length ? "May dapat ayusin" : warns.length ? "Halos ayos na lahat" : "Ayos lahat!";
    $("setupLead").textContent = fails.length
      ? "Unahin ang mga pula sa itaas. Nandiyan kung paano ayusin."
      : warns.length ? "Gagana ang shop. Silipin lang ang mga paalala."
        : "Kung may PC pa ring hindi maka-connect, tingnan ang hint sa lock screen nito.";

    var chips = $("setupChips");
    chips.textContent = "";
    chips.appendChild(el("span", "tag t-green", passCount + " OK"));
    if (fails.length) chips.appendChild(el("span", "tag t-red", fails.length + " ayusin"));
    if (warns.length) chips.appendChild(el("span", "tag t-amber", warns.length + " paalala"));

    var problems = fails.concat(warns);
    $("setupProblems").hidden = problems.length === 0;
    var pl = $("setupProblemList"); pl.textContent = "";
    problems.forEach(function (r) { pl.appendChild(row(r)); });

    $("setupOkCard").hidden = ok.length === 0;
    var ol = $("setupOkList"); ol.textContent = "";
    ok.forEach(function (r) { ol.appendChild(row(r)); });

    var badge = $("setupBadge");
    badge.hidden = fails.length === 0;
    badge.textContent = String(fails.length);
  }

  function run() {
    if (running) return;
    running = true;
    $("setupRun").disabled = true;
    $("setupTitle").textContent = "Sinusuri…";
    fetch("/api/setup").then(function (r) { if (!r.ok) throw new Error(r.status); return r.json(); })
      .then(function (d) {
        report = d.report;
        render(d.results);
        $("setupSub").textContent = "Huling check: " + new Date().toLocaleTimeString("en-PH", { hour: "numeric", minute: "2-digit" });
      })
      .catch(function () { $("setupTitle").textContent = "Hindi natapos ang check. Subukan ulit."; })
      .then(function () { running = false; $("setupRun").disabled = false; });
  }

  $("setupRun").addEventListener("click", run);
  $("setupCopy").addEventListener("click", function () {
    if (!report) return;
    var btn = this;
    navigator.clipboard.writeText(report).then(function () {
      btn.textContent = "Nakopya na";
      setTimeout(function () { btn.textContent = "Copy report"; }, 2500);
    }, function () { btn.textContent = "Hindi makopya"; });
  });

  document.addEventListener("slotify:view", function (e) { if (e.detail === "setup") run(); });
})();
