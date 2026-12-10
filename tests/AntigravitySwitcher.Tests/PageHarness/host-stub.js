/* Fake WebView2 host for the page-behaviour tests: records what the page posts, lets a scenario deliver host
   messages. It answers nothing by itself, so each scenario controls ordering and timing explicitly. */
window.__posted = [];
(function () {
  const listeners = [];
  window.chrome = window.chrome || {};
  window.chrome.webview = {
    postMessage: m => { window.__posted.push(JSON.parse(JSON.stringify(m))); },
    addEventListener: (t, fn) => { if (t === "message") listeners.push(fn); },
  };
  window.__deliver = data => listeners.forEach(fn => fn({ data }));
})();
