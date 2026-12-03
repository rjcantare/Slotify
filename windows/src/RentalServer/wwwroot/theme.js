// Applies the saved light/dark choice before the page paints (no flash).
(function () {
  try {
    var t = localStorage.getItem("slotify-theme");
    if (t === "light" || t === "dark") document.documentElement.dataset.theme = t;
  } catch (e) { /* storage blocked: follow the system setting */ }
})();
