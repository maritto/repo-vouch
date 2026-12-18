// Applies the saved light/dark preference before the app renders (no inline script, CSP friendly).
(function () {
  try {
    var t = localStorage.getItem('repovouch.theme');
    if (t === 'light' || t === 'dark') {
      document.documentElement.setAttribute('data-theme', t);
    }
  } catch (e) {
    /* storage unavailable */
  }
})();
